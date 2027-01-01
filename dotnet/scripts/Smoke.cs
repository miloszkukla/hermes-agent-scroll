#!/usr/bin/env dotnet
#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:property EnableDefaultRunWorkingDirectory=false
using System.Diagnostics;
using System.Net;
using System.Text.Json;

if (args.Length != 1 || args[0] == "--help")
{
    Console.WriteLine("dotnet run --file scripts/Smoke.cs -- path/to/hermes-dotnet");
    return args.Length == 1 ? 0 : 2;
}

var executable = Path.GetFullPath(args[0]);
if (!File.Exists(executable)) throw new FileNotFoundException("Choose the CLI executable from a build or extracted package.", executable);
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
var token = deadline.Token;
var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
builder.Services.AddRoutingCore();
await using var server = builder.Build();
int calls = 0;
server.MapPost("/v1/chat/completions", async (HttpContext http) =>
{
    using var payload = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: token);
    var request = payload.RootElement;
    if (request.GetProperty("model").GetString() != "fixture" || request.GetProperty("stream").ValueKind != JsonValueKind.True ||
        request.TryGetProperty("tools", out _) || http.Request.Headers.ContainsKey("Authorization"))
        throw new InvalidDataException("Expected a chat-only stream without credentials.");
    var history = request.GetProperty("messages").EnumerateArray()
        .Where(m => m.GetProperty("role").GetString() is "user" or "assistant")
        .Select(m => m.GetProperty("content").GetString()).ToArray();
    int turn = Interlocked.Increment(ref calls);
    if (turn == 1 && history is not ["First turn"] ||
        turn == 2 && history is not ["First turn", "Answer 1", "Second turn"] || turn > 2)
        throw new InvalidDataException("Unexpected conversation order.");
    http.Response.ContentType = "text/event-stream";
    foreach (string chunk in new[] { "Answer ", turn.ToString(), "" })
    {
        var frame = new
        {
            id = "smoke", model = "fixture", @object = "chat.completion.chunk",
            choices = new[] { new { index = 0, delta = new { content = chunk }, finish_reason = chunk == "" ? "stop" : null } }
        };
        await http.Response.WriteAsync("data: " + JsonSerializer.Serialize(frame) + "\n\n", token);
        await http.Response.Body.FlushAsync(token);
    }
    await http.Response.WriteAsync("data: [DONE]\n\n", token);
});
await server.StartAsync(token);
var folder = Directory.CreateTempSubdirectory("HermesSmoke-");
try
{
    var url = server.Urls.Single() + "/v1";
    await Cli("setup", "--provider", "custom", "--base-url", url, "--model", "fixture");
    var doctor = await Json("doctor");
    Check(doctor.GetProperty("ready").GetBoolean() && doctor.GetProperty("baseUrl").GetString() == url, "Profile setup");
    var first = await Json("--chat-only", "-z", "First turn");
    string id = first.GetProperty("session_id").GetString()!;
    Check(first.GetProperty("text").GetString() == "Answer 1" && !string.IsNullOrEmpty(id), "Streaming chat");
    var second = await Json("--chat-only", "-r", id, "-z", "Second turn");
    Check(second.GetProperty("session_id").GetString() == id && second.GetProperty("text").GetString() == "Answer 2"
        && calls == 2, "Cross-process resume");
    var list = await Json("sessions", "list");
    Check(list.GetArrayLength() == 1 && list[0].GetProperty("id").GetString() == id, "SQLite session list");
    var export = Path.Combine(folder.FullName, "session.md");
    await Cli("sessions", "export", id, "--output", export);
    var markdown = await File.ReadAllTextAsync(export, token);
    Check(markdown.Contains("First turn") && markdown.Contains("Answer 2"), "Markdown export");
    var desktop = await Json("desktop", "--dry-run");
    Check(File.Exists(desktop.GetProperty("executable").GetString()), "Desktop discovery");
}
finally
{
    await server.StopAsync();
    folder.Delete(recursive: true);
}
return 0;

static void Check(bool success, string name)
{
    if (!success) throw new InvalidDataException($"{name} failed.");
    Console.WriteLine($"PASS  {name}");
}

async Task<JsonElement> Json(params string[] arguments) =>
    JsonSerializer.Deserialize<JsonElement>(await Cli([.. arguments, "--json"]));

async Task<string> Cli(params string[] arguments)
{
    var start = new ProcessStartInfo(executable)
    {
        UseShellExecute = false, WorkingDirectory = folder.FullName,
        RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
    };
    foreach (var key in start.Environment.Keys.ToArray())
        if (key.StartsWith("HERMES_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("OPENAI_", StringComparison.OrdinalIgnoreCase))
            start.Environment.Remove(key);
    start.Environment["NO_PROXY"] = start.Environment["no_proxy"] = "127.0.0.1,localhost";
    start.ArgumentList.Add("--home");
    start.ArgumentList.Add(Path.Combine(folder.FullName, "data"));
    foreach (var arg in arguments) start.ArgumentList.Add(arg);
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the CLI.");
    process.StandardInput.Close();
    var stdout = process.StandardOutput.ReadToEndAsync(token);
    var stderr = process.StandardError.ReadToEndAsync(token);
    try { await process.WaitForExitAsync(token); }
    catch (OperationCanceledException)
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync(CancellationToken.None);
        throw;
    }
    if (process.ExitCode != 0) throw new InvalidOperationException($"CLI exited with {process.ExitCode}. {await stderr}");
    return (await stdout).Trim();
}
