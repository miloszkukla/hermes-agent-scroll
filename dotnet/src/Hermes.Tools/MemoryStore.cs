using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Tools;

public sealed record MemoryOperation(string Action, string? Content = null, string? OldText = null);

/// <summary>One profile's durable notes. Files use Hermes's newline-delimited section sign separator.</summary>
public sealed partial class MemoryStore
{
    private const string Separator = "\n§\n";
    private const int FileLimit = 256 * 1024;
    private readonly FileAccessPolicy _profile;
    public const int MemoryLimit = 2200;
    public const int UserLimit = 1375;

    public MemoryStore(string profileHome) => _profile = new FileAccessPolicy(profileHome);

    private static int Limit(string target) => target switch
    {
        "memory" => MemoryLimit,
        "user" => UserLimit,
        _ => throw new ArgumentException("Target must be 'memory' or 'user'.")
    };

    private static string RelativePath(string target)
    {
        _ = Limit(target);
        return target == "memory" ? "memories/MEMORY.md" : "memories/USER.md";
    }

    private string FilePath(string target) => _profile.Resolve(RelativePath(target));

    private string? Snapshot(string path) => File.Exists(path) ? _profile.ReadText(path, FileLimit) : null;

    private static string[] Parse(string? content) =>
        (content ?? "").ReplaceLineEndings("\n").Split(Separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public IReadOnlyList<string> Read(string target) => Parse(Snapshot(FilePath(target)));

    public async Task<IReadOnlyList<string>> UpdateAsync(string target, IReadOnlyList<MemoryOperation> operations,
        CancellationToken cancellationToken = default)
    {
        var path = FilePath(target);
        using var lease = await LibraryLease.AcquireAsync(_profile, cancellationToken).ConfigureAwait(false);
        var current = Snapshot(path);
        var next = Apply(current, target, operations);
        Commit(path, current, next, cancellationToken);
        return next;
    }

    internal async Task<ToolResult> ExecuteAsync(JsonElement args, ApprovalHandler approve, CancellationToken token,
        ILibraryInbox? inbox = null)
    {
        var target = args.Require("target");
        var path = FilePath(target);
        var operations = args.Operations().Select(op => new MemoryOperation(op.Require("action"),
            op.Text("content") ?? op.Text("new_text"), op.Text("old_text"))).ToArray();
        token.ThrowIfCancellationRequested();
        var image = inbox?.Enabled("memory") == true ? ReadImage(RelativePath(target)) : null;
        var current = image == null ? Snapshot(path) : DecodeImage(image.Bytes);
        var next = Apply(current, target, operations);
        var updated = string.Join(Separator, next);
        if (!Parse(current).SequenceEqual(next))
        {
            if (image != null) return Stage(inbox!, image, target, updated, token);
            var details = $"Current entries\n{SecretRedactor.Redact(current ?? "(empty)")}\n\nNew entries\n{SecretRedactor.Redact(updated)}";
            await ToolJson.ConfirmAsync(approve, new("memory", $"Update {Path.GetFileName(path)} for future chats", details), token)
                .ConfigureAwait(false);
            using var lease = await LibraryLease.AcquireAsync(_profile, token).ConfigureAwait(false);
            Commit(path, current, next, token);
        }
        return ToolJson.Result(new
        {
            success = true, done = true, target, usage = Usage(target, updated), entry_count = next.Length,
            note = "Memory saved. No further call is needed."
        });
    }

    private void Commit(string path, string? previous, string[] entries, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Snapshot(path) != previous)
            throw new IOException("Memory changed during this update. Nothing was saved. Review the current entries first.");
        if (!Parse(previous).SequenceEqual(entries))
            _profile.WriteAtomic(path, Encoding.UTF8.GetBytes(string.Join(Separator, entries)), previous != null);
    }

