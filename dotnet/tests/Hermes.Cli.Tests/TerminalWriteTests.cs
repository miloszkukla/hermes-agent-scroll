using System.Text.Json;
using Hermes.Application;
using Hermes.Core;
using Hermes.Tools;
using Microsoft.Data.Sqlite;

namespace Hermes.Cli.Tests;

public sealed class TerminalWriteTests
{
    private static async Task<PendingWrite> StageAsync(CliFixture f, AgentHost host, string note,
        string target = "memory", string? skill = null)
    {
        string area = skill == null ? "memory" : "skills";
        var mode = host.GetWriteMode(area);
        if (!mode.Enabled) host.SetWriteMode(mode, true);
        var previous = host.PendingWrites(area).Select(item => item.Id).ToHashSet();
        var chat = host.CreateChat(workspace: f.Workspace);
        string arguments = skill == null
            ? JsonSerializer.Serialize(new { target, operations = new[] { new { action = "add", content = note } } })
            : JsonSerializer.Serialize(new { operations = new[] { new { action = "create", name = skill,
                content = SkillCatalog.Template(skill, "A local test guide.", note) } } });
        var call = new ToolCall("call1", skill == null ? "memory" : "skill_manage", arguments);
        var original = f.Answer;
        try
        {
            f.Answer = (request, _) => Task.FromResult(request.Messages[^1].Role == "tool"
                ? new ChatMessage("assistant", "Received.")
                : new ChatMessage("assistant", "", [call]));
            int approvals = 0;
            await host.SendAsync(chat.Id, "Propose a change", new(Approve: (_, _) =>
            {
                approvals++;
                return Task.FromResult(false);
            }), cancellationToken: f.Token);
            var result = Assert.Single(host.Store.Messages(chat.Id), row => row.Role == "tool");
            Assert.False(result.IsError, result.Content);
            Assert.Equal(0, approvals);
            var staged = Assert.Single(host.PendingWrites(area), row => !previous.Contains(row.Id));
            Assert.DoesNotContain(staged.Id, result.Content);
            Assert.DoesNotContain(note, result.Content);
            return staged;
        }
        finally
        {
            f.Answer = original;
            f.Requests.Clear();
        }
    }

    private static void Alter(CliFixture f, string id, bool interrupted)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = f.Profile.SessionsPath, Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = interrupted
            ? "UPDATE library_inbox SET status=2,ticket=NULL WHERE id=$id AND status=0"
            : "UPDATE library_inbox SET payload=x'7B7D' WHERE id=$id AND status=0";
        command.Parameters.AddWithValue("$id", id);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private static Task<int> Follow(CliFixture f, TerminalDialogue terminal, StringWriter output, CancellationToken token) =>
        f.App(terminal.Input, output, terminal, true).RunAsync(["--home", f.Root, "chat", "--yes"], token);

