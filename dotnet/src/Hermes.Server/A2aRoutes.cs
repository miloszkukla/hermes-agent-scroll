using System.Globalization;
using Hermes.A2A;
using Hermes.Application;
using Microsoft.AspNetCore.Http.Features;
using static Hermes.A2A.Protocol;

namespace Hermes.Server;

/// <summary>Terminal middleware for the optional, independently authenticated peer surface.</summary>
internal sealed class A2aRoutes : IAsyncDisposable
{
    readonly InboundSettings _settings;
    readonly Inbox _inbox;

    internal A2aRoutes(string file, string? workspace, string apiKey, AgentHost host, CancellationToken stop,
        WebhookRoutes? webhooks)
    {
        var route = host.Settings;
        string?[] reserved = [route.KeyVariable, route.Subagents?.KeyVariable, route.Speech?.KeyVariable,
            route.Transcription?.KeyVariable, route.Images?.KeyVariable];
        var providerKeys = reserved.Where(name => !string.IsNullOrEmpty(name))
            .Select(name => Environment.GetEnvironmentVariable(name!)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        _settings = new InboundSettings(file, workspace, apiKey, name =>
        {
            if (reserved.Contains(name, StringComparer.OrdinalIgnoreCase)) return null;
            var value = Environment.GetEnvironmentVariable(name);
            return value == null || providerKeys.Contains(value) || webhooks?.UsesCredential(value) == true ? null : value;
        });
        var scope = ApiInput.Hash(JsonSerializer.Serialize(new
        {
            host.Profile.Name, route.BaseUrl, route.Protocol, route.Model, route.KeyVariable
        }));
        _inbox = new Inbox(host.Profile.Home, scope, _settings,
            (messages, token) => host.ReplyToAdmittedPeerAsync(messages, token, route), stop, host.Pause.EnsureRunning);
    }

    internal static bool Matches(PathString path) => path.Value is "/a2a" or "/a2a/" or
        "/.well-known/agent-card.json" or "/.well-known/agent.json" or
        "/a2a/.well-known/agent-card.json" or "/a2a/.well-known/agent.json";

    internal async Task DispatchAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var token = context.RequestAborted;
        if ((request.Host.Port ?? 80) != context.Connection.LocalPort || request.QueryString.HasValue ||
            request.Headers.Keys.Any(h => h.Equals("Origin", StringComparison.OrdinalIgnoreCase) ||
                h.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) || h.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase) ||
                h.StartsWith("Sec-Fetch-", StringComparison.OrdinalIgnoreCase)))
            throw new ApiError("Only direct loopback A2A requests are accepted.", 403, "forbidden");
        var auth = request.Headers.Authorization;
        var caller = _settings.Authenticate(auth.Count == 1 ? auth[0] : null);
        if (caller == null)
        {
            response.Headers.WWWAuthenticate = "Bearer";
            throw new ApiError("A dedicated A2A credential is required.", 401, "a2a_unauthorized");
        }
        if (!_settings.Admit(caller, DateTimeOffset.UtcNow))
        {
            response.Headers.RetryAfter = "60";
            throw new ApiError("A2A request limit exceeded.", 429, "rate_limit");
        }
        if (request.Path.Value is not ("/a2a" or "/a2a/"))
        {
            if (!HttpMethods.IsGet(request.Method)) throw new ApiError("Use GET.", 405);
            await response.WriteAsJsonAsync(Card($"http://{request.Host}/a2a"), Settings.Json, token);
            return;
        }
        if (!HttpMethods.IsPost(request.Method)) throw new ApiError("Use POST.", 405);
        if (request.ContentLength > 65536) throw new ApiError("A2A request exceeds 64 KiB.", 413);
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = 65536;
        object id = JsonSerializer.SerializeToElement<object?>(null);
        object Failure(int code, string message) => new { jsonrpc = "2.0", id, error = new { code, message } };
        object result;
        try
        {
            var body = await context.BodyAsync();
            var key = Field(body, "id");
            if (Optional(body, "jsonrpc", 8) != "2.0" || !(key.ValueKind == JsonValueKind.String &&
                key.GetString() is { Length: > 0 and <= 128 } || key.ValueKind == JsonValueKind.Number && key.TryGetInt64(out _)))
                throw new PeerError(-32600, "Invalid JSON-RPC request.");
            id = key;
            var method = Required(body, "method", 64);
            var args = Field(body, "params");
            if (args.ValueKind != JsonValueKind.Object || args.TryGetProperty("tenant", out _) ||
                args.TryGetProperty("profile", out _) || args.TryGetProperty("peer", out _))
                throw new ArgumentException();
            var data = await InvokeAsync(context, caller, key, method, args);
            if (data == null) return;
            result = new { jsonrpc = "2.0", id, result = data };
        }
        catch (PeerError ex) { result = Failure(ex.Code, ex.Message); }
        catch (JsonException) { result = Failure(-32700, "Invalid JSON."); }
        catch (ArgumentException) { result = Failure(-32602, "Invalid A2A parameters. Use text parts and valid IDs."); }
        await response.WriteAsJsonAsync(result, Settings.Json, token);
    }

    object Card(string url) => new
    {
        name = _settings.Name, description = "Isolated text conversations with a Hermes model.", url, version = "1.0.0",
        supportedInterfaces = new[] { new { url, protocolBinding = "JSONRPC", protocolVersion = "1.0" } },
        capabilities = new { streaming = true, pushNotifications = false, stateTransitionHistory = false, extendedAgentCard = false },
        securitySchemes = new { bearer = new { type = "http", scheme = "bearer" } },
        security = new[] { new { bearer = System.Array.Empty<string>() } },
        defaultInputModes = new[] { "text/plain" }, defaultOutputModes = new[] { "text/plain" },
        skills = new[] { new { id = "general", name = "general", description = "Text conversation", tags = new[] { "general" } } }
    };

    async Task<object?> InvokeAsync(HttpContext context, string caller, JsonElement key, string method, JsonElement args)
    {
        if (method is "SendMessage" or "message/send" or "SendStreamingMessage" or "message/stream")
        {
            var input = Field(args, "message");
            var config = Field(args, "configuration");
            if (Optional(input, "role", 32) is not ("ROLE_USER" or "user") ||
                config.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object) ||
                Field(config, "taskPushNotificationConfig").ValueKind != JsonValueKind.Undefined ||
                Field(input, "taskId").ValueKind != JsonValueKind.Undefined)
                throw new ArgumentException();
            var contextId = Optional(input, "contextId", 64);
            var legacy = Optional(args, "contextId", 64);
            if (contextId != null && legacy != null && contextId != legacy) throw new ArgumentException();
            context.RequestAborted.ThrowIfCancellationRequested();
            var turn = _inbox.Submit(caller, Required(input, "messageId", 64), contextId ?? legacy, Text(input));
            if (method is "SendStreamingMessage" or "message/stream")
            {
                await StreamAsync(context, key, turn);
                return null;
            }
            var task = Field(config, "returnImmediately").ValueKind == JsonValueKind.True ||
                Field(config, "blocking").ValueKind == JsonValueKind.False
                ? turn.Snapshot : await turn.Completion.WaitAsync(context.RequestAborted);
            return method == "SendMessage" ? new { task = task.Wire() } : task.Wire();
        }
        if (method is "ListTasks" or "tasks/list")
        {
            if (!int.TryParse(Optional(args, "pageToken", 10) ?? "0", NumberStyles.None,
                CultureInfo.InvariantCulture, out var offset) || offset > 4096) throw new ArgumentException();
            var size = Field(args, "pageSize");
            int limit = 50;
            if (size.ValueKind != JsonValueKind.Undefined &&
                (size.ValueKind != JsonValueKind.Number || !size.TryGetInt32(out limit))) throw new ArgumentException();
            return _inbox.List(caller, Optional(args, "contextId", 64), Optional(args, "status", 64) ?? Optional(args, "state", 64),
                offset, Math.Clamp(limit, 1, 100), Field(args, "includeArtifacts").ValueKind == JsonValueKind.True);
        }
        string Id() => Optional(args, "taskId", 64) ?? Required(args, "id", 64);
        if (method is "GetTask" or "tasks/get") return _inbox.Get(caller, Id()).Snapshot.Wire();
        if (method is "CancelTask" or "tasks/cancel") return _inbox.Cancel(caller, Id()).Wire();
        if (method is "SubscribeToTask" or "tasks/subscribe")
        {
            await StreamAsync(context, key, _inbox.Get(caller, Id()));
            return null;
        }
        throw new PeerError(-32601, "Method not found.");
    }

    static async Task StreamAsync(HttpContext context, JsonElement id, PeerTurn turn)
    {
        var response = context.Response;
        var token = context.RequestAborted;
        response.ContentType = "text/event-stream";
        async Task Emit(object item)
        {
            var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result = item }, Settings.Json);
            await response.WriteAsync("data: " + json + "\n\n", token);
            await response.Body.FlushAsync(token);
        }
        await Emit(new { task = turn.Snapshot.Wire() });
        if (turn.Snapshot.State == Working)
        {
            var task = await turn.Completion.WaitAsync(token);
            if (task.State == Completed)
                await Emit(new { artifactUpdate = new { taskId = task.Id, contextId = task.Context, artifact = task.Artifact } });
            await Emit(new { statusUpdate = new { taskId = task.Id, contextId = task.Context, status = task.Status(task.State != Completed) } });
        }
        await response.WriteAsync(": done\n\n", token);
    }

    public ValueTask DisposeAsync() => _inbox.DisposeAsync();
}
