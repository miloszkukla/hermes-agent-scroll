using Hermes.Core;

namespace Hermes.Storage.Tests;

public sealed partial class PrivateSessionTests
{
    [Fact]
    public void FullBranchRemapsAnchorsAndRetainsOnlyItsOwnReplayAndOriginalTranscript()
    {
        var parent = New("History", "unsent draft");
        string id = parent.Id;
        var sibling = _store.Create("unrelated");
        var first = _store.AppendBatch(id, [
            new("system", "native instructions"),
            new("user", "question", Attachments: [new("file", "text/plain", "Zm9v")]),
            new("assistant", "answer", Reasoning: "provider metadata")
        ]);
        _store.Append(sibling.Id, new("user", "other chat"));
        var next = _store.AppendBatch(id, [
            new("user", "middle"), new("assistant", "later answer"), new("user", "tail")
        ]);
        _store.Compact(id, first[^1].Sequence, new("user", "first summary"), first[0].Sequence);
        _store.Compact(id, next[1].Sequence, new("user", "second summary"), first[^1].Sequence);
        _store.AddUsage(id, 100, 25);
        _store.EnqueueInput(id, "held", []);
        _store.SetGoal(id, "objective", 4);
        _store.SetLoop(id, "later", 120, 4);
        _store.Pin(id, true);
        var original = _store.Get(id);
        var selected = _store.SelectPrivate(id);
        var child = _store.BranchPrivate(selected, "Alternative");
        Assert.Equal(original, _store.Get(id));
        Assert.Equal("Alternative", child.Title);
        Assert.Equal(id, child.ParentId);
        Assert.Equal(parent.Workspace, child.Workspace);
        Assert.Equal(parent.Model, child.Model);
        Assert.Equal(_route, _peer.Destination(child.Id).Route);
        Assert.Equal("", child.Draft);
        Assert.Equal(0, child.InputTokens + child.OutputTokens);
        Assert.False(child.Pinned);
        Assert.Empty(_store.QueuedInputs(child.Id));
        Assert.Null(_store.GetLoop(child.Id));
        Assert.Null(_store.GetGoal(child.Id));
        var visible = _store.Messages(child.Id);
        Assert.Equal(first.Concat(next).Select(m => m.Content), visible.Select(m => m.Content));
        Assert.Equal(first[1].Attachments, visible[1].Attachments);
        Assert.Equal(first[2].Reasoning, visible[2].Reasoning);
        Assert.All(visible, row => Assert.True(row.Sequence > next[^1].Sequence));
        var active = _store.ActiveMessages(child.Id);
        Assert.Equal(["native instructions", "first summary", "second summary", "tail"], active.Select(m => m.Content));
        Assert.Equal(visible[2].Sequence, active[1].Sequence);
        Assert.Equal(visible[4].Sequence, active[2].Sequence);
        _store.Compact(child.Id, active[2].Sequence, new("user", "replacement"), active[0].Sequence);
        Assert.Equal(["native instructions", "replacement", "tail"], _store.ActiveMessages(child.Id).Select(m => m.Content));
        Assert.Equal(active.Select(m => m.Content), _store.ActiveMessages(id).Select(m => m.Content));
        Assert.Equal(2, Browse("middle").Count);
        Assert.Empty(Browse("summary"));
    }

    [Fact]
    public void PartialBranchOmitsSummariesBeyondItsBoundaryAndReplaysTheCutRange()
    {
        var id = New("source").Id;
        var rows = _store.AppendBatch(id, [
            new("user", "first"), new("assistant", "answer"), new("user", "next"),
            new("assistant", "future"), new("user", "last")
        ]);
        _store.EnsureSystemPrompt(id, "system prefix");
        _store.Compact(id, rows[1].Sequence, new("user", "early summary"));
        _store.Compact(id, rows[3].Sequence, new("user", "future summary"), rows[1].Sequence);
        var branch = _store.BranchPrivate(id, rows[2].Sequence, null);
        var active = _peer.ActiveMessages(branch.Id);
        Assert.Equal(["system prefix", "early summary", "next"], active.Select(m => m.Content));
        Assert.Equal(0, active[0].Sequence);
        Assert.Equal(["first", "answer", "next"], _store.Messages(branch.Id).Select(m => m.Content));
        Assert.DoesNotContain("future", _peer.ExportJson(branch.Id));
        Assert.Throws<ArgumentException>(() => _store.BranchPrivate(id, active[1].Sequence, null));
        var imported = _store.ImportJson(_store.ExportJson(id));
        var copy = _store.BranchPrivate(_store.SelectPrivate(imported.Id), null);
        Assert.Equal(_store.Messages(imported.Id).Select(m => m.Content), _store.Messages(copy.Id).Select(m => m.Content));
        Assert.Equal(_store.ActiveMessages(imported.Id).Select(m => m.Content), _store.ActiveMessages(copy.Id).Select(m => m.Content));
    }

    [Fact]
    public void ReplacingAnImportedHandoffPreservesItsLogicalPositionOnANewBranch()
    {
        var imported = _store.ImportJson("""
            [
                {"role":"user","content":"question","active":false,"compacted":true},
                {"role":"user","content":"handoff","_compressed_summary":true},
                {"role":"assistant","content":"later"}
            ]
            """);
        var active = _store.ActiveMessages(imported.Id);
        Assert.Equal(["handoff", "later"], active.Select(row => row.Content));
        _store.Compact(imported.Id, active[0].Sequence, new("user", "replacement"));
        var child = _store.BranchPrivate(_store.SelectPrivate(imported.Id), null);
        Assert.Equal(["replacement", "later"], _store.ActiveMessages(child.Id).Select(row => row.Content));
        Assert.Equal(["question", "later"], _store.Messages(child.Id).Select(row => row.Content));
    }

