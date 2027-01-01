using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hermes.Context;

namespace Hermes.Tools;

public sealed partial class SkillCurator
{
    private const string Storage = "curator";
    private const string PolicyFile = Storage + "/policy.json";
    private const string Archives = Storage + "/archives";
    private const string UsageFile = "skills/.usage.json";
    private const int MaxPolicy = 1024 * 1024;
    private const int MaxReceipts = 1024;

    private sealed record Receipt(string Id, string Name, string? Category, DateTimeOffset ArchivedAt,
        string Package, string OriginalParent, string ArchiveParent, string Usage, DateTimeOffset? RestoredAt = null)
    {
        [JsonIgnore] public string Active => SkillPath(Name, Category);
        [JsonIgnore] public string Stored => Archives + "/" + Id;
    }

    private sealed record Move(Receipt Item, bool Restore, DateTimeOffset At)
    {
        [JsonIgnore] public string Source => Restore ? Item.Stored : Item.Active;
        [JsonIgnore] public string Destination => Restore ? Item.Active : Item.Stored;
    }

    private sealed record Policy(int Version, bool Paused, string[] Pins, Receipt[] Receipts, Move? Pending)
    {
        internal Policy Settle(bool moved)
        {
            if (Pending is not { } op) throw Changed();
            Receipt[] rows = !moved ? Receipts : op.Restore
                ? Receipts.Select(x => x == op.Item ? x with { RestoredAt = op.At } : x).ToArray()
                : [.. Receipts, op.Item];
            return this with { Receipts = rows, Pending = null };
        }
    }

    private static readonly JsonSerializerOptions Strict = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 10
    };

    private static string SkillPath(string name, string? category) => category == null ? "skills/" + name : $"skills/{category}/{name}";
    private static string Parent(string path) => path[..path.LastIndexOf('/')];
    private static bool IsId(string id) => Guid.TryParseExact(id, "N", out var value) && value.ToString("N") == id;
    private static bool Hash(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigitLower);
    private static bool ValidTime(DateTimeOffset value, DateTimeOffset now) =>
        value.Offset == TimeSpan.Zero && value > DateTimeOffset.UnixEpoch && value <= now;

    private static void CheckPolicy(Policy policy, DateTimeOffset now, string[] secrets)
    {
        if (policy.Version != 1 || policy.Pins.Length > 1024 || policy.Receipts.Length > MaxReceipts ||
            !policy.Pins.SequenceEqual(policy.Pins.Distinct().Order(StringComparer.Ordinal))) throw new InvalidDataException();
        foreach (var name in policy.Pins) Name(name);
        HashSet<string> ids = [], live = [];
        foreach (var item in policy.Receipts) Check(item);
        if (policy.Pending is not { } move) return;
        if (move.Restore)
        {
            if (!policy.Receipts.Contains(move.Item) || move.Item.RestoredAt != null) throw new InvalidDataException();
        }
        else
        {
            Check(move.Item);
            if (policy.Paused || policy.Receipts.Length >= MaxReceipts || move.Item.ArchivedAt != move.At ||
                move.Item.RestoredAt != null) throw new InvalidDataException();
        }
        if (!ValidTime(move.At, now) || move.At < move.Item.ArchivedAt) throw new InvalidDataException();

        void Name(string name)
        {
            SkillCatalog.CuratorName(name);
            if (SecretRedactor.Redact(name, secrets) != name) throw new InvalidDataException();
        }

        void Check(Receipt item)
        {
            Name(item.Name);
            if (item.Category != null) Name(item.Category);
            if (!IsId(item.Id) || !ids.Add(item.Id) || !Hash(item.Package) || !Hash(item.OriginalParent) ||
                !Hash(item.ArchiveParent) || !Hash(item.Usage) || !ValidTime(item.ArchivedAt, now) ||
                (item.RestoredAt is { } restored ? !ValidTime(restored, now) || restored < item.ArchivedAt :
                    !live.Add(item.Name) || policy.Pins.Contains(item.Name)))
                throw new InvalidDataException();
        }
    }

    private (Policy Value, string? Revision) State(DateTimeOffset now, string[] secrets)
    {
        if (!LibraryIdentity.Exists(_profile.Resolve(PolicyFile))) return (new(1, false, [], [], null), null);
        var source = SkillBundleCatalog.ReadSource(_profile, PolicyFile, MaxPolicy);
        var policy = JsonSerializer.Deserialize<Policy>(source.Text, Strict) ?? throw new InvalidDataException();
        CheckPolicy(policy, now, secrets);
        if (source.Digest != Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(policy, Strict))))
            throw new InvalidDataException();
        return (policy, Digest(new { source.Identity, source.Digest }));
    }

    private sealed record Activity(DateTimeOffset? Last, bool Pin, string? Blocker, string Identity);

    private static Activity Evidence(JsonElement row, DateTimeOffset now)
    {
        const string unknown = "Missing or inconsistent usage history.";
        if (row.ValueKind != JsonValueKind.Object) return new(null, false, unknown, "");
        bool pin = false;
        string digest = Digest(row);
        try
        {
            pin = Flag("pinned");
            if (Flag("locked")) return new(null, pin, "Locked by the operator.", digest);
            if (row.GetProperty("created_by").GetString() != "agent" ||
                row.GetProperty("source").GetString() != "profile" || row.GetProperty("state").GetString() is not ("active" or "stale"))
                return new(null, pin, "Only agent-created local guides are managed.", digest);
            var created = Time("created_at") ?? throw new InvalidDataException();
            var latest = created;
            foreach (var field in new[] { "last_activity_at", "last_used_at", "last_patched_at", "last_viewed_at", "first_seen_at" })
                if (Time(field) is { } seen)
                {
                    if (seen < created) throw new InvalidDataException();
                    if (seen > latest) latest = seen;
                }
            foreach (var (count, field) in new[] { ("use_count", "last_used_at"), ("patch_count", "last_patched_at"), ("view_count", "last_viewed_at") })
            {
                if (!row.TryGetProperty(count, out var value) && count != "use_count") continue;
                if (!value.TryGetInt32(out int n) || n < 0 || n > 0 && Time(field) == null && Time("last_activity_at") == null)
                    throw new InvalidDataException();
            }
            return new(latest, pin, pin ? "Pinned in usage history." : null, digest);
        }
        catch (Exception ex) when (UnavailableSource(ex)) { return new(null, pin, unknown, digest); }

        bool Flag(string key) => row.TryGetProperty(key, out var flag) && flag.GetBoolean();
        DateTimeOffset? Time(string key)
        {
            if (!row.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return null;
            string raw = value.GetString() ?? throw new InvalidDataException();
            if (!raw.EndsWith('Z') && !raw.EndsWith("+00:00", StringComparison.Ordinal) ||
                !DateTimeOffset.TryParseExact(raw, ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"],
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) || !ValidTime(date, now))
                throw new InvalidDataException();
            return date;
        }
    }

    private (JsonElement Data, string? Revision) Usage()
    {
        if (!LibraryIdentity.Exists(_profile.Resolve(UsageFile))) return (JsonElement.Parse("{}"), null);
        var source = SkillBundleCatalog.ReadSource(_profile, UsageFile, 2 * 1024 * 1024);
        var rows = JsonElement.Parse(source.Text, new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
        if (rows.ValueKind != JsonValueKind.Object || rows.GetPropertyCount() > 8192 ||
            rows.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != rows.GetPropertyCount())
            throw new InvalidDataException();
        return (rows, Digest(new { source.Identity, source.Digest }));
    }
}
