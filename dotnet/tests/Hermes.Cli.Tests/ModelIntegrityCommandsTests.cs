using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Hermes.LocalModels.Tests;

namespace Hermes.Cli.Tests;

public sealed class ModelIntegrityCommandsTests
{
    private static string StageFixture(CliFixture f)
    {
        byte[] bytes = GgufFixture.Model(name: "never-show-the-header-name");
        string digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var folder = Directory.CreateDirectory(Path.Combine(f.Profile.Home, "models"));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(folder.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string file = Path.Combine(folder.FullName, $"model-{digest}-{bytes.Length}.gguf");
        File.WriteAllBytes(file, bytes);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return file;
    }

    [Fact]
    public async Task VerificationReadsAnExistingPrivateCopyWithoutStartingAHostOrWritingToTheProfile()
    {
        using var f = new CliFixture();
        string file = StageFixture(f);
        var original = File.ReadAllBytes(file);
        string expected = Convert.ToHexStringLower(SHA256.HashData(original));
        var before = Snapshot();
        var run = await f.RunWith("", true, "local", "verify", file);
        Assert.True(run.Code == 0, run.Error);
        Assert.Contains("Verifying   100%", run.Error);
        Assert.Contains("Verified", run.Out);
        Assert.Contains(expected, run.Out);
        Assert.DoesNotContain("never-show-the-header-name", run.Out + run.Error);
        Assert.DoesNotContain(f.Profile.Home, run.Out + run.Error);
        var json = await f.Ok("local", "verify", file, "--json");
        Assert.Empty(json.Error);
        Assert.Equal(expected, json.Json.GetProperty("sha256").GetString());
        Assert.Equal(original.Length, json.Json.GetProperty("fileBytes").GetInt64());
        Assert.Equal(Path.GetFileName(file), json.Json.GetProperty("fileName").GetString());
        Assert.DoesNotContain(f.Profile.Home, json.Out);
        var listed = await f.Ok("local", "verify", Path.GetFileName(file), "--format", "json");
        Assert.Equal(json.Out, listed.Out);
        Assert.Equal(before, Snapshot());
        Assert.Equal(original, File.ReadAllBytes(file));
        Assert.False(File.Exists(f.Profile.SessionsPath));
        Assert.Empty(f.Requests);

        (string, DateTime)[] Snapshot() => Directory.GetFileSystemEntries(f.Profile.Home, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal).Select(path => (path, File.GetLastWriteTimeUtc(path))).ToArray();
    }

    [Fact]
    public async Task BareNameNeverFallsBackToAWorkingDirectoryFile()
    {
        using var f = new CliFixture();
        string copy = StageFixture(f);
        string leaf = Path.GetFileName(copy);
        string decoy = Path.Combine(f.Workspace, leaf);
        byte[] expected = File.ReadAllBytes(copy);
        File.WriteAllText(decoy, "Invalid model beside the command.");
        var command = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            ArgumentList = { typeof(CliApplication).Assembly.Location, "--home", f.Root, "local", "verify", leaf, "--json" },
            WorkingDirectory = f.Workspace, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        async Task<CliResult> ProbeAsync()
        {
            using var child = Process.Start(command)!;
            var stdout = child.StandardOutput.ReadToEndAsync(f.Token);
            var stderr = child.StandardError.ReadToEndAsync(f.Token);
            try { await child.WaitForExitAsync(f.Token).WaitAsync(TimeSpan.FromSeconds(30), f.Token); }
            finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
            return new CliResult(child.ExitCode, await stdout, await stderr);
        }

        var result = await ProbeAsync();
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(leaf, result.Json.GetProperty("fileName").GetString());
        File.WriteAllBytes(decoy, expected);
        File.Delete(copy);
        var missing = await ProbeAsync();
        Assert.NotEqual(0, missing.Code);
        Assert.Empty(missing.Out);
        Assert.False(File.Exists(copy));
        Assert.Equal(expected, File.ReadAllBytes(decoy));
    }

    [Fact]
    public async Task VerificationRejectsAnotherProfileAndExternalFilesWithoutCreatingANewHome()
    {
        using var f = new CliFixture();
        var copy = StageFixture(f);
        var absent = await f.Run("local", "verify", copy, "--profile", "missing");
        Assert.Equal(2, absent.Code);
        Assert.False(Directory.Exists(Path.Combine(f.Root, "profiles", "missing")));
        Directory.CreateDirectory(Path.Combine(f.Root, "profiles", "second"));
        var foreign = await f.Run("local", "verify", copy, "--profile", "second");
        Assert.NotEqual(0, foreign.Code);
        Assert.Empty(foreign.Out);
        var other = await f.Run("local", "verify", Path.GetFileName(copy), "--profile", "second");
        Assert.NotEqual(0, other.Code);
        Assert.Empty(other.Out);
        string outside = Path.Combine(f.Workspace, Path.GetFileName(copy));
        File.Copy(copy, outside);
        var external = await f.Run("local", "verify", outside);
        Assert.NotEqual(0, external.Code);
        Assert.Empty(external.Out);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task VerificationDetectsAChangedWeightWithoutModifyingIt()
    {
        using var f = new CliFixture();
        string path = StageFixture(f);
        byte[] changed = File.ReadAllBytes(path);
        changed[^1] ^= 0x7f;
        File.WriteAllBytes(path, changed);
        var result = await f.Run("local", "verify", path, "--json");
        Assert.NotEqual(0, result.Code);
        Assert.Contains("SHA-256", result.Error);
        Assert.Empty(result.Out);
        Assert.Equal(changed, File.ReadAllBytes(path));
        Assert.Empty(f.Requests);
    }

    private sealed class ProgressCancel(string phase, CancellationTokenSource source) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (value?.StartsWith(phase + "   ", StringComparison.Ordinal) == true) source.Cancel();
        }
    }

    private sealed class Consent(TextWriter preview) : TextReader
    {
        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>(Regex.Match(preview.ToString()!, @"Type (MERGE [A-F0-9]{6}) to assemble").Groups[1].Value);
    }

    [Theory]
    [InlineData("Verifying")]
    [InlineData("Hashing sources")]
    [InlineData("Planning output")]
    [InlineData("Rechecking sources")]
    [InlineData("Assembling model")]
    [InlineData("Verifying model")]
    public async Task CancellingProgressDoesNotPublishOrChangeAnyCopy(string phase)
    {
        using var f = new CliFixture();
        bool verify = phase == "Verifying";
        string copy = StageFixture(f);
        var original = File.ReadAllBytes(copy);
        var pieces = GgufFixture.Split();
        string part = Path.Combine(f.Workspace, "piece-00001-of-00002.gguf");
        File.WriteAllBytes(part, pieces[0]);
        File.WriteAllBytes(Path.Combine(f.Workspace, "piece-00002-of-00002.gguf"), pieces[1]);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        using var diagnostics = new ProgressCancel(phase, source);
        using var input = new Consent(diagnostics);
        using var output = new StringWriter();
        var code = await f.App(input, output, diagnostics, true).RunAsync(
            ["--home", f.Root, "local", verify ? "verify" : "merge", verify ? copy : part], source.Token);
        Assert.True(code == 130, diagnostics.ToString());
        Assert.True(source.IsCancellationRequested);
        Assert.Empty(output.ToString());
        Assert.Equal(copy, Assert.Single(Directory.GetFileSystemEntries(Path.GetDirectoryName(copy)!)));
        Assert.Equal(original, File.ReadAllBytes(copy));
        Assert.Empty(f.Requests);
    }
}
