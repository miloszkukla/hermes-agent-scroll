using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Hermes.Tools;

/// <summary>A single noninteractive command. No workspace files or shell environment are sent to the server.</summary>
internal sealed class SshCommand
{
    internal const string StopWarning = "Stopping the local SSH client can leave processes running on the remote host.";
    private readonly SshTerminalOptions _options;
    private readonly string _executable;
    private readonly string _knownHosts;
    private readonly string? _identity;
    private readonly string? _agent;
    private readonly string _directory;
    private readonly FileStamp[] _approvedFiles;

    internal SshCommand(SshTerminalOptions options, FileAccessPolicy scope, string workdir)
    {
        _options = options;
        _executable = Path.GetFullPath(options.Executable ?? FindClient());
        var knownHosts = options.KnownHostsFile ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "known_hosts");
        if (!SshTerminalOptions.ValidClientPath(knownHosts))
            throw new ArgumentException("Specify an absolute path to the SSH known_hosts file.");
        _knownHosts = Path.GetFullPath(knownHosts);
        _identity = options.IdentityFile == null ? null : Path.GetFullPath(options.IdentityFile);
        if (_identity == null && !OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("SSH_AUTH_SOCK") is { } socket)
            _agent = Path.IsPathFullyQualified(socket) ? Path.GetFullPath(socket) : null;
        _directory = RemoteDirectory(options.RemoteDirectory, workdir);
        _approvedFiles = ValidateFiles(scope);
    }

    private static string FindClient()
    {
        string[] paths = OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe")]
            : ["/usr/bin/ssh", "/usr/local/bin/ssh", "/opt/homebrew/bin/ssh"];
        return paths.FirstOrDefault(File.Exists) ??
            throw new FileNotFoundException("OpenSSH was not found. Configure an absolute path to the ssh executable.");
    }

    private readonly record struct FileStamp(long Length, DateTime WriteTime, DateTime Created, UnixFileMode Mode);

    private FileStamp[] ValidateFiles(FileAccessPolicy scope)
    {
        FileStamp Check(string path, string kind, bool privateKey = false)
        {
            scope.ValidateSshPath(path);
            if (!FileAccessPolicy.IsRegular(path))
                throw new IOException($"Select an existing, ordinary SSH {kind} file outside the workspace and profile.");
            var file = new FileInfo(path);
            if (file.Length == 0) throw new IOException($"The SSH {kind} file cannot be empty.");
            var mode = OperatingSystem.IsWindows() ? 0 : File.GetUnixFileMode(path);
            var forbidden = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
            if (privateKey)
                forbidden |= UnixFileMode.GroupRead | UnixFileMode.OtherRead | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            if ((mode & forbidden) != 0)
                throw new UnauthorizedAccessException($"Tighten permissions on the SSH {kind} file before using it.");
            return new FileStamp(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc, mode);
        }

        scope.ValidateSshRoots();
        var client = Check(_executable, "client");
        var trust = Check(_knownHosts, "known_hosts");
        if (_identity != null)
            return [client, trust, Check(_identity, "identity", privateKey: true)];
        if (!OperatingSystem.IsWindows())
        {
            if (_agent == null || !File.Exists(_agent))
                throw new IOException("Start an SSH agent or configure an SSH identity file for unattended authentication.");
            scope.ValidateSshPath(_agent);
        }
        return [client, trust];
    }

    internal void Recheck(FileAccessPolicy scope)
    {
        if (!_approvedFiles.SequenceEqual(ValidateFiles(scope)))
            throw new IOException("The SSH client, identity or known_hosts file changed during approval. Review the command again.");
    }

    private static string RemoteDirectory(string root, string workdir)
    {
        if (workdir is "." or "./") return root;
        if (workdir.StartsWith("./", StringComparison.Ordinal)) workdir = workdir[2..];
        if (string.IsNullOrWhiteSpace(workdir) || workdir.Length > 1024 || workdir.Contains('\\') ||
            workdir.Any(FileAccessPolicy.UnsafeControl) || workdir.StartsWith('~') ||
            workdir.Split('/').Any(s => s is "" or "." or ".."))
            throw new ArgumentException("Choose a relative POSIX subdirectory beneath the configured SSH working directory.");
        return root.TrimEnd('/') + "/" + workdir;
    }

    internal string ApprovalDetails =>
        "This sends the command to the SSH host. The remote account can access files and the network beyond its starting directory.\n" +
        $"{StopWarning}\n\nSSH destination\n{_options.User}@{_options.Host} (port {_options.Port})\n\n" +
        $"OpenSSH client\n{_executable}\n\nHost trust\n{_knownHosts} (strict verification)\n\n" +
        $"Authentication\n{_identity ?? "Local SSH agent"} (no forwarding)\n\n" +
        $"Remote working directory\n{_directory}\n\nRemote shell\n/bin/sh\n\n";

    // ssh sends one command string to the server's login shell. Quote both arguments for a POSIX login shell.
    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    private static string ConfigPath(string path) => "\"" + path.Replace(Path.DirectorySeparatorChar, '/') + "\"";

    internal ProcessStartInfo Launch(string command)
    {
        var start = new ProcessStartInfo(_executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(_executable)!,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment.Clear();
        start.Environment["SSH_ASKPASS_REQUIRE"] = "never";
        if (_agent != null) start.Environment["SSH_AUTH_SOCK"] = _agent;
        if (OperatingSystem.IsWindows())
        {
            start.Environment["PATH"] = Environment.SystemDirectory;
            start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        }
        else start.Environment["PATH"] = "/usr/bin:/bin";

        void Add(params string[] args)
        {
            foreach (var argument in args) start.ArgumentList.Add(argument);
        }
        Add("-F", "none", "-T", "-n", "-a", "-x");
        foreach (var option in new[]
        {
            "BatchMode=yes", "StrictHostKeyChecking=yes", "UpdateHostKeys=no", "VerifyHostKeyDNS=no",
            "GlobalKnownHostsFile=none", "UserKnownHostsFile=" + ConfigPath(_knownHosts),
            "PreferredAuthentications=publickey", "PubkeyAuthentication=yes", "PasswordAuthentication=no",
            "KbdInteractiveAuthentication=no", "NumberOfPasswordPrompts=0", "ClearAllForwardings=yes",
            "PermitLocalCommand=no", "ControlMaster=no", "ControlPath=none", "ConnectionAttempts=1",
            "ConnectTimeout=10", "ServerAliveInterval=15", "ServerAliveCountMax=2"
        }) Add("-o", option);
        if (_identity != null)
            Add("-o", "IdentitiesOnly=yes", "-o", "IdentityAgent=none", "-o", "IdentityFile=" + ConfigPath(_identity));
        else
            Add("-o", "IdentitiesOnly=no", "-o", "IdentityFile=none");

        var directory = _directory == "~" ? "\"$HOME\"" :
            _directory.StartsWith('~') ? "\"$HOME\"" + Quote(_directory[1..]) : Quote(_directory);
        Add("-p", _options.Port.ToString(CultureInfo.InvariantCulture), "-l", _options.User, "--", _options.Host,
            $"cd {directory} && exec /bin/sh -c {Quote(command)}");
        return start;
    }
}

internal sealed partial class FileAccessPolicy
{
    internal void ValidateSshRoots()
    {
        RejectLinkedAncestors(Resolve("."));
        if (_excluded != null) RejectLinkedAncestors(_excluded);
    }

    internal void ValidateSshPath(string path)
    {
        if (Includes(path) || _excluded != null && Within(_excluded, path, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Keep the SSH client, identity, agent and trust files outside the workspace and profile.");
        RejectLinkedAncestors(path);
    }
}