    [Theory]
    [InlineData("memory")]
    [InlineData("skills")]
    public async Task EachModeChangeNeedsFreshConsentAndLeavesExistingItemsAlone(string area)
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var run = await f.RunWith($"/{area} approval status\n/{area} approval on\nn\n/{area} mode enable\nyes\n/quit\n",
            true, "chat", "--yes");
        Assert.Contains($"/{area} approval is off", run.Error);
        Assert.Contains("Review mode change declined", run.Error);
        Assert.Equal(2, run.Error.Split("Allow once?").Length - 1);
        Assert.True(host.GetWriteMode(area).Enabled);
        Assert.False(host.GetWriteMode(area == "memory" ? "skills" : "memory").Enabled);
        var item = await StageAsync(f, host, "Fresh library proposal.", skill: area == "skills" ? "fresh-guide" : null);
        var off = await f.RunWith($"/{area} approval off\ny\n/{area} pending\n/quit\n", true, "chat", "--yes");
        Assert.False(host.GetWriteMode(area).Enabled);
        Assert.Equal(item, Assert.Single(host.PendingWrites(area)));
        Assert.Contains(item.Id, off.Error);
        Assert.DoesNotContain("Fresh library proposal.", off.Out + off.Error);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("skills")]
    public async Task PendingHidesTheBodyAndDiffShowsTheEntireReviewBeforeEveryDecision(string area)
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        string note = area == "skills" ? string.Concat(Enumerable.Repeat("Inspect this project carefully.\n", 300)) +
            "Finish at this exact line." : "Check the selected project first.";
        var item = await StageAsync(f, host, note, skill: area == "skills" ? "careful-inspection" : null);
        string review = host.ReviewWrite(area, item.Id).Content;
        string last = note.Split('\n')[^1];
        Assert.Contains(last, review);
        var list = await f.RunWith($"/{area} pending\n/quit\n", true, "chat");
        Assert.Contains(item.Id, list.Error);
        Assert.Contains("Pending   chat", list.Error);
        Assert.DoesNotContain(last, list.Error + list.Out);
        var decline = await f.RunWith($"/{area} diff {item.Id}\n/{area} apply {item.Id}\nn\n/quit\n",
            true, "chat", "--yes");
        Assert.Equal(2, decline.Error.Split(review).Length - 1);
        Assert.Contains("No decision made", decline.Error);
        Assert.Equal(item, Assert.Single(host.PendingWrites(area)));
        var apply = await f.RunWith($"/{area} approve {item.Id}\ny\n/quit\n", true, "chat", "--yes");
        Assert.Contains(review, apply.Error);
        Assert.Contains("Applied the reviewed changes", apply.Error);
        Assert.Empty(host.PendingWrites(area));
        if (area == "memory") Assert.Equal(note, Assert.Single(host.Library.Memory.Read("memory")));
        else Assert.Contains(last, File.ReadAllText(Path.Combine(f.Profile.Home, "skills", "careful-inspection", "SKILL.md")));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ApprovalAllFreezesInitialSelectionAndStopsAtFirstDecline()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var first = await StageAsync(f, host, "First proposal");
        var second = await StageAsync(f, host, "Second proposal", "user");
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        var run = Follow(f, terminal, output, f.Token);
        terminal.Send("/memory approve all");
        var preview = await terminal.ExpectAsync("Allow once?");
        Assert.Contains(first.Id, preview);
        var arriving = await StageAsync(f, host, "Late proposal");
        terminal.Send("y");
        Assert.Contains(second.Id, await terminal.ExpectAsync("Allow once?"));
        terminal.Send("n", "/quit");
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.DoesNotContain(arriving.Id, terminal.ToString());
        Assert.Contains("Review 2 of 2", terminal.ToString());
        Assert.Equal("First proposal", Assert.Single(host.Library.Memory.Read("memory")));
        Assert.Empty(host.Library.Memory.Read("user"));
        Assert.Equal([second, arriving], host.PendingWrites("memory"));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task RejectAllRequiresANewDecisionForEachItem()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        await StageAsync(f, host, "First proposal");
        var second = await StageAsync(f, host, "Second proposal");
        var third = await StageAsync(f, host, "Third proposal");
        var run = await f.RunWith("/memory deny all\ny\nno\n/quit\n", true, "chat", "--yes");
        Assert.Equal(2, run.Error.Split("Allow once?").Length - 1);
        Assert.Contains("Rejected the proposal", run.Error);
        Assert.DoesNotContain(third.Id, run.Error);
        Assert.Equal([second, third], host.PendingWrites("memory"));
        Assert.Empty(host.Library.Memory.Read("memory"));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task CancellationAtTheFirstPromptDoesNotAdvanceTheList()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var first = await StageAsync(f, host, "A waiting proposal");
        var second = await StageAsync(f, host, "A second proposal");
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        var run = Follow(f, terminal, output, stop.Token);
        terminal.Send("/memory reject all");
        await terminal.ExpectAsync("Allow once?");
        stop.Cancel();
        Assert.Equal(130, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.DoesNotContain(second.Id, terminal.ToString());
        Assert.Equal([first, second], host.PendingWrites("memory"));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ConcurrentModeChangesCannotBeOverwrittenWithAnOldAnswer()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        var run = Follow(f, terminal, output, f.Token);
        terminal.Send("/skills approval on");
        await terminal.ExpectAsync("Allow once?");
        var other = host.SetWriteMode(host.GetWriteMode("skills"), true);
        host.SetWriteMode(other, false);
        terminal.Send("yes", "/quit");
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.False(host.GetWriteMode("skills").Enabled);
        Assert.DoesNotContain("/skills approval is on", terminal.ToString());
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompetingClientOrStaleFileStopsTheWholeApproval(bool otherClient)
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var first = await StageAsync(f, host, "Original proposal");
        var another = await StageAsync(f, host, "Keep pending", "user");
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        var run = Follow(f, terminal, output, f.Token);
        terminal.Send("/memory approve all");
        Assert.Contains(first.Id, await terminal.ExpectAsync("Allow once?"));
        if (otherClient)
            Assert.Equal(WriteStatus.Rejected, await host.DecideWriteAsync(host.ReviewWrite("memory", first.Id), false, f.Token));
        else await host.Library.Memory.UpdateAsync("memory", [new("add", "Concurrent note")], f.Token);
        terminal.Send("yes", "/quit");
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.DoesNotContain("Applied the reviewed changes", terminal.ToString());
        Assert.DoesNotContain(another.Id, terminal.ToString());
        Assert.Equal(another, Assert.Single(host.PendingWrites("memory")));
        if (otherClient) Assert.Empty(host.Library.Memory.Read("memory"));
        else
        {
            Assert.Contains("Conflict", terminal.ToString());
            Assert.Equal("Concurrent note", Assert.Single(host.Library.Memory.Read("memory")));
        }
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedAndUnreadableProposalsAreNeverAppliedAndCanBeDismissedExplicitly(bool interrupted)
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var item = await StageAsync(f, host, "Proposal awaiting recovery");
        Alter(f, item.Id, interrupted);
        var inspect = await f.RunWith($"/memory approve {item.Id}\n/memory diff {item.Id}\n/quit\n",
            true, "chat", "--yes");
        Assert.DoesNotContain("Allow once?", inspect.Error);
        if (interrupted)
        {
            Assert.Contains("Interrupted", inspect.Error);
            Assert.Contains("cannot undo", inspect.Error);
        }
        else
        {
            Assert.Contains("unreadable", inspect.Error);
            Assert.DoesNotContain("Proposal awaiting recovery", inspect.Error + inspect.Out);
        }
        var discard = await f.RunWith($"/memory reject {item.Id}\nn\n/memory drop {item.Id}\ny\n/quit\n",
            true, "chat", "--yes");
        Assert.Equal(2, discard.Error.Split("Allow once?").Length - 1);
        Assert.Contains(interrupted ? "Dismissed the report" : "Rejected the proposal", discard.Error);
        Assert.Empty(host.PendingWrites("memory"));
        Assert.Empty(host.Library.Memory.Read("memory"));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ReadOnlyReviewCannotGrantWritePermissionAndWrongAreaDoesNotRevealTheContents()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var item = await StageAsync(f, host, "Workspace preference");
        var wrong = await f.RunWith($"/skills diff {item.Id}\n/quit\n", true, "chat");
        Assert.DoesNotContain("Workspace preference", wrong.Error + wrong.Out);
        var readOnly = await f.RunWith($"/memory approve {item.Id}\n/quit\n", true, "chat", "--read-only", "--yes");
        Assert.Contains("requires Ask", readOnly.Error);
        Assert.DoesNotContain("Allow once?", readOnly.Error);
        Assert.Equal(item, Assert.Single(host.PendingWrites("memory")));
        Assert.Empty(host.Library.Memory.Read("memory"));
        Assert.Empty(f.Requests);
    }
}
