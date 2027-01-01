using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed class ChatActionTests
{
    [Fact]
    public async Task RetryBranchesBeforeThePromptKeepingItsStoredFilesAndLeavingNewAttachmentsPending()
    {
        using var f = new CliFixture();
        string file = Path.Combine(f.Workspace, "note.md");
        string staged = Path.Combine(f.Workspace, "next.md");
        await File.WriteAllTextAsync(file, "Original note", f.Token);
        await File.WriteAllTextAsync(staged, "Pending note", f.Token);
        f.Answer = (_, _) =>
        {
            if (f.Requests.Count == 3)
                File.Delete(file);
            return Task.FromResult(f.Requests.Count switch
            {
                1 => new ChatMessage("assistant", "First answer"),
                2 => new ChatMessage("assistant", "", [new("call", "read_file", """{"path":"note.md"}""")]),
                3 => new ChatMessage("assistant", "Original answer"),
                4 => new ChatMessage("assistant", "Replacement answer"),
                _ => new ChatMessage("assistant", "Last answer")
            });
        };
        var interaction = await f.RunWith($"First question\n/rename Source\n/attach {file}\nAsk again\n" +
            $"/attach {staged}\n/retry\nFollow up\n/quit\n", true, "chat");
        Assert.True(interaction.Code == 0, interaction.Error);
        Assert.Contains("Retrying in a branch", interaction.Error);
        Assert.Equal(5, f.Requests.Count);
        var original = f.Requests[1].Messages[^1];
        var retry = f.Requests[3].Messages;
        Assert.Equal("Ask again", retry[^1].Content);
        Assert.Equal(original.Attachments, retry[^1].Attachments);
        Assert.Equal("note.md", Assert.Single(retry[^1].Attachments!).Name);
        Assert.Contains(retry, m => m.Content == "First answer");
        Assert.DoesNotContain(retry, m => m.Role == "tool" || m.Content == "Original answer");
        Assert.Equal("next.md", Assert.Single(f.Requests[4].Messages[^1].Attachments!).Name);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var sessions = host.Store.List();
        Assert.Equal(2, sessions.Count);
        var source = Assert.Single(sessions, s => s.ParentId == null);
        var branch = Assert.Single(sessions, s => s.ParentId == source.Id);
        Assert.Equal(source.Workspace, branch.Workspace);
        Assert.Equal("Original answer", host.Store.Messages(source.Id)[^1].Content);
        Assert.Contains(host.Store.Messages(source.Id), m => m.ToolCallId == "call");
        Assert.DoesNotContain(host.Store.Messages(branch.Id), m => m.Role == "tool");
        Assert.Contains(host.Store.Messages(branch.Id), m => m.Content == "Replacement answer");
    }

    [Fact]
    public async Task FailedRetryKeepsOriginalAndTheAttemptCanBeRetriedAgain()
    {
        using var f = new CliFixture();
        var original = await f.Ok("-z", "A request", "--json");
        string id = original.Json.GetProperty("session_id").GetString()!;
        f.Answer = (_, _) => f.Requests.Count == 2 ? throw new IOException("fixture interrupted") :
            Task.FromResult(new ChatMessage("assistant", "Recovered."));
        var result = await f.RunWith("/retry\n/retry\n/quit\n", true, "chat", "--resume", id);
        Assert.Contains("fixture interrupted", result.Error);
        Assert.Contains("Recovered.", result.Out);
        Assert.Equal(3, f.Requests.Count);
        Assert.All(f.Requests, r => Assert.Equal("A request", Assert.Single(r.Messages, m => m.Role == "user").Content));
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Equal("Hello λ", host.Store.Messages(id)[^1].Content);
        var interrupted = Assert.Single(host.Store.List(), s => s.ParentId == id);
        Assert.Equal("user", host.Store.Messages(interrupted.Id)[^1].Role);
        Assert.Single(host.Store.List(), s => s.ParentId == interrupted.Id);
    }

    [Fact]
    public async Task ResetCreatesAnEmptySessionImmediatelyAndClearsUnsubmittedFilesSkillsAndStyle()
    {
        using var f = new CliFixture();
        await f.Ok("skills", "create", "guide", "--description", "A reference", "Staged guide text.");
        string file = Path.Combine(f.Workspace, "file.md");
        await File.WriteAllTextAsync(file, "Staged file", f.Token);
        var result = await f.RunWith($"/personality teacher\n/model chosen\nBefore\n/rename Named\n/skill guide\n/attach {file}\n" +
            "/reset Fresh\n/retry\n/retry new text\nAfter\n/clear\n/quit\n", true, "chat", "--model", "initial");
        Assert.Equal(0, result.Code);
        Assert.Contains("no user message", result.Error);
        Assert.Contains("without arguments", result.Error);
        Assert.DoesNotContain('\u001b', result.Error);
        Assert.Equal(2, f.Requests.Count);
        var current = f.Requests[1];
        Assert.Equal("chosen", current.Options.Model);
        Assert.DoesNotContain(Personalities.Description("teacher"), current.Messages[0].Content);
        var prompt = Assert.Single(current.Messages, m => m.Role == "user");
        Assert.Equal("After", prompt.Content);
        Assert.Null(prompt.Attachments);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var sessions = host.Store.List();
        Assert.Equal(3, sessions.Count);
        Assert.Contains(sessions, s => s.Title == "Fresh");
        Assert.Contains(sessions, s => s.Title == "Named");
        Assert.Contains(sessions, s => s.MessageCount == 0);
        Assert.All(sessions, s => Assert.Equal(f.Workspace, s.Workspace));
    }

    [Fact]
    public async Task PersonalitiesFollowConversationSelectionAndBranchesButEndWhenTheCliExits()
    {
        using var f = new CliFixture();
        var result = await f.RunWith("/personality\n/personality Teacher\nOriginal\n/rename Class\n" +
            "/personality invalid text\nStill original\n/branch\nIn a branch\n/personality creative\nOther style\n" +
            "/resume Class\nReturned\n/personality default\nPlain again\n/quit\n", true, "chat");
        Assert.Contains("teacher", result.Out);
        Assert.Contains("Unknown personality", result.Error);
        Assert.Equal(6, f.Requests.Count);
        string teacher = Personalities.Description("teacher");
        string creative = Personalities.Description("creative");
        foreach (int i in new[] { 0, 1, 2, 4 })
        {
            Assert.Contains(teacher, f.Requests[i].Messages[0].Content);
            Assert.DoesNotContain(creative, f.Requests[i].Messages[0].Content);
        }
        Assert.Contains(creative, f.Requests[3].Messages[0].Content);
        Assert.DoesNotContain(teacher, f.Requests[5].Messages[0].Content);
        await f.Ok("chat", "--resume", "Class", "-z", "After restart");
        Assert.Equal(f.Requests[5].Messages[0].Content, f.Requests[6].Messages[0].Content);
        Assert.Equal("profile-private", f.Profile.Load().Instructions);
    }

    [Fact]
    public async Task DirectSlashSkillsStackInOrderRunImmediatelyAndNeverTakeOverBuiltins()
    {
        using var f = new CliFixture();
        await f.Ok("skills", "create", "verify_code", "--description", "Verify", "Verify the code.");
        await f.Ok("skills", "create", "report-results", "--description", "Report", "Report the findings.");
        await f.Ok("skills", "create", "help", "--description", "Alternate help", "Private help body.");
        var result = await f.RunWith("/help\n/verify-code /report_results Keep THIS case\n/report-results\n" +
            "/skill help\nUse it\n/not-a-command\n/quit\n", true, "chat");
        Assert.Contains("/retry", result.Out);
        Assert.Contains("Unknown command", result.Error);
        Assert.Equal(3, f.Requests.Count);
        string combined = f.Requests[0].Messages[^1].Content;
        Assert.Contains("Verify the code.", combined);
        Assert.True(combined.IndexOf("Verify the code.", StringComparison.Ordinal) <
            combined.IndexOf("Report the findings.", StringComparison.Ordinal));
        Assert.EndsWith("Keep THIS case", combined);
        Assert.Contains("Report the findings.", f.Requests[1].Messages[^1].Content);
        Assert.Contains("Private help body.", f.Requests[2].Messages[^1].Content);
        Assert.EndsWith("Use it", f.Requests[2].Messages[^1].Content);
        await f.Ok("-z", "/verify-code literal");
        Assert.Equal("/verify-code literal", f.Requests.Last().Messages[^1].Content);
    }

    [Fact]
    public async Task DisabledSkillsAreNotLoadedByShortcutStagingOrPreload()
    {
        using var f = new CliFixture();
        await f.Ok("skills", "create", "guide", "--description", "Guide", "Local private guide.");
        await f.Ok("config", "set", "disabled-toolsets", "Skills");
        var result = await f.RunWith("/guide run\n/skill guide\nQuestion\n/quit\n", true, "chat");
        Assert.Contains("disabled", result.Error);
        Assert.Equal("Question", Assert.Single(f.Requests).Messages[^1].Content);
        Assert.All(f.Requests[0].Messages, m => Assert.DoesNotContain("Local private guide.", m.Content));
        Assert.Equal(1, (await f.Run("-z", "Run", "-s", "guide")).Code);
        Assert.Single(f.Requests);
    }
}
