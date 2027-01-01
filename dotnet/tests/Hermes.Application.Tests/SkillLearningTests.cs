using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task SkillLearningRespectsReviewAndWriteDecisionsInAnActualToolTurn(bool automatic, bool review, bool write)
    {
        const string name = "private-verification";
        const string lesson = "Check that the manifest exists before reading it.";
        var original = SkillCatalog.Template(name, "Check a release.", "Private guide instructions.");
        await _host.Library.Skills.SaveAsync(name, original, cancellationToken: Token);
        _host.Configure(_host.Settings with { AutoReview = automatic });
        var chat = _host.CreateChat(workspace: _workspace);
        var prompts = new List<ApprovalRequest>();
        var callbacks = new TurnCallbacks(Approve: (request, _) =>
        {
            prompts.Add(request);
            return Task.FromResult(request.ToolName == "learning_review" ? review : write);
        });
        int turn = 0;
        _provider.Respond = (_, _) => Task.FromResult(++turn switch
        {
            1 => new ChatMessage("assistant", "", [new("guide", "skill_view", """{"name":"private-verification"}""")]),
            2 => new ChatMessage("assistant", "", [new("check", "read_file", """{"path":"missing-private.md"}""")]),
            3 => new ChatMessage("assistant", "The requested manifest was missing. Check for it first."),
            _ => new ChatMessage("assistant",
                """{"suggestions":[{"target":"skill_update","name":"guide-1","content":"Check that the manifest exists before reading it."}]}""")
        });

        await _host.SendAsync(chat.Id, "Verify this release.", callbacks, cancellationToken: Token);
        if (!automatic)
        {
            Assert.Empty(prompts);
            var outcome = await _host.LearnAsync(chat.Id, callbacks, token: Token);
            Assert.Equal(write ? 1 : 0, outcome.Applied);
            Assert.Equal(write ? 0 : 1, outcome.Declined);
        }

        var rows = _host.Store.Messages(chat.Id);
        Assert.Contains(rows, row => row is { ToolName: "skill_view", Role: "tool", IsError: false });
        Assert.Contains(rows, row => row is { ToolName: "read_file", Role: "tool", IsError: true });
        Assert.Equal((automatic ? 0L : rows[^1].Sequence, rows[^1].Sequence), _host.Store.ReviewProgress(chat.Id));
        Assert.Equal(review ? 4 : 3, _provider.Requests.Count);
        if (automatic) Assert.Equal("learning_review", prompts[0].ToolName);
        if (review)
        {
            var change = Assert.Single(prompts, prompt => prompt.ToolName == "skill_manage");
            Assert.Contains("+" + lesson, change.Details);
            var sent = _provider.Requests.Last();
            Assert.Empty(sent.Tools);
            Assert.Contains("skill_update", sent.Messages[0].Content);
            Assert.DoesNotContain(sent.Messages, m => m.Content.Contains("Private guide instructions.") ||
                m.Content.Contains("missing-private.md") || m.Content.Contains(name));
        }
        else Assert.Single(prompts);
        var saved = _host.Library.Skills.Read(name);
        if (review && write) Assert.EndsWith(lesson + "\n", saved);
        else Assert.Equal(original, saved);
        Assert.DoesNotContain(rows, row => row.Content.Contains(lesson));
    }

    [Theory]
    [InlineData(AccessMode.Chat, Toolset.None, true)]
    [InlineData(AccessMode.ReadOnly, Toolset.None, true)]
    [InlineData(AccessMode.Ask, Toolset.Memory, true)]
    [InlineData(AccessMode.Ask, Toolset.Skills, true)]
    [InlineData(AccessMode.Ask, Toolset.None, false)]
    public async Task SkillLearningRequiresInteractiveAskModeAndBothToolsets(AccessMode access, Toolset disabled, bool approver)
    {
        _host.Configure(_host.Settings with { Access = access, DisabledToolsets = disabled });
        var chat = _host.CreateChat();
        _host.Store.AppendBatch(chat.Id, [new("user", "Review."), new("assistant", "Finished.")]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.LearnAsync(chat.Id,
            new(Approve: approver ? Allow : null), token: Token));
        Assert.Empty(_routes);
        Assert.Empty(_provider.Requests);
        Assert.Equal((0L, 0L), _host.Store.ReviewProgress(chat.Id));
    }

    [Fact]
    public async Task SkillLearningRequiresAPrivateBranchOfASharedApiChat()
    {
        var chat = _host.Store.Create("Shared chat", apiManaged: true);
        _host.Store.AppendBatch(chat.Id, [new("user", "Review this task."), new("assistant", "The checks passed.")]);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.LearnAsync(chat.Id, new(Approve: Allow), token: Token));
        Assert.Contains("Branch", failure.Message);
        Assert.Empty(_routes);
        Assert.Empty(_provider.Requests);
        Assert.Empty(_host.Library.Memory.Read("memory"));

        var branch = _host.Store.Branch(chat.Id);
        _host.ChooseChatModel(_host.ReviewProvider(branch.Id), "local", confirmProvider: true);
        _provider.Respond = (_, _) => Task.FromResult(new ChatMessage("assistant",
            """{"suggestions":[{"target":"memory","content":"Verify in a clean checkout."}]}"""));
        var result = await _host.LearnAsync(branch.Id, new(Approve: Allow), token: Token);
        Assert.Equal(1, result.Applied);
        Assert.Single(_provider.Requests);
        Assert.Equal("Verify in a clean checkout.", Assert.Single(_host.Library.Memory.Read("memory")));
        Assert.Equal((0L, 0L), _host.Store.ReviewProgress(chat.Id));
        Assert.True(_host.Store.ReviewProgress(branch.Id).Memory > 0);
    }
}
