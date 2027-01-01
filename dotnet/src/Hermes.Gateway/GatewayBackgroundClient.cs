using System.Globalization;
using System.Text.Json;

namespace Hermes.Gateway;

public sealed partial class GatewayClient
{
    internal TimeSpan BackgroundTimeout { get; init; } = TimeSpan.FromSeconds(330);

    /// <summary>Main has no read-only discovery verb. Null means availability is still unknown.</summary>
    public bool? SupportsBackgroundTasks => _connection is { IsOpen: true } owner ? Capability(owner.BackgroundTasks) : null;
    public bool PrivateBackgroundReplies => _connection is { IsOpen: true, NativeBackground: true, BackgroundTasks: 1 };
    public bool SupportsBackgroundReview => PrivateBackgroundReplies && _connection?.NativeReview == true;

    static InvalidOperationException ChangedBackground() =>
        new("The selected conversation or task changed. Review it again before starting or stopping work.");

    static NotSupportedException BackgroundUnavailable() =>
        new("This gateway does not support background tasks for this conversation.");

    void SuspendBackground(GatewayConnection connection, string sessionId)
    {
        lock (_sideGate)
        {
            if (!_sessions.TryGetValue(sessionId, out var state) || state.ConnectionIdentity != connection.MountIdentity) return;
            state.BackgroundMount = null;
            foreach (var wait in _sideWaits.ToArray())
                if (wait.Parent == state && wait.Background != null) wait.Deadline.Cancel();
        }
    }

    static bool HiddenFormatting(string value) =>
        value.Any(c => char.GetUnicodeCategory(c) is UnicodeCategory.Format or
            UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);

    static bool DisplaySafe(string value) => !value.Any(char.IsControl) && !HiddenFormatting(value);

