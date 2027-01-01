using System.Text.Json;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public void ContextBreakdownForUnsentAndEmptyChatsSkipsProjectFilesAndNeverWritesAPrompt()
    {
        _host.Configure(_host.Settings with { Instructions = "private-instructions", ReadProjectFiles = true });
        var before = _host.NewContextBreakdown(_workspace, Token);
        Assert.Empty(_host.Store.List());
        File.WriteAllText(Path.Combine(_workspace, "AGENTS.md"), new string('x', 30_000));
        var chat = _host.CreateChat("private-title", _workspace, "private-model");
        var report = _host.ContextBreakdown(chat.Id, Token);
        Assert.True(report.PromptEstimated);
        Assert.True(report.ContextUsed > report.ToolTokens);
        Assert.Equal(before.ContextUsed, report.ContextUsed);
        Assert.DoesNotContain(report.Categories, row => row.Id == "rules");
        Assert.Equal(0, report.ActiveMessages);
        Assert.Equal(0, report.VisibleMessages);
        Assert.Equal(0, report.Compressions);
        Assert.Empty(_host.Store.ActiveMessages(chat.Id));
        Assert.Equal(chat, _host.Store.Get(chat.Id));
        var serialized = JsonSerializer.Serialize(report);
        Assert.DoesNotContain(chat.Id, serialized);
        Assert.DoesNotContain("private-", serialized);
        Assert.DoesNotContain(_root.Name, serialized);
        Assert.Empty(_routes);
    }

    [Theory]
    [InlineData(AccessMode.Ask, false)]
    [InlineData(AccessMode.Ask, true)]
    [InlineData(AccessMode.ReadOnly, true)]
    [InlineData(AccessMode.Chat, true)]
    public async Task ContextBreakdownUsesOnlyPermittedNativeTools(AccessMode mode, bool desktop)
    {
        _host.Configure(_host.Settings with { Access = mode, DisabledToolsets = Toolset.Memory });
        File.WriteAllText(Path.Combine(_profile.Home, "mcp.json"),
            """{"mcp_servers":{"private-server":{"command":"private-process","enabled":true}}}""");
        File.WriteAllText(Path.Combine(_profile.Home, "web.json"), """{"enabled":true,"search_backend":"none"}""");
        var chat = _host.CreateChat(workspace: _workspace);
        var report = _host.ContextBreakdown(chat.Id, Token, canUseDesktop: desktop);
        var tools = await _host.DescribeToolsAsync(_workspace, Token, desktop);
        Assert.Equal(tools.Count, report.ToolCount);
        Assert.Equal(ContextCompressor.EstimateTools(tools), report.ToolTokens);
        Assert.Equal(report.ToolTokens, report.Toolsets.Sum(group => group.Tokens));
        Assert.DoesNotContain(report.Toolsets, row => row.Id is "memory" or "mcp");
        Assert.Equal(mode == AccessMode.Ask && desktop, report.Toolsets.Any(row => row.Id == "desktop"));
        Assert.Equal(mode == AccessMode.Ask, report.Toolsets.Any(row => row.Id == "web"));
        Assert.Equal(mode == AccessMode.Ask, report.DynamicToolsExcluded);
        Assert.Equal(mode == AccessMode.Chat, report.Toolsets.Count == 0);
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(report));
        Assert.Empty(_routes);
        Assert.Empty(_provider.Requests);
    }

    [Theory]
    [InlineData(AccessMode.Ask, 6)]
    [InlineData(AccessMode.ReadOnly, 4)]
    [InlineData(AccessMode.Chat, 0)]
    public void ContextBreakdownWorkspaceScopeChecksTheBindingAndSkipsPrivateSources(AccessMode mode, int tools)
    {
        var chat = _host.CreateChat(workspace: _workspace);
        Assert.Throws<InvalidOperationException>(() => _host.ContextBreakdown(chat.Id, Token, mode, true, "wrong"));
        var initial = _host.ContextBreakdown(chat.Id, Token, mode, true, _workspace, true);
        File.WriteAllText(Path.Combine(_profile.Home, "SOUL.md"), new string('x', 5_000));
        File.WriteAllText(Path.Combine(_profile.Home, "web.json"), """{"enabled":true}""");
        File.WriteAllText(Path.Combine(_profile.Home, "mcp.json"), """{"private":"value"}""");
        File.WriteAllText(Path.Combine(_workspace, "AGENTS.md"), new string('y', 20_000));
        _host.Configure(_host.Settings with { Instructions = new string('z', 1_000), Vision = true });
        var scoped = _host.ContextBreakdown(chat.Id, Token, mode, true, _workspace, true);
        Assert.Equal(initial.ContextUsed, scoped.ContextUsed);
        Assert.Equal(tools, scoped.ToolCount);
        Assert.All(scoped.Toolsets, row => Assert.True(row.Id is "files" or "clarify" or "planning"));
        Assert.DoesNotContain(scoped.Categories, row => row.Id is "rules" or "memory" or "skills");
        Assert.False(scoped.DynamicToolsExcluded);
        Assert.Empty(_host.Store.Messages(chat.Id));
        Assert.Empty(_routes);
    }

    [Fact]
    public void ContextBreakdownCountsOnlyActiveRowsAndStoredSummaries()
    {
        var chat = _host.CreateChat();
        var rows = _host.Store.AppendBatch(chat.Id,
        [
            new("system", "private-identity\n# Project Context\nprivate-rules"),
            new("user", new string('X', 40_000)),
            new("assistant", new string('Y', 40_000)),
            new("user", "private-request"),
            new("assistant", "private-answer")
        ]);
        var uncompressed = _host.ContextBreakdown(chat.Id, Token, AccessMode.Chat);
        _host.Store.Compact(chat.Id, rows[2].Sequence, new("user", "private-handoff"), rows[0].Sequence);
        var active = _host.Store.ActiveMessages(chat.Id);
        var compressed = _host.ContextBreakdown(chat.Id, Token, AccessMode.Chat);
        Assert.False(compressed.PromptEstimated);
        Assert.Equal(5, compressed.VisibleMessages);
        Assert.Equal(4, compressed.ActiveMessages);
        Assert.Equal(1, compressed.Compressions);
        Assert.Equal(2, compressed.CompactedMessages);
        Assert.True(uncompressed.ContextUsed > compressed.ContextUsed + 19_000);
        Assert.Equal(ContextCompressor.EstimateTokens(active), compressed.ContextUsed);
        Assert.Equal(ContextCompressor.EstimateTokens([active[1]]), compressed.Messages.Single(row => row.Id == "summaries").Tokens);
        Assert.Contains(compressed.Categories, row => row.Id == "rules");
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(compressed));
        Assert.Equal(rows, _host.Store.Messages(chat.Id));
        Assert.Empty(_routes);
    }

    [Fact]
    public void ContextBreakdownDistinguishesRestoredPrefixesAndRepairsUnfinishedToolsOnlyInMemory()
    {
        var chat = _host.CreateChat();
        _host.Store.AppendBatch(chat.Id, [new("user", "private-request"),
            new("assistant", "", [new("private-id", "private-tool", "{}")])]);
        Assert.True(_host.ContextBreakdown(chat.Id, Token).PromptEstimated);
        Assert.Equal(2, _host.Store.ActiveMessages(chat.Id).Count);
        _host.Store.EnsureSystemPrompt(chat.Id, "private-policy");
        var report = _host.ContextBreakdown(chat.Id, Token, AccessMode.Chat);
        Assert.False(report.PromptEstimated);
        Assert.Equal(3, report.ActiveMessages);
        Assert.Equal(2, report.VisibleMessages);
        Assert.Equal(0, report.Compressions);
        Assert.Equal(0, report.CompactedMessages);
        Assert.DoesNotContain(report.Messages, row => row.Id == "summaries");
        Assert.Contains(report.Messages, row => row.Id == "tool_results");
        var active = _host.Store.ActiveMessages(chat.Id);
        Assert.DoesNotContain(active, row => row.Role == "tool");
        Assert.Equal(ContextCompressor.EstimateTokens(ContextCompressor.Resume(active)), report.ContextUsed);
        Assert.Empty(_routes);
    }

    [Fact]
    public async Task ContextBreakdownPreviewKeepsStorageAndBillingUntouchedUntilTheOperatorAppliesIt()
    {
        var chat = _host.CreateChat();
        var rows = _host.Store.AppendBatch(chat.Id,
        [
            new("system", "fixed identity"),
            new("user", new string('x', 30_000)),
            new("assistant", new string('y', 30_000)),
            new("user", "protected task"),
            new("assistant", "", [new("call", "read_file", "{}")]),
            new("tool", "protected tool result", ToolCallId: "call"),
            new("assistant", "protected answer")
        ]);
        var before = _host.Store.Get(chat.Id);
        var preview = await _host.CompressAsync(chat.Id, token: Token, previewOnly: true, keepLast: 1);
        Assert.True(preview.Changed);
        Assert.True(preview.UsedFallback);
        Assert.Equal(rows[0].Sequence, preview.AfterSequence);
        Assert.Equal(rows[2].Sequence, preview.ThroughSequence);
        Assert.Equal(before, _host.Store.Get(chat.Id));
        Assert.Equal(0, _host.ContextBreakdown(chat.Id, Token).Compressions);
        Assert.Empty(_routes);
        Assert.Empty(_provider.Requests);

        var applied = await _host.CompressAsync(chat.Id, token: Token, keepLast: 1);
        Assert.True(applied.Changed);
        Assert.False(applied.UsedFallback);
        Assert.Equal(preview.AfterSequence, applied.AfterSequence);
        Assert.Equal(preview.ThroughSequence, applied.ThroughSequence);
        var request = Assert.Single(_provider.Requests);
        Assert.Empty(request.Tools);
        Assert.DoesNotContain(request.Messages, message => message.Content.Contains("protected"));
        var report = _host.ContextBreakdown(chat.Id, Token);
        Assert.Equal(1, report.Compressions);
        Assert.Equal(2, report.CompactedMessages);
        var active = _host.Store.ActiveMessages(chat.Id);
        Assert.Equal(6, active.Count);
        Assert.Equal(rows.Skip(3).Select(row => row.Sequence), active.Skip(2).Select(row => row.Sequence));
        Assert.Equal("call", Assert.Single(active[3].ToolCalls!).Id);
        Assert.Equal("call", active[4].ToolCallId);
        Assert.Equal("protected tool result", active[4].Content);
        Assert.Equal(rows.Count, _host.Store.Messages(chat.Id).Count);
    }

    [Fact]
    public void ContextBreakdownHonorsCancellationAndUnavailableSessions()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => _host.NewContextBreakdown(_workspace, cancelled.Token));
        Assert.Throws<OperationCanceledException>(() => _host.ContextBreakdown("missing", cancelled.Token));
        Assert.Throws<KeyNotFoundException>(() => _host.ContextBreakdown("missing", Token));
        Assert.Empty(_host.Store.List());
        Assert.Empty(_routes);
    }
}
