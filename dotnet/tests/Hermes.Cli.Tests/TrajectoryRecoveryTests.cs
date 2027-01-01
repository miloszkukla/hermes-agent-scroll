using System.Net;
using System.Text.Json;
using Hermes.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Hermes.Cli.Tests;

public sealed class TrajectoryRecoveryTests
{
    [Fact]
    public async Task GracefulInterruptionCommitsFinishedRowsAndResumesWithoutResendingTheRedactedPrompt()
    {
        using var f = new CliFixture();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        string directory = Path.Combine(f.Root, "research");
        string combined = Path.Combine(directory, "trajectories.jsonl");
        string[] args = ["trajectory", "generate", "--output", directory, "--keep-unreasoned", "--json"];
        const string prompts = "one token=hidden-value\ntwo\n";
        var missingKey = await f.RunWith(prompts, false, [.. args, "--key-env", "HERMES_CLI_TEST_MISSING_SECRET"]);
        Assert.Equal(1, missingKey.Code);
        Assert.False(Directory.Exists(directory));
        f.Answer = (request, token) =>
        {
            if (request.Messages[^1].Content.StartsWith("one", StringComparison.Ordinal))
                return Task.FromResult(new ChatMessage("assistant", "Saved."));
            stop.Cancel();
            return Task.FromCanceled<ChatMessage>(token);
        };
        using var source = new StringReader(prompts);
        int code = await f.App(source, TextWriter.Null, TextWriter.Null).RunAsync(["--home", f.Root, .. args], stop.Token);
        Assert.Equal(130, code);
        Assert.Equal(2, f.Requests.Count);
        string file = Assert.Single(Directory.GetFiles(directory, "batch_*.jsonl"));
        Assert.DoesNotContain("hidden-value", await File.ReadAllTextAsync(file, f.Token));
        Assert.False(File.Exists(combined));

        f.Answer = (_, _) => Task.FromResult(new ChatMessage("assistant", "Retried."));
        var resumed = await f.RunWith(prompts, false, [.. args, "--resume"]);
        Assert.True(resumed.Code == 0, resumed.Error);
        Assert.Equal(1, resumed.Json.GetProperty("skipped").GetInt32());
        Assert.Equal(3, f.Requests.Count);
        Assert.Equal("two", f.Requests.Last().Messages[^1].Content);
        Assert.Equal(2, (await File.ReadAllLinesAsync(combined, f.Token)).Length);
        var unchanged = await f.RunWith(prompts, false, [.. args, "--resume", "--key-env", "HERMES_CLI_TEST_MISSING_SECRET"]);
        Assert.Equal(0, unchanged.Code);
        Assert.Equal(2, unchanged.Json.GetProperty("skipped").GetInt32());
        Assert.Equal(3, f.Requests.Count);
        Assert.Equal(1, (await f.RunWith(prompts, false, [.. args, "--resume", "--base-url", "http://127.0.0.1:8000/v1"])).Code);
        Assert.Equal(2, (await f.Run([.. args, "--resume", "--input", combined])).Code);
        string content = await File.ReadAllTextAsync(combined, f.Token);
        File.Delete(file);
        var gap = await f.RunWith(prompts, false, [.. args, "--resume"]);
        Assert.Equal(1, gap.Code);
        Assert.Contains("unbroken", gap.Error);
        Assert.Equal(content, await File.ReadAllTextAsync(combined, f.Token));
        Assert.Equal(3, f.Requests.Count);
    }

    [Fact]
    public async Task LoopbackProviderStreamsToolCallAndReplyThroughTheProductionDatasetRoute()
    {
        using var f = new CliFixture();
        await File.WriteAllTextAsync(Path.Combine(f.Workspace, "note.md"), "loopback evidence", f.Token);
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
            options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1));
        builder.Services.AddRouting();
        await using var server = builder.Build();
        var requests = new List<JsonElement>();
        server.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            requests.Add(await context.Request.ReadFromJsonAsync<JsonElement>(context.RequestAborted));
            string payload = requests.Count == 1
                ? """{"choices":[{"index":0,"delta":{"role":"assistant","tool_calls":[{"index":0,"id":"read","type":"function","function":{"name":"read_file","arguments":"{\"path\":\"note.md\"}"}}]},"finish_reason":"tool_calls"}]}"""
                : """{"choices":[{"index":0,"delta":{"role":"assistant","content":"Done λ"},"finish_reason":"stop"}]}""";
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync($"data: {payload}\n\ndata: [DONE]\n\n", context.RequestAborted);
        });
        await server.StartAsync(f.Token);
        string directory = Path.Combine(f.Root, "dataset");
        using var source = new StringReader("Read note.md\n");
        using var output = new StringWriter();
        using var errors = new StringWriter();
        int result = await new CliApplication(source, output, errors).RunAsync([
            "--home", f.Root, "trajectory", "generate", "--output", directory, "--provider", "custom",
            "--base-url", server.Urls.Single() + "/v1", "--protocol", "chat-completions", "--model", "offline-model",
            "--read-only", "--workspace", f.Workspace, "--run-budget", "20", "--keep-unreasoned", "--json"
        ], f.Token);
        await server.StopAsync(f.Token);
        Assert.True(result == 0, errors.ToString());
        Assert.Equal(2, requests.Count);
        Assert.Equal("offline-model", requests[0].GetProperty("model").GetString());
        Assert.Equal(2, requests[0].GetProperty("tools").GetArrayLength());
        Assert.DoesNotContain("profile-private", requests[0].ToString());
        JsonElement receipt = requests[1].GetProperty("messages").EnumerateArray().Last();
        Assert.Equal("tool", receipt.GetProperty("role").GetString());
        Assert.Equal("read", receipt.GetProperty("tool_call_id").GetString());
        Assert.Contains("loopback evidence", receipt.GetProperty("content").GetString());
        string line = Assert.Single(await File.ReadAllLinesAsync(Path.Combine(directory, "trajectories.jsonl"), f.Token));
        var record = JsonSerializer.Deserialize<JsonElement>(line);
        Assert.True(record.GetProperty("completed").GetBoolean());
        Assert.EndsWith("Done λ", record.GetProperty("conversations")[4].GetProperty("value").GetString());
        Assert.Equal(1, record.GetProperty("tool_stats").GetProperty("read_file").GetProperty("success").GetInt32());
    }
}
