using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class MixtureExecutionTests
{
    [Theory]
    [InlineData("tool", false)]
    [InlineData("tool", true)]
    [InlineData("attachment", false)]
    [InlineData("attachment", true)]
    [InlineData("role", false)]
    [InlineData("empty", true)]
    [InlineData("thinking", false)]
    [InlineData("thinking", true)]
    [InlineData("channel", false)]
    [InlineData("channel", true)]
    [InlineData("open-tag", false)]
    [InlineData("open-tag", true)]
    [InlineData("oversized", false)]
    [InlineData("unicode", true)]
    [InlineData("partial", false)]
    [InlineData("partial", true)]
    [InlineData("error", false)]
    [InlineData("error", true)]
    [InlineData("control", false)]
    [InlineData("wrong-stream", true)]
    [InlineData("duplicate-usage", false)]
    [InlineData("duplicate-usage", true)]
    public async Task RefusesAnyInvalidResponseWithoutPublishingOrRetrying(string issue, bool final)
    {
        _respond = (request, stream, charge, token) =>
        {
            if (request.Options.Model != (final ? "combine" : "first")) return Success(request, stream, charge, token);
            charge(new(12, 4, 2));
            if (issue == "partial")
            {
                stream("Private partial text");
                throw new HttpRequestException("Private " + Secret);
            }
            if (issue == "duplicate-usage") charge(new(100, 100));
            if (issue == "wrong-stream") stream("different");
            return Task.FromResult<ChatMessage>(issue switch
            {
                "tool" => new("assistant", "Private answer", [new("id", "read_file", "{}")]),
                "attachment" => new("assistant", "Private answer", Attachments: [new("secret", "text/plain", "QQ==")]),
                "role" => new("system", "Private answer"),
                "empty" => new("assistant", ""),
                "thinking" => new("assistant", "<analysis more=\"x\">Private analysis"),
                "open-tag" => new("assistant", "<think meta=\"private\">Hidden"),
                "channel" => new("assistant", "<|channel|>analysis<|message|>Hidden"),
                "oversized" => new("assistant", new string('A', 12289)),
                "unicode" => new("assistant", new string('日', 4097)),
                "control" => new("assistant", "\u001b[0mPrivate"),
                "error" => new("assistant", "Private provider error", IsError: true),
                _ => new("assistant", "Private answer")
            });
        };
        var result = Assert.IsType<MixtureResult>(await RunAsync());
        Assert.False(result.Committed);
        Assert.Null(result.Answer);
        Assert.DoesNotContain("Private", result.Notice);
        Assert.DoesNotContain(Secret, result.Notice);
        Assert.All(_reviews, review => Assert.DoesNotContain("Private", review.Details));
        int count = final ? 3 : 2;
        Assert.Equal(count, _requests.Count);
        Assert.Equal(count - 1, _reviews.Count);
        Assert.Empty(_host.Store.Messages(result.SessionId));
        var receipt = Assert.Single(_host.Store.Mixtures(result.SessionId));
        Assert.Equal(MixtureStatus.Failed, receipt.Status);
        Assert.Single(receipt.Requests, r => r.Status == MixtureRequestStatus.Failed);
        Assert.Equal(new TokenUsage(12 * count, 4 * count, 2 * count), _host.Store.Usage().Totals);
        Assert.Equal(count, _host.Store.Usage().Requests);
        Assert.Equal(0, _host.Store.Usage().UnknownUsageRequests);
    }

    [Fact]
    public async Task UsesTheSingleAttemptHttpPathAndBillsPartialErrorsWithoutLeakingTheBody()
    {
        var requests = new ConcurrentBag<Uri>();
        using var client = new HttpClient(new MixtureHttp(requests));
        using var host = new AgentHost(_profile, options => new HttpChatProvider(client, options));
        var result = await host.RunMixtureAsync(null, null, null, "private request", host.Mixtures.Read()!, Approve, Token);
        Assert.NotNull(result);
        Assert.False(result.Committed);
        Assert.Empty(host.Store.Messages(result.SessionId));
        Assert.DoesNotContain(Secret, result.Notice);
        Assert.Single(_reviews);
        Assert.Equal(2, requests.Count);
        Assert.Equal(2, requests.Distinct().Count());
        var usage = host.Store.Usage();
        Assert.Equal(2, usage.Requests);
        Assert.Equal(1, usage.UnknownUsageRequests);
        Assert.Equal(new TokenUsage(11, 3), usage.Totals);
    }

    private sealed class MixtureHttp(ConcurrentBag<Uri> requests) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            requests.Add(request.RequestUri!);
            var answer = request.RequestUri!.Host == "first.invalid" ?
                """{"error":{"message":"private-advisor-token"},"usage":{"prompt_tokens":11,"completion_tokens":3}}""" :
                """{"error":{"message":"private-advisor-token"}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent(answer, Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public async Task UnknownUsageDoesNotCreateFakeZeroTokenMeasurements()
    {
        _respond = (call, _, _, _) => Task.FromResult(new ChatMessage("assistant", "Unknown " + call.Options.Model));
        var result = Assert.IsType<MixtureResult>(await RunAsync());
        Assert.True(result.Committed, result.Notice);
        var usage = _host.Store.Usage();
        Assert.Equal(3, usage.Requests);
        Assert.Equal(3, usage.UnknownUsageRequests);
        Assert.Equal(new TokenUsage(0, 0), usage.Totals);
        Assert.All(Assert.Single(_host.Store.Mixtures(result.SessionId)).Requests, r => Assert.Null(r.Usage));
    }

    [Fact]
    public async Task OversizeCombinedContentStopsBeforeAnotherDecision()
    {
        _host.ConfigureTemporary(_host.Settings with { ContextWindow = 4096, OutputTokens = 1999 }, Primary);
        _respond = (_, _, _, _) => Task.FromResult(new ChatMessage("assistant", new string('x', 12000)));
        var result = Assert.IsType<MixtureResult>(await RunAsync());
        Assert.False(result.Committed);
        Assert.Single(_reviews);
        Assert.Equal(2, _requests.Count);
        Assert.Empty(_host.Store.Messages(result.SessionId));
    }
}
