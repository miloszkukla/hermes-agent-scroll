using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed class NamedChatTests
{
    [Theory]
    [InlineData("Field work")]
    [InlineData("latest")]
    [InlineData("5")]
    public async Task ContinueOpensExactlyTheNamedChatEvenWhenItLooksLikeASelector(string title)
    {
        using var f = new CliFixture();
        string id = (await f.Ok("chat", "-c", title, "--create-if-missing", "-z", "First", "--json"))
            .Json.GetProperty("session_id").GetString()!;
        string other = (await f.Ok("chat", "--name", "Other", "-z", "Other private question", "--json"))
            .Json.GetProperty("session_id").GetString()!;
        Assert.NotEqual(id, other);
        foreach (var options in new string[][] { ["-c", title], ["--continue", title, "--create-if-missing"] })
        {
            var next = await f.Ok(["chat", .. options, "-z", "Continuation", "--json"]);
            Assert.Equal(id, next.Json.GetProperty("session_id").GetString());
            Assert.DoesNotContain(f.Requests[^1].Messages, m => m.Content == "Other private question");
        }
        var result = await f.RunWith($"/resume \"{title}\"\n/title\n/quit\n", true, "chat", "-r", other);
        Assert.Contains(id + "   " + title, result.Out);
        Assert.Equal(4, f.Requests.Count);
    }

    [Fact]
    public async Task APrivateNameMatchingAnIdCannotRedirectATitleOrIdSelector()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var original = host.Sessions.New("Other");
        var sameName = host.Sessions.New(original.Id);
        var byTitle = await f.Ok("chat", "-c", original.Id, "-z", "By title", "--json");
        var byId = await f.Ok("chat", "-r", original.Id, "-z", "By ID", "--json");
        Assert.Equal(sameName.Id, byTitle.Json.GetProperty("session_id").GetString());
        Assert.Equal(original.Id, byId.Json.GetProperty("session_id").GetString());
        Assert.DoesNotContain(f.Requests[^1].Messages, m => m.Content == "By title");
    }

    [Fact]
    public async Task MissingScriptedInputDoesNotCreateAnEmptyNamedSession()
    {
        using var f = new CliFixture();
        Assert.NotEqual(0, (await f.Run("chat", "--name", "Empty")).Code);
        Assert.NotEqual(0, (await f.Run("chat", "-c", "Uncreated", "--create-if-missing")).Code);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ReopeningADeclinedQueuedReferenceCannotDispatchALeadingSlashCommand()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var source = host.Sessions.New("Original", f.Workspace);
        File.WriteAllText(Path.Combine(f.Workspace, "note.md"), "Source document");
        var result = await f.RunWith("/q add /new Confidential @file:note.md\nn\n/draft\ny\n/quit\n",
            true, "chat", "-r", source.Id);
        Assert.Equal(source.Id, Assert.Single(host.Store.List()).Id);
        Assert.Equal(2, result.Error.Split("Allow once?").Length - 1);
        var last = Assert.Single(f.Requests).Messages[^1];
        Assert.StartsWith("/new Confidential @file:note.md", last.Content);
        Assert.Contains("Source document", last.Content);
    }

    [Fact]
    public async Task BareContinueRespectsExplicitProjectAndNeverIncludesSharedOrArchivedChats()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chosen = host.Sessions.New("Chosen", f.Workspace);
        string other = Directory.CreateDirectory(Path.Combine(f.Workspace, "elsewhere")).FullName;
        host.Sessions.New("Elsewhere", other);
        host.Store.Create("Shared", workspace: f.Workspace, apiManaged: true);
        host.ArchiveChat(host.Sessions.New("Old", f.Workspace).Id, true);
        var result = await f.Ok("chat", "-c", "--workspace", f.Workspace, "-z", "Scoped", "--json");
        Assert.Equal(chosen.Id, result.Json.GetProperty("session_id").GetString());
        Assert.Single(f.Requests);
    }

    [Fact]
    public async Task DuplicateAndMissingNamesFailWithoutSendingToTheCurrentSession()
    {
        using var f = new CliFixture();
        await f.Ok("sessions", "new", "--name", "Project Moon");
        var cases = new string[][]
        {
            ["--name", "project   MOON"], ["-c", "Uncreated"], ["-r", new string('1', 33)],
            ["-c", "--create-if-missing"], ["--name", "New", "-c", "Project Moon"],
            ["--name", "Created", "--create-if-missing"]
        };
        foreach (var options in cases)
        {
            var result = await f.Run(["chat", .. options, "-z", "Never send"]);
            Assert.NotEqual(0, result.Code);
        }
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Equal("Project Moon", Assert.Single(host.Store.List()).Title);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task BranchSelectsUniqueNamedCopyAndLeavesHistoryQueueAndDraftOnOriginal()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var source = host.Sessions.New("Source", f.Workspace, draft: "from desktop");
        host.Store.Append(source.Id, new("user", "A request"));
        host.Store.Append(source.Id, new("assistant", "Original"));
        var held = host.Store.EnqueueInput(source.Id, "/new should remain literal", []);
        var result = await f.RunWith("/branch --here Named copy\n/title\n/fork Source\n/rename Source\n/title\n" +
            "/resume Source\n/title\n/quit\n", true, "chat", "-r", source.Id);
        var copy = Assert.Single(host.Store.List(), row => row.ParentId == source.Id);
        Assert.Equal("Named copy", copy.Title);
        Assert.Contains("Branch created   " + copy.Id, result.Error);
        Assert.Contains(copy.Id + "   Named copy", result.Out);
        Assert.Contains(source.Id + "   Source", result.Out);
        Assert.Contains("queued work", result.Error);
        Assert.Equal(2, host.Store.List().Count);
        Assert.Equal("from desktop", host.Store.Get(source.Id)!.Draft);
        Assert.Equal(held.Id, Assert.Single(host.Store.QueuedInputs(source.Id)).Id);
        Assert.Empty(host.Store.QueuedInputs(copy.Id));
        Assert.Equal(["A request", "Original"], host.Store.Messages(copy.Id).Select(x => x.Content));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task AdministrativeBranchAcceptsNamedPartialHistoryAndRejectsDuplicate()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var session = host.Sessions.New("Source");
        host.Store.Append(session.Id, new("user", "First"));
        host.Store.Append(session.Id, new("assistant", "Second"));
        await f.Ok("sessions", "branch", session.Id, "--through", "1", "--name", "First only");
        Assert.NotEqual(0, (await f.Run("sessions", "fork", session.Id, "first", "only")).Code);
        var partial = Assert.Single(host.Store.List(), chat => chat.ParentId == session.Id);
        Assert.Equal("First only", partial.Title);
        Assert.Equal("First", Assert.Single(host.Store.Messages(partial.Id)).Content);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task PickerNavigatesBothDirectionsAndOnlyTreatsNumbersAsChoicesWhileVisible()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        for (int i = 1; i <= 12; i++) host.Sessions.New("Book " + i);
        host.Store.Create("Hidden shared name", apiManaged: true);
        host.ArchiveChat(host.Sessions.New("Hidden archived name").Id, true);
        var page = host.Sessions.Browse(limit: 12, token: f.Token);
        var selected = page[11];
        var result = await f.RunWith("/resume full all\nn\np\nn\n2\n/title\n42\n/quit\n", true, "chat");
        Assert.Contains("Private chats   •   page 2", result.Error);
        Assert.Contains("p previous", result.Error);
        Assert.Contains(selected.Id, result.Error);
        Assert.Contains(selected.Id + "   " + selected.Title, result.Out);
        Assert.DoesNotContain("Hidden", result.Error);
        Assert.Equal("42", Assert.Single(f.Requests).Messages[^1].Content);
        Assert.Contains(host.Store.Messages(selected.Id), m => m.Content == "42");
    }

    [Theory]
    [InlineData("/resume search")]
    [InlineData("/resume --search")]
    public async Task StaleChoiceIsRefusedEvenWhenAnotherChatHasTakenItsPlace(string command)
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var original = host.Sessions.New("Keep here");
        var selected = host.Sessions.New("Survivor");
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        var run = f.App(terminal.Input, output, terminal, true).RunAsync(["--home", f.Root, "chat", "-r", original.Id], f.Token);
        terminal.Send(command + " Survivor");
        await terminal.ExpectAsync("pick › ");
        host.Sessions.Rename(host.Sessions.Capture(selected.Id), "Renamed");
        host.Sessions.New("Survivor");
        terminal.Send("1", "/title", "/quit");
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.Contains("selected conversation changed", terminal.ToString());
        Assert.Contains(original.Id + "   Keep here", output.ToString());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ExplicitNumberUsesCurrentPageAndCancellationLeavesThatChatSelected()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        host.Sessions.New("One");
        host.Sessions.New("Two");
        var selected = host.Sessions.Browse(token: f.Token)[1];
        var result = await f.RunWith("/resume 2\n/resume\n\n/resume 3\n/resume 0\n/title\n/quit\n", true, "chat");
        Assert.Contains(selected.Id + "   " + selected.Title, result.Out);
        Assert.Contains("Choose an available", result.Error);
        Assert.Contains("from 1 to 10", result.Error);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task StagedFilesRequireExplicitRestorationInTheOriginalChat()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var source = host.Sessions.New("Original", f.Workspace);
        string path = Path.Combine(f.Workspace, "staged.md");
        File.WriteAllText(path, "Staged file");
        var run = await f.RunWith($"/attach {path}\n/new Separate\nNo file\n/resume {source.Id}\n/draft\nSend it\n/quit\n",
            true, "chat", "-r", source.Id);
        Assert.Contains("Kept staged files or skills", run.Error);
        Assert.Contains("Use /draft to restore", run.Error);
        Assert.Equal(2, f.Requests.Count);
        Assert.Null(f.Requests[0].Messages[^1].Attachments);
        Assert.Equal("staged.md", Assert.Single(f.Requests[1].Messages[^1].Attachments!).Name);
        Assert.Contains(host.Store.Messages(source.Id), m => m.Content == "Send it");
    }
}
