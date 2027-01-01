using System.Diagnostics;
using System.Text.Json;

namespace Hermes.Cli.Tests;

public sealed class DesktopCommandTests
{
    private static string Package(string path)
    {
        Directory.CreateDirectory(path);
        string executable = Path.Combine(path, OperatingSystem.IsWindows() ? "Hermes.Desktop.exe" : "Hermes.Desktop");
        File.WriteAllBytes(executable, []);
        foreach (var suffix in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
            File.WriteAllBytes(Path.Combine(path, "Hermes.Desktop" + suffix), []);
        return executable;
    }

    private static async Task<CliResult> RunAsync(string directory, string[] arguments, Action<ProcessStartInfo>? started = null)
    {
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        var app = new CliApplication(TextReader.Null, output, diagnostics)
        {
            DesktopAppDirectory = directory,
            StartDesktop = info =>
            {
                if (started == null) throw new InvalidOperationException("Unexpected launch.");
                started(info);
                return Process.GetCurrentProcess();
            }
        };
        var code = await app.RunAsync(arguments, TestContext.Current.CancellationToken);
        return new(code, output.ToString(), diagnostics.ToString());
    }

    [Fact]
    public async Task BundleForwardsOnlyExplicitArgumentsWithoutShellOrProfileCreation()
    {
        using var f = new CliFixture();
        string cli = Directory.CreateDirectory(Path.Combine(f.Root, "cli")).FullName;
        string home = Path.Combine(f.Root, "new root");
        string trusted = Package(Path.Combine(f.Root, "desktop"));
        Package(f.Workspace);
        string model = "route/an ID & (test)";
        ProcessStartInfo? info = null;
        var result = await RunAsync(cli,
            ["--home", home, "--profile=review", "desktop", "--workspace", f.Workspace, "--new", "--model", model, "--json"],
            value => info = value);
        Assert.Equal(0, result.Code);
        Assert.Equal(Environment.ProcessId, result.Json.GetProperty("id").GetInt32());
        Assert.NotNull(info);
        Assert.Equal(trusted, info.FileName);
        Assert.False(info.UseShellExecute);
        Assert.Equal(Path.GetDirectoryName(trusted), info.WorkingDirectory);
        Assert.Equal(["--home", home, "--profile", "review", "--workspace", f.Workspace, "--new", "--model", model], info.ArgumentList);
        Assert.False(Directory.Exists(home));

        var dryRun = await RunAsync(cli, ["gui", "--dry-run", "--json", "-r", "my chat"]);
        Assert.Equal(0, dryRun.Code);
        Assert.Equal(trusted, dryRun.Json.GetProperty("executable").GetString());
        Assert.Equal(["--session", "my chat"], dryRun.Json.GetProperty("arguments").Deserialize<string[]>()!);
    }

    [Theory]
    [InlineData("Debug", "")]
    [InlineData("Release", "linux-x64")]
    public async Task SourceUsesMatchingConfigurationAndRuntime(string configuration, string runtime)
    {
        using var f = new CliFixture();
        string Project(string name)
        {
            string root = Directory.CreateDirectory(Path.Combine(f.Root, "src", name)).FullName;
            File.WriteAllBytes(Path.Combine(root, name + ".csproj"), []);
            return Directory.CreateDirectory(Path.Combine(root, "bin", configuration, "net11.0", runtime)).FullName;
        }
        string cli = Project("Hermes.Cli");
        string expected = Package(Project("Hermes.Desktop"));
        var result = await RunAsync(cli, ["desktop", "--dry-run", "--json", "-p", "review"]);
        Assert.Equal(0, result.Code);
        Assert.Equal(expected, result.Json.GetProperty("executable").GetString());
        Assert.Equal(["--profile", "review"], result.Json.GetProperty("arguments").Deserialize<string[]>()!);
        File.Delete(Path.Combine(Path.GetDirectoryName(expected)!, "Hermes.Desktop.deps.json"));
        Assert.Equal(1, (await RunAsync(cli, ["desktop", "--dry-run"])).Code);
    }

    [Fact]
    public void MacBundleResolvesOnlyItsPackagedExecutable()
    {
        using var f = new CliFixture();
        string cli = Directory.CreateDirectory(Path.Combine(f.Root, "cli")).FullName;
        string expected = Package(Path.Combine(f.Root, "desktop", "Hermes.app", "Contents", "MacOS"));
        Assert.Equal(expected, CliApplication.ResolveDesktop(cli, true));
    }

    [Fact]
    public async Task NoFallbackToWorkspaceOrThroughSymbolicLinks()
    {
        using var f = new CliFixture();
        string cli = Directory.CreateDirectory(Path.Combine(f.Root, "cli")).FullName;
        string fake = Package(f.Workspace);
        var missing = await RunAsync(cli, ["desktop", "--workspace", f.Workspace, "--dry-run"]);
        Assert.Equal(1, missing.Code);
        Assert.Empty(missing.Out);
        Assert.Equal(1, (await RunAsync(f.Workspace, ["desktop", "--dry-run"])).Code);
        if (OperatingSystem.IsWindows()) return;
        string directory = Path.Combine(f.Root, "desktop");
        Directory.CreateSymbolicLink(directory, f.Workspace);
        Assert.Equal(1, (await RunAsync(cli, ["desktop", "--dry-run"])).Code);
        Directory.Delete(directory);
        string executable = Package(directory);
        File.Delete(executable);
        File.CreateSymbolicLink(executable, fake);
        Assert.Equal(1, (await RunAsync(cli, ["desktop", "--dry-run"])).Code);
    }

    [Theory]
    [InlineData("--new", "--session", "test")]
    [InlineData("--model", "different", "--session", "test")]
    [InlineData("--profile", "../escape")]
    [InlineData("--executable", "workspace-app")]
    [InlineData("--dry-run", "--wait")]
    [InlineData("--model=--other")]
    public async Task RejectsConflictsBeforeLaunch(params string[] args)
    {
        using var f = new CliFixture();
        Assert.Equal(2, (await RunAsync(f.Root, ["desktop", .. args])).Code);
    }
}
