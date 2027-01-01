#!/usr/bin/env dotnet
#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:property EnableDefaultRunWorkingDirectory=false
using System.Diagnostics;
using System.Net;
using System.Text.Json;

if (args.Length is < 2 or > 3 || args.Length == 3 && args[2] != "--all")
{
    Console.WriteLine("Run after a Release build from the solution directory on Linux.");
    Console.WriteLine("dotnet run --file scripts/CheckGateway.cs -- UPSTREAM_SOURCE VIRTUAL_ENV/bin/python [--all]");
    return args is ["--help"] ? 0 : 2;
}

if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("The isolated CLI launcher requires Linux.");
var source = Path.GetFullPath(args[0]);
var python = Path.GetFullPath(args[1]);
var bin = Path.GetDirectoryName(python)!;
var venv = Path.GetDirectoryName(bin)!;
if (!File.Exists("Hermes.slnx") || !File.Exists("tests/Hermes.Desktop.Tests/bin/Release/net11.0/Hermes.Desktop.Tests.dll"))
    throw new InvalidOperationException("Run dotnet build Hermes.slnx -c Release first.");
if (!File.Exists(python) || !File.Exists(Path.Combine(venv, "pyvenv.cfg")) ||
    !File.Exists(Path.Combine(source, "hermes_cli", "main.py")) || File.Exists(Path.Combine(source, ".env")))
    throw new ArgumentException("Supply a clean Hermes main checkout without .env and the Python executable from its prepared virtual environment.");

var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
builder.WebHost.UseKestrelCore().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
builder.Services.AddRoutingCore();
await using var model = builder.Build();
var calls = 0;
const string modelId = "fixture-agent";
const string answer = "Gateway answered successfully.";
model.MapGet("/v1/models", () => new { data = new[] { new { id = modelId } } });
model.MapPost("/v1/chat/completions", async (HttpContext http) =>
{
    using var body = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
    if (body.RootElement.GetProperty("model").GetString() != modelId)
    {
        http.Response.StatusCode = 400;
        return;
    }
    Interlocked.Increment(ref calls);
    if (!body.RootElement.TryGetProperty("stream", out var stream) || stream.ValueKind != JsonValueKind.True)
    {
        await http.Response.WriteAsJsonAsync(new
        {
            id = "test", model = modelId, @object = "chat.completion",
            choices = new[] { new { index = 0, message = new { role = "assistant", content = answer }, finish_reason = "stop" } }
        });
        return;
    }
    http.Response.ContentType = "text/event-stream";
    foreach (var text in new[] { "Gateway ", "answered ", "successfully.", "" })
    {
        var frame = new
        {
            id = "test", model = modelId, @object = "chat.completion.chunk", created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            choices = new[] { new { index = 0, delta = new { content = text }, finish_reason = text == "" ? "stop" : null } }
        };
        await http.Response.WriteAsync("data: " + JsonSerializer.Serialize(frame) + "\n\n");
        await http.Response.Body.FlushAsync();
    }
    await http.Response.WriteAsync("data: [DONE]\n\n");
});

