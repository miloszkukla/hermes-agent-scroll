using System.Text;
using System.Text.Json;

namespace Hermes.Gateway;

/// <summary>A detached answer. Never insert its text or question into the parent transcript.</summary>
public sealed record GatewaySideAnswer(string SessionId, string TaskId, string Question, string Text)
{
    public override string ToString() => "Gateway side answer";
}

/// <summary>The request was sent but its acknowledgement or completion could not be verified.</summary>
public sealed class GatewaySideQuestionException : IOException
{
    internal const string Warning = "The remote provider may still be working. Reconnecting will not resubmit the question.";
    public string SessionId { get; }
    public string? TaskId { get; }

    internal GatewaySideQuestionException(string sessionId, string? taskId)
        : base((taskId == null ? "The gateway did not confirm the side question. " :
            "The gateway accepted the side question but its answer was not confirmed. ") + Warning) =>
        (SessionId, TaskId) = (sessionId, taskId);
}

public sealed partial class GatewayClient
{
    readonly Lock _sideGate = new();
    readonly HashSet<SideWait> _sideWaits = [];
    internal TimeSpan SideQuestionTimeout { get; init; } = TimeSpan.FromSeconds(210);

    /// <summary>Null until the owner advertises support or answers a request. Discovery never sends model input.</summary>
    public bool? SupportsSideQuestions => _connection is { IsOpen: true } owner ? Capability(owner.SideQuestions) : null;

    /// <summary>True only for a connected owner advertising per-subscription, private side replies.</summary>
    public bool PrivateSideReplies => _connection is { IsOpen: true, NativeSideQuestions: true, SideQuestions: 1 };

    sealed class SideWait(GatewayConnection connection, SessionState state, string question, CancellationTokenSource deadline)
    {
        internal readonly GatewayConnection Connection = connection;
        internal readonly SessionState Parent = state;
        internal readonly string Question = question;
        internal readonly CancellationTokenSource Deadline = deadline;
        internal readonly TaskCompletionSource<string?> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly Dictionary<string, string?> Early = new(StringComparer.Ordinal);
        internal GatewayBackgroundRequest? Background;
        internal bool CancelSent;
        internal volatile bool OwnerCancelled;
        internal string? TaskId;
        internal long? SentAfter;
    }

    bool CurrentSideParent(SideWait wait) =>
        _connection == wait.Connection && wait.Connection.IsOpen &&
        wait.Parent.ConnectionIdentity == wait.Connection.MountIdentity &&
        (wait.Background == null || wait.Parent.BackgroundMount == wait.Background.Mount) &&
        _sessions.GetValueOrDefault(wait.Parent.Id) == wait.Parent && wait.Parent.RewindBaseline == null &&
        wait.Parent.Owner.InstanceId == InstanceId && wait.Parent.Owner.ProfileId == ProfileId;

    void ObserveSideFence(JsonElement frame)
    {
        if (frame.String("type") != "session.updated" || frame.String("session_id") is not { } id ||
            !_sessions.TryGetValue(id, out var state) || frame.Long("seq") is not > 0) return;
        var data = frame.Get("payload");
        if (frame.String("replay_epoch") == state.Epoch && frame.Long("seq") <= state.Sequence) return;
        if (!MatchesSideOwner(data, state)) return;
        if (data.String("operation") == "rewind" && data.String("session_id") == id ||
            data.Flag("archived") && frame.String("replay_epoch") == state.Epoch && MatchesSideOwner(frame, state))
            RetireSideQuestions(state: state);
    }

    void RetireSideQuestions(GatewayConnection? connection = null, SessionState? state = null)
    {
        lock (_sideGate)
        {
            if (state != null) state.BackgroundMount = null;
            foreach (var wait in _sideWaits.ToArray())
                if (wait.Connection == connection || wait.Parent == state) wait.Deadline.Cancel();
        }
    }

    static bool ValidSideText(string? value, int characters, int bytes)
    {
        if (string.IsNullOrWhiteSpace(value) || !GatewayControlWire.ValidText(value, characters)) return false;
        try { return new UTF8Encoding(false, true).GetByteCount(value) <= bytes; }
        catch (EncoderFallbackException) { return false; }
    }