    [Fact]
    public void InteractiveCopiesRejectEmptyHistoriesSplitToolsAndNameCollisions()
    {
        var source = New("Design");
        var taken = New("Design #2");
        _store.Create("Design #3", apiManaged: true);
        Assert.Throws<InvalidOperationException>(() => _store.BranchPrivate(_store.SelectPrivate(source.Id), "child"));
        var rows = _store.AppendBatch(source.Id, [
            new("system", "instructions"), new("user", "go"),
            new("assistant", "", [new ToolCall("call", "function", "{}")]),
            new("tool", "result", ToolCallId: "call"), new("assistant", "done")
        ]);
        Assert.Throws<InvalidOperationException>(() => _store.BranchPrivate(source.Id, rows[0].Sequence, null));
        Assert.Throws<ArgumentException>(() => _store.BranchPrivate(source.Id, rows[2].Sequence, null));
        var selected = _store.SelectPrivate(source.Id);
        Assert.Throws<ArgumentException>(() => _store.BranchPrivate(selected, "DESIGN"));
        Assert.Throws<ArgumentException>(() => _store.BranchPrivate(selected, "design #2"));
        Assert.Throws<ArgumentException>(() => _store.RenamePrivate(selected, taken.Title));
        Assert.Throws<ArgumentException>(() => _store.BranchPrivate(selected, "bad\u202etext"));
        Assert.Equal("Design #3", _store.BranchPrivate(selected, null).Title);
        _peer.Archive(source.Id, true);
        Assert.Throws<InvalidOperationException>(() => _store.BranchPrivate(source.Id, null, "child"));
    }

    [Fact]
    public void BranchRefusesAnInterruptedParallelToolBatchUntilTheMissingResultIsRecorded()
    {
        var source = New("Interrupted");
        var pending = _store.AppendBatch(source.Id, [
            new("user", "go"),
            new("assistant", "", [new ToolCall("one", "read", "{}"), new ToolCall("two", "read", "{}")]),
            new("tool", "second", ToolCallId: "two")
        ]);
        var selected = _store.SelectPrivate(source.Id);
        Assert.Throws<InvalidOperationException>(() => _store.BranchPrivate(selected, null));
        Assert.Throws<InvalidOperationException>(() => _store.BranchPrivate(source.Id, pending[2].Sequence, null));
        Assert.Single(_peer.List());
        var final = _peer.Append(source.Id, new("tool", "first", ToolCallId: "one"));
        Assert.Throws<InvalidOperationException>(() => _store.BranchPrivate(selected, null));
        Assert.Throws<ArgumentException>(() => _store.BranchPrivate(source.Id, pending[2].Sequence, null));
        var first = _store.BranchPrivate(source.Id, pending[0].Sequence, null);
        Assert.Equal("go", Assert.Single(_peer.Messages(first.Id)).Content);
        var complete = _store.BranchPrivate(source.Id, final.Sequence, null);
        Assert.Equal(["go", "", "second", "first"], _peer.Messages(complete.Id).Select(row => row.Content));
    }

    [Fact]
    public void ApiCopyChecksExactWorkspaceAndScopeWhilePrivateCopyRequiresItsOwnProviderReview()
    {
        var local = New("duplicate");
        _store.Append(local.Id, new("user", "private"));
        var api = _store.Create("duplicate", "/work", "model", apiManaged: true);
        _store.Append(api.Id, new("user", "shared"));
        Assert.Throws<KeyNotFoundException>(() => _store.BranchApi(local.Id, "/work"));
        Assert.Throws<KeyNotFoundException>(() => _store.Branch(local.Id, apiManaged: true));
        Assert.Throws<KeyNotFoundException>(() => _store.BranchApi(api.Id, "/WORK"));
        Assert.Throws<KeyNotFoundException>(() => _store.BranchApi(api.Id, null));
        using var other = new SessionStore(Database, "other");
        Assert.Throws<KeyNotFoundException>(() => other.BranchApi(api.Id, "/work"));
        var remote = _store.BranchApi(api.Id, "/work", local.Title);
        Assert.True(remote.ApiManaged);
        Assert.Null(_store.Destination(remote.Id).Route);
        Assert.Throws<KeyNotFoundException>(() => _store.SelectPrivate(remote.Id));
        Assert.Throws<InvalidOperationException>(() => _store.SaveDraft(remote.Id, "private"));
        Assert.Equal(local.Id, _store.SelectPrivate(local.Title).Id);
        var copy = _store.BranchPrivate(api.Id, null, "for review");
        Assert.False(copy.ApiManaged);
        Assert.Null(_peer.Destination(copy.Id).Route);
        Assert.Equal("shared", Assert.Single(_peer.Messages(copy.Id)).Content);
        Assert.Equal("shared", Assert.Single(_peer.Messages(remote.Id)).Content);
        _peer.Archive(api.Id, true);
        Assert.Throws<InvalidOperationException>(() => _store.BranchApi(api.Id, "/work"));
    }
}
