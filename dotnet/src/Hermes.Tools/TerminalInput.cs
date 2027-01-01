using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Tools;

internal sealed partial class TerminalJob
{
    private const int MaxInputBytes = 16 * 1024;
    private const int MaxJobBytes = 256 * 1024;
    private static readonly JsonSerializerOptions Display = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private sealed class InputPipe(StreamWriter writer, string command)
    {
        internal readonly StreamWriter Writer = writer;
        internal readonly string Command = command;
        internal readonly CancellationTokenSource Ended = new();
        internal int Sent;
        internal bool Busy;
        internal string Pending = "";
    }

    private InputPipe? _input;
    internal bool StdinOpen => Volatile.Read(ref _input) != null;

    private bool CloseInput()
    {
        InputPipe? input;
        lock (_lifecycle)
        {
            input = _input;
            if (input == null) return false;
            _input = null;
        }
        try { input.Writer.Dispose(); }
        catch (IOException) { }
        finally
        {
            input.Ended.Cancel();
            input.Ended.Dispose();
        }
        return true;
    }

    internal async Task<ToolResult> SendAsync(string action, JsonElement args, ApprovalHandler approve, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var data = action switch
        {
            "write" => args.Require("data", allowEmpty: true),
            "submit" => (args.TryGetProperty("data", out _) ? args.Require("data", allowEmpty: true) : "") + "\n",
            "close" => "",
            _ => throw new ArgumentException("Choose write, submit or close.")
        };
        if (data.Length > MaxInputBytes || Encoding.UTF8.GetByteCount(data) > MaxInputBytes ||
            Documents.PlainText.HiddenCharacters().IsMatch(data) || data.Replace("\r\n", "").Contains('\r') ||
            data.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
            return ToolJson.Error("Use visible text up to 16 KiB UTF-8 per transfer, including the newline for submit.");

        var payload = Encoding.UTF8.GetBytes(data);
        InputPipe input;
        CancellationTokenSource review;
        lock (_lifecycle)
        {
            if (_input == null || _finished || _stop.IsCancellationRequested)
                return ToolJson.Error("Standard input is closed. Only running local jobs started with background=true and interactive=true accept input.");
            input = _input;
            if (input.Busy)
                return ToolJson.Error("Another input request is pending for this job. Wait for it to finish.");
            if (input.Sent + payload.Length > MaxJobBytes)
                return ToolJson.Error("This job accepts up to 256 KiB of input. You can still close standard input.");
            review = CancellationTokenSource.CreateLinkedTokenSource(token, input.Ended.Token);
            input.Busy = true;
        }

        try
        {
            var description = action == "close" ? "Close standard input for a background job" : "Send input to a background job";
            var details = $"Local job\n{Id} (PID {Pid})\nOriginal command\n{input.Command}\nWorking directory\n{_directory}\n\n" +
                "This input can cause the program to execute commands or change files. It may echo input into the chat. Never send secrets.\n" +
                (input.Pending.Length == 0 ? "" : $"\nPrevious text since the last newline\n{JsonSerializer.Serialize(input.Pending, Display)}\n") +
                (action == "close" ? "\nSend end-of-file. This can finish a pending command and cannot be undone." :
                    $"\n{action} ({payload.Length} UTF-8 bytes, JSON-quoted)\n{JsonSerializer.Serialize(data, Display)}");
            await ToolJson.ConfirmAsync(approve, new("process_manage", description, details), review.Token)
                .WaitAsync(review.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            lock (_lifecycle)
                if (_input != input || _finished || _stop.IsCancellationRequested)
                    return ToolJson.Error("The job stopped or closed standard input during approval.");

            if (action == "close")
                return CloseInput() ? ToolJson.Result(new { status = "ok", message = "stdin closed" }) :
                    ToolJson.Error("Standard input has already closed.");
            return await WriteInputAsync(input, data, payload, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && review.IsCancellationRequested)
        {
            return ToolJson.Error("The job stopped or closed standard input during approval.");
        }
        finally
        {
            review.Dispose();
            lock (_lifecycle) input.Busy = false;
        }
    }

    private async Task<ToolResult> WriteInputAsync(InputPipe input, string data, byte[] payload, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            // A full OS pipe may not honor cancellation until its reader exits.
            using var interrupt = limit.Token.Register(Stop);
            await input.Writer.BaseStream.WriteAsync(payload, limit.Token).AsTask().WaitAsync(limit.Token).ConfigureAwait(false);
            input.Sent += payload.Length;
            var newline = data.LastIndexOf('\n');
            input.Pending = newline < 0 ? input.Pending + data : data[(newline + 1)..];
            return ToolJson.Result(new { status = "ok", bytes_written = payload.Length });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
        {
            if (limit.IsCancellationRequested) Stop();
            CloseInput();
            token.ThrowIfCancellationRequested();
            return ToolJson.Error(limit.IsCancellationRequested
                ? "The input transfer timed out. The job was stopped. Some bytes may have been delivered."
                : "Standard input closed during the transfer. Check the job output before retrying.");
        }
    }
}
