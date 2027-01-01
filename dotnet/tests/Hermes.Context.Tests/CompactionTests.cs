using Hermes.Core;

namespace Hermes.Context.Tests;

public class CompactionTests
{
    [Theory]
    [InlineData(0, 0, 256000, 192000, 10000)]
    [InlineData(512000, 0, 512000, 256000, 12800)]
    [InlineData(1000000, 0, 1000000, 500000, 25000)]
    [InlineData(100000, 5000, 95000, 71250, 10000)]
    [InlineData(80000, 0, 80000, 64000, 10000)]
    [InlineData(16000, 4000, 12000, 10200, 5100)]
    public void EffectiveWindowAndTailFollowRoute(int window, int reserve, int input, int threshold, int tail)
    {
        var policy = new CompactionPolicy(window, reserve);
        Assert.Equal(input, policy.InputWindow);
        Assert.Equal(threshold, policy.Threshold);
        Assert.Equal(tail, policy.TailBudget);
    }

    [Fact]
    public void PricingIncludesCjkUtf8MediaToolsAndReasoning()
    {
        Assert.Equal(0, ContextCompressor.EstimateText(""));
        Assert.Equal(2, ContextCompressor.EstimateText("abcde"));
        Assert.Equal(6, ContextCompressor.EstimateText("漢字テスト한"));
        Assert.Equal(3, ContextCompressor.EstimateText("Привет"));
        Assert.Equal(1, ContextCompressor.EstimateText("😀"));
        ChatMessage row = new("user", "text", Attachments: [new("test.png", "image/png", new string('A', 100000))]);
        Assert.Equal(1511, ContextCompressor.EstimateTokens([row]));
        Assert.True(ContextCompressor.EstimateTools([new("tool", "desc", "{}")]) > 0);
        Assert.True(ContextCompressor.EstimateTokens([new("assistant", "", Reasoning: "Plan")]) > 10);
    }

    [Fact]
    public async Task ResumingRepairsOnlyTheModelViewAndNeverInventsASuccess()
    {
        ChatMessage[] history =
        [
            new("system", "fixed"),
            new("user", "first"),
            new("user", "second", Attachments: [new("x.png", "image/png", "")]),
            new("assistant", "", [new("a", "save", "{}"), new("b", "check", "{}"), new("c", "read", "{}")]),
            new("tool", "read result", ToolCallId: "c"),
            new("tool", "save result", ToolCallId: "a"),
            new("tool", "stray", ToolCallId: "z"),
            new("assistant", "", [new("a", "read", "{}")]),
            new("tool", "other read", ToolCallId: "a"),
            new("user", "continue")
        ];
        var repaired = ContextCompressor.Resume(history);
        Assert.Equal("save result", repaired[4].Content);
        Assert.True(repaired[5].IsError);
        Assert.Equal("b", repaired[5].ToolCallId);
        Assert.Contains("unknown", repaired[5].Content);
        Assert.Equal("read result", repaired[6].Content);
        Assert.DoesNotContain(repaired, r => r.Content == "stray");
        Assert.NotEqual("a", repaired[8].ToolCallId);
        Assert.Equal(repaired[7].ToolCalls![0].Id, repaired[8].ToolCallId);
        Assert.Equal("stray", history[6].Content);
        Assert.Equal("a", history[8].ToolCallId);
        var selected = await new ContextCompressor().SelectAsync(repaired, TestContext.Current.CancellationToken);
        Assert.Equal("first\n\nsecond", selected[1].Content);
        Assert.Equal("x.png", Assert.Single(selected[1].Attachments!).Name);
        Assert.Equal("first", repaired[1].Content);
    }

