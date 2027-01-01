using System.Net;
using System.Text;
using Hermes.Core;

namespace Hermes.Runtime.Tests;

public sealed partial class DraftTransportTests
{
    [Theory]
    [InlineData("partial")]
    [InlineData("null")]
    [InlineData("negative")]
    [InlineData("conflict")]
    [InlineData("alias")]
    [InlineData("total")]
    [InlineData("duplicate")]
    [InlineData("tier")]
    [InlineData("cache")]
    [InlineData("overflow")]
    [InlineData("tier-change")]
    [InlineData("nonterminal")]
    public async Task PartialOrConflictingCountersCannotSettleOrReturnText(string issue)
    {
        using var fixture = new ProviderFixture();
        var body = Chunk(Contract) + Stop();
        body += issue switch
        {
            "partial" => Billing(new { prompt_tokens = 12 }),
            "null" => Billing(new { prompt_tokens = 12, completion_tokens = (int?)null }),
            "negative" => Billing(new { input_tokens = -1, output_tokens = 3 }),
            "conflict" => Billing(Counters) + Billing(new { input_tokens = 11, output_tokens = 4 }),
            "alias" => Billing(new { input_tokens = 3, prompt_tokens = 5, output_tokens = 1 }),
            "total" => Billing(new { input_tokens = 12, output_tokens = 4, total_tokens = 17 }),
            "duplicate" => Billing(ChatCounters).Replace("\"usage\":", "\"usage\":{},\"usage\":"),
            "tier" => Billing(new { input_tokens = 0, output_tokens = 0, service_tier = Private }),
            "cache" => Billing(new { input_tokens = 3, output_tokens = 1, cached_tokens = 4 }),
            "overflow" => Billing(new { input_tokens = long.MaxValue, output_tokens = 9 }),
            "tier-change" => Billing(new { input_tokens = 4, output_tokens = 2, service_tier = "fast" })
                + Billing(new { input_tokens = 4, output_tokens = 2, service_tier = "standard" }),
            _ => ""
        };
        if (issue == "nonterminal")
            body = Event(new { choices = new[] { new { delta = new { content = Contract } } }, usage = Counters }) + Stop();
        fixture.AddStream(body + Done);
        await Refused(fixture, ProviderKind.ChatCompletions, Unknown);
    }

    [Theory]
    [InlineData("same-size")]
    [InlineData("phase")]
    [InlineData("reasoning")]
    [InlineData("tool")]
    [InlineData("extra")]
    [InlineData("item")]
    [InlineData("incomplete")]
    [InlineData("status")]
    [InlineData("tail")]
    [InlineData("unfinished")]
    [InlineData("event")]
    [InlineData("failed")]
    public async Task ResponsesRequireAnExactSingleTerminalSnapshot(string issue)
    {
        using var fixture = new ProviderFixture();
        string changed = Contract.Replace("Prêt", "Tard");
        Assert.Equal(Contract.Length, changed.Length);
        string delta = Event(new { type = "response.output_text.delta", item_id = "m", delta = Contract });
        string finish = Completed(Contract);
        string stream = issue switch
        {
            "same-size" => delta + Completed(changed),
            "phase" => delta + finish.Replace("final_answer", "commentary"),
            "reasoning" => Event(new { type = "response.reasoning.delta", delta = Private }) + finish,
            "tool" => Event(new { type = "response.function_call_arguments.delta", delta = Private }) + finish,
            "extra" => delta + Event(new { type = "response.completed", response = new
                { status = "completed", usage = Counters, output = new[] { Message(Contract), Message(Contract) } } }),
            "item" => delta + finish.Replace("\"id\":\"m\"", "\"id\":\"other\""),
            "incomplete" => delta + finish.Replace("response.completed", "response.incomplete"),
            "status" => delta + finish.Replace("\"status\":\"completed\"", "\"status\":\"in_progress\""),
            "tail" => finish + delta,
            "unfinished" => Event(new { type = "response.content_part.added", part = Part("") }) + delta + finish,
            "event" => delta + finish.Replace("event: response.completed", "event: response.failed"),
            _ => delta + finish.Replace("response.completed", "response.failed")
        };
        fixture.AddStream(stream);
        await Refused(fixture, ProviderKind.Responses, Charge);
    }

