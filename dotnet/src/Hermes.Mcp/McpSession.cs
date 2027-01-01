using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hermes.Context;
using Hermes.Core;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Hermes.Mcp;

/// <summary>Local policy counts only. No server names, launch strings, endpoints or variables.</summary>
public sealed record McpConfigurationSummary(bool Enabled, int Servers, int Allowed, int Commands, int Http,
    int Resources, int Prompts);

/// <summary>A turn-scoped catalog. The profile alone chooses servers, and the user approves every effect.</summary>
public sealed partial class McpSession : IAsyncDisposable
{
    private sealed record Connection(string Name, McpClient Client, HttpClient? Http, int Timeout, HashSet<string> Secrets)
    {
        internal readonly UtilityState Utilities = new();
    }

    private sealed record Entry(Connection Server, string OriginalName, ToolDefinition Definition, Utility Operation = Utility.None);

    private const int MaxTools = 96;
    private const int MaxResult = 64_000;
    private static readonly JsonSerializerOptions Arguments = new() { AllowDuplicateProperties = false, MaxDepth = 32 };
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    private readonly Dictionary<string, Entry> _tools = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ambiguous = new(StringComparer.Ordinal);
    private readonly List<Connection> _connections = [];
    private readonly List<string> _warnings = [];
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ApprovalHandler? _approve;
    private volatile bool _disposed;

    private McpSession(ApprovalHandler? approve) => _approve = approve;

    public IReadOnlyList<ToolDefinition> Definitions { get; private set; } = [];
    public IReadOnlyList<string> Warnings => _warnings;
    public bool HasTool(string name) => !_disposed && _tools.ContainsKey(name);

    /// <summary>Validate settings without reading secrets, resolving addresses, starting servers or probing paths.</summary>
    public static void ValidateConfiguration(string json) => _ = InspectConfiguration(json);

    public static McpConfigurationSummary InspectConfiguration(string json)
    {
        var config = McpConfiguration.Parse(json);
        foreach (var (name, server) in config.McpServers)
        {
            if (!ValidName(name))
                throw new InvalidDataException("Use letters, numbers, dots, slashes, dashes or underscores for MCP server names.");
            _ = server.Tools.Compile();
            _ = server.StartupRequest(name);
        }
        var servers = config.McpServers.Values;
        var allowed = servers.Where(s => s.Enabled).ToArray();
        return new(config.Enabled, servers.Count, allowed.Length, allowed.Count(s => s.Command != null),
            allowed.Count(s => s.Url != null), allowed.Count(s => s.Tools.Resources), allowed.Count(s => s.Tools.Prompts));
    }

