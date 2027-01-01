using System.Text.Json;
using Hermes.Context;
using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task CurrentNotesAreProjectedAfterRestartAndPricedWithoutPersistingThem()
    {
        const string note = "Local preference for metric distances.";
        const string replacement = "Local preference for decimal miles.";
        const string user = "User works on a small laptop.";
        await _host.Library.Skills.SaveAsync("metric", SkillCatalog.Template("metric", "Read units.", "Step one."), cancellationToken: Token);
        await _host.Library.Memory.UpdateAsync("memory", [new("add", note)], Token);
        await _host.Library.Memory.UpdateAsync("user", [new("add", user)], Token);
        var callbacks = new TurnCallbacks(Approve: Allow, Ask: (_, _) => Task.FromResult<string?>(null));
        var chat = _host.CreateChat();
        var before = _host.ContextBreakdown(chat.Id, Token);
        await _host.SendAsync(chat.Id, "One", callbacks, cancellationToken: Token);
        var request = Assert.Single(_provider.Requests);
        var prefix = request.Messages[0];
        Assert.Contains(note, prefix.Content);
        Assert.Contains(user, prefix.Content);
        Assert.Contains("# Skills", prefix.Content);
        Assert.True(prefix.Content.IndexOf("# Skills", StringComparison.Ordinal) < prefix.Content.IndexOf("# Memory", StringComparison.Ordinal));
        var stored = _host.Store.Messages(chat.Id)[0];
        Assert.Equal(stored.Sequence, prefix.Sequence);
        Assert.DoesNotContain(note, stored.Content);
        Assert.DoesNotContain(user, _host.Store.ExportJson(chat.Id));
        Assert.DoesNotContain(note, JsonSerializer.Serialize(before));
        var report = _host.ContextBreakdown(chat.Id, Token);
        Assert.Contains(report.Categories, row => row.Id == "memory" && row.Tokens > 0);
        Assert.Equal(before.ContextUsed + ContextCompressor.EstimateTokens(_host.Store.Messages(chat.Id).Skip(1).ToArray()),
            report.ContextUsed);
        Assert.Equal(report.ToolTokens + ContextCompressor.EstimateTokens([.. request.Messages, _host.Store.Messages(chat.Id)[^1]]),
            report.ContextUsed);

        await _host.Library.Memory.UpdateAsync("memory", [new("replace", replacement, note)], Token);
        await _host.Library.Memory.UpdateAsync("user", [new("remove", OldText: user)], Token);
        using var restored = new AgentHost(new Profile(_root.FullName), _ => _provider);
        await restored.SendAsync(chat.Id, "Two", callbacks, cancellationToken: Token);
        var next = _provider.Requests.Last().Messages;
        Assert.Contains(replacement, next[0].Content);
        Assert.DoesNotContain(note, next[0].Content);
        Assert.DoesNotContain(user, next[0].Content);
        Assert.Equal(["One", "Two"], next.Where(row => row.Role == "user").Select(row => row.Content));
        Assert.Equal(stored, restored.Store.Messages(chat.Id)[0]);
        Assert.DoesNotContain(replacement, restored.Store.ExportJson(chat.Id));
    }

    [Fact]
    public async Task UnreadableNotesNeverBlockTheTurnOrRestoreThePreviousBlock()
    {
        await _host.Library.Memory.UpdateAsync("memory", [new("add", "Old private note.")], Token);
        await _host.Library.Memory.UpdateAsync("user", [new("add", "Valid user preference.")], Token);
        var chat = _host.CreateChat();
        await _host.SendAsync(chat.Id, "One", cancellationToken: Token);
        var path = Path.Combine(_profile.Home, "memories", "MEMORY.md");
        File.WriteAllBytes(path, [0xff, 0xfe, 0xff]);
        var warnings = new List<string>();
        await _host.SendAsync(chat.Id, "Two", new(Warning: warnings.Add), cancellationToken: Token);
        var next = _provider.Requests.Last().Messages[0].Content;
        Assert.DoesNotContain("Old private note.", next);
        Assert.Contains("Valid user preference.", next);
        Assert.DoesNotContain(_profile.Home, Assert.Single(warnings));
        Assert.Contains(_host.ContextBreakdown(chat.Id, Token).Categories, row => row.Id == "memory");
    }

    [Fact]
    public async Task ManualCompactionPricesCurrentNotesWithoutSharingThemOrReturningThem()
    {
        const string note = "Local memo excluded from the compression request.";
        await _host.Library.Memory.UpdateAsync("memory", [new("add", note)], Token);
        var chat = _host.CreateChat();
        await _host.SendAsync(chat.Id, new string('x', 12_000), cancellationToken: Token);
        await _host.SendAsync(chat.Id, "Preserve the latest exchange.", cancellationToken: Token);
        var before = _host.ContextBreakdown(chat.Id, Token);
        var stored = _host.Store.ActiveMessages(chat.Id);
        var preview = await _host.CompressAsync(chat.Id, token: Token, previewOnly: true, keepLast: 1);
        Assert.True(preview.Changed);
        Assert.Equal(before.ContextUsed - before.ToolTokens, preview.TokensBefore);
        Assert.Equal(stored[0], preview.Messages[0]);
        Assert.DoesNotContain(note, JsonSerializer.Serialize(preview));
        Assert.Equal(2, _provider.Requests.Count);
        var result = await _host.CompressAsync(chat.Id, token: Token, keepLast: 1);
        Assert.True(result.Changed);
        Assert.Equal(preview.TokensBefore, result.TokensBefore);
        Assert.Equal(stored[0], result.Messages[0]);
        Assert.DoesNotContain(note, JsonSerializer.Serialize(result));
        var request = _provider.Requests.Last();
        Assert.Empty(request.Tools);
        Assert.DoesNotContain(request.Messages, row => row.Content.Contains(note, StringComparison.Ordinal));
        Assert.Equal(stored, _host.Store.Messages(chat.Id));
    }

    [Fact]
    public async Task ApprovedLearningReachesTheNextEligibleTurnAndRemovalSurvivesCompaction()
    {
        const string note = "Verify in a clean checkout.";
        var chat = _host.CreateChat();
        await _host.SendAsync(chat.Id, "Share the result.", cancellationToken: Token);
        _provider.Respond = (_, _) => Task.FromResult(new ChatMessage("assistant",
            """{"suggestions":[{"target":"memory","content":"Verify in a clean checkout."}]}"""));
        Assert.Equal(1, (await _host.LearnAsync(chat.Id, new(Approve: Allow), token: Token)).Applied);
        _provider.Respond = (_, _) => Task.FromResult(new ChatMessage("assistant", "Done."));
        await _host.SendAsync(chat.Id, "Continue.", cancellationToken: Token);
        Assert.Contains(note, _provider.Requests.Last().Messages[0].Content);
        await _host.Library.Memory.UpdateAsync("memory", [new("remove", OldText: note)], Token);
        var rows = _host.Store.Messages(chat.Id);
        _host.Store.Compact(chat.Id, rows[2].Sequence, new("user", "Handoff"), rows[0].Sequence);
        await _host.SendAsync(chat.Id, "Next.", cancellationToken: Token);
        Assert.DoesNotContain(_provider.Requests.Last().Messages, row => row.Content.Contains(note, StringComparison.Ordinal));
        Assert.DoesNotContain(_host.ContextBreakdown(chat.Id, Token).Categories, row => row.Id == "memory");
        Assert.DoesNotContain(note, _host.Store.ExportJson(chat.Id));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CompactionRefreshesInstructionsOnceAndChecksBothProjectDecisions(bool openingConsent, bool currentConsent)
    {
        var path = Path.Combine(_workspace, "AGENTS.md");
        File.WriteAllText(path, "Earlier project instructions.");
        _host.Configure(_host.Settings with { Instructions = "Opening rules.", ReadProjectFiles = openingConsent });
        var chat = _host.CreateChat(workspace: _workspace);
        await _host.SendAsync(chat.Id, "One", cancellationToken: Token);
        var rows = _host.Store.Messages(chat.Id);
        string opening = rows[0].Content;
        _profile.SaveIdentity("Updated persona.", null);
        _host.Configure(_host.Settings with { Instructions = "Updated rules.", ReadProjectFiles = currentConsent });
        File.WriteAllText(path, "Updated project instructions.");
        await _host.Library.Skills.SaveAsync("new-recipe", SkillCatalog.Template("new-recipe", "New guide.", "Step one."), cancellationToken: Token);
        await _host.SendAsync(chat.Id, "Two", cancellationToken: Token);
        Assert.Equal(opening, _provider.Requests.Last().Messages[0].Content);
        _host.Store.Compact(chat.Id, rows[2].Sequence, new("user", "Handoff"), rows[0].Sequence);
        var before = _host.ContextBreakdown(chat.Id, Token);
        Assert.True(before.PromptEstimated);
        File.WriteAllText(path, "Inspected just before the turn.");
        await _host.SendAsync(chat.Id, "Three", cancellationToken: Token);
        var current = _provider.Requests.Last().Messages[0].Content;
        Assert.Contains("Updated persona.", current);
        Assert.Contains("Updated rules.", current);
        Assert.Contains("new-recipe", current);
        Assert.DoesNotContain("Earlier project instructions.", current);
        Assert.Equal(openingConsent && currentConsent, current.Contains("Inspected just before the turn.", StringComparison.Ordinal));
        Assert.Equal(opening.Split("Conversation started: ")[^1], current.Split("Conversation started: ")[^1]);
        Assert.False(_host.ContextBreakdown(chat.Id, Token).PromptEstimated);
        Assert.Equal(opening, _host.Store.Messages(chat.Id)[0].Content);
        File.WriteAllText(path, "Do not reread yet.");
        using var restored = new AgentHost(new Profile(_root.FullName), _ => _provider);
        await restored.SendAsync(chat.Id, "Four", cancellationToken: Token);
        Assert.Equal(current, _provider.Requests.Last().Messages[0].Content);
    }

    [Theory]
    [InlineData("api")]
    [InlineData("branch")]
    [InlineData("copied")]
    [InlineData("imported")]
    [InlineData("chat")]
    [InlineData("unattended")]
    [InlineData("disabled")]
    public async Task OnlyVerifiedNativeLocalOpeningPromptsCanReceiveLiveNotes(string source)
    {
        const string note = "Confidential profile note.";
        await _host.Library.Memory.UpdateAsync("memory", [new("add", note)], Token);
        var template = _host.CreateChat();
        await _host.SendAsync(template.Id, "First", cancellationToken: Token);
        var chat = source switch
        {
            "api" => _host.Store.Create("Shared", apiManaged: true),
            "branch" => _host.Store.Branch(template.Id),
            _ => _host.CreateChat()
        };
        if (source == "copied") _host.Store.AppendBatch(chat.Id, _host.Store.Messages(template.Id));
        if (source == "imported") _host.Store.Append(chat.Id, new("user", "Imported row."));
        if (source is "copied" or "imported")
            _host.ChooseChatModel(_host.ReviewProvider(chat.Id), "local", confirmProvider: true);
        if (source == "disabled") _host.Configure(_host.Settings with { DisabledToolsets = Toolset.Memory });
        await _host.SendAsync(chat.Id, "Next", cancellationToken: Token, workspaceOnly: source == "api",
            unattended: source == "unattended", accessOverride: source == "chat" ? AccessMode.Chat : null);
        Assert.DoesNotContain(note, _provider.Requests.Last().Messages[0].Content);
        if (source == "disabled") _host.Configure(_host.Settings with { DisabledToolsets = Toolset.None });
        Assert.DoesNotContain(_host.ContextBreakdown(chat.Id, Token).Categories, row => row.Id == "memory");
        await _host.SendAsync(chat.Id, "Again", cancellationToken: Token, workspaceOnly: source == "api");
        Assert.DoesNotContain(note, _provider.Requests.Last().Messages[0].Content);
    }

    [Fact]
    public async Task DisablingMemoryHidesNotesOnEnrolledChatsAndToolGuidanceTracksTheTurn()
    {
        const string note = "Conference rooms have short cables.";
        await _host.Library.Memory.UpdateAsync("memory", [new("add", note)], Token);
        var chat = _host.CreateChat(workspace: _workspace);
        await _host.SendAsync(chat.Id, "One", new(Approve: Allow), cancellationToken: Token);
        var opening = _provider.Requests.Last().Messages[0].Content;
        Assert.Contains(note, opening);
        Assert.Contains("Use memory", opening);
        Assert.Contains("session_search", opening);
        _host.Configure(_host.Settings with { DisabledToolsets = Toolset.Memory | Toolset.Skills });
        await _host.SendAsync(chat.Id, "Two", cancellationToken: Token);
        var hidden = _provider.Requests.Last().Messages[0].Content;
        Assert.DoesNotContain(note, hidden);
        Assert.DoesNotContain("Use memory", hidden);
        Assert.DoesNotContain("session_search", hidden);
        Assert.DoesNotContain("skill_view", hidden);
        Assert.DoesNotContain(_host.ContextBreakdown(chat.Id, Token).Categories, row => row.Id is "memory" or "skills");
        _host.Configure(_host.Settings with { DisabledToolsets = Toolset.None });
        await _host.SendAsync(chat.Id, "Three", accessOverride: AccessMode.Chat, cancellationToken: Token);
        var restricted = _provider.Requests.Last().Messages[0].Content;
        Assert.DoesNotContain(note, restricted);
        Assert.Contains("No tools are available", restricted);
        await _host.SendAsync(chat.Id, "Four", unattended: true, cancellationToken: Token);
        Assert.DoesNotContain(note, _provider.Requests.Last().Messages[0].Content);
    }
}
