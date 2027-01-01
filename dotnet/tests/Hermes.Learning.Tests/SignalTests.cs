using System.Text.Json;
using Hermes.Core;

namespace Hermes.Learning.Tests;

public sealed class SignalTests
{
    private static ChatMessage User(string text = "next") => new("user", text);
    private static ChatMessage Done() => new("assistant", "Done.");
    private static ChatMessage[] Call(string tool, object? arguments = null, string result = "ok", bool error = false) =>
    [
        new("assistant", "", [new("id", tool, JsonSerializer.Serialize(arguments ?? new { }))]),
        new("tool", result, ToolCallId: "id", ToolName: tool, IsError: error)
    ];

    private static IEnumerable<ChatMessage> Rounds(int count) =>
        Enumerable.Range(0, count).SelectMany(_ => Call("read_file"));

    private static ChatMessage[] Conversation(int count) =>
        Enumerable.Range(0, count).SelectMany(_ => new[] { User(), Done() }).ToArray();

    [Fact]
    public void DefaultsCountUserTurnsAndModelIterationsRatherThanIndividualCalls()
    {
        var before = ReviewSignals.Evaluate(Conversation(9));
        Assert.False(before.Due);
        var due = ReviewSignals.Evaluate(Conversation(10));
        Assert.True(due.MemoryReviewDue);
        Assert.False(due.SkillReviewDue);
        Assert.Equal(10, due.UserTurnsSinceMemoryReview);

        var tools = ReviewSignals.Evaluate([
            User(), new("assistant", "", [new("1", "read_file", "{}"), new("2", "search_files", "{}")]),
            new("tool", "one", ToolCallId: "1"), new("tool", "two", ToolCallId: "2"), Done()
        ]);
        Assert.Equal(1, tools.ToolIterationsSinceSkillReview);
        Assert.False(tools.SkillReviewDue);
    }

    [Fact]
    public void CallsResetTheirOwnCounterWithoutErasingTheOther()
    {
        var memory = ReviewSignals.Evaluate([.. Conversation(9), User(), .. Call("memory"), Done()]);
        Assert.False(memory.MemoryReviewDue);
        Assert.Equal(0, memory.UserTurnsSinceMemoryReview);
        Assert.Equal(1, memory.ToolIterationsSinceSkillReview);
        var skill = ReviewSignals.Evaluate([.. Conversation(9), User(), .. Rounds(10), .. Call("skill_manage"), Done()]);
        Assert.Equal(0, skill.ToolIterationsSinceSkillReview);
        Assert.True(skill.MemoryReviewDue);
        Assert.False(skill.SkillReviewDue);
    }

    [Fact]
    public void InterruptedTurnsKeepTheirCountsForTheNextCompletion()
    {
        ChatMessage[] interrupted = [User(), Done(), User(), .. Rounds(2), new("assistant", "partial", IsError: true)];
        var partial = ReviewSignals.Evaluate(interrupted, 2, 2);
        Assert.False(partial.Completed);
        Assert.False(partial.Due);
        var resumed = ReviewSignals.Evaluate([.. interrupted, User(), Done()], 2, 2);
        Assert.True(resumed.MemoryReviewDue);
        Assert.True(resumed.SkillReviewDue);
        Assert.Equal(3, resumed.UserTurnsSinceMemoryReview);
        Assert.Equal(2, resumed.ToolIterationsSinceSkillReview);
    }

    [Fact]
    public void ShortConversationsBringMemoryToEarlySkillReviews()
    {
        ChatMessage[] rows = [User(), .. Rounds(5), Done(), User("one more thing"), Done()];
        var signals = ReviewSignals.Evaluate(rows);
        Assert.True(signals.SkillReviewDue);
        Assert.True(signals.AskBeforeSkillReview);
        Assert.True(signals.MemoryJoinedSkillReview);
        Assert.True(signals.MemoryReviewDue);
        Assert.False(ReviewSignals.Evaluate(rows, memoryInterval: 0).MemoryReviewDue);
        Assert.False(ReviewSignals.Evaluate(rows, skillInterval: 0).SkillReviewDue);
        Assert.False(ReviewSignals.Evaluate([User(), .. Rounds(9), Done()]).Due);
        Assert.True(ReviewSignals.Evaluate([User(), .. Rounds(10), Done()]).SkillReviewDue);
    }

    [Fact]
    public void SyntheticGoalStepsAndSummariesNeverCountAsHumanFollowups()
    {
        var goal = ReviewSignals.Evaluate([User(), .. Rounds(5), Done(), User("[Thu 09:00] [Continuing toward your standing goal]"), Done()]);
        Assert.False(goal.SkillReviewDue);
        Assert.Equal(1, goal.UserTurnsSinceMemoryReview);
        var compacted = ReviewSignals.Evaluate([User("[CONTEXT COMPACTION — REFERENCE ONLY]\nPrior work"), User(), .. Rounds(10), Done()]);
        Assert.True(compacted.SkillReviewDue);
        Assert.False(compacted.MemoryReviewDue);
        Assert.Equal(1, compacted.UserTurnsSinceMemoryReview);
    }

