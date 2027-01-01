using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hermes.Core;
using Hermes.Storage;
using Hermes.Tools;

namespace Hermes.Application;

public enum RetentionChoice { Undecided, On, Off, Later }

public sealed record RetentionStatus(RetentionChoice Choice, bool Enabled, bool Healthy, bool LowSpace,
    bool ShouldAsk, bool Truncated, bool EstimateAvailable, int Days, int EligibleCount, long EstimatedBytes,
    long? DatabaseBytes, long? FreeBytes, long? TotalBytes, DateTimeOffset? SnoozedUntil,
    DateTimeOffset? LastRun, DateTimeOffset? NextRun, DateTimeOffset? ActivatedAt, string Summary);

public sealed class RetentionReview
{
    private SessionRetention? _owner;
    internal string? Expected { get; }
    internal string? Owners { get; }
    internal string Binding { get; }
    public RetentionChoice Choice { get; }
    public RetentionStatus Current { get; }
    public string Details { get; }

    internal RetentionReview(SessionRetention owner, RetentionChoice choice, RetentionStatus current,
        string details, string? expected, string binding, string? owners)
    {
        _owner = owner;
        Expected = expected;
        Binding = binding;
        Owners = owners;
        Choice = choice;
        Current = current;
        Details = details;
    }

    internal bool Take(SessionRetention owner) => Interlocked.Exchange(ref _owner, null) == owner;
}

internal sealed record RetentionRun(bool Ran, int Deleted, int Skipped, string Summary);

public sealed partial class AgentHost
{
    public SessionRetention Retention { get; }
}

/// <summary>Local operator policy. Reading or changing a choice never prunes a conversation.</summary>
public sealed partial class SessionRetention
{
    private const int Days = 90, Limit = 100;
    private const long GiB = 1L << 30;
    private const string Terms = "Permanent deletion includes the transcript, attachments stored in it and " +
        "session metadata. There is no undo. Backups and workspace files are separate. " +
        "Only eligible private chats explicitly archived after enabling qualify, after 90 full days " +
        "both archived and inactive. A private startup can delete up to 100 eligible chats once per 24 hours. " +
        "Pinned, linked and unfinished chats and unsent drafts are protected. Disk space may not be returned.";
    private const string Unavailable = "Automatic deletion is unavailable. The profile, ownership or saved choice could not be verified.";
    private const string Busy = "Close other clients and check this profile before enabling automatic deletion.";
    private const string Stale = "This review is no longer current. Review the choice again.";
    private const string Legacy = "Automatic deletion is unavailable for this older or unverified database. Its chats are protected.";
    private readonly Lock _gate = new();
    private readonly AgentHost _host;
    private readonly RetentionLease _client;
    private Profile Profile => _host.Profile;
    private SessionStore Store => _host.Store;
    private bool _closed;
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    internal SessionRetention(AgentHost host, RetentionLease client) => (_host, _client) = (host, client);

    internal void Stop()
    {
        lock (_gate) _closed = true;
    }

    internal void Close() => _client.Dispose();

    // One canonical approval and daily reservation in the primary database. Native
    // backup/restore never transfers this state. A settings import cannot opt in.
    private sealed record Policy(int Version, string Owner, Guid Revision, RetentionChoice Choice,
        DateTimeOffset Changed, DateTimeOffset? Activated, DateTimeOffset? Snooze, DateTimeOffset? LastRun,
        string? Owners, string Digest = "");
    private static readonly JsonSerializerOptions Json = new()
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string Encode(Policy policy)
    {
        var proof = Hash(Terms + JsonSerializer.Serialize(policy with { Digest = "" }, Json));
        return JsonSerializer.Serialize(policy with { Digest = proof }, Json);
    }

