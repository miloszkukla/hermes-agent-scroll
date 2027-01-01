using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Hermes.LocalModels.Fixture;

/// <summary>Offline process fixture. The input file is inert. A test can select faults in a sibling .scenario file.</summary>
public static partial class FakeServer
{
    public sealed record Launch(int Pid, string Directory, int Port, string Alias, int ContextLength,
        bool PrivateKey, bool PrivateDirectory, bool CleanEnvironment, bool LiteralArguments, bool ClosedInput);

    public static string Prepare(string directory)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var staging = Directory.CreateDirectory(Path.Combine(directory, "engine " + Guid.NewGuid().ToString("N")));
        string source = Path.ChangeExtension(typeof(FakeServer).Assembly.Location, null);
        string target = Path.Combine(staging.FullName, Path.GetFileName(source));
        foreach (var suffix in new[] { "", ".dll", ".runtimeconfig.json", ".deps.json" })
            File.Copy(source + suffix, target + suffix);
        foreach (var library in new[] { "Hermes.LocalModels.dll", "Hermes.Core.dll" })
            File.Copy(Path.Combine(Path.GetDirectoryName(source)!, library), Path.Combine(staging.FullName, library));
        File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // A private app-local host lets the real launcher clear DOTNET_ROOT and all other inherited environment.
        string root = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        string fxr = Directory.EnumerateDirectories(Path.Combine(root, "host", "fxr"))
            .Where(folder => File.Exists(Path.Combine(folder, "libhostfxr.so")))
            .OrderByDescending(folder => Version.TryParse(Path.GetFileName(folder), out var version) ? version : null).First();
        File.CreateSymbolicLink(Path.Combine(staging.FullName, "libhostfxr.so"), Path.Combine(fxr, "libhostfxr.so"));
        Directory.CreateSymbolicLink(Path.Combine(staging.FullName, "shared"), Path.Combine(root, "shared"));
        return target;
    }

    private static void PublishPid(string path)
    {
        File.WriteAllText(path + ".tmp", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    private static int Int(string value) => int.Parse(value, CultureInfo.InvariantCulture);

    private static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsLinux()) return 8;
        if (args is ["--owner", var binary, var input])
        {
            await using var server = await LocalServer.StartAsync(new(binary, input, "owner fixture", 4096), _ => { });
            File.WriteAllText(input + ".ready", "verified");
            await server.Completion;
            return 0;
        }
        if (args is ["--stranger", var rawPort, var output])
        {
            await ObserveAsync(Int(rawPort), output);
            return 0;
        }
        if (args is ["--descendant", var probe])
        {
            PublishPid(probe + ".child");
            await Task.Delay(Timeout.Infinite);
        }
        string Value(string key)
        {
            int index = Array.IndexOf(args, key);
            return index < 0 ? "" : args[index + 1];
        }
        string selected = Value("--model"), alias = Value("--alias"), path = Value("--api-key-file");
        string model = new FileInfo(selected).LinkTarget ?? selected;
        int port = Int(Value("--port"));
        string secret = File.ReadAllText(path);
        string cwd = Environment.CurrentDirectory;
        string mode = File.Exists(model + ".scenario") ? File.ReadAllText(model + ".scenario").Trim() : "";
        var launch = new Launch(Environment.ProcessId, cwd, port, alias, Int(Value("--ctx-size")),
            File.GetUnixFileMode(path) == (UnixFileMode.UserRead | UnixFileMode.UserWrite) &&
                secret.Length >= 32 && secret.Trim() == secret && !args.Any(arg => arg.Contains(secret)) &&
                !Environment.GetEnvironmentVariables().Values.Cast<string>().Any(value => value.Contains(secret)),
            File.GetUnixFileMode(cwd) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute),
            Environment.GetEnvironmentVariable("HOME") == cwd && Environment.GetEnvironmentVariable("TMPDIR") == cwd &&
                new[] { "DOTNET_ROOT", "LD_PRELOAD", "LLAMA_ARG_HOST", "API_SERVER_KEY", "HTTPS_PROXY",
                    "HTTP_PROXY", "HERMES_PRIVATE_SETTING", "OPENAI_API_KEY" }.All(key => Environment.GetEnvironmentVariable(key) == null),
            selected.StartsWith("/proc/", StringComparison.Ordinal) && File.ReadAllText("/proc/self/cmdline").StartsWith("/proc/", StringComparison.Ordinal) &&
                Value("--host") == "127.0.0.1" && Value("-ngl") == "0" && Value("--parallel") == "1" &&
                args.Contains("--no-ui") && args.Contains("--jinja") && !args.Contains("--api-key"),
            new FileInfo("/proc/self/fd/0").LinkTarget == "/dev/null");
        File.WriteAllText(model + ".launch", JsonSerializer.Serialize(launch));
        File.WriteAllText(model + ".pid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        Console.Error.WriteLine(secret); // Must never appear in exceptions or logs from the supervisor.
        if (mode == "exit") return 7;
        if (mode is "exit-on-signal" or "tree")
            _ = Task.Run(async () =>
            {
                while (!File.Exists(model + ".stop")) await Task.Delay(50);
                Environment.Exit(7);
            });
        if (mode == "hang") await Task.Delay(Timeout.Infinite);
        if (mode == "flood")
        {
            string buffer = new string('a', 8192);
            for (int i = 0; i < 128; i++)
            {
                Console.Write(buffer);
                Console.Error.Write(buffer);
            }
        }
        if (mode is "tree" or "tree-loading" or "occupied")
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            if (mode != "occupied") start.ArgumentList.Add("--descendant");
            else
            {
                start.ArgumentList.Add("--stranger");
                start.ArgumentList.Add(Value("--port"));
            }
            start.ArgumentList.Add(model);
            using var child = Process.Start(start)!;
            if (mode is "occupied" or "tree-loading") await Task.Delay(Timeout.Infinite);
        }
        await ServeAsync(model, alias, secret, port, mode);
        return 0;
    }

    private static async Task ObserveAsync(int port, string model)
    {
        var observer = new TcpListener(IPAddress.Loopback, port);
        observer.Start();
        PublishPid(model + ".child");
        while (true)
        {
            using var client = await observer.AcceptTcpClientAsync();
            File.WriteAllText(model + ".connected", "accepted");
            if (await client.GetStream().ReadAsync(new byte[1]) != 0)
                File.WriteAllText(model + ".leak", "unexpected bytes");
            else
                File.WriteAllText(model + ".checked", "empty");
        }
    }
}
