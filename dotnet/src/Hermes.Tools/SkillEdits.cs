using System.Text;
using System.Text.Json;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Tools;

public sealed partial class SkillCatalog
{
    private sealed record SkillChange(string Path, string? Original, string? NewText, byte[]? Before = null);

    private string? Snapshot(string path) => File.Exists(_profile.Resolve(path)) ? _profile.ReadText(path, MaxFileBytes) : null;

    internal async Task<ToolResult> ManageAsync(JsonElement args, ApprovalHandler approve, CancellationToken token,
        bool isTeachingSkill = false, ILibraryInbox? inbox = null)
    {
        token.ThrowIfCancellationRequested();
        bool staged = inbox?.Enabled("skills") == true;
        if (staged) FileAccessPolicy.RejectLinkedAncestors(_profile.Root);
        var operations = args.Operations();
        var name = ValidateName(operations[0].Require("name"));
        if (operations.Any(item => item.Require("name") != name))
            throw new ArgumentException("Apply a batch to one skill at a time.");
        var existing = List().FirstOrDefault(skill => skill.Name == name);
        if (existing?.IsBundled == true)
            throw new InvalidOperationException("Bundled skills are read-only. Choose a new name for a local copy.");
        if (existing == null && operations[0].Require("action") != "create")
            throw new FileNotFoundException("Create the skill before editing it.");
        var category = existing != null ? existing.Category : operations[0].Text("category");
        if (category == "") category = null;
        if (operations.Any(item => item.Text("category") is { Length: > 0 } supplied && supplied != category))
            throw new ArgumentException("Only a new skill can select a category. Edit an existing skill in its current category.");
        if (existing != null && operations[0].Require("action") == "delete" && operations.Length == 1)
        {
            if (operations[0].Text("file_path") is { Length: > 0 } file && file != MainFile)
                throw new ArgumentException("Use remove_file for a supporting file. Delete archives the entire skill.");
            if (staged)
                return StageArchive(existing, inbox!, token);
            var original = Snapshot(existing.Path);
            await ToolJson.ConfirmAsync(approve, new("skill_manage", $"Archive skill {name}",
                $"Move the entire skill and its supporting files to the profile trash.\n\n{existing.Path}"), token).ConfigureAwait(false);
            using var lease = await LibraryLease.AcquireAsync(_profile, token).ConfigureAwait(false);
            if (Snapshot(existing.Path) != original)
                throw new IOException("The skill changed during approval. Review it again.");
            Archive(existing);
            return ToolJson.Result(new { success = true, name, archived = true });
        }

        var main = existing?.Path ?? LocalPath(name, category);
        var directory = Path.GetDirectoryName(main)!;
        if (existing == null && Directory.Exists(directory))
            throw new IOException("A skill or category already exists at that location.");
        var mainBytes = staged ? ReadProposalFile(main) : null;
        var originalMain = staged ? ProposalText(mainBytes) : Snapshot(main);
        var changes = new Dictionary<string, SkillChange>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in operations)
        {
            token.ThrowIfCancellationRequested();
            var action = item.Require("action");
            var supplied = item.Text("file_path");
            var path = string.IsNullOrEmpty(supplied) || supplied == MainFile ? main :
                _profile.Resolve(Path.Join(directory, Resource(supplied)));
            if (!changes.TryGetValue(path, out var change))
            {
                var before = staged ? path == main ? mainBytes : ReadProposalFile(path) : null;
                var old = staged ? ProposalText(before) : Snapshot(path);
                change = new SkillChange(path, old, old, before);
            }
            if (path != change.Path)
                throw new ArgumentException("Use one spelling for each resource path.");
            var next = action switch
            {
                "create" when path == main && existing == null && change.NewText == null => item.Require("content"),
                "patch" when change.NewText != null && path == main && item.Text("content") != null => item.Require("content"),
                "patch" when change.NewText != null => TextPatch.Apply(change.NewText, item),
                "write_file" when path != main => item.Require("file_content", allowEmpty: true),
                "remove_file" when path != main && change.NewText != null => null,
                _ => throw new ArgumentException($"Cannot apply '{action}' to this skill file. Delete must be a separate call.")
            };
            if (next != null && (Encoding.UTF8.GetByteCount(next) > MaxFileBytes || next.Contains('\0')))
                throw new ArgumentException("Skill files are limited to 256 KiB of text.");
            changes[path] = change with { NewText = next };
        }

        if (changes.TryGetValue(main, out var updated))
            ValidateSkill(updated.NewText!, main, category);
        var edits = changes.Values.Where(c => c.NewText != c.Original).ToArray();
        if (edits.Length == 0)
            return ToolJson.Result(new { success = true, name, no_change = true });
        var preview = new StringBuilder();
        foreach (var edit in edits)
        {
            if (edit.NewText != null && SecretRedactor.Redact(edit.NewText) != edit.NewText)
                throw new ArgumentException("Remove credentials before saving this skill.");
            preview.AppendLine(TextPatch.Diff(_profile.Relative(edit.Path), edit.Original, edit.NewText));
            if (preview.Length > MaxFileBytes)
                throw new ArgumentException("Split this skill update into smaller batches for review.");
        }

        if (staged)
            return StageEdits(inbox!, name, category, main, mainBytes, edits, existing == null, isTeachingSkill, token);
        await ToolJson.ConfirmAsync(approve, new("skill_manage", $"{(existing == null ? "Create" : "Update")} skill {name}",
            preview.ToString()), token).ConfigureAwait(false);
        using (await LibraryLease.AcquireAsync(_profile, token).ConfigureAwait(false))
        {
            if (Snapshot(main) != originalMain || edits.Any(c => Snapshot(c.Path) != c.Original))
                throw new IOException("The skill changed during approval. Review it again.");
            token.ThrowIfCancellationRequested();
            ApplyChanges(edits);
            SkillUsage.Saved(_profile, name, existing == null ? (isTeachingSkill ? "learn" : "agent") : null);
        }
        return ToolJson.Result(new { success = true, name, files = edits.Select(e => _profile.Relative(e.Path)) });
    }

    private void ApplyChanges(IReadOnlyList<SkillChange> edits)
    {
        var applied = new Stack<SkillChange>();
        try
        {
            foreach (var change in edits)
            {
                WriteChange(change.Path, change.NewText, change.Original != null);
                applied.Push(change);
            }
        }
        catch
        {
            while (applied.TryPop(out var change))
                if (Snapshot(change.Path) == change.NewText)
                    WriteChange(change.Path, change.Original, change.NewText != null);
            throw;
        }
    }

    private void WriteChange(string path, string? text, bool replace)
    {
        if (text == null)
            File.Delete(_profile.Resolve(path));
        else
            _profile.WriteAtomic(path, Encoding.UTF8.GetBytes(text), replace);
    }
}