using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(30));
var token = deadline.Token;
using var cancelled = model.Lifetime.ApplicationStopping.Register(deadline.Cancel);
await model.StartAsync(token);
var folder = Directory.CreateTempSubdirectory("HermesParity-");
try
{
    var home = folder.CreateSubdirectory("home").FullName;
    var run = Directory.CreateDirectory(Path.Combine(folder.FullName, "run"),
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute).FullName;
    var profile = Directory.CreateDirectory(Path.Combine(home, ".hermes")).FullName;
    var sibling = folder.CreateSubdirectory("reviewer").FullName;
    var launcher = Path.Combine(folder.FullName, "hermes");
    var config = $$"""
        model:
          default: {{modelId}}
          provider: fixture
        providers:
          fixture:
            api: {{model.Urls.Single()}}/v1
            name: Fixture
            api_mode: chat_completions
            key_env: FIXTURE_API_KEY
            models:
              {{modelId}}: {}
            context_length: 64000
        auxiliary:
          title_generation:
            enabled: false
        approvals:
          mode: manual

        """;
    File.WriteAllText(Path.Combine(sibling, "config.yaml"), config);
    File.WriteAllText(Path.Combine(profile, "config.yaml"),
        config + $"hosted_rooms:\n  profiles:\n    reviewer: {JsonSerializer.Serialize(sibling)}\n");
    foreach (var location in new[] { profile, sibling })
        File.WriteAllText(Path.Combine(location, ".env"), "FIXTURE_API_KEY=local-fixture\n");

    // The test client runs only 'gateway attach'. Never let it start a separate, detached daemon.
    var environment = new Dictionary<string, string>
    {
        ["HOME"] = home, ["HERMES_HOME"] = profile, ["HERMES_RUNTIME_DIR"] = run, ["XDG_RUNTIME_DIR"] = run,
        ["PATH"] = bin + ":/usr/bin:/bin", ["VIRTUAL_ENV"] = venv, ["PYTHONNOUSERSITE"] = "1",
        ["HERMES_E2E_TEST"] = "1", ["GIT_NO_LAZY_FETCH"] = "1", ["PYTHONDONTWRITEBYTECODE"] = "1",
        ["NO_PROXY"] = "127.0.0.1,localhost,::1", ["HTTP_PROXY"] = "http://127.0.0.1:9", ["HTTPS_PROXY"] = "http://127.0.0.1:9"
    };
    var vars = string.Join(" ", environment.Select(pair => Quote(pair.Key + "=" + pair.Value)));
    File.WriteAllText(launcher, $"""
        #!/bin/sh
        set -eu
        test "$1" = gateway && test "$2" = attach || exit 2
        cd {Quote(source)}
        exec /usr/bin/env -i {vars} {Quote(python)} -m hermes_cli.main gateway attach --json

        """.Replace("\r\n", "\n"));
    File.SetUnixFileMode(launcher, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

    var launch = new ProcessStartInfo(python)
    {
        WorkingDirectory = source, UseShellExecute = false, RedirectStandardInput = true,
        RedirectStandardOutput = true, RedirectStandardError = true,
        ArgumentList = { "-m", "hermes_cli.main", "--profile", "default", "gateway", "run", "--quiet", "--idle-exit" }
    };
    launch.Environment.Clear();
    foreach (var pair in environment) launch.Environment[pair.Key] = pair.Value;
    launch.Environment["HERMES_GATEWAY_DETACHED"] = "1";
    using var owner = Process.Start(launch) ?? throw new InvalidOperationException("Could not start the original gateway.");
    try
    {
        owner.StandardInput.Close();
        var output = owner.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
        var errors = owner.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
        await WaitForOwnerAsync(owner, profile, launcher, token);
        Console.WriteLine("Isolated upstream gateway ready. Running desktop interoperability checks.");
        var all = args.Length == 3;
        var test = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            ArgumentList = { "test", all ? "Hermes.slnx" : "tests/Hermes.Desktop.Tests", "-c", "Release", "--no-build", "-m:1",
                "--disable-build-servers", "--logger", "trx;LogFileName=gateway.trx" }
        };
        if (!all)
        {
            test.ArgumentList.Add("--filter");
            test.ArgumentList.Add("FullyQualifiedName~UpstreamGatewayRendersCanonicalTranscript|FullyQualifiedName~GroupRoomKeepsItsOwnTranscriptAndDraft");
        }
        test.Environment["TEST_HERMES_EXECUTABLE"] = test.Environment["TEST_GROUP_EXECUTABLE"] = launcher;
        using var suite = Process.Start(test) ?? throw new InvalidOperationException("Could not launch tests.");
        try { await suite.WaitForExitAsync(token); }
        finally { await StopAsync(suite); }
        if (suite.ExitCode != 0) return suite.ExitCode;
        if (calls < 2 || owner.HasExited) throw new InvalidOperationException("The test provider did not observe both gateway workflows.");
        Console.WriteLine("Verified direct and group sessions through the upstream gateway.");
        return 0;
    }
    finally { await StopAsync(owner); }
}
finally
{
    await model.StopAsync();
    folder.Delete(recursive: true);
}

static string Quote(string text) => "'" + text.Replace("'", "'\\''") + "'";

static async Task StopAsync(Process owned)
{
    if (!owned.HasExited)
    {
        try { owned.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (owned.HasExited) { }
    }
    await owned.WaitForExitAsync(CancellationToken.None);
}

static async Task WaitForOwnerAsync(Process owner, string profile, string launcher, CancellationToken token)
{
    using var ready = CancellationTokenSource.CreateLinkedTokenSource(token);
    ready.CancelAfter(TimeSpan.FromSeconds(120));
    var marker = Path.Combine(profile, "gateway.pid");
    while (!owner.HasExited && !ready.IsCancellationRequested)
    {
        await Task.Delay(350, ready.Token);
        if (!File.Exists(marker)) continue;
        var start = new ProcessStartInfo(launcher)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "gateway", "attach", "--json" }
        };
        start.Environment.Clear();
        using var probe = Process.Start(start) ?? throw new InvalidOperationException("Could not check the temporary gateway.");
        try
        {
            var grant = probe.StandardOutput.ReadToEndAsync(ready.Token);
            var errors = probe.StandardError.BaseStream.CopyToAsync(Stream.Null, ready.Token);
            await Task.WhenAll(grant, errors, probe.WaitForExitAsync(ready.Token));
            if (probe.ExitCode != 0) continue;
            using var state = JsonDocument.Parse(await File.ReadAllTextAsync(marker, ready.Token));
            using var json = JsonDocument.Parse(await grant);
            var endpoint = json.RootElement.GetProperty("endpoint");
            if (state.RootElement.GetProperty("pid").GetInt32() != owner.Id ||
                state.RootElement.GetProperty("hermes_home").GetString() != profile ||
                endpoint.GetProperty("profile_id").GetString() != profile ||
                !new Uri(endpoint.GetProperty("api_origin").GetString()!).IsLoopback)
                throw new InvalidOperationException("The gateway did not identify itself as the disposable test owner.");
            return;
        }
        finally { await StopAsync(probe); }
    }
    throw new InvalidOperationException("The temporary gateway could not start. Check the upstream virtual environment and gateway extras.");
}
