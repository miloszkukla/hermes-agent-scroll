using Hermes.Application;
using Hermes.Gateway.Tests;
using static Hermes.Cli.Tests.GatewayTerminalFixture;

namespace Hermes.Cli.Tests;

public sealed class GatewayDiscardTests
{
    private static readonly string[] Shell = ["sessions", "discard", "chat", "--gateway", "--admission", "lost-A"];

    private static object Row(string id, int sequence = 1, int? generation = 4, string? outcome = null) => new
    {
        @ref = new { session_id = "chat", profile_id = "default" }, admission_id = id, input_id = "input-" + id,
        authority_epoch = 2, execution_generation = generation, sequence, text = "sample", steering = false,
        status = outcome != null ? "terminal" : generation == null ? "queued" : "unknown", outcome, controls = Array.Empty<string>()
    };

    private static object Mount(params object[] pending) => new
    {
        session_id = "chat", stored_session_id = "chat", subscription_id = "sub", replay_epoch = "epoch",
        authority_epoch = 2, last_sequence = 0, execution_generation = 5, revision = 2, running = false, queue_held = false,
        messages = Array.Empty<string>(), prompts = Array.Empty<string>(), open_requests = Array.Empty<string>(), pending,
        info = new { title = "Review", profile_id = "default", source = "cli" }
    };

    private static async Task Refresh(Peer peer, object state)
    {
        var read = await peer.RequestAsync("session.resume");
        Assert.Equal("chat", read.Params.GetProperty("session_id").GetString());
        Assert.True(read.Params.GetProperty("omit_messages").GetBoolean());
        await peer.ResultAsync(read, state);
    }

    private static async Task<Request> Resolve(Peer peer)
    {
        var request = await peer.RequestAsync("prompt.resolve_unknown");
        Assert.Equal("chat", request.Params.GetProperty("session_id").GetString());
        Assert.Equal("lost-A", request.Params.GetProperty("admission_id").GetString());
        Assert.Equal(4, request.Params.GetProperty("execution_generation").GetInt32());
        Assert.False(request.Params.TryGetProperty("text", out _));
        Assert.False(request.Params.TryGetProperty("attachments", out _));
        return request;
    }