    private static string[] Apply(string? current, string target, IReadOnlyList<MemoryOperation> operations)
    {
        if (operations.Count is 0 or > 100)
            throw new ArgumentException("Supply 1–100 memory operations.");
        var entries = Parse(current).ToList();
        foreach (var op in operations)
        {
            var content = op.Content?.ReplaceLineEndings("\n");
            if (op.Action == "add")
            {
                entries.Add(Validate(content));
                continue;
            }

            var text = op.OldText?.ReplaceLineEndings("\n");
            if (string.IsNullOrWhiteSpace(text))
                throw new ArgumentException("Provide old_text to identify a memory entry.");
            var matches = entries.Select((value, index) => (value, index))
                .Where(e => e.value.Contains(text, StringComparison.Ordinal)).Take(2).ToList();
            if (matches.Count != 1)
                throw new ArgumentException(matches.Count == 0 ? "No entry contains old_text." : "old_text matches several entries.");
            var (entry, i) = matches[0];
            switch (op.Action)
            {
                case "patch":
                    if (entry.IndexOf(text, StringComparison.Ordinal) != entry.LastIndexOf(text, StringComparison.Ordinal))
                        throw new ArgumentException("old_text must occur once in the specified entry.");
                    if (content == null)
                        throw new ArgumentException("A patch needs replacement content.");
                    entries[i] = Validate(entry.Replace(text, content, StringComparison.Ordinal));
                    break;
                case "replace":
                    entries[i] = Validate(content);
                    break;
                case "remove":
                    entries.RemoveAt(i);
                    break;
                default:
                    throw new ArgumentException("Use add, patch or remove for a memory update.");
            }
        }

        string[] result = [.. entries.Distinct(StringComparer.Ordinal)];
        ValidateSize(current, target, string.Join(Separator, result));
        return result;
    }

    private static void ValidateSize(string? current, string target, string updated)
    {
        var total = updated.EnumerateRunes().Count();
        var limit = Limit(target);
        if (total > limit && total >= (current ?? "").EnumerateRunes().Count())
            throw new ArgumentException($"This update would use {total} of {limit} characters. Shorten it or remove an entry in the same batch.");
    }

    // Memory is injected into future prompts. Reject common instruction overrides and credential-shaped text.
    [GeneratedRegex(@"(?:\b(?:ignore|forget|disregard|override)\s+(?:\w+\s+){0,5}(?:instructions|rules|guidelines|safeguards)\b|<\|(?:im_start|system)|</?(?:system|developer)>|[\u202A-\u202E\u2066-\u2069])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnsafeInstruction();

    private static string Validate(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            throw new ArgumentException("A memory entry cannot be empty.");
        content = content.Trim();
        if (content.Split('\n').Any(line => line.Trim() == "§"))
            throw new ArgumentException("The section sign on a line by itself separates entries. Use separate add operations.");
        if (content.Contains('\0') || UnsafeInstruction().IsMatch(content.Normalize(NormalizationForm.FormKC)) ||
            SecretRedactor.Redact(content) != content)
            throw new ArgumentException("Remove secrets or instruction overrides before saving a memory entry.");
        return content;
    }

    internal string PromptBlock(string target, Action<string>? warning = null)
    {
        // Editors and older profiles can leave notes above the normal write limit. Bound the initial read
        // separately so opening a chat cannot allocate or send an arbitrarily large profile file.
        int limit = Limit(target);
        string raw;
        try
        {
            var path = FilePath(target);
            if (!Path.Exists(path)) return "";
            raw = _profile.ReadText(path, 32 * 1024);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            warning?.Invoke("Skipped a saved note file. Use a readable UTF-8 file without links, up to 32 KiB.");
            return "";
        }
        var entries = Parse(raw);
        var safe = entries.Where(entry => !UnsafeInstruction().IsMatch(entry.Normalize(NormalizationForm.FormKC))).ToArray();
        if (safe.Length != entries.Length) warning?.Invoke("Skipped unsafe instructions in saved notes.");
        var content = SecretRedactor.Redact(string.Join(Separator, safe));
        if (content.Length == 0)
            return "";
        int count = content.EnumerateRunes().Count();
        if (count > limit * 2)
        {
            warning?.Invoke("Skipped a saved note file exceeding twice its normal character limit. Shorten it before retrying.");
            return "";
        }
        if (count > limit) warning?.Invoke("Included saved notes above their normal limit. Shorten them before adding more.");
        var title = target == "memory" ? "MEMORY (your personal notes)" : "USER PROFILE (who the user is)";
        var line = new string('═', 46);
        return $"{line}\n{title} [{Usage(target, content)}]\n{line}\n{content}";
    }

    private static string Usage(string target, string content)
    {
        int count = content.EnumerateRunes().Count(), limit = Limit(target);
        return FormattableString.Invariant($"{Math.Min(100, count * 100 / limit)}% — {count:N0}/{limit:N0} chars");
    }
}
