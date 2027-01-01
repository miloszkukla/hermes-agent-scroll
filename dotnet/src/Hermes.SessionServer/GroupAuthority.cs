using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hermes.Application;
using Hermes.Runtime;

namespace Hermes.SessionServer;

/// <summary>
/// Operator-enabled, same-owner groups. Shared room text is routed to each selected member's
/// configured provider and can incur charges. Never open a member's session store, tools,
/// memory or instructions. Only the API owner's registry holds room data.
/// </summary>
internal sealed partial class GroupAuthority : IAsyncDisposable
{
    const string Disclosure = "Shared room text goes to each selected member’s configured provider and can incur charges.";
    static readonly string[] Methods =
    [
        "groups.capabilities", "groups.list", "groups.create", "groups.state", "groups.log", "groups.send",
        "groups.stop", "groups.resume", "groups.disband"
    ];

    readonly ApiSessionRegistry _registry;
    readonly Action<string> _changed;
    readonly CancellationToken _stopping;
    readonly string _scope;
    readonly HttpClient _client = HttpChatProvider.CreateClient();
    readonly Dictionary<string, MemberProvider> _members = new(StringComparer.Ordinal);
    readonly Dictionary<string, Drive> _drives = [];

    sealed class MemberProvider(IChatProvider provider, ProviderOptions settings)
    {
        internal readonly IChatProvider Provider = provider;
        internal readonly ProviderOptions Settings = settings;
    }

    sealed class Submission(long sequence, string threadId, GroupMember[] recipients)
    {
        internal readonly long Sequence = sequence;
        internal readonly string ThreadId = threadId;
        internal readonly GroupMember[] Recipients = recipients;
        internal bool Cancelled;
    }

    sealed class Drive
    {
        internal readonly Queue<Submission> Pending = [];
        internal Submission? Current;
        internal CancellationTokenSource? Cancellation;
        internal Task? Worker;
        internal string? Error;
        internal string? HoldId;
        internal bool Working => Current is { Cancelled: false } || HoldId == null && Pending.Count > 0;
    }

    internal GroupAuthority(AgentHost host, ApiSessionRegistry registry, string[] profiles,
        Action<string> changed, CancellationToken stopping)
    {
        _registry = registry;
        _changed = changed;
        _stopping = stopping;
        try
        {
            foreach (var name in profiles.Order(StringComparer.Ordinal))
            {
                var profile = new Profile(host.Profile.Root, name);
                if (!File.Exists(profile.SettingsPath) || new FileInfo(profile.SettingsPath).LinkTarget != null)
                    throw new ArgumentException("Choose configured group profiles with local settings files.");
                var options = profile.Load().Provider();
                ArgumentException.ThrowIfNullOrWhiteSpace(options.Model);
                _members.Add(name, new MemberProvider(new HttpChatProvider(_client, options), options));
            }
            // A change of provider cannot silently send past room text to a new endpoint.
            _scope = Wire.Digest(_members.Select(pair => new
            {
                name = pair.Key, pair.Value.Settings.Kind, pair.Value.Settings.BaseUrl, pair.Value.Settings.Model
            }));
            lock (registry.Gate) registry.InitializeRooms(_scope);
        }
        catch
        {
            _client.Dispose();
            throw;
        }
    }

    internal static object Capabilities(GroupAuthority? groups, string profileId) => new
    {
        protocol_version = 2,
        driver = groups != null,
        persistent_process = true,
        authority_gateway_id = profileId,
        room_link = new { enabled = false, reason = "local_profiles_only" },
        features = groups != null ? new[] { "room_identity", "monotonic_log", "shared_provider_text" } : [],
        methods = groups == null ? Array.Empty<string>() : Methods,
        max_log_limit = 500,
        seatable_profiles = groups?._members.Keys.ToArray() ?? [],
        sharing_notice = Disclosure
    };

    internal object Dispatch(string method, JsonElement p)
    {
        if (method == "groups.list") return List(p);
        var id = Identifier(p.Require("room_id", 128));
        if (method == "groups.create") return Create(id, p);
        var room = _registry.Rooms(_scope, method == "groups.disband", 0, 1, id).SingleOrDefault()
            ?? throw new RpcFault("not_found");
        return method switch
        {
            "groups.state" => State(room),
            "groups.log" => Log(room, p),
            "groups.send" => Send(room, p),
            "groups.stop" => Stop(room, p),
            "groups.resume" => Resume(room, p),
            "groups.disband" => Disband(room),
            _ => throw new RpcFault("unknown_method", -32601)
        };
    }

    static string Identifier(string value) =>
        value.Length is > 0 and <= 128 && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-') ? value :
            throw new RpcFault("invalid_params");

