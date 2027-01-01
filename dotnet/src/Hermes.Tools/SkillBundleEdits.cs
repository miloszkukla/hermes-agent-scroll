namespace Hermes.Tools;

public sealed partial class SkillBundleCatalog
{
    public SkillBundleEdit ReviewSave(string name, IReadOnlyList<string> skills,
        string description = "", string instruction = "", bool overwrite = false)
    {
        var secrets = Secrets();
        var proposed = Define(name, skills, description, instruction, "", secrets);
        if (_reserved.Contains(proposed.Slug))
            throw new ArgumentException("A built-in command already uses that name.");
        try
        {
            var scan = Scan(secrets);
            if (scan.Blocked.Contains(proposed.Slug))
                throw new InvalidOperationException("Multiple files define this bundle. Resolve the conflict first.");
            var existing = scan.Entries.GetValueOrDefault(proposed.Slug);
            if (existing != null && !overwrite)
                throw new InvalidOperationException("This bundle exists. Review an explicit replacement to overwrite it.");
            if (existing == null && scan.Count >= MaxFiles)
                throw new InvalidOperationException("The profile already contains the maximum of 256 bundles.");
            string file = existing?.Info.FileName ?? proposed.Slug + ".yaml";
            ValidateFileName(file, secrets);
            string yaml = Serialize(proposed, !string.IsNullOrWhiteSpace(description));
            if (Utf8.GetByteCount(yaml) > MaxFileBytes || !SafeText(yaml, secrets, multiline: true))
                throw InvalidDefinition();
            var after = Parse(file, yaml, secrets);
            return ReviewChange(existing, after, yaml);
        }
        catch (Exception ex) when (FileError(ex)) { throw Changed(); }
    }

    public SkillBundleEdit ReviewDelete(string name)
    {
        string key = Lookup(name) ?? throw new ArgumentException("Choose a valid bundle name.");
        try
        {
            var source = Scan(Secrets()).Entries.GetValueOrDefault(key) ??
                throw new InvalidOperationException("No unambiguous bundle matches that name.");
            return ReviewChange(source, null, null);
        }
        catch (Exception ex) when (FileError(ex)) { throw Changed(); }
    }

    private SkillBundleEdit ReviewChange(BundleDefinition? original, SkillBundleInfo? after, string? yaml)
    {
        string path = Folder + "/" + (original?.Info ?? after!).FileName;
        CheckWritable(_profile.Resolve(path), original != null);
        int missing = LibraryIdentity.CountMissingParents(_profile, path);
        string identity = LibraryIdentity.Capture(_profile, [path], missingParents: [missing]);
        if (original != null && identity != original.Source.Identity) throw Changed();
        return new(this, original, after, yaml, identity, missing);
    }

    private static void CheckWritable(string full, bool existing)
    {
        if (LibraryIdentity.Exists(full) != existing) throw Changed();
        if (existing && ((File.GetAttributes(full) & FileAttributes.ReadOnly) != 0 ||
            !OperatingSystem.IsWindows() && (File.GetUnixFileMode(full) &
                (UnixFileMode.UserWrite | UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.StickyBit)) !=
                    UnixFileMode.UserWrite)) throw Changed();
    }

    private void Verify(SkillBundleEdit edit)
    {
        string path = Folder + "/" + edit.FileName;
        var secrets = Secrets();
        var scan = Scan(secrets);
        string slug = (edit.Before ?? edit.After!).Slug;
        var current = scan.Entries.GetValueOrDefault(slug);
        if (scan.Blocked.Contains(slug) || current?.Info.FileName != edit.Before?.FileName ||
            current?.Source != edit.Original?.Source || current == null && scan.Count >= MaxFiles) throw Changed();
        CheckWritable(_profile.Resolve(path), current != null);
        if (LibraryIdentity.Capture(_profile, [path], missingParents: [edit.MissingParents], reviewed: edit.Identity) != edit.Identity)
            throw Changed();
        if (edit.AfterYaml != null)
        {
            ValidateFileName(edit.FileName, secrets);
            Parse(edit.FileName, edit.AfterYaml, secrets);
        }
    }

    public async Task ApplyAsync(SkillBundleEdit edit, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(edit);
        token.ThrowIfCancellationRequested();
        if (edit.Owner != this || Interlocked.Exchange(ref edit.Applied, 1) != 0)
            throw new InvalidOperationException("Review this change again in the active profile.");
        try
        {
            Verify(edit);
            using var lease = await LibraryLease.AcquireAsync(_profile, token).ConfigureAwait(false);
            Verify(edit);
            string root = _profile.Resolve(Folder);
            Directory.CreateDirectory(root);
            var parent = FileAccessPolicy.Stamp(_profile.Resolve(Folder), directory: true);
            using var pin = FileAccessPolicy.HoldPlanFolder(root, parent);
            void Check()
            {
                Verify(edit);
                FileAccessPolicy.CheckPlanHandle(pin, parent, directory: true);
                if (FileAccessPolicy.Stamp(_profile.Resolve(Folder), directory: true) != parent) throw Changed();
                token.ThrowIfCancellationRequested();
            }
            var destination = _profile.Resolve(Folder + "/" + edit.FileName);
            Check();
            if (edit.AfterYaml == null)
                Remove(destination, edit.Original!.Source, Check);
            else
            {
                var stamp = _profile.WriteAtomic(destination, Utf8.GetBytes(edit.AfterYaml), edit.Before != null, null, Check);
                if (FileAccessPolicy.Stamp(_profile.Resolve(destination)) != stamp ||
                    ReadSource(_profile, Folder + "/" + edit.FileName, MaxFileBytes).Text != edit.AfterYaml) throw Changed();
            }
        }
        catch (Exception ex) when (FileError(ex)) { throw Changed(); }
        // Publication has committed. A settings read failure must not report a failed write.
        try { Refresh(); }
        catch (InvalidOperationException) { }
    }

    // Move the leaf aside first. A late replacement is returned only to an empty destination.
    private void Remove(string full, BundleSource before, Action verify)
    {
        var stamp = FileAccessPolicy.Stamp(full);
        using var held = FileAccessPolicy.PinGitPointer(full, stamp);
        string stage = Folder + "/.bundle-remove-" + Guid.NewGuid().ToString("N");
        string temporary = _profile.Resolve(stage);
        verify();
        File.Move(full, temporary, overwrite: false);
        try
        {
            if (ReadSource(_profile, stage, MaxFileBytes).Digest != before.Digest ||
                FileAccessPolicy.Stamp(_profile.Resolve(temporary)) != stamp) throw Changed();
            FileAccessPolicy.CheckPlanHandle(held, stamp);
            File.Delete(temporary);
        }
        catch
        {
            if (!LibraryIdentity.Exists(_profile.Resolve(full)) && LibraryIdentity.Exists(_profile.Resolve(temporary)))
                File.Move(temporary, full, overwrite: false);
            throw;
        }
    }
}
