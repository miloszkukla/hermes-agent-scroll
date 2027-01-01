using System.Text.Json;
using static Hermes.Gateway.GatewayQueueProjection;

namespace Hermes.Gateway;

// Never derive the affected group from the display projection. It drops hidden rows and
// defaults missing fields, either of which could turn a partial review into a wider write.
internal static class GatewayDiscardWire
{
    internal static InvalidOperationException Stale() =>
        new("The discard review expired or the session changed. Check the original session again.");

    static InvalidDataException Bad() =>
        new("The gateway did not provide a complete, unambiguous record for this session. Nothing can be discarded.");

    static bool Absent(JsonElement row, string key) =>
        row.Get(key).ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;

    static bool NotSet(JsonElement row, string key) =>
        row.Get(key).ValueKind is JsonValueKind.False or JsonValueKind.Undefined;

    static bool Empty(JsonElement row, string key) =>
        row.Get(key).ValueKind == JsonValueKind.Undefined || row.Get(key) is { ValueKind: JsonValueKind.Array } array &&
            array.GetArrayLength() == 0;

    static bool Optional(JsonElement row, string key, string? value) =>
        row.Get(key).ValueKind == JsonValueKind.Undefined ||
            (value == null ? row.Get(key).ValueKind == JsonValueKind.Null : row.String(key) == value);

    internal static bool VisibleId(string? value) => value is { Length: > 0 and <= 256 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':');