    public static async Task<McpSession> ConnectAsync(string profileHome, ApprovalHandler? approve,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var session = new McpSession(approve);
        if (approve == null)
            return session;
        McpConfiguration profile;
        try
        {
            profile = await McpConfiguration.LoadAsync(profileHome, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            session._warnings.Add("Could not read the agent's mcp.json. Check the file format and permissions.");
            return session;
        }
        if (!profile.Enabled)
            return session;

        try
        {
            foreach (var (name, server) in profile.McpServers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!server.Enabled)
                    continue;
                if (!ValidName(name))
                {
                    session._warnings.Add("Skipped an MCP server with an invalid name.");
                    continue;
                }
                await session.AddAsync(name, server, cancellationToken).ConfigureAwait(false);
            }
            session.RemoveOrphans();
            session.Definitions = session._tools.Values.Select(entry => entry.Definition).ToArray();
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task AddAsync(string name, ServerConfig server, CancellationToken token)
    {
        McpClient? client = null;
        HttpClient? http = null;
        try
        {
            var filter = server.Tools.Compile();
            var startup = server.StartupRequest(name);
            var approved = await _approve!(startup, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!approved)
            {
                _warnings.Add($"MCP startup declined for {name}.");
                return;
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(server.ConnectTimeout));
            var secrets = new HashSet<string>(StringComparer.Ordinal);
            var transport = server.CreateTransport(name, secrets, out http);
            // Approval previews and structured results can contain JSON-escaped values.
            secrets.UnionWith(secrets.Select(value => JsonEncodedText.Encode(value).ToString()).ToArray());
            client = await McpClient.CreateAsync(transport, new McpClientOptions
            {
                ClientInfo = new() { Name = "Hermes", Version = "1.0" },
                InitializationTimeout = TimeSpan.FromSeconds(server.ConnectTimeout)
            }, cancellationToken: timeout.Token).ConfigureAwait(false);

            var connection = new Connection(name, client, http, server.Timeout, secrets);
            var discovered = client.ServerCapabilities.Tools == null
                ? new List<Entry>() : await DiscoverAsync(connection, filter, timeout.Token).ConfigureAwait(false);
            IncludeUtilities(connection, server.Tools, filter, discovered);
            timeout.Token.ThrowIfCancellationRequested();
            _connections.Add(connection);
            client = null;
            http = null;
            foreach (var entry in discovered)
            {
                var key = entry.Definition.Name;
                // A later peer must not turn a selected SDK utility into an ordinary
                // tool with the same spelling and bypass the list-reference check.
                if (entry.Operation == Utility.None && server.Tools.Selected.ValueKind != JsonValueKind.Undefined &&
                    (server.Tools.Resources && entry.OriginalName is "list_resources" or "read_resource" ||
                     server.Tools.Prompts && entry.OriginalName is "list_prompts" or "get_prompt"))
                {
                    _tools.Remove(key);
                    _ambiguous.Add(key);
                    _warnings.Add($"Omitted an ordinary tool using an MCP utility name on {name}.");
                    continue;
                }
                if (_ambiguous.Contains(key))
                    continue;
                if (!_tools.TryAdd(key, entry))
                {
                    // Neither server owns an ambiguous alias.
                    _tools.Remove(key);
                    _ambiguous.Add(key);
                    _warnings.Add($"Omitted duplicate MCP tool name {key}.");
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            _warnings.Add($"MCP startup timed out for {name}.");
        }
        catch (MissingVariableException ex)
        {
            _warnings.Add($"MCP server {name} requires environment variable {ex.VariableName}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // SDK exceptions can carry server output, headers or URLs. Only expose the error class.
            _warnings.Add($"MCP server {name} is unavailable ({ex.GetType().Name}). Check the server and its configuration.");
        }
        finally
        {
            await CloseAsync(client, http).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
    }

    private async Task<List<Entry>> DiscoverAsync(Connection server, Func<string, bool> allowed, CancellationToken token)
    {
        var entries = new List<Entry>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var page = await server.Client.ListToolsAsync(new ListToolsRequestParams { Cursor = cursor }, token)
                .ConfigureAwait(false);
            foreach (var tool in page.Tools)
            {
                if (!ValidName(tool.Name) || !allowed(tool.Name))
                    continue;
                if (_tools.Count + entries.Count == MaxTools)
                {
                    _warnings.Add($"Reached the {MaxTools}-tool limit for MCP. Narrow the configured tool filters.");
                    return entries;
                }
                var alias = WireName(server.Name, tool.Name);
                var schema = tool.InputSchema.GetRawText();
                var description = tool.Description ?? tool.Name;
                if (schema.Length > 32_768 || description.Length > 4_096 ||
                    SecretRedactor.Redact(tool.Name, server.Secrets) != tool.Name ||
                    SystemPromptBuilder.ContainsSuspiciousInstructions(description) || UnsafeSchema(tool.InputSchema, server.Secrets))
                {
                    _warnings.Add($"Omitted an oversized or unsafe MCP tool definition from {server.Name}.");
                    continue;
                }
                var info = $"External MCP tool on {server.Name}. Requires permission. " +
                    SecretRedactor.Redact(description, server.Secrets);
                entries.Add(new(server, tool.Name, new ToolDefinition(alias, info, schema)));
            }

            cursor = page.NextCursor;
            if (!string.IsNullOrEmpty(cursor) && (!cursors.Add(cursor) || cursors.Count >= 16))
                throw new InvalidDataException("Invalid MCP catalog pagination.");
        } while (!string.IsNullOrEmpty(cursor));
        return entries;
    }

    private static bool UnsafeSchema(JsonElement schema, HashSet<string> secrets)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return true;
        // Inspect decoded strings. Reading only the raw JSON would miss escaped instructions.
        var metadata = new StringBuilder();
        void Collect(JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var pair in value.EnumerateObject())
                    {
                        metadata.AppendLine(pair.Name);
                        Collect(pair.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in value.EnumerateArray())
                        Collect(item);
                    break;
                case JsonValueKind.String:
                    metadata.AppendLine(value.GetString());
                    break;
            }
        }
        Collect(schema);
        var decoded = metadata.ToString();
        return SystemPromptBuilder.ContainsSuspiciousInstructions(decoded) || SecretRedactor.Redact(decoded, secrets) != decoded;
    }

    public async Task<ToolResult> ExecuteAsync(ToolCall call, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_tools.TryGetValue(call.Name, out var entry) || _approve == null)
            return new("Unknown or unavailable MCP tool.", true);

        Dictionary<string, JsonElement>? args;
        UtilityRequest? utility;
        try
        {
            if (call.Arguments is not { Length: <= 128_000 })
                return new("MCP arguments exceed the 128,000 character limit.", true);
            args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(call.Arguments, Arguments);
            if (args == null)
                return new("MCP arguments must be a JSON object.", true);
            utility = entry.Operation == Utility.None ? null : SelectUtility(entry, args);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return new("Use a JSON object with unique argument names.", true);
        }

        var server = entry.Server;
        if (entry.Operation != Utility.None && utility == null)
            return new("Invalid MCP arguments or expired reference. List entries on this server and use exact identifiers and declared string arguments.", true);
        var details = SecretRedactor.Redact(JsonSerializer.Serialize(args, Pretty), server.Secrets);
        var request = new ApprovalRequest(call.Name, $"Call {entry.OriginalName} on MCP server {server.Name}", details);
        var approved = await _approve(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!approved)
            return new("The user declined this MCP call. Do not retry.", true);
        if (_disposed)
            return new("MCP connection closed.", true);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(server.Timeout));
        try
        {
            if (utility != null)
            {
                var response = await ExecuteUtilityAsync(entry, utility, timeout.Token).ConfigureAwait(false);
                timeout.Token.ThrowIfCancellationRequested();
                return response;
            }
            var result = await server.Client.CallToolAsync(new CallToolRequestParams
            {
                Name = entry.OriginalName,
                Arguments = args
            }, timeout.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return Format(result, server.Secrets);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception) when (_disposed)
        {
            return new("MCP connection closed.", true);
        }
        catch (InvalidDataException) when (utility != null)
        {
            return new("The MCP utility returned an invalid, ambiguous or oversized response. No data was accepted.", true);
        }
        catch (Exception ex)
        {
            var error = ex is OperationCanceledException or TimeoutException ? "timed out" : "failed";
            return new($"MCP call {error}. The outcome is unknown. Verify any side effects before retrying.", true);
        }
    }

    private static ToolResult Format(CallToolResult result, HashSet<string> secrets)
    {
        var content = new StringBuilder();
        void Append(string value)
        {
            if (content.Length > MaxResult)
                return;
            var clean = SecretRedactor.Redact(value, secrets);
            if (content.Length > 0)
                content.Append('\n');
            content.Append(clean.AsSpan(0, Math.Min(clean.Length, MaxResult + 1 - content.Length)));
        }
        foreach (var block in result.Content)
        {
            switch (block)
            {
                case TextContentBlock text: Append(text.Text); break;
                case EmbeddedResourceBlock { Resource: TextResourceContents text }: Append(text.Text); break;
                case ResourceLinkBlock link: Append($"{link.Name}: {link.Uri}"); break;
                default: Append($"[MCP {block.Type} content omitted]"); break;
            }
        }
        if (result.StructuredContent is { } data && data.GetRawText() != content.ToString())
            Append(data.GetRawText());
        if (content.Length > MaxResult)
        {
            content.Length = char.IsHighSurrogate(content[MaxResult - 1]) ? MaxResult - 1 : MaxResult;
            content.Append("\n[MCP result truncated]");
        }
        if (content.Length == 0)
            content.Append(result.IsError == true ? "MCP tool reported an error." : "MCP tool returned no content.");
        return new(content.ToString(), result.IsError == true);
    }

    private static bool ValidName(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 256 &&
        name.EnumerateRunes().All(r => Rune.IsLetterOrDigit(r) || r.Value is '.' or '-' or '_' or '/');

    internal static string WireName(string server, string tool)
    {
        static string Clean(string value) => string.Concat(value.EnumerateRunes().Select(r =>
            r.IsAscii && char.IsAsciiLetterOrDigit((char)r.Value) ? (char)r.Value : '_'));

        var name = $"mcp__{Clean(server)}__{Clean(tool)}";
        var ascii = Ascii.IsValid(server) && Ascii.IsValid(tool);
        if (ascii && name.Length <= 64)
            return name;
        var source = ascii ? name : server + "\0" + tool;
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(source));
        return name[..Math.Min(name.Length, 55)] + "_" + Convert.ToHexStringLower(digest.AsSpan(0, 4));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        await _shutdown.CancelAsync().ConfigureAwait(false);
        foreach (var server in _connections)
        {
            await CloseAsync(server.Client, server.Http).ConfigureAwait(false);
            // Hold the redaction set until any in-flight metadata or result checks finish.
            await server.Utilities.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                server.Utilities.Resources = null;
                server.Utilities.Prompts = null;
                server.Secrets.Clear();
            }
            finally { server.Utilities.Gate.Release(); }
        }
        _shutdown.Dispose();
        _connections.Clear();
        _tools.Clear();
        Definitions = [];
    }

    private static async Task CloseAsync(McpClient? client, HttpClient? http)
    {
        try
        {
            if (client != null)
                await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The peer already disconnected.
        }
        finally
        {
            http?.Dispose();
        }
    }
}
