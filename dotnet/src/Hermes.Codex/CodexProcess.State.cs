using System.Security.Cryptography;
using System.Text;
using Hermes.LocalModels;
using Microsoft.Win32.SafeHandles;

namespace Hermes.Codex;

internal sealed partial class CodexProcess
{
    private static IOException StateChanged() =>
        new("The private Codex folder is missing, untrusted or changed. Review this profile before trying again.");

    private sealed class State : IDisposable
    {
        private const string RootName = "codex-app-server", Marker = "owner", Store = "state";
        internal static readonly string[] Temporary =
            ["skills", "tmp", "plugins", "sessions", "memories", "log", "shell_snapshots"];
        private static readonly string[] Databases =
            ["goals_1.sqlite", "logs_2.sqlite", "memories_1.sqlite", "queue_1.sqlite", "state_5.sqlite"];

        private readonly SafeFileHandle _profile;
        private readonly Linux.Identity _homeId;
        private readonly string _home;
        private SafeFileHandle? _root, _state, _drain;
        private Linux.Identity _rootId, _stateId;
        private Linux.Entry _marker;
        private readonly (string Name, Linux.Entry Stamp)[]? _reviewed;
        internal string PathName => Path.Join(_home, RootName, Store);
        internal SafeFileHandle Handle => _state ?? throw StateChanged();

        internal State(string home)
        {
            _home = home;
            _profile = OpenHome();
            try
            {
                _homeId = Linux.Private(_profile, profile: true);
                Linux.Lock(_profile);
                if (Linux.Inspect(_profile, RootName) != null)
                {
                    Hold(create: false);
                    _reviewed = Snapshot();
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private SafeFileHandle OpenHome()
        {
            string path = LocalFiles.ValidatePath(Path.Join(_home, "check.gguf"), executable: false);
            if (Path.GetDirectoryName(path) != _home || _home == "/") throw StateChanged();
            var parts = _home[1..].Split('/');
            if (parts.Length > 128) throw StateChanged();
            var current = Linux.Open(Linux.CurrentDirectory, "/", Linux.Directory);
            try
            {
                foreach (string part in parts)
                {
                    var next = Linux.OpenDirectory(current, part);
                    current.Dispose();
                    current = next;
                }
                return current;
            }
            catch
            {
                current.Dispose();
                throw;
            }
        }

        internal void Prepare()
        {
            using var home = OpenHome();
            if (Linux.Private(home) != _homeId) throw StateChanged();
            if (_reviewed == null)
            {
                // A previously absent root must still be absent. Never adopt another
                // directory that happened to appear during approval.
                Linux.CreateDirectory(_profile, RootName);
                Hold(create: true);
            }
            else if (!Snapshot().SequenceEqual(_reviewed)) throw StateChanged();
            Check();
        }

        private void Hold(bool create)
        {
            _root = Linux.OpenDirectory(_profile, RootName);
            _rootId = Linux.Private(_root);
            if (_rootId.Mount != _homeId.Mount) throw StateChanged();
            if (create) Linux.CreateDirectory(_root, Store);
            _state = Linux.OpenDirectory(_root, Store);
            _stateId = Linux.Private(_state);
            if (_stateId.Mount != _rootId.Mount) throw StateChanged();
            Linux.Lock(_state);
            _drain = Linux.OpenDirectory(_state, ".");
            if (Linux.Private(_drain) != _stateId) throw StateChanged();

            var proof = FormattableString.Invariant(
                $"hermes-app-server-v1\n{_home}\n{_homeId.Device}:{_homeId.Inode}:{_rootId.Inode}:{_stateId.Inode}");
            var expected = SHA256.HashData(Encoding.UTF8.GetBytes(proof));
            if (create)
            {
                foreach (string name in Temporary) Linux.CreateDirectory(_state, name);
                using var stamp = Linux.Open(Linux.Number(_root), Marker, Linux.WriteOnly | Linux.CreateExclusive);
                RandomAccess.Write(stamp, expected, 0);
                RandomAccess.FlushToDisk(stamp);
            }
            _marker = Linux.Inspect(_root, Marker) ?? throw StateChanged();
            if (_marker.Id.Owner != _homeId.Owner || _marker.Id.Mode != (0x8000 | Linux.PrivateFile) ||
                _marker.Id.Mount != _rootId.Mount || _marker.Links != 1 || _marker.Length != expected.Length) throw StateChanged();
            // The marker is the only file read here. Account files are handled only by the approved executable.
            using var handle = Linux.Open(Linux.Number(_root), Marker, Linux.ReadOnly | 0x800);
            var contents = new byte[expected.Length];
            if (Linux.Inspect(handle) != _marker || RandomAccess.Read(handle, contents, 0) != contents.Length ||
                !contents.AsSpan().SequenceEqual(expected)) throw StateChanged();
            Check();
        }

        private static IEnumerable<string> Names(SafeFileHandle folder)
        {
            int remaining = 64;
            foreach (var path in Directory.EnumerateFileSystemEntries($"/proc/self/fd/{Linux.Number(folder)}"))
            {
                if (--remaining < 0) throw StateChanged();
                yield return Path.GetFileName(path);
            }
        }

        private static bool Generated(string name)
        {
            if (name is ".sandbox_migration" or "installation_id") return true;
            foreach (var database in Databases)
                if (name == database || name == database + "-wal" || name == database + "-shm" ||
                    name == database + "-journal") return true;
            return false;
        }

        private (string Name, Linux.Entry Stamp)[] Snapshot()
        {
            var entries = new List<(string, Linux.Entry)>();
            int folders = 0;
            foreach (string name in Names(Handle).Order(StringComparer.Ordinal))
            {
                var stamp = Linux.Inspect(Handle, name) ?? throw StateChanged();
                if (stamp.Id.Mount != _stateId.Mount || stamp.Id.Owner != _homeId.Owner) throw StateChanged();
                if (Temporary.Contains(name, StringComparer.Ordinal))
                {
                    using var directory = Linux.OpenDirectory(Handle, name);
                    if (Linux.Private(directory) != stamp.Id || Names(directory).Any()) throw StateChanged();
                    folders++;
                }
                else
                {
                    if ((stamp.Id.Mode & 0xf000) != 0x8000 || (stamp.Id.Mode & 0xe12) != 0 || stamp.Links != 1)
                        throw StateChanged();
                    if (name == "auth.json")
                    {
                        if ((stamp.Id.Mode & 0x3f) != 0 || stamp.Length is <= 0 or > 1_048_576) throw StateChanged();
                    }
                    else if (!Generated(name) || stamp.Length is < 0 or > 536_870_912) throw StateChanged();
                }
                entries.Add((name, stamp));
            }
            if (folders != Temporary.Length) throw StateChanged();
            return entries.ToArray();
        }

        internal void Check()
        {
            using var home = OpenHome();
            if (Linux.Private(home) != _homeId || Linux.Inspect(home, RootName)?.Id != _rootId ||
                _root == null || Linux.Inspect(_root, Store)?.Id != _stateId ||
                Linux.Inspect(_root, Marker) != _marker || Names(_root).Any(name => name is not (Marker or Store)))
                throw StateChanged();
            _ = Snapshot();
        }

        internal void WaitForSandbox()
        {
            // An uncatchable signal can remove the direct supervisor just before
            // the PID namespace dies. Keep the profile lease until its --sync-fd
            // duplicate closes. Only the dedicated watcher can block on this.
            Handle.Dispose();
            Linux.WaitForLock(_drain!);
        }

        public void Dispose()
        {
            _drain?.Dispose();
            _state?.Dispose();
            _root?.Dispose();
            _profile.Dispose();
        }
    }
}