    [Theory]
    [InlineData(true, "completed")]
    [InlineData(false, "interrupted")]
    public async Task AttendedReviewNamesEveryMemberAndWaitingEntryBeforeOneConditionalRequest(bool shell, string outcome)
    {
        using var f = new CliFixture();
        using var dialogue = new TerminalDialogue();
        var state = Mount(Row("lost-A"), Row("lost-B", 2), Row("waiting-C", 3, null));
        var result = await Run(f, shell ? Shell : ["gateway", "chat", "-r", "chat"], async peer =>
        {
            if (!shell)
            {
                var heading = await dialogue.ExpectAsync("Type /discard");
                Assert.Contains("lost-A", heading);
                Assert.Contains("lost-B", heading);
                dialogue.Send("/discard lost-A");
            }
            await Refresh(peer, state);
            var terms = await dialogue.ExpectAsync("[y/N]");
            Assert.Contains("default", terms);
            Assert.Contains("instance", terms);
            Assert.Contains("chat", terms);
            Assert.Contains("lost-A", terms);
            Assert.Contains("lost-B", terms);
            Assert.Contains("waiting-C", terms);
            Assert.Contains("captured result", terms);
            Assert.Contains("may start immediately", terms);
            Assert.Contains("without replay", terms);
            dialogue.Send("yes");
            await Refresh(peer, state);
            await peer.ResultAsync(await Resolve(peer), Row("lost-A", outcome: outcome));
            await Refresh(peer, Mount());
            if (!shell) dialogue.Send("/quit");
        }, dialogue: dialogue, snapshot: state);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("confirmed lost-A as " + outcome, result.Error);
        Assert.Contains("No unknown admissions", result.Error);
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("expired")]
    [InlineData("extra")]
    [InlineData("missing")]
    [InlineData("wrong-case")]
    public async Task GroupChangesOrADeclineNeverDispatch(string reason)
    {
        using var f = new CliFixture();
        var state = Mount(Row("lost-A"));
        string[] command = [.. Shell];
        if (reason == "wrong-case") command[^1] = "lost-a";
        var result = await Run(f, command, async peer =>
        {
            await Refresh(peer, reason == "missing" ? Mount() : state);
            if (reason == "expired") await Refresh(peer, Mount());
            if (reason == "extra") await Refresh(peer, Mount(Row("lost-A"), Row("new", 2)));
        }, lines: reason == "decline" ? "n\n" : "yes\n", snapshot: state);
        Assert.Equal(1, result.Code);
        Assert.DoesNotContain("Gateway confirmed", result.Error);
        if (reason is "wrong-case" or "missing") Assert.DoesNotContain("[y/N]", result.Error);
        if (reason == "decline") Assert.Contains("Cancelled", result.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrContradictoryReplyIsUncertainAndNeverRetried(bool disconnected)
    {
        using var f = new CliFixture();
        var state = Mount(Row("lost-A"));
        var result = await Run(f, Shell, async peer =>
        {
            await Refresh(peer, state);
            await Refresh(peer, state);
            var request = await Resolve(peer);
            if (disconnected) peer.Abort();
            else await peer.ResultAsync(request, Row("wrong-id", outcome: "completed"));
        }, lines: "yes\nyes\n", snapshot: state);
        Assert.Equal(3, result.Code);
        Assert.Contains("Discard result unknown", result.Error);
        Assert.Contains("Nothing was retried", result.Error);
        Assert.DoesNotContain("Gateway confirmed", result.Error);
    }

    [Fact]
    public async Task UnknownReceiptRequiresReadOnlyCheckThenAnotherExplicitReview()
    {
        using var f = new CliFixture();
        var state = Mount(Row("lost-A"));
        var result = await Run(f, ["gateway", "chat", "-r", "chat"], async peer =>
        {
            await Refresh(peer, state);
            await Refresh(peer, state);
            await peer.ResultAsync(await Resolve(peer), Row("bad-reply", outcome: "completed"));
            var read = await peer.RequestAsync("prompt.receipt");
            Assert.Equal("lost-A", read.Params.GetProperty("admission_id").GetString());
            await peer.ResultAsync(read, Row("lost-A"));
            await Refresh(peer, state);
            await Refresh(peer, state);
        }, lines: "/discard lost-A\nyes\n/discard\n/discard lost-A\nno\n/quit\n", snapshot: state);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(2, result.Error.Split("[y/N]").Length - 1);
        Assert.Contains("still reports this generation as unknown", result.Error);
        Assert.Contains("Cancelled", result.Error);
        Assert.DoesNotContain("Gateway confirmed", result.Error);
    }

    [Theory]
    [InlineData("terminal")]
    [InlineData("mixed")]
    [InlineData("mismatch")]
    public async Task AfterAnUnconfirmedWriteTheNextDiscardOnlyChecksTheOriginalGroup(string reply)
    {
        using var f = new CliFixture();
        var state = Mount(Row("lost-A"), Row("lost-B", 2));
        var result = await Run(f, ["gateway", "chat", "-r", "chat"], async peer =>
        {
            await Refresh(peer, state);
            await Refresh(peer, state);
            await peer.ResultAsync(await Resolve(peer), Row("bad-reply", outcome: "completed"));
            var first = await peer.RequestAsync("prompt.receipt");
            Assert.Equal("chat", first.Params.GetProperty("session_id").GetString());
            Assert.Equal("lost-A", first.Params.GetProperty("admission_id").GetString());
            await peer.ResultAsync(first, Row("lost-A", outcome: "completed"));
            var second = await peer.RequestAsync("prompt.receipt");
            Assert.Equal("lost-B", second.Params.GetProperty("admission_id").GetString());
            await peer.ResultAsync(second, Row(reply == "mismatch" ? "another" : "lost-B", 2,
                outcome: reply == "mixed" ? null : "interrupted"));
            if (reply == "terminal") await Refresh(peer, Mount());
        }, lines: "/discard lost-A\nyes\n/q clear\n/discard other-group\n/quit\n", snapshot: state);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(1, result.Error.Split("[y/N]").Length - 1);
        Assert.Contains("Receipt   lost-A   completed", result.Error);
        Assert.Contains("check the previous decision before changing", result.Error);
        if (reply == "terminal")
        {
            Assert.Contains("Receipt   lost-B   interrupted", result.Error);
            Assert.Contains("No unknown admissions", result.Error);
        }
        else Assert.Contains("Could not verify all receipts", result.Error);
    }

    [Fact]
    public async Task ReopenedInterruptedInputsHaveATextOnlyMarker()
    {
        using var f = new CliFixture();
        var state = new
        {
            session_id = "chat", stored_session_id = "chat", subscription_id = "sub", replay_epoch = "epoch",
            authority_epoch = 2, last_sequence = 1, execution_generation = 5, revision = 3, running = false, queue_held = false,
            messages = new[]
            {
                new { row_id = 11, role = "user", content = "Original", interrupted = true },
                new { row_id = 12, role = "user", content = "Following", interrupted = false },
                new { row_id = 13, role = "assistant", content = "Done", interrupted = false }
            },
            pending = Array.Empty<string>(), info = new { title = "Review", profile_id = "default", source = "cli" }
        };
        var chat = await Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask, lines: "/quit\n", snapshot: state);
        async Task<CliResult> History(params string[] args) =>
            await Run(f, ["gateway", "history", "chat", .. args], _ => Task.CompletedTask,
                start: async peer => await peer.ResultAsync(await peer.RequestAsync("session.resume"), state));
        foreach (var run in new[] { chat, await History() })
        {
            Assert.True(run.Code == 0, run.Error);
            Assert.Contains("[interrupted] user › Original", run.Out);
            Assert.Equal(1, run.Out.Split("[interrupted]").Length - 1);
        }
        var json = await History("--json");
        Assert.True(json.Code == 0, json.Error);
        Assert.Equal("Original", json.Json[0].GetProperty("content").GetString());
        Assert.Equal(["role", "content"], json.Json[0].EnumerateObject().Select(property => property.Name));
    }

    [Fact]
    public async Task ConfirmedResultRemainsConfirmedWhenNewWorkBlocksRefresh()
    {
        using var f = new CliFixture();
        var state = Mount(Row("lost-A"));
        var result = await Run(f, Shell, async peer =>
        {
            await Refresh(peer, state);
            await Refresh(peer, state);
            await peer.ResultAsync(await Resolve(peer), Row("lost-A", outcome: "completed"));
            var read = await peer.RequestAsync("session.resume");
            await peer.SendAsync(new
            {
                jsonrpc = "2.0", id = read.Id, error = new { code = -32001, message = "private-raw" }
            });
        }, lines: "yes\n", snapshot: state);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("confirmed lost-A as completed", result.Error);
        Assert.Contains("Could not refresh the queue", result.Error);
        Assert.DoesNotContain("Discard result unknown", result.Error);
    }

    [Fact]
    public async Task ShellRejectsAReplyFromAnotherChatBeforeShowingAnyApproval()
    {
        using var f = new CliFixture();
        var result = await Run(f, Shell, peer => Refresh(peer, new
        {
            session_id = "another-chat", stored_session_id = "another-chat", pending = new[] { Row("lost-A") }
        }), lines: "yes\n", snapshot: Mount(Row("lost-A")));
        Assert.Equal(1, result.Code);
        Assert.DoesNotContain("[y/N]", result.Error);
        Assert.DoesNotContain("Gateway confirmed", result.Error);
    }

    [Fact]
    public async Task NativeOwnerReceivesReviewedGroupQueueAndSubscriptionAndKeepsTheHold()
    {
        using var f = new CliFixture();
        static object NativeRow(string id, int sequence, int? generation) => new
        {
            @ref = new { session_id = "chat", profile_id = "default" }, admission_id = id, input_id = "input-" + id,
            authority_epoch = 2, execution_generation = generation, sequence, text = "", steering = false,
            status = generation == null ? "queued" : "unknown", outcome = (string?)null, controls = Array.Empty<string>(), attachment_count = 0
        };
        var lost = NativeRow("lost-A", 1, 4);
        var other = NativeRow("lost-B", 2, 4);
        var waiting = NativeRow("waiting-C", 3, null);
        static async Task Queue(Peer peer, params object[] pending)
        {
            var read = await peer.RequestAsync("prompt.queue_snapshot");
            Assert.Equal("chat", read.Params.GetProperty("session_id").GetString());
            await peer.ResultAsync(read, new
            {
                session_id = "chat", stored_session_id = "chat", profile_id = "default", source = "cli",
                instance_id = "instance", authority_epoch = 2, execution_generation = 5, subscription_id = "sub",
                queue_held = true, running = false, pending_complete = true, pending
            });
        }

        var result = await Run(f, ["gateway", "chat", "-r", "chat"], async peer =>
        {
            await Queue(peer, lost, other, waiting);
            await Queue(peer, lost, other, waiting);
            var request = await Resolve(peer);
            var args = request.Params;
            Assert.Equal("sub", args.GetProperty("subscription_id").GetString());
            Assert.Equal(2, args.GetProperty("expected_authority_epoch").GetInt32());
            Assert.Equal(5, args.GetProperty("expected_session_generation").GetInt32());
            Assert.True(args.GetProperty("expected_queue_held").GetBoolean());
            Assert.Equal(["lost-A", "lost-B"], args.GetProperty("expected_unknown_admission_ids").EnumerateArray().Select(i => i.GetString()));
            Assert.Equal("waiting-C", Assert.Single(args.GetProperty("expected_admission_ids").EnumerateArray()).GetString());
            await peer.ResultAsync(request, Row("lost-A", outcome: "interrupted"));
            await Queue(peer, waiting);
        }, lines: "/discard lost-A\nyes\nDo not send\n/quit\n", queueUpdates: true, snapshot: Mount(lost, other, waiting), discard: true);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("1 waiting. Queue held.", result.Error);
        Assert.Contains("No message was sent", result.Error);
    }

    [Fact]
    public async Task FinitePromptDoesNotQueueBehindUnknownWork()
    {
        using var f = new CliFixture();
        var result = await Run(f, ["gateway", "chat", "-r", "chat", "-z", "Unsent"], _ => Task.CompletedTask,
            start: async peer => await peer.ResultAsync(await peer.RequestAsync("session.resume"), Mount(Row("lost-A"))));
        Assert.Equal(3, result.Code);
        Assert.Contains("lost-A", result.Error);
        Assert.Contains("No message sent", result.Error);
        Assert.DoesNotContain("[y/N]", result.Error);
    }

    [Fact]
    public async Task DiscardNeverConsumesOrUploadsStagedImages()
    {
        using var f = new CliFixture();
        const string image = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
        string file = Path.Combine(f.Workspace, "sample.png");
        await File.WriteAllBytesAsync(file, Convert.FromBase64String(image), f.Token);
        var state = Mount(Row("lost-A"));
        var result = await Run(f, ["chat", "--gateway", "-r", "chat", "--attach", file], async peer =>
        {
            await Refresh(peer, state);
            await Refresh(peer, state);
            await peer.ResultAsync(await Resolve(peer), Row("lost-A", outcome: "interrupted"));
            await Refresh(peer, Mount());
            var upload = await peer.RequestAsync("image.attach_bytes");
            Assert.Equal(image, upload.Params.GetProperty("content_base64").GetString());
            await peer.ResultAsync(upload, new { attached = true, mime = "image/png", path = "/owner/sample.png" });
            var submit = await peer.RequestAsync("prompt.submit");
            Assert.Equal("New prompt", submit.Params.GetProperty("text").GetString());
            Assert.Equal("/owner/sample.png", submit.Params.GetProperty("attachments")[0].GetProperty("path").GetString());
            await peer.ResultAsync(submit, new
            {
                admission_id = "next", @ref = new { profile_id = "default", session_id = "chat" }, status = "queued"
            });
            await peer.EventAsync(new
            {
                type = "message.complete", session_id = "chat", replay_epoch = "epoch", execution_generation = 6, seq = 1,
                admission_id = "next", payload = new { text = "New reply", status = "complete" }
            });
        }, lines: "/discard lost-A\nyes\nNew prompt\n/quit\n", snapshot: state);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("New reply", result.Out);
    }

    [Fact]
    public async Task LostRowsBlockQueueEditsAndAreNotSubmittedByShortcuts()
    {
        using var f = new CliFixture();
        var result = await Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/q\n/q clear\n/q add /discard lost-A\n/s /discard lost-A\n/discard lost-A lost-B\n/quit\n",
            snapshot: Mount(Row("lost-A"), Row("waiting", 2, null)));
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("Gateway queue   unresolved", result.Error);
        Assert.Contains("lost-A", result.Error);
        Assert.Contains("before changing this queue", result.Error);
        Assert.Contains("exactly one admission", result.Error);
        Assert.DoesNotContain("[y/N]", result.Error);
    }

