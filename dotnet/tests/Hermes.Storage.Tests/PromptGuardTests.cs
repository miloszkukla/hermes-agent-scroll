using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class PromptHistoryTests
{
    [Theory]
    [InlineData("append")]
    [InlineData("compact")]
    [InlineData("model")]
    [InlineData("workspace")]
    [InlineData("route")]
    [InlineData("prefix")]
    [InlineData("archive")]
    [InlineData("payload")]
    public void BranchRefusesAStalePromptAndCannotLeaveAPartialChild(string change)
    {
        var rows = _writer.AppendBatch(_id, [
            new("user", "question", Attachments: [new("same", "text/plain", "Zm9v")]),
            new("assistant", "reply"), new("user", "later question")
        ]);
        var preview = _store.PromptHistory(_id, token: Token).Prompts[1];
        var selected = _store.SelectPrompt(_id, preview, Token);
        switch (change)
        {
            case "append": _writer.Append(_id, new("assistant", "another answer")); break;
            case "compact": _writer.Compact(_id, rows[1].Sequence, new("user", "summary")); break;
            case "model": _writer.SetModel(_id, "different"); break;
            case "workspace": _writer.SetWorkspace(_id, "/different"); break;
            case "route": _writer.ChangeDestination(_id, new("provider", "origin"), "model", 3, new("other", "origin"), "model"); break;
            case "prefix": _writer.EnsureSystemPrompt(_id, "prefix"); break;
            case "archive": _writer.Archive(_id, true); break;
            case "payload": Execute("UPDATE messages SET content='new text' WHERE id=$sequence", selected.Message.Sequence); break;
        }
        Assert.Throws<InvalidOperationException>(() => _store.SelectPrompt(_id, preview, Token));
        Assert.Throws<InvalidOperationException>(() => _store.BranchBefore(selected, "draft"));
        Assert.Single(_writer.List(archived: change == "archive"));
    }

    [Fact]
    public void FullPayloadIsPinnedEvenWhenThePreviewWouldLookIdentical()
    {
        var prompt = _writer.Append(_id, new("user", "hello", Attachments: [new("x.png", "image/png", "Zm9v")]));
        var preview = Assert.Single(_store.PromptHistory(_id, token: Token).Prompts);
        var choice = _store.SelectPrompt(_id, preview, Token);
        Execute("UPDATE messages SET attachments=replace(attachments,'Zm9v','YmFy') WHERE id=$sequence", prompt.Sequence);
        Assert.Throws<InvalidOperationException>(() => _store.SelectPrompt(_id, preview, Token));
        Assert.Throws<InvalidOperationException>(() => _store.BranchBefore(choice, "new draft"));
        Assert.Single(_writer.List());
        Assert.Equal("YmFy", Assert.Single(_writer.Message(_id, prompt.Sequence)!.Attachments!).DataBase64);
    }

    [Fact]
    public void RewritingAPreviousRowAlsoInvalidatesTheReviewedPrefixWithoutAffectingOtherChats()
    {
        var prefix = _writer.Append(_id, new("system", "base"));
        _writer.Append(_id, new("user", "ask"));
        var sibling = _writer.Create("sibling");
        _writer.Append(sibling.Id, new("user", "another ask"));
        var first = _store.SelectPrompt(_id, 1, Token);
        var second = _store.SelectPrompt(sibling.Id, 1, Token);
        Execute("UPDATE messages SET content='changed' WHERE id=$sequence", prefix.Sequence);
        Assert.Throws<InvalidOperationException>(() => _store.BranchBefore(first));
        Assert.Equal(sibling.Id, _store.BranchBefore(second).ParentId);
    }

    [Fact]
    public void ExistingNativeDatabasesAcquireTheGuardsWithoutReplayingOrEditingAnyOldMessages()
    {
        var rows = _writer.AppendBatch(_id, [new("user", "original"), new("assistant", "reply")]);
        Execute("""
            DROP TRIGGER prompt_edit;
            DROP TRIGGER prompt_delete;
            DROP TRIGGER prompt_replace;
            DROP TABLE prompt_revisions;
            DROP TABLE api_rewind_messages;
            DROP TABLE api_rewinds;
            """);
        using var upgraded = new SessionStore(Database, "work");
        Assert.Equal(rows, upgraded.Messages(_id));
        var first = upgraded.SelectPrompt(_id, -1, Token);
        Assert.Equal(rows[0], first.Message);
        upgraded.Compact(_id, rows[1].Sequence, new("user", "hidden summary"));
        upgraded.Compact(_id, rows[1].Sequence, new("user", "replacement summary"));
        Execute("""
            CREATE TRIGGER reject_revision BEFORE INSERT ON prompt_revisions
            BEGIN SELECT RAISE(ABORT,'normal operations cannot require revision writes'); END
            """);
        var next = upgraded.Append(_id, new("user", "new"));
        upgraded.Compact(_id, next.Sequence, new("user", "later summary"));
        Assert.Throws<InvalidOperationException>(() => upgraded.BranchBefore(first));
        Assert.Equal(next, upgraded.SelectPrompt(_id, -1, Token).Message);
        upgraded.Delete(_id);
        Assert.Null(upgraded.Get(_id));
    }

    [Fact]
    public void TheDraftAndCopyCommitTogetherAndUnrelatedWritesDoNotInvalidateSelection()
    {
        _writer.Append(_id, new("user", "one"));
        var choice = _store.SelectPrompt(_id, 1, Token);
        var other = _writer.Create("other");
        _writer.Append(other.Id, new("user", "two"));
        _writer.SaveDraft(_id, "private parent draft");
        Execute("""
            CREATE TRIGGER reject_draft BEFORE UPDATE OF draft ON sessions
            WHEN new.draft='fail' BEGIN SELECT RAISE(ABORT,'synthetic'); END
            """);
        Assert.Throws<SqliteException>(() => _store.BranchBefore(choice, "fail"));
        Assert.Equal(2, _writer.List().Count);
        var child = _store.BranchBefore(choice, "success");
        Assert.Equal("success", _writer.Get(child.Id)!.Draft);
        Assert.Equal("private parent draft", _writer.Get(_id)!.Draft);
        Assert.Equal(_writer.Destination(_id).Route, _writer.Destination(child.Id).Route);
    }

    [Fact]
    public void PrivatePromptStateCannotCrossProfilesApiChatsOrSessionStoreHandles()
    {
        var prompt = _writer.Append(_id, new("user", "private prompt"));
        var choice = _store.SelectPrompt(_id, 1, Token);
        Assert.Throws<InvalidOperationException>(() => _writer.BranchBefore(choice));
        using var foreign = new SessionStore(Database, "different-profile");
        Assert.Throws<KeyNotFoundException>(() => foreign.SelectPrompt(_id, -1, Token));
        Assert.Throws<KeyNotFoundException>(() => foreign.PromptHistory(_id, token: Token));
        Assert.Throws<KeyNotFoundException>(() => foreign.BranchBefore(choice));
        var api = _writer.Create("api", apiManaged: true);
        _writer.Append(api.Id, new("user", "external"));
        Assert.Throws<InvalidOperationException>(() => _store.PromptHistory(api.Id, token: Token));
        Assert.Throws<InvalidOperationException>(() => _store.SelectPrompt(api.Id, -1, Token));
        Assert.Throws<InvalidOperationException>(() => _store.SelectPromptBySequence(api.Id, prompt.Sequence, Token));
        _writer.Delete(_id);
        Assert.Throws<KeyNotFoundException>(() => _store.BranchBefore(choice));
    }

    [Fact]
    public void InvalidRequestsAndCancellationDoNotSelectAnotherPrompt()
    {
        Assert.Empty(_store.PromptHistory(_id, token: Token).Prompts);
        Assert.Throws<InvalidOperationException>(() => _store.SelectPrompt(_id, -1, Token));
        _writer.Append(_id, new("user", "one"));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.SelectPrompt(_id, 0, Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.SelectPrompt(_id, 2, Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.SelectPromptBySequence(_id, 0, Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.PromptHistory(_id, -1, token: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.PromptHistory(_id, limit: 0, token: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.PromptHistory(_id, limit: 101, token: Token));
        Assert.Throws<OperationCanceledException>(() => _store.PromptHistory(_id, token: new(true)));
        Assert.Throws<OperationCanceledException>(() => _store.SelectPrompt(_id, -1, new(true)));
    }

    [Fact]
    public void AnIncompleteParallelToolExchangeCannotBecomeTheEndOfANewBranch()
    {
        _writer.AppendBatch(_id, [
            new("user", "first"), new("assistant", "", [new("a", "foo", "{}"), new("b", "bar", "{}")]),
            new("tool", "first result", ToolCallId: "a"), new("user", "interrupt")
        ]);
        var interrupted = _store.SelectPrompt(_id, -1, Token);
        Assert.Throws<InvalidOperationException>(() => _store.BranchBefore(interrupted));
        Assert.Single(_writer.List());
    }

    [Fact]
    public void APageDoesNotReadLargeAttachmentsOrDeserializeMalformedPayloads()
    {
        _writer.Append(_id, new("user", "first"));
        var big = _writer.Append(_id, new("user", "second"));
        var bad = _writer.Append(_id, new("user", "third"));
        Execute("UPDATE messages SET attachments=CAST(zeroblob(25165824) AS TEXT) WHERE id=$sequence", big.Sequence);
        Execute("UPDATE messages SET attachments='malformed' WHERE id=$sequence", bad.Sequence);
        _store.PromptHistory(_id, token: Token);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var page = _store.PromptHistory(_id, limit: 2, token: Token);
        var selection = _store.SelectPrompt(_id, 1, Token);
        long allocation = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal("first", selection.Message.Content);
        Assert.Equal(3, page.Total);
        Assert.True(page.HasOlder);
        Assert.Equal(["third", "second"], page.Prompts.Select(p => p.Snippet));
        Assert.All(page.Prompts, p => Assert.True(p.HasAttachments));
        Assert.InRange(allocation, 0, 1024 * 1024);
    }
}
