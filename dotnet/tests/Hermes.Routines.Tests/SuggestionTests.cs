namespace Hermes.Routines.Tests;

public sealed partial class RoutineSchedulerTests
{
    private static RoutineSuggestion Offer(RoutineScheduler scheduler, string key = "catalog:weekly",
        string title = "Weekly summary", string source = "catalog", RoutineDraft? draft = null) =>
        Assert.IsType<RoutineSuggestion>(scheduler.Suggest(title, "Review last week's activity.", source, key,
            draft ?? new("Summary", "Summarize last week's activity.", "0 9 * * 1")));

    [Theory]
    [InlineData("catalog")]
    [InlineData("usage")]
    [InlineData("blueprint")]
    [InlineData("integration")]
    public async Task SuggestionsAreDurablePrivateOffersUntilExplicitAcceptance(string source)
    {
        int calls = 0;
        var scheduler = Open((_, _) => Task.FromResult((++calls).ToString()));
        var draft = new RoutineDraft("Check", "Report on the release.", "every 2h", "Europe/Warsaw");
        var item = Offer(scheduler, " weekly ", "  Weekly summary  ", source, draft);
        Assert.Equal("Weekly summary", item.Title);
        Assert.Equal("weekly", item.DedupKey);
        Assert.Equal(source, item.Source);
        Assert.Equal(_clock.GetUtcNow(), item.CreatedAt);
        Assert.Equal(draft, item.Draft);
        Assert.False(scheduler.CanSuggest("weekly"));
        Assert.Null(scheduler.Suggest("Repeat", "", "integration", " weekly ", draft));

        _clock.Advance(TimeSpan.FromDays(7));
        Assert.Equal(0, await scheduler.TickAsync(Token));
        Assert.Empty(scheduler.List());
        Assert.Empty(scheduler.Inbox());
        Assert.Equal(0, calls);
        var other = Open();
        var pending = Assert.Single(other.Suggestions());
        Assert.Equal(item.Id, pending.Id);
        Assert.Equal(item.Draft, pending.Draft);
        Assert.Equal(item.Id, other.FindSuggestion(item.Id)?.Id);
        Assert.Equal(item.Id, other.FindSuggestion(" wEEKLY Summary ")?.Id);
        Assert.Equal(item.Id, other.FindSuggestion("1")?.Id);
        Assert.Null(other.FindSuggestion("2"));
        Assert.Null(other.FindSuggestion("weekly"));
        Assert.Null(other.AcceptedRoutineId(item.Id));
        Assert.Empty(other.AcceptedSuggestionIds());
        var isolated = new RoutineScheduler(Path.Join(_home.FullName, "other", "routines.db"),
            (_, _) => Task.FromResult("Other profile"), _clock);
        Assert.Empty(isolated.Suggestions());
        Assert.True(isolated.CanSuggest("weekly"));
        Assert.Throws<InvalidOperationException>(() => isolated.DismissSuggestion(pending));
        Assert.Throws<InvalidOperationException>(() => isolated.ReviewSuggestion(pending));
    }

    [Fact]
    public void PendingReferencesCannotRebindADecisionToTheNextPositionOrAnAmbiguousTitle()
    {
        var scheduler = Open();
        var first = Offer(scheduler, "first");
        var second = Offer(scheduler, "second", "weekly SUMMARY");
        Assert.Throws<InvalidOperationException>(() => scheduler.FindSuggestion(first.Title));
        Assert.Equal(second.Id, scheduler.FindSuggestion("2")?.Id);
        var review = scheduler.ReviewSuggestion(first);
        var other = Open();
        Assert.True(other.DismissSuggestion(other.FindSuggestion("1")!));
        Assert.Equal(second.Id, scheduler.FindSuggestion("1")?.Id);
        Assert.False(scheduler.DismissSuggestion(first));
        Assert.Throws<InvalidOperationException>(() => scheduler.ReviewSuggestion(first));
        Assert.Throws<InvalidOperationException>(() => scheduler.CommitCreation(review));
        Assert.Empty(scheduler.List());
        Assert.Equal(second.Id, Assert.Single(scheduler.Suggestions()).Id);
        Assert.Equal(second.Id, scheduler.FindSuggestion(first.Title)?.Id);
        Assert.Null(scheduler.FindSuggestion(first.Id));
        Assert.False(scheduler.CanSuggest("first"));
        Assert.Null(scheduler.Suggest("First again", "", "usage", "first", second.Draft));
    }

    [Fact]
    public async Task EarlierNativeDatabasesGainSuggestionsWithoutChangingSchedulesOrHistory()
    {
        var old = Open();
        var job = old.Create(new("Existing", "Create a report.", "every hour"));
        var run = await old.RunNowAsync(job.Id, Token);
        var latest = old.Get(job.Id);
        Sql("DROP TABLE routine_suggestions");
        var migrated = Open();
        Assert.Empty(migrated.Suggestions());
        var item = Offer(migrated);
        var reopened = Open();
        Assert.Equal(item.Id, Assert.Single(reopened.Suggestions()).Id);
        Assert.Equal(latest, Assert.Single(reopened.List()));
        Assert.Equal(run, Assert.Single(reopened.History(job.Id)));
        Assert.Equal(run, reopened.GetInboxItem(run.Id));
    }

