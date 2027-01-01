using System.Text;
using System.Text.Json;

namespace Hermes.Gateway;

/// <summary>
/// Profiles is the set this connection is allowed to seat, not the contents of a profile directory.
/// Methods names advertised RPCs. The driver must also be running for groups.send and groups.stop.
/// Shared room text is routed to each selected member's configured provider and can incur charges.
/// </summary>
public sealed record GatewayGroupCapabilities(bool Driver, IReadOnlyList<string> Profiles, IReadOnlyList<string> Methods);
public sealed record GatewayGroupMember(string Id, string? Profile, string Handle, string DisplayName);
public sealed record GatewayGroup(string Id, string Name, IReadOnlyList<GatewayGroupMember> Members, DateTimeOffset UpdatedAt);

/// <summary>
/// Display message.user and message.member as chat rows. turn.*, room.*, authority.*
/// and member.unavailable are control or activity records and also advance Sequence.
/// </summary>
public sealed record GatewayGroupEvent(string Id, long Sequence, string Kind, string Actor, string Text,
    DateTimeOffset Timestamp, JsonElement Payload);

/// <summary>Pass LastSequence as the next sinceSequence on refresh or on a groups.changed notification.</summary>
public sealed record GatewayGroupState(GatewayGroup Group, IReadOnlyList<GatewayGroupEvent> Events, bool Working,
    bool Blocked, string? Error, long LastSequence)
{
    public string? HoldId { get; init; }
    public int Queued { get; init; }
    public IReadOnlyList<long> QueuedInputSequences { get; init; } = [];
    public bool CanResume { get; init; }
}