    [Theory]
    [InlineData("reasoning")]
    [InlineData("commentary")]
    [InlineData("tool")]
    [InlineData("length")]
    [InlineData("choice")]
    [InlineData("snapshot")]
    [InlineData("tail")]
    [InlineData("no-stop")]
    [InlineData("no-done")]
    [InlineData("error")]
    [InlineData("hidden-count")]
    public async Task ChatRejectsHiddenOrUnconfirmedOutputButChargesTerminalUsage(string issue)
    {
        using var fixture = new ProviderFixture();
        var chunk = Chunk(Contract);
        var full = chunk + Stop() + Billing(ChatCounters);
        string stream = issue switch
        {
            "reasoning" => full.Replace("\"content\":", "\"reasoning_content\":\"secret\",\"content\":") + Done,
            "commentary" => full.Replace("\"content\":", "\"phase\":\"commentary\",\"content\":") + Done,
            "tool" => full.Replace("\"content\":", "\"tool_calls\":[{}],\"content\":") + Done,
            "length" => chunk + Stop("length") + Billing(ChatCounters) + Done,
            "choice" => full.Replace("\"index\":0", "\"index\":1") + Done,
            "snapshot" => chunk + Event(new { choices = new[] { new { finish_reason = "stop",
                message = new { content = Contract.Replace("Prêt", "Tard") } } } }) + Billing(ChatCounters) + Done,
            "tail" => full + Done + Chunk(Private),
            "no-stop" => chunk + Billing(ChatCounters) + Done,
            "no-done" => full,
            "hidden-count" => chunk + Stop() + Billing(new
            {
                prompt_tokens = 12, completion_tokens = 4, cached_tokens = 3,
                completion_tokens_details = new { reasoning_tokens = 1 }
            }) + Done,
            _ => chunk + Event(new { error = new { message = Private }, usage = Counters })
        };
        fixture.AddStream(stream);
        await Refused(fixture, ProviderKind.ChatCompletions, Charge);
    }

    [Theory]
    [InlineData("thinking", false)]
    [InlineData("tool", false)]
    [InlineData("ordering", false)]
    [InlineData("stop", false)]
    [InlineData("truncated", false)]
    [InlineData("initial-only", true)]
    [InlineData("decrease", true)]
    [InlineData("mismatch", true)]
    public async Task AnthropicRequiresOneClosedVisibleBlockAndConsistentFinalCounters(string issue, bool unknown)
    {
        using var fixture = new ProviderFixture();
        string stream = Streamed(ProviderKind.Anthropic);
        stream = issue switch
        {
            "thinking" => stream.Replace("text_delta", "thinking_delta"),
            "tool" => stream.Replace("text_delta", "input_json_delta"),
            "ordering" => stream.Replace("\"index\":0", "\"index\":1"),
            "stop" => stream.Replace("end_turn", "max_tokens"),
            "truncated" => stream[..stream.IndexOf("event: message_stop", StringComparison.Ordinal)],
            "initial-only" => stream.Replace("\"usage\":{\"output_tokens\":4}", "\"usage\":null"),
            "decrease" => stream.Replace("\"output_tokens\":4", "\"output_tokens\":0"),
            _ => stream.Replace("\"output_tokens\":4", "\"input_tokens\":8,\"output_tokens\":4")
        };
        fixture.AddStream(stream);
        await Refused(fixture, ProviderKind.Anthropic, unknown ? Unknown : Charge);
    }

    [Theory]
    [InlineData(ProviderKind.Anthropic)]
    [InlineData(ProviderKind.Responses)]
    [InlineData(ProviderKind.ChatCompletions)]
    public async Task AbsenceOfUsageKeepsUnknownReceipt(ProviderKind kind)
    {
        using var fixture = new ProviderFixture();
        fixture.AddJson(ProviderFixture.Reply(kind));
        List<TokenUsage> reports = [];
        Assert.Equal("All done", await SendAsync(fixture, kind, reports.Add));
        Assert.Equal(Unknown, Assert.Single(reports));
    }

    [Fact]
    public async Task ExplicitZeroesAreConfirmedAndCarriedWithTheReportedTier()
    {
        using var fixture = new ProviderFixture();
        fixture.AddStream(Chunk(Contract) + Stop() +
            Billing(new { prompt_tokens = 0, completion_tokens = 0, service_tier = "standard" }) + Done);
        List<TokenUsage> reports = [];
        Assert.Equal(Contract, await SendAsync(fixture, ProviderKind.ChatCompletions, reports.Add));
        Assert.Equal(new TokenUsage(0, 0) { Tier = new("normal", "standard") }, Assert.Single(reports));
    }

    [Fact]
    public async Task BoundedBodyCannotSmuggleExtraUnconfirmedText()
    {
        using var fixture = new ProviderFixture();
        fixture.AddJson(Standalone(ProviderKind.ChatCompletions) + new string(' ', 2 * 1024 * 1024));
        await Refused(fixture, ProviderKind.ChatCompletions, Unknown);
    }

    [Fact]
    public async Task CancellationAfterDispatchSettlesOnce()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var handler = new Cancelled(stop);
        List<TokenUsage> reports = [];
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SendAsync(handler, ProviderKind.ChatCompletions, reports.Add, token: stop.Token));
        Assert.Equal(1, handler.Calls);
        Assert.Equal(Unknown, Assert.Single(reports));
    }

    private sealed class Cancelled(CancellationTokenSource stop) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            stop.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(token);
        }
    }
}
