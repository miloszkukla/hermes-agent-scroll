using Hermes.Routines;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private RoutinePreview Reminder(string text = "water the balcony plants", string delivery = "local") =>
        _host.PreviewBlueprint("custom-reminder", new Dictionary<string, string>
        {
            ["what"] = text, ["time"] = DateTime.Now.AddHours(3).ToString("HH:mm"),
            ["recurrence"] = "weekdays", ["deliver"] = delivery
        });

    [Fact]
    public void BlueprintCommandResolvesUniqueNamesAndKeepsQuotedFieldsLiteral()
    {
        Assert.Equal(16, BlueprintCommand.Parse("").Candidates.Count);
        var selected = BlueprintCommand.Parse("""Custom-reminder WHAT="check \"new\" builds" time=07:30""");
        Assert.Equal("custom-reminder", Assert.Single(selected.Candidates).Key);
        Assert.Equal("check \"new\" builds", selected.Values["what"]);
        Assert.Equal("07:30", selected.Values["time"]);
        Assert.Equal("habit-checkin", Assert.Single(BlueprintCommand.Parse("hab").Candidates).Key);
        Assert.Equal("custom-reminder", Assert.Single(BlueprintCommand.Parse("custom-remindr").Candidates).Key);
        Assert.Equal(["weekly-review", "meal-plan"], BlueprintCommand.Parse("week").Candidates.Select(x => x.Key));
        Assert.Empty(BlueprintCommand.Parse("zzzzzzzzzzzz").Candidates);
        Assert.Empty(_provider.Requests);
    }

    [Theory]
    [InlineData("custom-reminder time=7:00 TIME=17:00")]
    [InlineData("custom-reminder what='unclosed")]
    [InlineData("custom-reminder foo=all")]
    [InlineData("custom-reminder what=\"\"")]
    [InlineData("custom-reminder what=two words")]
    [InlineData("custom-reminder what=done\n/approve")]
    [InlineData("custom-reminder what=sk-syntheticCredential123")]
    [InlineData("custom-reminder what=done\u202e")]
    [InlineData("time=17:30")]
    public void BlueprintCommandRejectsUnsafeOrAmbiguousFields(string text) =>
        Assert.Throws<ArgumentException>(() => BlueprintCommand.Parse(text));

    [Theory]
    [InlineData("catalog yes")]
    [InlineData("list yes")]
    [InlineData("clear all")]
    [InlineData("from-chat y")]
    [InlineData("delete 1")]
    [InlineData("accept")]
    [InlineData("accept 1\ny")]
    [InlineData("accept sk-syntheticSecretABC1234")]
    public void SuggestionCommandRejectsPastedDecisionsOrUnknownOptions(string text) =>
        Assert.Throws<ArgumentException>(() => SuggestionCommand.Parse(text));

    [Fact]
    public void BlueprintListSeparatesRunnableFormsFromUnavailableServiceRequirements()
    {
        string[] available = ["bill-renewal-watch", "custom-reminder", "gratitude-journal",
            "habit-checkin", "hydration-move", "meal-plan", "on-this-day"];
        var all = BlueprintCatalog.All.Select(x => x.Key).ToArray();
        Assert.Equal(available, all.Where(key => _host.BlueprintBlocker(key) == null).Order());
        foreach (var key in all.Except(available).Append("unknown"))
        {
            var ex = Assert.Throws<InvalidOperationException>(() => _host.PreviewBlueprint(key, new Dictionary<string, string>()));
            Assert.Equal(_host.BlueprintBlocker(key), ex.Message);
        }
        foreach (var key in available)
        {
            var preview = _host.PreviewBlueprint(key, new Dictionary<string, string>());
            var spec = BlueprintCatalog.Fill(key);
            Assert.Equal(spec.Prompt, preview.Draft.Prompt);
            Assert.Equal(spec.RoutineSchedule, preview.Draft.Schedule);
            Assert.False(preview.Draft.CatchUp);
            Assert.Null(preview.Draft.Workspace);
            Assert.Null(preview.Draft.Delivery);
            Assert.Equal(3, preview.NextOccurrences.Count);
            Assert.True(preview.NextOccurrences.SequenceEqual(preview.NextOccurrences.Order()));
            Assert.Contains(preview.Draft.Prompt, preview.Content);
            Assert.Contains("Local routine inbox only", preview.Content);
            Assert.Contains(_host.Settings.BaseUrl, preview.Content);
        }
        Assert.Empty(_host.Routines.List());
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task BlueprintCommitRetainsTheReviewedPromptAndCreatesOnlyOneRunnableJob()
    {
        var preview = Reminder();
        Assert.Contains("Remind the user: water the balcony plants", preview.Content);
        Assert.Contains("1-5", preview.Draft.Schedule);
        Assert.Empty(_host.Routines.List());
        using var other = new AgentHost(_profile);
        Assert.Throws<InvalidOperationException>(() => other.CommitRoutine(preview));
        _host.RememberSession(_host.CreateChat("Current chat").Id);
        string id = _host.CommitRoutine(preview);
        Assert.Equal(id, _host.CommitRoutine(preview));
        var job = Assert.Single(other.Routines.List());
        Assert.Equal(preview.Draft, job.Draft);
        Assert.Equal(preview.NextOccurrences[0], job.NextRunAt);
        Assert.Empty(_provider.Requests);
        var result = await _host.Routines.RunNowAsync(id, Token);
        Assert.Equal(RoutineRunStatus.Succeeded, result.Status);
        Assert.Equal(job.Prompt, Assert.Single(_provider.Requests).Messages[^1].Content);
        Assert.Empty(_channels.Sent);
    }

    [Fact]
    public async Task BlueprintExternalDeliveryRequiresTheExactReviewedRecipient()
    {
        var preview = Reminder(delivery: "briefing");
        Assert.Equal(_channels.Recipient, preview.Draft.Delivery);
        Assert.Contains("briefing via matrix at team", preview.Content);
        Assert.DoesNotContain(_channels.Recipient.Fingerprint, preview.Content);
        Assert.Throws<ArgumentException>(() => Reminder(delivery: "origin"));
        Assert.Throws<InvalidOperationException>(() => Reminder(delivery: "team"));
        _channels.Recipient = new("briefing", new string('b', 64));
        Assert.Throws<InvalidOperationException>(() => _host.CommitRoutine(preview));
        Assert.Empty(_host.Routines.List());
        var id = _host.CommitRoutine(Reminder(delivery: "briefing"));
        Assert.Empty(_provider.Requests);
        Assert.Empty(_channels.Sent);
        Assert.Equal(RoutineRunStatus.Succeeded, (await _host.Routines.RunNowAsync(id, Token)).Status);
        Assert.Equal("Done", Assert.Single(_channels.Sent));
        Assert.Empty(Assert.Single(_provider.Requests).Tools);
    }

    [Theory]
    [InlineData("access")]
    [InlineData("model")]
    [InlineData("key")]
    [InlineData("environment")]
    [InlineData("disabled")]
    [InlineData("pause")]
    [InlineData("other-process")]
    public void BlueprintConsentExpiresOnAChangedRouteOrPolicy(string change)
    {
        string name = "HERMES_TEMPLATE_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(name, "first-credential");
        try
        {
            _host.Configure(_host.Settings with { KeyVariable = name });
            var preview = Reminder();
            Assert.DoesNotContain("first-credential", preview.Content);
            var settings = _host.Settings;
            switch (change)
            {
                case "access": _host.ConfigureTemporary(settings with { Access = AccessMode.Chat }); break;
                case "model": _host.ConfigureTemporary(settings with { Model = "other" }); break;
                case "key": _host.ConfigureTemporary(settings, "other-credential"); break;
                case "environment": Environment.SetEnvironmentVariable(name, "updated-credential"); break;
                case "disabled": _host.Configure(settings with { DisabledToolsets = Toolset.Routines }); break;
                case "pause": _host.Pause.Engage(); break;
                case "other-process": _profile.Save(settings with { Model = "new-model" }); break;
            }
            Assert.ThrowsAny<InvalidOperationException>(() => _host.CommitRoutine(preview));
            Assert.Empty(_host.Routines.List());
            Assert.Empty(_provider.Requests);
        }
        finally { Environment.SetEnvironmentVariable(name, null); }
    }

    [Fact]
    public void BlueprintFieldsCannotPublishActiveOrSavedKeys()
    {
        string name = "HERMES_TEMPLATE_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(name, "hidden-key-in-profile");
        try
        {
            _host.Configure(_host.Settings with { KeyVariable = name });
            _host.ConfigureTemporary(_host.Settings with { KeyVariable = "" }, "hidden-key-in-process");
            foreach (var secret in new[] { "hidden-key-in-profile", "hidden-key-in-process" })
            {
                var error = Assert.Throws<InvalidOperationException>(() => Reminder("Check " + secret));
                Assert.DoesNotContain(secret, error.Message);
            }
            Assert.Empty(_host.Routines.List());
        }
        finally { Environment.SetEnvironmentVariable(name, null); }
    }

    [Fact]
    public void StarterCatalogRequiresOneMoreReviewAndPreservesDecisionsAcrossClients()
    {
        var notice = _host.StarterSuggestionReview();
        Assert.Empty(_host.Routines.Suggestions());
        var starters = _host.AddStarterSuggestions();
        Assert.Equal(4, starters.Count);
        Assert.All(starters, entry => Assert.Contains(entry.Title, notice));
        Assert.Empty(_host.AddStarterSuggestions());
        Assert.Empty(_host.Routines.List());
        foreach (var item in starters.Skip(1))
            Assert.Throws<InvalidOperationException>(() => _host.PreviewSuggestion(item));
        var greeting = _host.PreviewSuggestion(starters[0]);
        Assert.Contains("Use only the fallback", greeting.Content);
        Assert.Null(greeting.Draft.Delivery);
        string id = _host.CommitRoutine(greeting);
        Assert.Equal(id, _host.CommitRoutine(greeting));
        using var second = new AgentHost(_profile);
        Assert.Equal(id, second.Routines.AcceptedRoutineId(starters[0].Id));
        Assert.True(_host.Routines.DismissSuggestion(starters[1]));
        Assert.Empty(second.AddStarterSuggestions());
        Assert.Equal(1, second.Routines.ClearAcceptedSuggestions(second.Routines.AcceptedSuggestionIds()));
        Assert.Equal(starters[0].DedupKey, Assert.Single(_host.AddStarterSuggestions()).DedupKey);
        Assert.Equal(id, Assert.Single(second.Routines.List()).Id);
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public void SuggestionNumberNeverRetargetsAfterASecondClientResolvesAnEarlierItem()
    {
        var shown = _host.AddStarterSuggestions();
        Assert.Throws<InvalidOperationException>(() => _host.ResolveSuggestion("2", null));
        using var other = new AgentHost(_profile);
        var first = other.ResolveSuggestion(shown[0].Id, null);
        var preview = _host.PreviewSuggestion(shown[0]);
        Assert.True(other.Routines.DismissSuggestion(first));
        Assert.Throws<InvalidOperationException>(() => _host.CommitRoutine(preview));
        Assert.Throws<InvalidOperationException>(() => _host.ResolveSuggestion("1", shown));
        Assert.Same(shown[1], _host.ResolveSuggestion("2", shown));
        Assert.Equal(shown[1].Id, _host.ResolveSuggestion(shown[1].Title.ToLowerInvariant(), null).Id);
        Assert.Equal(shown[1].Id, _host.ResolveSuggestion(shown[1].Id.ToUpperInvariant(), null).Id);
        Assert.Empty(_host.Routines.List());
    }

    [Theory]
    [InlineData("catalog")]
    [InlineData("integration")]
    [InlineData("blueprint")]
    public void SuggestionClaimsDoNotTurnUntrustedPromptsIntoCatalogEntries(string source)
    {
        var pending = _host.Routines.Suggest("Daily briefing", "Unverified draft", source, "catalog:daily-briefing",
            new("Daily briefing", "Read the work journal", "0 8 * * *"));
        Assert.NotNull(pending);
        Assert.Throws<InvalidOperationException>(() => _host.PreviewSuggestion(pending));
        Assert.True(_host.Routines.DismissSuggestion(pending));
        Assert.Empty(_host.Routines.List());
    }
}
