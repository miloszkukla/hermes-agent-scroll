// Local, reviewed adaptation of agent/curator.py and tools/skill_usage.py at 3adeaf6889d7de273a430f43b72c1df0ed474d2e.
// Copyright (c) 2025 Nous Research. Distributed under the MIT license in LICENSE.
using Hermes.Core;

namespace Hermes.Tools;

public enum CuratorAction { Pause, Resume, Pin, Unpin, Archive, Restore, Recover }
public enum CuratorRecommendation { Protected, Active, Stale, Archive }

public sealed record CuratorSkill(string Name, string? Category, CuratorRecommendation Recommendation,
    DateTimeOffset? LastActivity, bool Pinned, bool CanPin, bool CanArchive, string? Blocker);

public sealed record CuratorArchive(string Id, string Name, string? Category, DateTimeOffset ArchivedAt,
    bool CanRestore, string? Blocker);

public sealed record CuratorStatus(bool Paused, bool Complete, IReadOnlyList<CuratorSkill> Skills,
    IReadOnlyList<CuratorArchive> Archives, IReadOnlyList<string> Issues, bool CanRecover);

public sealed class CuratorReview
{
    internal CuratorReview(SkillCurator owner, CuratorAction action, string? target, ApprovalRequest approval,
        string revision, string? archiveId)
    {
        Owner = owner;
        Action = action;
        Target = target;
        Approval = approval;
        Revision = revision;
        ArchiveId = archiveId;
    }

    internal SkillCurator Owner { get; }
    internal string Revision { get; }
    internal string? ArchiveId { get; }
    internal int Used;
    public CuratorAction Action { get; }
    public string? Target { get; }
    public ApprovalRequest Approval { get; }
}

/// <summary>Local skill lifecycle controls. Inspection and review never mutate the library.</summary>
public sealed partial class SkillCurator
{
    private readonly FileAccessPolicy _profile;
    private readonly SkillCatalog _skills;
    private readonly SkillBundleCatalog _bundles;
    private readonly Func<IEnumerable<string>>? _knownSecrets;
    private readonly TimeProvider _clock;

    public SkillCurator(string profileHome, Func<IEnumerable<string>>? knownSecrets = null, TimeProvider? clock = null)
    {
        _profile = new FileAccessPolicy(profileHome);
        _skills = new SkillCatalog(profileHome);
        _bundles = new SkillBundleCatalog(profileHome);
        _knownSecrets = knownSecrets;
        _clock = clock ?? TimeProvider.System;
    }

    private const string Unavailable = "Cannot safely inspect the entire skill library. Check access, links, duplicate " +
        "names, usage, bundles, package limits and curator records. No actions are available.";
    private const string Interrupted = "A curator move was interrupted. Review the receipt before any further changes.";
    private static InvalidOperationException Changed() =>
        new("The library or its protection settings changed. Inspect it again and request a new review.");

    public CuratorStatus Inspect(CancellationToken token = default)
    {
        try { return Read(token).Status; }
        catch (Exception ex) when (UnavailableSource(ex))
        {
            return new(true, false, [], [], [Unavailable], false);
        }
    }

    public CuratorReview Review(CuratorAction action, string? target = null, CancellationToken token = default)
    {
        if (!Enum.IsDefined(action)) throw new ArgumentOutOfRangeException(nameof(action));
        if (action is CuratorAction.Archive or CuratorAction.Restore or CuratorAction.Pin or CuratorAction.Unpin
            ? string.IsNullOrWhiteSpace(target) || target.Length > 129 : target != null)
            throw new ArgumentException("Supply an exact skill name or full archive ID only for a targeted action.");
        var scan = Current(token);
        string? id = action == CuratorAction.Archive ? Guid.NewGuid().ToString("N") : null;
        return Prepare(scan, action, target, id);
    }

    private Snapshot Current(CancellationToken token, bool initializing = false)
    {
        try { return Read(token, initializing); }
        catch (Exception ex) when (UnavailableSource(ex)) { throw new InvalidOperationException(Unavailable); }
    }

    private static bool UnavailableSource(Exception ex) =>
        ex is not (OperationCanceledException or OutOfMemoryException);

    private Snapshot Verify(CuratorReview review, CancellationToken token)
    {
        var scan = Current(token);
        if (scan.Revision != review.Revision ||
            Prepare(scan, review.Action, review.Target, review.ArchiveId).Approval != review.Approval) throw Changed();
        return scan;
    }

    public async Task<bool> ApplyAsync(CuratorReview review, ApprovalHandler approve, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(approve);
        token.ThrowIfCancellationRequested();
        if (review.Owner != this || Interlocked.Exchange(ref review.Used, 1) != 0) throw Changed();
        Verify(review, token);
        if (!await approve(review.Approval, token).WaitAsync(token).ConfigureAwait(false)) return false;
        token.ThrowIfCancellationRequested();
        FileAccessPolicy.RejectLinkedAncestors(_profile.Root);
        using var lease = await LibraryLease.AcquireAsync(_profile, token).ConfigureAwait(false);
        var scan = Verify(review, token);
        try { Publish(review, scan, lease, token); }
        catch (Exception ex) when (UnavailableSource(ex))
        {
            throw new IOException("Curator publication stopped. Inspect the library and any pending receipt before retrying.");
        }
        return true;
    }
}
