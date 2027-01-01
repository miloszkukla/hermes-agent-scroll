using Hermes.Application;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed partial class TerminalRewindTests
{
    private static string Seed(CliFixture f, params string[] prompts)
    {
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        string id = host.CreateChat("Original", f.Workspace).Id;
        host.Store.Append(id, new("system", "Fixture system"));
        foreach (var prompt in prompts)
        {
            host.Store.Append(id, new("user", prompt));
            host.Store.Append(id, new("assistant", "Saved answer"));
        }
        return id;
    }

    private static IReadOnlyList<string> Prompts(AgentHost host, string id) =>
        host.Store.Messages(id).Where(m => m.Role == "user").Select(m => m.Content).ToArray();

    [Theory]
    [InlineData("/undo", 3)]
    [InlineData("/undo 2", 2)]
    [InlineData("/undo 1000000", 1)]
    [InlineData("/rewind fork 2", 2)]
    [InlineData("/rewind\nfork 1", 1)]
    public async Task ImmediateBranchStopsBeforeTheChosenPromptAndPrefillsWithoutSending(string command, int number)
    {
        using var f = new CliFixture();
        string[] prompts = ["One", "Two", "Three"];
        string id = Seed(f, prompts);
        var result = await f.RunWith(command + "\n/quit\n", true, "chat", "--resume", id);
        Assert.Equal(0, result.Code);
        Assert.Contains("Unsent draft\n  │ " + prompts[number - 1], result.Error);
        Assert.Contains("before prompt " + number, result.Error);
        Assert.Contains($"Original chat {id} is unchanged", result.Error);
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var child = Assert.Single(host.Store.List(), row => row.ParentId == id);
        Assert.Equal(f.Workspace, child.Workspace);
        Assert.True(string.IsNullOrEmpty(child.Draft));
        Assert.Equal(prompts.Take(number - 1), Prompts(host, child.Id));
        Assert.Equal(prompts, Prompts(host, id));
    }

    [Theory]
    [InlineData("/rewind 2\n/quit")]
    [InlineData("/rewind 1\n\n/quit")]
    [InlineData("/rewind\nq\n/quit")]
    [InlineData("/rewind\n\n/quit")]
    [InlineData("/rewind\n2\n/quit")]
    public async Task CancellingAnEditOrClosingThePickerCreatesNoChild(string input)
    {
        using var f = new CliFixture();
        string id = Seed(f, "First", "Second");
        var result = await f.RunWith(input + "\n", true, "chat", "-r", id);
        Assert.DoesNotContain("Opened branch", result.Error);
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Equal(id, Assert.Single(host.Store.List()).Id);
        Assert.Equal(["First", "Second"], Prompts(host, id));
    }

    [Fact]
    public async Task MistypedPickerChoicesStayInThePickerUntilCancelled()
    {
        using var f = new CliFixture();
        string id = Seed(f, "First", "Second");
        var result = await f.RunWith("/rewind\nfork\n0\nq\n/quit\n", true, "chat", "-r", id);
        Assert.Equal(2, result.Error.Split("Choose N or fork N").Length - 1);
        Assert.DoesNotContain("Opened branch", result.Error);
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Equal(id, Assert.Single(host.Store.List()).Id);
    }

    [Fact]
    public async Task PickerPagesNewestFirstButEditsByOldestOrdinal()
    {
        using var f = new CliFixture();
        string[] prompts = Enumerable.Range(1, 12).Select(i => "Prompt " + i.ToString("D2")).ToArray();
        string id = Seed(f, prompts);
        var result = await f.RunWith("/rewind\n2\nolder\nnewer\nolder\n2\nUpdated question\n/quit\n", true, "chat", "-r", id);
        Assert.Contains("Choose a prompt number from the displayed page.", result.Error);
        string page = result.Error.Split("Enter N to edit")[0];
        Assert.Contains("Prompt 12", page);
        Assert.Contains("Prompt 03", page);
        Assert.DoesNotContain("Prompt 02", page);
        Assert.True(page.IndexOf("Prompt 12", StringComparison.Ordinal) < page.IndexOf("Prompt 03", StringComparison.Ordinal));
        var request = Assert.Single(f.Requests);
        Assert.Equal(["Prompt 01", "Updated question"], request.Messages.Where(m => m.Role == "user").Select(m => m.Content));
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Equal(prompts, Prompts(host, id));
        Assert.Equal(["Prompt 01", "Updated question"], Prompts(host, Assert.Single(host.Store.List(), row => row.ParentId == id).Id));
    }

    [Fact]
    public async Task PickerAndComposerExcludeAutomaticMessagesFrozenPayloadsAndPriorAttachments()
    {
        using var f = new CliFixture();
        const string ask = "Explain @file:guide.md";
        string id = Seed(f, StandingGoalPrompt.Start + "\nprivate automatic text", ask + AttachedContext.Marker + "old private snapshot",
            StandingGoalPrompt.Wakeup + "2] private loop text");
        using (var host = new AgentHost(f.Profile, f.CreateProvider))
            host.Store.Append(id, new("user", "Draft with file", Attachments: [new("keep.md", "text/plain", "b2xk")]));
        var result = await f.RunWith("/rewind\n1\nRevised text\n/quit\n", true, "chat", "-r", id);
        Assert.Contains("2 total", result.Error);
        Assert.Contains("Draft with file", result.Error);
        Assert.Contains("[attachments]", result.Error);
        Assert.Contains("Unsent draft\n  │ " + ask, result.Error);
        Assert.DoesNotContain("private automatic text", result.Error);
        Assert.DoesNotContain("private loop text", result.Error);
        Assert.DoesNotContain("old private snapshot", result.Error);
        var sent = Assert.Single(f.Requests).Messages[^1];
        Assert.Equal("Revised text", sent.Content);
        Assert.Null(sent.Attachments);
    }

    [Theory]
    [InlineData("/undo 0")]
    [InlineData("/undo -2")]
    [InlineData("/undo 1 2")]
    [InlineData("/undo 99999999999999999")]
    [InlineData("/rewind 0")]
    [InlineData("/rewind 3")]
    [InlineData("/rewind fork")]
    [InlineData("/rewind fork 9")]
    [InlineData("/rewind fork -2")]
    public async Task InvalidInputNeverRunsAToolOrRewinds(string command)
    {
        using var f = new CliFixture();
        string id = Seed(f, "First", "Second");
        var result = await f.RunWith(command + "\n/quit\n", true, "chat", "-r", id);
        Assert.DoesNotContain("Opened branch", result.Error);
        Assert.DoesNotContain("Allow once?", result.Error);
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Single(host.Store.List());
    }

    [Fact]
    public async Task ARedirectedInteractiveSessionCannotReadOrBranchPromptHistory()
    {
        using var f = new CliFixture();
        string id = Seed(f, "First", "Second");
        var result = await f.RunWith("/rewind\n/undo\n/quit\n", false, "chat", "-r", id, "--interactive", "--yes");
        Assert.Contains("interactive terminal", result.Error);
        Assert.DoesNotContain("Earlier prompts", result.Error);
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Single(host.Store.List());
    }
}
