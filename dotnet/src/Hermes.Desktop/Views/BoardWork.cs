using System.Text;
using Avalonia.Controls;
using Avalonia.Threading;
using Hermes.Core;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal async Task<bool> DispatchAsync(Window owner, string taskId, string? project)
    {
        if (_gateway != null) throw new InvalidOperationException("Return to this device to run a task.");
        var host = _host;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var progress = new Sheet("Agent task", null, 670, 500);
        var status = Ui.Label("Waiting for the model…", "muted");
        var output = CodeText("");
        progress.Form.Children.Add(status);
        progress.Form.Children.Add(output);
        progress.Cancel.Content = "Stop";
        Task<bool>? shown = null;
        bool finished = false;
        progress.Closed += (_, _) => { if (!finished) stop.Cancel(); };
        async Task<bool> Authorize(ApprovalRequest request, CancellationToken token)
        {
            var review = new Sheet("Run with agent?", "Run task", 670, 630);
            review.Form.Children.Add(CodeText(request.Details));
            if (!await review.OpenAsync(owner, review.Cancel, token)) return false;
            shown = progress.OpenAsync(owner, progress.Cancel, token);
            return true;
        }

        var streamed = new StringBuilder();
        void Append(string text)
        {
            lock (streamed)
            {
                streamed.Append(text);
                if (streamed.Length > 2400) streamed.Remove(0, streamed.Length - 2400);
            }
        }
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        timer.Tick += (_, _) =>
        {
            lock (streamed)
            {
                if (streamed.Length == 0) return;
                status.Text = "Working…";
                output.Text = streamed.ToString();
            }
        };
        timer.Start();
        try
        {
            var result = await host.RunBoardTaskAsync(taskId, project, Authorize, stop.Token, Append);
            if (result == null || !progress.IsVisible) return false;
            finished = true;
            timer.Stop();
            progress.Title = "Agent result · Hermes";
            progress.Form.Children.Clear();
            progress.Form.Children.Add(Ui.Label(result.SentForReview ? "Ready for review" : "Task changed during this run", "section"));
            progress.Form.Children.Add(Ui.Label("Saved in chat " + result.SessionId, "muted"));
            progress.Form.Children.Add(new MarkdownView { Markdown = result.Text });
            progress.Cancel.Content = "Close";
            if (shown != null) await shown;
            return true;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return shown != null;
        }
        finally
        {
            finished = true;
            timer.Stop();
            if (progress.IsVisible) progress.Close();
        }
    }
}
