#!/usr/bin/env dotnet
#:property PublishAot=false
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;

if (args.Length is < 1 or > 2 || args[0] is not
    ("linux-x64" or "linux-arm64" or "osx-x64" or "osx-arm64" or "win-x64" or "win-arm64"))
{
    Console.WriteLine("Run from the solution directory with .NET 11.");
    Console.WriteLine("dotnet run --file scripts/Publish.cs -- <linux|osx|win>-<x64|arm64> [output directory]");
    return args is ["--help"] ? 0 : 2;
}

if (!File.Exists("Hermes.slnx")) throw new DirectoryNotFoundException("Change to the directory containing Hermes.slnx.");
var rid = args[0];
var windows = rid.StartsWith("win-", StringComparison.Ordinal);
var mac = rid.StartsWith("osx-", StringComparison.Ordinal);
var destination = Directory.CreateDirectory(Path.GetFullPath(args.Length == 2 ? args[1] : "artifacts"));
var name = "Hermes-" + rid;
var archive = Path.Combine(destination.FullName, name + (windows ? ".zip" : ".tar.gz"));
if (File.Exists(archive) || File.Exists(archive + ".sha256"))
    throw new IOException("An archive or checksum with this name already exists. Choose an empty output directory.");
var stage = destination.CreateSubdirectory(".stage-" + Guid.NewGuid().ToString("N"));
var root = stage.CreateSubdirectory(name).FullName;
try
{
    var desktop = mac ? Path.Combine("desktop", "Hermes.app", "Contents", "MacOS") : "desktop";
    await PublishAsync("Hermes.Desktop", desktop, "Hermes.Desktop");
    await PublishAsync("Hermes.Cli", "cli", "hermes-dotnet");
    if (mac)
    {
        File.Copy("scripts/Info.plist", Path.Combine(root, "desktop", "Hermes.app", "Contents", "Info.plist"));
        var resources = Directory.CreateDirectory(Path.Combine(root, "desktop", "Hermes.app", "Contents", "Resources"));
        File.Copy("scripts/icon.icns", Path.Combine(resources.FullName, "icon.icns"));
    }

    foreach (var file in new[] { "README.md", "LICENSE", "NOTICE.md" }) Add(file);
    foreach (var directory in new[] { "docs", "licenses" })
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            Add(file);
    foreach (var project in Directory.EnumerateDirectories("src", "Hermes.*"))
    {
        var guide = Path.Combine(project, "README.md");
        if (File.Exists(guide)) Add(guide);
    }

    var temporary = Path.Combine(stage.FullName, "payload");
    if (windows)
        ZipFile.CreateFromDirectory(root, temporary, CompressionLevel.Optimal, includeBaseDirectory: true);
    else
    {
        using var output = File.Create(temporary);
        using var gzip = new GZipStream(output, CompressionLevel.Optimal);
        using var writer = new TarWriter(gzip);
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            using var input = File.OpenRead(file);
            var entry = new PaxTarEntry(TarEntryType.RegularFile, Path.GetRelativePath(stage.FullName, file).Replace('\\', '/'))
            {
                DataStream = input,
                Mode = (UnixFileMode)(Path.GetFileName(file) is "Hermes.Desktop" or "hermes-dotnet" ? 0x1ed : 0x1a4)
            };
            writer.WriteEntry(entry);
        }
    }

    string digest;
    using (var stream = File.OpenRead(temporary))
        digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream));
    File.Move(temporary, archive);
    var checksum = digest + "  " + Path.GetFileName(archive);
    File.WriteAllText(archive + ".sha256", checksum + "\n");
    Console.WriteLine(checksum);
    return 0;
}
finally
{
    stage.Delete(true);
}

void Add(string file)
{
    var target = Path.Combine(root, file);
    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    File.Copy(file, target);
}

async Task PublishAsync(string project, string folder, string executable)
{
    var target = Path.Combine(root, folder);
    var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
    foreach (var arg in new[] { "publish", $"src/{project}/{project}.csproj", "-c", "Release", "-r", rid,
        "--self-contained", "true", "-o", target, "--disable-build-servers", "-m:1",
        "-p:DebugType=None", "-p:DebugSymbols=false", "-p:UseAppHost=true" })
        start.ArgumentList.Add(arg);
    using var publish = Process.Start(start) ?? throw new InvalidOperationException("Could not run dotnet publish.");
    await publish.WaitForExitAsync();
    if (publish.ExitCode != 0) throw new InvalidOperationException($"Could not publish {project} for {rid}.");
    if (!File.Exists(Path.Combine(target, executable + (windows ? ".exe" : ""))) ||
        !File.Exists(Path.Combine(target, executable + ".runtimeconfig.json")) ||
        Directory.EnumerateFiles(target, "XamlMcp*", SearchOption.AllDirectories).Any())
        throw new InvalidDataException($"Unexpected Release files for {project}.");
    // Platform dependencies can ship native debug symbols even when the managed build omits its own.
    foreach (var symbols in Directory.EnumerateFiles(target, "*.pdb", SearchOption.AllDirectories))
        File.Delete(symbols);
    foreach (var notice in new[] { "LICENSE.txt", "ThirdPartyNotices.txt" })
    {
        var path = Path.Combine(target, notice);
        if (File.Exists(path)) File.Move(path, Path.ChangeExtension(path, ".md"));
    }
}
