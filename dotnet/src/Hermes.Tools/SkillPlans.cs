using System.Text;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Tools;

public sealed partial class SkillCatalog
{
    private const int ProposalFileLimit = 64;
    private const int ProposalByteLimit = 1024 * 1024;

    private static string? ProposalText(byte[]? bytes) => bytes == null ? null : FileAccessPolicy.Decode(bytes);

    private ToolResult StageEdits(ILibraryInbox inbox, string name, string? category, string main, byte[]? mainBytes,
        SkillChange[] edits, bool creating, bool teaching, CancellationToken token)
    {
        LibraryFile Change(SkillChange edit)
        {
            byte[]? after = edit.NewText == null ? null : Encoding.UTF8.GetBytes(edit.NewText);
            if (after != null && edit.Before.AsSpan().StartsWith(Encoding.UTF8.Preamble))
                after = [.. Encoding.UTF8.Preamble, .. after];
            return new(_profile.Relative(edit.Path), edit.Before, after);
        }

        // Always bind the guide that owns these resources, even when only a reference changes.
        var guide = edits.FirstOrDefault(e => e.Path == main);
        var anchor = guide == null ? new LibraryFile(_profile.Relative(main), mainBytes, mainBytes) : Change(guide);
        LibraryFile[] files = [anchor, .. edits.Where(e => e.Path != main).Select(Change)];
        return StageProposal(inbox, new("skills", name, category, creating ? "create" : "update", files,
            Teaching: creating && teaching), token);
    }

    private ToolResult StageProposal(ILibraryInbox inbox, LibraryPlan plan, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (plan.Files.Any(f => f.Before == null))
            plan = plan with { MissingParents = plan.Files.Select(f => f.Before == null
                ? LibraryIdentity.CountMissingParents(_profile, f.Path) : 0).ToArray() };
        plan = plan with { Identity = plan.Identity ?? CaptureProposal(plan, token) };
        ValidatePlan(plan);
        VerifyProposal(plan, token);
        token.ThrowIfCancellationRequested();
        return inbox.Stage(plan, token);
    }

    private static string SkillFolder(LibraryPlan plan) => plan.Category == null
        ? $"skills/{plan.Target}" : $"skills/{plan.Category}/{plan.Target}";

