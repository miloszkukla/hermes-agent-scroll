using System.Collections.Concurrent;
using System.Text.Json;
using Hermes.Application;
using Hermes.Context;
using Hermes.Storage;

namespace Hermes.Cli;

/// <summary>ACP v1 over newline-delimited JSON-RPC. A prompt never blocks cancellation or permission replies.</summary>
internal sealed partial class AcpServer(AgentHost host, TextReader input, TextWriter output, string? approvedWorkspace)
{
    private sealed class EditorSession(AccessMode mode, string workspace)
    {
        public AccessMode Mode = mode;
        public string Workspace = workspace;
        public string? Model;
        public CancellationTokenSource? Turn;
        public Task? Pending;
        public bool Busy => Pending is { IsCompleted: false };
    }

    private readonly Dictionary<string, EditorSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _permissions = new();
    private readonly Lock _outputGate = new();
    private bool _initialized;
    private readonly List<Task> _closing = [];

    private void Write(object value)
    {
        lock (_outputGate)
        {
            output.WriteLine(JsonSerializer.Serialize(value, CliApplication.Json));
            output.Flush();
        }
    }

    private void Result(JsonElement id, object result) => Write(new { jsonrpc = "2.0", id, result });
    private void Error(JsonElement id, int code, string message) =>
        Write(new { jsonrpc = "2.0", id, error = new { code, message } });

    private static string? Field(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) &&
        item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private static string Required(JsonElement value, string name) =>
        Field(value, name) is { Length: > 0 } text ? text : throw new ArgumentException($"Missing {name}.");

    private static bool Recoverable(Exception ex) => ex is not OutOfMemoryException;