    static bool BackgroundReference(string text)
    {
        for (int at = text.IndexOf('@'); at >= 0; at = text.IndexOf('@', at + 1))
        {
            if (at > 0 && (text[at - 1] is '_' or '/' or '\\' || char.IsLetterOrDigit(text[at - 1]))) continue;
            var suffix = text.AsSpan(at + 1);
            if (suffix.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ||
                suffix.StartsWith("folder:", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Captures the mounted owner without making an RPC. On main, the agent can use the owner's tools,
    /// store its own conversation and broadcast the result to all subscribed viewers.</summary>
    public GatewayBackgroundRequest PrepareBackground(string sessionId, string text, bool review = false)
    {
        if (!SubagentWire.ValidId(sessionId) || !DisplaySafe(sessionId))
            throw new ArgumentException("Invalid gateway session ID.", nameof(sessionId));
        ArgumentNullException.ThrowIfNull(text);
        if (!(review && text.Length == 0) &&
            (!ValidSideText(text, 4000, 8192) || BackgroundReference(text) || HiddenFormatting(text)))
            throw new ArgumentException("Supply plain text without file or folder references, up to 4,000 characters and 8,192 UTF-8 bytes.", nameof(text));
        var connection = Connection;
        var state = Session(sessionId);
        if (review && !connection.NativeReview)
            throw new NotSupportedException("This gateway does not advertise private workspace reviews.");
        if (connection.BackgroundTasks < 0) throw BackgroundUnavailable();
        var workspace = state.Workspace is { Length: > 0 and <= 4096 } path && !string.IsNullOrWhiteSpace(path) &&
            DisplaySafe(path) && !path.Contains("://", StringComparison.Ordinal) ? path : null;
        if (connection.NativeBackground && (workspace == null || state.Owner.AuthorityEpoch == null ||
            state.Source is not ("cli" or "gui" or "tui" or "oneshot" or "api")))
            throw new NotSupportedException("Native background work requires a mounted, approved workspace conversation.");
        var endpoint = _local is SshGateway ssh
            ? "SSH " + ssh.Target + (ssh.Port == null ? "" : ":" + ssh.Port)
            : _endpoint?.GetLeftPart(UriPartial.Authority);
        var scope = state.Owner.Scope[..12];
        var profile = state.Owner.ProfileName ?? state.Owner.ProfileId;
        if (profile.Length is 0 or > 64 || !profile.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            profile = "Profile " + scope;
        lock (_sideGate)
        {
            if (endpoint == null || connection != _connection || !connection.IsOpen ||
                _sessions.GetValueOrDefault(state.Id) != state || state.ConnectionIdentity != connection.MountIdentity ||
                state.BackgroundMount == null || state.RewindBaseline != null ||
                state.Owner.InstanceId != InstanceId || state.Owner.ProfileId != ProfileId)
                throw ChangedBackground();
            return new(sessionId, text, endpoint, profile, scope, workspace, review, connection.NativeBackground,
                connection.MountIdentity, state.BackgroundMount);
        }
    }

    static string? BackgroundId(JsonElement data, bool native)
    {
        var id = data.String("task_id");
        return id != null && id.Length == (native ? 35 : 9) && id.StartsWith("bg_", StringComparison.Ordinal) &&
            id.AsSpan(3).IndexOfAnyExcept("0123456789abcdef") < 0 ? id : null;
    }

    // Main broadcasts a sequenced event with no copy of the input. Only the exact acknowledged
    // task ID may take a result. Native replies are unsequenced and private to one subscription.
    void BackgroundArriving(GatewayConnection connection, JsonElement frame)
    {
        if (frame.String("session_id") is not { } id || !_sessions.TryGetValue(id, out var state) ||
            state.ConnectionIdentity != connection.MountIdentity || frame.String("replay_epoch") != state.Epoch ||
            !MatchesSideOwner(frame, state)) return;
        var native = connection.NativeBackground;
        var sequence = frame.Long("seq");
        if (native)
        {
            if (frame.TryGetProperty("seq", out _) || frame.String("subscription_id") != state.Subscription ||
                state.Owner.AuthorityEpoch == null || frame.Long("authority_epoch") != state.Owner.AuthorityEpoch) return;
        }
        else if (sequence is not > 0) return;
        var data = frame.Get("payload");
        if (!MatchesSideOwner(data, state) || BackgroundId(data, native) is not { } task ||
            frame.TryGetProperty("task_id", out _) && BackgroundId(frame, native) != task) return;
        lock (_sideGate)
        {
            if (sequence != null)
            {
                if (sequence <= state.BackgroundSequence || sequence <= Volatile.Read(ref state.Sequence)) return;
                state.BackgroundSequence = sequence.Value;
            }
            foreach (var wait in _sideWaits)
            {
                if (wait.Background is not { } request || wait.Connection != connection || wait.Parent != state ||
                    !CurrentSideParent(wait) || wait.SentAfter == null || sequence <= wait.SentAfter ||
                    wait.TaskId != null && wait.TaskId != task || !MatchesBackgroundMode(data, request)) continue;
                var text = data.String("text");
                if (data.Get("silent").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False or JsonValueKind.True) ||
                    text == null) text = null;
                else if (data.Flag("silent")) text = string.Empty;
                else if (!ValidSideText(text, 16384, 32768) || HiddenFormatting(text) ||
                    text.TrimStart().StartsWith("error:", StringComparison.OrdinalIgnoreCase))
                    text = null;
                if (wait.TaskId == task) wait.Answer.TrySetResult(text);
                else if (wait.Early.Count < 8 && !wait.Early.TryAdd(task, text) && wait.Early[task] != text)
                    wait.Early[task] = null;
            }
        }
    }

    static bool MatchesBackgroundMode(JsonElement data, GatewayBackgroundRequest request) =>
        request.PrivateReply ? data.String("mode") == request.Mode : !data.TryGetProperty("mode", out _);

    /// <summary>Send the explicitly approved request once. Cancelling this token abandons the local wait only.
    /// Use CancelBackgroundAsync to request a remote stop when the private owner supports it.</summary>
    public async Task<GatewayBackgroundAnswer> RunBackgroundAsync(GatewayBackgroundRequest reviewed,
        CancellationToken cancellationToken = default, Action<string>? admitted = null)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        cancellationToken.ThrowIfCancellationRequested();
        var connection = Connection;
        var state = Session(reviewed.SessionId);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(BackgroundTimeout);
        var wait = new SideWait(connection, state, reviewed.Text, deadline) { Background = reviewed };
        void Check()
        {
            if (reviewed.Sent || reviewed.Connection != connection.MountIdentity ||
                reviewed.PrivateReply != connection.NativeBackground || !CurrentSideParent(wait))
                throw ChangedBackground();
            if (connection.BackgroundTasks < 0) throw BackgroundUnavailable();
        }
        lock (_sideGate)
        {
            Check();
            if (_sideWaits.Count >= 16) throw new InvalidOperationException("Wait for a pending side task to finish.");
            _sideWaits.Add(wait);
        }
        void BeforeSend()
        {
            lock (_sideGate)
            {
                deadline.Token.ThrowIfCancellationRequested();
                Check();
                reviewed.Sent = true;
                wait.SentAfter = Math.Max(Volatile.Read(ref state.Sequence), state.BackgroundSequence);
            }
        }

        try
        {
            var receipt = await connection.RequestAsync("prompt.background", new
            {
                session_id = reviewed.SessionId, text = reviewed.Text,
                subscription_id = reviewed.PrivateReply ? state.Subscription : null,
                mode = reviewed.PrivateReply ? reviewed.Mode : null
            }, deadline.Token, BeforeSend).ConfigureAwait(false);
            if (!MatchesSideOwner(receipt, state) || !MatchesBackgroundMode(receipt, reviewed) ||
                BackgroundId(receipt, reviewed.PrivateReply) is not { } task) throw new InvalidDataException();
            lock (_sideGate)
            {
                if (state.SideTasks.Contains(task)) throw new InvalidDataException();
                if (state.SideTasks.Count == 256) state.SideTasks.Dequeue();
                state.SideTasks.Enqueue(task);
                wait.TaskId = task;
                connection.BackgroundTasks = 1;
                if (!CurrentSideParent(wait)) throw new IOException();
                if (wait.Early.TryGetValue(task, out var early)) wait.Answer.TrySetResult(early);
                wait.Early.Clear();
            }
            deadline.Token.ThrowIfCancellationRequested();
            try { admitted?.Invoke(task); }
            catch (Exception) { throw new GatewayBackgroundException(reviewed.SessionId, task); }
            var text = await wait.Answer.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            if (!CurrentSideParent(wait)) throw new IOException();
            if (text == null) throw new InvalidOperationException("The gateway returned an error or an invalid background result.");
            return new(reviewed.SessionId, task, text, text.Length == 0, reviewed.Review, reviewed.PrivateReply);
        }
        catch (GatewayRpcException error) when (error.Code == -32601)
        {
            connection.BackgroundTasks = -1;
            throw BackgroundUnavailable();
        }
        catch (OperationCanceledException) when (wait.OwnerCancelled)
        {
            throw new OperationCanceledException("The native gateway confirmed cancellation of the background task.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && wait.SentAfter != null)
        {
            throw new OperationCanceledException("Stopped waiting for the background result. " +
                GatewayBackgroundException.Warning, cancellationToken);
        }
        catch (Exception ex) when (wait.SentAfter != null && ex is IOException or InvalidDataException or TimeoutException or OperationCanceledException)
        {
            throw new GatewayBackgroundException(reviewed.SessionId, wait.TaskId);
        }
        finally
        {
            lock (_sideGate) _sideWaits.Remove(wait);
        }
    }

    /// <summary>Stop this request's admitted native task on its original subscription. Never interrupts the parent.</summary>
    public async Task<bool> CancelBackgroundAsync(GatewayBackgroundRequest reviewed, string taskId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        if (!reviewed.CanCancel)
            throw new NotSupportedException("This gateway cannot stop a background task. Stop waiting locally instead.");
        cancellationToken.ThrowIfCancellationRequested();
        SideWait wait;
        lock (_sideGate)
        {
            wait = _sideWaits.FirstOrDefault(w => w.Background == reviewed && w.TaskId == taskId) ?? throw ChangedBackground();
        }
        bool sent = false;
        void BeforeSend()
        {
            lock (_sideGate)
            {
                if (wait.CancelSent || !_sideWaits.Contains(wait) || !CurrentSideParent(wait) ||
                    wait.Deadline.IsCancellationRequested || wait.Answer.Task.IsCompleted) throw ChangedBackground();
                sent = wait.CancelSent = true;
            }
        }
        try
        {
            var reply = await wait.Connection.RequestAsync("prompt.cancel_background", new
            {
                session_id = reviewed.SessionId, task_id = taskId, subscription_id = wait.Parent.Subscription
            }, cancellationToken, BeforeSend).ConfigureAwait(false);
            if (!MatchesSideOwner(reply, wait.Parent) || BackgroundId(reply, true) != taskId ||
                !reply.Flag("cancelled")) throw new InvalidDataException();
            lock (_sideGate)
            {
                if (!CurrentSideParent(wait)) throw new IOException();
                if (!_sideWaits.Contains(wait) || wait.Answer.Task.IsCompleted) return false;
                wait.OwnerCancelled = true;
                return wait.Answer.TrySetCanceled();
            }
        }
        catch (GatewayRpcException problem) when (problem.Code == -32601)
        {
            throw new NotSupportedException("This gateway does not support background cancellation.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && sent)
        {
            throw new OperationCanceledException("The gateway did not confirm cancellation. " +
                GatewayBackgroundException.Warning, cancellationToken);
        }
        catch (Exception error) when (sent && error is IOException or TimeoutException or InvalidDataException)
        {
            throw new GatewayBackgroundException(reviewed.SessionId, taskId, cancelling: true);
        }
    }
}
