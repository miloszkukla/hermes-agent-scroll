using Hermes.Gateway;
using static Hermes.Server.Tests.ApiFixture;

namespace Hermes.Server.Tests;

public sealed class WorkspaceDelegationTests
{
    [Fact]
    public async Task ServerRefusesDelegationWithoutAnExplicitWorkspace()
    {
        await using var api = new ApiFixture();
        await Assert.ThrowsAsync<ArgumentException>(() => HermesApi.RunCoreAsync(api.Host, Key, 0, Token, allowDelegation: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyAnOptedInInteractiveOwnerOffersDelegation(bool enabled)
    {
        var workspace = Directory.CreateTempSubdirectory("HermesServerProject-");
        try
        {
            await using var api = new ApiFixture();
            await api.StartAsync(approvedWorkspace: workspace.FullName, allowDelegation: enabled);
            await api.SendAsync(HttpMethod.Post, "/v1/chat/completions", Chat("HTTP request"));
            Assert.Empty(Assert.Single(api.Provider.ToolLists));
            await using var client = new GatewayClient();
            await client.ConnectNativeAsync(api.Client.BaseAddress!, Key, Token);
            var chat = await client.CreateAsync(cancellationToken: Token);
            try
            {
                await client.SubmitAsync(chat.Id, "hold", cancellationToken: Token);
                await api.Provider.Paused.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
                var offered = api.Provider.ToolLists.Last().Select(tool => tool.Name).ToArray();
                Assert.Contains("read_file", offered);
                Assert.Equal(enabled, offered.Contains("delegate_task"));
                Assert.DoesNotContain(offered, name => name is "memory" or "session_search" or "terminal" or "cronjob_manage");
                Assert.DoesNotContain(api.Provider.Calls.Last(), message => message.Content.Contains("profile-private") ||
                    message.Content.Contains("profile-soul-private"));
            }
            finally { api.Provider.Release.TrySetResult(); }
        }
        finally { workspace.Delete(true); }
    }
}
