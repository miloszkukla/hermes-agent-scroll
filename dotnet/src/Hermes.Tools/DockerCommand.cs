using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Hermes.Tools;

/// <summary>A single approved command. The model never supplies Docker flags, client paths or cleanup targets.</summary>
internal sealed class DockerCommand : IDisposable
{
    private readonly DockerTerminalOptions _options;
    private readonly string _executable;
    private readonly string _workspace;
    private readonly string _workdir;
    private readonly string _user;
    private DirectoryInfo? _config;

    internal string Name { get; } = "hermes-job-" + Guid.NewGuid().ToString("N");

    internal DockerCommand(DockerTerminalOptions options, FileAccessPolicy scope, string directory, CancellationToken token)
    {
        _options = options;
        _executable = options.Executable is { } path ? Path.GetFullPath(path) : FindClient();
        scope.ValidateDockerMount(_executable, token);
        _workspace = scope.Root;
        var relative = scope.Relative(directory);
        _workdir = relative == "." ? "/workspace" : $"/workspace/{relative}";
        _user = OperatingSystem.IsWindows() || GetUserId() == 0 ? "65534:65534" : $"{GetUserId()}:{GetGroupId()}";
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetUserId();

    [DllImport("libc", EntryPoint = "getegid")]
    private static extern uint GetGroupId();

    private static string FindClient()
    {
        string[] paths = OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Docker", "Docker", "resources", "bin", "docker.exe")]
            : ["/usr/bin/docker", "/Applications/Docker.app/Contents/Resources/bin/docker", "/usr/local/bin/docker", "/opt/homebrew/bin/docker"];
        return paths.FirstOrDefault(File.Exists) ??
            throw new FileNotFoundException("Docker CLI not found. Configure an absolute executable path or install the local Docker CLI.");
    }

    internal string ApprovalDetails =>
        "Docker can read this entire workspace, including hidden files and version control data.\n" +
        $"Image\n{_options.Image} (local only)\n\nDocker CLI\n{_executable}\n\n" +
        $"Workspace\n{_workspace} → /workspace ({(_options.WritableWorkspace ? "read-write" : "read-only")})\n\n" +
        $"Working directory\n{_workdir}\n\nNetwork\n{(_options.AllowNetwork ? "bridge enabled" : "disabled")}\n\n" +
        $"Shell\n/bin/sh as {_user}\n\nContainer\n{Name}\n\n";

    internal void Recheck(FileAccessPolicy scope, string directory, CancellationToken token)
    {
        scope.ValidateDockerMount(_executable, token);
        if (!Directory.Exists(scope.Resolve(directory)))
            throw new DirectoryNotFoundException("The approved working directory is no longer available.");
    }

    private ProcessStartInfo Client()
    {
        var config = _config ??= Directory.CreateTempSubdirectory("hermes-docker-");
        var start = new ProcessStartInfo(_executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = config.FullName,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment.Clear();
        start.Environment["HOME"] = config.FullName;
        if (OperatingSystem.IsWindows())
        {
            start.Environment["USERPROFILE"] = config.FullName;
            start.Environment["PATH"] = Environment.SystemDirectory;
            start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        }
        else start.Environment["PATH"] = "/usr/bin:/bin";
        // Never inherit a remote context, proxy settings, client credentials or a project-local CLI configuration.
        Add(start, "--config", config.FullName, "--host",
            OperatingSystem.IsWindows() ? "npipe:////./pipe/docker_engine" : "unix:///var/run/docker.sock");
        return start;
    }

    private static void Add(ProcessStartInfo start, params string[] arguments)
    {
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
    }

    internal ProcessStartInfo Launch(string command)
    {
        var start = Client();
        var mount = $"type=bind,source={_workspace},target=/workspace,bind-recursive=disabled" +
            (_options.WritableWorkspace ? "" : ",readonly");
        Add(start, "run", "--rm", "--pull=never", "--name", Name,
            "--network", _options.AllowNetwork ? "bridge" : "none",
            "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--user", _user,
            "--pids-limit", "128", "--cpus", "1", "--memory", "1g", "--read-only", "--init",
            "--tmpfs", "/tmp:rw,nosuid,nodev,size=128m", "--env", "HOME=/tmp", "--env", "TERM=dumb",
            "--env", "NO_COLOR=1", "--mount", mount, "--workdir", _workdir,
            "--entrypoint", "/bin/sh", _options.Image, "-c", command);
        return start;
    }

    // Stopping the Docker client alone does not reliably stop work in the daemon.
    internal async Task<bool> RemoveAsync()
    {
        var start = Client();
        Add(start, "rm", "--force", "--volumes", Name);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            using var child = Process.Start(start);
            if (child == null) return false;
            child.StandardInput.Close();
            try
            {
                var output = child.StandardOutput.BaseStream.CopyToAsync(Stream.Null, limit.Token);
                var errors = DrainErrorAsync(child.StandardError, limit.Token);
                await Task.WhenAll(output, errors, child.WaitForExitAsync(limit.Token)).WaitAsync(limit.Token).ConfigureAwait(false);
                return child.ExitCode == 0 || errors.Result.Contains("No such container", StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception or
            OperationCanceledException or AggregateException or NotSupportedException)
        {
            return false;
        }
    }

    private static async Task<string> DrainErrorAsync(StreamReader stream, CancellationToken token)
    {
        var error = new StringBuilder();
        var buffer = new char[1024];
        while (await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false) is var length && length > 0)
            error.Append(buffer, 0, Math.Min(length, 4096 - error.Length));
        return error.ToString();
    }

    public void Dispose()
    {
        if (_config == null) return;
        try { _config.Delete(recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
