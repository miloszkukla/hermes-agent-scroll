using System.Collections.Concurrent;
using Hermes.Application;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Cli.Tests;

public sealed partial class TerminalMixtureTests
{
    private static readonly MixturePreset Routes = new(
        new(ProviderKind.ChatCompletions, "https://first.invalid/v1", "advisor-a"),
        new(ProviderKind.Anthropic, "https://second.invalid", "advisor-b"),
        new(ProviderKind.Responses, "https://aggregate.invalid/private/v1", "synthesis"));

    private static void Configure(CliFixture f, MixturePreset? preset = null)
    {
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        host.Mixtures.Apply(host.Mixtures.Review(preset ?? Routes));
    }

    private sealed class Probe(CliFixture f)
    {
        internal readonly ConcurrentQueue<ProviderRequest> Requests = new();
        internal Func<ProviderOptions, CancellationToken, Task>? BeforeAnswer;

        private sealed class Provider(Probe owner, ProviderOptions options) : IChatProvider
        {
            public async Task<ChatMessage> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition> tools,
                Action<string> onText, Action<TokenUsage>? onUsage = null, CancellationToken cancellationToken = default)
            {
                owner.Requests.Enqueue(new(options, messages, tools));
                if (owner.BeforeAnswer != null) await owner.BeforeAnswer(options, cancellationToken);
                string answer = options.Model switch
                {
                    "advisor-a" => "Private advice A.",
                    "advisor-b" => "Private advice B.",
                    "synthesis" => "The final answer.",
                    _ => "Ordinary answer."
                };
                if (options.Model != "advisor-b") onUsage?.Invoke(new(20, 7, 3));
                onText(answer);
                return new("assistant", answer, Reasoning: "Never display provider reasoning.");
            }
        }

        internal CliApplication App(TextReader input, TextWriter output, TextWriter error) =>
            new(input, output, error, true, options => new Provider(this, options)) { GetApiKey = () => f.ApiKey };

