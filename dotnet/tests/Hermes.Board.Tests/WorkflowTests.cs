namespace Hermes.Board.Tests;

public sealed class WorkflowTests : BoardFixture
{
    [Fact]
    public void FanInHonorsEveryParentAndInheritsTheFirstTenant()
    {
        var first = Board.Create("A", tenant: "left");
        var second = Board.Create("B", tenant: "right");
        var child = Board.Create("C", parents: [first.Id, second.Id, first.Id]);
        Assert.Equal("todo", child.Status);
        Assert.Equal("left", child.Tenant);
        Assert.Equal([first.Id, second.Id], Board.Details(child.Id).Parents.Select(t => t.Id));
        Assert.Equal(child.Id, Assert.Single(Board.Details(first.Id).Children).Id);
        Assert.Throws<InvalidOperationException>(() => Board.Transition(child.Id, "running"));
        Assert.Throws<InvalidOperationException>(() => Board.Transition(child.Id, "done"));
        var completed = Board.Transition(first.Id, "done", "Handoff");
        Assert.NotNull(completed.CompletedAt);
        Assert.Equal("todo", Board.Get(child.Id).Status);
        Board.Transition(second.Id, "archived");
        var promoted = Board.Details(child.Id);
        Assert.Equal("ready", promoted.Task.Status);
        Assert.Equal("Handoff", promoted.Parents[0].Result);
        Assert.Equal(["created", "dependency_wait", "promoted"], promoted.Events.Select(e => e.Kind));
        Board.Transition(first.Id, "ready");
        Assert.Equal("todo", Board.Get(child.Id).Status);
        Assert.Null(Board.Get(first.Id).CompletedAt);
        Assert.Equal("ready", Board.Unlink(first.Id, child.Id).Status);
    }

    [Fact]
    public void ALinkImmediatelyGatesReadyChildrenAndRejectsCyclesAndMissingParents()
    {
        var a = Board.Create("A");
        var b = Board.Create("B");
        var c = Board.Create("C", parents: [b.Id]);
        Assert.Equal("todo", Board.Link(a.Id, b.Id).Status);
        Board.Link(a.Id, b.Id);
        Assert.Single(Board.Details(b.Id).Parents);
        Assert.Throws<ArgumentException>(() => Board.Link(c.Id, a.Id));
        Assert.Throws<ArgumentException>(() => Board.Link(a.Id, a.Id));
        Assert.Throws<KeyNotFoundException>(() => Board.Create("Invalid", parents: [a.Id, "missing"]));
        Assert.Equal(3, Board.List().Count);
        Assert.Empty(Board.Details(a.Id).Parents);
        Assert.Equal("ready", Board.Unlink(a.Id, b.Id).Status);
        Assert.Equal("ready", Board.Unlink(a.Id, b.Id).Status);
        Assert.Empty(Board.Details(b.Id).Parents);
    }

    [Fact]
    public void TriageAndRunningRestrictionsHaveNoImplicitWorkerLaunch()
    {
        var parent = Board.Create("Parent");
        var task = Board.Create("Clarify", triage: true, parents: [parent.Id], assignee: "owner");
        Assert.Equal("triage", task.Status);
        Assert.Equal("todo", Board.Transition(task.Id, "ready").Status);
        Board.Transition(parent.Id, "done");
        var running = Board.Transition(task.Id, "running");
        Assert.NotNull(running.StartedAt);
        Assert.Throws<InvalidOperationException>(() => Board.Assign(task.Id, "elsewhere"));
        Assert.Throws<InvalidOperationException>(() => Board.Link(parent.Id, task.Id));
        Assert.Throws<InvalidOperationException>(() => Board.Transition(parent.Id, "ready"));
        Assert.Equal("running", Board.Get(task.Id).Status);
        Assert.Equal("owner", Board.Get(task.Id).Assignee);
    }

    [Fact]
    public void ReviewHandoffsAndBlockedReviewResumeRestoreOwnership()
    {
        var task = Board.Create("Change", assignee: "writer");
        Board.Transition(task.Id, "running");
        var review = Board.RequestReview(task.Id, "Tests passed", "editor");
        Assert.Equal("review", review.Status);
        Assert.Equal("editor", review.Assignee);
        Assert.Equal("Tests passed", review.Result);
        Assert.Equal("blocked", Board.Block(task.Id, "Needs notes", "needs_input").Status);
        Assert.Equal("review", Board.Unblock(task.Id).Status);
        var changes = Board.RequestChanges(task.Id, "Add context");
        Assert.Equal("ready", changes.Status);
        Assert.Equal("writer", changes.Assignee);
        Assert.Throws<InvalidOperationException>(() => Board.RequestChanges(task.Id, "Already returned"));
        var done = Board.Transition(task.Id, "done", "All clear");
        Assert.Equal("All clear", done.Result);
        Assert.Null(done.BlockKind);
        Assert.Equal(0, done.BlockRecurrences);
        Assert.Equal("changes_requested", Board.Details(task.Id).Events[^2].Kind);
    }

    [Fact]
    public void BlockLoopEscalatesToTriageAndDependencyWithNoParentNeedsInput()
    {
        var task = Board.Create("Needs help");
        var first = Board.Block(task.Id, "No parent", "dependency");
        Assert.Equal("blocked", first.Status);
        Assert.Equal("needs_input", first.BlockKind);
        Assert.Equal("ready", Board.Unblock(task.Id).Status);
        var repeated = Board.Block(task.Id, "Still missing", "needs_input");
        Assert.Equal("triage", repeated.Status);
        Assert.Equal(2, repeated.BlockRecurrences);
        Assert.Equal("block_loop_detected", Board.Details(task.Id).Events[^1].Kind);
        Assert.Throws<InvalidOperationException>(() => Board.Unblock(task.Id));
    }

    [Fact]
    public void ABlockedTaskReturnsToItsDependencyQueueUntilItsParentFinishes()
    {
        var parent = Board.Create("Parent");
        var child = Board.Create("Child");
        Board.Block(child.Id, "Waiting");
        Board.Link(parent.Id, child.Id);
        Assert.Equal("todo", Board.Unblock(child.Id).Status);
        Board.Transition(parent.Id, "done");
        Assert.Equal("ready", Board.Get(child.Id).Status);
    }
}
