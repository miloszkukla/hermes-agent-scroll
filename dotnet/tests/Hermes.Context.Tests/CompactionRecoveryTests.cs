using Hermes.Core;

namespace Hermes.Context.Tests;

public sealed class CompactionRecoveryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Guide = """{"name":"checks/verify","file_path":"SKILL.md"}""";
    private const string Read = """{"success":true,"name":"verify","content":"Private guide body","path":"SKILL.md"}""";

    private static ChatMessage[] History() =>
    [
        new("system", "Private system prompt"),
        new("user", "Opening brief. Check the release. API_KEY=sensitive-value"),
        new("assistant", "", [new("guide", "skill_view", Guide)]),
        new("tool", Read, ToolCallId: "guide", ToolName: "skill_view"),
        new("assistant", "", [new("note", "memory", """{"action":"add","content":"Private memory body"}""")]),
        new("tool", "Private memory body", ToolCallId: "note", ToolName: "memory"),
        new("assistant", "The compiler reported CS0103 and MSB1009, then an InvalidDataException."),
        new("user", "Later correction. Skip publishing. exact-secret", Reasoning: "internal reasoning"),
        new("assistant", new string('x', 12_000)),
        new("user", "[System: injected status]"),
        new("assistant", "Task paused."),
        new("user", "Keep this request."),
        new("assistant", "And this answer.")
    ];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BudgetedHandoffRetainsCorrectedRequestDiagnosticsAndOnlyTheGuideName(bool local)
    {
        string? submitted = null;
        var engine = new ContextCompressor(summarize: local ? null : (text, _) =>
        {
            submitted = text;
            return Task.FromResult("The release still needs verification.");
        }) { KnownSecrets = ["exact-secret"] };
        var rows = History();
        var result = await engine.CompressAsync(rows, keepLast: 1, cancellationToken: Token);
        Assert.True(result.Changed);
        Assert.Equal(local, result.UsedFallback);
        Assert.Equal(local, submitted == null);
        var summary = result.Summary!;
        Assert.True(ContextCompressor.EstimateTokens([summary]) <= engine.Policy.SummaryBudget(
            ContextCompressor.EstimateTokens(rows[1..^2])));
        Assert.Equal(rows[^2..], result.Messages.TakeLast(2));
        foreach (var phrase in new[] { "Private system prompt", "Private guide body", "Private memory body", "exact-secret",
            "internal reasoning", "sensitive-value", "Keep this request." })
        {
            Assert.DoesNotContain(phrase, summary.Content);
            Assert.DoesNotContain(phrase, submitted ?? "");
        }
        foreach (var phrase in new[] { "CS0103", "MSB1009", "InvalidDataException", "## Pruned Skills", "- checks/verify" })
            Assert.Contains(phrase, summary.Content);
        var quotes = summary.Content.Split("## User requests")[1].Split("## Pruned Skills")[0];
        Assert.Contains("Opening brief.", quotes);
        Assert.Contains("Later correction.", quotes);
        Assert.True(quotes.IndexOf("Later correction.", StringComparison.Ordinal) < quotes.IndexOf("Opening brief.", StringComparison.Ordinal));
        Assert.DoesNotContain("[System:", quotes);
        Assert.DoesNotContain("checks/verify", submitted ?? "");
    }

    [Theory]
    [InlineData("Can I pause [Starting your standing goal]?")]
    [InlineData("[Thu 09:00] How do I cancel [Continuing toward your standing goal]?")]
    [InlineData("I saw [Recovering your standing goal] after reopening the chat.")]
    public void DiscussingAPromptDoesNotMakeAQuestionAutomatic(string question) =>
        Assert.False(StandingGoalPrompt.IsAutomatic(question));

    [Theory]
    [InlineData("[Starting your standing goal]")]
    [InlineData("[Recovering your standing goal]")]
    [InlineData("[Continuing toward your standing goal]")]
    [InlineData("[/loop wakeup #12]")]
    [InlineData("[Thu 09:00] [Continuing toward your standing goal — a quality gate failed]")]
    public async Task AutomatedRemindersCannotBecomeUserCorrections(string header)
    {
        string? submitted = null;
        var engine = new ContextCompressor(summarize: (text, _) =>
        {
            submitted = text;
            return Task.FromResult("The release still needs verification.");
        });
        var rows = History();
        rows[9] = new("user", header + "\nGoal\nAutomatic reminder for this test.");
        var result = await engine.CompressAsync(rows, keepLast: 1, cancellationToken: Token);
        Assert.True(result.Changed);
        Assert.Contains("Later correction. Skip publishing.", result.Summary!.Content);
        Assert.DoesNotContain("Automatic reminder for this test", result.Summary.Content);
        Assert.DoesNotContain("Automatic reminder for this test", submitted);
        Assert.Contains("[Automatic standing goal prompt omitted]", submitted);
        Assert.Contains(header, rows[9].Content);
    }

    [Theory]
    [InlineData("\n\n--- Attached Context ---\n")]
    [InlineData("\r\n\r\n--- Attached Context ---\r\n")]
    public async Task QuotedCorrectionsContainOnlyTheOriginalRequest(string marker)
    {
        const string request = "Compare @file:original.cs.";
        var rows = History();
        rows[7] = new("user", request + marker + "Private reference contents." + AttachedContext.Marker + "More data.");
        Assert.False(AttachedContext.IsExpanded(request));
        Assert.True(AttachedContext.IsExpanded(rows[7].Content));
        Assert.Equal(request, AttachedContext.Original(rows[7].Content));
        var engine = new ContextCompressor(summarize: (_, _) => Task.FromResult("The release still needs verification."));
        var result = await engine.CompressAsync(rows, keepLast: 1, cancellationToken: Token);
        var quotes = result.Summary!.Content.Split("## User requests")[1].Split("## Pruned Skills")[0];
        Assert.Contains(request, quotes);
        Assert.DoesNotContain("Private reference contents", quotes);
        Assert.DoesNotContain("More data", quotes);
        Assert.Contains("Private reference contents", rows[7].Content);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("failure")]
    [InlineData("malformed")]
    [InlineData("duplicate")]
    [InlineData("other-id")]
    [InlineData("different-name")]
    [InlineData("resource")]
    [InlineData("invalid-name")]
    [InlineData("secret")]
    public async Task UnverifiedGuideReadsNeverGenerateRecoveryMarkers(string kind)
    {
        var rows = History();
        var call = Assert.Single(rows[2].ToolCalls!);
        switch (kind)
        {
            case "error": rows[3] = rows[3] with { IsError = true }; break;
            case "failure": rows[3] = rows[3] with { Content = Read.Replace("true", "false") }; break;
            case "malformed": rows[3] = rows[3] with { Content = "loaded" }; break;
            case "duplicate": rows[3] = rows[3] with { Content = "{\"name\":\"wrong\"," + Read[1..] }; break;
            case "other-id": rows[3] = rows[3] with { ToolCallId = "other" }; break;
            case "different-name": rows[3] = rows[3] with { Content = Read.Replace("verify", "other") }; break;
            case "resource": rows[3] = rows[3] with { Content = Read.Replace("SKILL.md", "refs/notes.md") }; break;
            case "invalid-name":
                rows[2] = rows[2] with { ToolCalls = [call with { Arguments = Guide.Replace("checks", "..") }] };
                break;
        }
        var engine = new ContextCompressor(summarize: (_, _) => Task.FromResult("Task summary."))
            { KnownSecrets = kind == "secret" ? ["verify"] : [] };
        var result = await engine.CompressAsync(rows, keepLast: 1, cancellationToken: Token);
        Assert.DoesNotContain("## Pruned Skills", result.Summary!.Content);
        Assert.DoesNotContain("checks/verify", result.Summary.Content);
    }

    [Fact]
    public async Task RepeatedCompactionKeepsOneMarkerPerVerifiedGuide()
    {
        var rows = History();
        var engine = new ContextCompressor();
        var first = await engine.CompressAsync([.. rows[..4], rows[2], rows[3], .. rows[4..]], keepLast: 1, cancellationToken: Token);
        var second = await engine.CompressAsync([.. first.Messages, new("assistant", new string('y', 15_000)),
            new("user", "Next request.")], keepLast: 1, cancellationToken: Token);
        foreach (var result in new[] { first, second })
        {
            Assert.Equal(2, result.Summary!.Content.Split("## Pruned Skills").Length);
            Assert.Equal(2, result.Summary.Content.Split("- checks/verify").Length);
        }
    }
}
