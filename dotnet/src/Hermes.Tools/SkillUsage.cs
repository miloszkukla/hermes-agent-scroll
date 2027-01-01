using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hermes.Core;

namespace Hermes.Tools;

/// <summary>Profile-local usage counts. The existing library lease serializes native writers.</summary>
internal static class SkillUsage
{
    private const string RelativePath = "skills/.usage.json";
    private const int MaxBytes = 2 * 1024 * 1024;
    private const int MaxRecords = 8192;

    internal static JsonObject Load(FileAccessPolicy profile)
    {
        FileAccessPolicy.RejectLinkedAncestors(profile.Root);
        var path = profile.Resolve(RelativePath);
        if (!File.Exists(path)) return new JsonObject();
        var text = profile.ReadText(path, MaxBytes);
        var options = new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false };
        if (JsonNode.Parse(text, documentOptions: options) is not JsonObject records || records.Count > MaxRecords)
            throw new InvalidDataException("Invalid skill usage metadata.");
        return records;
    }

    internal static int Count(JsonNode? value) =>
        value is JsonValue scalar && long.TryParse(scalar.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture,
            out var count) ? (int)Math.Clamp(count, 0, int.MaxValue) : 0;

    private static void Bump(JsonObject row, string key) => row[key] = Math.Min(Count(row[key]), int.MaxValue - 1) + 1;

    private static void Update(FileAccessPolicy profile, string name, Action<JsonObject, string> change)
    {
        try
        {
            var path = profile.Resolve(RelativePath);
            var exists = File.Exists(path);
            var data = Load(profile);
            if (data[name] is not JsonObject row)
            {
                if (data.ContainsKey(name) || data.Count >= MaxRecords) return;
                data[name] = row = new JsonObject();
            }
            var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            change(row, now);
            row["last_activity_at"] = now;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(data);
            if (bytes.Length <= MaxBytes)
                profile.WriteAtomic(path, bytes, exists, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A failed metadata update must never turn a completed edit or activation into a reported failure.
        }
    }

    internal static void Saved(FileAccessPolicy profile, string name, string? creator) =>
        Update(profile, name, (row, now) =>
        {
            if (creator != null)
            {
                row.Clear(); // A new installation is distinct from an older skill with the same name.
                row["created_by"] = creator;
                row["created_at"] = now;
                row["use_count"] = 0;
            }
            else
            {
                Bump(row, "patch_count");
                Bump(row, "patch_generation");
                row["last_patched_at"] = now;
            }
            row["source"] = "profile";
            row["state"] = "active";
        });

    internal static void Removed(FileAccessPolicy profile, string name) =>
        Update(profile, name, (row, now) =>
        {
            row["state"] = "archived";
            row["archived_at"] = now;
        });

    internal static async Task UsedAsync(FileAccessPolicy profile, SkillInfo skill, bool viewed, CancellationToken token,
        Func<bool>? stillCurrent = null)
    {
        try
        {
            FileAccessPolicy.RejectLinkedAncestors(profile.Root);
            using var lease = await LibraryLease.AcquireAsync(profile, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (stillCurrent != null && !stillCurrent()) return;
            Update(profile, skill.Name, (row, now) =>
            {
                var source = skill.IsBundled ? "bundled" : "profile";
                if (row["state"]?.ToString() == "archived" || row["source"] is { } origin && origin.ToString() != source)
                    row.Clear();
                row["state"] = "active";
                row["source"] = source;
                Bump(row, "use_count");
                row["last_used_at"] = now;
                if (viewed)
                {
                    Bump(row, "view_count");
                    row["last_viewed_at"] = now;
                }
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // The profile may be read-only or busy. Keep the requested guide available.
        }
    }
}

public sealed partial class SkillCatalog
{
    // The graph consults only the requested names and never walks supporting resource trees.
    internal IReadOnlyList<SkillInfo> ActivitySkills(IReadOnlySet<string> candidates, CancellationToken token,
        out bool truncated)
    {
        truncated = false;
        if (candidates.Count == 0) return [];
        var root = _profile.Resolve("skills");
        var found = new Dictionary<string, SkillInfo>(StringComparer.Ordinal);
        var remaining = 4096;
        void Check(string directory, string? category)
        {
            var name = Path.GetFileName(directory);
            if (candidates.Contains(name) && !found.ContainsKey(name) &&
                TryReadMetadata(_profile, directory, category, false) is { } info)
                found.Add(name, info);
        }

        if (Directory.Exists(root))
        {
            foreach (var directory in Children(root))
            {
                token.ThrowIfCancellationRequested();
                if (--remaining < 0) { truncated = true; break; }
                if (File.Exists(Path.Join(directory, MainFile)))
                    Check(directory, null);
                else
                {
                    var category = Path.GetFileName(directory);
                    foreach (var child in Children(_profile.Resolve(directory)))
                    {
                        token.ThrowIfCancellationRequested();
                        if (--remaining < 0) { truncated = true; break; }
                        Check(child, category);
                    }
                }
                if (found.Count == candidates.Count || truncated) break;
            }
        }
        foreach (var bundled in Bundled.Value)
            if (candidates.Contains(bundled.Name))
                found.TryAdd(bundled.Name, bundled);
        return found.Values.ToArray();
    }

    /// <summary>Load a guide for actual activation. Ordinary Read and List calls leave usage unchanged.</summary>
    public async Task<string> ReadForUseAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var skill = Find(name);
        var text = Read(skill, null);
        await SkillUsage.UsedAsync(_profile, skill, false, cancellationToken).ConfigureAwait(false);
        return text;
    }

    internal async Task<ToolResult> ViewForUseAsync(JsonElement args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = ViewTool(args, out var skill);
        if (!result.IsError && args.Text("file_path") is null or "" or MainFile)
            await SkillUsage.UsedAsync(_profile, skill, true, token).ConfigureAwait(false);
        return result;
    }
}
