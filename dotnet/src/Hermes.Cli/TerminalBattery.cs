using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Hermes.Cli;

internal sealed class TerminalBattery
{
    private long? _last;
    private int? _level;

    internal int? Read(bool refresh)
    {
        if (!refresh && _last is { } previous && Stopwatch.GetElapsedTime(previous) < TimeSpan.FromSeconds(30))
            return _level;
        _last = Stopwatch.GetTimestamp();
        _level = null;
        try
        {
            if (OperatingSystem.IsLinux()) _level = ReadLinux("/sys/class/power_supply");
            if (OperatingSystem.IsWindows() && GetSystemPowerStatus(out var power) &&
                (power.Flags & 128) == 0 && power.Percent <= 100) _level = power.Percent;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            // A battery is optional. Do not start a system utility to probe for one.
        }
        return _level;
    }

    internal static int? ReadLinux(string root)
    {
        if (!Directory.Exists(root)) return null;
        foreach (var path in Directory.EnumerateDirectories(root).Take(32).Order(StringComparer.Ordinal))
        {
            if (Field(path, "type") != "Battery" || Field(path, "scope") == "Device" || Field(path, "present") == "0")
                continue;
            if (int.TryParse(Field(path, "capacity"), NumberStyles.None, CultureInfo.InvariantCulture, out var value) &&
                value is >= 0 and <= 100)
                return value;
        }
        return null;

        static string? Field(string folder, string name)
        {
            try
            {
                using var file = File.OpenRead(Path.Combine(folder, name));
                Span<byte> data = stackalloc byte[48];
                int count = file.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
                return count < data.Length ? Encoding.ASCII.GetString(data[..count]).Trim() : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 12)]
    private struct PowerStatus
    {
        [FieldOffset(1)] internal byte Flags;
        [FieldOffset(2)] internal byte Percent;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out PowerStatus status);
}