    static void Unique(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object) throw Bad();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in row.EnumerateObject())
            if (!keys.Add(field.Name)) throw Bad();
    }

    static void Destination(JsonElement data, GatewayRewindOwner owner)
    {
        Unique(data);
        if (!Optional(data, "session_id", owner.SessionId) || !Optional(data, "stored_session_id", owner.StoredId) ||
            !Optional(data, "instance_id", owner.InstanceId) || !Optional(data, "profile_id", owner.ProfileId) ||
            !Optional(data, "profile_name", owner.ProfileName) || !NotSet(data, "archived"))
            throw Bad();
    }

    static void RowIdentity(JsonElement row, GatewayRewindOwner owner)
    {
        Destination(row, owner);
        var target = row.Get("ref");
        Destination(target, owner);
        if (target.String("session_id") != owner.SessionId || target.String("profile_id") != owner.ProfileId ||
            !VisibleId(row.String("admission_id")) || row.Number("sequence") == 0 ||
            row.Number("authority_epoch") is 0 || row.Number("authority_epoch") > owner.AuthorityEpoch)
            throw Bad();
    }

    internal static GatewayPending[] Rows(JsonElement data, GatewayRewindOwner owner, bool native)
    {
        var generation = data.Number("execution_generation");
        var raw = data.Get("pending");
        if (raw.ValueKind != JsonValueKind.Array || raw.GetArrayLength() > 128 ||
            (native || data.TryGetProperty("pending_complete", out _)) && !data.Flag("pending_complete") ||
            data.TryGetProperty("pending_count", out _) && data.Long("pending_count") != raw.GetArrayLength() ||
            !NotSet(data, "pending_truncated") || !NotSet(data, "pending_omitted") ||
            !NotSet(data, "has_more_pending") || !NotSet(data, "truncated"))
            throw Bad();
        var rows = GatewayJson.Pending(data);
        if (rows.Length != raw.GetArrayLength()) throw Bad();
        var sequences = new HashSet<long>();
        var admissions = new HashSet<string>(StringComparer.Ordinal);
        var inputs = new HashSet<string>(StringComparer.Ordinal);
        var epochs = new Dictionary<long, long>();
        for (var i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            var wire = raw[i];
            RowIdentity(wire, owner);
            if (!admissions.Add(row.AdmissionId) || !sequences.Add(wire.Number("sequence")) ||
                !ValidId(row.InputId) || !inputs.Add(row.InputId) ||
                wire.Get("outcome").ValueKind != JsonValueKind.Null ||
                wire.String("text") is not { Length: <= 262144 } || Boolean(wire, "steering") ||
                !NotSet(wire, "automation") || !Absent(wire, "display_kind") || !Absent(wire, "display_metadata") ||
                !Absent(wire, "detached_hold") || wire.Get("controls").ValueKind != JsonValueKind.Array ||
                wire.Get("controls").GetArrayLength() != row.Controls.Distinct().Count() ||
                row.Controls.Any(c => c is not ("replace" or "steer" or "send_next")) ||
                (native || wire.TryGetProperty("attachment_count", out _)) && row.AttachmentCount is not (>= 0 and <= 5))
                throw Bad();
            switch (row.Status)
            {
                case "unknown":
                    if (row.ExecutionGeneration is not > 0 || row.ExecutionGeneration > generation ||
                        row.Controls.Count != 0 || native && (row.Text.Length != 0 || row.AttachmentCount != 0))
                        throw Bad();
                    var key = row.ExecutionGeneration.Value;
                    var epoch = wire.Number("authority_epoch");
                    if (!epochs.TryAdd(key, epoch) && epochs[key] != epoch) throw Bad();
                    break;
                case "queued":
                    if (wire.Get("execution_generation").ValueKind != JsonValueKind.Null) throw Bad();
                    break;
                default:
                    throw Bad();
            }
        }
        if (native && rows.Count(p => p.Status == "queued") > 12) throw Bad();
        return rows;
    }

    internal static GatewayDiscardSnapshot Snapshot(DiscardMount mount, JsonElement data, bool native)
    {
        var owner = mount.Owner;
        Destination(data, owner);
        if (data.String("session_id") != owner.SessionId || data.String("stored_session_id") != owner.StoredId ||
            data.String("subscription_id") != mount.Subscription || data.Long("authority_epoch") != owner.AuthorityEpoch ||
            !Optional(data, "replay_epoch", mount.ReplayEpoch) || !Optional(data, "source", mount.Source) ||
            !Absent(data, "active_admission_id") || !Absent(data, "turn_started_at") ||
            !Empty(data, "prompts") || !Empty(data, "open_requests") || !Absent(data, "pending_connection") ||
            !Absent(data, "detached_hold") || !NotSet(data, "automation")) throw Bad();
        if (Boolean(data, "running"))
            throw new InvalidOperationException("Wait for the running turn to finish before reviewing lost admissions.");
        _ = Boolean(data, "queue_held");
        if (native)
        {
            if (data.String("instance_id") != owner.InstanceId || data.String("profile_id") != owner.ProfileId ||
                data.String("source") != mount.Source) throw Bad();
        }
        else
        {
            var info = data.Get("info");
            Destination(info, owner);
            if (info.String("source") != mount.Source || info.String("profile_id") != owner.ProfileId ||
                info.String("profile_name") != owner.ProfileName || data.String("replay_epoch") != mount.ReplayEpoch)
                throw Bad();
            _ = data.Number("last_sequence");
            _ = data.Number("revision");
        }
        return new(mount, data, Rows(data, owner, native));
    }

    internal static void VerifyReceipt(JsonElement result, GatewayDiscardReview review, GatewayPending member,
        bool allowUnknown = false)
    {
        var before = review.Snapshot.Rows.EnumerateArray().Single(p => p.String("admission_id") == member.AdmissionId);
        RowIdentity(result, review.Snapshot.Mount.Owner);
        bool unresolved = allowUnknown && result.String("status") == "unknown" &&
            result.Get("outcome").ValueKind == JsonValueKind.Null && Absent(result, "steer_evidence");
        if (result.String("admission_id") != member.AdmissionId ||
            !Optional(result, "input_id", member.InputId) || !Optional(result, "submission_id", member.InputId) ||
            result.Long("execution_generation") != review.ExecutionGeneration ||
            result.Long("sequence") != before.Long("sequence") ||
            result.Long("authority_epoch") != before.Long("authority_epoch") ||
            !unresolved && (result.String("status") != "terminal" ||
                result.String("outcome") is not ("interrupted" or "completed" or "failed")) ||
            !Absent(result, "steer_evidence") && result.String("steer_evidence") is not ("consumed" or "needs_confirmation" or "unknown"))
            throw Bad();
    }
}
