using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Hermes.Codex;

internal sealed partial class CodexProcess
{
    // Linux x86-64 and arm64. All descriptors start close-on-exec. Only the child of
    // posix_spawn receives the explicit dup2 actions, even during concurrent launches.
    private static class Linux
    {
        internal const int CloseOnExec = 0x80000;
        internal const int CurrentDirectory = -100;
        internal const int ReadOnly = 0, WriteOnly = 1, CreateExclusive = 0x40 | 0x80;
        internal static int NoFollow => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x8000 : 0x20000;
        internal static int Directory => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x4000 : 0x10000;
        internal const uint PrivateDirectory = 0x1c0, PrivateFile = 0x180;
        internal static int Number(SafeHandle file) => file.DangerousGetHandle().ToInt32();

        internal static SafeFileHandle Descriptor(int fd)
        {
            if (fd < 0) throw new IOException("Unable to establish isolated Codex access.");
            return new(fd, ownsHandle: true);
        }

        internal static SafeFileHandle Open(int parent, string leaf, int flags) =>
            Descriptor(OpenAt(parent, leaf, flags | NoFollow | CloseOnExec, PrivateFile));

        internal static SafeFileHandle OpenDirectory(SafeFileHandle parent, string leaf) =>
            Open(Number(parent), leaf, Directory);

        internal static void CreateDirectory(SafeFileHandle parent, string leaf)
        {
            if (MkdirAt(Number(parent), leaf, PrivateDirectory) != 0) throw StateChanged();
        }

        internal static void Lock(SafeFileHandle file)
        {
            const int exclusive = 2, nonblocking = 4;
            if (Flock(Number(file), exclusive | nonblocking) != 0)
                throw CodexAccessException.Busy();
        }

        internal static void WaitForLock(SafeFileHandle file)
        {
            const int exclusive = 2;
            while (Flock(Number(file), exclusive) != 0 && Marshal.GetLastPInvokeError() == 4) { }
        }

        [StructLayout(LayoutKind.Explicit, Size = 256)]
        private struct Stat
        {
            [FieldOffset(0)] internal uint Mask;
            [FieldOffset(16)] internal uint Links;
            [FieldOffset(20)] internal uint Owner;
            [FieldOffset(28)] internal ushort Mode;
            [FieldOffset(32)] internal ulong Inode;
            [FieldOffset(40)] internal long Length;
            [FieldOffset(96)] internal long Changed;
            [FieldOffset(104)] internal uint ChangedNanos;
            [FieldOffset(112)] internal long Modified;
            [FieldOffset(120)] internal uint ModifiedNanos;
            [FieldOffset(136)] internal uint Major;
            [FieldOffset(140)] internal uint Minor;
            [FieldOffset(144)] internal ulong Mount;
        }

        internal readonly record struct Identity(ulong Device, ulong Inode, ulong Mount, uint Owner, ushort Mode);
        internal readonly record struct Entry(Identity Id, uint Links, long Length,
            long Modified, uint ModifiedNanos, long Changed, uint ChangedNanos);

        internal static Entry? Inspect(SafeFileHandle parent, string? name = null)
        {
            const int emptyPath = 0x1000, noFollow = 0x100, noAutomount = 0x800;
            const uint fields = 0x13cf; // type, mode, nlink, uid, mtime, ctime, ino, size, mount id
            if (StatX(Number(parent), name ?? "", name == null ? emptyPath : noFollow | noAutomount, fields, out var s) != 0)
            {
                if (name != null && Marshal.GetLastPInvokeError() == 2) return null;
                throw StateChanged();
            }
            if ((s.Mask & fields) != fields) throw StateChanged();
            return new(new(((ulong)s.Major << 32) | s.Minor, s.Inode, s.Mount, s.Owner, s.Mode), s.Links,
                s.Length, s.Modified, s.ModifiedNanos, s.Changed, s.ChangedNanos);
        }

        internal static Identity Private(SafeFileHandle directory, bool profile = false)
        {
            var id = Inspect(directory)!.Value.Id;
            if (id.Owner != User() || id.Mode != (0x4000 | PrivateDirectory))
            {
                if (profile) throw CodexAccessException.Profile();
                throw StateChanged();
            }
            return id;
        }

        [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
        private static extern int OpenAt(int parent, string path, int flags, uint mode);
        [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
        private static extern int MkdirAt(int parent, string path, uint mode);
        [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
        private static extern int Flock(int descriptor, int operation);
        [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
        private static extern int StatX(int parent, string path, int flags, uint fields, out Stat entry);
        [DllImport("libc", EntryPoint = "geteuid")]
        internal static extern uint User();
        [DllImport("libc", EntryPoint = "memfd_create", SetLastError = true)]
        internal static extern int Memfd(string name, uint flags);
        [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
        internal static extern int Fcntl(int descriptor, int operation, int value);
        [DllImport("libc", EntryPoint = "posix_spawn_file_actions_init")]
        internal static extern int Initialize(IntPtr actions);
        [DllImport("libc", EntryPoint = "posix_spawn_file_actions_destroy")]
        internal static extern int Destroy(IntPtr actions);
        [DllImport("libc", EntryPoint = "posix_spawn_file_actions_adddup2")]
        internal static extern int Duplicate(IntPtr actions, int source, int destination);
        [DllImport("libc", EntryPoint = "posix_spawn_file_actions_addclosefrom_np")]
        internal static extern int CloseFrom(IntPtr actions, int descriptor);
        [DllImport("libc", EntryPoint = "posix_spawn_file_actions_addchdir_np")]
        internal static extern int ChangeDirectory(IntPtr actions, string directory);
        [DllImport("libc", EntryPoint = "posix_spawn")]
        internal static extern int Spawn(out int pid, string file, IntPtr actions, IntPtr attributes, IntPtr[] args, IntPtr[] env);
        [DllImport("libc", EntryPoint = "pidfd_open", SetLastError = true)]
        internal static extern int PidFd(int pid, uint flags);
        [DllImport("libc", EntryPoint = "pidfd_send_signal", SetLastError = true)]
        internal static extern int Signal(SafeFileHandle pid, int signal, IntPtr info, uint flags);
        [DllImport("libc", EntryPoint = "waitpid", SetLastError = true)]
        internal static extern int Wait(int pid, out int status, int flags);
        [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
        internal static extern int Kill(int pid, int signal);
    }
}
