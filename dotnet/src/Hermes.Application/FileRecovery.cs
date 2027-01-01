using Hermes.Core;
using Hermes.Storage;
using Hermes.Tools;

namespace Hermes.Application;

/// <summary>Local operator metadata only. The original bytes never enter the conversation.</summary>
public sealed record RetainedFileVersion(string Id, string CheckpointId, string Path,
    DateTimeOffset CreatedAt, DateTimeOffset RetainedAt, int Bytes);

public sealed partial class AgentHost
{
    private static RetainedFileVersion RetainedInfo(RecoveryMetadata row) =>
        new(row.Id, row.CheckpointId, row.Path, row.CreatedAt, row.RetainedAt, row.Bytes);

    public IReadOnlyList<RetainedFileVersion> RetainedVersions(string sessionId)
    {
        using var access = new RecoveryAccess(this, sessionId, project: false, CancellationToken.None);
        var rows = Store.RecoveryList(access.Scope).Select(RetainedInfo).ToArray();
        access.Verify();
        return rows;
    }

    private static WorkspaceText ReviewableText(byte[] body)
    {
        var text = WorkspaceText.Decode(body, null);
        if (text.Content.Any(c => c is not ('\r' or '\n' or '\t') && FileAccessPolicy.UnsafeControl(c)))
            throw new InvalidDataException("This version contains controls that cannot be reviewed safely.");
        return text;
    }

    private static string ReviewBody(byte[] body)
    {
        var text = ReviewableText(body);
        string mark = text.Encoding.Preamble.IsEmpty ? "without BOM" : "with BOM";
        return $"{body.Length:N0} bytes   ·   {text.Encoding.WebName} {mark}\n" +
            $"SHA-256   {Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(body))}\n\n" +
            "Complete file contents\n" + text.Content + "\nEnd of file contents";
    }

    public async Task<RetainedFileVersion?> RetainVersionAsync(string sessionId, string checkpointId,
        string path, ApprovalHandler approve, CancellationToken token = default)
    {
        FileRecoveryCommand.ValidatePath(path);
        using var access = new RecoveryAccess(this, sessionId, project: true, token);
        var tools = HistoryTools(sessionId) ?? throw new InvalidOperationException("Choose a live checkpoint in this private chat.");
        var (change, bytes, revision) = tools.WithVersion(checkpointId, path, SessionStore.RecoveryBytes,
            (change, data, revision) => (change, data.ToArray(), revision));
        var existing = Store.RecoveryList(access.Scope, requireCapacity: true);
        if (existing.Any(x => x.CheckpointId == checkpointId && x.Path == change.Path))
            throw new InvalidOperationException("This file version is already retained.");

        var details = $"Profile   {Profile.Name}\nChat   {sessionId}\nWorkspace   {access.Files.Root}\n" +
            $"File   {change.Path}\nBefore checkpoint   {checkpointId}   {change.CreatedAt:u}\n\n" +
            "This plaintext copy may include sensitive file contents. It stays in the profile database across restarts " +
            "until you forget it and prevents permanent chat deletion. Database and journal pages may retain copies after removal. " +
            "Portable backups omit retained versions.\n\n" + ReviewBody(bytes);
        access.Verify();
        if (!await approve(new("retain_version", "Keep this earlier version in the profile?", details), token)
            .WaitAsync(token).ConfigureAwait(false)) return null;

        lock (_settingsLock)
        {
            access.Verify();
            if (HistoryTools(sessionId) != tools) throw new InvalidOperationException("The live workspace changed.");
            return tools.WithVersion(checkpointId, path, SessionStore.RecoveryBytes, (current, data, generation) =>
            {
                if (generation != revision || current != change || !data.Span.SequenceEqual(bytes))
                    throw new InvalidOperationException("The live checkpoint changed. Review it again.");
                return RetainedInfo(Store.RetainFile(access.Scope, access.WorkspaceIdentity, checkpointId,
                    change.Path, change.CreatedAt, bytes, access.Verify));
            });
        }
    }

