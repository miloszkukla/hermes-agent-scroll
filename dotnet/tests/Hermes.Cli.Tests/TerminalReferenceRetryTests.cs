using Hermes.Application;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed partial class TerminalReferenceTests
{
    [Fact]
    public async Task RetryReviewsTheSavedSnapshotOnTheSourceAndOnlyThenBranches()
    {
        using var f = new CliFixture();
        string file = Put(f, "release.md", "frozen excerpt");
        var firstAttachment = Put(f, "first.md", "already submitted");
        var pendingAttachment = Put(f, "pending.md", "for next prompt");
        f.Answer = (_, _) =>
        {
            if (f.Requests.Count == 2) File.Delete(file);
            return Task.FromResult(new ChatMessage("assistant", "Complete"));
        };
        var chat = "Start here\n" + $"/attach {firstAttachment}\nInspect @file:release.md\ny\n" +
            $"/attach {pendingAttachment}\n/retry\ny\nNext question\n/quit\n";
        var result = await f.RunWith(chat, true, "chat");
        Assert.Equal(0, result.Code);
        Assert.Contains("saved workspace snapshot", result.Error);
        Assert.Contains("Retrying in a branch", result.Error);
        Assert.Equal(4, f.Requests.Count);
        var original = Latest(f.Requests[1]);
        var repeated = Latest(f.Requests[2]);
        Assert.Contains("frozen excerpt", original.Content);
        Assert.Equal(original.Content, repeated.Content);
        Assert.Equal(2, result.Error.Split(original.Content).Length - 1);
        Assert.Equal("first.md", Assert.Single(repeated.Attachments!).Name);
        Assert.Equal("pending.md", Assert.Single(Latest(f.Requests[3]).Attachments!).Name);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var source = Assert.Single(host.Store.List(), session => session.ParentId == null);
        var child = Assert.Single(host.Store.List(), session => session.ParentId == source.Id);
        Assert.Equal(2, host.Store.Messages(source.Id).Count(row => row.Role == "user"));
        Assert.Equal(3, host.Store.Messages(child.Id).Count(row => row.Role == "user"));
    }

    [Fact]
    public async Task DeclinedRetryDoesNotCreateABranchOrConsumeTheNextAttachment()
    {
        using var f = new CliFixture();
        Put(f, "frozen.md", "source");
        var local = Put(f, "staged.md", "future attachment");
        var input = $"Review @file:frozen.md\ny\n/attach {local}\n/retry\nn\nFollow up\n/quit\n";
        var result = await f.RunWith(input, true, "chat", "--yes");
        Assert.Contains("Retry declined", result.Error);
        Assert.Equal(2, f.Requests.Count);
        var final = Latest(f.Requests.Last());
        Assert.Equal("Follow up", final.Content);
        Assert.Equal("staged.md", Assert.Single(final.Attachments!).Name);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Null(Assert.Single(host.Store.List()).ParentId);
    }

    [Fact]
    public async Task ARedirectedRetryCannotAuthorizeASavedWorkspaceSnapshot()
    {
        using var f = new CliFixture();
        Put(f, "one.md", "local text");
        await f.RunWith("Review @file:one.md\ny\n/quit\n", true, "chat");
        var result = await f.RunWith("/retry\n/quit\n", false, "chat", "--interactive", "--resume", "latest");
        Assert.Contains("requires an interactive terminal", result.Error);
        Assert.Single(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Single(host.Store.List());
    }

    [Fact]
    public async Task APreviouslyLiteralPromptStaysLiteralOnRetry()
    {
        using var f = new CliFixture();
        Put(f, "one.md", "not selected");
        await f.Ok("chat", "-z", "Read @file:one.md");
        var result = await f.RunWith("/retry\n/quit\n", true, "chat", "--resume", "latest");
        Assert.DoesNotContain("workspace_references", result.Error);
        Assert.Equal(2, f.Requests.Count);
        Assert.All(f.Requests, request => Assert.Equal("Read @file:one.md", Latest(request).Content));
    }

    [Fact]
    public async Task OnlyAnOperatorsTypedSkillArgumentCanSelectFiles()
    {
        using var f = new CliFixture();
        await f.Ok("skills", "create", "guide", "--description", "A guide", "Quoted @file:private.txt");
        Put(f, "private.txt", "never include me");
        Put(f, "chosen.txt", "chosen excerpt");
        var result = await f.RunWith("/guide\n/guide Read @file:chosen.txt\ny\n/quit\n", true, "chat");
        Assert.Equal(2, f.Requests.Count);
        var guide = Latest(f.Requests[0]).Content;
        Assert.False(AttachedContext.IsExpanded(guide));
        Assert.Contains("Quoted @file:private.txt", guide);
        var expanded = Latest(f.Requests[1]).Content;
        Assert.Contains("chosen excerpt", expanded);
        Assert.Contains(guide, expanded);
        Assert.Contains(expanded, result.Error);
        Assert.DoesNotContain("never include me", result.Error);
        Assert.DoesNotContain("never include me", expanded);
    }

    [Fact]
    public async Task ArgumentsPipesAndQueryFilesNeverSelectWorkspaceContents()
    {
        using var f = new CliFixture();
        Put(f, "private.txt", "never open this file");
        const string question = "Read @file:private.txt";
        string saved = Put(f, "query.txt", question);
        var runs = new[]
        {
            await f.RunWith(question + "\n/quit\n", false, "chat", "--interactive"),
            await f.RunWith(question, false, "chat"),
            await f.RunWith("", true, "chat", "-z", question),
            await f.RunWith("", true, "ask", question),
            await f.RunWith("/quit\n", true, "chat", question),
            await f.RunWith("/quit\n", true, "chat", "--query-file", saved, "--interactive")
        };
        Assert.All(runs, run =>
        {
            Assert.Equal(0, run.Code);
            Assert.DoesNotContain("workspace_references", run.Error);
            Assert.DoesNotContain("never open this file", run.Error);
        });
        Assert.Equal(runs.Length, f.Requests.Count);
        Assert.All(f.Requests, request => Assert.Equal(question, Latest(request).Content));
    }
}
