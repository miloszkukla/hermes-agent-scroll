using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class MixtureExecutionTests
{
    [Fact]
    public async Task ReusingAnAdvisorAsAggregatorStillRequiresTheSecondReviewAndDistinctCharges()
    {
        var preset = Apply(_preset with { Aggregator = _preset.First });
        var result = Assert.IsType<MixtureResult>(await RunAsync(preset: preset));
        Assert.True(result.Committed, result.Notice);
        Assert.Equal(["moa_advisors", "moa_aggregator"], _reviews.Select(r => r.ToolName));
        var finals = _requests.Where(call => call.Options.Model == "first").ToArray();
        Assert.Equal([1, 2], finals.Select(call => call.Messages.Count));
        Assert.All(finals, call => Assert.Equal(Secret, call.Options.ApiKey));
        var usage = _host.Store.Usage();
        Assert.Equal(3, usage.Requests);
        var first = Assert.Single(usage.MixtureRoutes, route => route.Model == "first");
        Assert.Equal(2, first.Requests);
        Assert.Equal(new TokenUsage(24, 8, 4), first.Totals);
        Assert.Equal(3, Assert.Single(_host.Store.Mixtures(result.SessionId)).Requests.Count);
    }

    [Fact]
    public async Task ContextLimitBeforeTheFirstReviewDoesNotCreateAnEmptyChat()
    {
        _host.ConfigureTemporary(_host.Settings with { ContextWindow = 4096, OutputTokens = 2048 }, Primary);
        await Assert.ThrowsAsync<InvalidDataException>(() => RunAsync(prompt: new string('漢', 2700)));
        Assert.Empty(_reviews);
        Assert.Empty(_requests);
        Assert.Empty(_host.Store.List());
    }

    [Fact]
    public async Task ASecondProfileCannotBorrowThePresetOrItsReview()
    {
        var other = new Profile(_root.FullName, "other");
        using var host = new AgentHost(other, options => new Provider(this, options));
        host.Mixtures.Apply(host.Mixtures.Review(_preset));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.RunMixtureAsync(null, null, "model", "request", _preset, Approve, Token));
        Assert.Empty(_reviews);
        Assert.Empty(_requests);
        Assert.Empty(host.Store.List());
    }

    [Fact]
    public async Task WorkspaceRetryAuthorizationCannotBeSubstitutedForTwoMixtureApprovals()
    {
        var result = Assert.IsType<MixtureResult>(await RunAsync());
        Assert.True(result.Committed, result.Notice);
        var selected = _host.Store.SelectPrompt(result.SessionId, -1, Token);
        Assert.True(selected.IsMixture);
        var chat = _host.Store.Get(result.SessionId)!;
        var settings = _host.Settings;
        // Simulate an existing reviewed snapshot with the same bound prompt. Even this
        // capability is limited to the workspace retry path, never a mixture decision.
        var saved = new ReviewedWorkspaceInput(_host, settings, settings.Provider(Primary, chat.Model), chat.Id,
            chat.Workspace, chat.Model, selected.Message.Content, saved: true);
        var error = Assert.Throws<InvalidOperationException>(() =>
            _host.BranchForReviewedRetry(chat.Id, selected.Message, saved));
        Assert.Contains("/moa", error.Message);
        Assert.Single(_host.Store.List());
        Assert.Equal(2, _reviews.Count);
        Assert.Equal(3, _requests.Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task DeclineKeepsDraftAndStopsAtExactlyTheAttendedDecision(int decline)
    {
        var result = await RunAsync(approval: (request, _) =>
        {
            _reviews.Add(request);
            if (_reviews.Count == 1)
            {
                Assert.Empty(_host.Store.List());
                Assert.Empty(_requests);
                Assert.Equal(0, _host.Store.Usage().Requests);
            }
            return Task.FromResult(_reviews.Count != decline);
        });
        Assert.Equal(decline, _reviews.Count);
        if (decline == 1)
        {
            Assert.Null(result);
            Assert.Empty(_host.Store.List());
            Assert.Empty(_requests);
            return;
        }
        Assert.NotNull(result);
        Assert.False(result.Committed);
        Assert.Null(result.Answer);
        Assert.Contains("declined", result.Notice);
        Assert.Equal(2, _requests.Count);
        Assert.Equal(MixtureStatus.Declined, Assert.Single(_host.Store.Mixtures(result.SessionId)).Status);
        Assert.Empty(_host.Store.Messages(result.SessionId));
        Assert.Equal(2, _host.Store.Usage().Requests);
        Assert.Equal(new TokenUsage(24, 8, 4), _host.Store.Usage().Totals);
    }

    [Fact]
    public async Task BoundChatSendsNoHistoryFilesOrDraftAndKeepsItsModelAndWorkspace()
    {
        var workspace = _root.CreateSubdirectory("project").FullName;
        File.WriteAllText(Path.Combine(workspace, "AGENTS.md"), "Hidden workspace file");
        var chat = _host.CreateChat("Hidden title", workspace, "saved");
        _host.Store.AppendBatch(chat.Id,
        [
            new("system", "Hidden instructions"), new("user", "Hidden prior question"),
            new("assistant", "Hidden reply", Reasoning: "Hidden thoughts")
        ]);
        _host.Store.SaveDraft(chat.Id, "Hidden draft");
        const string prompt = "My ordinary request";
        var result = await RunAsync(chat.Id, prompt);
        Assert.NotNull(result);
        Assert.True(result.Committed, result.Notice);
        Assert.Equal(chat.Id, result.SessionId);
        Assert.All(_reviews, review => Assert.DoesNotContain("Hidden", review.Details));
        Assert.All(_requests, call =>
        {
            Assert.All(call.Messages, row =>
            {
                Assert.DoesNotContain("Hidden", row.Content);
                Assert.Null(row.Attachments);
            });
        });
        var after = _host.Store.Get(chat.Id)!;
        Assert.Equal(chat.Model, after.Model);
        Assert.Equal(workspace, after.Workspace);
        Assert.Equal("Hidden draft", after.Draft);
        Assert.Equal([prompt, "Answer combine"], _host.Store.Messages(chat.Id).TakeLast(2).Select(row => row.Content));
        var receipt = Assert.Single(_host.Store.Mixtures(chat.Id));
        Assert.Equal(MixtureStatus.Completed, receipt.Status);
        Assert.Equal(3, receipt.Requests.Count);
        Assert.All(receipt.Requests, r => Assert.Equal(MixtureRequestStatus.Succeeded, r.Status));
        Assert.Equal(3, _host.Store.Usage().MixtureRoutes.Count);
        Assert.Equal(0, _host.Store.Usage().UnknownUsageRequests);
        Assert.DoesNotContain("Answer first", _host.Store.ExportJson(chat.Id));
    }

    [Theory]
    [InlineData("history")]
    [InlineData("queue")]
    [InlineData("rewritten-preset")]
    [InlineData("settings")]
    [InlineData("profile")]
    [InlineData("primary-key")]
    [InlineData("credential")]
    [InlineData("price")]
    [InlineData("paused")]
    public async Task FirstReviewCannotAuthorizeADifferentRequestOrChat(string change)
    {
        var chat = _host.CreateChat();
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => RunAsync(chat.Id, approval: async (request, token) =>
        {
            await Approve(request, token);
            Change(change, chat.Id);
            return true;
        }));
        Assert.Single(_reviews);
        Assert.Empty(_requests);
        Assert.Empty(_host.Store.Mixtures(chat.Id));
        Assert.False(_host.ChatInUse(chat.Id));
    }

    [Theory]
    [InlineData("history")]
    [InlineData("queue")]
    [InlineData("rewritten-preset")]
    [InlineData("settings")]
    [InlineData("profile")]
    [InlineData("primary-key")]
    [InlineData("credential")]
    [InlineData("price")]
    [InlineData("paused")]
    public async Task SecondReviewRechecksTheChatAndAllAuthorizationsBeforeFinalDispatch(string change)
    {
        var chat = _host.CreateChat();
        _host.Store.SaveDraft(chat.Id, "Unsubmitted draft");
        var result = await RunAsync(chat.Id, approval: async (request, token) =>
        {
            await Approve(request, token);
            if (request.ToolName == "moa_aggregator") Change(change, chat.Id);
            return true;
        });
        Assert.NotNull(result);
        Assert.False(result.Committed);
        Assert.Null(result.Answer);
        Assert.DoesNotContain("private", result.Notice);
        Assert.Equal(2, _requests.Count);
        Assert.Equal(2, _reviews.Count);
        Assert.Equal("Unsubmitted draft", _host.Store.Get(chat.Id)!.Draft);
        Assert.DoesNotContain(_host.Store.Messages(chat.Id), row => row.Content == "A literal prompt");
        Assert.Equal(MixtureStatus.Failed, Assert.Single(_host.Store.Mixtures(chat.Id)).Status);
        Assert.Equal(2, _host.Store.Usage().Requests);
        Assert.False(_host.ChatInUse(chat.Id));
    }

    private void Change(string change, string id)
    {
        switch (change)
        {
            case "history": _host.Store.AppendBatch(id, [new("user", "new"), new("assistant", "reply")]); break;
            case "queue": _host.Store.EnqueueInput(id, "new", []); break;
            case "rewritten-preset": Apply(_preset); break;
            case "settings": _host.ConfigureTemporary(_host.Settings with { ContextWindow = 9999 }); break;
            case "profile": _profile.Save(_profile.Load() with { Model = "changed" }); break;
            case "primary-key": _host.ConfigureTemporary(_host.Settings, "changed-primary-secret"); break;
            case "credential": Environment.SetEnvironmentVariable(_keyName, "changed-secret"); break;
            case "price":
                File.WriteAllText(UsagePricing.FilePath(_profile),
                    """{"models":{"first":{"input":2},"combine":{"output":1}}}""");
                break;
            case "paused": _host.Pause.Engage("private reason"); break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("empty")]
    [InlineData("long")]
    [InlineData("unicode")]
    [InlineData("references")]
    [InlineData("attached")]
    [InlineData("secret")]
    [InlineData("primary-secret")]
    [InlineData("credential-shape")]
    [InlineData("unpaired")]
    [InlineData("hidden")]
    [InlineData("missing-key")]
    [InlineData("shared-key")]
    [InlineData("api")]
    [InlineData("archived")]
    [InlineData("unfinished")]
    [InlineData("queued")]
    [InlineData("unbound")]
    [InlineData("changed-route")]
    [InlineData("paused")]
    public async Task RejectsUnsafeUnboundOrIneligibleInvocationsBeforeAnyReview(string issue)
    {
        var preset = _preset;
        string? id = null;
        string prompt = "safe";
        switch (issue)
        {
            case "unknown": preset = _preset with { }; break;
            case "empty": prompt = "\t"; break;
            case "long": prompt = new string('a', 4001); break;
            case "unicode": prompt = new string('漢', 3000); break;
            case "references": prompt = "Read @file:secret.md"; break;
            case "attached": prompt = "Read\n\n--- Attached Context ---\nhidden"; break;
            case "secret": prompt = "Echo " + Secret; break;
            case "primary-secret": prompt = Primary; break;
            case "credential-shape": prompt = "secret sk-example000000000"; break;
            case "unpaired": prompt = "bad\uD800"; break;
            case "hidden": prompt = "bad\u202Etext"; break;
            case "missing-key": Environment.SetEnvironmentVariable(_keyName, null); break;
            case "shared-key": Environment.SetEnvironmentVariable(_keyName, Primary); break;
            case "api": id = _host.Store.Create(apiManaged: true).Id; break;
            case "archived": id = _host.CreateChat().Id; _host.Store.Archive(id, true); break;
            case "unfinished": id = _host.CreateChat().Id; _host.Store.Append(id, new("user", "partial")); break;
            case "queued": id = _host.CreateChat().Id; _host.Store.EnqueueInput(id, "held", []); break;
            case "unbound": id = _host.Store.Create().Id; break;
            case "changed-route":
                id = _host.CreateChat().Id;
                _host.ConfigureTemporary(_host.Settings with { BaseUrl = "https://new.invalid" });
                break;
            case "paused": _host.Pause.Engage("private reason"); break;
        }
        var error = await Record.ExceptionAsync(() => RunAsync(id, prompt, preset: preset));
        Assert.NotNull(error);
        Assert.True(error is ArgumentException or InvalidOperationException or KeyNotFoundException, error.ToString());
        Assert.DoesNotContain(Secret, error.Message);
        Assert.DoesNotContain(Primary, error.Message);
        Assert.Empty(_reviews);
        Assert.Empty(_requests);
        Assert.Equal(0, _host.Store.Usage().Requests);
    }
}
