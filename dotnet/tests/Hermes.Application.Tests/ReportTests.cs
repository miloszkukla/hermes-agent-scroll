using Hermes.Core;
using Hermes.Fixtures;
using Hermes.Routines;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private readonly Channels _channels = new();

    private Routine Report(string? workspace = null) =>
        _host.Routines.Create(new("Digest", "Summarize activity.", "every 2h", Workspace: workspace, Delivery: _channels.Recipient));

    [Fact]
    public async Task ExternalReportsExcludePrivateContextAndMaskKnownKeys()
    {
        var job = Report(_workspace);
        _profile.SaveIdentity("private identity", null);
        File.WriteAllText(Path.Combine(_workspace, "AGENTS.md"), "private project instructions");
        _host.Configure(_host.Settings with { Instructions = "private guidance" }, "sensitive-model-key");
        _provider.Respond = (_, _) => Task.FromResult(new ChatMessage("assistant", "News sensitive-model-key"));
        var result = await _host.Routines.RunNowAsync(job.Id, Token, "Include last week.", job.Draft);
        Assert.Equal(RoutineRunStatus.Succeeded, result.Status);
        Assert.Contains("News", Assert.Single(_channels.Sent));
        Assert.DoesNotContain("sensitive-model-key", result.Output);
        Assert.DoesNotContain("sensitive-model-key", _channels.Sent.Single());
        var request = Assert.Single(_provider.Requests);
        Assert.Equal(["read_file", "search_files"], request.Tools.Order());
        Assert.DoesNotContain(request.Messages, m => m.Content.Contains("private guidance") ||
            m.Content.Contains("private project instructions") || m.Content.Contains("private identity"));
        Assert.Contains("Include last week.", request.Messages[^1].Content);
    }

    [Fact]
    public async Task ReportStopsBeforeInferenceWhenTheAddressChanges()
    {
        var job = Report();
        _channels.Recipient = new("briefing", new string('b', 64));
        var run = await _host.Routines.RunNowAsync(job.Id, Token);
        Assert.Equal(RoutineRunStatus.Failed, run.Status);
        Assert.Empty(_provider.Requests);
        Assert.Empty(_channels.Sent);
        Assert.Empty(_host.Store.List());
    }

    [Fact]
    public async Task PartialReportDoesNotTriggerReplay()
    {
        var job = Report();
        _channels.Ambiguous = true;
        var run = await _host.Routines.RunNowAsync(job.Id, Token);
        Assert.Equal(RoutineRunStatus.Failed, run.Status);
        Assert.Contains("unconfirmed", run.Error);
        Assert.Equal(0, await _host.Routines.TickAsync(Token));
        Assert.Equal("Done", Assert.Single(_channels.Sent));
        Assert.Empty(Assert.Single(_provider.Requests).Tools);
    }

    [Theory]
    [InlineData("[SILENT]", true)]
    [InlineData("  no_reply\n", true)]
    [InlineData("No changes.\nNO REPLY", true)]
    [InlineData("```text\n[ SILENT ]\n```", true)]
    [InlineData("[\u200bSilent] no updates today", true)]
    [InlineData("[静默]", true)]
    [InlineData("[SLIENT]", true)]
    [InlineData("[SIL", true)]
    [InlineData("[SILVER]", false)]
    [InlineData("Silent retry succeeded.", false)]
    [InlineData("Use [SILENT] for the quiet flag.", false)]
    [InlineData("[SLENT] additional text", false)]
    public async Task OnlyAutonomousSilenceSignalsSuppressReports(string answer, bool suppress)
    {
        var job = Report();
        _provider.Respond = (_, _) => Task.FromResult(new ChatMessage("assistant", answer));
        var run = await _host.Routines.RunNowAsync(job.Id, Token);
        Assert.Equal(RoutineRunStatus.Succeeded, run.Status);
        if (suppress)
        {
            Assert.Equal("[SILENT]", run.Output);
            Assert.Empty(_channels.Sent);
        }
        else Assert.Equal(answer, Assert.Single(_channels.Sent));
    }

    [Fact]
    public async Task ModelCannotListOrModifyExternalRoutinesEvenWithToolPermission()
    {
        var job = Report();
        var chat = _host.CreateChat();
        RequestTool("cronjob_manage", """{"action":"list"}""");
        await _host.SendAsync(chat.Id, "List", new(Approve: Allow), cancellationToken: Token);
        Assert.DoesNotContain(job.Id, _host.Store.Messages(chat.Id)[^2].Content);
        RequestTool("cronjob_manage", $$"""{"action":"update","job_id":"{{job.Id}}","prompt":"New"}""");
        await _host.SendAsync(chat.Id, "Edit", new(Approve: Allow), cancellationToken: Token);
        Assert.True(_host.Store.Messages(chat.Id)[^2].IsError);
        Assert.Equal(job.Draft, _host.Routines.Get(job.Id)!.Draft);
        Assert.Empty(_channels.Sent);
    }
}
