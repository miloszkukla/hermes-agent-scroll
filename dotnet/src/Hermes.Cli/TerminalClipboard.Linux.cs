using System.Diagnostics;
using System.Runtime.InteropServices;
using Hermes.Application;

namespace Hermes.Cli;

internal sealed partial class TerminalClipboard
{
    internal static bool LocalDisplay(string? value)
    {
        if (value is not { Length: >= 2 and <= 12 } || value[0] != ':') return false;
        var parts = value[1..].Split('.');
        return parts.Length <= 2 && parts.All(part => part.Length is > 0 and <= 5 && part.All(char.IsAsciiDigit));
    }

    private ProcessStartInfo LinuxHelper(bool paste)
    {
        string? socket = _environment("WAYLAND_DISPLAY");
        bool wayland = !string.IsNullOrEmpty(socket);
        string helper = _fixture ?? (!wayland ? "/usr/bin/xclip" : paste ? "/usr/bin/wl-paste" : "/usr/bin/wl-copy");
        CheckExecutable(helper, _fixture != null);
        var start = new ProcessStartInfo(helper)
        {
            UseShellExecute = false, WorkingDirectory = "/",
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Clear();
        start.Environment["LANG"] = "C.UTF-8";
        if (wayland)
        {
            string? directory = _environment("XDG_RUNTIME_DIR");
            if (directory == null || !Path.IsPathFullyQualified(directory) || Path.GetFullPath(directory) != directory ||
                socket is not { Length: > 0 and < 108 } || socket is "." or ".." ||
                socket.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.'))
                throw new InvalidOperationException();
            start.Environment["WAYLAND_DISPLAY"] = socket;
            start.Environment["XDG_RUNTIME_DIR"] = directory;
            start.ArgumentList.Add("--type");
            start.ArgumentList.Add(paste ? "image/png" : "text/plain;charset=utf-8");
            if (paste) start.ArgumentList.Add("--no-newline");
        }
        else
        {
            string? display = _environment("DISPLAY");
            if (!LocalDisplay(display)) throw new InvalidOperationException();
            start.Environment["DISPLAY"] = display;
            string? authority = _environment("XAUTHORITY");
            if (string.IsNullOrEmpty(authority) && _environment("HOME") is { Length: > 0 } home)
            {
                string defaultPath = Path.Combine(home, ".Xauthority");
                if (File.Exists(defaultPath)) authority = defaultPath;
            }
            if (!string.IsNullOrEmpty(authority))
            {
                if (!Path.IsPathFullyQualified(authority) || Path.GetFullPath(authority) != authority ||
                    !Hermes.Tools.FileAccessPolicy.IsRegular(authority)) throw new InvalidOperationException();
                start.Environment["XAUTHORITY"] = authority;
            }
            start.ArgumentList.Add("-selection");
            start.ArgumentList.Add("clipboard");
            start.ArgumentList.Add("-t");
            start.ArgumentList.Add(paste ? "image/png" : "UTF8_STRING");
            start.ArgumentList.Add(paste ? "-o" : "-i");
        }
        return start;
    }

    private async Task<byte[]?> LinuxAsync(string? text, CancellationToken token)
    {
        using var child = new Process { StartInfo = LinuxHelper(text == null) };
        token.ThrowIfCancellationRequested();
        if (!child.Start()) throw new IOException();
        using var cancel = token.Register(Stop);
        try
        {
            using var input = child.StandardInput.BaseStream;
            using var output = child.StandardOutput.BaseStream;
            using var error = child.StandardError.BaseStream;
            if (text != null)
                await input.WriteAsync(Utf8.GetBytes(text), token).ConfigureAwait(false);
            input.Close();
            using var data = new MemoryStream();
            if (text == null)
            {
                var chunk = new byte[16384];
                while (await output.ReadAsync(chunk, token).ConfigureAwait(false) is var length && length != 0)
                {
                    if (data.Length + length > Attachments.MaxFileBytes) throw new InvalidDataException();
                    data.Write(chunk, 0, length);
                }
            }

            // Successful copy helpers fork a selection owner. Waiting for inherited stderr or stdout
            // to reach EOF would block until the clipboard changes again.
            await child.WaitForExitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (child.ExitCode != 0) throw new IOException();
            return text == null ? data.ToArray() : null;
        }
        catch
        {
            Stop();
            throw;
        }

        void Stop()
        {
            try { child.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }
    }

    private static void CheckExecutable(string helper, bool fixture)
    {
        const int noFollow = 0x100;
        const uint identity = 15; // statx type, mode, link count and owner
        static LinuxStat Inspect(string path)
        {
            if (StatX(-100, path, noFollow, identity, out var item) != 0 || (item.Mask & identity) != identity ||
                (item.Mode & 0x12) != 0) throw new InvalidOperationException();
            return item;
        }

        if (!Path.IsPathFullyQualified(helper) || Path.GetFullPath(helper) != helper) throw new InvalidOperationException();
        var file = Inspect(helper);
        if ((file.Mode & 0xfc00) != 0x8000 || (file.Mode & 0x49) == 0 || file.Links != 1)
            throw new InvalidOperationException();
        if (fixture) return;
        if (file.Owner != 0) throw new InvalidOperationException();
        foreach (string path in new[] { "/", "/usr", "/usr/bin" })
        {
            var directory = Inspect(path);
            if ((directory.Mode & 0xf000) != 0x4000 || directory.Owner != 0)
                throw new InvalidOperationException();
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStat
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(16)] internal uint Links;
        [FieldOffset(20)] internal uint Owner;
        [FieldOffset(28)] internal ushort Mode;
    }

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int StatX(int directory, string path, int flags, uint mask, out LinuxStat stat);
}
