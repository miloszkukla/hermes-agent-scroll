using Hermes.Runtime;

namespace Hermes.Cli.Tests;

public sealed class SessionModelTests
{
    [Fact]
    public async Task ReviewingAndConfirmingAMoveDoesNotContactEitherService()
    {
        using var f = new CliFixture();
        var chat = await f.Ok("-z", "Old context", "--json");
        var id = chat.Json.GetProperty("session_id").GetString()!;
        await f.Ok("setup", "--base-url", "http://localhost:9020/inference", "--protocol", "responses", "--model", "new");
        var blocked = await f.Run("-r", id, "-z", "Do not forward", "--model", "new", "--yes");
        Assert.NotEqual(0, blocked.Code);
        Assert.Contains("provider", blocked.Error, StringComparison.OrdinalIgnoreCase);
        var review = await f.Ok("sessions", "model", id, "--json");
        Assert.True(review.Json.GetProperty("needsConfirmation").GetBoolean());
        Assert.Contains("localhost:9020", review.Out);
        Assert.NotEqual(0, (await f.Run("sessions", "model", id, "--model", "other")).Code);
        await f.Ok("sessions", "model", id, "--model", "other", "--yes");
        Assert.Single(f.Requests);
        await f.Ok("-r", id, "-z", "New message");
        Assert.Equal(2, f.Requests.Count);
        Assert.Equal(ProviderKind.Responses, f.Requests.Last().Options.Kind);
        Assert.Equal("other", f.Requests.Last().Options.Model);
        Assert.Contains(f.Requests.Last().Messages, m => m.Content == "Old context");
        Assert.DoesNotContain(f.Requests.Last().Messages, m => m.Content == "Do not forward");
    }
}
