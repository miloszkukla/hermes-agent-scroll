using System.Text.Json;
using System.Text.Json.Nodes;
using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed class TrajectoryTests
{
    private static JsonElement[] Tags(JsonElement turn, string tag) =>
        turn.GetProperty("value").GetString()!.Split($"<{tag}>", StringSplitOptions.None).Skip(1)
            .Select(piece => JsonSerializer.Deserialize<JsonElement>(piece.Split($"</{tag}>")[0])).ToArray();

    [Fact]
    public async Task ShareGptExportIsExplicitAndMatchesBatchedCallsByIdWithoutDisclosingPrivateFields()
    {
        using var f = new CliFixture();
        string path = Path.Combine(f.Root, "sample.jsonl");
        string id;
        using (var host = new AgentHost(f.Profile, f.CreateProvider))
        {
            id = host.CreateChat("Private title", f.Workspace, "fixture-model").Id;
            host.Store.AppendBatch(id, [
                new("system", "private-policy"), new("developer", "private-policy"),
                new("user", "Run both with token=hidden-user", Attachments: [new("private.png", "image/png", "SGVsbG8=")]),
                new("assistant", "Checking.", [
                    new("left", "read_file", """{"path":"guide.md","auth":{"password":"hidden-args"}}"""),
                    new("right", "search_files", """{"query":"λ"}""")
                ], Reasoning: "provider-private"),
                new("tool", """[{"password":"hidden-result","result":4}]""", ToolCallId: "right", ToolName: "search_files"),
                new("tool", "First result", ToolCallId: "left", ToolName: "read_file"),
                new("assistant", "Done λ")
            ]);
        }
        Assert.False(File.Exists(path));
        var exported = await f.Ok("trajectory", "export", id, "--output", path, "--json");
        Assert.Equal(id, exported.Json.GetProperty("id").GetString());
        string line = Assert.Single(await File.ReadAllLinesAsync(path, f.Token));
        Assert.DoesNotContain("private", line);
        Assert.DoesNotContain("hidden-", line);
        Assert.DoesNotContain("SGVsbG8", line);
        Assert.DoesNotContain(f.Workspace, line);
        var record = JsonSerializer.Deserialize<JsonElement>(line);
        Assert.True(record.GetProperty("completed").GetBoolean());
        Assert.Equal("fixture-model", record.GetProperty("model").GetString());
        var turns = record.GetProperty("conversations");
        Assert.Equal(["system", "human", "gpt", "tool", "gpt"],
            turns.EnumerateArray().Select(t => t.GetProperty("from").GetString()));
        Assert.Contains("<tools>", turns[0].GetProperty("value").GetString());
        var calls = Tags(turns[2], "tool_call");
        Assert.Equal(2, calls.Length);
        Assert.Equal("guide.md", calls[0].GetProperty("arguments").GetProperty("path").GetString());
        Assert.Equal("λ", calls[1].GetProperty("arguments").GetProperty("query").GetString());
        var responses = Tags(turns[3], "tool_response");
        Assert.Equal("left", responses[0].GetProperty("tool_call_id").GetString());
        Assert.Equal("First result", responses[0].GetProperty("content").GetString());
        Assert.Equal("right", responses[1].GetProperty("tool_call_id").GetString());
        Assert.Equal(4, responses[1].GetProperty("content")[0].GetProperty("result").GetInt32());
        var full = await f.Ok("sessions", "export", id, "--format", "trajectory", "--include-reasoning");
        Assert.Contains("provider-private", full.Out);
        Assert.DoesNotContain("private-policy", full.Out);
        Assert.NotEqual(0, (await f.Run("trajectory", "export", id, "--output", path)).Code);
        Assert.Equal(line, Assert.Single(await File.ReadAllLinesAsync(path, f.Token)));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task MissingToolReceiptsFailExportWithoutInventingAnOutcome()
    {
        using var f = new CliFixture();
        string id;
        using (var host = new AgentHost(f.Profile, f.CreateProvider))
        {
            id = host.CreateChat().Id;
            host.Store.AppendBatch(id, [
                new("user", "question"), new("assistant", "", [new("missing", "read_file", "{}")])
            ]);
        }
        string output = Path.Combine(f.Root, "never-written.jsonl");
        var result = await f.Run("trajectory", "export", id, "--output", output);
        Assert.Equal(1, result.Code);
        Assert.Contains("incomplete", result.Error);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task GenerationResumesByPromptAndOccurrenceWhileSkippingFailuresAndDiscardTombstones()
    {
        using var f = new CliFixture();
        string input = Path.Combine(f.Root, "input.jsonl");
        string directory = Path.Combine(f.Root, "data");
        string output = Path.Combine(directory, "trajectories.jsonl");
        string[] lines =
        [
            """{"id":"ref","prompt":"one","metadata":{"topic":"science","api_key":"hidden-metadata"}}""",
            """{"messages":[{"role":"system","content":"hidden-policy"},{"role":"user","content":"two"}]}""",
            """{"conversations":[{"from":"human","value":"fail"}]}"""
        ];
        await File.WriteAllLinesAsync(input, lines, f.Token);
        f.Answer = (request, _) => request.Messages.Last().Content switch
        {
            "two" => Task.FromResult(new ChatMessage("assistant", "No provider explanation.")),
            "fail" => throw new IOException("hidden-transport-error"),
            _ => Task.FromResult(new ChatMessage("assistant", "Done.", Reasoning: "hidden-reasoning"))
        };
        string[] command = ["batch", "generate", "--input", input, "--output", directory, "--batch-size", "1", "--json"];
        var preview = await f.Ok([.. command, "--dry-run"]);
        Assert.Equal(3, preview.Json.GetProperty("processed").GetInt32());
        Assert.False(Directory.Exists(directory));
        Assert.Empty(f.Requests);
        var first = await f.Run(command);
        Assert.Equal(1, first.Code);
        Assert.DoesNotContain("hidden-", first.Error);
        Assert.Equal(1, first.Json.GetProperty("saved").GetInt32());
        Assert.Equal(1, first.Json.GetProperty("discarded").GetInt32());
        Assert.Equal(1, first.Json.GetProperty("failures").GetInt32());
        Assert.Equal(2, Directory.GetFiles(directory, "batch_*.jsonl").Length);
        string row = Assert.Single(await File.ReadAllLinesAsync(output, f.Token));
        Assert.DoesNotContain("hidden-", row);
        var metadata = JsonSerializer.Deserialize<JsonElement>(row).GetProperty("metadata");
        Assert.Equal("science", metadata.GetProperty("topic").GetString());
        Assert.Equal("ref", metadata.GetProperty("id").GetString());
        Assert.Equal("***", metadata.GetProperty("api_key").GetString());
        Assert.All(f.Requests, request =>
        {
            Assert.Empty(request.Tools);
            Assert.Equal(2, request.Messages.Count);
            Assert.DoesNotContain("profile-private", request.Messages[0].Content);
            Assert.DoesNotContain("hidden-policy", request.Messages[0].Content);
        });
        Assert.Equal(2, (await f.Run(command)).Code);
        f.Answer = (_, _) => Task.FromResult(new ChatMessage("assistant", "Recovered.", Reasoning: "private"));
        await File.WriteAllLinesAsync(input, [lines[2], lines[1], lines[0], lines[0]], f.Token);
        var next = await f.Ok([.. command, "--resume"]);
        Assert.Equal(2, next.Json.GetProperty("skipped").GetInt32());
        Assert.Equal(2, next.Json.GetProperty("saved").GetInt32());
        Assert.Equal(5, f.Requests.Count);
        Assert.Equal(3, (await File.ReadAllLinesAsync(output, f.Token)).Length);
        Assert.Empty((await f.Ok("sessions", "list", "--json")).Json.EnumerateArray());
        var mismatch = await f.Run([.. command, "--resume", "--model", "different"]);
        Assert.Equal(1, mismatch.Code);
        Assert.Equal(5, f.Requests.Count);
    }

    [Fact]
    public async Task OnlyExplicitReadOnlyGenerationOffersWorkspaceFilesAndRecordsTheirOutcomes()
    {
        using var f = new CliFixture();
        await File.WriteAllTextAsync(Path.Combine(f.Workspace, "guide.md"), "fixture words", f.Token);
        string directory = Path.Combine(f.Root, "dataset");
        f.Answer = (request, _) => Task.FromResult(request.Messages[^1].Role == "tool"
            ? new ChatMessage("assistant", "Complete.")
            : new ChatMessage("assistant", "", [
                new("first", "read_file", """{"path":"guide.md"}"""), new("bad", "read_file", """{"path":"../blocked"}""")
            ]));
        var result = await f.RunWith("question\n", false, "trajectory", "generate", "--output", directory,
            "--read-only", "--workspace", f.Workspace, "--keep-unreasoned", "--json");
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(2, f.Requests.Count);
        Assert.All(f.Requests, r => Assert.Equal(["read_file", "search_files"], r.Tools.Select(t => t.Name)));
        Assert.Contains(f.Requests[1].Messages, m => m.Role == "tool" && m.Content.Contains("fixture words"));
        var line = Assert.Single(await File.ReadAllLinesAsync(Path.Combine(directory, "trajectories.jsonl"), f.Token));
        var row = JsonSerializer.Deserialize<JsonElement>(line);
        Assert.Equal(2, row.GetProperty("api_calls").GetInt32());
        var stats = row.GetProperty("tool_stats").GetProperty("read_file");
        Assert.Equal(1, stats.GetProperty("success").GetInt32());
        Assert.Equal(1, stats.GetProperty("failure").GetInt32());
        Assert.Equal(1, row.GetProperty("tool_error_counts").GetProperty("read_file").GetInt32());
        Assert.Equal(2, Tags(row.GetProperty("conversations")[3], "tool_response").Length);
    }

    private static string ResearchRecord()
    {
        ChatMessage[] rows =
        [
            new("user", "keep beginning"),
            new("assistant", "", [new("a", "read_file", "{}")]),
            new("tool", "head-receipt", ToolCallId: "a", ToolName: "read_file"),
            new("assistant", "Start."),
            new("user", "now the middle"),
            new("assistant", "", [new("b", "search_files", "{}")], Reasoning: "private-reason"),
            new("tool", "middle-receipt " + new string('a', 5000) + " password=hidden-secret", ToolCallId: "b", ToolName: "search_files"),
            new("assistant", "", [new("c", "read_file", "{}")]),
            new("tool", "tail-receipt", ToolCallId: "c", ToolName: "read_file"),
            new("assistant", "Keep final.")
        ];
        var record = new TrajectoryCodec([], true).Encode(rows, [], "original-model", DateTimeOffset.UtcNow);
        record["metadata"] = new JsonObject { ["difficulty"] = "hard", ["password"] = "hidden-credential" };
        return record.ToJsonString();
    }

    [Fact]
    public async Task PausedResearchKeepsDryRunsOfflineAndStopsBeforeModelRequests()
    {
        using var f = new CliFixture();
        await f.Ok("pause", "--reason", "operator-private");
        string input = Path.Combine(f.Root, "sample.jsonl");
        string output = Path.Combine(f.Root, "new.jsonl");
        File.WriteAllText(input, ResearchRecord());
        string[] generate = ["trajectory", "generate", "--input", input, "--output", output];
        string[] compress = ["trajectory", "compress", "--input", input, "--output", output,
            "--target-max-tokens", "200", "--protect-last-n-turns", "2"];
        foreach (var command in new[] { generate, compress })
        {
            await f.Ok([.. command, "--dry-run"]);
            var result = await f.Run(command);
            Assert.Equal(1, result.Code);
            Assert.Contains("paused", result.Error);
            Assert.DoesNotContain("operator-private", result.Error);
            Assert.False(Path.Exists(output));
        }
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ANewPauseCommitsTheCompletedShardAndResumeUsesTheRemainingPrompts()
    {
        using var f = new CliFixture();
        string input = Path.Combine(f.Root, "source.jsonl");
        string output = Path.Combine(f.Root, "dataset");
        File.WriteAllText(input, "First\nSecond\n");
        f.Answer = (_, _) =>
        {
            if (f.Requests.Count == 1) new DispatchPause(f.Profile).Engage();
            return Task.FromResult(new ChatMessage("assistant", "Done."));
        };
        string[] command = ["batch", "generate", "--input", input, "--output", output, "--keep-unreasoned"];
        var result = await f.Run(command);
        Assert.Equal(1, result.Code);
        Assert.Contains("paused", result.Error);
        Assert.Single(Directory.GetFiles(output, "batch_*.jsonl"));
        Assert.Single(f.Requests);
        await f.Ok("resume");
        await f.Ok([.. command, "--resume"]);
        Assert.Equal(["First", "Second"], f.Requests.Select(r => r.Messages[^1].Content));
        Assert.Equal(2, File.ReadAllLines(Path.Combine(output, "trajectories.jsonl")).Length);
    }

    [Fact]
    public async Task CompressionKeepsCompleteHeadAndTailToolExchangesAndSummarizesOnlyTheSanitizedMiddle()
    {
        using var f = new CliFixture();
        string input = Path.Combine(f.Root, "original.jsonl");
        string output = Path.Combine(f.Root, "compressed.jsonl");
        string line = ResearchRecord();
        await File.WriteAllTextAsync(input, line, f.Token);
        string[] args = ["trajectory", "compress", "--input", input, "--output", output, "--target-max-tokens", "200",
            "--summary-target-tokens", "32", "--protect-last-n-turns", "2", "--model", "compressor", "--json"];
        var dryRun = await f.Ok([.. args, "--dry-run"]);
        Assert.Equal(1, dryRun.Json.GetProperty("eligible").GetInt32());
        Assert.False(File.Exists(output));
        Assert.Empty(f.Requests);
        f.Answer = (_, _) => Task.FromResult(new ChatMessage("assistant", "Located the requested file. api_key=hidden-summary"));
        var result = await f.Ok(args);
        Assert.Equal(1, result.Json.GetProperty("compressed").GetInt32());
        var request = Assert.Single(f.Requests);
        Assert.Equal("compressor", request.Options.Model);
        Assert.Empty(request.Tools);
        var sent = Assert.Single(request.Messages).Content;
        Assert.Contains("middle-receipt", sent);
        Assert.DoesNotContain("head-receipt", sent);
        Assert.DoesNotContain("tail-receipt", sent);
        Assert.DoesNotContain("private-reason", sent);
        Assert.DoesNotContain("hidden-", sent);
        Assert.Equal(line, await File.ReadAllTextAsync(input, f.Token));
        string changed = Assert.Single(await File.ReadAllLinesAsync(output, f.Token));
        Assert.DoesNotContain("hidden-", changed);
        Assert.DoesNotContain("middle-receipt", changed);
        Assert.Contains("head-receipt", changed);
        Assert.Contains("tail-receipt", changed);
        Assert.Contains("Keep final.", changed);
        var record = new TrajectoryCodec([], false).ReadTrajectory(changed);
        Assert.Equal("hard", record["metadata"]!["difficulty"]!.GetValue<string>());
        Assert.Contains("[CONTEXT SUMMARY]", changed);
        Assert.True(record["compression_metrics"]!["tokens_saved"]!.GetValue<int>() > 100);
        Assert.Equal("original-model", record["model"]!.GetValue<string>());
    }

    [Fact]
    public async Task CompressionPreservesSamplesOnFailureSkipsShortInputsAndDeclinesIncompletePairs()
    {
        using var f = new CliFixture();
        string input = Path.Combine(f.Root, "raw.jsonl");
        string retained = Path.Combine(f.Root, "retained.jsonl");
        string destination = Path.Combine(f.Root, "other.jsonl");
        await File.WriteAllTextAsync(input, ResearchRecord(), f.Token);
        f.Answer = (_, _) => throw new InvalidDataException("private-error");
        string[] args = ["trajectory", "compress", "--input", input, "--json"];
        var first = await f.Ok([.. args, "--output", retained]);
        Assert.Equal(0, first.Json.GetProperty("eligible").GetInt32());
        Assert.Empty(f.Requests);
        var second = await f.Run([.. args, "--output", destination, "--target-max-tokens", "250", "--protect-last-n-turns", "2"]);
        Assert.Equal(1, second.Code);
        Assert.DoesNotContain("private-error", second.Error);
        string saved = await File.ReadAllTextAsync(destination, f.Token);
        Assert.Contains("middle-receipt", saved);
        Assert.False(JsonSerializer.Deserialize<JsonElement>(saved).GetProperty("compression_metrics").GetProperty("was_compressed").GetBoolean());
        f.Answer = (_, _) => Task.FromResult(new ChatMessage("assistant", "[CONTEXT SUMMARY]: I cannot summarize this."));
        var refused = await f.Run([.. args, "--output", destination + ".refused", "--target-max-tokens", "250",
            "--protect-last-n-turns", "2"]);
        Assert.Equal(1, refused.Code);
        string preserved = await File.ReadAllTextAsync(destination + ".refused", f.Token);
        Assert.Contains("middle-receipt", preserved);
        Assert.DoesNotContain("cannot summarize", preserved);
        var broken = TrajectoryCodec.ParseRecord(ResearchRecord());
        broken["conversations"]!.AsArray().RemoveAt(3);
        await File.WriteAllTextAsync(input, broken.ToJsonString(), f.Token);
        var failure = await f.Run([.. args, "--output", destination + ".new"]);
        Assert.Equal(1, failure.Code);
        Assert.False(File.Exists(destination + ".new"));
        Assert.Equal(2, f.Requests.Count);
    }
}
