using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Tools;

internal sealed partial class Terminal(DockerTerminalOptions? docker, SshTerminalOptions? ssh)
{
    private static readonly string[] InheritedNames =
    [
        "PATH", "HOME", "USER", "LOGNAME", "LANG", "LC_ALL", "LC_CTYPE", "TMPDIR", "TMP", "TEMP",
        "SYSTEMROOT", "WINDIR", "COMSPEC", "PATHEXT", "USERPROFILE", "APPDATA", "LOCALAPPDATA",
        "HOMEDRIVE", "HOMEPATH", "ProgramFiles", "ProgramFiles(x86)", "ProgramData", "DOTNET_ROOT"
    ];

    private const int ActiveLimit = 4;
    private const int HistoryLimit = 8;
    private readonly Lock _sync = new();
    private readonly List<TerminalJob> _jobs = [];
    private Task? _shutdown;

    internal static string CleanOutput(string text) => Documents.PlainText.CleanOutput(text);

    internal async Task<ToolResult> RunAsync(FileAccessPolicy scope, JsonElement args, ApprovalHandler approve, CancellationToken token)
    {
        if (args.EnumerateObject().Any(p => p.Name is not ("command" or "timeout" or "workdir" or "background" or "interactive")))
            throw new ArgumentException("Supply command and optional timeout, workdir, background or local interactive input.");
        var background = args.Flag("background");
        var interactive = args.Flag("interactive");
        if (interactive && !background || (docker != null || ssh != null) && args.TryGetProperty("interactive", out _))
            throw new ArgumentException("Only local background commands support interactive input.");
        var command = args.Require("command");
        if (command.Length > 32_000 || Documents.PlainText.HiddenCharacters().IsMatch(command) || command.Replace("\r\n", "").Contains('\r'))
            throw new ArgumentException("The command is too long or contains hidden characters.");
        var workdir = args.Text("workdir") ?? ".";
        var remote = ssh == null ? null : new SshCommand(ssh, scope, workdir);
        var directory = remote == null ? scope.Resolve(workdir) : scope.Root;
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException("Choose an existing working directory in the workspace.");
        var seconds = args.Number("timeout", 180, 1, 600);
        var shell = OperatingSystem.IsWindows() ? Path.Join(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";
        var container = docker == null ? null : new DockerCommand(docker, scope, directory, token);
        var description = background ? "Start a background command on this computer" : "Run a command on this computer";
        if (container != null)
            description = background ? "Start a background command in Docker" : "Run a command in Docker";
        if (remote != null)
            description = background ? "Start a background command over SSH" : "Run a command over SSH";
        var details = (remote?.ApprovalDetails ?? container?.ApprovalDetails ??
            $"This runs as your account and can access files and the network beyond the workspace.\nWorking directory\n{directory}\n\nShell\n{shell}\n\n") +
            (background ? "The process may continue after this turn. This chat can read its output and stop it.\n" : "") +
            (interactive ? "Keep standard input open. This chat can request additional input with separate approval for every transfer.\n" : "") +
            $"Time limit\n{seconds} seconds\n\nCommand\n{command}";
        lock (_sync) CheckCapacity(background);
        await ToolJson.ConfirmAsync(approve, new("terminal", description, details), token).ConfigureAwait(false);

        container?.Recheck(scope, directory, token);
        remote?.Recheck(scope);
        var group = container == null && remote == null && OperatingSystem.IsLinux() && File.Exists("/usr/bin/setsid");
        TerminalJob job;
        lock (_sync)
        {
            CheckCapacity(background);
            token.ThrowIfCancellationRequested();
            try
            {
                var start = remote?.Launch(command) ?? container?.Launch(command) ?? LocalStart(shell, command, scope.Resolve(directory), group);
                var cwd = remote == null ? scope.Relative(directory) : workdir;
                job = new TerminalJob(start, command, cwd, background, group, seconds, token, container, remote != null, interactive);
            }
            catch
            {
                container?.Dispose();
                throw;
            }
            _jobs.Add(job);
            TrimHistory();
        }
        if (background)
        {
            token.ThrowIfCancellationRequested();
            return ToolJson.Result(new
            {
                output = "Background process started. Use process_manage for results.",
                session_id = job.Id, job.Pid, exit_code = 0, job.StdinOpen
            });
        }

        try
        {
            var result = await job.Completion.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var (output, truncated) = job.Output();
            return ToolJson.Result(new
            {
                output, exit_code = result.Code, timed_out = result.Reason == "timeout", truncated, result.Error
            }, result.Code != 0);
        }
        finally
        {
            lock (_sync) _jobs.Remove(job);
        }
    }

    private static ProcessStartInfo LocalStart(string shell, string command, string directory, bool group)
    {
        var start = new ProcessStartInfo(group ? "/usr/bin/setsid" : shell)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment.Clear();
        foreach (var name in InheritedNames)
            if (Environment.GetEnvironmentVariable(name) is { } value)
                start.Environment[name] = value;
        start.Environment["TERM"] = "dumb";
        start.Environment["NO_COLOR"] = "1";
        if (OperatingSystem.IsWindows())
            start.Arguments = $"/d /s /c \"{command}\"";
        else
        {
            if (group)
                start.ArgumentList.Add(shell);
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(command);
        }
        return start;
    }

    private void CheckCapacity(bool background)
    {
        if (_shutdown != null) throw new InvalidOperationException("The terminal session has closed.");
        if (background && _jobs.Count(job => job.Background && !job.Completion.IsCompleted) >= ActiveLimit)
            throw new InvalidOperationException("This chat already has four running jobs. Wait for one or stop it first.");
    }

    private void TrimHistory()
    {
        var completed = _jobs.Where(job => job.Background && job.Completion.IsCompleted).ToArray();
        foreach (var old in completed.Take(completed.Length - HistoryLimit))
            _jobs.Remove(old);
    }

    internal TerminalJob[] BackgroundJobs()
    {
        lock (_sync)
        {
            TrimHistory();
            return _jobs.Where(job => job.Background).ToArray();
        }
    }

    internal async Task<ToolResult> ManageAsync(JsonElement args, ApprovalHandler approve, CancellationToken token)
    {
        var action = args.Require("action");
        var input = action is "write" or "submit" or "close";
        if (input)
        {
            if (docker != null || ssh != null || args.EnumerateObject().Any(p => p.Name is not ("action" or "session_id" or "data")) ||
                action == "close" && args.TryGetProperty("data", out _))
                throw new ArgumentException("Use write or submit with data, or close without data, on an interactive local job.");
        }
        else if (args.EnumerateObject().Any(p => p.Name is not ("action" or "session_id" or "timeout" or "offset" or "limit")) ||
            action is not ("list" or "poll" or "log" or "wait" or "kill"))
            throw new ArgumentException("Use list, poll, log, wait or kill for a job started by this chat.");
        var jobs = BackgroundJobs();
        if (action == "list")
            return ToolJson.Result(new { processes = jobs.Select(j => j.Summary()) });
        var id = args.Require("session_id");
        var job = jobs.FirstOrDefault(j => j.Id == id);
        if (job == null)
            return ToolJson.Result(new { status = "not_found", error = "No matching background process in this chat." }, true);
        if (input)
            return await job.SendAsync(action, args, approve, token).ConfigureAwait(false);
        if (action == "log")
        {
            var offset = args.Number("offset", -1, 0, int.MaxValue);
            return job.Log(offset, args.Number("limit", 200, 1, 2000));
        }
        if (action == "poll")
            return ToolJson.Result(job.Summary(preview: 1000));

        token.ThrowIfCancellationRequested();
        if (action == "kill")
        {
            job.Stop();
            await job.Completion.WaitAsync(token).ConfigureAwait(false);
        }
        else
        {
            var seconds = args.Number("timeout", 30, 1, 600);
            try { await job.Completion.WaitAsync(TimeSpan.FromSeconds(seconds), token).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                return ToolJson.Result(new
                {
                    status = "timeout", session_id = id, process_running = true, output = job.Preview(1000)
                });
            }
        }
        var result = await job.Completion.ConfigureAwait(false);
        var (output, truncated) = job.Output();
        return ToolJson.Result(new
        {
            status = action == "kill" && result.Reason == "killed" ? "killed" : "exited",
            session_id = id, job.Pid, exit_code = result.Code, completion_reason = result.Reason,
            timed_out = result.Reason == "timeout", output, truncated, result.Error
        }, result.Reason == "error");
    }

    internal Task ShutdownAsync()
    {
        lock (_sync)
        {
            if (_shutdown != null) return _shutdown;
            foreach (var job in _jobs) job.Stop();
            _shutdown = Task.WhenAll(_jobs.Select(j => j.Completion));
            _jobs.Clear();
            return _shutdown;
        }
    }
}
