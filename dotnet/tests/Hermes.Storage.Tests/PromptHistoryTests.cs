using System.Text.Json;
using Hermes.Context;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class PromptHistoryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesPrompts-");
    private readonly SessionStore _store;
    private readonly SessionStore _writer;
    private readonly string _id;
    private string Database => Path.Combine(_root.FullName, "conversations.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public PromptHistoryTests()
    {
        _store = new SessionStore(Database, "work");
        _writer = new SessionStore(Database, "work");
        _id = _writer.CreateBound("Issue", "/work", "model", new("provider", "origin")).Id;
    }

    public void Dispose()
    {
        _writer.Dispose();
        _store.Dispose();
        _root.Delete(true);
    }

    private void Execute(string sql, long sequence = 0)
    {
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$sequence", sequence);
        command.ExecuteNonQuery();
    }

    [Fact]
    public void OldestNumbersAndNewestUndoAgreeAcrossCompactionGapsAndEqualText()
    {
        var sibling = _writer.Create("sibling");
        var prompts = new List<ChatMessage>();
        for (int i = 1; i <= 8; i++)
        {
            prompts.Add(_writer.Append(_id, new("user", $"ask {i % 3}", Timestamp: DateTimeOffset.UnixEpoch.AddDays(-i))));
            _writer.Append(_id, new("assistant", $"reply {i}"));
            _writer.Append(sibling.Id, new("user", "other chat"));
        }
        _writer.Compact(_id, prompts[3].Sequence, new("user", "hidden summary"));
        var result = _store.PromptHistory(_id, limit: 3, token: Token);
        Assert.Equal(8, result.Total);
        Assert.Equal([8, 7, 6], result.Prompts.Select(p => p.Number));
        Assert.Equal(prompts[7].Timestamp, result.Prompts[0].Timestamp);
        Assert.True(result.HasOlder);
        var middle = _store.PromptHistory(_id, result.Prompts[^1].Sequence, 3, Token);
        Assert.True(middle.HasOlder);
        Assert.Equal([5, 4, 3], middle.Prompts.Select(p => p.Number));
        var last = _store.PromptHistory(_id, middle.Prompts[^1].Sequence, 3, Token);
        Assert.False(last.HasOlder);
        Assert.Equal([2, 1], last.Prompts.Select(p => p.Number));
        Assert.Empty(_store.PromptHistory(_id, last.Prompts[^1].Sequence, 3, Token).Prompts);
        for (int i = 1; i <= prompts.Count; i++)
        {
            var numbered = _store.SelectPrompt(_id, i, Token);
            Assert.Equal(_id, numbered.SessionId);
            Assert.Equal(i, numbered.Number);
            Assert.Equal(8, numbered.Total);
            Assert.Equal(9 - i, numbered.TurnsUndone);
            Assert.Equal(prompts[i - 1], numbered.Message);
            Assert.Equal(numbered.Message, _store.SelectPrompt(_id, i - 9, Token).Message);
            Assert.Equal(numbered.Message, _store.SelectPromptBySequence(_id, numbered.Message.Sequence, Token).Message);
        }
        Assert.Equal(prompts[0], _store.SelectPrompt(_id, int.MinValue, Token).Message);
        Assert.Equal(prompts[0], _store.SelectPrompt(_id, last.Prompts[^1], Token).Message);
        Assert.Throws<InvalidOperationException>(() => _store.SelectPrompt(sibling.Id, last.Prompts[^1], Token));
        Assert.Throws<InvalidOperationException>(() => _store.PromptHistory(sibling.Id, last.Prompts[^1].Sequence, token: Token));
    }

    [Fact]
    public void AutomaticAndBlankRowsAreSkippedButAttachmentOnlyPromptsStayEditable()
    {
        var automatic = _store.AppendBatch(_id, [
            new("system", "start"), new("user", StandingGoalPrompt.Start), new("assistant", "ok"),
            new("user", "[2026-03-01 14:30] " + StandingGoalPrompt.Continuation),
            new("user", StandingGoalPrompt.Recovery), new("user", StandingGoalPrompt.Wakeup + "2]\nRun the task"),
            new("user", " \t "), new("user", "[IMPORTANT: Background process example]"),
            new("user", "Continue from the compressed conversation context above. This marker exists because no human user turn was available."),
            new("user", "[System: Your previous response was truncated by the output length limit.]")
        ]);
        var photo = _store.Append(_id, new("user", "", Attachments: [new("pic.png", "image/png", "YQ==")]));
        var text = _store.Append(_id, new("user", "A quote of " + StandingGoalPrompt.Continuation));
        var page = _store.PromptHistory(_id, token: Token);
        Assert.Equal(2, page.Total);
        Assert.True(page.Prompts[1].HasAttachments);
        Assert.False(page.Prompts[0].HasAttachments);
        Assert.Equal(photo.Sequence, page.Prompts[1].Sequence);
        Assert.Equal(text.Content, page.Prompts[0].Snippet);
        var selection = _store.SelectPrompt(_id, page.Prompts[1], Token);
        Assert.Equal(photo.Attachments, selection.Message.Attachments);
        Assert.False(selection.Message.Attachments is ChatAttachment[]);
        Assert.Equal(text, _store.SelectPrompt(_id, -1, Token).Message);
        foreach (var row in automatic)
            Assert.Throws<InvalidOperationException>(() => _store.SelectPromptBySequence(_id, row.Sequence, Token));
    }

    [Fact]
    public void LegacyVisibleCompactionCarriersExposeOnlyTheHumanPortion()
    {
        const string header = "[CONTEXT COMPACTION — REFERENCE ONLY] Earlier turns were compacted into the summary below.";
        const string prior = "[PRIOR CONTEXT — for reference only; not a new message]";
        const string merged = "[END OF PRIOR CONTEXT — COMPACTION SUMMARY BELOW]";
        const string end = "--- END OF CONTEXT SUMMARY — respond to the message below, not the summary above ---";
        var bodies = new[]
        {
            header + "\n\nprivate summary\n\n" + end,
            $"[CONTEXT SUMMARY]: draft\n\n{end}\n\nfresh question",
            $"{header}\n\n{new string('x', 24000)} quoted {end}\n\n{end}\n\nsecond question",
            $"{prior}\n\nthird question\n\n{merged}\n\n{header}\n\nprivate summary",
            $"{header}\n\n{end}\n\n{StandingGoalPrompt.Start}",
            "[CONTEXT COMPACTION — REFERENCE ONLY] is this a marker?"
        };
        var session = _store.ImportJson(JsonSerializer.Serialize(bodies.Select(content => new { role = "user", content })));
        var page = _store.PromptHistory(session.Id, token: Token);
        Assert.Equal([bodies[^1], "third question", "second question", "fresh question"], page.Prompts.Select(p => p.Snippet));
        foreach (var preview in page.Prompts)
            Assert.Equal(preview.Snippet, _store.SelectPrompt(session.Id, preview, Token).Message.Content);
        Assert.Equal(bodies, _store.Messages(session.Id).Select(row => row.Content));
    }

    [Fact]
    public void AQuestionAfterALargeLegacyHandoffDoesNotRequireLoadingTheSummaryIntoThePicker()
    {
        const string header = "[CONTEXT SUMMARY]:";
        const string prior = "[PRIOR CONTEXT — for reference only; not a new message]";
        const string merged = "[END OF PRIOR CONTEXT — COMPACTION SUMMARY BELOW]";
        const string end = "--- END OF CONTEXT SUMMARY — respond to the message below, not the summary above ---";
        var body = header.PadRight(8192 - 23, 'x') + "\n\n" + end + "\n\nfirst ask";
        var large = new string('s', 2 * 1024 * 1024);
        _writer.AppendBatch(_id, [
            new("user", body),
            new("user", header + large + "\n\n" + end + "\n\nsecond ask"),
            new("user", $"{prior}\n\nthird ask\n\n{merged}\n\n{header}" + large),
            new("user", header + large)
        ]);
        _store.PromptHistory(_id, token: Token);
        long start = GC.GetAllocatedBytesForCurrentThread();
        var page = _store.PromptHistory(_id, token: Token);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(["third ask", "second ask", "first ask"], page.Prompts.Select(p => p.Snippet));
        Assert.InRange(allocated, 0, 1024 * 1024);
        Assert.Equal("second ask", _store.SelectPrompt(_id, page.Prompts[1], Token).Message.Content);
    }

    [Fact]
    public void PreviewDropsWorkspaceTextAndOnlySelectionLoadsOriginalBytes()
    {
        string message = "👋 Explain this\n please" + AttachedContext.Marker + new string('x', 100_000);
        var original = _writer.Append(_id, new("user", message, Attachments: [new("doc", "text/plain", "Zm9v")]));
        var page = _store.PromptHistory(_id, token: Token);
        var prompt = Assert.Single(page.Prompts);
        Assert.Equal("👋 Explain this please", prompt.Snippet);
        Assert.True(prompt.HasAttachments);
        Assert.DoesNotContain("Zm9v", JsonSerializer.Serialize(page));
        var selected = _store.SelectPrompt(_id, prompt, Token);
        Assert.Equal(original.Content, selected.Message.Content);
        Assert.Equal(original.Attachments, selected.Message.Attachments);
        Assert.Throws<NotSupportedException>(() => ((IList<ChatAttachment>)selected.Message.Attachments!)[0] =
            new("new", "text/plain", "bmV3"));
    }

    [Fact]
    public void EmptyImportedBranchRequiresProviderReviewAndPreservesHiddenPrefix()
    {
        var source = _store.ImportJson("""[{"role":"user","content":"first"}]""");
        _store.EnsureSystemPrompt(source.Id, "hidden prefix");
        var selection = _store.SelectPrompt(source.Id, -1, Token);
        var child = _store.BranchBefore(selection, "unsent edit");
        Assert.Empty(_store.Messages(child.Id));
        Assert.Equal(0, child.MessageCount);
        Assert.Equal("hidden prefix", Assert.Single(_store.ActiveMessages(child.Id)).Content);
        Assert.Equal("unverified", _store.Destination(child.Id).Route?.Id);
        Assert.Null(_store.Destination(source.Id).Route);
        Assert.Equal("unsent edit", _writer.Get(child.Id)!.Draft);
        Assert.Equal("", _writer.Get(source.Id)!.Draft);
    }

    [Fact]
    public void ForkRestoresVisiblePrefixAndRouteWithoutCopyingOtherChatState()
    {
        var first = _writer.AppendBatch(_id, [new("system", "system"), new("user", "first")], null, new(true, true, true));
        var rows = _writer.AppendBatch(_id, [
            new("assistant", "", [new("call", "tool", "{}")]), new("tool", "result", ToolCallId: "call"),
            new("assistant", "answer"), new("user", "second"), new("assistant", "final")
        ]);
        _writer.Compact(_id, rows[2].Sequence, new("user", "compressed"), first[0].Sequence);
        _writer.AddUsage(_id, 10, 20);
        _writer.EnqueueInput(_id, "held", []);
        _writer.SaveDraft(_id, "parent draft");
        _writer.SetGoal(_id, "keep on parent", 1, [], 0);
        _writer.Pin(_id, true);
        var before = _writer.Get(_id);
        var replay = _writer.ActiveMessages(_id);
        var chosen = _store.SelectPrompt(_id, 2, Token);
        var branch = _store.BranchBefore(chosen, "edited");
        Assert.Equal(_id, branch.ParentId);
        Assert.Equal("edited", branch.Draft);
        Assert.Equal("/work", branch.Workspace);
        Assert.Equal("model", branch.Model);
        Assert.Equal(_writer.Destination(_id).Route, _store.Destination(branch.Id).Route);
        Assert.False(branch.Pinned);
        Assert.Equal(0, branch.InputTokens + branch.OutputTokens);
        Assert.Null(_store.ReadContext(branch.Id, false, null, Token).Prompt);
        Assert.Null(_store.GetGoal(branch.Id));
        Assert.Empty(_store.QueuedInputs(branch.Id));
        Assert.Equal("held", Assert.Single(_writer.QueuedInputs(_id)).Text);
        Assert.Equal(["system", "first", "", "result", "answer"], _store.Messages(branch.Id).Select(m => m.Content));
        Assert.Equal(["system", "first", "", "result", "answer"], _store.ActiveMessages(branch.Id).Select(m => m.Content));
        Assert.Equal(before, _writer.Get(_id));
        Assert.Equal(replay, _writer.ActiveMessages(_id));
    }
}
