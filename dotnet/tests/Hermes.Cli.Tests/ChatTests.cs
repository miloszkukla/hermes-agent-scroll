using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Cli.Tests;

public sealed class ChatTests
{
    [Fact]
    public async Task SinglePromptReturnsVisibleFinalAnswerAndRecordsUsage()
    {
        using var f = new CliFixture();
        var result = await f.Ok("-z", "Write a greeting", "--json");
        var root = result.Json;
        Assert.Equal("result", root.GetProperty("type").GetString());
        Assert.Equal("Hello λ", root.GetProperty("text").GetString());
        Assert.Equal(18, root.GetProperty("tokens").GetProperty("total").GetInt64());
        Assert.DoesNotContain("private", result.Out);
        Assert.Empty(result.Error);
        string id = root.GetProperty("session_id").GetString()!;
        using var store = new SessionStore(f.Profile.SessionsPath, f.Profile.Name);
        var history = store.Messages(id);
        Assert.Equal(["system", "user", "assistant"], history.Select(m => m.Role));
        Assert.Equal("Write a greeting", history[1].Content);
        Assert.Equal("provider-private", history[2].Reasoning);
        Assert.Equal(5, store.Get(id)!.OutputTokens);
        Assert.DoesNotContain("private", (await f.Ok("history", id, "--json")).Out);
    }

    [Fact]
    public async Task ResumeByPrefixKeepsHistoryWithoutPersistingTemporaryRoute()
    {
        using var f = new CliFixture();
        string id = (await f.Ok("-z", "first", "--json")).Json.GetProperty("session_id").GetString()!;
        var reply = await f.Ok("-r", id[..9], "-z", "second", "-m", "temporary", "-Q");
        Assert.Equal("Hello λ", reply.Out.TrimEnd());
        Assert.Equal("temporary", f.Requests[1].Options.Model);
        Assert.Equal(["first", "second"], f.Requests[1].Messages.Where(m => m.Role == "user").Select(m => m.Content));
        await f.Ok("--continue", "-z", "third");
        Assert.Equal("stored-model", f.Requests[2].Options.Model);
        Assert.Equal("stored-model", f.Profile.Load().Model);
    }

    [Fact]
    public async Task StreamEmitsOrderedDeltasToolsAndExactlyOneResult()
    {
        using var f = new CliFixture();
        f.Answer = (request, _) => Task.FromResult(request.Messages.Last().Role == "tool"
            ? new ChatMessage("assistant", "Done.")
            : new ChatMessage("assistant", "", [new("trial", "read_file", """{"path":"absent.md"}""")]));
        var response = await f.Ok("-z", "read file", "--format", "stream-json");
        var events = response.Lines;
        Assert.Equal(["system", "tool_use", "tool_result", "text", "text", "result"],
            events.Select(e => e.GetProperty("type").GetString()));
        Assert.True(events[2].GetProperty("is_error").GetBoolean());
        Assert.Equal("trial", events[1].GetProperty("tool_call_id").GetString());
        Assert.Equal("Done.", events[^1].GetProperty("text").GetString());
        Assert.Equal(36, events[^1].GetProperty("tokens").GetProperty("total").GetInt64());
        Assert.Empty(response.Error);
    }

    [Fact]
    public async Task FileAndStandardInputAreExplicitlyAttached()
    {
        using var f = new CliFixture();
        string file = Path.Combine(f.Workspace, "note.md");
        await File.WriteAllTextAsync(file, "attached text", f.Token);
        var result = await f.RunWith("line 1\nline 2", false, "--attach", file, "-Q", "--query-file", "-");
        Assert.Equal(0, result.Code);
        var row = Assert.Single(f.Requests).Messages.Last();
        Assert.Equal("line 1\nline 2", row.Content);
        Assert.Equal("note.md", Assert.Single(row.Attachments!).Name);
        Assert.Equal("Hello λ", result.Out.TrimEnd());
    }

    [Theory]
    [InlineData(true, "y", true)]
    [InlineData(true, "n", false)]
    [InlineData(false, "y", false)]
    public async Task ToolEditsAlwaysRequireLiveApproval(bool terminal, string response, bool allowed)
    {
        using var f = new CliFixture();
        f.Answer = (r, _) => Task.FromResult(r.Messages.Last().Role == "tool"
            ? new ChatMessage("assistant", "Ready")
            : new ChatMessage("assistant", "", [new("edit", "write_file", """{"path":"new.md","content":"test"}""")]));
        var result = await f.RunWith(response + "\n", terminal, "-z", "edit", "--yes");
        Assert.Equal(0, result.Code);
        Assert.Equal(allowed, File.Exists(Path.Combine(f.Workspace, "new.md")));
        Assert.Equal(!allowed, f.Requests.Last().Messages.Last(m => m.Role == "tool").IsError);
        Assert.Equal(terminal, result.Error.Contains("Allow once?"));
    }

    [Fact]
    public async Task ReplSupportsMultilineInputSlashCommandsAndNewSession()
    {
        using var f = new CliFixture();
        string transcript = "/help\nfirst\\\nsecond\n/rename Named conversation\n/usage\n/new\n/model alternate\nthird\n/quit\n";
        var result = await f.RunWith(transcript, true, "chat");
        Assert.Equal(0, result.Code);
        Assert.Contains("/resume", result.Out);
        Assert.Contains("13 in", result.Out);
        Assert.Equal("first\nsecond", f.Requests[0].Messages.Last().Content);
        Assert.Equal("alternate", f.Requests[1].Options.Model);
        Assert.Single(f.Requests[1].Messages, m => m.Role == "user");
        var rows = (await f.Ok("sessions", "list", "--json")).Json;
        Assert.Equal(2, rows.GetArrayLength());
        Assert.Contains(rows.EnumerateArray(), r => r.GetProperty("title").GetString() == "Named conversation");
    }

    [Fact]
    public async Task InterruptEndsOnlyActiveTurnWithOneTerminalEvent()
    {
        using var f = new CliFixture();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Answer = async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new("assistant", "never");
        };
        using var output = new StringWriter();
        var app = f.App(TextReader.Null, output, TextWriter.Null);
        Assert.False(app.Interrupt());
        var run = app.RunAsync(["--home", f.Root, "-z", "wait", "--format", "stream-json"], f.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), f.Token);
        Assert.True(app.Interrupt());
        Assert.Equal(130, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.False(app.Interrupt());
        var events = new CliResult(130, output.ToString(), "").Lines;
        Assert.Equal(2, events.Length);
        Assert.Equal(130, events[^1].GetProperty("exit_code").GetInt32());
    }

    [Fact]
    public async Task BatchKeepsRowsIndependentAndReportsMalformedInput()
    {
        using var f = new CliFixture();
        var result = await f.RunWith("first\n{\"id\":\"two\",\"prompt\":\"second\"}\n{bad}\n", false, "batch");
        Assert.Equal(1, result.Code);
        var lines = result.Lines;
        Assert.Equal(3, lines.Length);
        Assert.Equal("two", lines[1].GetProperty("id").GetString());
        Assert.NotEqual(lines[0].GetProperty("session_id").GetString(), lines[1].GetProperty("session_id").GetString());
        Assert.Contains("JSON", lines[2].GetProperty("error").GetString());
        Assert.Equal(2, f.Requests.Count);
        Assert.All(f.Requests, request =>
        {
            Assert.Empty(request.Tools);
            Assert.Single(request.Messages, m => m.Role == "user");
            Assert.DoesNotContain("profile-private", request.Messages.First().Content);
        });
    }
}