    object Project(HostedRoom room) => new
    {
        room_id = room.Id, name = room.Name,
        members = room.Members.Select(m => new
        {
            member_id = m.Id, profile = m.Profile, handle = m.Handle, display_name = m.DisplayName,
            target = new { kind = "local", profile = m.Profile }
        }),
        authority_gateway_id = _registry.ProfileId, authority_epoch = _registry.Epoch,
        revision = 1, created_at = room.Created, updated_at = room.Updated,
        latest_seq = room.Sequence, disbanded_at = room.Disbanded
    };

    object List(JsonElement p)
    {
        var limit = p.Number("limit", 100);
        if (limit is 0 or > 500) throw new RpcFault("invalid_params");
        var offset = p.Number("offset", 0);
        var rows = _registry.Rooms(_scope, p.Flag("include_disbanded", false), offset, limit + 1);
        return new { rooms = rows.Take((int)limit).Select(Project), next_offset = rows.Length > limit ? offset + limit : (long?)null };
    }

    object Create(string id, JsonElement p)
    {
        p.Allow("room_id", "name", "members");
        var name = p.Require("name", 400).Trim();
        if (name.EnumerateRunes().Count() > 200) throw new RpcFault("invalid_params");
        var roster = p.Get("members");
        if (roster.ValueKind != JsonValueKind.Array || roster.GetArrayLength() is < 2 or > 6)
            throw new RpcFault("invalid_members");
        var profiles = new HashSet<string>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var handles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "all", "everyone" };
        var members = roster.EnumerateArray().Select(row =>
        {
            row.Allow("member_id", "profile", "handle", "display_name", "target");
            var profile = row.Require("profile", 64);
            var member = Identifier(row.Require("member_id", 128));
            var handle = Identifier(row.Require("handle", 128));
            if (!_members.ContainsKey(profile) || !profiles.Add(profile) || !ids.Add(member) || !handles.Add(handle))
                throw new RpcFault("invalid_members");
            if (row.TryGetProperty("target", out var target))
            {
                target.Allow("kind", "profile");
                if (target.Text("kind") != "local" || target.Text("profile") != profile)
                    throw new RpcFault("invalid_members");
            }
            return new GroupMember(member, profile, handle, row.Text("display_name", 200) ?? handle);
        }).ToArray();
        if (_registry.Rooms(_scope, true, 0, 1, id).SingleOrDefault() is { } existing)
        {
            if (existing.Disbanded != null || name != existing.Name || !members.SequenceEqual(existing.Members))
                throw new RpcFault("room_conflict");
            return new { room = Project(existing) };
        }
        if (_registry.Rooms(_scope, false, 0, 256).Length >= 256) throw new RpcFault("room_limit");
        _registry.CreateRoom(_scope, id, name, members);
        _changed(id);
        return new { room = Project(_registry.Rooms(_scope, false, 0, 1, id).Single()) };
    }

    object State(HostedRoom room)
    {
        var drive = _drives.GetValueOrDefault(room.Id);
        var paused = _registry.Host.Pause.IsPaused;
        return new
        {
            room = Project(room), change_events = true,
            driver_status = new
            {
                running = true, working = drive?.Working ?? false, last_error = drive?.Error,
                blocked = drive?.HoldId != null || paused, hold_id = drive?.HoldId,
                can_resume = !paused && drive is { HoldId: not null, Pending.Count: > 0 } && HasCapacity(drive),
                queued_input_seqs = drive?.Pending.Select(input => input.Sequence).ToArray() ?? [],
                counts = new { queued = drive?.Pending.Count ?? 0, running = drive?.Current == null ? 0 : 1 },
                pending_actions = Array.Empty<object>(), peer_routes = Array.Empty<object>(), max_rounds = 1
            }
        };
    }

    object Log(HostedRoom room, JsonElement p)
    {
        var since = p.Number("since_seq", 0);
        var limit = p.Number("limit", 100);
        if (since > room.Sequence || limit is 0 or > 500) throw new RpcFault("invalid_cursor");
        var events = _registry.RoomEvents(_scope, room.Id, since, limit);
        var cursor = since + events.Count;
        return new
        {
            events, cursor, latest_seq = room.Sequence, has_more = cursor < room.Sequence,
            authority = new { gateway_id = _registry.ProfileId, epoch = _registry.Epoch }
        };
    }

    object Send(HostedRoom room, JsonElement p)
    {
        p.Allow("room_id", "event_id", "payload");
        var key = Identifier(p.Require("event_id", 128));
        var payload = p.Get("payload");
        payload.Allow("thread_id", "text");
        var thread = Identifier(payload.Require("thread_id", 128));
        var text = payload.Require("text", 65_536).Trim();
        if (Encoding.UTF8.GetByteCount(text) > 65_536) throw new RpcFault("message_too_long");
        if (_registry.SentMessage(_scope, room.Id, key) is { } prior)
        {
            var sent = prior.Get("payload");
            if (sent.Text("text", 65_536) != text || sent.Text("thread_id") != thread)
                throw new RpcFault("request_conflict");
            return Acknowledge(prior);
        }
        if (_registry.Host.Pause.IsPaused) throw new RpcFault("dispatch_paused");
        if (!_drives.TryGetValue(room.Id, out var drive)) _drives.Add(room.Id, drive = new());
        if (drive.HoldId != null) throw new RpcFault("queue_held");
        if (drive.Pending.Count >= 12 || !HasCapacity(drive))
            throw new RpcFault("queue_full");
        var mentions = Regex.Matches(text, "@([A-Za-z0-9][A-Za-z0-9._:-]*)")
            .Select(m => m.Groups[1].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targets = room.Members.Where(m => mentions.Contains(m.Handle)).ToArray();
        if (targets.Length == 0 || mentions.Contains("all") || mentions.Contains("everyone")) targets = room.Members;
        var entry = _registry.AddRoomEvent(_scope, room.Id, "message.user", new { text, thread_id = thread },
            new { kind = "user", id = "desktop" }, key);
        drive.Pending.Enqueue(new(entry.Number("seq"), thread, targets));
        drive.Worker ??= Task.Run(() => DriveAsync(room, drive));
        _changed(room.Id);
        return Acknowledge(entry);

        object Acknowledge(JsonElement ev) => new { @event = ev, client_event_id = key, accepted = true, driver_started = true };
    }

    bool HasCapacity(Drive drive) => drive.Worker != null || _drives.Values.Count(d => d.Worker != null) < 8;

    internal bool HasWaitingInputs => _drives.Values.Any(d => d.Pending.Count > 0 && d.HoldId == null);

    internal void HoldQueues()
    {
        foreach (var (id, drive) in _drives)
            if (drive.Pending.Count > 0 && drive.HoldId == null)
            {
                drive.HoldId = Wire.Id();
                _changed(id);
            }
    }

    object Resume(HostedRoom room, JsonElement p)
    {
        p.Allow("room_id", "hold_id");
        var hold = p.Require("hold_id", 32);
        if (_registry.Host.Pause.IsPaused) throw new RpcFault("dispatch_paused");
        // A stale viewer must never release a different room or a newer batch.
        if (!_drives.TryGetValue(room.Id, out var drive) || drive.HoldId != hold || drive.Pending.Count == 0)
            throw new RpcFault("queue_changed");
        if (!HasCapacity(drive)) throw new RpcFault("queue_full");
        var resumed = drive.Pending.Count;
        drive.HoldId = null;
        drive.Worker ??= Task.Run(() => DriveAsync(room, drive));
        _changed(room.Id);
        return new { room_id = room.Id, resumed };
    }

    object Stop(HostedRoom room, JsonElement p)
    {
        var key = Identifier(p.Text("cancel_id", 128) ?? Wire.Id());
        if (_registry.PreviousStop(_scope, room.Id, key) is { } previous) return new { cancelled = previous };
        var count = Cancel(room.Id);
        _registry.RememberStop(_scope, room.Id, key, count);
        _changed(room.Id);
        return new { cancelled = count };
    }

    int Cancel(string id)
    {
        if (!_drives.TryGetValue(id, out var drive)) return 0;
        var count = 0;
        void Mark(Submission input)
        {
            _registry.AddRoomEvent(_scope, id, "turn.cancelled",
                new { thread_id = input.ThreadId, input_seq = input.Sequence }, finish: input.Sequence);
            input.Cancelled = true;
            count++;
        }
        if (drive.Current is { Cancelled: false } current)
        {
            Mark(current);
            if (drive.Cancellation != null) _ = drive.Cancellation.CancelAsync();
        }
        while (drive.Pending.TryPeek(out var queued))
        {
            Mark(queued);
            drive.Pending.Dequeue();
        }
        drive.HoldId = null;
        return count;
    }

    object Disband(HostedRoom room)
    {
        var at = room.Disbanded;
        if (at == null)
        {
            Cancel(room.Id);
            var item = _registry.AddRoomEvent(_scope, room.Id, "room.disbanded", new { },
                new { kind = "system", id = _registry.ProfileId });
            at = item.Get("created_at").GetDouble();
            _changed(room.Id);
        }
        return new { tombstone = new { room_id = room.Id, disbanded_at = at, idempotent = room.Disbanded != null } };
    }
}
