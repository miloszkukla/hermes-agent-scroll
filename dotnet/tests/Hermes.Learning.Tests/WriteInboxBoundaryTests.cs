using Hermes.Core;

namespace Hermes.Learning.Tests;

public sealed partial class LearningReviewerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WriteInboxArgumentsAndReceiptsNeverBecomeLearningExcerpts(bool force)
    {
        ChatMessage[] history =
        [
            new("user", "Please record the convention."),
            new("assistant", "private-draft-preface",
                [new("m", "memory", """{"action":"add","target":"memory","content":"private-note-draft"}"""),
                 new("s", "skill_manage", """{"action":"create","name":"private-guide-draft","content":"private-body"}""")]),
            new("tool", """{"success":true,"staged":true,"applied":false,"note":"private-memory-receipt"}""",
                ToolCallId: "m", ToolName: "memory"),
            new("tool", """{"success":true,"staged":true,"applied":false,"note":"private-guide-receipt"}""",
                ToolCallId: "s", ToolName: "skill_manage"),
            new("assistant", "Two proposals await review."),
            new("user", "Summarize what shipped."),
            new("assistant", "The release shipped on Friday.")
        ];
        var result = await Reviewer(1, 1).ReviewAsync("a", history, _provider, Approve, force: force,
            cancellationToken: TestToken);

        var input = Assert.Single(_provider.Inputs);
        Assert.Empty(_provider.Tools);
        Assert.Equal(0, result.Suggested + result.Applied + result.Staged);
        Assert.Contains("The release shipped on Friday.", input.Last().Content);
        Assert.All(input, row =>
        {
            Assert.Null(row.ToolCalls);
            Assert.Null(row.ToolCallId);
            Assert.DoesNotContain("private-", row.Content);
        });
        if (force) Assert.Empty(_prompts);
        else
        {
            var preflight = Assert.Single(_prompts);
            Assert.Equal("learning_review", preflight.ToolName);
            Assert.DoesNotContain("private-", preflight.Details);
        }
        Assert.Empty(_home.EnumerateFileSystemInfos());
    }

    [Theory]
    [InlineData("""{"suggestions":[],"staged":2}""")]
    [InlineData("""{"suggestions":[{"target":"memory","content":"Private item","staged":true}]}""")]
    [InlineData("""{"suggestions":[{"target":"user","content":"Private item","approved":true}]}""")]
    [InlineData("""{"suggestions":[{"target":"memory","content":"Private item","origin":"chat"}]}""")]
    public async Task WriteInboxCannotBeClaimedOrCountedByTheModel(string reply)
    {
        _provider.Reply = new("assistant", reply);
        var result = await Reviewer().ReviewAsync("a", History, _provider, Approve, force: true, cancellationToken: TestToken);
        Assert.Equal(0, result.Suggested + result.Applied + result.Staged);
        Assert.Contains("could not finish", result.Message);
        Assert.DoesNotContain("Private item", result.Message);
        Assert.Empty(_prompts);
        Assert.Empty(_home.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task WriteInboxIsAbsentForStandaloneReviewAndDeclinesStayFinal()
    {
        _provider.Reply = Suggestions(Fact, Guide);
        var result = await Reviewer().ReviewAsync("a", History, _provider, (request, _) =>
        {
            _prompts.Add(request);
            return Task.FromResult(false);
        }, force: true, cancellationToken: TestToken);
        Assert.Equal(2, result.Suggested);
        Assert.Equal(2, result.Declined);
        Assert.Equal(0, result.Applied + result.Staged + result.Skipped);
        Assert.Equal(["memory", "skill_manage"], _prompts.Select(p => p.ToolName));
        Assert.Empty(_home.EnumerateFileSystemInfos());
    }
}