    internal async Task<int> RunAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                string? line = ReferenceEquals(input, Console.In)
                    ? await Task.Run(input.ReadLine, token).WaitAsync(token)
                    : await input.ReadLineAsync(token);
                if (line == null)
                    break;
                if (line.Length == 0)
                    continue;
                try
                {
                    var request = JsonSerializer.Deserialize<JsonElement>(line);
                    Dispatch(request, token);
                }
                catch (JsonException)
                {
                    Error(JsonSerializer.SerializeToElement<object?>(null), -32700, "Invalid JSON.");
                }
            }
        }
        finally
        {
            foreach (var held in _sessions.Values)
                held.Turn?.Cancel();
            await Task.WhenAll(_sessions.Values.Select(s => s.Pending ?? Task.CompletedTask).Concat(_closing));
            foreach (var held in _sessions.Values)
                held.Turn?.Dispose();
        }
        return token.IsCancellationRequested ? 130 : 0;
    }

    private void Dispatch(JsonElement request, CancellationToken token)
    {
        if (Field(request, "jsonrpc") != "2.0")
        {
            Error(JsonSerializer.SerializeToElement<object?>(null), -32600, "Invalid JSON-RPC request.");
            return;
        }
        bool reply = request.TryGetProperty("id", out var id);
        var method = Field(request, "method");
        request.TryGetProperty("params", out var args);
        if (method == null)
        {
            PermissionResponse(request, id);
            return;
        }
        if (!reply && method != "session/cancel")
            return;
        try
        {
            if (method == "initialize")
            {
                _initialized = true;
                Result(id, new
                {
                    protocolVersion = 1,
                    agentInfo = new { name = "hermes-dotnet", version = typeof(AcpServer).Assembly.GetName().Version!.ToString(3) },
                    authMethods = Array.Empty<object>(),
                    agentCapabilities = new
                    {
                        loadSession = true,
                        promptCapabilities = new { image = host.Settings.Vision, embeddedContext = true },
                        sessionCapabilities = new { list = new { }, resume = new { }, fork = new { }, close = new { } }
                    }
                });
                return;
            }
            if (!_initialized)
                throw new InvalidOperationException("Initialize the connection first.");

            switch (method)
            {
                case "session/new" or "session/load" or "session/resume" or "session/fork":
                    Result(id, Open(method, args));
                    return;
                case "session/list":
                    Result(id, List(args));
                    return;
                case "session/set_mode" or "session/set_model" or "session/close" or "session/cancel" or "session/prompt":
                    break;
                default:
                    Error(id, -32601, "Method not found.");
                    return;
            }

            var key = Required(args, "sessionId");
            if (!_sessions.TryGetValue(key, out var state))
                throw new ArgumentException("Open or resume the session first.");
            if (method == "session/cancel")
                state.Turn?.Cancel();
            else if (method == "session/close")
            {
                state.Turn?.Cancel();
                if (state.Busy)
                {
                    _sessions.Remove(key);
                    _closing.RemoveAll(job => job.IsCompleted);
                    _closing.Add(FinishCloseAsync(state, id));
                    return;
                }
                state.Turn?.Dispose();
                _sessions.Remove(key);
            }
            else if (state.Busy)
                throw new InvalidOperationException("A turn is already running.");
            else if (method == "session/set_mode")
                state.Mode = Modes().FirstOrDefault(m => m.id == Required(args, "modeId"))?.mode ??
                    throw new ArgumentException("Unsupported mode.");
            else if (method == "session/set_model")
                state.Model = Required(args, "modelId");
            else
            {
                state.Turn?.Dispose();
                state.Turn = CancellationTokenSource.CreateLinkedTokenSource(token);
                state.Pending = PromptAsync(key, state, id, args, state.Turn.Token);
                return;
            }
            if (reply)
                Result(id, new { });
        }
        catch (Exception ex) when (Recoverable(ex))
        {
            if (reply)
                Error(id, ex is ArgumentException ? -32602 : -32000, SecretRedactor.Redact(ex.Message));
        }
    }

    private async Task FinishCloseAsync(EditorSession state, JsonElement id)
    {
        await state.Pending!;
        state.Turn?.Dispose();
        Result(id, new { });
    }

    private sealed record Mode(string id, string name, AccessMode mode);
    private IEnumerable<Mode> Modes()
    {
        yield return new("chat", "Chat", AccessMode.Chat);
        if (host.Settings.Access != AccessMode.Chat)
            yield return new("read-only", "Read workspace", AccessMode.ReadOnly);
        if (host.Settings.Access == AccessMode.Ask)
            yield return new("ask", "Ask before edits", AccessMode.Ask);
    }

    private string? DirectoryFor(JsonElement args)
    {
        string? value = Field(args, "cwd");
        if (value == null)
            return approvedWorkspace;
        if (!Path.IsPathFullyQualified(value) || !Directory.Exists(value))
            throw new ArgumentException("cwd must be an existing absolute directory.");
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        if (approvedWorkspace != null && !SameDirectory(path, approvedWorkspace))
            throw new ArgumentException("This directory falls outside the configured ACP workspace.");
        return path;
    }

    private static bool SameDirectory(string? left, string right) =>
        left != null && Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)).Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private object Open(string method, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Expected session parameters.");
        if (args.TryGetProperty("mcpServers", out var mcp) && (mcp.ValueKind != JsonValueKind.Array || mcp.GetArrayLength() > 0))
            throw new ArgumentException("Editor-supplied MCP servers are unavailable.");
        string? directory = DirectoryFor(args);
        SessionInfo session;
        if (method == "session/new")
            session = host.CreateChat(workspace: directory ?? throw new ArgumentException("Supply cwd."));
        else
        {
            string key = Required(args, "sessionId");
            session = host.Store.Get(key) ?? throw new ArgumentException("Session not found.");
            if (session.Archived || session.Workspace == null || directory != null && !SameDirectory(session.Workspace, directory))
                throw new ArgumentException("Session is unavailable for this workspace.");
            if (_sessions.TryGetValue(key, out var existing) && existing.Busy)
                throw new InvalidOperationException("The selected conversation is busy.");
            if (method == "session/fork")
                session = host.Store.Branch(key);
            else
                existing?.Turn?.Dispose();
        }
        _sessions[session.Id] = new EditorSession(host.Settings.Access, session.Workspace!);
        if (method == "session/load")
            Replay(session.Id);
        var modes = Modes().ToArray();
        return new
        {
            sessionId = session.Id,
            modes = new
            {
                currentModeId = modes.Single(m => m.mode == host.Settings.Access).id,
                availableModes = modes.Select(m => new { m.id, m.name })
            }
        };
    }

    private object List(JsonElement args)
    {
        var cwd = DirectoryFor(args);
        var cursor = Field(args, "cursor");
        int offset = 0;
        if (cursor != null && (!int.TryParse(cursor, out offset) || offset < 0))
            throw new ArgumentException("Invalid list cursor.");
        var rows = host.Store.List(limit: 101, offset: offset);
        var sessions = rows.Take(100).Where(r => r.Workspace != null && (cwd == null || SameDirectory(r.Workspace, cwd)))
            .Select(r => new { sessionId = r.Id, cwd = r.Workspace, title = r.Title, updatedAt = r.UpdatedAt });
        return new { sessions, nextCursor = rows.Count > 100 ? (offset + 100).ToString() : null };
    }
}