public sealed partial class GatewayClient
{
    /// <summary>Ask the connected owner which group methods and local profiles are available to this viewer.</summary>
    public async Task<GatewayGroupCapabilities> GroupCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        var caps = await RequestAsync("groups.capabilities", cancellationToken: cancellationToken).ConfigureAwait(false);
        return new(caps.Flag("driver"), caps.Strings("seatable_profiles"), caps.Strings("methods"));
    }

    public async Task<IReadOnlyList<GatewayGroup>> ListGroupsAsync(CancellationToken cancellationToken = default)
    {
        var connection = Connection;
        var rooms = new Dictionary<string, GatewayGroup>();
        long offset = 0;
        while (true)
        {
            var page = await connection.RequestAsync("groups.list", new { limit = 100, offset }, cancellationToken)
                .ConfigureAwait(false);
            foreach (var row in page.Items("rooms"))
            {
                var room = ReadGroup(row);
                rooms.TryAdd(room.Id, room);
            }
            if (page.Long("next_offset") is not { } next) break;
            if (next <= offset) throw new InvalidDataException("Invalid gateway group list cursor.");
            offset = next;
        }
        return rooms.Values.ToArray();
    }

    /// <summary>Seat two to six profiles. Room text may be sent to each selected member's provider.</summary>
    public async Task<GatewayGroup> CreateGroupAsync(string name, IReadOnlyList<string> profiles, string? roomId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Trim().EnumerateRunes().Count() > 200) throw new ArgumentOutOfRangeException(nameof(name));
        if (profiles.Count is < 2 or > 6 || profiles.Distinct(StringComparer.OrdinalIgnoreCase).Count() != profiles.Count)
            throw new ArgumentException("Choose two to six different local profiles.", nameof(profiles));
        roomId = GroupIdentifier(roomId ?? Guid.NewGuid().ToString("N"));
        var handles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "all", "everyone" };
        var members = profiles.Select((profile, i) =>
        {
            var handle = GroupIdentifier(profile);
            if (!handles.Add(handle))
            {
                handle = "agent" + (i + 1);
                while (profiles.Contains(handle, StringComparer.OrdinalIgnoreCase) || !handles.Add(handle)) handle += "_";
            }
            return new { member_id = profile, profile, handle, display_name = profile };
        }).ToArray();
        var result = await RequestAsync("groups.create", new { room_id = roomId, name = name.Trim(), members }, cancellationToken)
            .ConfigureAwait(false);
        return ReadGroup(result.Get("room"), roomId);
    }

    public async Task<GatewayGroupState> GetGroupAsync(string roomId, long sinceSequence = 0,
        CancellationToken cancellationToken = default)
    {
        GroupIdentifier(roomId);
        ArgumentOutOfRangeException.ThrowIfNegative(sinceSequence);
        var connection = Connection;
        var state = await connection.RequestAsync("groups.state", new { room_id = roomId }, cancellationToken)
            .ConfigureAwait(false);
        var room = ReadGroup(state.Get("room"), roomId);
        var driver = state.Get("driver_status");
        var events = new List<GatewayGroupEvent>();
        long? through = null;
        while (true)
        {
            var page = await connection.RequestAsync("groups.log", new { room_id = roomId, since_seq = sinceSequence, limit = 100 },
                cancellationToken).ConfigureAwait(false);
            through ??= page.Number("latest_seq");
            var before = sinceSequence;
            foreach (var raw in page.Items("events"))
            {
                var item = ReadGroupEvent(raw, roomId);
                if (item.Sequence != sinceSequence + 1)
                    throw new InvalidDataException("The gateway group log has a sequence gap.");
                events.Add(item);
                sinceSequence = item.Sequence;
            }
            if (page.Number("cursor") != sinceSequence || sinceSequence > page.Number("latest_seq"))
                throw new InvalidDataException("The gateway group log cursor does not match the page.");
            if (sinceSequence >= through) break;
            if (before == sinceSequence || !page.Flag("has_more"))
                throw new InvalidDataException("The gateway returned an incomplete group log.");
        }
        var snapshot = new GatewayGroupState(room, events, driver.Flag("working"), driver.Flag("blocked"),
            driver.String("last_error"), sinceSequence);
        if (driver.String("hold_id") is not { } hold) return snapshot;
        var count = driver.Get("counts").Number("queued");
        if (!snapshot.Blocked || !Guid.TryParseExact(hold, "N", out _) || count is < 1 or > 12)
            throw new InvalidDataException("Invalid group queue hold.");
        List<long> pending = [];
        foreach (var item in driver.Items("queued_input_seqs"))
        {
            if (pending.Count >= count || item.ValueKind != JsonValueKind.Number || !item.TryGetInt64(out long seq) ||
                seq <= (pending.Count == 0 ? 0 : pending[^1]) || seq > sinceSequence)
                throw new InvalidDataException("Invalid group queue order.");
            pending.Add(seq);
        }
        return snapshot with
        {
            HoldId = hold, Queued = (int)count, QueuedInputSequences = pending,
            CanResume = pending.Count == count && driver.Flag("can_resume")
        };
    }

    /// <summary>
    /// Shared room text goes to each selected member's configured provider and can incur charges.
    /// Use the same eventId and text when explicitly retrying an uncertain send.
    /// </summary>
    public async Task<GatewayGroupEvent> SendGroupAsync(string roomId, string text, string? eventId = null,
        CancellationToken cancellationToken = default)
    {
        GroupIdentifier(roomId);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (Encoding.UTF8.GetByteCount(text) > 64 * 1024) throw new ArgumentOutOfRangeException(nameof(text));
        eventId = GroupIdentifier(eventId ?? Guid.NewGuid().ToString("N"));
        var result = await RequestAsync("groups.send", new
        {
            room_id = roomId, event_id = eventId, payload = new { text, thread_id = eventId }
        }, cancellationToken).ConfigureAwait(false);
        // The server assigns a separate namespaced event_id. client_event_id is the retry key.
        if (!result.Flag("accepted") || result.String("client_event_id") != eventId)
            throw new InvalidDataException("The gateway did not acknowledge the submitted group message.");
        var item = ReadGroupEvent(result.Get("event"), roomId);
        if (item.Kind != "message.user" || item.Text != text.Trim())
            throw new InvalidDataException("The group receipt belongs to a different message.");
        return item;
    }

    public async Task<int> StopGroupAsync(string roomId, CancellationToken cancellationToken = default)
    {
        var result = await RequestAsync("groups.stop", new
        {
            room_id = GroupIdentifier(roomId), cancel_id = Guid.NewGuid().ToString("N")
        }, cancellationToken).ConfigureAwait(false);
        return checked((int)result.Number("cancelled"));
    }

    /// <summary>Release only the reviewed room queue. Never clears a gateway operator's pause.</summary>
    public async Task<int> ResumeGroupAsync(string roomId, string holdId, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParseExact(holdId, "N", out _)) throw new ArgumentException("Invalid group queue hold.", nameof(holdId));
        var result = await RequestAsync("groups.resume", new { room_id = GroupIdentifier(roomId), hold_id = holdId },
            cancellationToken).ConfigureAwait(false);
        if (result.String("room_id") != roomId || result.Long("resumed") is not (>= 1 and <= 12 and { } resumed))
            throw new InvalidDataException("The gateway did not confirm the requested group queue.");
        return (int)resumed;
    }

    /// <summary>Permanently disband this room. The caller must obtain explicit confirmation first.</summary>
    public async Task DisbandGroupAsync(string roomId, CancellationToken cancellationToken = default)
    {
        var result = await RequestAsync("groups.disband", new
        {
            room_id = GroupIdentifier(roomId), cancel_id = Guid.NewGuid().ToString("N")
        }, cancellationToken).ConfigureAwait(false);
        if (result.Get("tombstone").String("room_id") != roomId || result.Get("tombstone").Time("disbanded_at") == null)
            throw new InvalidDataException("The gateway did not confirm disbanding the requested room.");
    }

    static string GroupIdentifier(string value) =>
        value is { Length: > 0 and <= 128 } && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-') ? value :
            throw new ArgumentException("Invalid group, event or member identifier.");

    static GatewayGroup ReadGroup(JsonElement item, string? expectedId = null)
    {
        var id = item.Require("room_id");
        if (expectedId != null && id != expectedId) throw new InvalidDataException("Unexpected gateway group.");
        var members = item.Items("members").Select(member =>
        {
            var profile = member.String("profile");
            var memberId = member.String("member_id") ?? profile ?? member.Require("handle");
            var handle = member.String("handle") ?? profile ?? memberId;
            var name = member.String("display_name");
            return new GatewayGroupMember(memberId, profile, handle, string.IsNullOrWhiteSpace(name) ? handle : name);
        }).ToArray();
        return new(id, item.Require("name"), members, item.Time("updated_at") ?? DateTimeOffset.UnixEpoch);
    }

    static GatewayGroupEvent ReadGroupEvent(JsonElement item, string roomId)
    {
        if (item.String("room_id") != roomId) throw new InvalidDataException("The gateway returned a foreign room event.");
        var actor = item.Get("actor");
        var payload = item.Get("payload");
        var name = actor.String("display_name");
        if (string.IsNullOrWhiteSpace(name)) name = actor.String("profile") ?? actor.Require("id");
        return new(item.Require("event_id"), item.Number("seq"), item.Require("kind"), name,
            payload.String("text") ?? payload.String("content") ?? "", item.Time("created_at") ?? DateTimeOffset.UnixEpoch, payload);
    }
}
