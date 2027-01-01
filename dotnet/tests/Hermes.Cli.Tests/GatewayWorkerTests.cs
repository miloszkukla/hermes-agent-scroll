using Hermes.Gateway.Tests;
using static Hermes.Cli.Tests.GatewayTerminalFixture;

namespace Hermes.Cli.Tests;

public sealed class GatewayWorkerTests
{
    private static object Child(string id = "target", string start = "Inspect", bool accepting = true) => new
    {
        subagent_id = id, parent_id = "chat", child_session_id = "child-" + id, delegation_id = "batch-" + id,
        model = "reviewer", depth = 1, task_index = 0, started_at = 1234567.0,
        goal = start + " " + Credential + "\u001b[0m\npassword=private-raw", status = "running",
        tool_count = 2, last_tool = "read_file", accepting_steer = accepting
    };

    private static async Task List(Peer peer, params object[] children)
    {
        var request = await peer.RequestAsync("subagent.list");
        Assert.Equal("chat", request.Params.GetProperty("session_id").GetString());
        await peer.ResultAsync(request, new
        {
            session_id = "chat", subagents = children,
            outcomes = new[] { new { delegation_id = "old-batch", task_index = 0, subagent_id = "old-child", status = "completed" } },
            delegations = new[] { new { delegation_id = "failed-batch", task_index = 1, status = "failed", error = "private-raw" } }
        });
    }

    [Fact]
    public async Task GatewayListingIsBoundedAndRedactsTheRemoteCredential()
    {
        using var f = new CliFixture();
        var result = await Run(f, ["gateway", "tasks", "chat", "--json"], peer =>
            List(peer, Enumerable.Range(1, 50).Select(i => Child("child-" + i)).ToArray()));
        Assert.True(result.Code == 0, result.Error);
        var rows = result.Json.GetProperty("workers");
        Assert.Equal(32, rows.GetArrayLength());
        Assert.Equal(52, result.Json.GetProperty("total").GetInt32());
        Assert.Equal(50, result.Json.GetProperty("live").GetInt32());
        Assert.Equal("child-1", rows[0].GetProperty("id").GetString());
        Assert.Equal("batch-child-1", rows[0].GetProperty("batchId").GetString());
        Assert.True(rows[0].GetProperty("canSteer").GetBoolean());
        Assert.Contains("Inspect", rows[0].GetProperty("goal").GetString());
        Assert.DoesNotContain('\u001b', rows[0].GetProperty("goal").GetString()!);
    }

    [Fact]
    public async Task WatchStopsWhenWorkersFinishAndLabelsUnstartedTasksByBatch()
    {
        using var f = new CliFixture();
        var result = await Run(f, ["gateway", "agents", "chat", "watch"], async peer =>
        {
            await List(peer, Child());
            await List(peer);
        });
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("1 live", result.Out);
        Assert.Contains("0 live", result.Out);
        Assert.Contains("Batch failed-batch   failed   #2", result.Out);
        Assert.Contains("old-child   completed", result.Out);
    }

    [Fact]
    public async Task RedactedOrHiddenWorkerIdsDoNotBecomeActionableLabels()
    {
        using var f = new CliFixture();
        var result = await Run(f, ["gateway", "agents", "chat", "--json"], peer => List(peer, Child("x\u202e"), Child(Credential)));
        Assert.True(result.Code == 0, result.Error);
        var rows = result.Json.GetProperty("workers");
        foreach (var n in new[] { 0, 1, 3 })
        {
            Assert.False(rows[n].TryGetProperty("id", out _));
            Assert.False(rows[n].GetProperty("canStop").GetBoolean());
            Assert.False(rows[n].GetProperty("canSteer").GetBoolean());
        }
    }

    [Fact]
    public async Task ScopedTailPreservesOnlyRedactedVisibleText()
    {
        using var f = new CliFixture();
        var result = await Run(f, ["gateway", "agents", "chat", "tail", "target"], async peer =>
        {
            await List(peer, Child());
            var request = await peer.RequestAsync("subagent.tail");
            Assert.Equal("chat", request.Params.GetProperty("session_id").GetString());
            Assert.Equal("target", request.Params.GetProperty("subagent_id").GetString());
            await peer.ResultAsync(request, new
            {
                subagent_id = "target", available = true, text = "read_file\npassword=private-raw\n" + Credential,
                truncated = true
            });
        });
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("read_file", result.Out);
        Assert.Contains("partial", result.Out);
    }

    [Fact]
    public async Task TranscriptPreviewExcludesSystemMessagesAndRawToolContent()
    {
        using var f = new CliFixture();
        var result = await Run(f, ["gateway", "agents", "chat", "transcript", "old-child", "--json"], async peer =>
        {
            var call = await peer.RequestAsync("session.transcript");
            Assert.Equal(20, call.Params.GetProperty("limit").GetInt32());
            Assert.Equal("old-child", call.Params.GetProperty("subagent_id").GetString());
            await peer.ResultAsync(call, new
            {
                session_id = "chat", subagent_id = "old-child", child_session_id = "worker-id", available = true,
                running = false, next_cursor = "end-of-rows", reset = true, rows = new[]
                {
                    new { row_kind = "message", row_id = 1, role = "system", text = "private-raw" },
                    new { row_kind = "message", row_id = 2, role = "tool", text = "private-raw" },
                    new { row_kind = "message", row_id = 3, role = "assistant", text = "Verified " + Credential }
                }
            });
        });
        Assert.True(result.Code == 0, result.Error);
        var row = Assert.Single(result.Json.GetProperty("rows").EnumerateArray());
        Assert.Contains("Verified", row.GetProperty("text").GetString());
    }