    public Task<WorkspaceFileVersion> CompareRetainedAsync(string sessionId, string versionId,
        CancellationToken token = default) => Task.Run(() =>
    {
        using var access = new RecoveryAccess(this, sessionId, project: true, token);
        var row = Store.FindRecovery(access.Scope, versionId);
        access.RequireWorkspace(row);
        var previous = ReviewableText(Store.RecoveryBody(access.Scope, row)).Content;
        string? current = null, diff = null;
        bool available;
        try
        {
            using var pins = new WorktreePins(token);
            pins.BindRoot(access.Files.Root);
            var file = access.Files.Resolve(row.Path);
            var bytes = pins.File(file, SessionStore.RecoveryBytes, optional: true);
            current = bytes == null ? null : ReviewableText(bytes).Content;
            diff = TextPatch.Diff(row.Path, previous, current);
            pins.Verify();
            available = true;
        }
        catch (Exception ex) when (ToolConfigError(ex))
        {
            current = diff = null;
            available = false;
        }
        if (Store.FindRecovery(access.Scope, versionId) != row)
            throw new InvalidOperationException("The selected version changed.");
        access.Verify();
        return new WorkspaceFileVersion(new(row.CheckpointId, row.Path, row.CreatedAt, "Retained version vs current file",
            true, current != null, row.Bytes), previous, current, diff, available);
    }, token);

    public async Task<ToolResult> SaveRetainedAsync(string sessionId, string versionId, string destination,
        ApprovalHandler approve, CancellationToken token = default)
    {
        FileRecoveryCommand.ValidatePath(destination);
        using var access = new RecoveryAccess(this, sessionId, project: true, token);
        var row = Store.FindRecovery(access.Scope, versionId);
        access.RequireWorkspace(row);
        var target = access.Files.Resolve(destination);
        var relative = access.Files.Relative(target);
        if (relative.Equals(row.Path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a new path different from the original, even if the original was deleted.");
        var parts = relative.Split('/');
        using var output = new ReviewedDestination(access.Files.Root, parts[^1], parts[..^1]);
        if (target != output.Target) throw new ArgumentException("Choose an unambiguous workspace file.");
        output.Capture();
        var body = Store.RecoveryBody(access.Scope, row);
        var details = $"Profile   {Profile.Name}\nChat   {sessionId}\nRetained version   {versionId}\n" +
            $"Original path   {row.Path}\nNew file   {target}\n\n" +
            "The copy may contain sensitive text. Workspace tools will be able to read it. " +
            "The original and the retained version remain unchanged.\n\n" + ReviewBody(body);
        access.Verify();
        if (!await approve(new("save_retained", "Create this new workspace file?", details), token)
            .WaitAsync(token).ConfigureAwait(false)) return new("Save declined. No file was created.", true);

        lock (_settingsLock)
        {
            access.Verify();
            // Refuse stale approvals before staging even a temporary copy. Publication
            // rechecks the same selection under the writer lock immediately before rename.
            if (!Store.RecoveryBody(access.Scope, row).AsSpan().SequenceEqual(body))
                throw new InvalidOperationException("The selected version changed.");
            output.Publish(body, null, token, publish => Store.PublishRecovery(access.Scope, row, () =>
            {
                access.Verify();
                if (access.Files.Resolve(destination) != target) throw new IOException("The destination changed.");
                publish();
            }));
        }
        return new("Saved a new file at " + relative);
    }

    public async Task<ToolResult> ForgetRetainedAsync(string sessionId, string versionId,
        ApprovalHandler approve, CancellationToken token = default)
    {
        using var access = new RecoveryAccess(this, sessionId, project: false, token);
        var row = Store.FindRecovery(access.Scope, versionId);
        var details = $"Profile   {Profile.Name}\nChat   {sessionId}\nRetained version   {versionId}\n" +
            $"Original path   {row.Path}\nRetained   {row.RetainedAt:u}   {row.Bytes:N0} bytes\n\n" +
            "Remove this retained copy permanently from file recovery. Workspace files and live checkpoints stay unchanged. " +
            "This is not secure erasure. Plaintext may remain in database and journal pages.";
        access.Verify();
        if (!await approve(new("forget_retained", "Forget this retained version?", details), token)
            .WaitAsync(token).ConfigureAwait(false)) return new("Removal declined. The retained version is unchanged.", true);
        lock (_settingsLock)
        {
            access.Verify();
            Store.ForgetRecovery(access.Scope, row, access.Verify);
        }
        return new("Forgot retained version " + versionId);
    }
}
