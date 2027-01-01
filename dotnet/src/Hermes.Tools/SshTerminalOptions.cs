namespace Hermes.Tools;

/// <summary>Operator-owned OpenSSH destination. Only paths to existing trust and identity files are stored.</summary>
public sealed record SshTerminalOptions(
    string Host, string User, string RemoteDirectory = "~", int Port = 22,
    string? IdentityFile = null, string? KnownHostsFile = null, string? Executable = null)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Host) || Host.Length > 253 || Host[0] == '-' ||
            Host.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or ':')) ||
            Uri.CheckHostName(Host) is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            throw new ArgumentException("Supply an SSH host name or IP address without a user, port or options.");
        if (string.IsNullOrWhiteSpace(User) || User.Length > 64 || User[0] is '-' or '.' ||
            User.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')))
            throw new ArgumentException("Supply the SSH login name separately from the host.");
        if (Port is < 1 or > 65535)
            throw new ArgumentException("Choose an SSH port between 1 and 65535.");
        if (string.IsNullOrWhiteSpace(RemoteDirectory) || RemoteDirectory.Length > 2048 ||
            !(RemoteDirectory == "~" || RemoteDirectory.StartsWith("~/", StringComparison.Ordinal) || RemoteDirectory.StartsWith('/')) ||
            RemoteDirectory.Contains('\\') || RemoteDirectory.Any(FileAccessPolicy.UnsafeControl) ||
            RemoteDirectory.Contains("//", StringComparison.Ordinal) || RemoteDirectory.Split('/').Any(s => s is "." or ".."))
            throw new ArgumentException("Choose an absolute POSIX directory or a path starting with ~ on the SSH host.");
        foreach (var path in new[] { IdentityFile, KnownHostsFile, Executable })
            if (path != null && !ValidClientPath(path))
                throw new ArgumentException("SSH file paths must be absolute local paths without quotes or expansion tokens.");
        if (OperatingSystem.IsWindows() && Executable != null && !Executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose an OpenSSH .exe client on Windows.");
    }

    internal static bool ValidClientPath(string path) =>
        Path.IsPathFullyQualified(path) && !path.StartsWith("//", StringComparison.Ordinal) &&
        !path.StartsWith(@"\\", StringComparison.Ordinal) && !path.Any(FileAccessPolicy.UnsafeControl) &&
        path.IndexOfAny(['"', '$', '%']) < 0 && (OperatingSystem.IsWindows() || !path.Contains('\\'));
}
