using System.Text.Json;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class RetentionTests
{
    [Theory]
    [InlineData("pin")]
    [InlineData("draft")]
    [InlineData("queue")]
    [InlineData("goal")]
    [InlineData("loop")]
    [InlineData("unfinished")]
    [InlineData("plan")]
    [InlineData("tool")]
    [InlineData("worker")]
    [InlineData("worker receipt")]
    [InlineData("side job")]
    [InlineData("side receipt")]
    [InlineData("progress")]
    [InlineData("legacy")]
    [InlineData("proposal")]
    [InlineData("interrupted write")]
    [InlineData("rejected write")]
    public void Protected_activity_and_receipts_stay_in_place(string kind)
    {
        string id = Chat();
        _store.AppendBatch(id, [new("user", "question"), new("assistant", "answer")]);
        switch (kind)
        {
            case "pin": _store.Pin(id, true); break;
            case "draft": _store.SaveDraft(id, "   "); break;
            case "queue": _store.EnqueueInput(id, "held", []); break;
            case "goal": _store.SetGoal(id, "Verify output", 2); break;
            case "loop": _store.SetLoop(id, "Review work", null, 2); break;
            case "unfinished": _store.AppendBatch(id, [new("user", "no reply")]); break;
            case "plan":
                _store.AppendBatch(id, [new("assistant", "", [new ToolCall("step", "todo_list", "{}")]),
                    new("tool", """{"todos":[]}""", ToolCallId: "step", ToolName: "todo_list"), new("assistant", "ok")]);
                break;
            case "tool":
                _store.AppendBatch(id, [new("tool", "receipt", ToolCallId: "a"), new("assistant", "ok")]);
                Sql("UPDATE messages SET visible=0 WHERE session_id=$id AND role='tool'", id);
                break;
            case "worker":
            case "worker receipt":
                var worker = Assert.Single(_store.StartWorkers(id, 1));
                if (kind == "worker receipt") Assert.True(_store.FinishWorker(id, worker.Id, WorkerStatus.Completed, "result"));
                break;
            case "side job":
            case "side receipt":
                var (session, route) = _store.ReadSideDestination(id);
                using (var job = _store.StartSideJob(session, route, SideJobKind.Background, "model"))
                    if (kind == "side receipt") Assert.True(_store.FinishSideJob(job, SideJobStatus.Completed, "result"));
                break;
            case "progress":
                _store.SaveReviewProgress(id, _store.Messages(id).Last().Sequence, 0);
                break;
            case "legacy":
                Sql("INSERT INTO legacy_lifetimes VALUES(1,'work',$id,'unsettled','','')", id);
                break;
            case "proposal":
            case "interrupted write":
            case "rejected write":
                var mode = _store.SetLibraryMode(_store.GetLibraryMode("memory"), true);
                var plan = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    Area = "memory", Target = "user", Category = (string?)null, Action = "update",
                    Files = new[] { new { Path = "memories/USER.md", Before = "old"u8.ToArray(), After = "new"u8.ToArray() } },
                    Teaching = false, Identity = new string('a', 64)
                });
                var proposal = _store.StageLibraryItem(id, "chat", mode, plan);
                var review = _store.ReadLibraryItem(proposal.Id)!;
                if (kind == "rejected write") _store.RejectLibraryItem(review);
                if (kind == "interrupted write")
                {
                    using var claim = _store.ClaimLibraryItem(review);
                    _store.FinishLibraryItem(claim, LibraryStatus.Interrupted);
                }
                break;
        }
        _store.ArchiveInteractive(id, true);
        Assert.Empty(Review());
        Assert.NotNull(_store.Get(id));
    }

    [Fact]
    public void A_branch_protects_its_parent_even_after_the_link_disappears()
    {
        string id = Chat();
        _store.AppendBatch(id, [new("user", "question"), new("assistant", "answer")]);
        var old = Archive(id);
        var child = _store.Branch(id);
        _store.ArchiveInteractive(child.Id, true);
        Assert.Empty(Review());
        _peer.Dispose();
        Assert.False(_store.TryDeleteRetained(old, () => true, Token, Policy));
        _store.Delete(child.Id);
        Assert.Empty(Review());
        Assert.NotNull(_store.Get(id));
    }

    [Theory]
    [InlineData("api")]
    [InlineData("queue")]
    [InlineData("receipt")]
    [InlineData("legacy")]
    public void Database_protections_are_rechecked_before_invoking_approval(string change)
    {
        string id = Chat();
        var viewed = Archive(id);
        _peer.Dispose();
        Sql(change switch
        {
            "api" => "INSERT INTO api_managed VALUES($id)",
            "queue" => "INSERT INTO queued_inputs(id,session_id,content,names,attachments) VALUES('pending',$id,'text','[]','[]')",
            "receipt" => "INSERT INTO review_progress VALUES($id,0,0)",
            _ => "INSERT INTO legacy_lifetimes VALUES(1,'work',$id,'orphan','','')"
        }, id);
        Assert.False(_store.TryDeleteRetained(viewed, () => throw new InvalidOperationException(), Token, Policy));
        Assert.Empty(Review());
        Assert.NotNull(_store.Get(id));
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("pin")]
    [InlineData("rename")]
    public void Editing_an_old_archive_restarts_its_inactive_period(string kind)
    {
        string id = Chat();
        Archive(id);
        var old = DateTimeOffset.UtcNow.AddDays(-40);
        Sql($"""
            UPDATE sessions SET created={old.UtcTicks - 1},updated={old.UtcTicks} WHERE id=$id;
            UPDATE retention_origins SET created={old.UtcTicks - 1},archived_at={old.UtcTicks},activity=0 WHERE session_id=$id;
            """, id);
        Assert.Single(_store.ReviewRetention(old, token: Token));
        switch (kind)
        {
            case "draft":
                _peer.SaveDraft(id, "changed");
                Assert.True(_peer.TrySaveDraft(id, "changed", ""));
                break;
            case "pin":
                _peer.Pin(id, true);
                _peer.Pin(id, false);
                break;
            case "rename":
                _peer.Rename(id, "new title");
                break;
        }
        Assert.Empty(_store.ReviewRetention(old.AddDays(1), token: Token));
        Assert.True(Assert.Single(Review()).UpdatedAt > old.AddDays(1));
    }

    private sealed class DraftGuard(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    [Fact]
    public void All_edits_to_existing_drafts_take_the_guard_before_entering_the_writer()
    {
        string id = Chat();
        int claims = 0, releases = 0;
        _store.BeforeDraftWrite = key =>
        {
            Assert.Equal(id, key);
            _peer.Pin(id, true);
            claims++;
            return new DraftGuard(() => releases++);
        };
        _store.SaveDraft(id, "draft");
        Assert.False(_store.TrySaveDraft(id, "wrong", ""));
        Assert.True(_store.TrySaveDraft(id, "draft", "queued"));
        _store.EnqueueInput(id, "queued", [], expectedDraft: "queued");
        Assert.Equal(4, claims);
        Assert.Equal(4, releases);
        Assert.Empty(_store.Get(id)!.Draft);
        _store.BeforeDraftWrite = _ => throw new IOException("Busy");
        Assert.Throws<IOException>(() => _store.SaveDraft(id, "late"));
        Assert.Empty(_store.Get(id)!.Draft);
    }
}
