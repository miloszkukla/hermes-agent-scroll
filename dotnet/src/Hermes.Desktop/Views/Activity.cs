using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Hermes.Application;
using Hermes.Desktop.ViewModels;
using Hermes.Gateway;
using Hermes.Tools;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private void Activity(object? sender, RoutedEventArgs e) => Run(ShowActivityAsync);

    internal Task ShowActivityAsync()
    {
        if (OpenInspector("Chat activity") is not { } panel) return Task.CompletedTask;
        if (_current.Remote)
        {
            _remoteCards = new StackPanel { Spacing = 10 };
            _remoteActivity = new StackPanel { Spacing = 10 };
            panel.Children.Add(_remoteCards);
            panel.Children.Add(_remoteActivity);
            SetRemotePlan(_current, _current.RemotePlan);
            return LoadRemoteControlsAsync(_current);
        }
        if (_current.Id is not { } id)
        {
            panel.Children.Add(Ui.Label("Start a conversation to see its plan and background commands here.", "muted"));
            return Task.CompletedTask;
        }
        var stop = _inspectorStop!.Token;
        var host = _host;
        panel.Children.Add(Ui.Label("Loading activity…", "muted"));
        Run(() => WatchAsync(host, id, panel, stop));
        return Task.CompletedTask;
    }

    private StackPanel? _remoteActivity;
    private StackPanel? _remoteCards;

    private void SetRemotePlan(ChatViewModel chat, GatewayTodoState? plan)
    {
        chat.RemotePlan = plan;
        if (_current != chat || _remoteActivity is not { } panel) return;
        DrawPlan(panel, plan?.Todos.Select(t => new PlanEntry(t.Id, t.Content, t.Status, t.Parent)).ToArray() ?? []);
        panel.Children.Add(Ui.Button("Subagent activity", (_, _) => Run(ShowWorkersAsync), "outline"));
        panel.Children.Add(Ui.Button("Background tasks and reviews", (_, _) => Run(() => ShowBackgroundAsync()), "outline"));
        panel.Children.Add(Ui.Button("Ask a side question", (_, _) => Run(() => OpenSideQuestionAsync(chat)), "outline"));
        panel.Children.Add(new Separator());
        panel.Children.Add(Ui.Label("The connected gateway supplies the plan and manages background commands.", "muted"));
    }

    private static void DrawPlan(StackPanel panel, IReadOnlyList<PlanEntry> plan)
    {
        panel.Children.Clear();
        panel.Children.Add(Ui.Label("Session plan", "section"));
        if (plan.Count == 0) panel.Children.Add(Ui.Label("No plan in this session.", "muted"));
        else
        {
            var completed = plan.Count(t => t.Status == "completed");
            panel.Children.Add(Ui.Label($"{completed} OF {plan.Count} COMPLETED", "signal"));
            panel.Children.Add(new ProgressBar { Maximum = plan.Count, Value = completed, Height = 4 });
            foreach (var task in plan)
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
            DrawPlan(panel, snapshot.Plan);
            if (!_current.ApiManaged && !_current.RunsLocalModel)
            {
                panel.Children.Add(Ui.Button("Subagent activity", (_, _) => Run(ShowWorkersAsync), "outline"));
                panel.Children.Add(Ui.Button("Background tasks and reviews", (_, _) => Run(() => ShowBackgroundAsync()), "outline"));
                panel.Children.Add(Ui.Button("Ask a side question", (_, _) => Run(() => OpenSideQuestionAsync(_current)), "outline"));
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
            panel.Children.Add(Ui.Label("Plans are saved with the conversation. Background commands belong to this window and stop when you close it or change tool permissions.", "muted"));
        } while (await timer.WaitForNextTickAsync(token));
    }
}