    // Safe to run while rendering the journal. This checks only the payload, never the live library.
    internal void ValidatePlan(LibraryPlan plan)
    {
        if (plan.Area != "skills" || plan.Action is not ("create" or "update" or "archive" or "lesson") ||
            plan.Teaching && plan.Action != "create" || plan.Files is not { Length: > 0 and <= ProposalFileLimit } ||
            plan.Identity is not { Length: 64 } || !plan.Identity.All(char.IsAsciiHexDigitLower) ||
            plan.Action == "lesson" && plan.Files.Length != 1 || !LibraryIdentity.ValidCounts(plan))
            throw new InvalidDataException("A skill proposal must describe one supported action and at most 64 files.");
        ValidateName(plan.Target);
        if (plan.Category != null) ValidateName(plan.Category);
        var prefix = SkillFolder(plan) + "/";
        var paths = new Dictionary<string, (string Path, bool Directory)>(StringComparer.OrdinalIgnoreCase);
        int total = 0;
        bool changed = false;
        for (int i = 0; i < plan.Files.Length; i++)
        {
            var file = plan.Files[i];
            if (file?.Path == null || !file.Path.StartsWith(prefix, StringComparison.Ordinal) ||
                Encoding.UTF8.GetByteCount(file.Path) > 512 || SecretRedactor.Redact(file.Path) != file.Path)
                throw new InvalidDataException("Each proposed file must belong to this skill.");
            var relative = file.Path[prefix.Length..];
            ValidateResource(relative, i == 0, plan.Action == "archive");
            string current = "";
            var parts = relative.Split('/');
            for (int part = 0; part < parts.Length; ++part)
            {
                current = part == 0 ? parts[part] : current + "/" + parts[part];
                bool folder = part < parts.Length - 1;
                var key = current.Normalize(NormalizationForm.FormC);
                if (paths.TryGetValue(key, out var previous) && (!folder || previous != (current, true)))
                    throw new InvalidDataException("The proposal has duplicate or conflicting file paths.");
                paths[key] = (current, folder);
            }

            var before = CheckImage(file.Before);
            var after = CheckImage(file.After);
            if (before == null && after == null ||
                plan.Action == "create" && before != null ||
                plan.Action == "archive" && after != null ||
                i == 0 && (plan.Action != "create" && before == null || plan.Action != "archive" && after == null))
                throw new InvalidDataException("The proposed file versions do not match the skill action.");
            if (before != null && after != null &&
                file.Before.AsSpan().StartsWith(Encoding.UTF8.Preamble) != file.After.AsSpan().StartsWith(Encoding.UTF8.Preamble))
                throw new InvalidDataException("Keep the original UTF-8 byte order mark.");
            if (i == 0)
            {
                if (before != null) ValidateSkill(before, file.Path, plan.Category);
                if (after != null) ValidateSkill(after, file.Path, plan.Category);
                if (plan.Action == "lesson") ValidateLesson(before!, after!);
            }
            else if (before == after)
                throw new InvalidDataException("Only the main skill file can be an unchanged anchor.");
            changed |= before != after;
        }
        if (!changed) throw new InvalidDataException("The skill proposal does not contain a change.");

        string? CheckImage(byte[]? bytes)
        {
            if (bytes == null) return null;
            if (bytes.Length > MaxFileBytes || (total += bytes.Length) > ProposalByteLimit)
                throw new InvalidDataException("Use at most 256 KiB per skill file and 1 MiB across all old and new versions.");
            string text = FileAccessPolicy.Decode(bytes);
            if (text.Any(c => HiddenSkillText(c) && c is not ('\t' or '\r' or '\n')))
                throw new InvalidDataException("Only ordinary UTF-8 text can be staged.");
            if (SecretRedactor.Redact(text) != text)
                throw new InvalidDataException("Remove possible credentials from the skill before staging it.");
            return text;
        }
    }

    private static bool HiddenSkillText(char c) =>
        FileAccessPolicy.UnsafeControl(c) || c is '\uFEFF' or >= '\u200B' and <= '\u200F';

    private static void ValidateResource(string relative, bool main, bool archive)
    {
        if (relative.Any(HiddenSkillText) || OperatingSystem.IsWindows() && relative.Contains('~'))
            throw new InvalidDataException("Use ordinary skill resource paths without hidden characters or aliases.");
        foreach (var segment in relative.Split('/')) FileAccessPolicy.CheckPackageSegment(segment);
        if (main)
        {
            if (relative != MainFile) throw new InvalidDataException("The first file must be SKILL.md.");
            return;
        }
        if (archive && relative is "README.md" or "CHANGELOG.md" or "LICENSE" or "LICENSE.md" or "LICENSE.txt")
            return;
        Resource(relative);
    }

    private static void ValidateLesson(string original, string updated)
    {
        var newline = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var separator = original.EndsWith(newline + newline, StringComparison.Ordinal) ? "" :
            original.EndsWith(newline, StringComparison.Ordinal) ? newline : newline + newline;
        var prefix = original + separator;
        if (updated.Length <= prefix.Length + newline.Length || !updated.StartsWith(prefix, StringComparison.Ordinal) ||
            !updated.EndsWith(newline, StringComparison.Ordinal))
            throw new InvalidDataException("A lesson must append a paragraph without rewriting the guide.");
        var lesson = updated[prefix.Length..^newline.Length];
        if (string.IsNullOrWhiteSpace(lesson) || lesson.Length > 800 || lesson.Any(FileAccessPolicy.UnsafeControl) ||
            original.Contains(lesson, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A lesson must be one new paragraph of at most 800 characters.");
    }
}