    private string Binding()
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        _client.Check();
        string home = ProfileFileLock.PhysicalPath(Profile.Home);
        FileAccessPolicy.RejectLinkedAncestors(home);
        var root = FileAccessPolicy.Stamp(home, directory: true);
        string directory = ProfileLedgerGuard.Folder(Profile.Home);
        var folder = FileAccessPolicy.Stamp(directory, directory: true);
        var entry = FileAccessPolicy.Stamp(Path.Combine(directory, "entry"));
        var drafts = FileAccessPolicy.Stamp(Path.Combine(directory, "drafts"));
        var database = FileAccessPolicy.Stamp(Profile.SessionsPath);
        var birth = FileAccessPolicy.DirectoryBirth(home);
        return Hash(JsonSerializer.Serialize(new
        {
            Home = home, Profile.Name, root, folder, entry, drafts, birth.Birth, birth.Nanos,
            database.Device, database.Number, _client.Identity
        }, Json));
    }

    private static Policy? Decode(string? raw, string binding, DateTimeOffset now)
    {
        if (raw == null) return null;
        if (raw.Length is < 1 or > 4096) throw new InvalidDataException();
        var value = JsonSerializer.Deserialize<Policy>(raw, Json) ?? throw new InvalidDataException();
        if (value.Version != 1 || value.Owner != binding || value.Revision == Guid.Empty ||
            value.Choice is not (RetentionChoice.On or RetentionChoice.Off or RetentionChoice.Later) ||
            value.Changed <= DateTimeOffset.UnixEpoch || value.Changed > now ||
            (value.Choice == RetentionChoice.On) != value.Activated.HasValue ||
            (value.Activated.HasValue ? !RetentionOwners.Valid(value.Owners) : value.Owners != null) ||
            value.Activated <= DateTimeOffset.UnixEpoch || value.Activated > value.Changed ||
            (value.Choice == RetentionChoice.Later && value.Snooze == null) ||
            (value.Snooze != null && value.Snooze != value.Changed.AddDays(7)) ||
            value.LastRun <= DateTimeOffset.UnixEpoch || value.LastRun > now || raw != Encode(value))
            throw new InvalidDataException();
        return value;
    }

    private static bool Recoverable(Exception ex) =>
        ex is not (OutOfMemoryException or OperationCanceledException);

    public RetentionStatus Status(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            try
            {
                if (!Store.RetentionCapable) return Invalid(Legacy);
                var now = Clock.GetUtcNow();
                return Describe(Decode(Store.ReadRetentionPolicy(), Binding(), now), now, token);
            }
            catch (Exception ex) when (Recoverable(ex))
            {
                token.ThrowIfCancellationRequested();
                return Invalid(Unavailable);
            }
        }
    }

    private static RetentionStatus Invalid(string summary) =>
        new(RetentionChoice.Undecided, false, false, false, false, false, false, Days, 0, 0,
            null, null, null, null, null, null, null, summary);

    internal static bool IsLow(long free, long total) => total > 0 && free >= 0 &&
        (free < 2 * GiB || free < 20 * GiB && free < total * 0.1);

    private (long? Database, long? Free, long? Total) Disk()
    {
        try
        {
            var volume = DriveInfo.GetDrives().Where(d =>
                Profile.Home.StartsWith(d.Name, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                && (Path.EndsInDirectorySeparator(d.Name) || Profile.Home.Length == d.Name.Length ||
                    Profile.Home[d.Name.Length] == Path.DirectorySeparatorChar))
                .MaxBy(d => d.Name.Length);
            return (new FileInfo(Profile.SessionsPath).Length, volume?.AvailableFreeSpace, volume?.TotalSize);
        }
        catch (Exception ex) when (Recoverable(ex)) { return default; }
    }

    private RetentionStatus Describe(Policy? policy, DateTimeOffset now, CancellationToken token)
    {
        var (database, free, total) = Disk();
        var low = free.HasValue && total.HasValue && IsLow(free.Value, total.Value);
        var choice = policy?.Choice ?? RetentionChoice.Undecided;
        var snooze = policy?.Snooze > now ? policy.Snooze : null;
        if (choice == RetentionChoice.Later && snooze == null) choice = RetentionChoice.Undecided;
        bool enabled = choice == RetentionChoice.On;
        var next = policy?.Activated?.AddDays(Days);
        if (policy?.LastRun?.AddDays(1) > next) next = policy.LastRun.Value.AddDays(1);
        int count = 0;
        long bytes = 0;
        bool truncated = false, available = true;
        try
        {
            if (policy?.Activated is { } activated)
            {
                var candidates = activated < now.AddDays(-Days) ? Candidates(activated, now, token) : [];
                truncated = candidates.Count > Limit;
                using var owners = RetentionOwners.Open(Profile.Home, candidates, exclusive: false, token, now.AddDays(-Days));
                owners.RequireKnown(policy.Owners);
                var saved = Profile.Load().LastSession;
                foreach (var item in candidates.Take(Limit))
                {
                    token.ThrowIfCancellationRequested();
                    if (owners.Protects(item.Id) || item.Id == saved || _host.RetentionProtected(item.Id) ||
                        _host.ChatInUse(item.Id)) continue;
                    count++;
                    bytes = checked(bytes + item.StoredBytes);
                }
                owners.Check();
            }
        }
        catch (Exception ex) when (Recoverable(ex))
        {
            token.ThrowIfCancellationRequested();
            available = false;
            count = 0;
            bytes = 0;
        }
        var state = choice switch
        {
            RetentionChoice.On => "on",
            RetentionChoice.Off => "off by your choice",
            RetentionChoice.Later => $"off, reminder snoozed until {snooze:u}",
            _ => "off by default"
        };
        var summary = $"Automatic deletion is {state}. Retention is {Days} days.";
        if (free != null && total != null)
            summary += $" {(low ? "Low disk space. " : "")}{free.Value / (double)GiB:F1} GiB free of {total.Value / (double)GiB:F1} GiB.";
        summary += available
            ? $" Eligible chats{(truncated ? " in the first 100 checked" : "")} = {count}. Estimated message data = {bytes:N0} bytes."
            : " Eligibility and size estimates are unavailable.";
        return new(choice, enabled, true, low, low && choice == RetentionChoice.Undecided,
            truncated, available, Days, count, bytes, database, free, total, snooze, policy?.LastRun,
            next, policy?.Activated, summary);
    }

    private IReadOnlyList<RetentionCandidate> Candidates(DateTimeOffset activated, DateTimeOffset now, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        try { return Store.ReviewRetention(now.AddDays(-Days), Limit + 1, budget.Token, archivedAfter: activated); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The retention estimate exceeded the local scan limit.");
        }
    }

    public RetentionReview Review(string action, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var choice = action?.Trim().ToLowerInvariant() switch
        {
            "on" or "enable" or "yes" => RetentionChoice.On,
            "off" or "disable" or "no" => RetentionChoice.Off,
            "later" or "snooze" => RetentionChoice.Later,
            _ => throw new ArgumentException("Choose on, off or later.")
        };
        lock (_gate)
        {
            if (!Store.RetentionCapable) throw new InvalidOperationException(Legacy);
            try
            {
                var binding = Binding();
                var raw = Store.ReadRetentionPolicy();
                var now = Clock.GetUtcNow();
                var prior = Decode(raw, binding, now);
                var current = Describe(prior, now, token);
                string? identity = null;
                if (choice == RetentionChoice.On || choice == RetentionChoice.Later && current.Enabled)
                {
                    identity = RetentionOwners.Preview(Profile.Home, current.Enabled ? prior!.Owners : null, () =>
                    {
                        if (Binding() != binding || Store.ReadRetentionPolicy() != raw) throw new InvalidDataException();
                    }, token);
                }
                string details = choice switch
                {
                    RetentionChoice.On => "Enable automatic deletion and start a fresh 90-day window? Earlier archives stay protected.",
                    RetentionChoice.Off => "Disable automatic deletion and low-disk reminders? Previous deletions cannot be undone.",
                    _ => "Snooze low-disk reminders for seven days? Automatic deletion stays " +
                         (current.Enabled ? "on. Snoozing does not suspend deletion." : "off.")
                };
                return new(this, choice, current, $"Profile {Profile.Name}. {details}\n{Terms}\nNo chat will be deleted by saving this choice.",
                    raw, binding, identity);
            }
            catch (Exception ex) when (Recoverable(ex))
            {
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException(Unavailable);
            }
        }
    }

    public RetentionStatus Apply(RetentionReview review, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(review);
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!review.Take(this)) throw new InvalidOperationException(Stale);
            try
            {
                using var lease = RetentionLease.Policy(Profile.Home);
                if (Binding() != review.Binding || Store.ReadRetentionPolicy() != review.Expected)
                    throw new InvalidDataException();
                var now = Clock.GetUtcNow();
                var prior = Decode(review.Expected, review.Binding, now);
                var later = review.Choice == RetentionChoice.Later;
                var choice = later ? prior?.Choice ?? RetentionChoice.Later : review.Choice;
                var activated = later ? prior?.Activated : choice == RetentionChoice.On ? now : (DateTimeOffset?)null;
                var policy = new Policy(1, review.Binding, Guid.NewGuid(), choice, now, activated,
                    later ? now.AddDays(7) : null, prior?.LastRun, review.Owners);
                bool enable = choice == RetentionChoice.On;
                bool Save(Action check) => Store.SetRetentionPolicy(review.Expected, Encode(policy), () =>
                {
                    token.ThrowIfCancellationRequested();
                    lease.Check();
                    check();
                    return Binding() == review.Binding && !ClockChanged(now) && (!enable || !_host.Pause.IsPaused);
                }, requireAlone: enable);
                bool saved = enable ? _client.Alone(Profile.Home, check => _host.WithRetentionSettings((settings, _) =>
                {
                    if (!Store.RetentionAlone()) return false;
                    using var owners = RetentionOwners.Open(Profile.Home, [], exclusive: true, token);
                    if (owners.Identity != review.Owners) return false;
                    return Save(() => { check(); settings(); owners.Check(); });
                })) : Save(_client.Check);
                if (!saved) throw new InvalidDataException();
            }
            catch (Exception ex) when (Recoverable(ex))
            {
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException(review.Choice == RetentionChoice.On ? Busy : Stale);
            }
            return Status(token);
        }
    }

    private bool ClockChanged(DateTimeOffset start)
    {
        var now = Clock.GetUtcNow();
        return now < start || now - start > TimeSpan.FromMinutes(2);
    }
}
