using System.Globalization;
using System.Text;
using Hermes.Context;
using Hermes.Gateway;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private sealed partial class WorkerPanel
    {
        private async Task ActionAsync(Func<Task> action)
        {
            if (_acting || !Current) return;
            _action++;
            _acting = true;
            _list.IsEnabled = false;
            Note("");
            try { await action(); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (Current) Note(gateway == null ? Ui.Error(ex) : ex is GatewayRpcException ?
                    "The gateway declined this request. Check the latest task state." :
                    "No confirmation from the owner. Review the current task before trying again.");
            }
            finally
            {
                _acting = false;
                _list.IsEnabled = true;
                _refresh = true;
            }
        }

        private static bool Hidden(char c) => c is not ('\t' or '\n' or '\r') &&
            (char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format && c is not ('\u200c' or '\u200d'));

        private static string Plain(string value, int limit = 24000)
        {
            var text = SecretRedactor.Redact(value).ReplaceLineEndings("\n");
            if (text.Length > limit)
            {
                int end = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
                text = text[..end] + "\n[truncated]";
            }
            if (!text.Any(Hidden)) return text;
            return string.Create(text.Length, text, (chars, source) =>
            {
                for (int i = 0; i < source.Length; i++) chars[i] = Hidden(source[i]) ? '�' : source[i];
            });
        }

        private async Task<bool> ReadAsync(string title, string content, bool next = false)
        {
            if (!Current) return false;
            var sheet = new Sheet(title, next ? "Next page" : null, 670, 550);
            sheet.Cancel.Content = "Close";
            sheet.Form.Children.Add(CodeText(content));
            sheet.Actions.Children.Insert(0, Ui.Button("Copy", (s, _) =>
                window.Run(() => Ui.CopyAsync((Avalonia.Controls.Button)s!, content))));
            return await sheet.OpenAsync(window, sheet.Cancel, token);
        }

        private async Task LocalDetailsAsync(WorkerRow row)
        {
            var result = await Task.Run(() => host.WorkerOutcome(id, row.Key), token);
            var worker = host.Workers(id).FirstOrDefault(w => w.Id == row.Key);
            if (result == null && worker == null) { Note("This task is no longer available."); return; }
            var detail = new StringBuilder().AppendLine(row.Name)
                .AppendLine(worker?.State.ToString() ?? result!.Status.ToString());
            if (worker != null)
            {
                detail.AppendLine(Clean(worker.Model)).AppendLine().AppendLine(Clean(worker.Goal, 1000));
                detail.AppendLine($"{worker.Usage.InputTokens:N0} input  ·  {worker.Usage.OutputTokens:N0} output tokens");
                foreach (var item in worker.Activity)
                    detail.AppendLine($"{item.At.ToLocalTime():T}  {Clean(item.Text)}");
            }
            if (result?.Summary is { } summary) detail.AppendLine().AppendLine(Plain(summary));
            else if (worker == null) detail.AppendLine().AppendLine("Only the task status and timing were saved.");
            await ReadAsync("Subagent details", detail.ToString());
        }

        private async Task TranscriptAsync(WorkerRow row)
        {
            GatewaySubagentCursor? cursor = null;
            while (Current)
            {
                var page = await gateway!.ReadSubagentTranscriptAsync(id, row.Key, cursor, 30, token);
                if (!Current) return;
                if (!page.Available) { Note("This subagent transcript is unavailable."); return; }
                var text = new StringBuilder().AppendLine(row.Name);
                if (page.Reset && cursor != null) text.AppendLine("The owner refreshed the transcript. Showing the replacement page.");
                if (page.Messages.Count == 0) text.AppendLine("No further messages are available.");
                foreach (var message in page.Messages)
                {
                    if (message.Role is not ("user" or "assistant" or "tool")) continue;
                    text.AppendLine().Append(message.Role.ToUpperInvariant());
                    if (page.PreviewSequences.Contains(message.Sequence)) text.Append("   ·   PREVIEW");
                    text.AppendLine().AppendLine(message.Content.Length > 0 ? Plain(message.Content, 8000) : "[no message text]");
                }
                cursor = page.NextCursor;
                if (!await ReadAsync("Subagent transcript", text.ToString(), cursor != null && page.Messages.Count > 0) ||
                    cursor == null || page.Messages.Count == 0) return;
            }
        }

        private async Task TailAsync(GatewaySubagent handle)
        {
            var tail = await gateway!.ReadSubagentTailAsync(handle, token);
            if (!Current) return;
            if (!tail.Available) { Note("No live log is available for this subagent."); return; }
            var note = tail.Truncated ? "Showing the latest portion of the log.\n\n" : "";
            await ReadAsync("Live log · " + Stamp(handle.SubagentId), note + Plain(tail.Text, 64000));
        }

        private async Task SteerAsync(WorkerRow row, GatewaySubagent? handle)
        {
            var sheet = new Sheet("Steer subagent", "Send instruction", 540, 430);
            var input = Ui.Input(null, "What should this subagent focus on?", 5);
            sheet.Form.Children.Add(Ui.Label(row.Name, "signal"));
            if (row.Label.Length > 0) sheet.Form.Children.Add(Ui.Label(row.Label));
            sheet.Form.Children.Add(Ui.Label("This instruction goes to this subagent alone. It can finish before reading it.", "muted"));
            sheet.Form.Children.Add(input);
            string instruction = "";
            sheet.Save = () =>
            {
                instruction = input.Text?.Trim() ?? "";
                if (instruction.Length == 0 || instruction.Any(Hidden))
                    throw new InvalidOperationException("Enter a visible instruction without hidden controls.");
                if (instruction.Length > 4000 || new UTF8Encoding(false, true).GetByteCount(instruction) > 8192)
                    throw new InvalidOperationException("Use at most 4,000 characters and 8,192 UTF-8 bytes.");
                return Task.CompletedTask;
            };
            if (!await sheet.OpenAsync(window, input, token) || !Current) return;
            if (gateway != null)
            {
                var receipt = await gateway.SteerSubagentAsync(handle!, instruction, token);
                if (Current) Note(receipt.Queued ? "Instruction queued by the owner. Delivery is pending." :
                    "The owner did not queue the instruction.");
                return;
            }
            if (!host.TrySteerWorker(id, row.Key, instruction, out var delivered))
            {
                Note("The subagent did not accept the instruction. Check the task and pause state.");
                return;
            }
            Note("Instruction queued for " + row.Name + ".");
            long version = _action;
            window.Run(async () =>
            {
                bool consumed = await delivered.WaitAsync(token);
                if (Current && version == _action)
                    Note(consumed ? row.Name + " read the instruction." : row.Name + " ended before reading the instruction.");
            });
        }

        private async Task StopAsync(WorkerRow row, GatewaySubagent? handle)
        {
            var sheet = new Sheet("Stop this subagent?", "Stop subagent", 520, 325);
            sheet.Form.Children.Add(Ui.Label(row.Name, "signal"));
            if (row.Label.Length > 0) sheet.Form.Children.Add(Ui.Label(row.Label));
            sheet.Form.Children.Add(Ui.Label("The parent and other subagents will continue. Work already done may still be billed.", "muted"));
            if (!await sheet.OpenAsync(window, sheet.Cancel, token) || !Current) return;
            bool found = gateway == null ? host.CancelWorker(id, row.Key) :
                (await gateway.InterruptSubagentAsync(handle!, token)).Found;
            if (Current) Note(found ? "Stop requested for " + row.Name + "." : "This subagent is no longer running.");
        }
    }
}
