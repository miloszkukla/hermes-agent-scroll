using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hermes.Application;
using Hermes.Tools;

namespace Hermes.Backup;

public static partial class ProfileBackup
{
    private static readonly JsonSerializerOptions SettingsJson = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = true
    };

    private static BackupContents Capture(string sourceHome, string sourceProfile, string stagedHome, string stagedProfile,
        CancellationToken token, IReadOnlyList<SavedInput>? pending = null, bool restoring = false, LiveBundleGuard? live = null)
    {
        token.ThrowIfCancellationRequested();
        FileAccessPolicy.RejectLinkedAncestors(sourceHome);
        if (!Directory.Exists(sourceHome))
            throw new DirectoryNotFoundException("Choose an existing native profile.");
        var source = new FileAccessPolicy(sourceHome);
        live?.Check(source);
        var target = new FileAccessPolicy(stagedHome);
        var data = new BackupContents();
        long total = 0, textSize = 0;
        var settings = ReadSettings(source, data, out var saved);
        byte[] config = JsonSerializer.SerializeToUtf8Bytes(settings, SettingsJson);
        target.WriteAtomic("settings.json", config, replace: false);
        Add("settings.json");

        foreach (string name in new[] { "SOUL.md", "draft.md", "memories/USER.md", "memories/MEMORY.md" })
            if (File.Exists(source.Resolve(name))) CopyText(name);

        foreach (string path in SkillFiles(source, token)) CopyText(path);
        // An imported key-variable name must never direct a credential lookup.
        foreach (string path in SaveBundles(source, target, restoring ? settings : saved, live, token))
        {
            Add(path);
            data.Bundles++;
        }
        if (data.Bundles != 0)
            data.Warnings.Add("Skill bundle definitions can contain private text. Review their instructions and available guides before use.");
        if (File.Exists(source.Resolve(SkillLedger)))
        {
            SaveSkillLedger(source, target, token, restoring);
            Add(SkillLedger);
            data.Warnings.Add("Skill usage keeps known fields for available guides only. Archived, external and missing guides are omitted.");
        }

        foreach (string name in new[] { "conversations.db", "kanban.db", "routines.db" })
        {
            token.ThrowIfCancellationRequested();
            string path = source.Resolve(name);
            foreach (string suffix in new[] { "", "-wal", "-shm", "-journal" })
            {
                string member = source.Resolve(name + suffix);
                if (File.Exists(member) && !FileAccessPolicy.IsRegular(member))
                    throw new IOException("Backup databases and sidecars must be regular files without links.");
                if (suffix.Length > 0 && File.Exists(member) && !File.Exists(path))
                    throw new IOException("A database has sidecars but no main file. Check the original profile.");
            }
            if (!File.Exists(path)) continue;
            Snapshot(name, path, sourceProfile, stagedHome, stagedProfile, data, token, restoring);
            Add(name);
        }
        if (LocalDrafts(source, target, pending, restoring, data, token) is { } drafts)
        {
            if (!restoring) target.WriteAtomic(DraftEntry, drafts, replace: false);
            Add(DraftEntry, drafts);
        }
        token.ThrowIfCancellationRequested();
        live?.Check(source);
        return data;

        void Add(string name, byte[]? content = null)
        {
            using Stream input = content == null ? File.OpenRead(target.Resolve(name)) : new MemoryStream(content, writable: false);
            if (data.Members.Count >= EntryLimit || input.Length > LimitFor(name) || (total += input.Length) > TotalLimit)
                throw new InvalidDataException("This profile exceeds the native backup limits. See docs/Backup.md.");
            data.Members.Add(new(name, input.Length, Digest(input, input.Length, token)));
        }

        void CopyText(string name)
        {
            token.ThrowIfCancellationRequested();
            var bytes = source.ReadBytes(name, checked((int)LimitFor(name)));
            if ((textSize += bytes.Length) > 64L * MiB)
                throw new InvalidDataException("Selected profile documents exceed 64 MiB.");
            string text = new UTF8Encoding(false, true).GetString(bytes);
            if (text.Contains('\0'))
                throw new InvalidDataException("A profile document is not plain text.");
            if (IsGuide(name))
            {
                var parts = name.Split('/');
                try { SkillCatalog.ValidateSkill(text.TrimStart('\ufeff'), source.Resolve(name), parts.Length == 4 ? parts[1] : null); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    throw new InvalidDataException($"Check the format and platform requirements of {name}.");
                }
                data.Skills++;
            }
            target.WriteAtomic(name, bytes, replace: false);
            Add(name);
        }
    }

    private static IEnumerable<string> SkillFiles(FileAccessPolicy source, CancellationToken token)
    {
        int count = 0;
        foreach (string folder in Children("skills"))
        {
            string file = folder + "/SKILL.md";
            if (File.Exists(source.Resolve(file)))
            {
                yield return file;
                continue;
            }
            foreach (string child in Children(folder))
            {
                file = child + "/SKILL.md";
                if (File.Exists(source.Resolve(file))) yield return file;
            }
        }

        IEnumerable<string> Children(string relative)
        {
            string path = source.Resolve(relative);
            if (!Directory.Exists(path)) yield break;
            var directories = Directory.EnumerateDirectories(path).Take(EntryLimit + 1 - count).ToArray();
            if ((count += directories.Length) > EntryLimit)
                throw new InvalidDataException("Too many skill directories for a portable backup.");
            foreach (string child in directories.Order(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(child);
                if (!SkillSegment(name)) continue;
                source.Resolve(child);
                yield return relative + "/" + name;
            }
        }
    }

    // Allowlist settings on both export and restore. In particular a crafted
    // archive cannot point an environment credential at an arbitrary endpoint.
    private static Preferences ReadSettings(FileAccessPolicy source, BackupContents data, out Preferences saved)
    {
        Preferences original = new();
        if (File.Exists(source.Resolve("settings.json")))
        {
            try
            {
                original = JsonSerializer.Deserialize<Preferences>(source.ReadBytes("settings.json", MiB), SettingsJson)
                    ?? throw new InvalidDataException("The selected settings file is empty.");
            }
            catch (JsonException)
            {
                throw new InvalidDataException("Cannot read the selected profile settings.");
            }
        }

        var provider = ProviderPreset.All.FirstOrDefault(p => p.Kind == original.Protocol &&
            p.BaseUrl.Equals(original.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
        if (provider == null)
            data.Warnings.Add("The selected provider uses a custom endpoint. Choose a provider and model after restore.");
        var safe = new Preferences
        {
            Protocol = provider?.Kind ?? ProviderPreset.All[0].Kind,
            BaseUrl = provider?.BaseUrl ?? ProviderPreset.All[0].BaseUrl,
            KeyVariable = provider?.KeyVariable ?? "",
            Model = provider == null ? "" : original.Model,
            ContextWindow = original.ContextWindow,
            OutputTokens = original.OutputTokens,
            MaxIterations = original.MaxIterations,
            Effort = original.Effort,
            Vision = original.Vision,
            Instructions = original.Instructions,
            Theme = original.Theme,
            Artwork = Preferences.Artworks.Contains(original.Artwork) ? original.Artwork : "ascend",
            Skin = Preferences.Skins.Contains(original.Skin) ? original.Skin : "nous",
            Accent = Preferences.ValidAccent(original.Accent) ? original.Accent : "theme",
            ChatFont = Enum.IsDefined(original.ChatFont) ? original.ChatFont : ChatTypeface.Hermes,
            ChatTextSize = original.ChatTextSize is >= 12 and <= 24 ? original.ChatTextSize : 15,
            SendOnEnter = original.SendOnEnter,
            DisabledToolsets = original.DisabledToolsets,
            Access = AccessMode.Chat,
            ReadProjectFiles = false,
            CatchUpMissed = false,
            AutoReview = false
        };
        safe.Validate();
        saved = original;
        return safe;
    }
}
