using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Code;

internal static class PythonProcess
{
    internal static async Task<ToolResult> RunAsync(string path, string code, int seconds, CodeRpc rpc, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var temporary = Directory.CreateTempSubdirectory("hermes-code-");
        try
        {
            var group = OperatingSystem.IsLinux() && File.Exists("/usr/bin/setsid");
            var start = StartInfo(path, group, temporary.FullName, rpc);
            token.ThrowIfCancellationRequested();
            using var child = Process.Start(start) ?? throw new CodeFailure("Could not start Python.");
            return await ObserveAsync(child, group, seconds, code, rpc, token).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                temporary.Refresh();
                if (temporary.Exists)
                    temporary.Delete(recursive: !temporary.Attributes.HasFlag(FileAttributes.ReparsePoint));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static ProcessStartInfo StartInfo(string interpreter, bool group, string folder, CodeRpc rpc)
    {
        var start = new ProcessStartInfo(group ? "/usr/bin/setsid" : interpreter)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        start.Environment.Clear();
        foreach (var name in new[] { "HOME", "USERPROFILE", "TMP", "TEMP", "TMPDIR" })
            start.Environment[name] = folder;
        if (OperatingSystem.IsWindows())
        {
            start.Environment["PATH"] = Environment.SystemDirectory;
            start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        }
        else
        {
            start.Environment["PATH"] = "/usr/bin:/bin";
            start.Environment["LANG"] = "C.UTF-8";
        }
        if (group) start.ArgumentList.Add(interpreter);
        foreach (var flag in new[] { "-I", "-S", "-B", "-u", "-X", "utf8", "-c" })
            start.ArgumentList.Add(flag);
        start.ArgumentList.Add(PythonBridge.Bootstrap(rpc.Enabled));
        return start;
    }

    private static async Task<ToolResult> ObserveAsync(Process child, bool group, int seconds, string code, CodeRpc rpc,
        CancellationToken caller)
    {
        var elapsed = Stopwatch.StartNew();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(caller, deadline.Token);
        var token = stop.Token;
        using var interrupt = token.Register(() => Terminate(child, group));
        var stdout = new OutputCapture(50_000);
        var stderr = new OutputCapture(10_000);
        var read = stdout.DrainAsync(child.StandardOutput.BaseStream, token);
        var bridge = PythonBridge.CommunicateAsync(child.StandardInput.BaseStream, child.StandardError.BaseStream, code, rpc, stderr, token);
        var exit = child.WaitForExitAsync(CancellationToken.None);
        string? failure = null;
        try
        {
            // A protocol failure must stop the child even if it is waiting for a callback response.
            var completed = await Task.WhenAny(exit, bridge).WaitAsync(token).ConfigureAwait(false);
            if (completed == bridge) await bridge.ConfigureAwait(false);
            await exit.WaitAsync(token).ConfigureAwait(false);
            Terminate(child, group);
            await Task.WhenAll(read, bridge).WaitAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (CodeFailure ex) { failure = ex.Message; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or Win32Exception)
        {
            failure = "Python closed its output or callback channel unexpectedly.";
        }
        finally
        {
            if (!exit.IsCompleted || !read.IsCompleted || !bridge.IsCompleted)
                await stop.CancelAsync().ConfigureAwait(false);
            Terminate(child, group);
            try
            {
                await Task.WhenAll(read, bridge, exit).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (TimeoutException) { failure = "Could not confirm termination of the local Python process."; }
            catch (Exception ex) when (ex is OperationCanceledException or CodeFailure or IOException or InvalidOperationException) { }
        }

        caller.ThrowIfCancellationRequested();
        var timedOut = deadline.IsCancellationRequested;
        if (timedOut) failure = $"Python timed out after {seconds} seconds. Check completed changes before retrying.";
        var status = timedOut ? "timeout" : failure != null || !child.HasExited || child.ExitCode != 0 ? "error" : "success";
        return new ToolResult(JsonSerializer.Serialize(new
        {
            status, output = stdout.Text(rpc), stderr = stderr.Text(rpc), error = failure,
            exit_code = child.HasExited ? child.ExitCode : -1,
            stdout_truncated = stdout.Truncated, stdout_bytes_captured = stdout.Captured,
            stdout_bytes_total = stdout.Total, stdout_bytes_omitted = stdout.Total - stdout.Captured,
            stderr_truncated = stderr.Truncated, stderr_bytes_total = stderr.Total,
            tool_calls_made = rpc.Calls.Count, tool_calls = rpc.Calls, tool_errors = rpc.Errors,
            duration_seconds = Math.Round(elapsed.Elapsed.TotalSeconds, 3)
        }), status != "success");
    }

    [DllImport("libc", EntryPoint = "kill")]
    private static extern int Signal(int pid, int signal);

    private static void Terminate(Process child, bool group)
    {
        if (group) _ = Signal(-child.Id, 9);
        if (child.HasExited) return;
        try { child.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException or NotSupportedException)
        {
            try { if (!child.HasExited) child.Kill(); }
            catch (Exception fallback) when (fallback is InvalidOperationException or Win32Exception) { }
        }
    }
}
