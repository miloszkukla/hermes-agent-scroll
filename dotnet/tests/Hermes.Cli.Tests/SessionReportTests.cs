using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed class SessionReportTests
{
    [Fact]
    public async Task PrivateReportsSeparateTheSelectedChatFromProfileSettingsAndPrices()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var selected = host.CreateChat("Selected");
        var other = host.CreateChat("Another subject");
        host.Store.AddUsage(other.Id, 7531, 909, "unrelated-model");
        host.Store.AddUsage(selected.Id, 2000, 1000, "metered-model", 1000);
        host.Store.AddTierUsage(selected.Id, "fast-model", new TokenUsage(500, 300, 20)
        {
            Tier = new("priority", null, true)
        });
        File.WriteAllText(UsagePricing.FilePath(f.Profile),
            """{"models":{"metered-model":{"input":10,"output":20,"cache_read":10},"fast-model":{"input":250,"output":250}}}""");
        string[] lines = ["/status", "/usage", "/context all", "/ctx", "/usage reset --force", "/status reset", "/quit"];
        var result = await f.RunWith(string.Join('\n', lines) + "\n", true, "chat", "-r", selected.Id);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("2 requests", result.Out);
        Assert.Contains($"{3800:N0} total tokens", result.Out);
        Assert.Contains($"{1020:N0} cached", result.Out);
        Assert.Contains("~$0.04 · partial", result.Out);
        Assert.Contains("Unknown or incomplete usage for 1 of 2", result.Out);
        Assert.Contains("estimated", result.Out, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("messages covered by summaries", result.Out);
        Assert.Contains("Provider limits", result.Out);
        Assert.Contains("Toolsets", result.Out);
        Assert.Contains("Reports are read only", result.Error);
        foreach (string value in new[] { other.Id, other.Title, "unrelated-model", f.Root, f.ApiKey, host.Settings.BaseUrl })
            Assert.DoesNotContain(value, result.Out);
        Assert.Empty(host.Store.Messages(selected.Id));
        Assert.Empty(f.Requests);
        Assert.Equal(3, host.Store.Usage().Requests);
    }

    [Fact]
    public async Task UnsupportedResetControlsCannotBecomeQueuedOrOneShotMessages()
    {
        using var f = new CliFixture();
        foreach (var line in new[] { "/usage reset", "/USAGE reset --force", "/q /usage reset", "/s /usage reset" })
        {
            Assert.True(CliApplication.IsWriteControl(line));
            var result = await f.Run("chat", "-z", line);
            Assert.NotEqual(0, result.Code);
            Assert.Contains("Reports are read only", result.Error);
        }
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task DraftOnlyViewsAndPrivateStatusMakeNoRequestsOrNewConversations()
    {
        using var f = new CliFixture();
        var result = await f.RunWith("/status\n/usage\n/context\n/ctx all\n/quit\n", true, "chat");
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("No usage recorded yet", result.Out);
        Assert.Contains("Unpriced", result.Out);
        Assert.DoesNotContain("$0.00", result.Out);
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
    }

    [Fact]
    public async Task PrivateSessionReportsDoNotExposeSharedConversationsOrRedirectedDiagnostics()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var shared = host.Store.Create("Shared", f.Workspace, apiManaged: true);
        host.Store.AddUsage(shared.Id, 257, 18, "owner-only");
        const string input = "/status\n/usage\n/ctx\n/quit\n";
        var denied = await f.RunWith(input, true, "chat", "--resume", shared.Id);
        Assert.DoesNotContain("Recorded usage", denied.Out);
        Assert.DoesNotContain("Context estimate", denied.Out);
        var redirected = await f.RunWith(input, false, "chat", "--interactive");
        Assert.DoesNotContain("Recorded usage", redirected.Out);
        Assert.DoesNotContain("Context estimate", redirected.Out);
        Assert.Empty(f.Requests);
    }
}
