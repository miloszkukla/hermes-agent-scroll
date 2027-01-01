using System.Text;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Tools;

/// <summary>A local snapshot for a reviewed addition. It never becomes part of a provider request.</summary>
internal sealed class SkillLessonSource(SkillInfo info, byte[] bytes)
{
    internal SkillInfo Info { get; } = info;
    internal string? Identity { get; init; }
    internal string Text { get; } = FileAccessPolicy.Decode(bytes);
    internal DateTime LastWriteUtc { get; } = File.GetLastWriteTimeUtc(info.Path);
    internal ReadOnlyMemory<byte> Bytes { get; } = bytes;
}

public sealed partial class SkillCatalog
{
    internal SkillLessonSource ReadForLesson(string name)
    {
        var info = Find(name);
        var scope = info.IsBundled ? Package : _profile;
        FileAccessPolicy.RejectLinkedAncestors(scope.Root);
        if (info.IsBundled) return new SkillLessonSource(info, scope.ReadBytes(info.Path, MaxFileBytes));
        var path = _profile.Relative(info.Path);
        var identity = LibraryIdentity.Capture(_profile, [path]);
        var bytes = ReadProposalFile(info.Path);
        if (bytes == null || identity != LibraryIdentity.Capture(_profile, [path]))
            throw new IOException("The skill changed while it was being read.");
        return new SkillLessonSource(info, bytes) { Identity = identity };
    }

    // Only the main guide can receive a new paragraph. Never rewrite its original bytes or visit supporting files.
    internal async Task<ToolResult> AppendLessonAsync(SkillLessonSource source, string lesson,
        ApprovalHandler approve, CancellationToken token, ILibraryInbox? inbox = null)
    {
        var info = source.Info;
        var original = source.Text;
        if (info.IsBundled || string.IsNullOrWhiteSpace(lesson) || lesson.Length > 800 ||
            lesson.Any(FileAccessPolicy.UnsafeControl) || original.Contains(lesson, StringComparison.OrdinalIgnoreCase))
            return ToolJson.Error("The guide cannot accept this lesson.");

        bool Current()
        {
            FileAccessPolicy.RejectLinkedAncestors(_profile.Root);
            var active = Find(info.Name);
            return !active.IsBundled && active.Path == info.Path &&
                source.Identity == LibraryIdentity.Capture(_profile, [_profile.Relative(info.Path)]) &&
                source.Bytes.Span.SequenceEqual(ReadProposalFile(active.Path));
        }

        try
        {
            token.ThrowIfCancellationRequested();
            var newline = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var separator = original.EndsWith(newline + newline, StringComparison.Ordinal) ? "" :
                original.EndsWith(newline, StringComparison.Ordinal) ? newline : newline + newline;
            var suffix = separator + lesson + newline;
            var updated = original + suffix;
            if (source.Bytes.Length + Encoding.UTF8.GetByteCount(suffix) > MaxFileBytes ||
                SecretRedactor.Redact(updated) != updated || !Current())
                return ToolJson.Error("The reviewed guide is unavailable or changed.");
            ValidateSkill(updated, info.Path, info.Category);
            if (inbox?.Enabled("skills") == true)
            {
                var file = new LibraryFile(_profile.Relative(info.Path), source.Bytes.ToArray(),
                    [.. source.Bytes.Span, .. Encoding.UTF8.GetBytes(suffix)]);
                return StageProposal(inbox, new("skills", info.Name, info.Category, "lesson", [file],
                    Identity: source.Identity), token);
            }
            var diff = TextPatch.Diff(_profile.Relative(info.Path), original, updated);
            await ToolJson.ConfirmAsync(approve, new("skill_manage", $"Append a lesson to skill {info.Name}", diff), token)
                .ConfigureAwait(false);

            using var lease = await LibraryLease.AcquireAsync(_profile, token).ConfigureAwait(false);
            if (!Current())
                return ToolJson.Error("The guide changed during review.");
            token.ThrowIfCancellationRequested();
            _profile.WriteAtomic(info.Path, [.. source.Bytes.Span, .. Encoding.UTF8.GetBytes(suffix)], replace: true);
            SkillUsage.Saved(_profile, info.Name, null);
            return ToolJson.Result(new { success = true });
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or
            InvalidOperationException or UnauthorizedAccessException or NotSupportedException)
        {
            return ToolJson.Error("The lesson was not saved.");
        }
    }
}
