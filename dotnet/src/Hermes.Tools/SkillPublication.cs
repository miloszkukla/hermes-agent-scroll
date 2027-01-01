namespace Hermes.Tools;

public sealed partial class SkillCatalog
{
    internal async Task ApplyPlanAsync(LibraryPlan plan, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        FileStream lease;
        try
        {
            ValidatePlan(plan);
            // The caller can retain the array references while we wait for the lease.
            plan = plan with { MissingParents = plan.MissingParents?.ToArray(), Files = plan.Files.Select(f => f with
                { Before = f.Before?.ToArray(), After = f.After?.ToArray() }).ToArray() };
            FileAccessPolicy.RejectLinkedAncestors(_profile.Root);
            if (CaptureProposal(plan, token) != plan.Identity)
                throw new IOException(ChangedSkill);
            lease = await LibraryLease.AcquireAsync(_profile, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (InvalidProposal(ex))
        {
            throw new LibraryConflictException(ChangedSkill);
        }
        using (lease)
        {
            SkillTarget[] targets;
            try
            {
                ValidatePlan(plan);
                targets = plan.Files.Select(Target).ToArray();
                VerifyProposal(plan, token);
            }
            catch (Exception ex) when (InvalidProposal(ex))
            {
                throw new LibraryConflictException(ChangedSkill);
            }
            token.ThrowIfCancellationRequested();
            // The caller has already journaled this claim. Once publication starts, failures
            // are uncertain even if the best-effort rollback appeared to succeed.
            if (plan.Action == "archive")
            {
                PublishArchive(plan, token);
                SkillUsage.Removed(_profile, plan.Target);
                return;
            }
            PublishEdits(targets, token);
            SkillUsage.Saved(_profile, plan.Target, plan.Action == "create" ? (plan.Teaching ? "learn" : "agent") : null);
        }
    }

    private void PublishArchive(LibraryPlan plan, CancellationToken token)
    {
        string root = SkillFolder(plan);
        var source = _profile.Resolve(root);
        var folder = FileAccessPolicy.Stamp(source, directory: true);
        string originalParent = Path.GetDirectoryName(source)!;
        var originalDirectory = FileAccessPolicy.Stamp(originalParent, directory: true);
        var trash = _profile.Resolve("trash/skills");
        Directory.CreateDirectory(trash);
        var parent = FileAccessPolicy.Stamp(_profile.Resolve(trash), directory: true);
        var destination = Path.Join(trash, plan.Target + "-" + Guid.NewGuid().ToString("N"));
        var manifest = Manifest(root, token);
        VerifyProposal(plan, token);
        if (FileAccessPolicy.Stamp(_profile.Resolve(trash), directory: true) != parent)
            throw new IOException(ChangedSkill);
        token.ThrowIfCancellationRequested();
        Directory.Move(source, _profile.Resolve(destination));
        try
        {
            if (FileAccessPolicy.Stamp(_profile.Resolve(destination), directory: true) != folder ||
                !manifest.SequenceEqual(Manifest(_profile.Relative(destination), CancellationToken.None)))
                throw new IOException(ChangedSkill);
            foreach (var file in plan.Files)
                if (!SameImage(ReadProposalFile(Path.Join(destination, file.Path[(root.Length + 1)..])), file.Before))
                    throw new IOException(ChangedSkill);
        }
        catch
        {
            // A late addition or replacement must not turn into a successful archive.
            // Return the entire folder only if its original location is still free.
            FileAccessPolicy.RejectLinkedAncestors(_profile.Root);
            if (FileAccessPolicy.Stamp(_profile.Resolve(originalParent), directory: true) == originalDirectory &&
                FileAccessPolicy.Stamp(_profile.Resolve(trash), directory: true) == parent &&
                FileAccessPolicy.Stamp(_profile.Resolve(destination), directory: true) == folder &&
                !LibraryIdentity.Exists(_profile.Resolve(source)))
                Directory.Move(destination, source);
            throw;
        }

        (string Path, FileAccessPolicy.FileStamp Stamp)[] Manifest(string path, CancellationToken ct)
        {
            var (files, folders) = ArchiveEntries(path, ct);
            return files.Select(p => (p[(path.Length + 1)..], FileAccessPolicy.Stamp(_profile.Resolve(p))))
                .Concat(folders.Order(StringComparer.Ordinal).Select(p =>
                    (p[(path.Length + 1)..], FileAccessPolicy.Stamp(_profile.Resolve(p), directory: true))))
                .ToArray();
        }
    }

    private sealed record SkillTarget(LibraryFile File, string Identity, UnixFileMode? Mode, int MissingParents);
    private sealed record WrittenSkillFile(SkillTarget Target, FileAccessPolicy.FileStamp? Stamp, FileAccessPolicy.FileStamp Parent);

    private SkillTarget Target(LibraryFile file)
    {
        var full = _profile.Resolve(file.Path);
        int count = LibraryIdentity.CountMissingParents(_profile, file.Path);
        var identity = LibraryIdentity.Capture(_profile, [file.Path], missingParents: [count]);
        UnixFileMode? mode = OperatingSystem.IsWindows() || file.Before == null ? null : File.GetUnixFileMode(full);
        return new(file, identity, mode, count);
    }

    private void CheckTarget(SkillTarget target)
    {
        if (LibraryIdentity.Capture(_profile, [target.File.Path], missingParents: [target.MissingParents]) != target.Identity ||
            !SameImage(ReadProposalFile(target.File.Path), target.File.Before))
            throw new IOException(ChangedSkill);
    }

    private void CheckPublished(WrittenSkillFile entry)
    {
        var file = entry.Target.File;
        var full = _profile.Resolve(file.Path);
        if (FileAccessPolicy.Stamp(Path.GetDirectoryName(full)!, directory: true) != entry.Parent ||
            entry.Stamp != null && FileAccessPolicy.Stamp(full) != entry.Stamp ||
            !SameImage(ReadProposalFile(full), file.After))
            throw new IOException(ChangedSkill);
    }

    private void PublishEdits(SkillTarget[] targets, CancellationToken token)
    {
        var written = new Stack<WrittenSkillFile>();
        var created = new Stack<(string Path, FileAccessPolicy.FileStamp Stamp)>();
        var anchor = targets[0];
        try
        {
            // Publish the guide last so a new skill is discoverable only with its resources.
            foreach (var target in targets.Skip(1).Append(anchor))
            {
                token.ThrowIfCancellationRequested();
                CheckTarget(anchor);
                var file = target.File;
                if (SameImage(file.Before, file.After)) continue;
                var full = _profile.Resolve(file.Path);
                string parent = Path.GetDirectoryName(full)!;
                MakeFolder(parent);
                var directory = FileAccessPolicy.Stamp(_profile.Resolve(parent), directory: true);
                void Verify()
                {
                    token.ThrowIfCancellationRequested();
                    CheckTarget(anchor);
                    CheckTarget(target);
                    if (FileAccessPolicy.Stamp(_profile.Resolve(parent), directory: true) != directory)
                        throw new IOException(ChangedSkill);
                }
                FileAccessPolicy.FileStamp? published = null;
                if (file.After == null)
                {
                    Verify();
                    File.Delete(full);
                }
                else
                    published = _profile.WriteAtomic(full, file.After, file.Before != null, target.Mode, Verify);
                var entry = new WrittenSkillFile(target, published, directory);
                written.Push(entry);
                CheckPublished(entry);
            }
            foreach (var entry in written) CheckPublished(entry);
        }
        catch
        {
            // Only reverse our own publications. A concurrent editor's replacement is never
            // overwritten, and a failure on one path must not prevent recovery of another.
            foreach (var entry in written)
            {
                try
                {
                    CheckPublished(entry);
                    var file = entry.Target.File;
                    if (file.Before == null)
                        File.Delete(_profile.Resolve(file.Path));
                    else
                        _profile.WriteAtomic(file.Path, file.Before, file.After != null, entry.Target.Mode,
                            () => CheckPublished(entry));
                }
                catch (Exception ex) when (InvalidProposal(ex)) { }
            }
            foreach (var (path, stamp) in created)
            {
                try
                {
                    if (FileAccessPolicy.Stamp(_profile.Resolve(path), directory: true) == stamp)
                        Directory.Delete(path, recursive: false);
                }
                catch (Exception ex) when (InvalidProposal(ex)) { }
            }
            throw;
        }

        void MakeFolder(string path)
        {
            if (LibraryIdentity.Exists(_profile.Resolve(path))) return;
            if (path == _profile.Root) throw new IOException(ChangedSkill);
            MakeFolder(Path.GetDirectoryName(path)!);
            Directory.CreateDirectory(_profile.Resolve(path));
            created.Push((path, FileAccessPolicy.Stamp(_profile.Resolve(path), directory: true)));
        }
    }
}
