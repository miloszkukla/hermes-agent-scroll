namespace Hermes.LocalModels;

/// <summary>Local launch prerequisites. Checking them never executes the selected program.</summary>
public static class LocalServerSupport
{
    private static readonly string? Problem = Check();
    public static bool IsSupported => Problem == null;
    public static string Detail => Problem ?? "Local CPU models can run in a private Linux process group.";

    private static string? Check()
    {
        if (!OperatingSystem.IsLinux() || !BitConverter.IsLittleEndian)
            return "Managed local launch requires Linux with socket ownership verification.";
        try
        {
            foreach (var tool in new[] { "/usr/bin/setsid", "/usr/bin/setpriv", "/bin/sh", "/usr/bin/kill", "/usr/bin/rm" })
                if (!File.Exists(tool) || !File.GetUnixFileMode(tool).HasFlag(UnixFileMode.OtherExecute))
                    return "Managed local launch requires setsid, setpriv, sh, kill and rm in the system directories.";
            if (new FileInfo("/proc/self/exe").LinkTarget != null &&
                Directory.EnumerateFiles("/proc/self/fd").Any() && File.ReadLines("/proc/net/tcp").Any())
                return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return "Managed local launch requires readable Linux process and TCP socket information in /proc.";
    }
}

public sealed record LocalServerOptions(string Executable, string ModelPath, string Alias,
    int? ContextLength = null, int StartupTimeoutSeconds = 300)
{
    internal LocalFiles.Identity? ApprovedExecutable { get; }
    internal LocalFiles.Identity? ApprovedModel { get; }

    internal LocalServerOptions(LocalFile executable, LocalFile model, string alias, int contextLength)
        : this(executable.Path, model.Path, alias, contextLength)
    {
        ApprovedExecutable = executable.Identity;
        ApprovedModel = model.Identity;
    }
}
