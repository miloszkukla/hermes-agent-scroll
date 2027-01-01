using Hermes.Core;

namespace Hermes.Tools;

public sealed partial class SkillCatalog
{
    private const string ChangedSkill = "The skill or one of its paths changed. Review the current version and propose the edit again.";
    private const string ArchiveHelp = "Could not stage the complete skill. Check for links, hidden or inaccessible files, " +
        "unsupported resources, possible credentials or binary content. Keep at most 64 UTF-8 files, 256 KiB each and 1 MiB total.";

    private byte[]? ReadProposalFile(string path, int maxBytes = MaxFileBytes)
    {
        FileAccessPolicy.RejectLinkedAncestors(_profile.Root);
        string full = _profile.Resolve(path);
        if (!LibraryIdentity.Exists(full)) return null;
        var stamp = FileAccessPolicy.Stamp(full);
        using var pin = FileAccessPolicy.PinGitPointer(full, stamp);
        return FileAccessPolicy.ReadPinned(full, pin, stamp, maxBytes);
    }

    private static bool SameImage(byte[]? a, byte[]? b) =>
        a == null ? b == null : b != null && a.AsSpan().SequenceEqual(b);

    private ToolResult StageArchive(SkillInfo existing, ILibraryInbox inbox, CancellationToken token)
    {
        LibraryPlan plan;
        try
        {
            plan = new("skills", existing.Name, existing.Category, "archive", []);
            var (paths, folders) = ArchiveEntries(SkillFolder(plan), token);
            int remaining = ProposalByteLimit;
            var files = new List<LibraryFile>();
            var identity = LibraryIdentity.Capture(_profile, paths, folders);
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();
                var bytes = ReadProposalFile(path, Math.Min(remaining, MaxFileBytes)) ?? throw new IOException(ChangedSkill);
                files.Add(new(path, bytes, null));
                remaining -= bytes.Length;
            }
            plan = plan with { Files = files.ToArray(), Identity = identity };
            ValidatePlan(plan);
            VerifyProposal(plan, token);
        }
        catch (Exception ex) when (InvalidProposal(ex))
        {
            return ToolJson.Error(ArchiveHelp);
        }
        token.ThrowIfCancellationRequested();
        return inbox.Stage(plan, token);
    }

    private (string[] Files, List<string> Folders) ArchiveEntries(string root, CancellationToken token)
    {
        var prefix = root + "/";
        var folders = new List<string>();
        var paths = new List<string>();
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        Visit(root);
        string main = prefix + MainFile;
        if (!paths.Remove(main)) throw new InvalidDataException(ChangedSkill);
        return ([main, .. paths.Order(StringComparer.Ordinal)], folders);

        void Visit(string directory)
        {
            var path = _profile.Resolve(directory);
            var stamp = FileAccessPolicy.Stamp(path, directory: true);
            foreach (var item in new DirectoryInfo(path).EnumerateFileSystemInfos("*", options))
            {
                token.ThrowIfCancellationRequested();
                if (paths.Count + folders.Count >= 512 || item.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    item.LinkTarget != null)
                    throw new InvalidDataException(ArchiveHelp);
                FileAccessPolicy.CheckPackageSegment(item.Name);
                var relative = directory + "/" + item.Name;
                string within = relative[prefix.Length..];
                if (item is DirectoryInfo)
                {
                    ValidateResource(within + "/placeholder", main: false, archive: true);
                    folders.Add(relative);
                    Visit(relative);
                }
                else
                {
                    if (paths.Count >= ProposalFileLimit) throw new InvalidDataException(ArchiveHelp);
                    ValidateResource(within, within == MainFile, archive: true);
                    paths.Add(relative);
                }
            }
            if (FileAccessPolicy.Stamp(_profile.Resolve(directory), directory: true) != stamp)
                throw new IOException(ChangedSkill);
        }
    }

    private string CaptureProposal(LibraryPlan plan, CancellationToken token)
    {
        var paths = plan.Files.Select(f => f.Path).ToArray();
        if (plan.Action == "archive")
        {
            var (actual, directories) = ArchiveEntries(SkillFolder(plan), token);
            if (!paths.SequenceEqual(actual)) throw new InvalidDataException(ChangedSkill);
            return LibraryIdentity.Capture(_profile, paths, directories);
        }

        return LibraryIdentity.Capture(_profile, paths, missingParents: plan.MissingParents, reviewed: plan.Identity);
    }

    private void VerifyProposal(LibraryPlan plan, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        FileAccessPolicy.RejectLinkedAncestors(_profile.Root);
        if (plan.Category != null && LibraryIdentity.Exists(_profile.Resolve($"skills/{plan.Category}/{MainFile}")))
            throw new InvalidDataException("A skill cannot be used as a category.");
        var main = _profile.Resolve(plan.Files[0].Path);
        var local = Discover(_profile, _profile.Resolve("skills"), false).Where(s => s.Name == plan.Target).Take(2).ToArray();
        if (plan.Action == "create")
        {
            if (local.Length != 0 || Bundled.Value.Any(s => s.Name == plan.Target) ||
                LibraryIdentity.Exists(_profile.Resolve(SkillFolder(plan))))
                throw new IOException("A skill or folder already uses that name.");
        }
        else if (local.Length != 1 || local[0].Path != main || local[0].Category != plan.Category)
            throw new IOException(ChangedSkill);

        if (plan.Action == "archive")
        {
            var source = FileAccessPolicy.Stamp(_profile.Resolve(SkillFolder(plan)), directory: true);
            foreach (string part in new[] { "trash", "trash/skills" })
            {
                var destination = _profile.Resolve(part);
                if (LibraryIdentity.Exists(destination) && FileAccessPolicy.Stamp(destination, directory: true).Device != source.Device)
                    throw new IOException("The profile trash must be on the skill's volume.");
            }
        }
        if (CaptureProposal(plan, token) != plan.Identity)
            throw new IOException(ChangedSkill);
        foreach (var file in plan.Files)
        {
            token.ThrowIfCancellationRequested();
            if (!SameImage(ReadProposalFile(file.Path), file.Before))
                throw new IOException(ChangedSkill);
        }
        if (CaptureProposal(plan, token) != plan.Identity)
            throw new IOException(ChangedSkill);
    }

    private static bool InvalidProposal(Exception ex) => ex is IOException or InvalidDataException or ArgumentException or
        InvalidOperationException or UnauthorizedAccessException or NotSupportedException;
}
