using System.Text;
using System.Text.Json;
using Hermes.Application;

namespace Hermes.SessionServer;

internal sealed partial class SessionAuthority
{
    readonly Dictionary<string, SideQuestion> _sideQuestions = [];

    sealed class SideQuestion(Viewer viewer, string subscription, string epoch, CancellationToken token)
    {
        internal readonly string Id = "btw_" + Wire.Id();
        internal readonly Viewer Viewer = viewer;
        internal readonly string Subscription = subscription;
        internal readonly string Epoch = epoch;
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        internal Task Completion = Task.CompletedTask;
    }

    bool InteractiveParent(string id) =>
        _registry.State(id).Source is "api" or "cli" or "tui" or "gui" or "oneshot";

    // Admission freezes the committed text snapshot and selected API route. The
    // runtime starts provider work asynchronously, independently of parent turns.
    object AskSide(Viewer viewer, JsonElement p)
    {
        p.Allow("profile", "session_id", "text");
        var id = p.Require("session_id");
        var question = p.Require("text", 4000);
        var state = Mounted(viewer, id);
        if (!InteractiveParent(id)) throw new RpcFault("permission_denied");
        if (Find(id).Archived) throw new RpcFault("session_archived");
        RequireDispatch();
        if (_sideQuestions.Count >= 4 || _sideQuestions.ContainsKey(id)) throw new RpcFault("side_question_busy");
        var side = new SideQuestion(viewer, state.Subscriptions[viewer], state.ReplayEpoch, _stopping.Token);
        Task<string> answer;
        try
        {
            answer = _host.AskApiSideQuestionAsync(id, _workspace, question, side.Stop.Token);
        }
        catch (Exception ex)
        {
            side.Stop.Dispose();
            throw ex switch
            {
                DispatchPausedException => new RpcFault("dispatch_paused"),
                SideQuestionBusyException => new RpcFault("side_question_busy"),
                KeyNotFoundException => new RpcFault("not_found", -32004),
                ArgumentException => new RpcFault("invalid_params"),
                OperationCanceledException => new RpcFault("stopping"),
                _ => new RpcFault("side_question_unavailable")
            };
        }
        _sideQuestions.Add(id, side);
        side.Completion = CompleteSideAsync(state, side, question, answer);
        return new { task_id = side.Id };
    }

    void StopSide(string id, Viewer? viewer = null)
    {
        if (_sideQuestions.TryGetValue(id, out var side) && (viewer == null || viewer == side.Viewer))
            _ = CancelAsync(side.Stop);

        static async Task CancelAsync(CancellationTokenSource stop)
        {
            try { await stop.CancelAsync().ConfigureAwait(false); }
            catch (AggregateException) { } // Provider callbacks cannot prevent revocation.
        }
    }

    async Task CompleteSideAsync(LiveSession state, SideQuestion side, string question, Task<string> answer)
    {
        const string failure = "error: The side question could not be answered.";
        string text;
        try
        {
            text = await answer.ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text) || text.Length > 16_384 || Encoding.UTF8.GetByteCount(text) > 32_768)
                text = failure;
        }
        catch (TimeoutException) { text = "error: The side question timed out."; }
        catch (Exception) { text = failure; }

        lock (_registry.Gate)
        {
            var id = state.Id;
            _sideQuestions.Remove(id);
            using var stop = side.Stop;
            if (_stopping.IsCancellationRequested || stop.IsCancellationRequested || _sessions.GetValueOrDefault(id) != state ||
                state.ReplayEpoch != side.Epoch || state.Subscriptions.GetValueOrDefault(side.Viewer) != side.Subscription)
                return;
            try
            {
                if (_registry.Get(id) is not { Archived: false } chat || !Allowed(chat) || !InteractiveParent(id)) return;
                // Emit would broadcast the private answer, consume a parent sequence
                // and retain a replay copy. Send only to the exact requesting mount.
                side.Viewer.Send(new
                {
                    jsonrpc = "2.0", method = "event",
                    @params = new
                    {
                        type = "btw.complete", session_id = id, replay_epoch = side.Epoch,
                        authority_epoch = Epoch, subscription_id = side.Subscription,
                        payload = new { task_id = side.Id, question, text }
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
