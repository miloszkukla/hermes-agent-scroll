using Hermes.Application;
using Hermes.Gateway;
using static Hermes.Server.Tests.ApiFixture;

namespace Hermes.Server.Tests;

public sealed class WorkspaceBackgroundTests
{
    [Theory]
    [InlineData("no-workspace")]
    [InlineData("no-files")]
    [InlineData("ssh")]
    [InlineData("docker")]
    [InlineData("profile")]
    public async Task ServerRefusesUnsafeOrMissingProjectsBeforeListening(string condition)
    {
        await using var api = new ApiFixture();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var project = Directory.CreateTempSubdirectory("HermesServerProject-");
        try
        {
            var settings = api.Host.Settings;
            api.Host.Configure(condition switch
            {
                "ssh" => settings with { Ssh = new("example.invalid", "test") },
                "docker" => settings with { Docker = new("alpine") },
                "no-files" => settings with { DisabledToolsets = Toolset.Files },
                _ => settings
            });
            string? workspace = condition switch
            {
                "no-workspace" => null,
                "profile" => api.Host.Profile.Home,
                _ => project.FullName
            };
            await Assert.ThrowsAsync<ArgumentException>(() => HermesApi.RunAsync(api.Host, Key, 0,
                limit.Token, workspace, allowBackground: true));
            Assert.Empty(api.Provider.Calls);
        }
        finally { project.Delete(true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WorkspaceFlagIsSeparateFromDelegationAndNeverAddsToolsToHttp(bool background, bool delegation)
    {
        var workspace = Directory.CreateTempSubdirectory("HermesServerProject-");
        try
        {
            await using var api = new ApiFixture();
            await api.StartAsync(approvedWorkspace: workspace.FullName, allowDelegation: delegation, allowBackground: background);
            await api.SendAsync(HttpMethod.Post, "/v1/chat/completions", Chat("HTTP request"));
            Assert.Empty(Assert.Single(api.Provider.ToolLists));
            await using var client = new GatewayClient();
            await client.ConnectNativeAsync(api.Client.BaseAddress!, Key, Token);
            var runtime = await client.RequestAsync("runtime.describe", new { }, Token);
            var capabilities = runtime.GetProperty("capabilities").EnumerateArray().Select(item => item.GetString()).ToArray();
            Assert.Equal(background, capabilities.Contains("dotnet-session-background-v1"));
            Assert.Equal(background, capabilities.Contains("dotnet-session-review-v1"));
            Assert.Equal(delegation, capabilities.Contains("dotnet-session-subagents-v1"));
            var session = await client.CreateAsync(cancellationToken: Token);
            var request = new { session_id = session.Id, text = "read the project" };
            if (!background)
            {
                var refusal = await Assert.ThrowsAsync<GatewayRpcException>(() => client.RequestAsync("prompt.background", request, Token));
                Assert.Equal("unknown_method", refusal.Message);
                Assert.Single(api.Provider.Calls);
                return;
            }
            api.Provider.PauseWhen = _ => true;
            try
            {
                var ack = await client.RequestAsync("prompt.background", request, Token);
                Assert.Equal("background", ack.GetProperty("mode").GetString());
                await api.Provider.Paused.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
                Assert.Equal(["read_file", "search_files"], api.Provider.ToolLists.Last().Select(tool => tool.Name).Order());
                Assert.DoesNotContain(api.Provider.Calls.Last(), message => message.Content.Contains("profile-private") ||
                    message.Content.Contains("profile-soul-private"));
                Assert.Empty(api.Host.Store.Messages(session.Id));
            }
            finally { api.Provider.Release.TrySetResult(); }
        }
        finally { workspace.Delete(true); }
    }
}
