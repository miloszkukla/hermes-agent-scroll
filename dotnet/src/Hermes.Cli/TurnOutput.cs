using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Hermes.Application;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private static long Timestamp() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private TimeSpan? RunBudget()
    {
        if (_args.Number("run-budget") is not { } seconds)
            return null;
        if (seconds is < 1 or > 604800)
            throw new ArgumentException("Choose a run budget between 1 and 604800 seconds.");
        return TimeSpan.FromSeconds(seconds);
    }

    private async Task<int> RunTurnAsync(string id, string model,
        Func<TurnCallbacks, CancellationToken, Task<string>> execute, bool first, CancellationToken token, Action? onPaused = null)
    {
        var clock = Stopwatch.StartNew();
        var times = new Dictionary<string, long>();
        var partial = new StringBuilder();
        bool privateDisplay = _displaySurface == TerminalSurface.Private;
        var progress = _toolProgress;
        bool stream = false;
        var announced = new HashSet<string>();
        string? previousTool = null;
        long? toolStart = null;
        int hidden = 0;
        long sent = 0, received = 0, cached = 0;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (RunBudget() is { } budget)
            cancel.CancelAfter(budget);

        void Delta(string text)
        {
            bool firstText = partial.Length == 0 && text.Length != 0;
            // A live display change must never trim a partial answer or print its beginning twice.
            if (firstText) stream = !_args.Quiet && !_args.Has("no-stream") &&
                (!privateDisplay || _toolProgress.Mode != ToolProgressMode.Off);
            partial.Append(text);
            if (_args.StreamJson)
                Emit(new { type = "text", text, timestamp = Timestamp() });
            else if (stream)
            {
                if (firstText && TimeLabels) output.Write(AssistantLabel());
                output.Write(Clean(text));
                output.Flush();
            }
        }

        void Committed(ChatMessage message)
        {
            if (message.Role == "user" && partial.Length > 0)
            {
                if (stream)
                    output.WriteLine();
                partial.Clear();
            }
            if (message.Role == "user") LiveUser();
            if (message.Role == "assistant")
            {
                if (partial.Length == 0 && message.Content.Length != 0)
                    Delta(message.Content);
                if (message.ToolCalls is not { Count: > 0 } calls)
                    return;
                if (stream && partial.Length > 0)
                    output.WriteLine();
                partial.Clear();
                toolStart = clock.ElapsedMilliseconds;
                foreach (var call in calls)
                {
                    if (_args.StreamJson)
                    {
                        times[call.Id] = clock.ElapsedMilliseconds;
                        object arguments;
                        try { arguments = JsonSerializer.Deserialize<JsonElement>(SecretRedactor.Redact(call.Arguments)); }
                        catch (JsonException) { arguments = new { invalid = true }; }
                        Emit(new { type = "tool_use", name = call.Name, input = arguments, tool_call_id = call.Id, timestamp = Timestamp() });
                    }
                    else if (!_args.Quiet && !privateDisplay)
                        diagnostics.WriteLine("↳ " + Clean(call.Name));
                    else if (privateDisplay && _toolProgress.Mode == ToolProgressMode.All)
                    {
                        announced.Add(call.Id);
                        diagnostics.WriteLine("↳ " + ToolProgressDisplay.Name(call.Name));
                    }
                }
            }
            else if (message.Role == "tool" && _args.StreamJson)
            {
                var text = SecretRedactor.Redact(message.Content);
                long elapsed = times.Remove(message.ToolCallId ?? "", out long started) ? clock.ElapsedMilliseconds - started : 0;
                Emit(new { type = "tool_result", name = message.ToolName, tool_call_id = message.ToolCallId,
                    output = text.Length > 5000 ? text[..5000] + "…" : text, duration_ms = elapsed,
                    is_error = message.IsError, timestamp = Timestamp() });
            }
            else if (message.Role == "tool" && privateDisplay)
            {
                if (!ReferenceEquals(progress, _toolProgress))
                {
                    progress = _toolProgress;
                    previousTool = null;
                    hidden = 0;
                }
                var name = message.ToolName;
                long now = clock.ElapsedMilliseconds;
                if (!announced.Remove(message.ToolCallId ?? "") && progress.WouldShow(name, previousTool))
                {
                    if (progress.Focus) hidden++;
                    else if (progress.Mode is ToolProgressMode.New or ToolProgressMode.All)
                        diagnostics.WriteLine("↳ " + ToolProgressDisplay.Name(name));
                    else if (progress.Mode == ToolProgressMode.Verbose)
                        diagnostics.WriteLine("↳ " + ToolProgressDisplay.Result(name, message.IsError, now - toolStart));
                }
                previousTool = name;
                toolStart = now;
            }
        }

        void Warning(string message)
        {
            if (!_args.Quiet || _args.Has("verbose"))
                diagnostics.WriteLine(Clean(SecretRedactor.Redact(message)));
        }

        void Usage(TokenUsage usage)
        {
            RecordInput(id, usage.InputTokens);
            sent += usage.InputTokens;
            received += usage.OutputTokens;
            cached += usage.CachedTokens;
        }

        int code = 0;
        string text = "";
        string? error = null;
        lock (_turnLock) _turn = cancel;
        try
        {
            RecordInput(id, null);
            if (_args.StreamJson)
                Emit(new { type = "system", subtype = "init", model, session_id = id, timestamp = Timestamp() });
            else if (first && !_args.Json && !_args.Quiet)
                diagnostics.WriteLine("Session " + Clean(id));
            text = await execute(new(Committed, Delta, ApproveAsync, AskAsync, Usage, Warning), cancel.Token);
            if (_args.StreamJson && partial.Length == 0 && text.Length != 0)
                Delta(text);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            code = 130;
            error = "Turn interrupted.";
        }
        catch (DispatchPausedException)
        {
            code = 1;
            error = PausedError;
            onPaused?.Invoke();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            code = 1;
            error = SafeError(ex);
        }
        finally { lock (_turnLock) _turn = null; }

        if (_args.StreamJson || _args.Json)
        {
            TurnResult(id, model, code, error == null ? text : partial.ToString(), error, sent, received, cached, clock.ElapsedMilliseconds);
        }
        else
        {
            if (stream && partial.Length > 0)
                output.WriteLine();
            else if (code == 0)
                output.WriteLine((text.Length == 0 ? "" : AssistantLabel()) + Clean(text));
            if (error != null)
                diagnostics.WriteLine(error);
            if (ReferenceEquals(progress, _toolProgress) && ToolProgressDisplay.HiddenSummary(hidden) is { } summary)
                diagnostics.WriteLine(summary);
            if (_args.Has("verbose"))
                diagnostics.WriteLine($"Session {Clean(id)} • {sent} in • {received} out • {clock.ElapsedMilliseconds} ms");
        }
        return code;
    }

    private void TurnResult(string? id, string model, int code, string text, string? error,
        long sent = 0, long received = 0, long cached = 0, long elapsed = 0) =>
        Emit(new
        {
            type = "result", session_id = id, model, exit_code = code, text,
            tokens = new { input = sent, output = received, total = sent + received, cache_read = cached, cache_write = 0 },
            duration_ms = elapsed, timestamp = Timestamp(), error
        });
}
