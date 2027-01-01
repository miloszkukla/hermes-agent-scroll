using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed class WorkerCommandTests
{
    [Theory]
    [InlineData("")]
    [InlineData("status")]
    [InlineData("list")]
    public void ListDefaultsAreReadOnly(string args)
    {
        Assert.Equal(WorkerVerb.List, WorkerCommand.Parse(args).Verb);
        Assert.False(WorkerCommand.Parse(args).ControlsWorker);
    }

    [Theory]
    [InlineData("tail")]
    [InlineData("stop")]
    [InlineData("stop A B")]
    [InlineData("pause")]
    [InlineData("resume")]
    [InlineData("unpause")]
    [InlineData("stop worker\u202e-id")]
    [InlineData("steer A")]
    [InlineData("steer A hello\u001b[0m")]
    [InlineData("watch status")]
    [InlineData("terminate all")]
    [InlineData("list extra")]
    public void InvalidCommandsNeverSelectAnImpliedTarget(string args)
    {
        Assert.Throws<ArgumentException>(() => WorkerCommand.Parse(args));
    }

    [Fact]
    public void GuidanceUsesExactIdsAndTheUtf8ByteLimit()
    {
        var input = new string('界', 2730) + "ab";
        var parsed = WorkerCommand.Parse("STEER AbC " + input);
        Assert.Equal("AbC", parsed.Id);
        Assert.Equal(WorkerVerb.Steer, parsed.Verb);
        Assert.Equal(input, parsed.Text);
        Assert.Throws<ArgumentException>(() => WorkerCommand.Parse("steer AbC " + input + "a"));
        Assert.Equal(4000, WorkerCommand.Parse("steer AbC " + new string('a', 4000)).Text.Length);
        Assert.Throws<ArgumentException>(() => WorkerCommand.Parse("steer AbC " + new string('a', 4001)));
    }

    [Fact]
    public async Task PrivateCommandsNeverBecomeChatQuestionsOrInvokeASkill()
    {
        using var f = new CliFixture();
        await f.Ok("skills", "create", "agents", "--description", "A guide", "Unused guidance");
        var result = await f.RunWith("/agents\n/tasks status\n/agents pause\n/agents watch\n/tasks steer\n/quit\n", true, "chat");
        Assert.Equal(0, result.Code);
        Assert.Equal(2, result.Out.Split("No delegated workers").Length - 1);
        Assert.Contains("no separate pause control", result.Error);
        Assert.Contains("interactive editor", result.Error);
        Assert.Contains("Use /agents", result.Error);
        Assert.False(new DispatchPause(f.Profile).IsPaused);
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
    }

    [Fact]
    public async Task ApprovedWorkersAreVisibleInTheOwningChatAndHistoryKeepsOnlyTheSummary()
    {
        using var f = new CliFixture();
        f.Answer = (request, _) => Task.FromResult(request.Messages[^1].Content switch
        {
            "Parent task" => new ChatMessage("assistant", "",
                [new ToolCall("batch", "delegate_task", """{"tasks":[{"goal":"Inspect the build","context":"hidden-context"}]}""")]),
            var text when text.StartsWith("Inspect", StringComparison.Ordinal) =>
                new ChatMessage("assistant", "Checked build.\npassword=hidden-result", Reasoning: "hidden-reasoning"),
            _ => new ChatMessage("assistant", "All done.")
        });
        var result = await f.RunWith("Parent task\ny\n/agents\n/quit\n", true, "chat");
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("Inspect the build", result.Out);
        Assert.Contains("completed", result.Out);
        Assert.DoesNotContain("hidden-", result.Out);
        Assert.Equal(3, f.Requests.Count);

        using var host = new AgentHost(f.Profile, f.CreateProvider);
        string parent = Assert.Single(host.Store.List()).Id;
        string child = Assert.Single(host.WorkerOutcomes(parent)).Id;
        var history = await f.Ok("sessions", "agents", parent, "--json");
        var row = Assert.Single(history.Json.GetProperty("workers").EnumerateArray());
        Assert.Equal(child, row.GetProperty("id").GetString());
        Assert.False(row.GetProperty("canSteer").GetBoolean());
        Assert.False(row.GetProperty("canStop").GetBoolean());
        Assert.Equal("completed", row.GetProperty("status").GetString());
        Assert.DoesNotContain("Inspect the build", history.Out);
        Assert.DoesNotContain("Checked build.", history.Out);

        var tail = await f.Ok("sessions", "tasks", parent, "tail", child, "--json");
        Assert.Contains("Checked build.", tail.Json.GetProperty("text").GetString());
        Assert.DoesNotContain("hidden-", tail.Out);
        var ended = await f.RunWith($"/agents steer {child} check docs\n/tasks stop {child}\n/quit\n", true, "chat", "-r", parent);
        Assert.Contains("did not accept", ended.Out);
        Assert.Contains("cannot be stopped", ended.Out);
        var unrelated = host.CreateChat("Other");
        var missing = await f.Run("sessions", "agents", unrelated.Id, "tail", child);
        Assert.Equal(1, missing.Code);
        Assert.DoesNotContain("Checked build.", missing.Out + missing.Error);
        Assert.Equal(3, f.Requests.Count);
    }

    [Fact]
    public async Task RejectedDelegationHasNoWorkerRows()
    {
        using var f = new CliFixture();
        f.Answer = (request, _) => Task.FromResult(request.Messages[^1].Role == "tool"
            ? new ChatMessage("assistant", "Understood.")
            : new ChatMessage("assistant", "", [new ToolCall("request", "delegate_task", """{"goal":"Check files"}""")]));
        var response = await f.RunWith("First\nn\n/agents\n/quit\n", true, "chat");
        Assert.Contains("Allow once?", response.Error);
        Assert.Contains("No delegated workers", response.Out);
        Assert.Equal(2, f.Requests.Count);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.WorkerOutcomes(Assert.Single(host.Store.List()).Id));
    }

    [Fact]
    public async Task StoredReportsDeclineLiveControlsAndSharedApiChats()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        string privateId = host.CreateChat("Private").Id;
        string shared = host.Store.Create("Shared", apiManaged: true).Id;
        var report = await f.Run("sessions", "agents", shared);
        Assert.Equal(1, report.Code);
        Assert.Contains("shared with API clients", report.Error);
        foreach (var command in new[] { "stop any", "steer any check", "watch", "transcript any" })
            Assert.Equal(2, (await f.Run("sessions", "agents", privateId, command)).Code);
        var redirected = await f.RunWith("/agents steer any hello\n/tasks stop any\n/quit\n", false, "chat", "--interactive", "-r", privateId);
        Assert.Equal(2, redirected.Error.Split("interactive terminal").Length - 1);
        Assert.Empty(f.Requests);
    }
}