        internal async Task<CliResult> Run(string lines, params string[] args)
        {
            using var input = new StringReader(lines);
            using var output = new StringWriter();
            using var error = new StringWriter();
            int code = await App(input, output, error).RunAsync(["--home", f.Root, "chat", "--yes", .. args], f.Token);
            return new(code, output.ToString(), error.ToString());
        }
    }

    [Fact]
    public async Task ExplicitApprovalsShowTheExactProviderMessagesAndCommitOnlyTheFinalPair()
    {
        using var f = new CliFixture();
        Configure(f);
        var probe = new Probe(f);
        var result = await probe.Run("/moa -- /status\ny\ny\n/moa status\n/quit\n");
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(2, result.Error.Split("Allow once?").Length - 1);
        Assert.Contains("moa_advisors", result.Error);
        Assert.Contains("moa_aggregator", result.Error);
        var calls = probe.Requests.ToArray();
        Assert.Equal(3, calls.Length);
        Assert.Equal(["advisor-a", "advisor-b"], calls.Take(2).Select(c => c.Options.Model).Order());
        foreach (var request in calls)
        {
            Assert.Empty(request.Tools);
            Assert.Null(request.Options.ApiKey);
            Assert.False(request.Options.AllowRequestRetries);
            Assert.Contains(request.Options.BaseUrl, result.Error);
            Assert.Contains(request.Options.Model, result.Error);
            foreach (var message in request.Messages) Assert.Contains(message.Content, result.Error);
        }
        foreach (var request in calls.Take(2)) Assert.Equal("/status", Assert.Single(request.Messages).Content);
        Assert.Equal("synthesis", calls[^1].Options.Model);
        Assert.Contains("Private advice A.", calls[^1].Messages[^1].Content);
        Assert.Contains("Private advice B.", calls[^1].Messages[^1].Content);
        Assert.DoesNotContain("Private advice", result.Out);
        Assert.DoesNotContain("Never display", result.Out + result.Error);
        Assert.DoesNotContain("profile-private", result.Out + result.Error);
        Assert.Contains("The final answer.", result.Out);
        Assert.Contains("Recent mixture requests", result.Out);
        Assert.Contains("unknown usage", result.Out);

        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = Assert.Single(host.Store.List());
        Assert.Equal("stored-model", chat.Model);
        Assert.Equal(["/status", "The final answer."], host.Store.Messages(chat.Id).Select(m => m.Content));
        Assert.Equal(MixtureStatus.Completed, Assert.Single(host.Store.Mixtures(chat.Id)).Status);
        Assert.Equal("stored-model", f.Profile.Load().Model);
    }

    [Fact]
    public async Task StatusAndFirstDeclineCreateNoSessionAndNeverReplayAsOrdinaryInput()
    {
        using var f = new CliFixture();
        Configure(f);
        var probe = new Probe(f);
        var result = await probe.Run("/moa\n/moa keep this private\nn\n/moa another question\n/draft\nNormal turn\n/moa --discard\n/quit\n");
        Assert.Contains("Mixture draft held", result.Error);
        Assert.Contains("Discarded the mixture draft", result.Error);
        Assert.Equal(1, result.Error.Split("Allow once?").Length - 1);
        Assert.DoesNotContain("another question", result.Out + result.Error);
        Assert.Empty(probe.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
        Assert.Equal(0, host.Store.Usage().Requests);
    }

    [Fact]
    public async Task AggregatorDeclineKeepsTheDraftForTwoFreshReviewsAndTheOrdinaryModelSurvives()
    {
        using var f = new CliFixture();
        Configure(f);
        var probe = new Probe(f);
        var result = await probe.Run("/moa Same question\ny\nn\n/moa --draft\ny\ny\nNext ordinary prompt\n/quit\n");
        Assert.Equal(4, result.Error.Split("Allow once?").Length - 1);
        Assert.Contains("Aggregator declined", result.Error);
        Assert.Contains("/moa --draft", result.Error);
        var calls = probe.Requests.ToArray();
        Assert.Equal(6, calls.Length);
        foreach (var request in calls.Take(4)) Assert.Equal("Same question", Assert.Single(request.Messages).Content);
        Assert.Equal("synthesis", calls[4].Options.Model);
        Assert.Equal("stored-model", calls[5].Options.Model);
        Assert.DoesNotContain(calls[5].Messages, m => m.Content.Contains("Private advice"));
        Assert.Equal("Next ordinary prompt", calls[5].Messages[^1].Content);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = Assert.Single(host.Store.List());
        Assert.Equal([MixtureStatus.Completed, MixtureStatus.Declined], host.Store.Mixtures(chat.Id).Select(r => r.Status));
        Assert.Single(host.Store.Messages(chat.Id), m => m.Content == "Same question");
    }

    [Fact]
    public async Task UsageIncludesUnknownCountsAndReportsRoutesWithoutAddingThemTwice()
    {
        using var f = new CliFixture();
        Configure(f);
        var probe = new Probe(f);
        var result = await probe.Run("/moa compare outcomes\ny\ny\n/quit\n");
        Assert.Contains("The final answer.", result.Out);
        var usage = await f.Ok("usage", "--json");
        var data = usage.Json;
        Assert.Equal(3, data.GetProperty("requests").GetInt64());
        Assert.Equal(1, data.GetProperty("unknownUsageRequests").GetInt64());
        Assert.Equal(40, data.GetProperty("totals").GetProperty("inputTokens").GetInt64());
        var routes = data.GetProperty("mixtureRoutes").EnumerateArray().ToArray();
        Assert.Equal(3, routes.Length);
        Assert.Equal(1, routes.Sum(r => r.GetProperty("unknownUsageRequests").GetInt32()));
        Assert.Contains(routes, r => r.GetProperty("origin").GetString() == "https://aggregate.invalid");
        var text = await f.Ok("usage");
        Assert.Contains("Mixture routes (included above)", text.Out);
        Assert.Contains("unknown usage", text.Out);
        Assert.DoesNotContain("private/v1", text.Out + usage.Out);
        Assert.DoesNotContain("Private advice", text.Out + usage.Out);
    }

    [Fact]
    public async Task CurrentCredentialValuesAreMaskedInHistoricalLabelsAndRouteIds()
    {
        using var f = new CliFixture();
        const string model = "historic-model-label";
        const string origin = "historic-origin.invalid";
        Configure(f, Routes with { First = Routes.First with { Model = model, BaseUrl = $"https://{origin}/v1" } });
        var probe = new Probe(f);
        var sent = await probe.Run("/moa calculate\ny\ny\n/quit\n");
        Assert.Contains("The final answer.", sent.Out);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var session = Assert.Single(host.Store.List());
        var receipt = Assert.Single(host.Store.Mixtures(session.Id));
        string route = Assert.Single(receipt.Requests, r => r.Model == model).RouteId;
        Assert.Equal(64, route.Length);
        string variable = "HERMES_CLI_TEST_" + Guid.NewGuid().ToString("N");
        Configure(f, Routes with
        {
            First = Routes.First with { KeyVariable = variable + "_A" },
            Second = Routes.Second with { KeyVariable = variable + "_B" },
            Aggregator = Routes.Aggregator with { KeyVariable = variable + "_C" }
        });
        try
        {
            Environment.SetEnvironmentVariable(variable + "_A", model);
            Environment.SetEnvironmentVariable(variable + "_B", origin);
            Environment.SetEnvironmentVariable(variable + "_C", route);
            var status = await probe.Run("/moa status\n/quit\n", "--resume", session.Id);
            Assert.Contains("Recent mixture requests", status.Out);
            host.Store.Rename(session.Id, model);
            var text = await f.Ok("usage");
            var json = await f.Ok("usage", "--json");
            Assert.Equal(3, json.Json.GetProperty("mixtureRoutes").GetArrayLength());
            foreach (var result in new[] { status, text, json })
            {
                Assert.DoesNotContain(model, result.Out + result.Error);
                Assert.DoesNotContain(origin, result.Out + result.Error);
                Assert.DoesNotContain(route[..12], result.Out + result.Error);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable + "_A", null);
            Environment.SetEnvironmentVariable(variable + "_B", null);
            Environment.SetEnvironmentVariable(variable + "_C", null);
        }
    }

    [Fact]
    public async Task AFailedProviderIsNotRetriedAndCannotLeakDetailsToHistoryOrErrors()
    {
        using var f = new CliFixture();
        Configure(f);
        var probe = new Probe(f)
        {
            BeforeAnswer = (options, _) => options.Model == "advisor-a"
                ? Task.FromException(new IOException("internal provider error detail"))
                : Task.CompletedTask
        };
        var result = await probe.Run("/moa failure case\ny\n/moa status\n/moa --discard\n/quit\n");
        Assert.Contains("Mixture draft held", result.Error);
        Assert.DoesNotContain("internal provider error detail", result.Error + result.Out);
        Assert.DoesNotContain("Private advice", result.Error + result.Out);
        Assert.Single(probe.Requests, c => c.Options.Model == "advisor-a");
        Assert.DoesNotContain(probe.Requests, c => c.Options.Model == "synthesis");
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = Assert.Single(host.Store.List());
        Assert.Empty(host.Store.Messages(chat.Id));
        Assert.Equal(MixtureStatus.Failed, Assert.Single(host.Store.Mixtures(chat.Id)).Status);
    }
}
