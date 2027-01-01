using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Code;

internal sealed class CodeFailure(string message) : Exception(message);

/// <summary>One approved, non-persistent local Python process with a strict subset of the current turn's tools.</summary>
public static class CodeTool
{
    private const int MaxSourceBytes = 64 * 1024;

    public static ToolDefinition Definition(CodeOptions options, IEnumerable<ToolDefinition> enabledTools)
    {
        options.Validate();
        var available = CodeRpc.Allowed(options, enabledTools);
        var functions = available.Length == 0 ? "No tool callbacks are enabled." :
            "Import the following functions from hermes_tools. Each returns a dictionary and retains normal approvals.\n" +
            string.Join('\n', available.Select(name => $"{name}({CodeRpc.Signatures[name]})"));
        return new ToolDefinition("execute_code",
            "Run Python after explicit approval. Each call starts fresh in a private temporary directory with standard library imports. " +
            "Print the final result. No persistent variables or interactive input. Workspace paths apply to tool callbacks. " +
            $"Limits are {options.TimeoutSeconds} seconds and {options.MaxToolCalls} tool calls per run. " +
            (available.Contains("terminal") ? "Only foreground terminal calls are supported. " : "") +
            "Helpers include json_parse, shell_quote and retry.\n" + functions,
            """
            {"type":"object","properties":{
              "code":{"type":"string","maxLength":65536,"description":"Complete Python source, up to 64 KiB in UTF-8. Print your result."},
              "reset":{"type":"boolean","description":"Accepted for compatibility. Every call starts with fresh state."}
            },"required":["code"],"additionalProperties":false}
            """);
    }

    public static async Task<ToolResult> ExecuteAsync(CodeOptions options, string profileHome, string workspace, ToolCall call,
        IEnumerable<ToolDefinition> enabledTools, Func<ToolCall, CancellationToken, Task<ToolResult>> dispatch,
        ApprovalHandler? approve, IReadOnlyList<string>? knownSecrets = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (approve == null) return Error("Python execution requires a live operator's approval.");
        try
        {
            var code = ParseCode(call);
            var interpreter = InterpreterStamp.Inspect(options, profileHome, workspace);
            var allowed = CodeRpc.Allowed(options, enabledTools);
            var callbacks = allowed.Length == 0 ? "None" : string.Join(", ", allowed);
            var details = "Python runs locally under your account. It can read or change files outside the workspace, " +
                "use the network and start programs directly. The temporary directory does not isolate your system.\n\n" +
                $"Interpreter\n{interpreter.Path}\n\nWorking directory\nNew private temporary folder\n\n" +
                $"Tool workspace\n{Path.GetFullPath(workspace)}\n\nAllowed callbacks\n{callbacks}\n" +
                "Callbacks keep their usual permission checks. Direct Python operations can bypass those checks.\n\n" +
                $"Limits\n{options.TimeoutSeconds} seconds, {options.MaxToolCalls} callbacks\n\nPython source\n{code}";
            if (!await approve(new ApprovalRequest("execute_code", "Run local Python code", details), cancellationToken)
                .ConfigureAwait(false))
                return Error("The operator declined this Python run. Do not retry.");
            cancellationToken.ThrowIfCancellationRequested();
            if (interpreter != InterpreterStamp.Inspect(options, profileHome, workspace))
                return Error("The interpreter changed during approval. Review the code and interpreter again.");
            var rpc = new CodeRpc(allowed, options.MaxToolCalls, dispatch, knownSecrets ?? []);
            return await PythonProcess.RunAsync(interpreter.Path, code, options.TimeoutSeconds, rpc, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (CodeFailure ex) { return Error(ex.Message); }
        catch (JsonException) { return Error("Use a JSON object with one Python code string and an optional boolean reset."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return Error("Could not run Python safely. Check the interpreter, limits and local folder permissions.");
        }
    }

    private static string ParseCode(ToolCall call)
    {
        if (call.Name != "execute_code" || string.IsNullOrWhiteSpace(call.Arguments) || call.Arguments.Length > 400_000)
            throw new CodeFailure("Supply one execute_code request.");
        using var args = JsonDocument.Parse(call.Arguments,
            new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
        var root = args.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Any(p => p.Name is not ("code" or "reset")) ||
            root.TryGetProperty("reset", out var reset) && reset.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            !root.TryGetProperty("code", out var source) || source.ValueKind != JsonValueKind.String)
            throw new CodeFailure("Supply only code and optional boolean reset.");
        var code = source.GetString()!;
        if (string.IsNullOrWhiteSpace(code) || Encoding.UTF8.GetByteCount(code) > MaxSourceBytes ||
            code.Any(c => c is '\u200B' or '\u200E' or '\u200F' or '\uFEFF' ||
                FileAccessPolicy.UnsafeControl(c) && c is not ('\n' or '\r' or '\t')) ||
            code.Replace("\r\n", "").Contains('\r'))
            throw new CodeFailure("Provide visible Python source up to 64 KiB without hidden control characters.");
        return code;
    }

    private static ToolResult Error(string message) =>
        new(JsonSerializer.Serialize(new { status = "error", error = message, tool_calls_made = 0 }), true);
}
