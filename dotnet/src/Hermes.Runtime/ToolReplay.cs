using System.Security.Cryptography;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Runtime;

/// <summary>Private to one AgentLoop.RunAsync invocation, including all of its physical model requests.</summary>
internal sealed class ToolReplay : IDisposable
{
    // Track an ordered mixture of opaque provider blocks and references to ordinary, validated tool calls.
    internal sealed class Part(object? value, int tool = -1)
    {
        internal object Project(IReadOnlyList<ToolCall> calls, Func<ToolCall, object> project) =>
            tool < 0 ? value! : project(calls[tool]);
    }

    internal sealed class Batch
    {
        internal IReadOnlyList<Part>? Blocks { get; init; }
        internal ChatReasoning.Replay? Chat { get; init; }
    }

    private const int MaxCharacters = 512 * 1024;
    private readonly Dictionary<int, Batch> _batches = [];
    private HttpChatProvider? _issuer;
    private byte[]? _prefix;
    private int _length, _results, _characters;

    internal ReasoningCapture? Prepare(HttpChatProvider issuer, ProviderOptions options,
        IReadOnlyList<ChatMessage> rows, IReadOnlyList<ToolDefinition> tools)
    {
        // A later tool result may follow the saved prefix. A new user row, compaction, edited call,
        // changed schemas or a fallback switches to a different request and invalidates the whole chain.
        if (_prefix != null && (!ReferenceEquals(issuer, _issuer) || rows.Count != _length + _results ||
            rows.Skip(_length).Any(row => row.Role != "tool") ||
            !Fingerprint(rows.Take(_length), tools).AsSpan().SequenceEqual(_prefix)))
            Clear();

        if (tools.Count == 0) return null;
        _issuer = issuer;
        return ReasoningCapture.For(options, MaxCharacters - _characters);
    }

    internal void Remember(IReadOnlyList<ChatMessage> rows, IReadOnlyList<ToolDefinition> tools, ChatMessage reply,
        ReasoningCapture capture, IEnumerable<int> outputOrder)
    {
        if (reply.ToolCalls is not { Count: > 0 } calls) return;
        var batch = capture.Build(outputOrder, calls.Count);
        if (batch != null)
        {
            _batches.Add(rows.Count, batch);
            _characters += capture.Characters;
        }
        if (_batches.Count == 0) return;
        _prefix = Fingerprint(rows.Append(reply), tools);
        _length = rows.Count + 1;
        _results = calls.Count;
    }

    internal ChatReasoning.Replay? Chat(int index) => _batches.GetValueOrDefault(index)?.Chat;

    internal bool Project(int index, ChatMessage row, List<object> destination, Func<ToolCall, object> project)
    {
        if (!_batches.TryGetValue(index, out var batch) || batch.Blocks is not { } parts || row.ToolCalls == null)
            return false;
        foreach (var part in parts)
            destination.Add(part.Project(row.ToolCalls, project));
        return true;
    }

    private static byte[] Fingerprint(IEnumerable<ChatMessage> rows, IReadOnlyList<ToolDefinition> tools)
    {
        // Stream the input to a digest. A checkpoint must not retain old prompts or large attachments.
        using var hash = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        JsonSerializer.Serialize(stream, tools);
        JsonSerializer.Serialize(stream, rows.Select(row => row with { Sequence = 0, Timestamp = null }));
        stream.FlushFinalBlock();
        return hash.Hash!;
    }

    public void Dispose() => Clear();

    internal void Clear()
    {
        _issuer = null;
        _prefix = null;
        _batches.Clear();
        _characters = 0;
    }
}
