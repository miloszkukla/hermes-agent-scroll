using System.Text.Json;
using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private static ChatMessage InboxSuggestions(bool lesson) =>
        new("assistant", JsonSerializer.Serialize(new
        {
            suggestions = new object[]
            {
                new { target = "memory", content = InboxNote },
                lesson
                    ? new { target = "skill_update", name = "guide-1", content = "Check CanaryLedger for the required release manifest." }
                    : new { target = "skill", name = InboxSkill, description = InboxDescription, content = InboxBody }
            }
        }));

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task WriteInboxExplicitLearningSeparatesImmediateDeclinesFromStagedSuggestions(bool memory, bool skills)
    {
        if (memory) _host.SetWriteMode(_host.GetWriteMode("memory"), true);
        if (skills) _host.SetWriteMode(_host.GetWriteMode("skills"), true);
        string id = _host.CreateChat().Id;
        var rows = _host.Store.AppendBatch(id, [new("user", "Check the release."), new("assistant", "Verified.")]);
        var prompts = new List<string>();
        var usage = new List<TokenUsage>();
        _provider.Respond = (_, _) => Task.FromResult(InboxSuggestions(false));
        var result = await _host.LearnAsync(id, new(Approve: (request, _) =>
        {
            prompts.Add(request.ToolName);
            return Task.FromResult(false);
        }, Usage: usage.Add), "Release checks", Token);
        int staged = (memory ? 1 : 0) + (skills ? 1 : 0);
        Assert.Equal(2, result.Suggested);
        Assert.Equal(staged, result.Staged);
        Assert.Equal(2 - staged, result.Declined);
        Assert.Equal(0, result.Applied);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(2 - staged, prompts.Count);
        Assert.Equal(!memory, prompts.Contains("memory"));
        Assert.Equal(!skills, prompts.Contains("skill_manage"));
        Assert.DoesNotContain("CanaryLedger", result.Message);
        if (staged > 0) Assert.Contains($"Staged {staged}", result.Message);
        var request = Assert.Single(_provider.Requests);
        Assert.Empty(request.Tools);
        Assert.Contains("Release checks", request.Messages[1].Content);
        Assert.Equal(new TokenUsage(15, 5), Assert.Single(usage));
        Assert.Equal(15, _host.Store.Get(id)!.InputTokens);
        Assert.Equal((rows[^1].Sequence, rows[^1].Sequence), _host.Store.ReviewProgress(id));
        Assert.Equal(rows, _host.Store.Messages(id));
        AssertInboxFilesAbsent();

        foreach (var (area, enabled) in new[] { ("memory", memory), ("skills", skills) })
        {
            var pending = _host.PendingWrites(area);
            if (!enabled) Assert.Empty(pending);
            else
            {
                var item = Assert.Single(pending);
                Assert.Equal("learn", item.Origin);
                Assert.Equal(WriteStatus.Pending, item.Status);
                Assert.Contains("CanaryLedger", _host.ReviewWrite(area, item.Id).Content);
            }
        }
        Assert.DoesNotContain("CanaryLedger", await NewInboxPrompt());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WriteInboxAutomaticLearningStillRequiresApprovalBeforeSendingEvidence(bool allow)
    {
        const string guide = "verify-candidate";
        const string lesson = "Check CanaryLedger for the required release manifest.";
        var original = SkillCatalog.Template(guide, "Check a release.", "Check for the manifest.");
        await _host.Library.Skills.SaveAsync(guide, original, cancellationToken: Token);
        _host.Configure(_host.Settings with { AutoReview = true });
        foreach (var area in new[] { "memory", "skills" }) _host.SetWriteMode(_host.GetWriteMode(area), true);
        var id = _host.CreateChat(workspace: _workspace).Id;
        var prompts = new List<ApprovalRequest>();
        var notices = new List<string>();
        int turn = 0;
        _provider.Respond = (_, _) => Task.FromResult(++turn switch
        {
            1 => new ChatMessage("assistant", "", [new("guide", "skill_view", """{"name":"verify-candidate"}""")]),
            2 => new ChatMessage("assistant", "", [new("check", "read_file", """{"path":"missing-private.md"}""")]),
            3 => new ChatMessage("assistant", "No release manifest was found."),
            _ => InboxSuggestions(true)
        });
        await _host.SendAsync(id, "Verify this release.", new(Approve: (p, _) =>
        {
            prompts.Add(p);
            return Task.FromResult(allow);
        }, Warning: notices.Add), cancellationToken: Token);
        var prompt = Assert.Single(prompts);
        Assert.Equal("learning_review", prompt.ToolName);
        Assert.DoesNotContain("missing-private.md", prompt.Details);
        Assert.DoesNotContain("CanaryLedger", prompt.Details);
        var rows = _host.Store.Messages(id);
        Assert.Equal((0L, rows[^1].Sequence), _host.Store.ReviewProgress(id));
        Assert.Equal(allow ? 4 : 3, _provider.Requests.Count);
        Assert.DoesNotContain(rows, row => row.Content.Contains("CanaryLedger", StringComparison.Ordinal));
        Assert.DoesNotContain(notices, text => text.Contains("CanaryLedger", StringComparison.Ordinal));
        Assert.Empty(_host.Library.Memory.Read("memory"));
        Assert.Equal(original, _host.Library.Skills.Read(guide));
        if (!allow)
        {
            Assert.Empty(_host.PendingWrites("memory"));
            Assert.Empty(_host.PendingWrites("skills"));
            return;
        }

        Assert.Empty(_provider.Requests.Last().Tools);
        Assert.Contains(notices, notice => notice.Contains("Staged 2", StringComparison.Ordinal));
        var note = Assert.Single(_host.PendingWrites("memory"));
        var skill = Assert.Single(_host.PendingWrites("skills"));
        Assert.Equal("review", note.Origin);
        Assert.Equal("review", skill.Origin);
        var review = _host.ReviewWrite("skills", skill.Id);
        Assert.Contains(lesson, review.Content);
        Assert.Contains("Append lesson", review.Content);
        Assert.DoesNotContain("CanaryLedger", await NewInboxPrompt());
        Assert.Equal(WriteStatus.Rejected, await _host.DecideWriteAsync(_host.ReviewWrite("memory", note.Id), false, Token));
        Assert.Equal(WriteStatus.Applied, await _host.DecideWriteAsync(review, true, Token));
        Assert.EndsWith(lesson + "\n", _host.Library.Skills.Read(guide));
        Assert.Empty(_host.Library.Memory.Read("memory"));
    }

    [Fact]
    public async Task WriteInboxLearningIgnoresPendingChatToolsAndStagesPreferencesOnlyInUserNotes()
    {
        string id = _host.CreateChat().Id;
        var note = await StageInboxWrite("memory", id);
        var guide = await StageInboxWrite("skills", id);
        const string preference = "The user prefers a short summary of stable builds.";
        _provider.Respond = (_, _) => Task.FromResult(new ChatMessage("assistant",
            JsonSerializer.Serialize(new { suggestions = new[] { new { target = "user", content = preference } } })));
        var result = await _host.LearnAsync(id, new(Approve: NoInboxApproval), token: Token);
        Assert.Equal(1, result.Staged);
        Assert.Equal(0, result.Applied + result.Skipped + result.Declined);
        var input = _provider.Requests.Last();
        Assert.Empty(input.Tools);
        Assert.All(input.Messages, row =>
        {
            Assert.Null(row.ToolCalls);
            Assert.DoesNotContain("CanaryLedger", row.Content);
            Assert.DoesNotContain(InboxSkill, row.Content);
            Assert.DoesNotContain("Staged for private review", row.Content);
        });
        var item = Assert.Single(_host.PendingWrites("memory"), item => item.Origin == "learn");
        var review = _host.ReviewWrite("memory", item.Id);
        Assert.Contains("memories/USER.md", review.Content);
        Assert.Contains(preference, review.Content);
        AssertInboxFilesAbsent();

        Assert.Equal(WriteStatus.Applied, await _host.DecideWriteAsync(review, true, Token));
        Assert.Equal(preference, Assert.Single(_host.Library.Memory.Read("user")));
        Assert.Empty(_host.Library.Memory.Read("memory"));
        Assert.Equal(note.Item, Assert.Single(_host.PendingWrites("memory")));
        Assert.Equal(guide.Item, Assert.Single(_host.PendingWrites("skills")));
    }

    [Fact]
    public async Task WriteInboxLearningChecksForChangedCredentialsAfterTheModelReplies()
    {
        string id = _host.CreateChat().Id;
        _host.Store.AppendBatch(id, [new("user", "Check the release."), new("assistant", "Verified.")]);
        foreach (var area in new[] { "memory", "skills" }) _host.SetWriteMode(_host.GetWriteMode(area), true);
        string variable = "HERMES_INBOX_FIXTURE_" + Guid.NewGuid().ToString("N");
        using var second = new AgentHost(_profile, _ => _provider);
        try
        {
            Environment.SetEnvironmentVariable(variable, "CanaryLedger");
            _provider.Respond = (_, _) =>
            {
                second.Configure(second.Settings with { KeyVariable = variable });
                return Task.FromResult(InboxSuggestions(false));
            };
            var result = await _host.LearnAsync(id, new(Approve: NoInboxApproval), token: Token);
            Assert.Equal(2, result.Suggested);
            Assert.Equal(2, result.Skipped);
            Assert.Equal(0, result.Applied + result.Staged + result.Declined);
            Assert.DoesNotContain("CanaryLedger", result.Message);
            Assert.Empty(_host.PendingWrites("memory"));
            Assert.Empty(_host.PendingWrites("skills"));
            AssertInboxFilesAbsent();
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    [Theory]
    [InlineData(AccessMode.ReadOnly, Toolset.None, true)]
    [InlineData(AccessMode.Chat, Toolset.None, true)]
    [InlineData(AccessMode.Ask, Toolset.Memory, true)]
    [InlineData(AccessMode.Ask, Toolset.Skills, true)]
    [InlineData(AccessMode.Ask, Toolset.None, false)]
    public async Task WriteInboxCannotAuthorizeAnOtherwiseDisabledLearningRequest(AccessMode access,
        Toolset disabled, bool operatorPresent)
    {
        _host.Configure(_host.Settings with { Access = access, DisabledToolsets = disabled, AutoReview = true });
        foreach (var area in new[] { "memory", "skills" }) _host.SetWriteMode(_host.GetWriteMode(area), true);
        string id = _host.CreateChat().Id;
        for (int i = 0; i < 9; i++)
            _host.Store.AppendBatch(id, [new("user", "Earlier task."), new("assistant", "Checked.")]);
        int approvals = 0;
        var callbacks = new TurnCallbacks(Approve: operatorPresent ? (_, _) => Task.FromResult(++approvals > 0) : null);
        await _host.SendAsync(id, "Tenth turn.", callbacks, cancellationToken: Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.LearnAsync(id, callbacks, token: Token));
        Assert.Equal(0, approvals);
        Assert.Single(_provider.Requests);
        Assert.Equal((0L, 0L), _host.Store.ReviewProgress(id));
        Assert.Empty(_host.PendingWrites("memory"));
        Assert.Empty(_host.PendingWrites("skills"));
        AssertInboxFilesAbsent();
    }
}
