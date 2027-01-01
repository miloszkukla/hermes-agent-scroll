using System.Text;
using System.Text.Json;

namespace Hermes.Runtime;

/// <summary>Strict single visible reply, separate from ordinary chat normalization and replay.</summary>
internal sealed partial class DraftResponse(ProviderKind kind, DraftUsage meter)
{
    private static readonly JsonDocumentOptions Json = new() { AllowDuplicateProperties = false, MaxDepth = 32 };
    private const int MaxText = 24_576;
    private readonly StringBuilder _text = new();
    private bool _failed, _complete, _done, _snapshot;
    private string? _id, _model;
    private int _frames;

    internal void Frame(string data, string? label, bool failed)
    {
        if (++_frames > 4096) throw new InvalidDataException();
        bool streaming = label != null;
        if (streaming && data == "[DONE]")
        {
            if (_done || !_complete || label != "message") _failed = true;
            _done = true;
            return;
        }

        try
        {
            using var json = JsonDocument.Parse(data, Json);
            var frame = json.RootElement;
            // Keep terminal counts on a refused reply, even after an unsafe earlier frame.
            meter.Observe(frame, streaming, failed);
            if (_failed || failed) return;
            Require(!_done && frame.ValueKind == JsonValueKind.Object && Empty(frame.Field("error")));
            if (streaming && label != "message") Require(label == frame.Text("type"));
            switch (kind)
            {
                case ProviderKind.ChatCompletions: Chat(frame, streaming); break;
                case ProviderKind.Responses: Responses(frame, streaming); break;
                case ProviderKind.Anthropic: Anthropic(frame, streaming); break;
                default: throw new InvalidDataException();
            }
            if (!streaming) _done = true;
        }
        catch (JsonException)
        {
            _failed = true;
            meter.Invalidate();
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
        {
            _failed = true;
        }
    }

    internal string Finish()
    {
        Require(!_failed && !meter.Ambiguous && !meter.Hidden && _complete &&
            (kind != ProviderKind.ChatCompletions || _done) && _text.Length != 0);
        return _text.ToString();
    }

    private void Append(string? text)
    {
        if (text == null || _snapshot || text.Length > MaxText - _text.Length) throw new InvalidDataException();
        _text.Append(text);
    }

    private void Snapshot(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > MaxText) throw new InvalidDataException();
        if (_text.Length == 0) _text.Append(text);
        // Final snapshots must match the deltas byte for byte, not merely in length.
        else Require(_text.Equals(text.AsSpan()));
        _snapshot = true;
    }

    private void Identity(JsonElement owner)
    {
        Stable(owner.Field("id"), ref _id);
        Stable(owner.Field("model"), ref _model);
    }

    private static void Stable(JsonElement field, ref string? saved)
    {
        if (Empty(field)) return;
        string? value = field.GetString();
        Require(value is { Length: > 0 and <= 512 } && (saved == null || saved == value));
        saved = value;
    }

    private static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException();
    }

    private static bool Empty(JsonElement field) => field.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null;

    private static void Fields(JsonElement item, params ReadOnlySpan<string> allowed)
    {
        Require(item.ValueKind == JsonValueKind.Object);
        foreach (var member in item.EnumerateObject())
            if (!Empty(member.Value) && !allowed.Contains(member.Name)) throw new InvalidDataException();
    }

    private static void Zero(JsonElement owner, string key)
    {
        if (owner.Field(key).ValueKind != JsonValueKind.Undefined) Require(owner.Number(key) == 0);
    }

    private static void NoItems(JsonElement value) =>
        Require(Empty(value) || value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0);

    private static JsonElement Single(JsonElement array)
    {
        Require(array.ValueKind == JsonValueKind.Array && array.GetArrayLength() == 1);
        return array[0];
    }

    private static void Assistant(JsonElement message)
    {
        if (!Empty(message.Field("role"))) Require(message.Text("role") == "assistant");
        if (!Empty(message.Field("phase"))) Require(message.Text("phase") == "final_answer");
    }

    private void Chat(JsonElement root, bool streaming)
    {
        Fields(root, "id", "object", "created", "model", "system_fingerprint", "service_tier", "usage", "choices");
        Identity(root);
        var choices = root.Field("choices");
        if (streaming && choices.GetArrayLength() == 0)
        {
            Require(_complete && root.Field("usage").ValueKind == JsonValueKind.Object);
            return;
        }
        Require(!_complete);
        var choice = Single(choices);
        Fields(choice, "index", "delta", "message", "finish_reason", "logprobs", "usage");
        Zero(choice, "index");
        bool stop = choice.Text("finish_reason") == "stop";
        Require(stop || streaming && Empty(choice.Field("finish_reason")));
        var delta = choice.Field("delta");
        var message = choice.Field("message");
        if (!Empty(delta))
        {
            Require(streaming);
            var chunk = ChatText(delta);
            if (chunk != null) Append(chunk);
        }
        if (!Empty(message))
        {
            Require(stop);
            Snapshot(ChatText(message));
        }
        else Require(streaming && (!Empty(delta) || stop));
        _complete = stop;
    }

    private static string? ChatText(JsonElement row)
    {
        Fields(row, "role", "content", "annotations", "tool_calls", "phase");
        Assistant(row);
        NoItems(row.Field("annotations"));
        NoItems(row.Field("tool_calls"));
        var content = row.Field("content");
        if (Empty(content)) return null;
        if (content.ValueKind == JsonValueKind.String) return content.GetString();
        var part = Single(content);
        Fields(part, "type", "text");
        Require(part.Text("type") == "text");
        return part.Text("text") ?? throw new InvalidDataException();
    }
}