    [Theory]
    [InlineData(9, false, false)]
    [InlineData(10, false, false)]
    [InlineData(39, false, false)]
    [InlineData(40, false, true)]
    [InlineData(9, true, false)]
    [InlineData(10, true, true)]
    public void LongConversationRequiresASignUntilFourIntervals(int iterations, bool redo, bool expected)
    {
        var first = Call("write_file", new { path = "old/notes.md" });
        var next = Call("write_file", new { path = redo ? "new/notes.md" : "new/draft.md" });
        var signals = ReviewSignals.Evaluate([.. Conversation(42), User(), .. first, Done(), User(),
            .. Rounds(iterations - 2), .. next, Done()], memoryInterval: 0);
        Assert.Equal(expected, signals.SkillReviewDue);
        Assert.False(signals.AskBeforeSkillReview);
        Assert.False(signals.MemoryJoinedSkillReview);
    }

    [Theory]
    [InlineData("patch", """{"path":"new/notes.md"}""")]
    [InlineData("apply_patch", """{"changes":[{"path":"new/notes.md"}]}""")]
    [InlineData("patch", """{"patch":"*** Begin Patch\n*** Update File: /w/notes.md\n*** End Patch"}""")]
    [InlineData("write_file", """{"path":"C:\\reports\\notes.md"}""")]
    [InlineData("terminal", """{"command":"sort drafts > notes.md"}""")]
    [InlineData("exec_command", """{"command":"echo 'hi' > /w/notes.md"}""")]
    [InlineData("execute_code", """{"code":"open('notes.md', 'w').write(value)"}""")]
    public void RedoDetectsNativeAndImportedCallsWithoutReadingUserLanguage(string action, string json)
    {
        var revised = Call(action, JsonSerializer.Deserialize<JsonElement>(json));
        var result = ReviewSignals.Evaluate([
            User(), .. Call("write_file", new { path = "/old/notes.md" }), Done(), User("再试一次"), .. revised, Done()
        ]);
        Assert.Contains("redo", result.Evidence);
        Assert.True(result.SkillReviewDue);
        Assert.False(result.AskBeforeSkillReview);
    }

    [Theory]
    [InlineData("cat notes.md 2>/dev/null; sed -n '1,9p' notes.md")]
    [InlineData("wc -w notes.md")]
    [InlineData("awk '$3 > 10' notes.md")]
    public void RepeatedReadsAreNotCorrections(string command)
    {
        var rows = Call("terminal", new { command });
        var signals = ReviewSignals.Evaluate([User(), .. rows, Done(), User(), .. rows, Done()]);
        Assert.Empty(signals.Evidence);
        Assert.False(signals.Due);
    }

    [Theory]
    [InlineData("terminal", """{"exit_code":2}""")]
    [InlineData("exec_command", """{"success":false}""")]
    [InlineData("apply_patch", "apply_patch status=failed")]
    [InlineData("patch", "[error] rejected")]
    [InlineData("read_file", """{"error":"unavailable"}""")]
    public void RepeatedFailureThenSuccessProducesRecoveryEvidence(string name, string result)
    {
        var failed = Call(name, result: result);
        var one = ReviewSignals.Evaluate([User(), .. failed, .. Call(name), Done()]);
        Assert.Empty(one.Evidence);
        var two = ReviewSignals.Evaluate([User(), .. failed, .. failed, .. Call(name), Done()]);
        Assert.Equal("recovery", Assert.Single(two.Evidence));
        Assert.True(two.SkillReviewDue);
    }

    [Fact]
    public void TroubleRequiresAWorkFailureAfterLoadingASkill()
    {
        var loaded = Call("mcp.hermes-tools.skill_view");
        var failed = Call("terminal", error: true);
        var managed = Call("memory", error: true);
        Assert.Empty(ReviewSignals.Evaluate([User(), .. failed, .. loaded, .. managed, Done()]).Evidence);
        var trouble = ReviewSignals.Evaluate([User(), .. loaded, .. failed, Done()]);
        Assert.Equal("skill_trouble", Assert.Single(trouble.Evidence));
        Assert.True(trouble.SkillReviewDue);
    }

    [Fact]
    public void EvidenceOnlyReflectsTheLatestHumanTurn()
    {
        var prior = Call("write_file", new { path = "draft.md" });
        var signals = ReviewSignals.Evaluate([User(), .. prior, Done(), User(), .. prior, Done(), User("thanks"), Done()]);
        Assert.Empty(signals.Evidence);
        Assert.False(signals.Due);
    }
}
