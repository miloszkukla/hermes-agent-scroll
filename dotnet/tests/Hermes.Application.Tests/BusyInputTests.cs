using Hermes.Runtime;

namespace Hermes.Application.Tests;

public sealed class BusyInputTests
{
    [Fact]
    public void ChoiceStaysInThisProfileAndNeverPersistsTemporaryProviderSettings()
    {
        var root = Directory.CreateTempSubdirectory("HermesBusy-");
        try
        {
            var profile = new Profile(root.FullName);
            using var host = new AgentHost(profile);
            var original = profile.Load();
            host.ConfigureTemporary(original with { Model = "private-override" });
            Assert.Equal(BusyInputMode.Default, host.BusyInput.Current);
            var older = new BusyInputSettings(profile);
            Assert.Equal(BusyInputMode.Default, older.Current);
            foreach (var choice in new[] { BusyInputMode.Queue, BusyInputMode.Interrupt, BusyInputMode.Steer })
            {
                host.BusyInput.Select(choice);
                Assert.Equal(choice, new BusyInputSettings(profile).Current);
                Assert.Equal(BusyInputMode.Default, older.Current);
                Assert.Equal(BusyInputMode.Default, new BusyInputSettings(new(root.FullName, "other")).Current);
                Assert.Throws<InvalidOperationException>(() => older.Select(BusyInputMode.Default));
            }
            host.BusyInput.Select(BusyInputMode.Default);
            Assert.Equal(BusyInputMode.Default, new BusyInputSettings(profile).Current);
            Assert.Equal(original, profile.Load());
            Assert.Equal("private-override", host.Settings.Model);
            File.WriteAllText(Path.Combine(profile.Home, "busy-input.json"), "\"interrupt\" trailing");
            var invalid = new BusyInputSettings(profile);
            Assert.Equal(BusyInputMode.Default, invalid.Current);
            Assert.Throws<InvalidDataException>(() => invalid.Select(BusyInputMode.Queue));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void CommandsDoNotBecomeBusyText()
    {
        Assert.Null(BusyInputSettings.Parse(""));
        Assert.Null(BusyInputSettings.Parse(" status "));
        Assert.Equal(BusyInputMode.Interrupt, BusyInputSettings.Parse("INTERRUPT"));
        Assert.Equal(BusyInputMode.Default, BusyInputSettings.Parse("default"));
        Assert.Throws<ArgumentException>(() => BusyInputSettings.Parse("queue next"));
        Assert.Throws<ArgumentException>(() => BusyInputSettings.Parse("interrupt\n"));
        Assert.True(BusyInputSettings.Plain("Use the earlier text."));
        foreach (var unsafeText in new[] { "/model other", "!run", "    /steer note", "@file:notes.md",
            "hermes-live:private", "line\nnext", "  ", "\u200ftext" })
            Assert.False(BusyInputSettings.Plain(unsafeText), unsafeText);
    }

    [Fact]
    public async Task EarlierTextCannotCrossAPromptOrTargetAnotherTurn()
    {
        using var first = new TurnSteering();
        using var second = new TurnSteering();
        var active = new BusyInputTurn(first, BusyInputMode.Interrupt);
        var successor = new BusyInputTurn(second, BusyInputMode.Interrupt);
        var early = active.Begin();
        Assert.NotNull(early);
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = active.PromptAsync(() => answer.Task);
        Assert.Null(active.Begin());
        Assert.False(active.TryAdmit(early, () => Assert.Fail("Pending prompt was bypassed.")));
        answer.SetResult(true);
        Assert.True(await pending);
        Assert.False(active.TryAdmit(early, () => Assert.Fail("Stale text was accepted.")));
        var fresh = active.Begin();
        Assert.False(successor.TryAdmit(fresh, () => Assert.Fail("Successor was interrupted.")));
        first.Dispose();
        Assert.False(active.TryAdmit(fresh, () => Assert.Fail("Completed turn was interrupted.")));
        Assert.True(second.AcceptsBusyInput);
    }
}
