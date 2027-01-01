using System.Text;
using System.Text.Json;
using Hermes.Core;
using Hermes.Documents;

namespace Hermes.Tools;

internal sealed partial class WorkspaceFiles(FileAccessPolicy scope, bool checkpoints)
{
    internal const int MaxFileBytes = 8 * 1024 * 1024;
    private const int OutputBudget = 100_000;

    // Independent sessions can approve edits concurrently. Recheck the approved bytes under a short lock.
    private static readonly Lock CommitLock = new();

    internal ToolResult Read(JsonElement args, CancellationToken token)
    {
        var path = scope.Resolve(args.Require("path"));
        if (Directory.Exists(path))
            return List(path, token);
        var offset = args.Number("offset", 1, -2_000, int.MaxValue);
        var limit = args.Number("limit", 2000, 1, 2000);
        var data = scope.ReadBytes(path, MaxFileBytes);
        var extracted = SqlitePreview.IsDatabase(path) ? SqlitePreview.Read(data, token) : DocumentText.Read(path, data, token);
        var original = (extracted ?? WorkspaceText.Load(path, data).Content).ReplaceLineEndings("\n");
        var text = WorkspaceText.ForModel(path, original);
        var total = text.Count('\n') + (text.Length == 0 || text.EndsWith('\n') ? 0 : 1);
        if (offset < 0)
        {
            limit = Math.Min(-offset, limit);
            offset = Math.Max(1, total + offset + 1);
        }
        offset = Math.Max(1, offset);
        var output = new StringBuilder();
        var end = offset - 1;
        var clipped = false;
        int opens = 0, closes = 0;
        using var reader = new StringReader(text);
        for (var i = 1; i <= total && i - offset < limit; i++)
        {
            token.ThrowIfCancellationRequested();
            var line = reader.ReadLine()!;
            if (i < offset)
                continue;
            if (line.Length + output.Length + 12 > OutputBudget)
            {
                if (end >= offset)
                    break;
                var cut = Math.Min(line.Length, OutputBudget - 16);
                if (char.IsHighSurrogate(line[cut - 1])) cut--;
                line = line[..cut] + "…";
                clipped = true;
            }
            if (line.StartsWith("<<<<<<< ", StringComparison.Ordinal)) opens++;
            if (line.StartsWith(">>>>>>> ", StringComparison.Ordinal)) closes++;
            output.Append(i).Append('|').Append(line).Append('\n');
            end = i;
        }
        var masked = text != original;
        var display = output.ToString();
        var conflicts = Math.Min(opens, closes);
        var hint = total == 0 ? "File is empty." : offset > total ?
            $"Offset {offset} is beyond the end of the file. Retry with offset <= {total}." :
            clipped ? "An oversized line was clipped. Whole-file replacement requires a complete read." : null;
        ReadPage(path, data, display, extracted == null && !masked && !clipped, offset, end, total);
        return ToolJson.Result(new
        {
            content = display, total_lines = total, file_size = data.Length, is_binary = false,
            truncated = end < total || clipped, truncated_lines = clipped, redacted = masked, extracted_document = extracted != null,
            next_offset = end < total ? end + 1 : (int?)null,
            conflict_blocks = conflicts > 0 ? conflicts : (int?)null,
            _hint = conflicts > 0 ? "Resolve the Git merge-conflict markers in this range before editing around them." : null,
            hint
        });
    }

    private ToolResult List(string folder, CancellationToken token)
    {
        var entries = new List<object>();
        var total = 0;
        foreach (var item in Entries(folder))
        {
            token.ThrowIfCancellationRequested();
            if (++total > 1000)
                break;
            entries.Add(new
            {
                name = item.Name, type = item is DirectoryInfo ? "directory" : "file",
                size = item is FileInfo f ? f.Length : (long?)null
            });
        }
        return ToolJson.Result(new
        {
            path = scope.Relative(folder), type = "directory", entries, total_entries = total, truncated = total > entries.Count
        });
    }