    [Fact]
    public async Task SmallTranscriptNeedsNoAuxiliaryCall()
    {
        var calls = 0;
        var engine = new ContextCompressor(summarize: (_, _) => { calls++; return Task.FromResult("summary"); });
        ChatMessage[] rows = [new("system", "policy"), new("user", "task")];
        var result = await engine.CompressAsync(rows, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(result.Changed);
        Assert.True(result.Fits);
        Assert.Same(rows, result.Messages);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ManualHandoffKeepsHeadTailAndDurableBoundaries()
    {
        var engine = new ContextCompressor(summarize: (_, _) => Task.FromResult("Implemented the requested change."));
        var rows = History();
        var result = await engine.CompressAsync(rows, force: true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Changed);
        Assert.True(result.Fits);
        Assert.False(result.UsedFallback);
        Assert.Equal(rows[3].Sequence, result.AfterSequence);
        Assert.Equal(rows[^9].Sequence, result.ThroughSequence);
        Assert.Equal(rows.Take(4), result.Messages.Take(4));
        Assert.Equal(rows.TakeLast(8), result.Messages.TakeLast(8));
        Assert.StartsWith("[CONTEXT COMPACTION", result.Summary!.Content);
        Assert.Contains("Implemented", result.Summary.Content);
        Assert.DoesNotContain(rows, m => m.Content.StartsWith("[CONTEXT COMPACTION", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SummaryHidesSecretMaterialOnBothSidesAndPreservesIdentifiers()
    {
        var rows = History();
        rows[7] = new("user", "Fix #4192 in /tmp/test.cs. API_KEY=custom_value", Reasoning: "sentinel-private-reasoning-4b");
        rows[8] = new("assistant", "", [new("read", "read_file", """{"apiKey":"sample-secret-test"}""")]);
        rows[9] = new("tool", "result", ToolCallId: "read", Attachments: [new("data", "text/plain", "hidden-base64")]);
        string? submitted = null;
        var engine = new ContextCompressor(summarize: (prompt, _) =>
        {
            submitted = prompt;
            return Task.FromResult("sk-abcdefghijklmnop returned this exact-user-secret.");
        }) { KnownSecrets = ["exact-user-secret"] };
        var result = await engine.CompressAsync(rows, force: true, focus: "api_key=unsafe-focus",
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(submitted);
        foreach (var secret in new[] { "custom_value", "sentinel-private-reasoning-4b", "sample-secret-test", "hidden-base64", "unsafe-focus" })
            Assert.DoesNotContain(secret, submitted);
        var body = result.Summary!.Content;
        Assert.DoesNotContain("abcdefghijklmnop", body);
        Assert.DoesNotContain("exact-user-secret", body);
        Assert.Contains("#4192", body);
        Assert.Contains("/tmp/test.cs", body);
    }

    [Fact]
    public async Task AppendedToolRoundReusesHandoffWithoutReplayingTheSummarizer()
    {
        var rows = History(width: 440);
        var calls = 0;
        var engine = new ContextCompressor(new CompactionPolicy(8192, thresholdTokens: 2000),
            (_, _) => { calls++; return Task.FromResult("Tasks completed."); });
        var persisted = new List<CompactionResult>();
        engine.Compacted += persisted.Add;
        rows[0] = rows[0] with { Sequence = 0 };
        var first = await engine.SelectAsync(rows, TestContext.Current.CancellationToken);
        ChatMessage[] next =
        [
            .. rows,
            new("assistant", "", [new("a", "view", "{}")]),
            new("tool", "done", ToolCallId: "a")
        ];
        var second = await engine.SelectAsync(next, TestContext.Current.CancellationToken);
        Assert.Equal(first, second.Take(first.Count));
        Assert.Equal("done", second[^1].Content);
        Assert.Equal(1, calls);
        Assert.Single(persisted);
    }

    [Fact]
    public async Task CompactionNeverSplitsACallBatchOrDropsCurrentAsk()
    {
        var source = History().ToList();
        source.InsertRange(3,
        [
            new ChatMessage("assistant", "", [new("a", "save", "{}"), new("b", "view", "{}")]),
            new ChatMessage("tool", "a result", ToolCallId: "a"),
            new ChatMessage("tool", "b result", ToolCallId: "b")
        ]);
        source.AddRange(
        [
            new ChatMessage("assistant", "", [new("x", "build", "{}")]),
            new ChatMessage("tool", "latest output", ToolCallId: "x")
        ]);
        var result = await new ContextCompressor().CompressAsync(source, force: true,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Changed);
        Assert.Equal(source.Take(6), result.Messages.Take(6));
        Assert.Equal(source.TakeLast(3), result.Messages.TakeLast(3));
        Assert.True(result.UsedFallback);
    }

    [Fact]
    public async Task SummaryFailureUsesDeterministicFallbackOrPreservesOriginal()
    {
        static Task<string> Fail(string _, CancellationToken token) => throw new HttpRequestException("private failure text");
        var rows = History();
        var first = await new ContextCompressor(summarize: Fail).CompressAsync(rows, force: true,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(first.Changed);
        Assert.True(first.UsedFallback);
        Assert.DoesNotContain("private failure text", first.Summary!.Content);
        Assert.Contains("item", first.Summary.Content);
        var engine = new ContextCompressor(new CompactionPolicy { AbortOnSummaryFailure = true }, Fail);
        var unchanged = await engine.CompressAsync(rows, force: true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Same(rows, unchanged.Messages);
        Assert.False(unchanged.Changed);
    }

    [Fact]
    public async Task RefusalsAndInterruptedSummariesPreserveTheTranscriptDuringCooldown()
    {
        var rows = History();
        foreach (var response in new[]
        {
            "I’m sorry, but I can’t provide the requested summary.",
            "I am unable to create this checkpoint.",
            "As an AI, I cannot write the handoff.",
            null
        })
        {
            var calls = 0;
            var engine = new ContextCompressor(new CompactionPolicy(thresholdTokens: 900), (_, _) =>
            {
                calls++;
                return Task.FromResult(response ?? throw new InvalidDataException("Partial provider response."));
            });
            for (var i = 0; i < 2; i++)
            {
                var result = await engine.CompressAsync(rows, cancellationToken: TestContext.Current.CancellationToken);
                Assert.Same(rows, result.Messages);
                Assert.Null(result.Summary);
            }
            Assert.Equal(1, calls);
        }
    }

    [Fact]
    public async Task ARealSummaryCanDiscussARefusal()
    {
        var engine = new ContextCompressor(summarize: (_, _) => Task.FromResult(
            "I cannot see earlier history but here is a summary.\n## Goal\nContinue work."));
        var result = await engine.CompressAsync(History(), force: true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains("Continue work.", result.Summary!.Content);
    }

    [Fact]
    public async Task CancellationPreventsAutomaticPublication()
    {
        using var cts = new CancellationTokenSource();
        var engine = new ContextCompressor(new CompactionPolicy(thresholdTokens: 900),
            (_, _) => { cts.Cancel(); return Task.FromResult("too late"); });
        var publications = 0;
        engine.Compacted += _ => publications++;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.SelectAsync(History(), cts.Token));
        Assert.Equal(0, publications);
    }

    [Fact]
    public async Task LargePendingToolIsExcerptedOnlyForOverflow()
    {
        ChatMessage[] rows =
        [
            new("system", "fixed"), new("user", "current task"),
            new("assistant", "", [new("a", "read", "{}")]),
            new("tool", "start" + new string('x', 30_000) + "finish", ToolCallId: "a")
        ];
        var result = await new ContextCompressor(4096, 1024).SelectAsync(rows, TestContext.Current.CancellationToken);
        Assert.Equal(rows.Take(3), result.Take(3));
        Assert.StartsWith("start", result[^1].Content);
        Assert.EndsWith("finish", result[^1].Content);
        Assert.Contains("HERMES-CONTEXT-COMPRESSION", result[^1].Content);
        Assert.True(ContextCompressor.EstimateTokens(result) <= 3072);
        Assert.Equal(30_011, rows[^1].Content.Length);
    }

    [Fact]
    public void NormalizeIsIdempotentAndDoesNotMutateTheInput()
    {
        ChatMessage[] history =
        [
            new("user", "one", Attachments: [new("a", "image/png", "a")]),
            new("user", "two", Attachments: [new("b", "image/png", "b")]),
            new("assistant", "Checking"),
            new("assistant", "", [new("", "check", "{}")]),
            new("tool", "done", ToolCallId: ""),
            new("tool", "orphan", ToolCallId: "orphan")
        ];
        var request = ContextCompressor.Normalize(history);
        Assert.Equal(3, request.Count);
        Assert.Equal("one\n\ntwo", request[0].Content);
        Assert.Equal(new[] { "a", "b" }, request[0].Attachments!.Select(a => a.Name));
        Assert.Equal("Checking", request[1].Content);
        Assert.Equal(Assert.Single(request[1].ToolCalls!).Id, request[2].ToolCallId);
        Assert.Equal("done", request[2].Content);
        Assert.Equal(request, ContextCompressor.Normalize(request));
        Assert.Equal("", history[4].ToolCallId);
        Assert.Single(history[0].Attachments!);
    }

    [Fact]
    public async Task OverflowRetiresOldImagesAndKeepsTheEntireUnreadToolBatch()
    {
        var image = new ChatAttachment("shot.png", "image/png", "payload");
        var file = new ChatAttachment("keep.txt", "text/plain", "aGVsbG8=");
        ChatMessage[] rows =
        [
            new("user", "Compare images", Attachments: [image, file]),
            new("assistant", "", [new("1", "shot", "{}")]),
            new("tool", "old shot", ToolCallId: "1", Attachments: [image]),
            new("assistant", "Inspected."),
            new("user", "Compare these", Attachments: [image]),
            new("assistant", "", [new("2", "shot", "{}"), new("3", "shot", "{}")]),
            new("tool", "second", ToolCallId: "2", Attachments: [image]),
            new("tool", "third", ToolCallId: "3", Attachments: [image])
        ];
        var result = await new ContextCompressor(6000).SelectAsync(rows, TestContext.Current.CancellationToken);
        Assert.Same(file, Assert.Single(result[0].Attachments!));
        Assert.Null(result[2].Attachments);
        Assert.Contains("old shot", result[2].Content);
        Assert.Contains("omitted", result[2].Content);
        Assert.Equal(rows.TakeLast(4), result.TakeLast(4));
        Assert.Equal(2, rows[0].Attachments!.Count);
        Assert.Same(image, Assert.Single(rows[2].Attachments!));
        Assert.True(ContextCompressor.EstimateTokens(result) <= 6000);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(22)]
    public async Task ARepairedMissingToolResultBlocksPublishingASyntheticRange(int at)
    {
        var rows = History(width: 440).ToList();
        rows.Insert(at, new("assistant", "", [new("call", "inspect", "{}")]));
        var repaired = ContextCompressor.Resume(rows.Select((row, i) => row with { Sequence = i + 1 }).ToArray());
        var engine = new ContextCompressor(new CompactionPolicy(8192, thresholdTokens: 2000),
            (_, _) => Task.FromResult("Recovered."));
        var published = false;
        engine.Compacted += _ => published = true;
        var selected = await engine.SelectAsync(repaired, TestContext.Current.CancellationToken);
        Assert.Contains(selected, m => m.Content.Contains("Recovered."));
        Assert.False(published);
    }

    [Fact]
    public async Task IrreducibleRequestDoesNotSilentlyTruncateTheUser()
    {
        var engine = new ContextCompressor(4096, 1024, 800);
        ChatMessage[] rows = [new("system", "fixed"), new("user", new string('文', 2500))];
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => engine.SelectAsync(rows, TestContext.Current.CancellationToken));
        Assert.Contains(3072.ToString("N0"), error.Message);
        Assert.Equal(2_500, rows[1].Content.Length);
    }

    private static ChatMessage[] History(int width = 300)
    {
        List<ChatMessage> rows = [new("system", "policy", Sequence: 1)];
        for (var i = 0; i < 22; i++)
            rows.Add(new ChatMessage(i % 2 == 0 ? "user" : "assistant",
                $"item {i}: " + new string((char)('a' + i), width), Sequence: i + 2));
        rows.Add(new ChatMessage("user", "current request", Sequence: rows.Count + 1));
        return rows.ToArray();
    }
}
