using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Hermes.LocalModels;

internal sealed partial class LocalServer
{
    // setsid makes this process the leader of a new group. The monitor inherits the
    // group's identity and pins it until it signals its own group. The engine gets
    // /dev/null as stdin and never inherits the control descriptor. No user text is
    // interpolated into this program. PPID closes the race before setpriv takes effect.
    private const string Guard = """
        [ "$PPID" = "$1" ] || exit 125
        shift
        exec 3<&0
        (
            IFS= read -r signal <&3
            /usr/bin/rm -f -- ./server.key
            exec /usr/bin/kill -KILL -- "-$$"
        ) </dev/null >/dev/null 2>&1 &
        exec 3<&-
        exec "$@" </dev/null
        """;

    private string KeyFile => Path.Combine(_directory, "server.key");

    private ProcessStartInfo Prepare(string executable, string model)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        using (var file = new FileStream(KeyFile, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        }))
        {
            file.Write(Encoding.ASCII.GetBytes(_key!));
            file.Flush(flushToDisk: true);
        }
        var start = new ProcessStartInfo("/usr/bin/setsid")
        {
            WorkingDirectory = _directory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            ArgumentList =
            {
                "/usr/bin/setpriv", "--no-new-privs", "--pdeathsig=KILL", "--", "/bin/sh", "-c", Guard,
                "hermes-local", Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
                executable, "--host", "127.0.0.1", "--port", _port.ToString(CultureInfo.InvariantCulture),
                "--api-key-file", KeyFile, "--model", model, "--alias", Model,
                "-ngl", "0", "--parallel", "1", "--ctx-size", (_options.ContextLength ?? 8192).ToString(CultureInfo.InvariantCulture),
                "--no-ui", "--jinja"
            }
        };
        start.Environment.Clear();
        start.Environment["HOME"] = _directory;
        start.Environment["TMPDIR"] = _directory;
        start.Environment["XDG_CACHE_HOME"] = _directory;
        start.Environment["PATH"] = "/usr/bin:/bin";
        start.Environment["LANG"] = "C.UTF-8";
        return start;
    }

    // Keep independently owned read descriptors alive for the entire child lifetime.
    // The launcher opens these exact files even if a pathname changes after approval.
    private static string Descriptor(SafeFileHandle file) =>
        $"/proc/{Environment.ProcessId}/fd/{file.DangerousGetHandle().ToInt64()}";

    private void Run(Action<CancellationToken> recheck, CancellationToken token)
    {
        using var child = new Process();
        SafeFileHandle? executable = null, model = null;
        bool started = false;
        try
        {
            token.ThrowIfCancellationRequested();
            executable = LocalFiles.Acquire(_options.Executable, true);
            model = LocalFiles.Acquire(_options.ModelPath, false);
            if (_options.ApprovedExecutable is { } binary && LocalFiles.Inspect(executable) != binary ||
                _options.ApprovedModel is { } weights && LocalFiles.Inspect(model) != weights)
                throw new StartupFailure("The approved local executable or model changed. Review the files before starting again.");
            child.StartInfo = Prepare(Descriptor(executable), Descriptor(model));
            CheckApproval(recheck, token);
            started = child.Start();
            if (!started) throw new StartupFailure("The local model process did not start.");
            lock (_gate) _process = child;
            CheckApproval(recheck, token);
            _ = DrainAsync(child.StandardOutput.BaseStream);
            _ = DrainAsync(child.StandardError.BaseStream);
            _spawned.TrySetResult();
            child.WaitForExit();
        }
        catch (Exception ex)
        {
            _spawned.TrySetException(ex);
        }
        finally
        {
            Close();
            bool failed = false;
            try
            {
                if (started && !child.WaitForExit(2000))
                {
                    Kill(child);
                    if (!child.WaitForExit(3000)) throw new TimeoutException("Local model shutdown timed out.");
                }
            }
            catch (Exception) { failed = true; }
            try { CleanDirectory(); }
            catch (Exception) { failed = true; }
            lock (_gate) _process = null;
            model?.Dispose();
            executable?.Dispose();
            if (failed)
                _finished.TrySetException(new InvalidOperationException("The private local model process or files could not be cleaned up."));
            else
                _finished.TrySetResult();
        }
    }

    private static void CheckApproval(Action<CancellationToken> recheck, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { recheck(token); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new StartupFailure("The approved local executable or model changed. Review the files before starting again.");
        }
        token.ThrowIfCancellationRequested();
    }

    private static async Task DrainAsync(Stream source)
    {
        // Native logs can include credentials, full prompts and multi-megabyte lines.
        try { await source.CopyToAsync(Stream.Null, 8192).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    private static void Kill(Process child)
    {
        try { child.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
    }

    private void CleanDirectory()
    {
        try { File.Delete(KeyFile); }
        catch (DirectoryNotFoundException) { }
        try { Directory.Delete(_directory, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }
}
