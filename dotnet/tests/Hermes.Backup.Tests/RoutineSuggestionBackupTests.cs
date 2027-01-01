using System.IO.Compression;
using System.Text;
using Hermes.Routines;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests
{
    [Fact]
    public void BackupContainsApprovedJobsButExcludesPrivateSuggestionsAndDecisionHistory()
    {
        var source = Source;
        var scheduler = new RoutineScheduler(source.RoutinesPath, (_, _) => Task.FromResult("Unused"));
        RoutineSuggestion Offer(string key, string prompt) =>
            Assert.IsType<RoutineSuggestion>(scheduler.Suggest($"Private suggestion {key}", "Private explanation",
                "catalog", key, new("Ordinary report", prompt, "every 2h")));
        var pending = Offer("still-pending", "Private pending content");
        var dismissed = Offer("declined", "Private declined content");
        var accepted = Offer("accepted", "This approved task can be backed up.");
        Assert.True(scheduler.DismissSuggestion(dismissed));
        string id = scheduler.CommitCreation(scheduler.ReviewSuggestion(accepted));
        var plan = ProfileBackup.Preview(source, Archive, Token);
        Assert.Equal(1, plan.Routines);
        ProfileBackup.Create(plan, Token);
        using (var zip = ZipFile.OpenRead(Archive))
        {
            using var stream = zip.GetEntry("routines.db")!.Open();
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            string image = Encoding.UTF8.GetString(bytes.ToArray());
            Assert.Contains("This approved task can be backed up.", image);
            foreach (var marker in new[] { pending.Id, dismissed.Id, accepted.Id, "Private suggestion", "Private explanation",
                "Private pending content", "Private declined content", "still-pending" })
                Assert.DoesNotContain(marker, image);
        }

        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        var restored = new RoutineScheduler(copy.RoutinesPath, (_, _) => Task.FromResult("Unused"));
        var job = Assert.Single(restored.List());
        Assert.Equal(id, job.Id);
        Assert.True(job.Paused);
        Assert.Empty(restored.Suggestions());
        Assert.Empty(restored.AcceptedSuggestionIds());
        Assert.Null(restored.AcceptedRoutineId(accepted.Id));
        foreach (var proposal in new[] { pending, dismissed, accepted })
            Assert.True(restored.CanSuggest(proposal.DedupKey));
        Assert.Equal(pending.Id, Assert.Single(scheduler.Suggestions()).Id);
        Assert.Equal(id, scheduler.AcceptedRoutineId(accepted.Id));
        Assert.False(scheduler.CanSuggest(dismissed.DedupKey));
    }
}
