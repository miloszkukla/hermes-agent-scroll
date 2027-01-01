using System.Text;
using System.Text.Json;
using Hermes.Application;

namespace Hermes.SessionServer;

internal sealed partial class SessionAuthority
{
    readonly Dictionary<string, SideTask> _sideQuestions = [];
    readonly Dictionary<string, SideTask> _background = [];

    sealed class SideTask(Viewer viewer, string subscription, string epoch, string? mode, CancellationToken token)
    {
        internal readonly string Nonce = Wire.Id();
        internal string Id => (Mode == null ? "btw_" : "bg_") + Nonce;
        internal readonly string? Mode = mode;
        internal readonly Viewer Viewer = viewer;
        internal readonly string Subscription = subscription;
        internal readonly string Epoch = epoch;
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        internal Task Completion = Task.CompletedTask;
    }

    bool InteractiveParent(string id) =>
        _registry.State(id).Source is "api" or "cli" or "tui" or "gui" or "oneshot";

    object AskSide(Viewer viewer, JsonElement p)
    {
        p.Allow("profile", "session_id", "text");
        return AdmitSide(viewer, p, null);
    }

    static bool LocalFilesAvailable(AgentHost host) =>
        host.Settings is { Ssh: null, Docker: null } settings && settings.Allows(Toolset.Files);

    object Background(Viewer viewer, JsonElement p)
    {
        p.Allow("profile", "session_id", "text", "mode", "subscription_id");
        var mode = p.TryGetProperty("mode", out _) ? p.Require("mode") : "background";
        if (mode is not ("background" or "review")) throw new RpcFault("invalid_params");
        return AdmitSide(viewer, p, mode);
    }

    object CancelBackground(Viewer viewer, JsonElement p)
    {
        p.Allow("profile", "session_id", "task_id", "subscription_id");
        var id = p.Require("session_id");
        var task = p.Require("task_id");
        var state = Mounted(viewer, id);
        if (!_background.TryGetValue(id, out var side) || side.Viewer != viewer || side.Id != task ||
            side.Epoch != state.ReplayEpoch || side.Subscription != state.Subscriptions[viewer] ||
            p.TryGetProperty("subscription_id", out _) && p.Text("subscription_id") != side.Subscription ||
            side.Stop.IsCancellationRequested)
            throw new RpcFault("not_found", -32004);
        _ = CancelSideAsync(side.Stop);
        return new { task_id = task, cancelled = true };
    }

    // Admission freezes the selected API route and any committed text snapshot.
    // These tasks never take a parent turn claim, advance a queue or emit replay.
    object AdmitSide(Viewer viewer, JsonElement p, string? mode)
    {
        var id = p.Require("session_id");
        var question = mode == "review" ? p.Text("text", 4000) ?? throw new RpcFault("invalid_params") :
            p.Require("text", 4000);
        var state = Mounted(viewer, id);
        if (p.TryGetProperty("subscription_id", out _) && p.Text("subscription_id") != state.Subscriptions[viewer])
            throw new RpcFault("not_attached");
        if (!InteractiveParent(id)) throw new RpcFault("permission_denied");
        if (Find(id).Archived) throw new RpcFault("session_archived");
        RequireKnown(state);
        RequireDispatch();
        var ledger = mode == null ? _sideQuestions : _background;
        if (ledger.Count >= 4 || ledger.ContainsKey(id))
            throw new RpcFault(mode == null ? "side_question_busy" : "background_busy");
        if (mode != null && !BackgroundAvailable()) throw new RpcFault("background_unavailable");
        var side = new SideTask(viewer, state.Subscriptions[viewer], state.ReplayEpoch, mode, _stopping.Token);
        Task<string> answer;
        try
        {
            answer = mode == null ? _host.AskApiSideQuestionAsync(id, _workspace, question, side.Stop.Token) :
                _host.RunApiBackgroundAsync(id, _workspace!, question, mode == "review", side.Nonce, side.Stop.Token, _backgroundWorkspace);
        }
        catch (Exception ex)
        {
            side.Stop.Dispose();
            throw ex switch
            {
                DispatchPausedException => new RpcFault("dispatch_paused"),
                SideQuestionBusyException => new RpcFault("side_question_busy"),
                SideJobBusyException => new RpcFault("background_busy"),
                KeyNotFoundException => new RpcFault("not_found", -32004),
                ArgumentException => new RpcFault("invalid_params"),
                OperationCanceledException => new RpcFault("stopping"),
                _ => new RpcFault(mode == null ? "side_question_unavailable" : "background_unavailable")
            };
        }
        ledger.Add(id, side);
        side.Completion = CompleteSideAsync(state, side, question, answer);
        return mode == null ? new { task_id = side.Id } : new { task_id = side.Id, mode };
    }

    bool BackgroundAvailable()
    {
        if (_backgroundWorkspace == null || !LocalFilesAvailable(_host)) return false;
        try { _backgroundWorkspace.Check(); return true; }
        catch (InvalidOperationException) { return false; }
    }

    void StopSide(string id, Viewer? viewer = null)
    {
        if (_sideQuestions.TryGetValue(id, out var question) && (viewer == null || viewer == question.Viewer))
            _ = CancelSideAsync(question.Stop);
        if (_background.TryGetValue(id, out var task) && (viewer == null || viewer == task.Viewer))
            _ = CancelSideAsync(task.Stop);
    }

    static async Task CancelSideAsync(CancellationTokenSource stop)
    {
        try { await stop.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException) { } // Provider callbacks cannot prevent revocation.
    }

    async Task CompleteSideAsync(LiveSession state, SideTask side, string question, Task<string> answer)
    {
        var background = side.Mode != null;
        var failure = background ? "error: The background task could not finish." : "error: The side question could not be answered.";
        string text;
        try
        {
            text = await answer.ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text) || text.Length > 16_384 || Encoding.UTF8.GetByteCount(text) > 32_768)
                text = failure;
        }
        catch (TimeoutException) { text = background ? "error: The background task timed out." : "error: The side question timed out."; }
        catch (Exception) { text = failure; }

        lock (_registry.Gate)
        {
            var id = state.Id;
            (background ? _background : _sideQuestions).Remove(id);
            using var stop = side.Stop;
            if (_stopping.IsCancellationRequested || stop.IsCancellationRequested || _sessions.GetValueOrDefault(id) != state ||
                state.ReplayEpoch != side.Epoch || state.Subscriptions.GetValueOrDefault(side.Viewer) != side.Subscription)
                return;
            try
            {
                if (_registry.Get(id) is not { Archived: false } chat || !Allowed(chat) || !InteractiveParent(id)) return;
                if (background && !BackgroundAvailable()) text = failure;
                // Emit would broadcast the private answer, consume a parent sequence
                // and retain a replay copy. Send only to the exact requesting mount.
                object payload = background ? new { task_id = side.Id, mode = side.Mode, text } :
                    new { task_id = side.Id, question, text };
                side.Viewer.Send(new
                {
                    jsonrpc = "2.0", method = "event",
                    @params = new
                    {
                        type = background ? "background.complete" : "btw.complete", session_id = id, replay_epoch = side.Epoch,
                        authority_epoch = Epoch, subscription_id = side.Subscription,
                        payload
                    }
                });
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or
                ObjectDisposedException or System.Net.WebSockets.WebSocketException)
            {
                // A failed access check or expired viewer cannot receive a delayed answer.
            }
        }
    }
}
