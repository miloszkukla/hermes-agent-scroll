using Hermes.Core;
using Hermes.Mcp;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private const string McpConfig = """
        {
          "enabled": true,
          "mcp_servers": {
            "notes": {
              "enabled": true,
              "command": "private-notes-fixture",
              "env": { "FIXTURE": "private-value" },
              "tools": { "include": "read_*", "prompts": true }
            },
            "catalog": { "enabled": false, "url": "https://private-catalog.invalid/mcp" }
          }
        }
        """;
    private string McpPath => Path.Join(_profile.Home, "mcp.json");
    private Task<McpManager> OpenPicker(string? id = null, Func<bool>? current = null) =>
        _host.OpenMcpManagerAsync(id, _workspace, current ?? (() => true), Token);
    private void SavePickerConfig(string json = McpConfig) => Profile.WriteAtomic(McpPath, json);

    [Fact]
    public async Task McpPickerEmptyProfileRemainsEmptyAfterPassiveInspection()
    {
        Assert.Equal(ToolControlKind.ManageMcp, ToolControlCommand.Parse(" /Mcp  MANAGE ").Kind);
        Assert.True(ToolControlCommand.Parse("/mcp manage").ChangesPolicy);
        Assert.Throws<ArgumentException>(() => ToolControlCommand.Parse("/mcp manage --yes"));
        using var picker = await OpenPicker();
        Assert.Empty(picker.Inventory.Servers);
        Assert.False(File.Exists(McpPath));
        Assert.Empty(_routes);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task McpPickerToggleOnlyTheSelectedFlagAfterSpecificConsent(bool enable, bool accept)
    {
        SavePickerConfig();
        var chat = _host.CreateInteractiveChat(workspace: _workspace);
        using var picker = await OpenPicker(chat.Id);
        Assert.True(_host.ChatInUse(chat.Id));
        Assert.True(picker.GroupEnabled && picker.Inventory.Enabled);
        var row = Assert.Single(picker.Inventory.Servers, s => s.Enabled != enable);
        int reviews = 0;
        var saved = await picker.SetEnabledAsync(row, enable, (request, _) =>
        {
            reviews++;
            Assert.Equal("mcp_policy", request.ToolName);
            Assert.StartsWith($"Profile   default\nServer   {row.Name}\n", request.Details);
            Assert.DoesNotContain("private-", request.Details);
            Assert.Contains("future turns", request.Details);
            Assert.Equal(McpConfig, File.ReadAllText(McpPath));
            Assert.Throws<IOException>(() => _host.ClaimSelected(chat.Id));
            return Task.FromResult(accept);
        }, Token);
        Assert.Equal(1, reviews);
        Assert.Equal(accept, saved);
        string expected = !accept ? McpConfig : enable
            ? McpConfig.Replace("\"enabled\": false", "\"enabled\": true")
            : McpConfig.Replace("\"enabled\": true,\n      \"command\"", "\"enabled\": false,\n      \"command\"");
        Assert.Equal(expected, File.ReadAllText(McpPath));
        await Assert.ThrowsAsync<InvalidOperationException>(() => picker.SetEnabledAsync(row, !enable, Allow, Token));
        Assert.False(_host.ChatInUse(chat.Id));
        Assert.Empty(_routes);
        Assert.Empty(_host.Store.Messages(chat.Id));
    }

    [Theory]
    [InlineData("client")]
    [InlineData("api")]
    [InlineData("pause")]
    [InlineData("view")]
    [InlineData("disk")]
    [InlineData("new-file")]
    [InlineData("same-bytes")]
    [InlineData("archive")]
    [InlineData("secret")]
    [InlineData("other-picker")]
    public async Task McpPickerInvalidatesConsentWhenItsContextChanges(string change)
    {
        SavePickerConfig();
        var chat = _host.CreateInteractiveChat(workspace: _workspace);
        bool here = true;
        using var picker = await OpenPicker(chat.Id, () => here);
        var server = picker.Inventory.Servers.Single(s => s.Enabled);
        string expected = McpConfig;
        int reviews = 0;
        IDisposable? api = null;
        try
        {
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => picker.SetEnabledAsync(server, false, async (_, ct) =>
            {
                reviews++;
                switch (change)
                {
                    case "client": _host.ConfigureTemporary(_host.Settings with { Model = "other" }); break;
                    case "api": api = _host.PinApiSettings(_host.Settings, ["fixture-key"]); break;
                    case "pause": _host.Pause.Engage(); break;
                    case "view": here = false; break;
                    case "disk": _profile.Save(_profile.Load() with { Model = "other" }); break;
                    case "new-file": SavePickerConfig(expected = McpConfig + "\n"); break;
                    case "same-bytes": SavePickerConfig(); break;
                    case "archive": _host.Store.Archive(chat.Id, true); break;
                    case "secret": _host.ConfigureTemporary(_host.Settings, "notes"); break;
                    case "other-picker":
                        using (var other = await OpenPicker())
                        {
                            var second = other.Inventory.Servers.Single(s => !s.Enabled);
                            Assert.True(await other.SetEnabledAsync(second, true, Allow, ct));
                            expected = McpConfig.Replace("\"enabled\": false", "\"enabled\": true");
                        }
                        break;
                }
                return true;
            }, Token));
        }
        finally { api?.Dispose(); }
        Assert.Equal(1, reviews);
        Assert.Equal(expected, File.ReadAllText(McpPath));
        Assert.False(_host.ChatInUse(chat.Id));
        Assert.Empty(_routes);
    }

    [Theory]
    [InlineData("readonly")]
    [InlineData("chat")]
    [InlineData("busy")]
    [InlineData("stale")]
    [InlineData("blocked")]
    [InlineData("hidden")]
    [InlineData("secret")]
    [InlineData("workspace")]
    public async Task McpPickerRejectsIneligibleAndUnverifiableContexts(string mode)
    {
        var chat = _host.CreateInteractiveChat(workspace: _workspace);
        SavePickerConfig();
        using var held = mode == "busy" ? _host.ClaimSelected(chat.Id) : null;
        switch (mode)
        {
            case "readonly": _host.ConfigureTemporary(_host.Settings with { Access = AccessMode.ReadOnly }); break;
            case "chat": _host.Configure(_host.Settings with { Access = AccessMode.Chat }); break;
            case "stale": _profile.Save(_profile.Load() with { Model = "another" }); break;
            case "blocked": _host.Pause.Engage(); break;
            case "hidden": SavePickerConfig(McpConfig.Replace("notes", "notes\u202e")); break;
            case "secret": _host.ConfigureTemporary(_host.Settings, "notes"); break;
        }
        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            _host.OpenMcpManagerAsync(chat.Id, mode == "workspace" ? null : _workspace, () => true, Token));
        Assert.DoesNotContain("private-", error.ToString());
        Assert.Empty(_routes);
        Assert.Equal(held != null, _host.ChatInUse(chat.Id));
    }
}
