using System.Security.Cryptography;
using System.Text;
using Hermes.Application;
using Hermes.Context;
using Hermes.Storage;
using Hermes.Tools;
using YamlDotNet.Core;

namespace Hermes.Migration;

/// <summary>Reads a fixed set of portable files. No directory copy, configuration execution or external lookup.</summary>
internal sealed partial class MigrationSource : IDisposable
{
    private const int TextLimit = 256 * 1024;
    private readonly FileAccessPolicy _source;
    private readonly CancellationToken _token;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly HashSet<string> _secrets = new(StringComparer.Ordinal);
    private DirectoryInfo? _snapshot;
    private long _totalText;

    internal string SourceHome => _source.Root;
    internal string Root { get; }
    internal string DestinationHome { get; }
    internal string ProfileName { get; }
    internal MigrationOptions Options { get; }
    internal MigrationKind Kind { get; private init; }
    internal bool Instructions { get; private set; }
    internal string SourceName => Kind switch
    {
        MigrationKind.ClaudeCode => "Claude Code",
        MigrationKind.Codex => "Codex CLI",
        _ => Kind.ToString()
    };
    internal Preferences Settings { get; private set; } = new();
    internal string? Provider { get; private set; }
    internal Dictionary<string, string> Documents { get; } = new(StringComparer.Ordinal);
    internal int Sessions { get; private set; }
    internal string? Database => _snapshot == null ? null : Path.Join(_snapshot.FullName, "state.db");
    internal List<string> Warnings { get; } = [];
    internal byte[] Fingerprint { get; private set; } = [];

