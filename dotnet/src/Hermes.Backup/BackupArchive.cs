using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hermes.Application;
using Hermes.Tools;

namespace Hermes.Backup;

public static partial class ProfileBackup
{
    private const int MiB = 1024 * 1024;
    private const long TotalLimit = 1024L * MiB;
    private const int EntryLimit = 4096;
    private const string ManifestName = "manifest.json";
    private const string Format = "hermes-dotnet-profile-v1";

    private sealed record Manifest(string Format, string SourceProfile, Member[] Files);
    private static readonly JsonSerializerOptions ManifestJson = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };

    private static long LimitFor(string path) => path switch
    {
        "settings.json" or "SOUL.md" => MiB,
        SkillLedger => 2 * MiB,
        DraftEntry => 64 * MiB,
        "draft.md" => 4 * MiB,
        "memories/USER.md" or "memories/MEMORY.md" => 256 * 1024,
        "conversations.db" or "routines.db" or "kanban.db" => 512L * MiB,
        _ when IsGuide(path) => 256 * 1024,
        _ when IsBundle(path) => SkillBundleCatalog.MaxFileBytes,
        _ => throw new InvalidDataException("This backup contains an unsupported file or unsafe path.")
    };

    private static bool IsGuide(string path) => path.Split('/') switch
    {
        ["skills", var name, "SKILL.md"] => SkillSegment(name),
        ["skills", var category, var name, "SKILL.md"] => SkillSegment(category) && SkillSegment(name),
        _ => false
    };

    private static bool SkillSegment(string name) =>
        Profile.ValidName(name) && name.All(c => !char.IsAsciiLetterUpper(c));

    private static void WriteArchive(Stream file, string home, string source, BackupContents data, CancellationToken token)
    {
        using var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true);
        using (var stream = zip.CreateEntry(ManifestName).Open())
            JsonSerializer.Serialize(stream, new Manifest(Format, source, data.Members.ToArray()), ManifestJson);
        foreach (var member in data.Members)
        {
            token.ThrowIfCancellationRequested();
            using var input = File.OpenRead(Path.Combine(home, member.Path));
            using var output = zip.CreateEntry(member.Path, CompressionLevel.Fastest).Open();
            if (Digest(input, member.Length, token, output) != member.Sha256)
                throw new IOException("Backup data changed during compression.");
        }
    }

    private static Manifest ReadArchive(string archive, string extracted, string? expected, CancellationToken token,
        out string fingerprint)
    {
        archive = ArchivePath(archive);
        if (!FileAccessPolicy.IsRegular(archive))
            throw new IOException("Choose a regular native backup archive without links.");
        using var input = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > TotalLimit + 16 * MiB)
            throw new InvalidDataException("This archive exceeds the native backup size limit.");
        fingerprint = Digest(input, input.Length, token);
        if (expected != null && expected != fingerprint)
            throw new InvalidOperationException("The selected archive changed. Preview the restore again.");
        int count = CheckDirectoryBounds(input);
        input.Position = 0;
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count != count)
            throw new InvalidDataException("Unexpected file count in the backup.");
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        var bundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            string path = entry.FullName;
            long limit = path == ManifestName ? 2 * MiB : LimitFor(path);
            if (path.StartsWith(BundlePrefix, StringComparison.Ordinal)) RegisterBundle(bundles, path);
            int kind = (entry.ExternalAttributes >> 16) & 0xF000;
            if (entry.IsEncrypted || kind is not (0 or 0x8000) ||
                (entry.ExternalAttributes & (int)(FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                entry.Length < 0 || entry.Length > limit || !entries.TryAdd(path, entry))
                throw new InvalidDataException("The archive contains a duplicate, link, encrypted, oversized or non-regular file.");
            if (path != ManifestName && (total += entry.Length) > TotalLimit)
                throw new InvalidDataException("The uncompressed backup exceeds 1 GiB.");
        }
        if (!entries.Remove(ManifestName, out var metadata) || !entries.ContainsKey("settings.json"))
            throw new InvalidDataException("Select a native Hermes profile backup with a manifest.");
        Manifest? manifest;
        try
        {
            using var stream = metadata.Open();
            using var buffer = new MemoryStream();
            Digest(stream, metadata.Length, token, buffer);
            manifest = JsonSerializer.Deserialize<Manifest>(buffer.ToArray(), ManifestJson);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The backup manifest is malformed.");
        }
        if (manifest == null || manifest.Format != Format || !Profile.ValidName(manifest.SourceProfile) ||
            manifest.Files.Length != entries.Count)
            throw new InvalidDataException("The backup manifest format, profile or file count is invalid.");

        var destination = new FileAccessPolicy(extracted);
        foreach (var member in manifest.Files)
        {
            token.ThrowIfCancellationRequested();
            if (member == null || !entries.Remove(member.Path, out var entry) || member.Length != entry.Length)
                throw new InvalidDataException("The backup file list does not match the manifest.");
            // Every path was matched against LimitFor. No directory entries,
            // platform-specific separators or external resource files are accepted.
            string path = destination.Resolve(member.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var source = entry.Open();
            using var output = PrivateFile(path);
            if (Digest(source, member.Length, token, output) != member.Sha256)
                throw new InvalidDataException("A backup entry failed its integrity check.");
        }
        input.Position = 0;
        if (Digest(input, input.Length, token) != fingerprint)
            throw new IOException("The archive changed while it was being read.");
        return manifest;
    }

    // Native exports never need multi-volume ZIP, ZIP64 or a comment. Bound
    // the central directory before ZipArchive materializes its entry objects.
    private static int CheckDirectoryBounds(Stream input)
    {
        Span<byte> end = stackalloc byte[22];
        if (input.Length < end.Length) throw new InvalidDataException("The selected ZIP is incomplete.");
        input.Position = input.Length - end.Length;
        input.ReadExactly(end);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(end[10..]);
        long length = BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
        long offset = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(end) != 0x06054b50 ||
            BinaryPrimitives.ReadUInt32LittleEndian(end[4..]) != 0 ||
            BinaryPrimitives.ReadUInt16LittleEndian(end[8..]) != count || count is < 2 or > EntryLimit + 1 ||
            length > 2 * MiB || length < 46 * count || offset + length != input.Length - end.Length ||
            BinaryPrimitives.ReadUInt16LittleEndian(end[20..]) != 0)
            throw new InvalidDataException("Select a single, complete native profile ZIP archive.");
        return count;
    }

    private static string Digest(Stream input, long expected, CancellationToken token, Stream? output = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[(int)Math.Min(expected, 128 * 1024)];
        while (expected > 0)
        {
            token.ThrowIfCancellationRequested();
            int read = input.Read(buffer, 0, (int)Math.Min(expected, buffer.Length));
            if (read == 0) throw new InvalidDataException("A backup entry is incomplete.");
            output?.Write(buffer, 0, read);
            hash.AppendData(buffer, 0, read);
            expected -= read;
        }
        if (input.ReadByte() != -1) throw new InvalidDataException("A backup entry exceeds the declared length.");
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
