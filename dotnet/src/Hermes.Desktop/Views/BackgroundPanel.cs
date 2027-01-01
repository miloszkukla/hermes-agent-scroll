using Avalonia.Controls;
using Avalonia.Media;
using Hermes.Desktop.ViewModels;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private sealed record JobRow(string Id, bool Review, DateTimeOffset Started, string Status, string Detail,
        string? Answer, string? StopLabel);

    internal Task ShowBackgroundAsync(string? selected = null)
    {
        if (_inspector == "Background tasks") HideInspector();
        if (OpenInspector("Background tasks") is not { } panel) return Task.CompletedTask;
        var chat = _current;
        if (chat.IsGroup || chat.RunsLocalModel || chat.ApiManaged || chat.Removed)
        {
            panel.Children.Add(Ui.Label("Choose a private chat or an eligible direct gateway session.", "muted"));
            return Task.CompletedTask;
        }
        panel.Children.Add(Ui.Label("Use /bg TASK for new work or /review to examine recent work. The foreground turn stays separate.", "muted"));
        if (chat.Id is not { } id)
        {
            panel.Children.Add(Ui.Label("No tasks yet.", "section"));
            return Task.CompletedTask;
        }

        var host = _host;
        var client = _gateway;
        var token = _inspectorStop!.Token;
        var list = new StackPanel { Spacing = 12 };
        var count = Ui.Label("Checking tasks…", "signal");
        panel.Children.Add(count);
        panel.Children.Add(list);
        JobRow[]? previous = null;
        Run(WatchJobsAsync);
        return Task.CompletedTask;

        bool Current() => !token.IsCancellationRequested && !_closing && _current == chat && _host == host &&
            _gateway == client && !chat.Removed && chat.Id == id;

        async Task WatchJobsAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            do
            {
                if (!Current()) return;
                JobRow[] rows;
                if (chat.Remote)
                {
                    rows = _ownerJobs.Where(job => job.Chat == chat).Select(job => new JobRow(job.Id, job.Review,
                        job.Started, job.Status, job.Private ? "Private gateway reply" : "Shared on the gateway",
                        job.Answer, job.Request == null || job.Status != "Running" ? null :
                            job.Private ? "Stop task" : "Stop waiting")).ToArray();
                }
                else
                {
                    var jobs = await Task.Run(() => host.Store.SideJobs(id), token);
                    if (!Current()) return;
                    rows = jobs.Select(job => new JobRow(job.Id, job.Kind == SideJobKind.Review, job.StartedAt,
                        JobStatus(job.Status), $"{job.Model}   ·   {Ui.Quantity(job.Requests, "request")}\n" +
                        $"{job.Usage.InputTokens:N0} in   ·   {job.Usage.OutputTokens:N0} out", job.Summary,
                        job.Status == SideJobStatus.Running && _ownedJobs.Contains((id, job.Id)) ? "Stop task" : null)).ToArray();
                }
                if (previous != null && previous.SequenceEqual(rows)) continue;
                previous = rows;
                Render(rows);
            } while (await timer.WaitForNextTickAsync(token));
        }

        void Render(JobRow[] rows)
        {
            list.Children.Clear();
            int running = rows.Count(row => row.Status is "Running" or "Stopping");
            count.Text = $"{running} ACTIVE   ·   {rows.Length - running} FINISHED";
            if (running == 0)
            {
                _jobLabels.Remove(id);
                chat.BackgroundLabel = null;
            }
            else JobNotice(chat, id, Ui.Quantity(running, "background task") + " running");
            if (selected != null && !rows.Any(row => row.Id == selected))
            {
                list.Children.Add(Ui.Label("That task is unavailable in this conversation.", "muted"));
                selected = null;
            }
            if (rows.Length == 0) list.Children.Add(Ui.Label("No tasks in this conversation.", "muted"));
            foreach (var row in rows.OrderByDescending(row => selected == row.Id))
            {
                list.Children.Add(new Separator());
                var label = Ui.Label(row.Review ? "Independent review" : "Background task", "section");
                list.Children.Add(Ui.Columns(label, Ui.Label(row.Started.ToLocalTime().ToString("MMM d · HH:mm"), "muted"), "*,Auto"));
                list.Children.Add(Ui.Label(row.Status.ToUpperInvariant(), "signal"));
                list.Children.Add(Ui.Label(row.Detail, "muted"));
                list.Children.Add(new SelectableTextBlock
                {
                    Text = row.Id, FontFamily = Ui.Font("MonoFont"), FontSize = 12, TextWrapping = TextWrapping.Wrap
                });
                if (row.StopLabel != null)
                {
                    list.Children.Add(Ui.Row(Ui.Button(row.StopLabel, (_, _) =>
                    {
                        if (Current()) Run(() => StopSideJobAsync(chat, row.Id));
                    }, "outline")));
                }
                if (row.Answer is not { Length: > 0 } text) continue;
                if (row.Id == selected || selected == null && row == rows[0])
                {
                    list.Children.Add(new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 21 });
                    list.Children.Add(Ui.Row(Ui.Button("Copy result", (s, _) =>
                        Run(() => Ui.CopyAsync((Button)s!, text)), "compact")));
                }
                else
                    list.Children.Add(Ui.Row(Ui.Button("View result", (_, _) =>
                    {
                        if (Current()) Run(() => ShowBackgroundAsync(row.Id));
                    }, "outline")));
            }
            list.Children.Add(new Separator());
            list.Children.Add(Ui.Label(chat.Remote ? "Only tasks started in this connection are shown. Closing this panel keeps them running." :
                "Private results stay with this chat. Only the client that started a task can stop it. An interruption never resubmits a job.", "muted"));
        }
    }
}
