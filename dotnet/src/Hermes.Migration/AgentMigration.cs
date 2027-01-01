using System.Text;
using Hermes.Tools;

namespace Hermes.Migration;

public enum MigrationKind
{
    Hermes,
    OpenClaw,
    ClaudeCode,
    Codex,
    Cursor
}

public static class AgentMigration
{
    /// <summary>Preview the selected source. For coding agents, Identity selects global instructions and Memory selects notes or rules.</summary>
    public static MigrationPreview Preview(MigrationKind kind, string sourceHome, string root, string profileName,
        MigrationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var selection = options ?? new MigrationOptions();
        selection = kind switch
        {
            MigrationKind.Hermes => selection,
            MigrationKind.OpenClaw => selection with { Sessions = false },
            MigrationKind.ClaudeCode or MigrationKind.Codex or MigrationKind.Cursor =>
                selection with { Provider = false, Sessions = false, Memory = selection.Memory && kind != MigrationKind.ClaudeCode },
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        using var source = MigrationSource.Capture(sourceHome, root, profileName, selection, cancellationToken, kind);
        return new MigrationPreview(source);
    }
}

internal sealed partial class MigrationSource
{
    private void ReadAgentDocuments()
    {
        Warnings.Add($"{SourceName} settings, credentials, approvals, MCP servers, scripts and sessions are excluded.");
        var memory = new NoteBuffer(this, "MEMORY.md", MemoryStore.MemoryLimit);
        if (Options.Identity)
        {
            memory.Append(ReadText(Kind == MigrationKind.ClaudeCode ? "CLAUDE.md" : "AGENTS.md"));
            Instructions = memory.Count > 0;
            if (Instructions)
                Warnings.Add("Global instructions become entries in the new profile's long-term memory.");
        }
        if (Options.Memory)
        {
            if (Kind == MigrationKind.Codex)
                ReadAgentNotes(memory, "memories");
            else if (Kind == MigrationKind.Cursor)
                ReadAgentNotes(memory, "rules");
        }
        memory.Publish();
        if (Options.Skills)
        {
            ReadSkills("skills");
            if (Kind == MigrationKind.ClaudeCode)
                Warnings.Add("Claude Code slash commands are excluded. Convert any you need into Markdown skills.");
        }
    }

    private void ReadAgentNotes(NoteBuffer memory, string relative)
    {
        string directory = _source.Resolve(relative);
        if (!Directory.Exists(directory))
            return;

        int initial = memory.Count, skipped = 0;
        var files = Directory.EnumerateFiles(directory).Take(4097).ToArray();
        if (files.Length > 4096)
            throw new InvalidDataException("More than 4,096 files in the selected notes directory. Exclude memory or reduce the selection.");
        foreach (string path in files.Order(StringComparer.Ordinal))
        {
            _token.ThrowIfCancellationRequested();
            string leaf = Path.GetFileName(path);
            if (leaf.StartsWith('.') || FileAccessPolicy.IsRestricted(leaf))
                continue;
            bool rule = Kind == MigrationKind.Cursor && leaf.EndsWith(".mdc", StringComparison.OrdinalIgnoreCase);
            if (!rule && !leaf.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                continue;
            if (ReadText(relative + "/" + leaf) is not { } text)
                continue;
            if (rule)
            {
                string? body = RuleBody(text);
                if (body == null)
                {
                    skipped++;
                    continue;
                }
                text = body;
            }
            memory.Append(text);
        }
        if (skipped > 0)
            Warnings.Add($"Skipped {skipped} Cursor rules with an unfinished metadata block.");
        if (Kind == MigrationKind.Cursor && memory.Count > initial)
            Warnings.Add("Cursor rules become profile-wide memory. File filters and other rule metadata do not apply.");
    }

    // Cursor routing metadata is discarded as a block. It is never interpreted as YAML.
    private static string? RuleBody(string source)
    {
        string normalized = source.ReplaceLineEndings("\n").TrimStart('\uFEFF', ' ', '\t', '\n');
        using var reader = new StringReader(normalized);
        if (reader.ReadLine()?.TrimEnd() != "---")
            return normalized;
        while (reader.ReadLine() is { } line)
            if (line.TrimEnd() is "---" or "...")
                return reader.ReadToEnd();
        return null;
    }

    private sealed class NoteBuffer(MigrationSource source, string name, int limit)
    {
        private const string Separator = "\n§\n";
        private readonly HashSet<string> _entries = new(StringComparer.Ordinal);
        private readonly StringBuilder _output = new();
        private int _bytes;
        internal int Count => _entries.Count;

        internal void Append(string? text)
        {
            if (text == null)
                return;
            foreach (string entry in source.Redact(text).ReplaceLineEndings("\n")
                .Split(Separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!_entries.Add(entry))
                    continue;
                _bytes += Encoding.UTF8.GetByteCount(entry) + (_output.Length > 0 ? Encoding.UTF8.GetByteCount(Separator) : 0);
                if (_bytes > TextLimit)
                    throw new InvalidDataException($"Merged {source.SourceName} notes exceed 256 KiB. Reduce the selection.");
                if (_output.Length > 0)
                    _output.Append(Separator);
                _output.Append(entry);
            }
        }

        internal void Publish()
        {
            if (_output.Length == 0)
                return;
            string content = _output.ToString();
            source.Documents.Add("memories/" + name, content);
            if (content.EnumerateRunes().Count() > limit)
                source.Warnings.Add($"{name} exceeds the native editing limit. Shorten it before adding entries.");
        }
    }
}
