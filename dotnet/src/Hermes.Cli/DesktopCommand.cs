using System.Diagnostics;
using Hermes.Application;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    internal string DesktopAppDirectory { get; init; } = AppContext.BaseDirectory;
    internal Func<ProcessStartInfo, Process?> StartDesktop { get; init; } = Process.Start;

    private async Task<int> DesktopAsync(CancellationToken token)
    {
        if (_args.At(1) != null || _args.Has("dry-run") && _args.Has("wait"))
            throw new ArgumentException("Use desktop [--dry-run | --wait] with desktop options only.");

        var arguments = new List<string>();
        foreach (var key in _args.Keys)
        {
            switch (key)
            {
                case "dry-run" or "wait" or "json" or "quiet":
                case "format" when _args.Json && !_args.StreamJson:
                    continue;
                case "new":
                    arguments.Add("--new");
                    break;
                case "home" or "workspace" or "profile" or "resume" or "session-id" or "model":
                    string value = _args.Get(key)!;
                    ArgumentException.ThrowIfNullOrWhiteSpace(value);
                    arguments.Add(key is "resume" or "session-id" ? "--session" : "--" + key);
                    arguments.Add(key is "home" or "workspace" ? Path.GetFullPath(value) : value);
                    break;
                default:
                    throw new ArgumentException($"Unsupported desktop option --{key}.");
            }
        }

        // Validate against the same parser as the desktop before starting a process.
        DesktopLaunch.Parse([.. arguments]);
        string executable = ResolveDesktop(DesktopAppDirectory, OperatingSystem.IsMacOS());
        string workingDirectory = Path.GetDirectoryName(executable)!;
        if (_args.Has("dry-run"))
            return Print(new { executable, workingDirectory, arguments }, string.Join('\n', new[] { executable }.Concat(arguments)));

        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var item in arguments)
            start.ArgumentList.Add(item);

        token.ThrowIfCancellationRequested();
        using var process = StartDesktop(start) ?? throw new InvalidOperationException("The desktop application did not start.");
        if (!_args.Has("wait"))
            return Print(new { process.Id }, _args.Quiet ? "" : $"Started Hermes Desktop (PID {process.Id}).");

        process.StandardInput.Close();
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
        await process.WaitForExitAsync(token);
        await Task.WhenAll(stdout, stderr);
        Print(new { process.Id, process.ExitCode }, "");
        return process.ExitCode;
    }

    internal static string ResolveDesktop(string appDirectory, bool macOS)
    {
        // Only the known install layout and the matching build output are trusted.
        // Never search PATH, a workspace, the current directory or arbitrary parents.
        var app = new DirectoryInfo(appDirectory);
        string name = OperatingSystem.IsWindows() ? "Hermes.Desktop.exe" : "Hermes.Desktop";
        string destination;
        if (app is { Name: "cli", Parent: { } bundle })
        {
            RequireDirectory(app);
            destination = Path.Combine(bundle.FullName, "desktop");
            RequireDirectory(new DirectoryInfo(destination));
            if (macOS && Directory.Exists(Path.Combine(destination, "Hermes.app")))
                destination = Descend(destination, "Hermes.app", "Contents", "MacOS");
        }
        else
        {
            var framework = app.Name == "net11.0" ? app : app.Parent;
            if (framework is not { Name: "net11.0", Parent: { Name: "Debug" or "Release" } config } ||
                config.Parent is not { Name: "bin", Parent: { Name: "Hermes.Cli", Parent: { Name: "src" } src } cli })
                throw new InvalidOperationException("Run the CLI from a Hermes bundle or a matching source build.");
            for (var dir = app; dir != null && dir.FullName != src.FullName; dir = dir.Parent)
                RequireDirectory(dir);
            RequireFile(Path.Combine(cli.FullName, "Hermes.Cli.csproj"));
            string project = Descend(src.FullName, "Hermes.Desktop");
            RequireFile(Path.Combine(project, "Hermes.Desktop.csproj"));
            destination = Descend(project, "bin", config.Name, framework.Name);
            if (app != framework)
                destination = Descend(destination, app.Name);
        }
        foreach (var suffix in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
            RequireFile(Path.Combine(destination, "Hermes.Desktop" + suffix));
        string executable = Path.Combine(destination, name);
        RequireFile(executable);
        return executable;

        static string Descend(string path, params string[] parts)
        {
            foreach (var part in parts)
            {
                path = Path.Combine(path, part);
                RequireDirectory(new DirectoryInfo(path));
            }
            return path;
        }

        static void RequireDirectory(DirectoryInfo directory)
        {
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new DirectoryNotFoundException("Missing or linked desktop directory. Build Hermes.Desktop with the same configuration or install the complete bundle.");
        }

        static void RequireFile(string path)
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new FileNotFoundException("Missing or linked desktop file. Build Hermes.Desktop with the same configuration or install the complete bundle.");
        }
    }
}
