using System.Text.Json;

namespace Hermes.Codex;

internal sealed partial class CodexWire
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 48,
        AllowDuplicateProperties = false
    };
    private static readonly JsonDocumentOptions Strict = new() { MaxDepth = 48, AllowDuplicateProperties = false };

    private sealed class FrameBuffer : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count > FrameLimit - Length) throw Failure();
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > FrameLimit - Length) throw Failure();
            base.Write(buffer);
        }
    }

    private static byte[] Frame(object message)
    {
        using var buffer = new FrameBuffer();
        JsonSerializer.Serialize(buffer, message, Json);
        var bytes = new byte[buffer.Length + 1];
        buffer.GetBuffer().AsSpan(0, (int)buffer.Length).CopyTo(bytes);
        bytes[^1] = (byte)'\n';
        return bytes;
    }

    private static byte[] RequestFrame(long id, string method, object parameters)
    {
        var bytes = Frame(new { id, method, @params = parameters });
        using var request = JsonDocument.Parse(bytes, Strict);
        var p = request.RootElement.GetProperty("params");
        if (p.ValueKind != JsonValueKind.Object) throw Failure();
        if (method == "account/logout")
        {
            if (p.EnumerateObject().Any()) throw Failure();
            return Frame(new { id, method });
        }
        if (method.StartsWith("account/", StringComparison.Ordinal))
        {
            if (p.EnumerateObject().Count() != 1) throw Failure();
            bool allowed = method switch
            {
                "account/read" => p.GetProperty("refreshToken").ValueKind == JsonValueKind.False,
                "account/login/start" => p.GetProperty("type").GetString() == "chatgptDeviceCode",
                "account/login/cancel" => !string.IsNullOrWhiteSpace(p.GetProperty("loginId").GetString()),
                _ => false
            };
            if (!allowed) throw Failure();
        }
        return bytes;
    }

    private async Task PumpAsync()
    {
        try
        {
            var bytes = new byte[8192];
            int used = 0;
            while (true)
            {
                if (used == bytes.Length)
                {
                    if (used > FrameLimit) throw Failure();
                    Array.Resize(ref bytes, Math.Min(bytes.Length * 2, FrameLimit + 1));
                }
                int read = await _output.ReadAsync(bytes.AsMemory(used), _stop.Token).ConfigureAwait(false);
                if (read == 0) break;
                int start = 0, search = used;
                used += read;
                while (Array.IndexOf(bytes, (byte)'\n', search, used - search) is var end && end >= 0)
                {
                    await DispatchAsync(bytes.AsMemory(start, end - start)).ConfigureAwait(false);
                    search = start = end + 1;
                }
                if (start == 0) continue;
                used -= start;
                Array.Copy(bytes, start, bytes, 0, used);
            }
        }
        catch
        {
            // Parser and pipe diagnostics can contain credentials, paths and transcript text.
        }
        finally { Close(); }
    }

    private async Task DispatchAsync(ReadOnlyMemory<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes, Strict);
        var message = document.RootElement;
        if (message.ValueKind != JsonValueKind.Object) throw Failure();
        int remaining = 65536;
        ValidateStrings(message, ref remaining);
        bool hasId = message.TryGetProperty("id", out var id);
        if (message.TryGetProperty("method", out var method))
        {
            if (method.ValueKind != JsonValueKind.String || method.GetString() is not { Length: > 0 and <= 128 } name)
                throw Failure();
            var parameters = message.GetProperty("params");
            if (parameters.ValueKind != JsonValueKind.Object) throw Failure();
            if (message.TryGetProperty("emittedAtMs", out var at) && (!at.TryGetInt64(out long time) || time < 0))
                throw Failure();
            if (hasId)
            {
                ValidateRequest(message, id);
                // Even a well-formed server request contradicts text-only isolation. Fence
                // all readers before the denial write, which itself may stall or fail.
                lock (_gate)
                {
                    CheckLocked();
                    _refusing = true;
                }
                await SendAsync(Denial(name, id), null, CancellationToken.None, denial: true).ConfigureAwait(false);
                throw Failure();
            }
            if (!IsNotice(name) || message.EnumerateObject().Any(p => p.Name is not ("method" or "params" or "emittedAtMs")))
                throw Failure();
            lock (_gate)
            {
                CheckLocked();
                if (bytes.Length > NoticeLimit - _queuedBytes ||
                    !_notices.Writer.TryWrite((new CodexNotice(name, parameters.Clone()), bytes.Length)))
                    throw Failure();
                _queuedBytes += bytes.Length;
            }
            return;
        }

        // Every supported call returns an object. Any RPC error, mixed envelope, extra
        // response, wrong ID type or unmatched ID is terminal, never a retry signal.
        if (!hasId || !id.TryGetInt64(out long key) || key < 1 ||
            message.EnumerateObject().Count() != 2 || !message.TryGetProperty("result", out var result) ||
            result.ValueKind != JsonValueKind.Object) throw Failure();
        lock (_gate)
        {
            CheckLocked();
            if (!_pending.TryGetValue(key, out var pending) || !pending.Sent) throw Failure();
            pending.Reply.SetResult(result.Clone());
            _pending.Remove(key);
        }
    }

    // System.Text.Json defers validation of strings until they are decoded. Reject invalid
    // UTF-8 and unpaired escapes even in nested values the projector will never display.
    private static void ValidateStrings(JsonElement value, ref int remaining)
    {
        if (--remaining < 0) throw Failure();
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                _ = value.GetString();
                break;
            case JsonValueKind.Array:
                foreach (var child in value.EnumerateArray()) ValidateStrings(child, ref remaining);
                break;
            case JsonValueKind.Object:
                foreach (var prop in value.EnumerateObject())
                {
                    _ = prop.Name;
                    ValidateStrings(prop.Value, ref remaining);
                }
                break;
        }
    }

    private static void ValidateRequest(JsonElement message, JsonElement id)
    {
        if (id.ValueKind == JsonValueKind.String)
        {
            if (id.GetString() is not { Length: > 0 and <= 256 } key || key.Any(char.IsControl)) throw Failure();
        }
        else if (!id.TryGetInt64(out _)) throw Failure();
        if (message.EnumerateObject().Any(p => p.Name is not ("id" or "method" or "params" or "trace" or "emittedAtMs")))
            throw Failure();
        if (message.TryGetProperty("trace", out var trace) && trace.ValueKind != JsonValueKind.Null &&
            trace.EnumerateObject().Any(p => p.Name is not ("traceparent" or "tracestate") ||
                p.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))) throw Failure();
    }

    // No request payload is interpreted, logged, copied to a notice or echoed. Only the
    // request ID crosses back to the same pipe. These are the 0.180 refusal shapes.
    private static byte[] Denial(string method, JsonElement id)
    {
        object? result = method switch
        {
            "item/commandExecution/requestApproval" or "item/fileChange/requestApproval" => new { decision = "decline" },
            "applyPatchApproval" or "execCommandApproval" => new { decision = "denied" },
            "item/permissions/requestApproval" => new { permissions = new { }, scope = "turn" },
            "item/tool/requestUserInput" => new { answers = new { } },
            "item/tool/call" => new { success = false, contentItems = Array.Empty<object>() },
            "mcpServer/elicitation/request" => new { action = "decline" },
            _ => null
        };
        if (result != null) return Frame(new { id, result });
        int code = method is "account/chatgptAuthTokens/refresh" or "attestation/generate" ? -32000 : -32601;
        return Frame(new { id, error = new { code, message = "Request declined." } });
    }

    // 0.180 ServerNotification. The account and thread handlers validate each accepted
    // payload against the current operation, identity and turn.
    private static bool IsNotice(string name) => name is
        "error" or "thread/started" or "thread/status/changed" or "thread/readState/changed" or
        "thread/archived" or "thread/deleted" or "thread/unarchived" or "thread/closed" or "thread/reverted" or
        "skills/changed" or "thread/name/updated" or "thread/section/changed" or "thread/attachment/updated" or
        "thread/goal/updated" or "thread/prediction/updated" or "thread/goal/cleared" or
        "thread/queue/changed" or "project/changed" or "thread/project/updated" or
        "thread/environment/connected" or "thread/environment/disconnected" or "thread/settings/updated" or
        "thread/tokenUsage/updated" or "thread/sample/textDelta" or "turn/started" or "hook/started" or
        "turn/completed" or "hook/completed" or "turn/diff/updated" or "turn/plan/updated" or "item/started" or
        "item/autoApprovalReview/started" or "item/autoApprovalReview/completed" or
        "autoApprovalReview/strictReviewRequired" or "item/completed" or "item/agentMessage/delta" or
        "item/plan/delta" or "command/exec/outputDelta" or "process/outputDelta" or "thread/search/partial" or
        "process/exited" or "item/commandExecution/outputDelta" or
        "item/commandExecution/terminalInteraction" or "item/fileChange/outputDelta" or
        "item/fileChange/patchUpdated" or "serverRequest/resolved" or "item/mcpToolCall/progress" or
        "mcpServer/oauthLogin/completed" or "mcpServer/startupStatus/updated" or
        "mcpServer/event/stream/notification" or "account/updated" or "account/gatewayOAuth/changed" or
        "account/rateLimits/updated" or "app/list/updated" or "remoteControl/status/changed" or
        "externalAgentConfig/import/progress" or "externalAgentConfig/import/completed" or "fs/changed" or
        "item/reasoning/summaryTextDelta" or "item/reasoning/summaryPartAdded" or "item/reasoning/textDelta" or
        "thread/compacted" or "model/rerouted" or "model/verification" or "modelProvider/authRecoveryStarted" or
        "modelProvider/authRecoveryCompleted" or "turn/moderationMetadata" or "model/safetyBuffering/updated" or
        "warning" or "guardianWarning" or "deprecationNotice" or "configWarning" or
        "fuzzyFileSearch/sessionUpdated" or "fuzzyFileSearch/sessionCompleted" or "thread/realtime/started" or
        "thread/realtime/itemAdded" or "thread/realtime/item/started" or
        "thread/realtime/item/transcript/delta" or "thread/realtime/item/completed" or
        "thread/realtime/transcript/delta" or "thread/realtime/transcript/done" or
        "thread/realtime/outputAudio/delta" or "thread/realtime/sdp" or "thread/realtime/error" or
        "thread/realtime/closed" or "windows/worldWritableWarning" or "windowsSandbox/setupCompleted" or
        "account/login/completed";
}
