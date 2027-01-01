using System.Security.Cryptography;
using Hermes.Core;
using Hermes.Storage;
using Hermes.Tools;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    internal bool RetentionProtected(string id)
    {
        lock (_settingsLock)
            return _settings.LastSession == id || _persisted.LastSession == id || _sessions.ContainsKey(id) ||
                _localChat?.SessionId == id || _apiPin != null || _runningAutomations != 0;
    }

    internal T WithRetentionSettings<T>(Func<Action, string?, T> action)
    {
        lock (_settingsLock)
        {
            if (_apiPin != null || _runningAutomations != 0 || _localChat != null || _launchingLocal)
                throw new InvalidOperationException();
            var path = Path.Combine(Profile.Home, "settings.lock");
            if (LibraryIdentity.Exists(path)) FileAccessPolicy.Stamp(path);
            using var lease = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            var identity = FileAccessPolicy.Stamp(path);
            var settings = SettingsStamp();
            var current = Profile.Load().LastSession;
            Check();
            return action(Check, current);

            void Check()
            {
                FileAccessPolicy.CheckPlanHandle(lease.SafeFileHandle, identity);
                if (FileAccessPolicy.Stamp(path) != identity || SettingsStamp() != settings || _apiPin != null ||
                    _runningAutomations != 0 || _localChat != null || _launchingLocal)
                    throw new InvalidDataException();
            }

            (FileAccessPolicy.FileStamp Stamp, string Hash)? SettingsStamp()
            {
                var file = ProfileFileLock.PhysicalPath(Profile.SettingsPath);
                if (!LibraryIdentity.Exists(file)) return null;
                var stamp = FileAccessPolicy.Stamp(file);
                using var handle = FileAccessPolicy.PinGitPointer(file, stamp);
                var bytes = FileAccessPolicy.ReadPinned(file, handle, stamp, 1024 * 1024);
                return (stamp, Convert.ToHexString(SHA256.HashData(bytes)));
            }
        }
    }

    internal bool WithRetentionClaim(string id, Func<Action, bool> action)
    {
        string path = LeasePath(id);
        string folder = Path.GetDirectoryName(path)!;
        var directory = FileAccessPolicy.Stamp(folder, directory: true);
        var identity = FileAccessPolicy.Stamp(path);
        FileStream claim;
        try { claim = Claim(id); }
        catch (IOException) { return false; }
        using (claim)
        {
            Check();
            return action(Check);

            void Check()
            {
                FileAccessPolicy.CheckPlanHandle(claim.SafeFileHandle, identity);
                if (FileAccessPolicy.Stamp(folder, directory: true) != directory || FileAccessPolicy.Stamp(path) != identity)
                    throw new IOException();
            }
        }
    }
}

public sealed partial class SessionRetention
{
    private bool _started;
    internal Action? BeforeDelete { get; set; }

    // Called before a private client exposes editable state. Consume startup even
    // when the policy is off, the operator declines, or this attempt is cancelled.
    internal (RetentionRun Run, bool ShouldAsk) StartPrivateClient(CancellationToken token = default)
    {
        lock (_gate)
        {
            if (_started || _closed) return (new(false, 0, 0, "Startup already checked."), false);
            _started = true;
            var run = RunDue(token: token);
            try
            {
                if (run.Ran || _host.Pause.IsPaused || !Store.RetentionCapable) return (run, false);
                var (_, free, total) = Disk();
                if (free == null || total == null || !IsLow(free.Value, total.Value)) return (run, false);
                token.ThrowIfCancellationRequested();
                var now = Clock.GetUtcNow();
                var policy = Decode(Store.ReadRetentionPolicy(), Binding(), now);
                return (run, policy == null || policy.Choice == RetentionChoice.Later && policy.Snooze <= now);
            }
            catch (Exception ex) when (Recoverable(ex))
            {
                token.ThrowIfCancellationRequested();
                return (run, false);
            }
        }
    }

    // Only the private startup path, before selecting/restoring a chat, can own a
    // maintenance pass. There is deliberately no public or remote prune action.
    internal RetentionRun RunDue(IReadOnlySet<string>? protectedChatIds = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            bool reserved = false;
            int deleted = 0, skipped = 0;
            try
            {
                if (_closed || !Store.RetentionCapable || _host.Pause.IsPaused) return Idle();
                var raw = Store.ReadRetentionPolicy();
                if (raw == null) return Idle();
                var start = Clock.GetUtcNow();
                var binding = Binding();
                var policy = Decode(raw, binding, start);
                if (policy?.Activated is not { } activated || activated >= start.AddDays(-Days) ||
                    policy.LastRun?.AddDays(1) > start) return Idle();

                using var lease = RetentionLease.Policy(Profile.Home);
                return _client.Alone(Profile.Home, registered => _host.WithRetentionSettings((settings, saved) =>
                {
                    if (!Store.RetentionAlone()) return Idle();
                    var observed = Candidates(activated, start, token);
                    using var owners = RetentionOwners.Open(Profile.Home, observed, exclusive: true, token, start.AddDays(-Days));
                    owners.RequireKnown(policy.Owners);
                    string reservation = Encode(policy with { LastRun = start, Revision = Guid.NewGuid(), Owners = owners.Identity });
                    if (!Store.SetRetentionPolicy(raw, reservation, StillApproved)) return Idle();
                    reserved = true;
                    // The reservation invalidates every earlier policy revision. Bind
                    // new candidates to that revision and retain only inspected IDs.
                    foreach (var item in Candidates(activated, start, token).Take(Limit))
                    {
                        token.ThrowIfCancellationRequested();
                        if (!StillApproved()) throw new InvalidOperationException();
                        if (observed.Any(prior => prior.Id == item.Id) && !Protected(item.Id) && _host.WithRetentionClaim(item.Id, claim =>
                        {
                            BeforeDelete?.Invoke();
                            return Store.TryDeleteRetained(item, () =>
                            {
                                claim();
                                return !Protected(item.Id) && StillApproved();
                            }, token, requiredPolicy: reservation);
                        })) deleted++;
                        else skipped++;
                    }
                    return new RetentionRun(true, deleted, skipped,
                        $"Automatic deletion removed {deleted} eligible {Chats(deleted)} and kept {skipped} protected or changed {Chats(skipped)} in this batch.");

                    bool Protected(string id) => id == saved || protectedChatIds?.Contains(id) == true ||
                        owners.Protects(id) || _host.RetentionProtected(id);

                    // Called under the session writer. No new locks or database queries here.
                    bool StillApproved()
                    {
                        token.ThrowIfCancellationRequested();
                        registered();
                        lease.Check();
                        settings();
                        owners.Check();
                        return Binding() == binding && !_host.Pause.IsPaused && !ClockChanged(start);
                    }
                }));
            }
            catch (Exception ex) when (Recoverable(ex))
            {
                token.ThrowIfCancellationRequested();
                return new(reserved, deleted, skipped,
                    $"Automatic deletion stopped. Removed {deleted} {Chats(deleted)}. Ownership or approval could not be verified.");
            }
        }

        static string Chats(int count) => count == 1 ? "chat" : "chats";
        static RetentionRun Idle() => new(false, 0, 0, "Automatic deletion is off, on hold or not due.");
    }
}
