using Hermes.Code;
using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData(AccessMode.Chat)]
    [InlineData(AccessMode.ReadOnly)]
    [InlineData(AccessMode.Ask)]
    public async Task ToolPreviewMatchesTheInteractiveTurnWithoutStartingServices(AccessMode mode)
    {
        _host.Configure(_host.Settings with
        {
            Access = mode, Code = new CodeOptions(Path.Combine(_root.FullName, "python.exe")),
            DisabledToolsets = Toolset.Mcp | Toolset.Memory
        });
        File.WriteAllText(Path.Combine(_profile.Home, "web.json"), """{"enabled":true,"browser_enabled":true}""");
        File.WriteAllText(Path.Combine(_profile.Home, "a2a.json"),
            """{"peers":[{"name":"editor","url":"https://editor.example.invalid","capabilities":["review"]}]}""");
        var preview = await _host.DescribeToolsAsync(_workspace, Token);
        Assert.Empty(_provider.Requests);
        Assert.Empty(_host.Store.List());
        var chat = _host.CreateChat(workspace: _workspace);
        await _host.SendAsync(chat.Id, "One", new(Approve: Allow, Ask: (_, _) => Task.FromResult<string?>(null)),
            cancellationToken: Token);
        var tools = Assert.Single(_provider.Requests).Tools;
        Assert.Equal(preview.Select(d => d.Name), tools);
        Assert.Equal(mode == AccessMode.Ask, tools.Contains("web_extract"));
        Assert.Equal(mode == AccessMode.Ask, tools.Contains("a2a_list"));
        Assert.Equal(mode == AccessMode.Ask, tools.Contains("execute_code"));
        Assert.DoesNotContain("memory", tools);
        Assert.Equal(tools.Length, tools.Distinct().Count());
    }

    [Fact]
    public async Task OutboundPeersRequireProfileConfigurationInteractiveModeAndApproval()
    {
        var chat = _host.CreateChat();
        await _host.SendAsync(chat.Id, "One", new(Approve: Allow), cancellationToken: Token);
        Assert.DoesNotContain(_provider.Requests.Last().Tools, s => s.StartsWith("a2a_"));
        File.WriteAllText(Path.Combine(_profile.Home, "a2a.json"),
            """{"peers":[{"name":"editor","url":"https://editor.example.invalid","capabilities":["review"]}]}""");
        int asks = 0;
        RequestTool("a2a_call", """{"agent":"editor","message":"Review the abstract."}""");
        await _host.SendAsync(chat.Id, "Two", new(Approve: (request, _) =>
        {
            asks++;
            Assert.Contains("Review the abstract.", request.Details);
            return Task.FromResult(false);
        }), cancellationToken: Token);
        var tools = _provider.Requests.Last().Tools;
        Assert.Single(tools, s => s == "a2a_call");
        Assert.Equal(5, tools.Count(s => s.StartsWith("a2a_")));
        Assert.Equal(1, asks);
        Assert.True(_host.Store.Messages(chat.Id)[^2].IsError);
        _provider.Respond = (_, _) => Task.FromResult(new ChatMessage("assistant", "Done."));
        await _host.SendAsync(chat.Id, "Batch", new(Approve: Allow), cancellationToken: Token, unattended: true);
        Assert.DoesNotContain(_provider.Requests.Last().Tools, s => s.StartsWith("a2a_"));
        _host.Configure(_host.Settings with { DisabledToolsets = Toolset.A2A });
        await _host.SendAsync(chat.Id, "Three", new(Approve: Allow), cancellationToken: Token);
        Assert.DoesNotContain(_provider.Requests.Last().Tools, s => s.StartsWith("a2a_"));
    }

    [Fact]
    public async Task PythonRequiresExplicitLocalProjectTerminalAndAskMode()
    {
        var chat = _host.CreateChat(workspace: _workspace);
        var none = _host.CreateChat();
        async Task<bool> Offered(string id, bool unattended = false, bool restricted = false)
        {
            await _host.SendAsync(id, "Test", new(Approve: Allow), cancellationToken: Token, unattended: unattended,
                workspaceOnly: restricted, expectedWorkspace: restricted ? _workspace : null);
            return _provider.Requests.Last().Tools.Contains("execute_code");
        }
        Assert.False(await Offered(chat.Id));
        var config = _host.Settings with { Code = new CodeOptions(Path.Combine(_root.FullName, "python.exe"), 7, 3) };
        _host.Configure(config);
        Assert.Equal(config.Code, _profile.Load().Code);
        Assert.True(await Offered(chat.Id));
        Assert.False(await Offered(none.Id));
        Assert.False(await Offered(chat.Id, unattended: true));
        Assert.False(await Offered(chat.Id, restricted: true));
        await _host.SendAsync(chat.Id, "No approval handler", cancellationToken: Token);
        Assert.DoesNotContain("execute_code", _provider.Requests.Last().Tools);
        foreach (var other in new[]
        {
            config with { Access = AccessMode.ReadOnly }, config with { Access = AccessMode.Chat },
            config with { Docker = new DockerTerminalOptions("alpine") },
            config with { DisabledToolsets = Toolset.Terminal }
        })
        {
            _host.Configure(other);
            Assert.False(await Offered(chat.Id));
        }
    }

    [Fact]
    public async Task PythonCallbacksUseOnlyTheApprovedWorkspaceWithRealToolReceipts()
    {
        const string executable = "/usr/bin/python3";
        if (!OperatingSystem.IsLinux() || !File.Exists(executable)) return;
        File.WriteAllText(Path.Combine(_workspace, "notes.md"), "Check local calls.");
        _host.Configure(_host.Settings with { Code = new CodeOptions(executable, 15, 2) });
        var chat = _host.CreateChat(workspace: _workspace);
        RequestTool("execute_code", """{"code":"from hermes_tools import read_file\nprint(read_file('notes.md')['content'])"}""");
        int reviews = 0;
        await _host.SendAsync(chat.Id, "Read", new(Approve: (approval, _) =>
        {
            Assert.Equal("execute_code", approval.ToolName);
            Assert.Contains("read_file('notes.md')", approval.Details);
            reviews++;
            return Task.FromResult(true);
        }), cancellationToken: Token);
        var receipt = _host.Store.Messages(chat.Id)[^2];
        Assert.Equal(1, reviews);
        Assert.False(receipt.IsError, receipt.Content);
        Assert.Equal("execute_code", receipt.ToolName);
        Assert.Contains("Check local calls.", receipt.Content);
    }
}
