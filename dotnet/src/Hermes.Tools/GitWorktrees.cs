using Hermes.Core;

namespace Hermes.Tools;

public enum WorktreeState { Registered, Verified, Clean, Changed, Missing, Unknown }

public sealed record WorktreeInfo(string Id, string? Path, string? Branch, string? Commit,
    bool Current, bool Main, bool? Locked, WorktreeState State, string? Note);

public sealed record WorktreeReport(string Repository, IReadOnlyList<WorktreeInfo> Worktrees,
    bool Complete, IReadOnlyList<string> Issues);

public sealed record WorktreeAudit(WorktreeInfo Worktree, int? Staged, int? Unstaged, int? Untracked);

/// <summary>Attended, repository-local worktree operations. Never invokes Git, a helper or a hook.</summary>
public sealed partial class GitWorktrees
{
    private readonly string _excluded;
    private readonly Func<IEnumerable<string>>? _knownSecrets;
    private readonly Func<bool>? _canPublish;

    public GitWorktrees(string profileHome, Func<IEnumerable<string>>? knownSecrets = null, Func<bool>? canPublish = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileHome);
        string home = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profileHome));
        var parent = Path.GetDirectoryName(home);
        _excluded = string.Equals(Path.GetFileName(parent), "profiles", StringComparison.OrdinalIgnoreCase) ? parent! : home;
        _knownSecrets = knownSecrets;
        _canPublish = canPublish;
    }

    internal void EnsurePublication(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_canPublish?.Invoke() == false)
            throw new UnauthorizedAccessException("Worktree creation is paused or access changed.");
        token.ThrowIfCancellationRequested();
    }

    private string[] Secrets() => _knownSecrets?.Invoke().Where(s => !string.IsNullOrEmpty(s))
        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() ?? [];

    public Task<WorktreeReport> ListAsync(string workspace, ApprovalHandler? approve = null,
        CancellationToken token = default) =>
        ReadAsync(workspace, approve, registry => Task.FromResult(registry.Report), token);

    public Task<WorktreeAudit> AuditAsync(string workspace, string? id = null, ApprovalHandler? approve = null,
        CancellationToken token = default) =>
        ReadAsync(workspace, approve, registry => registry.AuditAsync(id), token);

    private Task<T> ReadAsync<T>(string workspace, ApprovalHandler? approve, Func<WorktreeRegistry, Task<T>> read,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        return Task.Run(async () =>
        {
            using var registry = new WorktreeRegistry(_excluded, Secrets, approve, token);
            try
            {
                await registry.OpenAsync(workspace).ConfigureAwait(false);
                var result = await read(registry).ConfigureAwait(false);
                registry.Check();
                return result;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && registry.Token.IsCancellationRequested)
            {
                throw new TimeoutException("Worktree inspection reached its time limit. The result is unknown.");
            }
            catch (GitWorktreeDeclinedException) { throw; }
            catch (Exception ex) when (WorktreeRegistry.Unavailable(ex))
            {
                throw new InvalidOperationException("The selected repository is unavailable, unsupported, unsafe or changed during review.");
            }
        }, token);
    }
}
