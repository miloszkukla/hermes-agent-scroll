using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hermes.Context;
using Hermes.Core;
using Hermes.Storage;
using Hermes.Tools;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    private static readonly JsonSerializerOptions WriteJson = new()
    {
        MaxDepth = 5,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    public WriteMode GetWriteMode(string area) => new(Store.GetLibraryMode(area));

    public WriteMode SetWriteMode(WriteMode reviewed, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        return new(Store.SetLibraryMode(reviewed.Snapshot, enabled));
    }

    public IReadOnlyList<PendingWrite> PendingWrites(string area)
    {
        ArgumentException.ThrowIfNullOrEmpty(area);
        return Store.LibraryItems(area).Select(PendingWrite.From).ToArray();
    }

    public WriteReview ReviewWrite(string area, string id)
    {
        if (Store.ReadLibraryItem(id) is not { } review || review.Item.Area != area ||
            review.Item.Status is not (LibraryStatus.Pending or LibraryStatus.Applying or LibraryStatus.Interrupted))
            throw new InvalidOperationException("No matching proposal. Check the pending list again.");
        try
        {
            if (review.Corrupt) throw new InvalidDataException();
            var plan = ReadPlan(area, review.Payload.AsSpan());
            bool allowed = AllowsWrite(area);
            var text = new StringBuilder();
            if (review.Item.Status == LibraryStatus.Interrupted)
                text.AppendLine("Publishing stopped unexpectedly. Some files may already have changed. Check them before dismissing this record. Dismissal cannot undo edits.").AppendLine();
            else if (review.Item.Status == LibraryStatus.Applying)
                text.AppendLine("Another client is applying this proposal.").AppendLine();
            else if (!allowed)
                text.AppendLine("Applying requires Ask permission and the corresponding toolset.").AppendLine();
            RenderPlan(text, plan);
            return new(review, text.ToString(), allowed);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A corrupted or newly sensitive payload must still be removable without rendering it.
            string message = "This proposal is unreadable or contains sensitive data. It cannot be applied.";
            if (review.Item.Status == LibraryStatus.Interrupted)
                message += " Check the library for partial changes. Dismissing this record cannot undo edits.";
            return new(review, message, false);
        }
    }

    /// <summary>Call only after an explicit local decision on this review. A claim is never retried.</summary>
    public async Task<WriteStatus> DecideWriteAsync(WriteReview review, bool apply, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(review);
        token.ThrowIfCancellationRequested();
        if (!apply && review.CanDiscard) return PendingWrite.State(Store.RejectLibraryItem(review.Snapshot).Status);
        if (!apply || !review.CanApply || !AllowsWrite(review.Item.Area))
            throw new InvalidOperationException("This decision is unavailable. Reopen the proposal and check your permissions.");

        var plan = ReadPlan(review.Item.Area, review.Snapshot.Payload.AsSpan());
        token.ThrowIfCancellationRequested();
        Pause.EnsureRunning();
        using var claim = Store.ClaimLibraryItem(review.Snapshot);
        // The entire before/after journal is durable before the first file can change.
        // On interruption the next client can inspect the evidence, never resume execution.
        LibraryStatus result;
        try
        {
            if (plan.Area == "memory")
                await Library.Memory.ApplyPlanAsync(plan, token).ConfigureAwait(false);
            else
                await Library.Skills.ApplyPlanAsync(plan, token).ConfigureAwait(false);
            result = LibraryStatus.Applied;
        }
        catch (LibraryConflictException) { result = LibraryStatus.Conflict; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { result = LibraryStatus.Interrupted; }
        try { return PendingWrite.State(Store.FinishLibraryItem(claim, result).Status); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidOperationException("The decision receipt could not be saved. Check the files and pending list before making any more changes.");
        }
    }

    private bool AllowsWrite(string area)
    {
        Toolset group = area == "memory" ? Toolset.Memory : Toolset.Skills;
        static bool Allows(Preferences settings, Toolset group) => settings.Access == AccessMode.Ask && settings.Allows(group);
        return Allows(Settings, group) && Allows(Profile.Load(), group);
    }

    private LibraryPlan ReadPlan(string area, ReadOnlySpan<byte> payload)
    {
        var plan = JsonSerializer.Deserialize<LibraryPlan>(payload, WriteJson) ?? throw new InvalidDataException();
        if (plan.Area != area) throw new InvalidDataException();
        CheckPlan(plan, []);
        return plan;
    }

    private void CheckPlan(LibraryPlan plan, IReadOnlyList<string> turnSecrets)
    {
        if (plan.Area == "memory") Library.Memory.ValidatePlan(plan);
        else if (plan.Area == "skills") Library.Skills.ValidatePlan(plan);
        else throw new InvalidDataException();
        // A second client can change credential variables between staging and review.
        string[] active;
        lock (_settingsLock) active = KnownSecrets(_settings, _temporaryKey);
        var secrets = active.Concat(turnSecrets).Concat(KnownSecrets(Profile.Load(), null)).Distinct().ToArray();
        Check(plan.Target);
        if (plan.Category != null) Check(plan.Category);
        foreach (var file in plan.Files)
        {
            Check(file.Path);
            if (file.Before != null) Check(FileAccessPolicy.Decode(file.Before));
            if (file.After != null) Check(FileAccessPolicy.Decode(file.After));
        }

        void Check(string value)
        {
            if (SecretRedactor.Redact(value, secrets) != value ||
                value.Any(c => c is not ('\t' or '\r' or '\n') && FileAccessPolicy.UnsafeControl(c)))
                throw new InvalidDataException("A library proposal contains sensitive or hidden text.");
        }
    }

    private ILibraryInbox CreateWriteInbox(string sessionId, string origin, IReadOnlyList<string> secrets) =>
        new WriteInbox(this, sessionId, origin, secrets);

    private sealed class WriteInbox(AgentHost host, string sessionId, string origin, IReadOnlyList<string> secrets) : ILibraryInbox
    {
        private readonly AsyncLocal<LibraryMode?> _mode = new();
        private int _staged;
        public int StagedCount => Volatile.Read(ref _staged);

        public bool Enabled(string area)
        {
            _mode.Value = host.Store.GetLibraryMode(area);
            return _mode.Value.Enabled;
        }

        public ToolResult Stage(LibraryPlan plan, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (_mode.Value is not { Enabled: true } mode || mode.Area != plan.Area)
                    throw new InvalidOperationException();
                _mode.Value = null;
                host.CheckPlan(plan, secrets);
                byte[] payload = JsonSerializer.SerializeToUtf8Bytes(plan, WriteJson);
                token.ThrowIfCancellationRequested();
                host.Store.StageLibraryItem(sessionId, origin, mode, payload);
                Interlocked.Increment(ref _staged);
                return ToolJson.Result(new
                {
                    success = true, staged = true, applied = false, done = true,
                    note = $"Staged for private review in /{plan.Area} pending. Nothing has been applied. Do not repeat this request."
                });
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                return ToolJson.Error("The proposal could not be staged. Check the private inbox and settings. Do not repeat this request.");
            }
        }
    }
}
