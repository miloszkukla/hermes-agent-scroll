using System.Text;
using System.Text.Json;
using Hermes.Application;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Cli;

internal sealed partial class AcpServer
{
    private void Update(string sessionId, object update) =>
        Write(new { jsonrpc = "2.0", method = "session/update", @params = new { sessionId, update } });

    private void Text(string key, string text, string type = "agent_message_chunk")
    {
        if (text.Length != 0)
            Update(key, new { sessionUpdate = type, content = new { type = "text", text } });
    }

    private static string Kind(string tool) => tool switch
    {
        "write_file" or "patch" => "edit",
        "read_file" => "read",
        "search_files" => "search",
        _ => "other"
    };

    private void Tools(string key, ChatMessage row)
    {
        if (row.Role == "assistant" && row.ToolCalls != null)
        {
            foreach (var call in row.ToolCalls)
                Update(key, new { sessionUpdate = "tool_call", toolCallId = call.Id, title = call.Name,
                    kind = Kind(call.Name), status = "in_progress" });
        }
        else if (row.Role == "tool" && row.ToolCallId != null)
        {
            var text = SecretRedactor.Redact(row.Content);
            Update(key, new
            {
                sessionUpdate = "tool_call_update",
                toolCallId = row.ToolCallId,
                status = row.IsError ? "failed" : "completed",
                content = new[] { new { type = "content", content = new { type = "text", text } } }
            });
        }
    }

    private void Replay(string key)
    {
        foreach (var row in host.Store.Messages(key))
        {
            if (row.Role == "user")
            {
                Text(key, row.Content, "user_message_chunk");
                foreach (var file in row.Attachments ?? [])
                {
                    if (file.MediaType.StartsWith("image/", StringComparison.Ordinal))
                        Update(key, new { sessionUpdate = "user_message_chunk", content =
                            new { type = "image", data = file.DataBase64, mimeType = file.MediaType } });
                    else
                        Text(key, "[" + file.Name + "]", "user_message_chunk");
                }
            }
            else
            {
                if (row.Role == "assistant")
                    Text(key, row.Content);
                Tools(key, row);
            }
        }
    }

    private void PermissionResponse(JsonElement request, JsonElement id)
    {
        if (id.ValueKind != JsonValueKind.String || !_permissions.TryGetValue(id.GetString()!, out var pending))
            return;
        bool approved = request.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("outcome", out var choice) && Field(choice, "outcome") == "selected" &&
            Field(choice, "optionId") == "allow_once";
        pending.TrySetResult(approved);
    }

    private async Task<bool> PermissionAsync(string sessionId, string toolCallId, ApprovalRequest request, CancellationToken token)
    {
        string id = Guid.NewGuid().ToString("N");
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _permissions[id] = answer;
        try
        {
            string details = SecretRedactor.Redact(request.Details);
            var toolCall = new
            {
                toolCallId, title = request.Description, kind = Kind(request.ToolName), status = "pending",
                content = new[] { new { type = "content", content = new { type = "text", text = details } } }
            };
            var options = new[]
            {
                new { optionId = "allow_once", name = "Allow once", kind = "allow_once" },
                new { optionId = "reject_once", name = "Decline", kind = "reject_once" }
            };
            Write(new { jsonrpc = "2.0", id, method = "session/request_permission", @params = new { sessionId, toolCall, options } });
            return await answer.Task.WaitAsync(token);
        }
        finally { _permissions.TryRemove(id, out _); }
    }

    private static async Task<(string Text, List<ChatAttachment> Files)> ContentAsync(JsonElement args, CancellationToken token)
    {
        if (!args.TryGetProperty("prompt", out var blocks) || blocks.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("Expected an array of prompt content blocks.");
        var text = new StringBuilder();
        var files = new List<ChatAttachment>();
        foreach (var block in blocks.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            switch (Field(block, "type"))
            {
                case "text":
                    text.AppendLine(Field(block, "text") ?? "");
                    break;
                case "image":
                    if (files.Count >= Attachments.Limit)
                        throw new ArgumentException("Too many attachments.");
                    string data = Required(block, "data");
                    if (data.Length > (Attachments.MaxFileBytes + 2) / 3 * 4)
                        throw new ArgumentException("Image exceeds the attachment limit.");
                    using (var stream = new MemoryStream(Convert.FromBase64String(data)))
                    {
                        var file = await Attachments.ReadAsync("image-" + files.Count, stream, token);
                        if (!file.MediaType.StartsWith("image/") || file.MediaType != Required(block, "mimeType"))
                            throw new ArgumentException("Invalid image type.");
                        files.Add(file);
                    }
                    break;
                case "resource" when block.TryGetProperty("resource", out var resource) && Field(resource, "text") is { } content:
                    text.AppendLine("Attached context " + Field(resource, "uri")).AppendLine(content);
                    break;
                case "resource_link":
                    // A URI is context, never authorization to open a local file or fetch a remote address.
                    text.AppendLine(Required(block, "uri"));
                    break;
                default:
                    throw new ArgumentException("Unsupported prompt content. Use text, images or embedded text.");
            }
        }
        return (text.ToString().TrimEnd('\r', '\n'), files);
    }

    private async Task PromptAsync(string key, EditorSession state, JsonElement id, JsonElement args, CancellationToken token)
    {
        try
        {
            host.Pause.EnsureRunning();
            var (text, files) = await ContentAsync(args, token);
            CliApplication.GuardLiveControl(text);
            CliApplication.GuardFastControl(text);
            CliApplication.GuardModelControl(text);
            CliApplication.GuardBillingControl(text);
            CliApplication.GuardBrowserControl(text);
            CliApplication.GuardProgressControl(text);
            CliApplication.GuardWorktreeControl(text);
            bool streamed = false;
            var calls = new List<ToolCall>();
            void Delta(string part)
            {
                streamed = true;
                Text(key, part);
            }

            void Committed(ChatMessage row)
            {
                if (row.Role == "assistant")
                {
                    if (!streamed)
                        Text(key, row.Content);
                    streamed = false;
                    calls.AddRange(row.ToolCalls ?? []);
                }
                else if (row.Role == "tool")
                    calls.RemoveAll(t => t.Id == row.ToolCallId);
                Tools(key, row);
            }

            Task<bool> Ask(ApprovalRequest request, CancellationToken ct)
            {
                string? call = calls.FirstOrDefault(c => c.Name == request.ToolName)?.Id;
                return call == null ? Task.FromResult(false) : PermissionAsync(key, call, request, ct);
            }

            await host.SendAsync(key, text, new(Committed, Delta, Ask), files.Count == 0 ? null : files, token,
                accessOverride: state.Mode, workspaceOnly: true, modelOverride: state.Model, expectedWorkspace: state.Workspace);
            Result(id, new { stopReason = "end_turn" });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Result(id, new { stopReason = "cancelled" });
        }
        catch (Exception ex) when (Recoverable(ex))
        {
            Error(id, ex is ArgumentException or FormatException ? -32602 : -32000, SecretRedactor.Redact(ex.Message));
        }
    }
}
