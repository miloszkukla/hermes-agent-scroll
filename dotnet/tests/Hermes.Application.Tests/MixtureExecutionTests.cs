using System.Collections.Concurrent;
using System.Text.Json;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class MixtureExecutionTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesMixture-");
    private readonly Profile _profile;
    private readonly AgentHost _host;
    private readonly string _keyName = "HERMES_MOA_FIXTURE_" + Guid.NewGuid().ToString("N");
    private const string Secret = "private-advisor-token";
    private const string Primary = "private-ordinary-key";
    private readonly List<ApprovalRequest> _reviews = [];
    private readonly ConcurrentQueue<Request> _requests = new();
    private readonly MixturePreset _preset;
    private delegate Task<ChatMessage> Reply(Request request, Action<string> stream, Action<TokenUsage> usage,
        CancellationToken token);
    private Reply _respond = Success;

    private sealed record Request(ProviderOptions Options, IReadOnlyList<ChatMessage> Messages,
        IReadOnlyList<ToolDefinition> Tools);

    private sealed class Provider(MixtureExecutionTests owner, ProviderOptions options) : IChatProvider
    {
        public Task<ChatMessage> CompleteAsync(IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools, Action<string> onText, Action<TokenUsage>? onUsage = null,
            CancellationToken cancellationToken = default)
        {
            var call = new Request(options, messages, tools);
            owner._requests.Enqueue(call);
            return owner._respond(call, onText, onUsage!, cancellationToken);
        }
    }

    private static Task<ChatMessage> Success(Request request, Action<string> stream, Action<TokenUsage> charge,
        CancellationToken token)
    {
        string reply = "Answer " + request.Options.Model;
        stream(reply);
        charge(new(12, 4, 2));
        return Task.FromResult(new ChatMessage("assistant", reply));
    }

    public MixtureExecutionTests()
    {
        _profile = new Profile(_root.FullName);
        _profile.Save(new Preferences
        {
            BaseUrl = "https://primary.invalid/v1", Model = "everyday",
            Instructions = "Hidden profile instructions", AutoReview = true,
            Fallbacks = new(new(ProviderKind.ChatCompletions, "https://fallback.invalid/v1", "other"))
        });
        _host = CreateHost();
        Environment.SetEnvironmentVariable(_keyName, Secret);
        _preset = Apply(new(
            new(ProviderKind.ChatCompletions, "https://first.invalid/a/v1", "first", _keyName),
            new(ProviderKind.Anthropic, "https://second.invalid", "second"),
            new(ProviderKind.Responses, "https://combine.invalid/responses", "combine")));
    }

    private AgentHost CreateHost(TimeSpan? timeout = null)
    {
        var host = new AgentHost(_profile, options => new Provider(this, options))
        {
            MixturePhaseTimeout = timeout ?? TimeSpan.FromSeconds(30)
        };
        host.ConfigureTemporary(host.Settings, Primary);
        return host;
    }

    private MixturePreset Apply(MixturePreset value)
    {
        _host.Mixtures.Apply(_host.Mixtures.Review(value));
        return _host.Mixtures.Read()!;
    }

    private Task<bool> Approve(ApprovalRequest request, CancellationToken token)
    {
        _reviews.Add(request);
        return Task.FromResult(true);
    }

    private Task<MixtureResult?> RunAsync(string? id = null, string prompt = "A literal prompt",
        ApprovalHandler? approval = null, MixturePreset? preset = null) =>
        _host.RunMixtureAsync(id, null, null, prompt, preset ?? _preset, approval ?? Approve, Token);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(_keyName, null);
        _host.Dispose();
        _root.Delete(true);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ReviewsExactParallelInputAndOrderedRedactedReferencesThenCommitsOnlyThePair(int count)
    {
        var preset = count == 2 ? _preset : Apply(_preset with
        {
            Third = new(ProviderKind.ChatCompletions, "https://third.invalid/v1", "third")
        });
        const string prompt = "/status\nCompare α and β in \"context\".";
        var savedSettings = File.ReadAllBytes(_profile.SettingsPath);
        File.WriteAllText(UsagePricing.FilePath(_profile),
            """{"models":{"first":{"input":2,"output":4},"combine":{"input":5,"output":6}}}""");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _respond = async (call, stream, charge, ct) =>
        {
            if (call.Options.Model != "combine")
            {
                if (_requests.Count == count) ready.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            charge(new(23, 8, 2));
            var text = $"""<think meta="internal">Hidden {call.Options.Model}</think>Reply {call.Options.Model} {Primary} {Secret}""";
            stream(text[..5]);
            stream(text[5..]);
            return new("assistant", text, Reasoning: "Hidden separate reasoning");
        };
        var task = RunAsync(prompt: prompt, preset: preset);
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(12), Token);
            Assert.Single(_reviews);
            Assert.Equal(count, _requests.Count);
            var active = Assert.Single(_host.Store.List());
            Assert.Empty(_host.Store.Messages(active.Id));
            Assert.True(_host.ChatInUse(active.Id));
        }
        finally { release.TrySetResult(); }
        var result = Assert.IsType<MixtureResult>(await task);
        Assert.True(result.Committed, result.Notice);
        Assert.Equal("Reply combine *** ***", result.Answer);
        var first = _reviews[0];
        var second = _reviews[1];
        Assert.Equal(["moa_advisors", "moa_aggregator"], _reviews.Select(r => r.ToolName));
        Assert.Contains("https://first.invalid/a/v1/chat/completions", first.Details);
        Assert.Contains("https://second.invalid/v1/messages", first.Details);
        Assert.Contains("https://combine.invalid/responses", second.Details);
        Assert.Contains(prompt, first.Details);
        Assert.DoesNotContain("Reply first", first.Details);
        Assert.Contains("Unpriced", first.Details);
        foreach (var review in _reviews)
        {
            Assert.Contains("Estimated cost", review.Details);
            Assert.Contains("~$", review.Details);
            Assert.DoesNotContain("Hidden", review.Details);
            Assert.DoesNotContain(Primary, review.Details);
            Assert.DoesNotContain(Secret, review.Details);
        }
        Assert.Equal(count + 1, _requests.Count);
        foreach (var call in _requests)
        {
            Assert.Empty(call.Tools);
            Assert.False(call.Options.AllowRequestRetries);
            Assert.Equal(2048, call.Options.MaxOutputTokens);
            Assert.Equal(call.Options.Model == "first" ? Secret : null, call.Options.ApiKey);
            if (call.Options.Model != "combine")
                Assert.Equal(new ChatMessage("user", prompt), Assert.Single(call.Messages));
        }
        var aggregate = _requests.Last();
        Assert.Equal("combine", aggregate.Options.Model);
        Assert.Equal(["system", "user"], aggregate.Messages.Select(m => m.Role));
        foreach (var message in aggregate.Messages) Assert.Contains(message.Content, second.Details);
        using var content = JsonDocument.Parse(aggregate.Messages[1].Content);
        Assert.Equal(prompt, content.RootElement.GetProperty("request").GetString());
        var texts = content.RootElement.GetProperty("references").EnumerateArray().Select(e => e.GetProperty("text").GetString());
        Assert.Equal(preset.Advisors().Select(route => $"Reply {route.Model} *** ***"), texts);
        var rows = _host.Store.Messages(result.SessionId);
        Assert.Equal(["user", "assistant"], rows.Select(m => m.Role));
        Assert.Equal([prompt, result.Answer], rows.Select(m => m.Content));
        Assert.All(rows, m => Assert.Null(m.Reasoning));
        Assert.Equal("everyday", _host.Store.Get(result.SessionId)!.Model);
        Assert.False(_host.ReviewProvider(result.SessionId).NeedsConfirmation);
        Assert.Equal(savedSettings, File.ReadAllBytes(_profile.SettingsPath));
        Assert.Equal(new TokenUsage(23 * (count + 1), 8 * (count + 1), 2 * (count + 1)), _host.Store.Usage().Totals);
        Assert.False(_host.ChatInUse(result.SessionId));
    }
}
