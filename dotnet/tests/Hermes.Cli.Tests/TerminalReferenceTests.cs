using Hermes.Application;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed partial class TerminalReferenceTests
{
    private static string Put(CliFixture f, string file, string text)
    {
        string path = Path.Combine(f.Workspace, file);
        File.WriteAllText(path, text);
        return path;
    }

    private static ChatMessage Latest(ProviderRequest request) => request.Messages.Last(row => row.Role == "user");

    [Fact]
    public async Task TypedReferencesRequireAnExactPreviewEvenInChatOnlyMode()
    {
        using var f = new CliFixture();
        Put(f, "release notes.md", "omit first\r\nselected line\r\nnext line\r\nomit last");
        const string question = "Check @file:'release notes.md':2-3";
        var result = await f.RunWith(question + "\ny\n/quit\n", true, "chat", "--workspace", f.Workspace, "--access", "chat");
        Assert.Equal(0, result.Code);
        var request = Assert.Single(f.Requests);
        var message = Latest(request).Content;
        Assert.Empty(request.Tools);
        Assert.Equal(question, AttachedContext.Original(message));
        Assert.Contains("selected line\r\nnext line\r\n", message);
        Assert.DoesNotContain("omit first", message);
        Assert.DoesNotContain("omit last", message);
        Assert.DoesNotContain(f.Workspace, message);
        Assert.Contains("workspace_references", result.Error);
        Assert.Contains(f.Workspace, result.Error);
        Assert.Contains(message, result.Error);
        Assert.Contains("Allow once?", result.Error);
        Assert.DoesNotContain("selected line", result.Out);
        Assert.DoesNotContain(f.ApiKey, result.Error);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var saved = Assert.Single(host.Store.List());
        Assert.Equal(message, Assert.Single(host.Store.Messages(saved.Id), row => row.Role == "user").Content);
    }

    [Fact]
    public async Task NoReviewApprovalCreatesNeitherConversationNorModelRequest()
    {
        using var f = new CliFixture();
        Put(f, "plan.md", "reviewable content");
        var result = await f.RunWith("Review @file:plan.md\nn\n/quit\n", true, "chat", "--yes");
        Assert.Equal(0, result.Code);
        Assert.Contains("reviewable content", result.Error);
        Assert.Contains("Not sent", result.Error);
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
    }

    [Fact]
    public async Task PlainTerminalDraftCanBeReviewedAgainWithOriginalFilesAndSkill()
    {
        using var f = new CliFixture();
        await f.Ok("skills", "create", "guide", "--description", "A guide", "Instruction text @file:nonexistent.md");
        Put(f, "snippet.md", "selected excerpt");
        var staged = Put(f, "staged.md", "ordinary attachment");
        var input = $"/skill guide\n/attach {staged}\nReview @file:snippet.md\nn\n\n/draft\ny\n/quit\n";
        var result = await f.RunWith(input, true, "chat");
        Assert.Equal(0, result.Code);
        Assert.Contains("/draft", result.Error);
        Assert.Equal(2, result.Error.Split("Allow once?").Length - 1);
        var row = Latest(Assert.Single(f.Requests));
        Assert.Equal("staged.md", Assert.Single(row.Attachments!).Name);
        Assert.Contains(row.Content, result.Error);
        Assert.Contains("Instruction text @file:nonexistent.md", row.Content);
        Assert.Contains("selected excerpt", row.Content);
        Assert.Contains("Review @file:snippet.md", row.Content);
    }

    [Fact]
    public async Task WorkspaceDraftIsScopedToItsModel()
    {
        using var f = new CliFixture();
        Put(f, "one.md", "original");
        var result = await f.RunWith("Review @file:one.md\nno\n/model other\n/draft\ny\n/quit\n", true, "chat");
        Assert.Contains("Resolve the pending /draft", result.Error);
        Assert.Equal(2, result.Error.Split("Allow once?").Length - 1);
        var call = Assert.Single(f.Requests);
        Assert.Equal("stored-model", call.Options.Model);
        Assert.Contains("original", call.Messages[^1].Content);
    }

    [Theory]
    [InlineData("/clear")]
    [InlineData("/model other --session")]
    [InlineData("/model reset")]
    [InlineData("/workspace {workspace}")]
    public async Task WorkspaceDraftIsScopedToItsSessionAndDestination(string change)
    {
        using var f = new CliFixture();
        Put(f, "one.md", "original");
        var input = "Review @file:one.md\nno\n" + change.Replace("{workspace}", f.Workspace) + "\n/draft discard\n/draft\n/quit\n";
        var result = await f.RunWith(input, true, "chat");
        Assert.Contains("Resolve the pending /draft", result.Error);
        Assert.Contains("Discarded the unsent draft", result.Error);
        Assert.Contains("no unsent workspace draft", result.Error);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task AReplacementUsesStagedFilesAndCannotRecoverTheOlderDeclinedInput()
    {
        using var f = new CliFixture();
        Put(f, "plan.md", "reviewable content");
        var file = Put(f, "staged.md", "separate attachment");
        var input = $"/attach {file}\nReview @file:plan.md\nn\nNew message\n/draft\n/quit\n";
        var result = await f.RunWith(input, true, "chat");
        Assert.Contains("no unsent workspace draft", result.Error);
        var current = Latest(Assert.Single(f.Requests));
        Assert.Equal("New message", current.Content);
        Assert.Equal("staged.md", Assert.Single(current.Attachments!).Name);
    }

    [Fact]
    public async Task InvalidReferenceDoesNotConsumeAnOrdinaryAttachment()
    {
        using var f = new CliFixture();
        var staged = Put(f, "staged.md", "attachment text");
        var result = await f.RunWith("Read @file:../outside.txt\nA different question\n/quit\n", true,
            "chat", "--attach", staged);
        Assert.DoesNotContain("Allow once?", result.Error);
        var row = Latest(Assert.Single(f.Requests));
        Assert.Equal("A different question", row.Content);
        Assert.Equal("staged.md", Assert.Single(row.Attachments!).Name);
    }

    [Fact]
    public async Task ImplicitCurrentDirectoryCannotSupplyPrivateReferences()
    {
        using var f = new CliFixture();
        var old = f.Profile.Load();
        f.Profile.Save(old with { Workspace = null });
        var result = await f.RunWith("Read @file:README.md\n/quit\n", true, "chat");
        Assert.Contains("/workspace DIR", result.Error);
        Assert.DoesNotContain("Allow once?", result.Error);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ChatOnlyRequiresSelectionThenResumesItsOwnFolder()
    {
        using var f = new CliFixture();
        Put(f, "one.md", "profile default");
        var selected = Directory.CreateDirectory(Path.Combine(f.Root, "selected")).FullName;
        File.WriteAllText(Path.Combine(selected, "one.md"), "selected folder");
        string line = "Read @file:one.md";
        var first = await f.RunWith($"{line}\n/workspace {selected}\n{line}\ny\n/quit\n", true, "chat", "--chat-only");
        Assert.Contains("/workspace DIR", first.Error);
        Assert.Contains(selected, first.Error);
        var next = await f.RunWith($"{line}\ny\n/quit\n", true, "chat", "--resume", "latest", "--chat-only");
        Assert.Contains(selected, next.Error);
        Assert.Equal(2, f.Requests.Count);
        Assert.All(f.Requests, request =>
        {
            Assert.Empty(request.Tools);
            Assert.Contains("selected folder", Latest(request).Content);
            Assert.DoesNotContain("profile default", Latest(request).Content);
        });
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Equal(selected, Assert.Single(host.Store.List()).Workspace);
    }

    [Fact]
    public async Task CarriageReturnCannotOverwriteTheApprovalLine()
    {
        using var f = new CliFixture();
        Put(f, "one.md", "visible text\roverwrite attempt");
        var result = await f.RunWith("Read @file:one.md\nno\n/quit\n", true, "chat");
        Assert.Contains("control characters escaped as JSON", result.Error);
        Assert.Contains(@"visible text\roverwrite attempt", result.Error);
        Assert.DoesNotContain("visible text\roverwrite attempt", result.Error);
        Assert.Empty(f.Requests);
    }
}
