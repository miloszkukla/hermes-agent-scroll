using System.Diagnostics;
using System.Text;

namespace Hermes.Cli;

internal static class EditorCommand
{
    internal static ProcessStartInfo StartInfo(Func<string, string?> variable, string file)
    {
        string? command = variable("VISUAL");
        if (string.IsNullOrWhiteSpace(command)) command = variable("EDITOR");
        if (string.IsNullOrWhiteSpace(command)) command = OperatingSystem.IsWindows() ? "notepad.exe" : "nano";
        var parts = Split(command);
        string name = Path.GetFileNameWithoutExtension(parts[0]).ToLowerInvariant();
        if (name is "sh" or "bash" or "zsh" or "dash" or "fish" or "cmd" or "powershell" or "pwsh" ||
            OperatingSystem.IsWindows() && Path.GetExtension(parts[0]).ToLowerInvariant() is ".cmd" or ".bat")
            throw new ArgumentException("Choose a foreground editor executable, without a shell.");
        var start = new ProcessStartInfo(parts[0])
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(file)!
        };
        foreach (var arg in parts.Skip(1)) start.ArgumentList.Add(arg);
        start.ArgumentList.Add(file);
        return start;
    }

    // Only tokenization. No shell, substitutions, response files or interpolation of the seed.
    internal static List<string> Split(string command)
    {
        if (command.Length > 8192 || command.Any(c => char.IsControl(c) && c != '\t'))
            throw Invalid();
        List<string> parts = [];
        var part = new StringBuilder();
        char quote = '\0';
        bool started = false;
        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];
            if (quote == 0 && char.IsWhiteSpace(c))
            {
                Finish();
                continue;
            }
            started = true;
            if (quote == 0 && c is '\'' or '"') quote = c;
            else if (c == quote) quote = '\0';
            else if (c == '\\' && quote != '\'' && i + 1 < command.Length &&
                (command[i + 1] == '"' || quote == 0 && (command[i + 1] == '\'' || char.IsWhiteSpace(command[i + 1])) ||
                 !OperatingSystem.IsWindows() && command[i + 1] == '\\'))
                part.Append(command[++i]);
            else if (quote == 0 && (c is ';' or '|' or '&' or '>' or '<' or '`' or '$' || c == '\\' && i == command.Length - 1))
                throw Invalid();
            else part.Append(c);
        }
        Finish();
        if (quote != 0 || parts.Count is 0 or > 128 || string.IsNullOrWhiteSpace(parts[0])) throw Invalid();
        return parts;

        void Finish()
        {
            if (started) parts.Add(part.ToString());
            part.Clear();
            started = false;
        }

        static ArgumentException Invalid() =>
            new("Check the executable and quoted arguments in VISUAL or EDITOR.");
    }

    internal static async Task<int> RunAsync(ProcessStartInfo start, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        start.FileName = Resolve(start);
        using var editor = Process.Start(start) ?? throw new InvalidOperationException("The editor could not start.");
        try
        {
            await editor.WaitForExitAsync(token);
            return editor.ExitCode;
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!editor.HasExited) editor.Kill(entireProcessTree: true);
                await editor.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or
                NotSupportedException or TimeoutException or AggregateException) { }
            throw;
        }
    }

    // Never implicitly search the current project or a relative PATH entry for an editor.
    private static string Resolve(ProcessStartInfo start)
    {
        var executable = start.FileName;
        if (Path.IsPathFullyQualified(executable)) return executable;
        if (Path.GetFileName(executable) != executable)
            throw new ArgumentException("Use an absolute editor path or an executable name on PATH.");
        if (OperatingSystem.IsWindows() && !Path.HasExtension(executable)) executable += ".exe";
        start.Environment.TryGetValue("PATH", out string? search);
        IEnumerable<string> folders = (search ?? "").Split(Path.PathSeparator);
        if (OperatingSystem.IsWindows()) folders = folders.Prepend(Environment.SystemDirectory);
        foreach (var folder in folders)
        {
            if (!Path.IsPathFullyQualified(folder)) continue;
            string path = Path.Combine(folder, executable);
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("The configured editor is unavailable.");
    }
}
