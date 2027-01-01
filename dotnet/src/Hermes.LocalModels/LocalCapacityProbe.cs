using System.Globalization;
using System.Runtime.InteropServices;

namespace Hermes.LocalModels;

public static partial class LocalCapacity
{
    static LocalHardware Sample(long? total, long? available, string source) =>
        new(RuntimeInformation.ProcessArchitecture.ToString(), Environment.ProcessorCount, total, available, source);

    /// <summary>Take a fresh read-only sample. No executables or GPU drivers are queried.</summary>
    public static LocalHardware Detect()
    {
        if (OperatingSystem.IsLinux()) return LinuxMemory(ReadSystemValue);
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
                if (GlobalMemoryStatusEx(ref status))
                    return WindowsMemory(status.TotalPhysical, status.AvailablePhysical,
                        status.TotalCommit == 0 ? null : status.AvailableCommit);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { }
        }

        // A runtime ceiling can be useful on other platforms. GC memory load is a
        // sample from an earlier collection and cannot establish current free RAM.
        long ceiling = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return Sample(ceiling > 0 ? ceiling : null, null, ".NET memory limit, available RAM unknown");
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryStatus
    {
        internal uint Length, Load;
        internal ulong TotalPhysical, AvailablePhysical, TotalCommit, AvailableCommit;
        internal ulong TotalVirtual, AvailableVirtual, ExtendedVirtual;
    }

    [DllImport("kernel32", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    internal static LocalHardware WindowsMemory(ulong total, ulong available, ulong? commitRoom)
    {
        if (total is 0 or > long.MaxValue || available > total)
            return Sample(null, null, "Windows RAM unavailable");
        return commitRoom < available
            ? Sample((long)total, (long)commitRoom.Value, "Windows RAM limited by available commit")
            : Sample((long)total, (long)available, "Windows physical RAM");
    }

    static string? ReadSystemValue(string path)
    {
        try
        {
            using var reader = File.OpenText(path);
            var buffer = new char[path.StartsWith("/proc/", StringComparison.Ordinal) ? 32_768 : 128];
            int count = reader.ReadBlock(buffer, 0, buffer.Length);
            return count == buffer.Length ? null : new string(buffer, 0, count).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static LocalHardware LinuxMemory(Func<string, string?> read)
    {
        var fields = new Dictionary<string, long>();
        foreach (var line in (read("/proc/meminfo") ?? "").Split('\n'))
        {
            int colon = line.IndexOf(':');
            if (colon < 0 || line[..colon] is not ("MemTotal" or "MemAvailable" or "MemFree")) continue;
            var pieces = line[(colon + 1)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            long value = pieces is [var quantity, "kB"] &&
                long.TryParse(quantity, NumberStyles.None, CultureInfo.InvariantCulture, out long kib) && kib <= long.MaxValue / 1024
                ? kib * 1024 : -1;
            if (!fields.TryAdd(line[..colon], value)) return Sample(null, null, "Ambiguous Linux RAM readings");
        }

        if (!fields.TryGetValue("MemTotal", out long total) || total <= 0)
            return Sample(null, null, "Linux RAM unavailable");
        // A reported zero is meaningful. Only an absent MemAvailable falls back to MemFree.
        string field = fields.ContainsKey("MemAvailable") ? "MemAvailable" : "MemFree";
        if (!fields.TryGetValue(field, out long available) || available < 0 || available > total)
            return Sample(total, null, "Linux available RAM unknown");

        string source = "Linux " + field;
        foreach (var line in (read("/proc/self/cgroup") ?? "").Split('\n'))
        {
            var parts = line.Split(':', 3);
            if (parts.Length != 3) continue;
            bool unified = parts[0] == "0" && parts[1] == "";
            if (!unified && !parts[1].Split(',').Contains("memory")) continue;
            var levels = parts[2].Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (!parts[2].StartsWith('/') || levels.Length > 32 ||
                levels.Any(s => s is "." or ".." || s.Any(char.IsControl)))
                return Sample(total, null, "Linux memory limit unknown");

            // A parent cgroup can impose a tighter limit than the process's own group.
            string path = unified ? "/sys/fs/cgroup" : "/sys/fs/cgroup/memory";
            foreach (string level in levels.Prepend(""))
            {
                if (level.Length > 0) path += "/" + level;
                var raw = read(path + (unified ? "/memory.max" : "/memory.limit_in_bytes"));
                if (raw is null or "max") continue;
                if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out long limit))
                    return Sample(total, null, "Linux memory limit unknown");
                if (!unified && limit >= 1L << 60) continue; // v1 uses a page-aligned sentinel for unlimited.
                var used = read(path + (unified ? "/memory.current" : "/memory.usage_in_bytes"));
                if (!long.TryParse(used, NumberStyles.None, CultureInfo.InvariantCulture, out long current))
                    return Sample(total, null, "Linux memory usage unknown");
                if (limit > 0) total = Math.Min(total, limit);
                available = Math.Min(available, Math.Max(0, limit - current));
                source = "Linux " + field + " and cgroup limits";
            }
        }
        return Sample(total, available, source);
    }
}