    private MigrationSource(string sourceHome, string root, string profileName, MigrationOptions options, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceHome);
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        if (string.IsNullOrWhiteSpace(profileName) || !Profile.ValidName(profileName))
            throw new ArgumentException("Choose a valid new native profile name.", nameof(profileName));
        _source = new FileAccessPolicy(sourceHome);
        _token = token;
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        ProfileName = profileName;
        DestinationHome = Path.Combine(Root, "profiles", profileName);
        Options = options;
    }

    internal static MigrationSource Capture(string sourceHome, string root, string profileName, MigrationOptions options,
        CancellationToken token, MigrationKind kind)
    {
        token.ThrowIfCancellationRequested();
        var source = new MigrationSource(sourceHome, root, profileName, options, token) { Kind = kind };
        try
        {
            source.Read();
            return source;
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    private static void RejectLinks(string path)
    {
        for (string? part = path; part != null; part = Path.GetDirectoryName(part))
        {
            var info = new FileInfo(part);
            if (info.LinkTarget != null || info.Attributes != (FileAttributes)(-1) &&
                info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new UnauthorizedAccessException("Migration paths cannot contain links or reparse points.");
        }
    }

    private bool InSource(string path)
    {
        var prefix = Path.EndsInDirectorySeparator(SourceHome) ? SourceHome : SourceHome + Path.DirectorySeparatorChar;
        return SourceHome.Equals(path, StringComparison.OrdinalIgnoreCase) || path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    internal void CheckDestination()
    {
        RejectLinks(DestinationHome);
        if (InSource(DestinationHome))
            throw new InvalidOperationException("Choose a native profile location outside the source home.");
        if (Directory.Exists(DestinationHome) || File.Exists(DestinationHome))
            throw new InvalidOperationException("That profile already exists. Choose a new profile name.");
    }

    private void Read()
    {
        RejectLinks(SourceHome);
        if (!Directory.Exists(SourceHome))
            throw new DirectoryNotFoundException($"Choose an existing {SourceName} home directory.");
        CheckDestination();
        if (Kind == MigrationKind.Hermes)
            ReadHermes();
        else if (Kind == MigrationKind.OpenClaw)
            ReadOpenClaw();
        else
            ReadAgentDocuments();
        if (Documents.Count > 0 || Sessions > 0)
            Warnings.Add("Review imported text before use. Automatic redaction can miss sensitive information in prose.");
        if (Provider == null && Documents.Count == 0 && Sessions == 0)
            Warnings.Add("No selected portable data was found in this home.");
        // Include the interpreted settings and selected output as well as file
        // hashes. A preview must describe exactly what will be published.
        Include("settings", SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(Settings)));
        foreach (var (key, document) in Documents)
            Include("output/" + key, SHA256.HashData(Encoding.UTF8.GetBytes(document)));
        Fingerprint = _hash.GetHashAndReset();
    }

    private void ReadHermes()
    {
        if (Options.Provider && ReadText("config.yaml", 1024 * 1024) is { } config)
        {
            (Provider, Settings) = PortableSettings.Read(config, _secrets, Warnings);
            Settings.Validate();
        }
        if (Options.Identity)
            AddDocument("SOUL.md");
        if (Options.Memory)
        {
            AddDocument("memories/MEMORY.md");
            AddDocument("memories/USER.md");
        }
        if (Options.Skills)
            ReadSkills("skills");
        if (Options.Sessions && File.Exists(_source.Resolve("state.db")))
        {
            CopyDatabase();
            Sessions = SessionStore.CountForMigration(Database!, _token);
            if (Sessions > 0)
                Warnings.Add("Sessions omit original system instructions, workspace paths, private reasoning and binary attachments.");
        }
    }

    private void Include(string name, ReadOnlySpan<byte> digest)
    {
        _hash.AppendData(Encoding.UTF8.GetBytes(name));
        _hash.AppendData([0]);
        _hash.AppendData(digest);
    }

    internal string Redact(string text) => _secrets.Count == 0
        ? SecretRedactor.Redact(text)
        : SecretRedactor.Redact(text, _secrets);

    private string? ReadText(string relative, int maxBytes = TextLimit)
    {
        _token.ThrowIfCancellationRequested();
        string path = _source.Resolve(relative);
        if (!File.Exists(path))
            return null;
        byte[] bytes = _source.ReadBytes(path, maxBytes);
        _totalText += bytes.Length;
        if (_totalText > 64L * 1024 * 1024)
            throw new InvalidDataException("Selected configuration and Markdown exceed the 64 MiB limit.");
        Include(relative, SHA256.HashData(bytes));
        return FileAccessPolicy.Decode(bytes);
    }

    private void AddDocument(string relative)
    {
        if (ReadText(relative) is { } text && !string.IsNullOrWhiteSpace(text))
            Documents.Add(relative, Redact(text));
    }

    // Only named SKILL.md guides supported by the native catalog are portable.
    // Do not copy executable resources, scripts, manifests or auxiliary secrets.
    private void ReadSkills(params string[] folders)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        int skipped = 0, directories = 0;
        string? importCategory = Kind switch
        {
            MigrationKind.OpenClaw => "openclaw-imports",
            MigrationKind.ClaudeCode => "claude-code-imports",
            MigrationKind.Codex => "codex-imports",
            MigrationKind.Cursor => "cursor-imports",
            _ => null
        };
        foreach (string folder in folders.SelectMany(Children))
        {
            if (Kind == MigrationKind.Cursor)
                AddCursorSkills(folder, 1);
            else if (File.Exists(_source.Resolve(folder + "/SKILL.md")))
                AddGuide(folder, null);
            else if (Kind is MigrationKind.Hermes or MigrationKind.OpenClaw)
                foreach (string child in Children(folder))
                    AddGuide(child, Path.GetFileName(folder));
        }
        if (names.Count > 0)
            Warnings.Add("Skills include SKILL.md only. Review references to scripts and supporting files before use.");
        if (skipped > 0)
            Warnings.Add($"Skipped {skipped} duplicate, incompatible or invalid skill guides.");

        void AddCursorSkills(string folder, int depth)
        {
            if (File.Exists(_source.Resolve(folder + "/SKILL.md")))
            {
                if (SkillName(Path.GetFileName(folder)))
                    AddGuide(folder, null);
                else
                    skipped++;
                return;
            }
            if (depth >= 16)
                throw new InvalidDataException("Cursor skill categories exceed 16 levels. Exclude skills or reduce the selection.");
            foreach (string child in Children(folder))
                AddCursorSkills(child, depth + 1);
        }

        static bool SkillName(string name) => name.Length is > 0 and <= 64 && char.IsAsciiLetterOrDigit(name[0]) &&
            name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '-');

        IEnumerable<string> Children(string relative)
        {
            string root = _source.Resolve(relative);
            if (!Directory.Exists(root))
                yield break;
            var folders = Directory.EnumerateDirectories(root);
            if (Kind is MigrationKind.ClaudeCode or MigrationKind.Codex or MigrationKind.Cursor)
            {
                var children = folders.Take(4097 - directories).ToArray();
                directories += children.Length;
                if (directories > 4096)
                    throw new InvalidDataException("More than 4,096 skill directories. Exclude skills or reduce the selection.");
                folders = children;
            }
            foreach (string directory in folders.Order(StringComparer.Ordinal))
            {
                _token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(directory);
                if (FileAccessPolicy.IsRestricted(name) || name.StartsWith('.') ||
                    Kind != MigrationKind.Cursor && !SkillName(name))
                    continue;
                string child = relative + "/" + name;
                _source.Resolve(child);
                yield return child;
            }
        }

        void AddGuide(string folder, string? category)
        {
            string relative = folder + "/SKILL.md";
            string? text = ReadText(relative);
            if (text == null)
                return;
            text = Redact(text);
            try
            {
                string normalized = text.ReplaceLineEndings("\n");
                int end = normalized.IndexOf("\n---\n", StringComparison.Ordinal);
                if (end > 4)
                    PortableSettings.ValidateYaml(normalized[4..end]);
                SkillCatalog.ValidateSkill(text, _source.Resolve(relative), category);
            }
            catch (Exception ex) when (ex is ArgumentException or YamlException or InvalidDataException)
            {
                skipped++;
                return;
            }
            if (!names.Add(Path.GetFileName(folder)))
            {
                skipped++;
                return;
            }
            Documents.Add(importCategory == null ? relative : $"skills/{importCategory}/{Path.GetFileName(folder)}/SKILL.md", text);
        }
    }

    public void Dispose()
    {
        _hash.Dispose();
        _snapshot?.Delete(recursive: true);
    }
}
