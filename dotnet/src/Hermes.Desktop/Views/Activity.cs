using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Hermes.Application;
using Hermes.Tools;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private void Activity(object? sender, RoutedEventArgs e) => Run(ShowActivityAsync);

    internal Task ShowActivityAsync()
    {
        if (_current.Remote)
            throw new InvalidOperationException("The connected gateway manages its own processes and plan.");
        if (OpenInspector("Chat activity") is not { } panel) return Task.CompletedTask;
        if (_current.Id is not { } id)
        {
            panel.Children.Add(Ui.Label("Start a conversation to see its plan and background commands here.", "muted"));
            return Task.CompletedTask;
        }
        var stop = _inspectorStop!.Token;
        var host = _host;
        Run(() => WatchAsync(host, id, panel, stop));
        return Task.CompletedTask;
    }

    private async Task WatchAsync(AgentHost host, string id, StackPanel panel, CancellationToken token)
    {
        ChatActivity? previous = null;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            var snapshot = await Task.Run(() => host.Activity(id), token);
            if (token.IsCancellationRequested || host != _host) return;
            if (previous != null && previous.Processes.SequenceEqual(snapshot.Processes) &&
                previous.Plan.SequenceEqual(snapshot.Plan)) continue;
            previous = snapshot;
            panel.Children.Clear();
            panel.Children.Add(Ui.Label("Session plan", "section"));
            if (snapshot.Plan.Count == 0) panel.Children.Add(Ui.Label("No plan in this session.", "muted"));
            else
            {
                var completed = snapshot.Plan.Count(t => t.Status == "completed");
                panel.Children.Add(Ui.Label($"{completed} OF {snapshot.Plan.Count} COMPLETED", "signal"));
                panel.Children.Add(new ProgressBar { Maximum = snapshot.Plan.Count, Value = completed, Height = 4 });
                foreach (var task in snapshot.Plan)
                {
                    var status = task.Status switch
                    {
                        "completed" => "DONE", "in_progress" => "NOW", "cancelled" => "SKIP", _ => "NEXT"
                    };
                    var text = Ui.Label(task.Content, status == "DONE" || status == "SKIP" ? "muted" : null);
                    if (task.Parent != null) text.Margin = new Thickness(10, 0, 0, 0);
                    var label = Ui.Label(status, "signal");
                    if (status == "NOW") label.FontWeight = FontWeight.Bold;
                    panel.Children.Add(Ui.Columns(label, text, "42,*"));
                }
            }

            panel.Children.Add(new Separator());
            panel.Children.Add(Ui.Label("Background commands", "section"));
            if (snapshot.Processes.Count == 0) panel.Children.Add(Ui.Label("No background commands in this chat.", "muted"));
            foreach (var job in snapshot.Processes.Reverse())
            {
                var title = Ui.Label(job.Command, "section");
                var running = job.Status == "running";
                var status = Ui.Label(running ? "RUNNING" : $"EXIT {job.ExitCode}", "signal");
                panel.Children.Add(Ui.Columns(title, status, "*,Auto"));
                panel.Children.Add(Ui.Label($"PID {job.Pid}   ·   {job.StartedAt.ToLocalTime():t}   ·   {job.Cwd}", "muted"));
                if (job.OutputPreview.Length > 0) panel.Children.Add(CodeText(job.OutputPreview));
                var buttons = Ui.Row(Ui.Button("View log", (_, _) => Run(async () =>
                {
                    if (token.IsCancellationRequested) return;
                    var (text, truncated) = await Task.Run(() => host.ProcessOutput(id, job.SessionId), token);
                    if (token.IsCancellationRequested) return;
                    if (truncated) text = "[Showing recent output]\n\n" + text;
                    await ShowTextAsync(job.Command, text.Length > 0 ? text : "No output yet.");
                }), "outline"));
                if (running) buttons.Children.Add(Ui.Button("Stop", (_, _) => Run(async () =>
                {
                    if (!token.IsCancellationRequested && await ConfirmAsync("Stop command?",
                        $"Stop {job.Command} (PID {job.Pid}) and its child processes?", "Stop"))
                        await host.StopProcessAsync(id, job.SessionId, token);
                }), "danger"));
                panel.Children.Add(buttons);
            }
            panel.Children.Add(Ui.Label("Activity belongs to this conversation while this agent is open. Changing tool permissions clears it.", "muted"));
        } while (await timer.WaitForNextTickAsync(token));
    }
}