    static bool RefersToFile(string text)
    {
        // Main expands @file: under the owner's workspace. A plain side question never
        // implicitly reads a local or remote file, or inherits pending composer uploads.
        foreach (var line in text.AsSpan().EnumerateLines())
            if (line.TrimStart().StartsWith("@file:", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static string? SideId(JsonElement data)
    {
        var id = data.String("task_id");
        return id is { Length: > 4 and <= 128 } && id.StartsWith("btw_", StringComparison.Ordinal) &&
            id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? id : null;
    }

    static bool MatchesSideOwner(JsonElement data, SessionState state)
    {
        if (data.ValueKind != JsonValueKind.Object) return false;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in data.EnumerateObject())
            if (keys.Count >= 64 || !keys.Add(field.Name)) return false;
        bool Match(string field, string? expected) => !keys.Contains(field) || expected != null && data.String(field) == expected;
        var owner = state.Owner;
        return Match("session_id", state.Id) && Match("stored_session_id", owner.StoredId) &&
            Match("instance_id", owner.InstanceId) && Match("profile_id", owner.ProfileId) &&
            Match("profile_name", owner.ProfileName) && (Match("profile", owner.ProfileId) || Match("profile", owner.ProfileName)) &&
            Match("replay_epoch", state.Epoch) && Match("subscription_id", state.Subscription) &&
            (!keys.Contains("authority_epoch") || owner.AuthorityEpoch != null && data.Long("authority_epoch") == owner.AuthorityEpoch) &&
            (!keys.Contains("replayed") || data.Get("replayed").ValueKind == JsonValueKind.False);
    }

    // Only the live reader can satisfy a wait. Parent generation is deliberately absent from
    // this check. Unlike a parent approval, an answer may arrive after several new admissions.
    void SideArriving(GatewayConnection connection, JsonElement frame)
    {
        try
        {
            if (frame.String("type") == "background.complete")
            {
                BackgroundArriving(connection, frame);
                return;
            }
            if (frame.String("session_id") is not { } id || !_sessions.TryGetValue(id, out var state) ||
                frame.String("replay_epoch") != state.Epoch || !MatchesSideOwner(frame, state)) return;
            long? sequence = frame.Long("seq");
            if (connection.NativeSideQuestions)
            {
                if (frame.String("subscription_id") != state.Subscription ||
                    frame.Long("authority_epoch") != state.Owner.AuthorityEpoch) return;
            }
            else if (sequence is not > 0) return;
            var payload = frame.Get("payload");
            if (!MatchesSideOwner(payload, state) || SideId(payload) is not { } task ||
                frame.TryGetProperty("task_id", out _) && SideId(frame) != task ||
                payload.String("question") is not { } question) return;
            lock (_sideGate)
            {
                foreach (var wait in _sideWaits)
                {
                    if (wait.Background != null || wait.Connection != connection || wait.Parent != state || !CurrentSideParent(wait) ||
                        wait.SentAfter == null || sequence <= wait.SentAfter || wait.Question != question ||
                        wait.TaskId != null && wait.TaskId != task) continue;
                    var text = payload.String("text");
                    if (!ValidSideText(text, 16384, 32768) || text!.TrimStart().StartsWith("error:", StringComparison.OrdinalIgnoreCase) ||
                        payload.Flag("silent")) text = null;
                    if (wait.TaskId == task) wait.Answer.TrySetResult(text);
                    // An event can win the race with its RPC reply. Store bounded candidates
                    // privately until the owner acknowledges the exact task ID.
                    else if (wait.Early.Count < 8) wait.Early.TryAdd(task, text);
                }
            }
        }
        catch (InvalidOperationException) { } // An invalid optional event cannot end the parent stream.
    }

    /// <summary>Ask the connected owner over a snapshot of a mounted conversation. Cancellation
    /// stops the local wait. The owner has no cancellation or retry protocol for prompt.btw.</summary>
    public async Task<GatewaySideAnswer> AskSideQuestionAsync(string sessionId, string question,
        CancellationToken cancellationToken = default)
    {
        if (!SubagentWire.ValidId(sessionId)) throw new ArgumentException("Invalid gateway session ID.", nameof(sessionId));
        if (!ValidSideText(question, 4000, 8192) || RefersToFile(question))
            throw new ArgumentException("Supply a plain side question without file references, up to 4,000 characters and 8,192 UTF-8 bytes.", nameof(question));
        cancellationToken.ThrowIfCancellationRequested();
        var connection = Connection;
        var state = Session(sessionId);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(SideQuestionTimeout);
        var wait = new SideWait(connection, state, question, deadline);
        lock (_sideGate)
        {
            if (_sideWaits.Count >= 16) throw new InvalidOperationException("Wait for a pending side question to finish.");
            _sideWaits.Add(wait);
        }

        void BeforeSend()
        {
            lock (_sideGate)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (!CurrentSideParent(wait)) throw new InvalidOperationException("The selected conversation changed.");
                wait.SentAfter = Volatile.Read(ref state.Sequence);
            }
        }

        try
        {
            var receipt = await connection.RequestAsync("prompt.btw", new { session_id = sessionId, text = question },
                deadline.Token, BeforeSend).ConfigureAwait(false);
            if (!MatchesSideOwner(receipt, state) || SideId(receipt) is not { } task ||
                receipt.TryGetProperty("question", out _) && receipt.String("question") != question)
                throw new InvalidDataException();
            lock (_sideGate)
            {
                if (state.SideTasks.Contains(task)) throw new InvalidDataException();
                if (state.SideTasks.Count == 256) state.SideTasks.Dequeue();
                state.SideTasks.Enqueue(task);
                wait.TaskId = task;
                connection.SideQuestions = 1;
                if (!CurrentSideParent(wait)) throw new IOException();
                if (wait.Early.TryGetValue(task, out var early)) wait.Answer.TrySetResult(early);
                wait.Early.Clear();
            }
            var answer = await wait.Answer.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            if (!CurrentSideParent(wait)) throw new IOException();
            if (answer == null) throw new InvalidOperationException("The gateway could not answer this side question.");
            return new(sessionId, task, question, answer);
        }
        catch (GatewayRpcException error) when (error.Code == -32601)
        {
            connection.SideQuestions = -1;
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && wait.SentAfter != null)
        {
            throw new OperationCanceledException("Stopped waiting for a side answer. " +
                GatewaySideQuestionException.Warning, cancellationToken);
        }
        catch (Exception ex) when (wait.SentAfter != null && ex is IOException or InvalidDataException or TimeoutException or OperationCanceledException)
        {
            throw new GatewaySideQuestionException(sessionId, wait.TaskId);
        }
        finally
        {
            lock (_sideGate) _sideWaits.Remove(wait);
        }
    }
}
