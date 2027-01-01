using Hermes.Application;
using Hermes.Backup;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private int Backup(CancellationToken token)
    {
        bool restore = _args.Command == "restore" || _args.Action == "restore";
        bool previewOnly = _args.Command == "backup" && _args.Action == "preview";
        bool apply = _args.Has("apply");
        int index = _args.Command == "backup" && _args.Action is "export" or "preview" or "restore" ? 2 : 1;
        string option = restore ? "input" : "output";
        foreach (var key in _args.Keys)
            if (key is not ("home" or "format" or "json" or "quiet" or "apply" or "dry-run") &&
                key != option && key != (restore ? "name" : "profile"))
                throw new ArgumentException($"Unsupported archive option --{key}. Use --apply to approve the operation.");
        if (_args.Get("format") is not (null or "text" or "json"))
            throw new ArgumentException("Choose text or JSON output for archive operations.");
        if (previewOnly && apply)
            throw new ArgumentException("Use backup export FILE.zip --apply to create a private archive.");
        if (_args.At(index + 1) != null || _args.Has(option) && _args.At(index) != null)
            throw new ArgumentException("Supply exactly one archive path.");
        string file = _args.Get(option) ?? _args.Require(index, "Supply the path of a native profile archive.");
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        string root = _args.Get("home") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HermesDotNet");

        // A preview must not create either a destination profile or an empty source.
        BackupPreview preview;
        if (restore)
        {
            string target = _args.Get("name") ?? throw new ArgumentException("Restore requires a new profile name with --name.");
            preview = ProfileBackup.PreviewRestore(Path.GetFullPath(file), root, target, token);
            if (apply) ProfileBackup.Restore(preview, token);
        }
        else
        {
            string name = _args.Get("profile") ?? "default";
            if (!Profile.ValidName(name)) throw new ArgumentException("Choose a valid source profile name.");
            if (!Directory.Exists(Path.Combine(root, "profiles", name)))
                throw new DirectoryNotFoundException("No matching source profile exists.");
            preview = ProfileBackup.Preview(new Profile(root, name), Path.GetFullPath(file), token);
            if (apply) ProfileBackup.Create(preview, token);
        }

        string title = !apply ? "Preview only" : restore ? "Restored a new profile" : "Exported a private profile";
        var lines = new List<string>
        {
            title,
            "The archive is unencrypted and can contain private conversations and notes.",
            $"Archive      {preview.ArchivePath}",
            $"Source       {preview.SourceProfile}",
            $"Files        {preview.FileCount} ({preview.TotalBytes:N0} bytes)",
            $"Sessions     {preview.Sessions}",
            $"Projects     {preview.Projects}",
            $"Held inputs  {preview.QueuedInputs}",
            $"Draft files  {preview.LocalAttachments} in unsent local drafts",
            $"Board tasks  {preview.Tasks}",
            $"Routines     {preview.Routines}",
            $"Skills       {preview.Skills}",
            $"Bundles      {preview.Bundles}"
        };
        if (restore) lines.Add("Destination  " + preview.DestinationHome);
        lines.AddRange(preview.Files.Select(name => "  " + name));
        lines.AddRange(preview.Warnings.Select(warning => "• " + warning));
        if (!apply)
            lines.Add(restore ? "Use restore FILE.zip --name NAME --apply to restore." :
                "Use backup FILE.zip --apply to write this private archive.");
        return Print(new
        {
            applied = apply, encrypted = false, preview.IsRestore, preview.ArchivePath, preview.SourceProfile,
            preview.DestinationHome, preview.DestinationProfile, preview.FileCount, preview.TotalBytes,
            preview.Sessions, preview.Projects, preview.QueuedInputs, preview.LocalAttachments,
            preview.Tasks, preview.Routines, preview.Skills, preview.Bundles, preview.Files, preview.Warnings
        }, string.Join('\n', lines));
    }
}