    [Theory]
    [InlineData(true, "steer", true)]
    [InlineData(true, "stop", true)]
    [InlineData(false, "steer", true)]
    [InlineData(false, "stop", false)]
    [InlineData(false, "steer", false)]
    public async Task ControlsUseTheExactLiveChildAndReportOnlyAcknowledgedChanges(bool native, string action, bool accepted)
    {
        using var f = new CliFixture();
        bool steer = action == "steer";
        string[] command = ["gateway", "agents", "chat", action, "target", "--json"];
        if (steer) command = [.. command, "check only the docs"];
        var result = await Run(f, command, async peer =>
        {
            await List(peer, Child("target-extra"), Child());
            await List(peer, Child("target-extra"), Child());
            var request = await peer.RequestAsync(steer ? "subagent.steer" : "subagent.interrupt");
            var arguments = request.Params;
            Assert.Equal("chat", arguments.GetProperty("session_id").GetString());
            Assert.Equal("target", arguments.GetProperty("subagent_id").GetString());
            Assert.Equal(native, arguments.TryGetProperty("execution_generation", out _));
            Assert.Equal(native && steer, arguments.TryGetProperty("request_id", out _));
            if (steer)
            {
                Assert.Equal("check only the docs", arguments.GetProperty("text").GetString());
                await peer.ResultAsync(request, new { subagent_id = "target", status = accepted ? "queued" : "rejected", text = "check only the docs" });
            }
            else await peer.ResultAsync(request, new { subagent_id = "target", found = accepted });
        }, native);
        Assert.Equal(accepted ? 0 : 1, result.Code);
        string expected = steer ? accepted ? "queued" : "rejected" : accepted ? "requested" : "unavailable";
        Assert.Equal(expected, result.Json.GetProperty("status").GetString());
        Assert.DoesNotContain("check only the docs", result.Out);
        Assert.DoesNotContain("delivered", result.Out);
    }

    [Theory]
    [InlineData("old-child")]
    [InlineData("targ")]
    [InlineData("target")]
    public async Task OutcomePrefixAndClosedChildrenCannotBeSteered(string id)
    {
        using var f = new CliFixture();
        var result = await Run(f, ["gateway", "agents", "chat", "steer", id, "check", "--json"],
            peer => List(peer, Child(accepting: false)));
        Assert.Equal(1, result.Code);
        Assert.Equal("rejected", result.Json.GetProperty("status").GetString());
    }

    [Fact]
    public async Task AReplacementChildWithTheSameIdCannotReceiveAnOldAction()
    {
        using var f = new CliFixture();
        var result = await Run(f, ["gateway", "chat", "-r", "chat"], async peer =>
        {
            await List(peer, Child());
            await List(peer, Child(start: "replacement"));
            await List(peer, Child(start: "replacement"));
        }, lines: "/agents\n/tasks stop target\n/quit\n");
        Assert.Equal(0, result.Code);
        Assert.Contains("did not confirm", result.Error);
    }

    [Fact]
    public async Task MismatchedSteeringReceiptCannotClaimSuccessOrLeakPrivateText()
    {
        using var f = new CliFixture();
        var result = await Run(f, ["gateway", "agents", "chat", "steer", "target", "check docs"], async peer =>
        {
            await List(peer, Child());
            await List(peer, Child());
            var request = await peer.RequestAsync("subagent.steer");
            await peer.ResultAsync(request, new { subagent_id = "target", status = "queued", text = "private-raw" });
        });
        Assert.Equal(1, result.Code);
        Assert.Contains("did not confirm", result.Error);
        Assert.DoesNotContain("queued", result.Out + result.Error);
        Assert.DoesNotContain("check docs", result.Out + result.Error);
    }

    [Fact]
    public async Task RemoteSlashVerbsNeverFallThroughToAPrompt()
    {
        using var f = new CliFixture();
        var result = await Run(f, ["chat", "--gateway", "-r", "chat"], async peer =>
        {
            await List(peer, Child());
            var wrong = await peer.RequestAsync("subagent.list");
            await peer.SendAsync(new { jsonrpc = "2.0", id = wrong.Id, error = new { code = -32601, message = "unknown_method" } });
        }, lines: "/tasks status\n/agents pause\n/agents steer\n/agents\n/quit\n");
        Assert.Equal(0, result.Code);
        Assert.Contains("target", result.Out);
        Assert.Contains("no separate pause control", result.Error);
        Assert.Contains("does not support", result.Error);
        Assert.Contains("Use /agents", result.Error);
        Assert.Empty(f.Requests);
    }
}
