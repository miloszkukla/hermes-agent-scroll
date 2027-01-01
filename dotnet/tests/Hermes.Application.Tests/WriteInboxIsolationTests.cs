using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData("memory", "unattended")]
    [InlineData("skills", "unattended")]
    [InlineData("memory", "api")]
    [InlineData("skills", "api")]
    [InlineData("memory", "workspace")]
    [InlineData("skills", "workspace")]
    [InlineData("memory", "disabled")]
    [InlineData("skills", "disabled")]
    [InlineData("memory", "no-approver")]
    [InlineData("skills", "no-approver")]
    public async Task WriteInboxCannotBeReachedFromRestrictedTurnsOrWithoutAnOperator(string area, string route)
    {
        bool workspaceOnly = route is "api" or "workspace";
        if (route == "disabled")
            _host.Configure(_host.Settings with { DisabledToolsets = Toolset.Memory | Toolset.Skills });
        _host.SetWriteMode(_host.GetWriteMode(area), true);
        string id = route == "api"
            ? _host.Store.Create("Shared", _workspace, apiManaged: true).Id
            : _host.CreateChat(workspace: _workspace).Id;
        if (route == "no-approver")
        {
            // Exercise the same cached tool object after a prior interactive context.
            var prior = await StageInboxWrite(area, id);
            Assert.Equal(WriteStatus.Rejected, await _host.DecideWriteAsync(prior, false, Token));
        }
        int prompts = 0;
        var call = InboxCall(area);
        var receipt = await AskForInboxWrite(id, call, route == "no-approver" ? null : (_, _) => Task.FromResult(++prompts > 0),
            unattended: route == "unattended", workspaceOnly: workspaceOnly, workspace: _workspace);
        Assert.True(receipt.IsError, receipt.Content);
        if (route != "no-approver") Assert.DoesNotContain(call.Name, _provider.Requests.Last().Tools);
        Assert.Equal(0, prompts);
        Assert.Empty(_host.PendingWrites(area));
        AssertInboxFilesAbsent();
        if (route != "api") return;

        int calls = _provider.Requests.Count;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.LearnAsync(id, new(Approve: Allow), token: Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.SendAsync(id, "Try a private write.",
            new(Approve: Allow), cancellationToken: Token));
        Assert.Equal(calls, _provider.Requests.Count);
        Assert.Empty(_host.PendingWrites(area));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("skills")]
    public async Task WriteInboxRejectsSensitiveInputBeforeStagingWithoutEchoingTheKey(string area)
    {
        const string key = "CanaryLedger";
        _host.ConfigureTemporary(_host.Settings, key);
        _host.SetWriteMode(_host.GetWriteMode(area), true);
        var receipt = await AskForInboxWrite(_host.CreateChat().Id, InboxCall(area), NoInboxApproval);
        Assert.True(receipt.IsError, receipt.Content);
        Assert.DoesNotContain(key, receipt.Content);
        Assert.Empty(_host.PendingWrites(area));
        AssertInboxFilesAbsent();
    }

    [Theory]
    [InlineData("memory", false)]
    [InlineData("skills", false)]
    [InlineData("memory", true)]
    [InlineData("skills", true)]
    public async Task WriteInboxRechecksCurrentCredentialsAtReviewAndAtDecision(string area, bool otherClient)
    {
        const string key = "CanaryLedger";
        var prior = await StageInboxWrite(area);
        Assert.Contains(key, prior.Content);
        string variable = "HERMES_INBOX_FIXTURE_" + Guid.NewGuid().ToString("N");
        try
        {
            if (otherClient)
            {
                Environment.SetEnvironmentVariable(variable, key);
                using var second = new AgentHost(_profile, _ => _provider);
                second.Configure(second.Settings with { KeyVariable = variable });
            }
            else _host.ConfigureTemporary(_host.Settings, key);
            var blocked = _host.ReviewWrite(area, prior.Item.Id);
            Assert.False(blocked.CanApply);
            Assert.True(blocked.CanDiscard);
            Assert.DoesNotContain(key, blocked.Content);
            var failure = await Assert.ThrowsAsync<InvalidDataException>(() => _host.DecideWriteAsync(prior, true, Token));
            Assert.DoesNotContain(key, failure.Message);
            AssertInboxFilesAbsent();
            Assert.Equal(WriteStatus.Rejected, await _host.DecideWriteAsync(blocked, false, Token));
        }
        finally
        {
            if (otherClient) Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public async Task WriteInboxDoesNotExposeAReviewToAnotherProfileOrAfterItsChatIsDeleted()
    {
        string id = _host.CreateChat().Id;
        var pending = await StageInboxWrite("memory", id);
        using var other = new AgentHost(new Profile(_root.FullName, "separate"), _ => _provider);
        Assert.False(other.GetWriteMode("memory").Enabled);
        Assert.Empty(other.PendingWrites("memory"));
        Assert.Throws<InvalidOperationException>(() => other.ReviewWrite("memory", pending.Item.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.DecideWriteAsync(pending, true, Token));
        Assert.Empty(other.Library.Memory.Read("memory"));
        _host.Store.Delete(id);
        Assert.Empty(_host.PendingWrites("memory"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.DecideWriteAsync(pending, true, Token));
        AssertInboxFilesAbsent();
    }
}
