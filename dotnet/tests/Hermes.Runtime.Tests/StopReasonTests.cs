namespace Hermes.Runtime.Tests;

public sealed class StopReasonTests
{
    [Theory]
    [InlineData("LENGTH")]
    [InlineData("aborted")]
    [InlineData("insufficient_system_resource")]
    [InlineData("network-error")]
    [InlineData("network_error")]
    [InlineData("canceled")]
    public async Task IncompleteReplyCannotReplaceExistingContext(string stop)
    {
        using var wire = new ProviderFixture();
        wire.AddJson(System.Text.Json.JsonSerializer.Serialize(new
        {
            choices = new[] { new { finish_reason = stop, message = new { role = "assistant", content = "Partial checkpoint" } } }
        }));
        var provider = wire.Provider(ProviderKind.ChatCompletions);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            provider.SummarizeAsync("Build a checkpoint.", TestContext.Current.CancellationToken));
    }
}
