using System.Text.Json;

namespace Hermes.Tools;

public sealed partial class SkillCurator
{
    // Tests interrupt precisely at the two durable journal boundaries.
    internal Action<bool>? MoveCheckpoint { get; init; }
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private void Publish(CuratorReview review, Snapshot scan, FileStream lease, CancellationToken token)
    {
        var lockFile = _profile.Resolve("leases/library.lock");
        var stamp = FileAccessPolicy.Stamp(lockFile);
        void CheckLease()
        {
            FileAccessPolicy.CheckPlanHandle(lease.SafeFileHandle, stamp);
            if (FileAccessPolicy.Stamp(_profile.Resolve(lockFile)) != stamp) throw Changed();
        }

        CheckLease();
        string storage = Ensure(Storage, scan.Folder);
        bool moving = review.Action is CuratorAction.Archive or CuratorAction.Restore;
        string? archives = moving ? Ensure(Archives, scan.ArchiveFolder) : scan.ArchiveFolder;
        var before = scan with { Folder = storage, ArchiveFolder = archives };
        var policy = scan.Policy;
        if (!moving)
        {
            var next = review.Action switch
            {
                CuratorAction.Recover => policy.Settle(scan.Moved),
                CuratorAction.Pause => policy with { Paused = true },
                CuratorAction.Resume => policy with { Paused = false },
                CuratorAction.Pin => policy with
                {
                    Pins = policy.Pins.Append(Selected(scan, review.Target).Name).Order(StringComparer.Ordinal).ToArray()
                },
                CuratorAction.Unpin => policy with
                {
                    Pins = policy.Pins.Where(n => n != Selected(scan, review.Target).Name).ToArray()
                },
                _ => throw Changed()
            };
            Save(next, before, token);
            return;
        }

        DateTimeOffset now = _clock.GetUtcNow();
        bool restore = review.Action == CuratorAction.Restore;
        Receipt item;
        if (restore) item = policy.Receipts.Single(x => x.Id == review.Target);
        else
        {
            var skill = Selected(scan, review.Target);
            string source = SkillPath(skill.Name, skill.Category);
            item = new(review.ArchiveId!, skill.Name, skill.Category, now, scan.Packages[source].Digest,
                Folder(_profile, Parent(source))!, archives!, scan.Activity[skill.Name].Identity);
        }

        var operation = new Move(item, restore, now);
        var pending = policy with { Pending = operation };
        Policy final = pending.Settle(true);
        ValidateSize(final);
        string from = _profile.Resolve(operation.Source), to = _profile.Resolve(operation.Destination);
        using var transfer = new CuratorTransfer(from, to);
        // From this point an interrupted process leaves exactly one pending receipt.
        string revision = Save(pending, before, token);
        MoveCheckpoint?.Invoke(false);
        var prepared = Current(token);
        if (prepared.StateRevision != revision || prepared.Moved || prepared.Sources != before.Sources ||
            prepared.Folder != storage || prepared.ArchiveFolder != archives) throw Changed();
        CheckLease();
        token.ThrowIfCancellationRequested();
        transfer.Move();
        MoveCheckpoint?.Invoke(true);
        // After the rename, finish bookkeeping even if the original command was cancelled.
        var after = Current(CancellationToken.None);
        if (after.StateRevision != revision || !after.Moved || after.Folder != storage || after.ArchiveFolder != archives)
            throw Changed();
        Save(final, after, CancellationToken.None);

        string Ensure(string relative, string? expected)
        {
            var observed = Folder(_profile, relative);
            if (observed != expected) throw Changed();
            string path = _profile.Resolve(relative);
            if (expected == null)
            {
                if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
                else Directory.CreateDirectory(path, Private | UnixFileMode.UserExecute);
                FileAccessPolicy.SyncCuratorParent(Path.GetDirectoryName(path)!);
            }
            return Folder(_profile, relative) ?? throw Changed();
        }

        byte[] ValidateSize(Policy state)
        {
            CheckPolicy(state, _clock.GetUtcNow(), []);
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(state, Strict);
            if (data.Length > MaxPolicy) throw new InvalidDataException();
            return data;
        }

        string Save(Policy state, Snapshot previous, CancellationToken ct)
        {
            byte[] data = ValidateSize(state);
            CheckLease();
            var written = _profile.WriteAtomic(PolicyFile, data, previous.StateRevision != null, Private, () =>
            {
                var current = Current(ct, initializing: previous.StateRevision == null && scan.Folder == null);
                if (current.Revision != previous.Revision) throw Changed();
                CheckLease();
                ct.ThrowIfCancellationRequested();
            });
            FileAccessPolicy.SyncCuratorParent(_profile.Resolve(Storage));
            if (FileAccessPolicy.Stamp(_profile.Resolve(PolicyFile)) != written) throw Changed();
            var actual = State(_clock.GetUtcNow(), []);
            if (actual.Revision == null || !JsonSerializer.SerializeToUtf8Bytes(actual.Value, Strict).AsSpan().SequenceEqual(data))
                throw Changed();
            return actual.Revision;
        }
    }
}
