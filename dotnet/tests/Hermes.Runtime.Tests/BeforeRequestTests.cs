using System.Net;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed class BeforeRequestTests
{
    [Theory]
    [InlineData(ProviderKind.ChatCompletions)]
    [InlineData(ProviderKind.Anthropic)]
    [InlineData(ProviderKind.Responses)]
    public async Task BeforeRequestAwaitsAuthorityAfterSerializationOnEveryDispatch(ProviderKind kind)
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        var token = TestContext.Current.CancellationToken;
        fixture.AddJson(Reply(kind));
        fixture.AddJson(Reply(kind));
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int checks = 0;
        var provider = new HttpChatProvider(client, new(kind, "https://provider.invalid/v1", "fixture")
        {
            BeforeRequestAsync = async ct =>
            {
                if (++checks > 1) throw new InvalidOperationException("Stale authority");
                pending.TrySetResult();
                await confirm.Task.WaitAsync(ct);
            }
        });
        var first = provider.CompleteAsync(Prompt, Tools, _ => { }, cancellationToken: token);
        await pending.Task.WaitAsync(token);
        Assert.Empty(fixture.Requests);
        confirm.SetResult();
        Assert.Equal("All done", (await first).Content);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.CompleteAsync(Prompt, Tools, _ => { }, cancellationToken: token));
        Assert.Equal("Stale authority", error.Message);
        Assert.Equal(2, checks);
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task BeforeRequestDenialBetweenStreamOptionAttemptsPreventsTheSecondRequest()
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        fixture.AddJson("""{"error":{"message":"unsupported stream_options"}}""", HttpStatusCode.BadRequest);
        fixture.AddJson(Reply(ProviderKind.ChatCompletions));
        int checks = 0;
        var provider = new HttpChatProvider(client, new(ProviderKind.ChatCompletions, "https://provider.invalid/v1", "fixture")
        {
            BeforeRequestAsync = _ => ++checks == 1 ? Task.CompletedTask : throw new InvalidOperationException("Stale")
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.CompleteAsync(Prompt, Tools, _ => { }, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(2, checks);
        Assert.Single(fixture.Requests);
    }
}