    [Fact]
    public async Task AutomatedInputAndSensitiveAdmissionsCannotTriggerAConfirmation()
    {
        using var f = new CliFixture();
        var state = Mount(Row("lost-A"), Row(Credential, 2));
        var run = await Run(f, ["gateway", "chat", "-r", "chat", "--yes"], _ => Task.CompletedTask,
            lines: "/discard lost-A\n/quit\n", snapshot: state);
        Assert.Contains("without --yes", run.Error);
        Assert.DoesNotContain("[y/N]", run.Error);
        var refusal = await Run(f, Shell, peer => Refresh(peer, state), lines: "yes\n", snapshot: state);
        Assert.Equal(1, refusal.Code);
        Assert.DoesNotContain("[y/N]", refusal.Error);
    }

    [Fact]
    public async Task RedirectedInteractiveChatStopsBeforeReadingAScriptedConfirmationAsAPrompt()
    {
        using var f = new CliFixture();
        await using var server = await TestGateway.StartAsync();
        using var input = new StringReader("/discard lost-A\nyes\n/quit\n");
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        var app = new CliApplication(input, output, diagnostics, false, f.CreateProvider)
        {
            ConnectSsh = (client, _, token) => client.ConnectAsync(server.Endpoint, "ssh-unit-ticket", token)
        };
        var run = app.RunAsync(["--home", f.Root, "gateway", "chat", "--ssh", "lab", "-r", "chat", "--interactive"], f.Token);
        var peer = await server.HandshakeAsync("ssh-unit-ticket").WaitAsync(TimeSpan.FromSeconds(15), f.Token);
        await peer.ResultAsync(await peer.RequestAsync("session.resume"), Mount());
        Assert.Equal(2, await run.WaitAsync(TimeSpan.FromSeconds(10), f.Token));
        Assert.Contains("Type /discard", diagnostics.ToString());
        Assert.Equal("yes", input.ReadLine());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task AttendedShellAttachesToTheRequestedSshProfileWithoutStartingAnotherOwner()
    {
        using var f = new CliFixture();
        await using var server = await TestGateway.StartAsync();
        using var input = new StringReader("n\n");
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        var routes = new List<CliApplication.SshRoute>();
        var app = new CliApplication(input, output, diagnostics, true, f.CreateProvider)
        {
            ConnectSsh = (client, route, token) =>
            {
                routes.Add(route);
                return client.ConnectAsync(server.Endpoint, "ssh-unit-ticket", token);
            },
            GetApiKey = () => throw new InvalidOperationException("Unexpected API key request."),
            RemoteVariable = _ => throw new InvalidOperationException("Unexpected remote credential request.")
        };
        var run = app.RunAsync(["--home", f.Root, .. Shell, "--ssh", "test@lab", "--gateway-profile", "research"], f.Token);
        var peer = await server.HandshakeAsync("ssh-unit-ticket").WaitAsync(TimeSpan.FromSeconds(15), f.Token);
        var state = Mount(Row("lost-A"));
        await Refresh(peer, state);
        await Refresh(peer, state);
        Assert.Equal(1, await run.WaitAsync(TimeSpan.FromSeconds(10), f.Token));
        Assert.Equal(new CliApplication.SshRoute("test@lab", "research", null, "hermes", false), Assert.Single(routes));
        Assert.Contains("Cancelled", diagnostics.ToString());
        Assert.DoesNotContain("ssh-unit-ticket", diagnostics.ToString());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ShellRequiresOneExplicitGatewayTargetAndNoScriptedConsent()
    {
        using var f = new CliFixture();
        foreach (var command in new string[][]
        {
            ["sessions", "discard", "chat", "--gateway"],
            ["sessions", "discard", "chat", "--admission", "lost-A"],
            ["sessions", "list", "--admission", "lost-A"],
            [.. Shell, "--admission", "lost-B"], [.. Shell, "--yes"], [.. Shell, "extra"],
            [.. Shell, "--json"], [.. Shell, "--start"], [.. Shell, "--recover"], [.. Shell, "--interactive"],
            [.. Shell, "--executable="], [.. Shell, "--gateway-profile", "other", "--port", "8765"]
        })
            Assert.Equal(2, (await f.RunWith("yes\n", true, command)).Code);
        var redirected = await f.RunWith("yes\n", false, Shell);
        Assert.Equal(2, redirected.Code);
        Assert.Contains("attended terminal", redirected.Error);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("/discard lost-A")]
    [InlineData(" /DISCARD   lost-A")]
    [InlineData("/q add /discard lost-A")]
    [InlineData("/steer /discard lost-A")]
    public async Task PrivateDraftAndHistoryNeverBecomeDiscardInputs(string command)
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat(workspace: f.Workspace);
        host.Store.SaveDraft(chat.Id, "Preserve draft");
        Assert.True(TerminalEditor.IsPrivateCommand(command));
        var privateRun = await f.RunWith(command + "\n/quit\n", true, "chat", "-r", chat.Id);
        Assert.Contains("Type /discard", privateRun.Error);
        Assert.DoesNotContain("[y/N]", privateRun.Error);
        Assert.Equal("Preserve draft", host.Store.Get(chat.Id)!.Draft);
        Assert.Empty(host.Store.Messages(chat.Id));
        Assert.NotEqual(0, (await f.Run("chat", "-z", command, "-y")).Code);
        Assert.NotEqual(0, (await f.RunWith(command + "\n", false, "batch")).Code);
        Assert.Empty(f.Requests);
    }
}