    private IEnumerable<FileSystemInfo> Entries(string folder)
    {
        var entries = new DirectoryInfo(scope.Resolve(folder)).EnumerateFileSystemInfos("*", new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        });
        foreach (var item in entries)
        {
            if (FileAccessPolicy.IsRestricted(item.Name))
                continue;
            try
            {
                scope.Resolve(item.FullName);
                if (item is FileInfo && !FileAccessPolicy.IsRegular(item.FullName))
                    continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            yield return item;
        }
    }

    internal async Task<ToolResult> EditAsync(JsonElement args, bool patch, ApprovalHandler approve, CancellationToken token)
    {
        if (patch && !string.IsNullOrWhiteSpace(args.Text("patch")))
        {
            if (!string.IsNullOrEmpty(args.Text("path")) || !string.IsNullOrEmpty(args.Text("old_string")))
                throw new ArgumentException("Use a patch body or a single find-and-replace edit in one call.");
            return await ApplyPatchAsync(args.Require("patch"), approve, token).ConfigureAwait(false);
        }
        var path = scope.Resolve(args.Require("path"));
        if (Directory.Exists(path))
            throw new ArgumentException("Choose a file, not a directory.");
        var edit = LoadFile(path, out var snapshot);
        var source = edit.Original;
        var original = source?.Content;
        if (patch && original == null)
            throw new FileNotFoundException("patch requires an existing workspace file.");
        var hash = snapshot == null ? null : Digest(snapshot);
        if (!patch && hash != null)
        {
            lock (CommitLock)
            {
                if (!CurrentRead(path, hash))
                    return ToolJson.Result(new
                    {
                        success = false, stale_write_blocked = true, path = scope.Relative(path),
                        error = "Call read_file for the entire current file before overwriting it. Read all pages or use patch for a targeted edit."
                    }, true);
            }
        }
        string? note = null;
        var changed = patch ? TextPatch.Apply(original!, args, token, out note) : args.Require("content", allowEmpty: true);
        if (!patch && source != null)
            changed = source.ReplaceWhole(changed);
        if (changed == original)
            return ToolJson.Result(new { success = true, no_change = true });
        ValidateCandidate(path, original, changed, token);
        var target = source == null ? WorkspaceText.New(changed) : source with { Content = changed };
        var bytes = target.Encode();
        var relative = scope.Relative(path);
        var diff = TextPatch.Diff(relative, original, changed);
        var summary = patch ? WorkspaceText.ModelDiff(relative, original, changed) : null;
        var verb = patch ? "Edit" : snapshot == null ? "Create" : "Replace";
        var warning = patch ? PatchWarning([(path, hash)]) : null;
        var explanation = (warning == null ? "" : $"{warning}\n\n") + (note == null ? "" : $"{note}\n\n");
        var approval = new ApprovalRequest(patch ? "patch" : "write_file", $"{verb} {relative}", $"{path}\n\n{explanation}{diff}");
        await ToolJson.ConfirmAsync(approve, approval, token).ConfigureAwait(false);
        var parent = Path.GetDirectoryName(path)!;
        var created = !Directory.Exists(parent);
        lock (CommitLock)
        {
            token.ThrowIfCancellationRequested();
            EnsureOpen();
            if (!Unchanged(path, source, edit.OriginalState))
                throw new IOException("The file changed while waiting for approval. Read the current file and retry.");
            edit.Current = target;
            ApplyPrepared([edit]);
            RecordCheckpoint(approval.Description, edit);
            if (!patch || CurrentRead(path, hash!))
                Remember(path, new(Digest(bytes), true));
            else
                _receipts.Remove(path);
        }

        return patch
            ? ToolJson.Result(new { success = true, diff = summary, files_modified = new[] { relative }, verified = true, note, _warning = warning })
            : ToolJson.Result(new { bytes_written = bytes.Length, dirs_created = created, verified = true, files_modified = new[] { relative } });
    }
}
