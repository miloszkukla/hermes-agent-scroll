using System.IO.Compression;
using Hermes.Storage;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests
{
    [Theory]
    [InlineData("paused")]
    [InlineData("goal")]
    [InlineData("contract")]
    [InlineData("loop")]
    [InlineData("timer")]
    public void StandingGoalsAndLoopsStayOutOfPortableArchivesAndRestoredProfiles(string interrupted)
    {
        var source = Source;
        using var store = new SessionStore(source.SessionsPath, source.Name);
        var id = store.Create("Work").Id;
        store.Append(id, new("user", "Visible transcript"));
        var contract = interrupted == "contract" ? new GoalContract(Verification: "Compare local manifests") : null;
        var goal = store.SetGoal(id, "Local-only objective", 3, ["Keep this criterion local."], contract: contract);
        var loop = store.SetLoop(id, "Local-only repeated prompt", 120, 4, until: "Local-only condition");
        bool runningGoal = interrupted is "goal" or "contract";
        if (runningGoal)
            Execute(source.SessionsPath, $"""
                UPDATE session_goals SET status=1, turns_used=1, total_turns=1,
                    run_id='{Guid.NewGuid():N}', step_id='{Guid.NewGuid():N}'
                """);
        if (interrupted == "loop")
            Execute(source.SessionsPath, """
                UPDATE session_loops SET status=1, ticks_used=1, last_fired=updated,
                    run_id='private-loop-marker', tick_id='private-tick-marker'
                """);
        if (interrupted == "timer")
            Execute(source.SessionsPath, """
                UPDATE session_loops SET status=1, next_due=updated, run_id='private-loop-marker'
                """);
        var preview = ProfileBackup.Preview(source, Archive, Token);
        Assert.Contains(preview.Warnings, warning => warning.Contains("Standing goals and recurring chat loops"));
        ProfileBackup.Create(preview, Token);

        string staged = Path.Combine(_root.FullName, "inspect.db");
        using (var zip = ZipFile.OpenRead(Archive))
            zip.GetEntry("conversations.db")!.ExtractToFile(staged);
        using (var db = Open(staged))
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM session_goals";
            Assert.Equal(0L, command.ExecuteScalar());
            command.CommandText = "SELECT COUNT(*) FROM session_loops";
            Assert.Equal(0L, command.ExecuteScalar());
        }

        var restored = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        using var copy = new SessionStore(restored.SessionsPath, restored.Name);
        Assert.Equal("Visible transcript", Assert.Single(copy.Messages(id)).Content);
        Assert.Null(copy.GetGoal(id));
        Assert.Null(copy.GetLoop(id));
        Assert.Equal(goal.Revision, store.GetGoal(id)!.Revision);
        Assert.Equal(loop.Revision, store.GetLoop(id)!.Revision);
        Assert.Equal(runningGoal ? GoalStatus.Running : GoalStatus.Paused, store.GetGoal(id)!.Status);
        Assert.Equal(contract, store.GetGoal(id)!.Contract);
        Assert.Equal(interrupted is "loop" or "timer" ? LoopStatus.Running : LoopStatus.Paused, store.GetLoop(id)!.Status);
    }
}
