using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Tools;

public sealed record BackgroundProcess(string SessionId, int Pid, string Command, string Cwd,
    DateTimeOffset StartedAt, string Status, int? ExitCode, string? CompletionReason, string OutputPreview)
{
    public bool StdinOpen { get; init; }
}

internal sealed partial class TerminalJob
{
    internal sealed record Exit(int Code, string Reason, string? Error = null);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _lifecycle = new();
    private readonly Capture _stdout;
    private readonly Capture _stderr;
    private readonly string _command;
    private readonly string _directory;
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
    private bool _finished;

    internal string Id { get; } = "proc_" + Guid.NewGuid().ToString("N")[..16];
    internal bool Background { get; }
    internal int Pid { get; }
    internal Task<Exit> Completion { get; }

    internal TerminalJob(ProcessStartInfo start, string command, string directory, bool background,
        bool group, int seconds, CancellationToken token, DockerCommand? container, bool remote, bool interactive)
    {
        Background = background;
        // The confirmation shows the exact command. Never retain arguments or shell assignments in job listings.
        var executable = command.TrimStart().Split([' ', '\t', '\r', '\n'], 2)[0];
        _command = executable.Length <= 80 && executable.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')
            ? SecretRedactor.Redact(executable) : "shell";
        _directory = SecretRedactor.Redact(directory);
        _stdout = new Capture(background);
        _stderr = new Capture(background);
        Process process;
        var launchError = remote ? "Unable to start the configured OpenSSH client." :
            container == null ? "Unable to start the local shell." : "Unable to start the configured Docker CLI.";
        try
        {
            token.ThrowIfCancellationRequested();
            process = Process.Start(start) ?? throw new IOException(launchError);
        }
        catch (Win32Exception ex)
        {
            throw new IOException(launchError, ex);
        }
        Pid = process.Id;
        if (interactive) _input = new InputPipe(process.StandardInput, SecretRedactor.Redact(command));
        Completion = ObserveAsync(process, group, seconds, token, container, remote);
    }

    private async Task<Exit> ObserveAsync(Process process, bool group, int seconds, CancellationToken token, DockerCommand? container, bool remote)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token, deadline.Token);
        string? failure = null;
        var cleanupFailed = false;
        try
        {
            using var interrupt = linked.Token.Register(() => Terminate(process, group));
            if (_input == null) process.StandardInput.Close();
            var outTask = _stdout.DrainAsync(process.StandardOutput, linked.Token);
            var errTask = _stderr.DrainAsync(process.StandardError, linked.Token);
            await Task.WhenAll(outTask, errTask, process.WaitForExitAsync(linked.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception)
        {
            failure = "The shell output could not be collected.";
        }
        finally
        {
            Terminate(process, group);
            CloseInput();
            try
            {
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException) { failure = "Could not confirm process termination."; }
            if (container != null)
            {
                using (container)
                    if (linked.IsCancellationRequested || failure != null)
                        cleanupFailed = !await container.RemoveAsync().ConfigureAwait(false);
            }
        }
        lock (_lifecycle)
        {
            _finished = true;
            using (process)
            using (_stop)
            {
                if (cleanupFailed) return new(-1, "error", $"Could not confirm removal of Docker container {container!.Name}.");
                var warning = remote ? " " + SshCommand.StopWarning : "";
                if (token.IsCancellationRequested) return new(-1, "cancelled", "Command cancelled." + warning);
                if (_stop.IsCancellationRequested) return new(-1, "killed", "Command stopped." + warning);
                if (deadline.IsCancellationRequested) return new(-1, "timeout", $"Command timed out after {seconds} seconds." + warning);
                return failure == null ? new(process.ExitCode, "exited") : new(-1, "error", failure);
            }
        }
    }

    [DllImport("libc", EntryPoint = "kill")]
    private static extern int Signal(int pid, int signal);

    private static void Terminate(Process process, bool group)
    {
        if (group)
            _ = Signal(-process.Id, 9);
        if (process.HasExited) return;
        try { process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException or NotSupportedException)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception fallback) when (fallback is InvalidOperationException or Win32Exception) { }
        }
    }

    internal void Stop()
    {
        lock (_lifecycle)
            if (!_finished) _stop.Cancel();
    }

    internal (string Text, bool Truncated) Output()
    {
        var (output, outClipped) = _stdout.Read();
        var (error, errClipped) = _stderr.Read();
        if (error.Length > 0)
            output += (output.Length > 0 && !output.EndsWith('\n') ? "\n" : "") + error;
        return (SecretRedactor.Redact(Terminal.CleanOutput(output)), outClipped || errClipped);
    }

    internal string Preview(int size)
    {
        var (text, _) = Output();
        return text.Length <= size ? text : text[^size..];
    }

    internal BackgroundProcess Summary(int preview = 200)
    {
        var exit = Completion.IsCompletedSuccessfully ? Completion.Result : null;
        return new(Id, Pid, _command, _directory, _started, exit == null ? "running" : "exited",
            exit?.Code, exit?.Reason, Preview(preview)) { StdinOpen = StdinOpen };
    }

    internal ToolResult Log(int offset, int limit)
    {
        var exit = Completion.IsCompletedSuccessfully ? Completion.Result : null;
        var (text, truncated) = Output();
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var total = lines.Length - (lines[^1].Length == 0 ? 1 : 0);
        var start = offset < 0 ? Math.Max(0, total - limit) : Math.Min(offset, total);
        var count = Math.Min(total - start, limit);
        return ToolJson.Result(new
        {
            session_id = Id, status = exit == null ? "running" : "exited", exit_code = exit?.Code,
            completion_reason = exit?.Reason, output = string.Join('\n', lines, start, count),
            total_lines = total, offset = start, showing = $"{count} lines", truncated,
            next_offset = start + count < total ? start + count : (int?)null
        });
    }

    // Foreground commands retain their original prefix. Jobs retain the latest output as a rolling buffer.
    private sealed class Capture(bool tail)
    {
        private const int Capacity = 50_000;
        private readonly Lock _sync = new();
        private readonly char[] _buffer = new char[Capacity];
        private int _start, _length;
        private bool _truncated;

        internal async Task DrainAsync(StreamReader stream, CancellationToken token)
        {
            // A continually writable pipe must not keep the launcher on the read loop.
            await Task.Yield();
            var chunk = new char[4096];
            while (await stream.ReadAsync(chunk.AsMemory(), token).ConfigureAwait(false) is var length && length != 0)
            {
                lock (_sync)
                {
                    var extra = Math.Max(0, _length + length - Capacity);
                    if (extra > 0)
                    {
                        _truncated = true;
                        if (tail)
                        {
                            _start = (_start + extra) % Capacity;
                            _length -= extra;
                        }
                        else length -= extra;
                    }
                    var end = (_start + _length) % Capacity;
                    var first = Math.Min(Capacity - end, length);
                    chunk.AsSpan(0, first).CopyTo(_buffer.AsSpan(end));
                    chunk.AsSpan(first, length - first).CopyTo(_buffer);
                    _length += length;
                }
            }
        }

        internal (string Text, bool Truncated) Read()
        {
            lock (_sync)
            {
                var first = Math.Min(_length, Capacity - _start);
                return (string.Concat(_buffer.AsSpan(_start, first), _buffer.AsSpan(0, _length - first)), _truncated);
            }
        }
    }
}
