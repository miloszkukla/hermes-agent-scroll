using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData("owner")]
    [InlineData("operation")]
    [InlineData("host")]
    [InlineData("dispose")]
    public async Task McpPickerClosingTheOwnerInvalidatesAnOutstandingDecisionAndReleasesItsClaim(string mode)
    {
        SavePickerConfig();
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var host = new AgentHost(_profile);
        var chat = host.CreateInteractiveChat(workspace: _workspace);
        using var picker = await host.OpenMcpManagerAsync(chat.Id, _workspace, () => true, owner.Token);
        var row = picker.Inventory.Servers.Single(s => s.Enabled);
        TaskCompletionSource pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> late = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var save = picker.SetEnabledAsync(row, false, (_, _) =>
        {
            pending.TrySetResult();
            return late.Task;
        }, operation.Token);
        try
        {
            await pending.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.True(_host.ChatInUse(chat.Id));
            await Assert.ThrowsAsync<InvalidOperationException>(() => picker.SetEnabledAsync(row, false, Allow, Token));
            switch (mode)
            {
                case "owner": await owner.CancelAsync(); break;
                case "operation": await operation.CancelAsync(); break;
                case "host": host.Dispose(); break;
                case "dispose": picker.Dispose(); break;
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => save.WaitAsync(TimeSpan.FromSeconds(5), Token));
            Assert.False(_host.ChatInUse(chat.Id));
        }
        finally { late.TrySetResult(true); }
        Assert.Equal(McpConfig, File.ReadAllText(McpPath));
    }

    [Theory]
    [InlineData("group")]
    [InlineData("global")]
    [InlineData("disabled")]
    [InlineData("duplicate-profile")]
    public async Task McpPickerInventoryAloneCannotStartAMaskedServer(string mode)
    {
        var before = mode == "global" ? McpConfig.Replace("\"enabled\": true", "\"enabled\": false") : McpConfig;
        SavePickerConfig(before);
        if (mode == "group") _host.Configure(_host.Settings with { DisabledToolsets = Toolset.Mcp });
        using var other = await OpenPicker();
        using var picker = await OpenPicker();
        var target = (mode == "duplicate-profile" ? other : picker).Inventory.Servers.Single(s => s.Name ==
            (mode == "disabled" ? "catalog" : "notes"));
        int reviews = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => picker.ProbeAsync(target, (_, _) =>
        {
            reviews++;
            return Task.FromResult(false);
        }, Token));
        Assert.Equal(0, reviews);
        Assert.Equal(before, File.ReadAllText(McpPath));
        Assert.Empty(_routes);
    }

    [Theory]
    [InlineData("generation")]
    [InlineData("peer")]
    [InlineData("active")]
    [InlineData("deleted")]
    [InlineData("replaced")]
    public async Task McpPickerAStaleApprovalNeverStartsTheProcess(string change)
    {
        var json = StartPickerFixture();
        bool active = true;
        using var picker = await OpenPicker(current: () => active);
        var server = picker.Inventory.Servers.Single(s => s.Name == "peer");
        int reviews = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => picker.ProbeAsync(server, (_, _) =>
        {
            reviews++;
            switch (change)
            {
                case "generation": active = false; break;
                case "peer": SavePickerConfig(json.Replace("Hermes.Mcp.Fixture", "Other.Fixture")); break;
                case "active": _host.ConfigureTemporary(_host.Settings with { Access = AccessMode.ReadOnly }); break;
                case "deleted": File.Delete(McpPath); break;
                case "replaced": SavePickerConfig(json); break;
            }
            return Task.FromResult(true);
        }, Token));
        Assert.Equal(1, reviews);
        Assert.False(File.Exists(McpPeerLog));
        Assert.Empty(_routes);
    }
}