    [Fact]
    public async Task SeparateClientsCannotBothTakeTheLastPendingSlot()
    {
        var a = Open();
        var b = Open();
        for (int i = 0; i < 4; ++i) Offer(a, "existing-" + i);
        Assert.True(a.CanSuggest("one"));
        Assert.True(b.CanSuggest("two"));
        var draft = new RoutineDraft("Summary", "Check the release.", "every day");
        var pending = await RaceSuggestions<RoutineSuggestion?>(
            () => a.Suggest("Title", "", "usage", "one", draft),
            () => b.Suggest("Title", "", "usage", "two", draft));
        var last = Assert.Single(pending, row => row != null)!;
        Assert.Equal(last.Id, Open().FindSuggestion("5")?.Id);
        Assert.False(a.CanSuggest("another"));
    }

    [Fact]
    public void FivePendingSlotsAreSharedByClientsAndFillInOfferOrder()
    {
        var scheduler = Open();
        var other = Open();
        var items = Enumerable.Range(1, 5).Select(i => Offer(i % 2 == 0 ? scheduler : other, $"#{i}")).ToArray();
        Assert.Equal(items.Select(i => i.Id), scheduler.Suggestions().Select(i => i.Id));
        Assert.False(other.CanSuggest("#6"));
        Assert.Null(other.Suggest("Six", "", "usage", "#6", items[0].Draft));
        Assert.True(scheduler.DismissSuggestion(scheduler.FindSuggestion("2")!));
        Assert.True(other.CanSuggest("#6"));
        var latest = Offer(other, "#6");
        Assert.Equal(latest.Id, scheduler.FindSuggestion("5")?.Id);
        Assert.False(other.CanSuggest("#2"));
    }

    [Theory]
    [InlineData("", "Title", "weekly")]
    [InlineData("tool", "Title", "weekly")]
    [InlineData("Usage", "Title", "weekly")]
    [InlineData("catalog", " ", "weekly")]
    [InlineData("catalog", "Title", "\t")]
    [InlineData("catalog", "Title\u001b[0m", "weekly")]
    [InlineData("catalog", "Title", "key\u202eprivate")]
    public void InvalidSuggestionMetadataIsNeverStored(string source, string title, string key)
    {
        var scheduler = Open();
        Assert.ThrowsAny<ArgumentException>(() =>
            scheduler.Suggest(title, "", source, key, new("Weekly", "Summarize.", "0 9 * * 1")));
        Assert.Empty(scheduler.Suggestions());
        Assert.Empty(scheduler.List());
    }

    [Fact]
    public void OnlyUsageCanSelectAnExistingWorkspaceAndItIsRecheckedBeforeCommit()
    {
        var scheduler = Open();
        string folder = _home.CreateSubdirectory("project").FullName;
        var target = new ReportTarget("team", new string('a', 64));
        var draft = new RoutineDraft("Report", "Read the project notes.", "every 2h", Workspace: folder);
        foreach (var source in new[] { "catalog", "blueprint", "integration" })
            Assert.Throws<ArgumentException>(() => scheduler.Suggest("Report", "", source, "reports", draft));
        foreach (var source in new[] { "catalog", "blueprint", "integration", "usage" })
            Assert.Throws<ArgumentException>(() => scheduler.Suggest("Report", "", source, "reports",
                draft with { Workspace = null, Delivery = target }));
        Assert.Throws<ArgumentException>(() => scheduler.Suggest("Report", "", "usage", "reports",
            draft with { Workspace = "relative" }));
        Assert.Empty(scheduler.Suggestions());
        var proposal = Offer(scheduler, "reports", source: "usage", draft: draft);
        var reviewed = scheduler.ReviewSuggestion(proposal);
        Assert.Equal(folder, reviewed.Draft.Workspace);
        Assert.Null(reviewed.Draft.Delivery);
        Directory.Delete(folder);
        Assert.Throws<ArgumentException>(() => scheduler.CommitCreation(reviewed));
        Assert.Throws<ArgumentException>(() => scheduler.ReviewSuggestion(proposal));
        Assert.Empty(scheduler.List());
        Assert.True(scheduler.DismissSuggestion(Assert.Single(scheduler.Suggestions())));
    }

    [Fact]
    public async Task RoutineSessionDetectionIncludesActiveAndSilentRuns()
    {
        var observer = Open();
        bool observed = false;
        var scheduler = Linked((_, run, _) =>
        {
            run.LinkSession(Chat);
            observed = observer.IsRoutineSession(Chat);
            return Task.FromResult("[SILENT]");
        });
        var job = scheduler.Create(new("Silent", "Check status.", "every hour"));
        Assert.False(observer.IsRoutineSession(Chat));
        await scheduler.RunNowAsync(job.Id, Token);
        Assert.True(observed);
        Assert.Empty(observer.Inbox());
        Assert.True(Open().IsRoutineSession(Chat));
        Assert.False(observer.IsRoutineSession(Chat[..8]));
        Assert.False(observer.IsRoutineSession(Guid.NewGuid().ToString("N")));
    }
}
