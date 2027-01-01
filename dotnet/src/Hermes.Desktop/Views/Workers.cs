using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Hermes.Application;
using Hermes.Desktop.ViewModels;
using Hermes.Gateway;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal Task ShowWorkersAsync()
    {
        if (OpenInspector("Subagents") is not { } panel) return Task.CompletedTask;
        var chat = _current;
        if (chat.Id is not { } id || chat.IsGroup || chat.ApiManaged || chat.RunsLocalModel || chat.Removed)
        {
            panel.Children.Add(Ui.Label(chat.ApiManaged ? "Open this conversation on its gateway to inspect subagents." :
                "Choose a saved agent conversation first.", "muted"));
            return Task.CompletedTask;
        }
        var view = new WorkerPanel(this, panel, chat, id, _host, _gateway, _inspectorStop!.Token);
        Run(view.WatchAsync);
        return Task.CompletedTask;
    }

    private sealed record WorkerRow(string Key, string Name, string Label, string Status, string Detail, string? Summary,
        bool Active = false, bool Steer = false, bool Stop = false, bool Transcript = false);

    private sealed partial class WorkerPanel(MainWindow window, StackPanel panel, ChatViewModel chat, string id,
        AgentHost host, GatewayClient? gateway, CancellationToken token)
    {
        private readonly TextBlock _count = Ui.Label("Checking…", "signal");
        private readonly TextBlock _note = Ui.Label("", "muted");
        private readonly StackPanel _list = new() { Spacing = 12 };
        private IReadOnlyList<WorkerRow> _rows = [];
        private int _limit = 12;
        private bool _refresh = true;
        private bool _acting;
        private long _action;
        private bool Current => !token.IsCancellationRequested && !window._closing && window._current == chat &&
            chat.Id == id && !chat.Removed && host == window._host && gateway == window._gateway && chat.Remote == (gateway != null);

        internal async Task WatchAsync()
        {
            panel.Children.Add(Ui.Columns(_count, Ui.Button("Refresh", (_, _) => _refresh = true, "compact"), "*,Auto"));
            panel.Children.Add(Ui.Label(gateway == null ?
                "Read-only tasks from this chat. Only the window running a task can steer or stop it." :
                "The connected owner runs these tasks. Open a transcript or live log to request its contents.", "muted"));
            _note.IsVisible = false;
            panel.Children.Add(_note);
            panel.Children.Add(_list);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            bool active = false;
            long sequence = -1;
            long revision = -1;
            bool failed = false;
            do
            {
                if (!Current) return;
                if (!window.IsVisible || window.WindowState == WindowState.Minimized || _acting) continue;
                bool running = chat.Busy || chat.WorkingElsewhere;
                if (!_refresh && (failed || !active && !running) && sequence == chat.LastSequence && revision == chat.WorkerVersion) continue;
                bool force = _refresh || revision != chat.WorkerVersion;
                _refresh = false;
                active = running;
                sequence = chat.LastSequence;
                revision = chat.WorkerVersion;
                try
                {
                    if (gateway?.SupportsSubagents == false) { Unavailable(); return; }
                    var rows = gateway == null ? await Task.Run(LocalRows, token) : await RemoteRowsAsync(gateway);
                    if (!Current) return;
                    if (revision != chat.WorkerVersion || _acting) { _refresh = true; continue; }
                    if (failed) Note("");
                    failed = false;
                    active |= rows.Any(row => row.Active);
                    if (force || !_rows.SequenceEqual(rows)) Draw(rows);
                }
                catch (GatewayRpcException ex) when (ex.Code == -32601 || ex.Message == "unsupported_projection")
                {
                    if (Current) Unavailable();
                    return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (!Current) return;
                    _rows = [];
                    _list.Children.Clear();
                    _count.Text = "Unavailable";
                    Note(gateway == null ? Ui.Error(ex) : "Could not read the current roster. Check the connection and refresh.");
                    active = false;
                    failed = true;
                    if (gateway != null && !gateway.IsConnected) return;
                }
            } while (await timer.WaitForNextTickAsync(token));
        }

        private void Unavailable()
        {
            panel.Children.Clear();
            panel.Children.Add(Ui.Label("This gateway does not offer a subagent list for the current conversation.", "muted"));
        }

        private void Note(string message)
        {
            _note.Text = message;
            _note.IsVisible = message.Length > 0;
        }

        private static string Clean(string? value, int length = 200)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            string text = Plain(value).ReplaceLineEndings(" ").Trim();
            if (text.Length <= length) return text;
            int end = char.IsHighSurrogate(text[length - 1]) ? length - 1 : length;
            return text[..end] + "…";
        }

        private static string Stamp(string id) => id[..Math.Min(id.Length, 8)];

        private IReadOnlyList<WorkerRow> LocalRows()
        {
            var workers = host.Workers(id);
            var results = host.WorkerOutcomes(id);
            var rows = new List<WorkerRow>();
            foreach (var worker in workers)
            {
                var outcome = results.FirstOrDefault(entry => entry.Id == worker.Id);
                bool active = worker.State is WorkerState.Running or WorkerState.Stopping;
                var detail = $"{Clean(worker.Model, 80)}   ·   {worker.StartedAt.ToLocalTime():t}";
                var usage = worker.Usage;
                if (usage.InputTokens + usage.OutputTokens > 0) detail += $"   ·   {usage.InputTokens + usage.OutputTokens:N0} tokens";
                if (worker.Activity.LastOrDefault() is { } recent) detail += "\n" + Clean(recent.Text);
                rows.Add(new(worker.Id, $"Task {worker.Index}  ·  {Stamp(worker.Id)}", Clean(worker.Goal),
                    worker.State.ToString(), detail, outcome?.Summary, active, worker.CanSteer, worker.State == WorkerState.Running));
            }
            foreach (var outcome in results)
            {
                if (workers.Any(w => w.Id == outcome.Id)) continue;
                bool elsewhere = outcome.Status == WorkerStatus.Running;
                rows.Add(new(outcome.Id, $"Task {outcome.Number}  ·  {Stamp(outcome.Id)}", "",
                    elsewhere ? "Other client" : outcome.Status.ToString(),
                    outcome.StartedAt.ToLocalTime().ToString("g"), outcome.Summary, elsewhere));
            }
            return rows;
        }

        private IReadOnlyDictionary<string, GatewaySubagent> _handles = new Dictionary<string, GatewaySubagent>();

        private async Task<IReadOnlyList<WorkerRow>> RemoteRowsAsync(GatewayClient owner)
        {
            var snapshot = await owner.ListSubagentsAsync(id, token);
            var rows = new List<WorkerRow>();
            var live = snapshot.Subagents.ToDictionary(w => w.SubagentId, StringComparer.Ordinal);
            var seen = new HashSet<(string Batch, int Index)>();
            foreach (var worker in live.Values)
            {
                if (worker.DelegationId is { } batch && worker.TaskIndex is { } index) seen.Add((batch, index));
                string name = worker.TaskIndex is { } number ? $"Task {number + 1}  ·  " : "Task  ·  ";
                var detail = string.Join("   ·   ", new[] { Clean(worker.Model, 80), worker.StartedAt?.ToLocalTime().ToString("t"),
                    Ui.Quantity(worker.ToolCount, "tool call"), Clean(worker.LastTool) }.Where(s => !string.IsNullOrEmpty(s)));
                rows.Add(new(worker.SubagentId, name + Stamp(worker.SubagentId), Clean(worker.Goal), Clean(worker.Status, 32),
                    detail, null, worker.CanInterrupt, worker.CanSteer, worker.CanInterrupt, worker.ChildSessionId != null));
            }
            foreach (var failed in snapshot.Delegations)
            {
                if (!seen.Add((failed.DelegationId, failed.TaskIndex))) continue;
                rows.Add(new($"{failed.DelegationId}/{failed.TaskIndex}", $"Task {failed.TaskIndex + 1}  ·  {Stamp(failed.DelegationId)}",
                    Clean(failed.Goal), Clean(failed.Status, 32), Clean(failed.Error), null));
            }
            foreach (var outcome in snapshot.Outcomes)
            {
                if (!seen.Add((outcome.DelegationId, outcome.TaskIndex))) continue;
                rows.Add(new(outcome.SubagentId ?? $"{outcome.DelegationId}/{outcome.TaskIndex}",
                    $"Task {outcome.TaskIndex + 1}  ·  {Stamp(outcome.SubagentId ?? outcome.DelegationId)}", "",
                    Clean(outcome.Status, 32), "", null, Transcript: outcome.SubagentId != null));
            }
            _handles = live;
            return rows;
        }

        private void Draw(IReadOnlyList<WorkerRow> rows)
        {
            _rows = rows;
            _list.Children.Clear();
            int live = rows.Count(row => row.Active);
            _count.Text = $"{live} ACTIVE   ·   {rows.Count - live} FINISHED";
            if (rows.Count == 0)
                _list.Children.Add(Ui.Label("No delegated tasks in this conversation yet.", "muted"));
            foreach (var row in rows.Take(_limit))
            {
                var task = Ui.Label(row.Name, "signal");
                var status = Ui.Label(row.Status, "section");
                _list.Children.Add(new Separator());
                _list.Children.Add(Ui.Columns(task, status, "*,Auto"));
                if (row.Label.Length > 0) _list.Children.Add(Ui.Label(row.Label));
                if (row.Detail.Length > 0) _list.Children.Add(Ui.Label(row.Detail, "muted"));
                if (row.Summary != null) _list.Children.Add(Ui.Label(Clean(row.Summary, 155)));
                var controls = new WrapPanel { Orientation = Orientation.Horizontal };
                void Add(string title, Func<Task> action, string style = "outline")
                {
                    var button = Ui.Button(title, (_, _) => window.Run(() => ActionAsync(action)), style);
                    button.Margin = new Thickness(0, 0, 5, 5);
                    controls.Children.Add(button);
                }
                _handles.TryGetValue(row.Key, out var handle);
                if (gateway == null) Add("Details", () => LocalDetailsAsync(row));
                if (row.Transcript) Add("Transcript", () => TranscriptAsync(row));
                if (handle != null && row.Active) Add("Live log", () => TailAsync(handle));
                if (row.Steer) Add("Steer", () => SteerAsync(row, handle));
                if (row.Stop) Add("Stop", () => StopAsync(row, handle), "danger");
                if (controls.Children.Count != 0) _list.Children.Add(controls);
            }
            if (rows.Count > _limit)
                _list.Children.Add(Ui.Button("Show more", (_, _) => { _limit += 12; Draw(_rows); }, "outline"));
        }
    }
}
