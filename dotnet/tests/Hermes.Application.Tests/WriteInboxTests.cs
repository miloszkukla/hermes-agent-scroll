using System.Text.Json;
using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private const string InboxNote = "Check CanaryLedger before packaging the release.";
    private const string InboxSkill = "canary-release";
    private const string InboxDescription = "Check CanaryLedger before packaging a release.";
    private const string InboxBody = "# Release\n\n## Procedure\nInspect CanaryLedger.\n\n## Verification\nCheck its status.";

    private static ToolCall InboxCall(string area, string note = InboxNote)
    {
        string id = Guid.NewGuid().ToString("N");
        return area == "memory"
            ? new(id, "memory", JsonSerializer.Serialize(new { action = "add", target = "memory", content = note }))
            : new(id, "skill_manage", JsonSerializer.Serialize(new
            {
                action = "create", name = InboxSkill,
                content = SkillCatalog.Template(InboxSkill, InboxDescription, InboxBody)
            }));
    }

    private static Task<bool> NoInboxApproval(ApprovalRequest request, CancellationToken token) =>
        throw new Xunit.Sdk.XunitException("An inbox proposal requested an immediate write approval.");

    private async Task<ChatMessage> AskForInboxWrite(string session, ToolCall call, ApprovalHandler? approve,
        bool unattended = false, bool workspaceOnly = false, string? workspace = null)
    {
        _provider.Respond = (messages, _) => Task.FromResult(messages[^1].Role == "tool"
            ? new ChatMessage("assistant", "Request handled.")
            : new ChatMessage("assistant", "", [call]));
        await _host.SendAsync(session, "Record the process.", new(Approve: approve), cancellationToken: Token,
            unattended: unattended, workspaceOnly: workspaceOnly, expectedWorkspace: workspace);
        return _host.Store.Messages(session).Last(m => m.Role == "tool");
    }

    private async Task<WriteReview> StageInboxWrite(string area, string? session = null, ToolCall? call = null)
    {
        if (!_host.GetWriteMode(area).Enabled) _host.SetWriteMode(_host.GetWriteMode(area), true);
        var receipt = await AskForInboxWrite(session ?? _host.CreateChat().Id, call ?? InboxCall(area), NoInboxApproval);
        Assert.False(receipt.IsError, receipt.Content);
        var result = JsonElement.Parse(receipt.Content);
        Assert.True(result.GetProperty("staged").GetBoolean());
        Assert.False(result.GetProperty("applied").GetBoolean());
        var item = Assert.Single(_host.PendingWrites(area));
        Assert.Equal("chat", item.Origin);
        Assert.Equal(WriteStatus.Pending, item.Status);
        Assert.Equal(area, item.Area);
        Assert.DoesNotContain(item.Id, receipt.Content);
        Assert.DoesNotContain("CanaryLedger", receipt.Content);
        Assert.DoesNotContain("CanaryLedger", JsonSerializer.Serialize(item));
        return _host.ReviewWrite(area, item.Id);
    }

    private void AssertInboxFilesAbsent()
    {
        Assert.Empty(_host.Library.Memory.Read("memory"));
        Assert.Empty(_host.Library.Memory.Read("user"));
        Assert.DoesNotContain(_host.Library.Skills.List(), skill => skill.Name == InboxSkill);
    }

    private async Task<string> NewInboxPrompt()
    {
        _provider.Respond = (_, _) => Task.FromResult(new ChatMessage("assistant", "Ready."));
        var chat = _host.CreateChat();
        await _host.SendAsync(chat.Id, "Show the release steps.", new(Approve: NoInboxApproval), cancellationToken: Token);
        var request = _provider.Requests.Last();
        Assert.Equal(["system", "user"], request.Messages.Select(m => m.Role));
        return request.Messages[0].Content;
    }

    [Theory]
    [InlineData("memory", "memory")]
    [InlineData("skills", "skill_manage")]
    public async Task WriteInboxLiveApprovalRemainsTheDefaultAndIsRequiredPerCall(string area, string tool)
    {
        Assert.False(_host.GetWriteMode(area).Enabled);
        string id = _host.CreateChat().Id;
        var prompts = new List<ApprovalRequest>();
        Task<bool> Answer(ApprovalRequest request, CancellationToken _)
        {
            prompts.Add(request);
            return Task.FromResult(prompts.Count == 2);
        }

        Assert.True((await AskForInboxWrite(id, InboxCall(area), Answer)).IsError);
        AssertInboxFilesAbsent();
        Assert.False((await AskForInboxWrite(id, InboxCall(area), Answer)).IsError);
        Assert.Equal([tool, tool], prompts.Select(p => p.ToolName));
        Assert.All(prompts, p => Assert.Contains("CanaryLedger", p.Details));
        Assert.Empty(_host.PendingWrites(area));
        if (area == "memory") Assert.Equal(InboxNote, Assert.Single(_host.Library.Memory.Read("memory")));
        else Assert.Contains(InboxBody, _host.Library.Skills.Read(InboxSkill));
    }

    [Theory]
    [InlineData("memory", "skills", "memories/MEMORY.md")]
    [InlineData("skills", "memory", "skills/canary-release/SKILL.md")]
    public async Task WriteInboxSessionUsesTheCurrentModeWithoutDecidingEarlierProposals(string area, string other, string relative)
    {
        string id = _host.CreateChat().Id;
        Assert.True((await AskForInboxWrite(id, InboxCall(area), (_, _) => Task.FromResult(false))).IsError);
        var review = await StageInboxWrite(area, id);
        Assert.True(review.CanApply);
        Assert.True(review.CanDiscard);
        Assert.Contains(relative, review.Content);
        Assert.Contains("CanaryLedger", review.Content);
        Assert.DoesNotContain(_profile.Home, review.Content);
        Assert.False(_host.GetWriteMode(other).Enabled);
        Assert.Throws<InvalidOperationException>(() => _host.ReviewWrite(other, review.Item.Id));
        AssertInboxFilesAbsent();

        _host.SetWriteMode(_host.GetWriteMode(area), false);
        int approvals = 0;
        var receipt = await AskForInboxWrite(id, InboxCall(area), (_, _) =>
        {
            approvals++;
            return Task.FromResult(false);
        });
        Assert.True(receipt.IsError);
        Assert.Equal(1, approvals);
        Assert.Equal(review.Item, Assert.Single(_host.PendingWrites(area)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.DecideWriteAsync(review, true, Token));
        AssertInboxFilesAbsent();

        var current = _host.ReviewWrite(area, review.Item.Id);
        Assert.True(current.CanApply);
        Assert.Equal(WriteStatus.Applied, await _host.DecideWriteAsync(current, true, Token));
        Assert.Empty(_host.PendingWrites(area));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.DecideWriteAsync(current, true, Token));
        if (area == "memory") Assert.Equal(InboxNote, Assert.Single(_host.Library.Memory.Read("memory")));
        else Assert.Contains(InboxBody, _host.Library.Skills.Read(InboxSkill));
    }

    [Fact]
    public async Task WriteInboxPendingAndRejectedContentStayOutOfFreshPromptsUntilExplicitApproval()
    {
        string id = _host.CreateChat().Id;
        var note = await StageInboxWrite("memory", id);
        var guide = await StageInboxWrite("skills", id);
        AssertInboxFilesAbsent();
        Assert.DoesNotContain("CanaryLedger", await NewInboxPrompt());
        Assert.DoesNotContain(InboxSkill, _provider.Requests.Last().Messages[0].Content);

        Assert.Equal(WriteStatus.Rejected, await _host.DecideWriteAsync(note, false, Token));
        Assert.Equal(WriteStatus.Applied, await _host.DecideWriteAsync(guide, true, Token));
        var after = await NewInboxPrompt();
        Assert.DoesNotContain(InboxNote, after);
        Assert.Contains(InboxSkill, after);
        Assert.Contains(InboxDescription, after);
        Assert.Empty(_host.Library.Memory.Read("memory"));

        var next = await StageInboxWrite("memory", id);
        Assert.Equal(WriteStatus.Applied, await _host.DecideWriteAsync(next, true, Token));
        Assert.Contains(InboxNote, await NewInboxPrompt());
    }
}
