using System.Globalization;

namespace Hermes.Application.Tests;

public sealed class LoopCommandTests
{
    [Theory]
    [InlineData("", LoopAction.Show)]
    [InlineData("  ", LoopAction.Show)]
    [InlineData("STATUS", LoopAction.Show)]
    [InlineData("show", LoopAction.Show)]
    [InlineData(" Pause ", LoopAction.Pause)]
    [InlineData("Resume", LoopAction.Resume)]
    [InlineData("stop", LoopAction.Stop)]
    [InlineData("clear", LoopAction.Stop)]
    [InlineData("cancel", LoopAction.Stop)]
    [InlineData("off", LoopAction.Stop)]
    [InlineData("help", LoopAction.Help)]
    [InlineData("--help", LoopAction.Help)]
    [InlineData("-h", LoopAction.Help)]
    public void StandaloneControlsNeverStartATurn(string input, LoopAction action) =>
        Assert.Equal(new LoopCommand(action), LoopCommand.Parse(input));

    [Theory]
    [InlineData("30s", 30)]
    [InlineData("90sec", 90)]
    [InlineData("45secs", 45)]
    [InlineData("60second", 60)]
    [InlineData("130SECONDS", 130)]
    [InlineData("5M", 300)]
    [InlineData("10min", 600)]
    [InlineData("1.5mins", 90)]
    [InlineData("0.5minute", 30)]
    [InlineData("2minutes", 120)]
    [InlineData("1.5h", 5400)]
    [InlineData("1hr", 3600)]
    [InlineData("3hrs", 10800)]
    [InlineData("1hour", 3600)]
    [InlineData("2hours", 7200)]
    [InlineData("1d", 86400)]
    [InlineData("1day", 86400)]
    [InlineData("0.5days", 43200)]
    [InlineData("1h30m", 5400)]
    [InlineData("0h0m30s", 30)]
    [InlineData("3H05M20s", 11120)]
    [InlineData("24h", 86400)]
    [InlineData("1440m", 86400)]
    [InlineData("86400s", 86400)]
    [InlineData("30.99sec", 30)]
    public void FixedIntervalsMatchSingleAndCompoundMainSpellings(string interval, int seconds)
    {
        var expected = new LoopCommand(LoopAction.Start, "Inspect CI", seconds, 5);
        Assert.Equal(expected, LoopCommand.Parse(interval + " Inspect CI"));
        Assert.Equal(expected, LoopCommand.Parse("EVERY " + interval + " Inspect CI"));
    }

    [Theory]
    [InlineData("3 things to verify")]
    [InlineData(".NET diagnostics")]
    [InlineData("keep fixing tests until green")]
    [InlineData("Check 🔎 and report")]
    [InlineData("Use git-diff--stat for the report")]
    public void PlainTextRemainsSelfPacedAndBounded(string prompt)
    {
        var command = LoopCommand.Parse(prompt);
        Assert.Equal(LoopAction.Start, command.Action);
        Assert.Equal(prompt, command.Prompt);
        Assert.Null(command.IntervalSeconds);
        Assert.Null(command.Until);
        Assert.Equal(5, command.Times);
        Assert.False(command.Later);
    }

    [Theory]
    [InlineData("every 2m poll CI --later --times 100 --until it is green")]
    [InlineData("--later 2m poll CI --until it is green --times 100")]
    [InlineData("2m poll CI --times 100 --until it is green --later")]
    [InlineData("--times 100 every 2m poll CI --until it is green --later")]
    [InlineData("2m poll --later CI --until it --times 100 is green")]
    public void FlagsAreRemovedWithoutChangingTheConditionOrOtherWords(string input) =>
        Assert.Equal(new LoopCommand(LoopAction.Start, "poll CI", 120, 100, true, "it is green"), LoopCommand.Parse(input));

    [Fact]
    public void DelayedSelfPacingRetainsThePromptAndStopConditionAsIndependentText()
    {
        var parsed = LoopCommand.Parse("  --later Check   CI\r\nthen\treport --until 5m remain\nwithout errors --times 1  ");
        Assert.Equal(new LoopCommand(LoopAction.Start, "Check   CI\nthen\treport", null, 1, true,
            "5m remain\nwithout errors"), parsed);
    }

    [Fact]
    public void LiteralAndSlashInputsRemainPromptText()
    {
        Assert.Equal(new LoopCommand(LoopAction.Start, "/recap", 600), LoopCommand.Parse("every 10m /recap"));
        Assert.Equal(new LoopCommand(LoopAction.Start, "pause after 1m"), LoopCommand.Parse("-- pause after 1m"));
        Assert.Equal(new LoopCommand(LoopAction.Start, "5m task --times 2"), LoopCommand.Parse("-- 5m task --times 2"));
        Assert.Equal(new LoopCommand(LoopAction.Start, "test --forever", 60, 2),
            LoopCommand.Parse("1m --times 2 -- test --forever"));
        Assert.Equal("run git status --short", LoopCommand.Parse("run git status -- --short").Prompt);
    }

    [Theory]
    [InlineData("pause now")]
    [InlineData("status --later")]
    [InlineData("resume 4")]
    [InlineData("off extra")]
    [InlineData("--later stop")]
    [InlineData("--help test")]
    [InlineData("5m -h")]
    [InlineData("every 1m -x")]
    [InlineData("--")]
    [InlineData("every")]
    [InlineData("every 4 check")]
    [InlineData("every every 1m check")]
    [InlineData("every now then")]
    [InlineData("5m")]
    [InlineData("5m --later")]
    [InlineData("--later")]
    [InlineData("--times 2")]
    [InlineData("--until ready")]
    [InlineData("5m --until ready")]
    [InlineData("check --until --times 5")]
    [InlineData("check --until ready --until done")]
    [InlineData("check --later --later")]
    [InlineData("check --times 1 --times 2")]
    [InlineData("check --times")]
    [InlineData("check --times 0")]
    [InlineData("check --times 101")]
    [InlineData("check --times +2")]
    [InlineData("check --times -1")]
    [InlineData("check --times 1.0")]
    [InlineData("check --times 999999999999999999999")]
    [InlineData("check --times=2")]
    [InlineData("check --until")]
    [InlineData("check --unknown")]
    [InlineData("--forever check")]
    [InlineData("5m check --times 1 --forever")]
    [InlineData("check --until ready --forever")]
    [InlineData("0s update")]
    [InlineData("0m update")]
    [InlineData("29s update")]
    [InlineData("29.99sec update")]
    [InlineData("24h1s update")]
    [InlineData("86400.1s update")]
    [InlineData("1.1d update")]
    [InlineData("99999999999999999999999999m update")]
    [InlineData("1m1h out of order")]
    [InlineData("5x check")]
    [InlineData("1.5h10m check")]
    [InlineData("5ms check")]
    [InlineData("５m check")]
    [InlineData("+5m check")]
    [InlineData("-5m check")]
    [InlineData(".5h check")]
    public void InvalidCommandsNeverFallThroughToSelfPacing(string input) =>
        Assert.Throws<ArgumentException>(() => LoopCommand.Parse(input));

    [Fact]
    public void SizeLimitsAndHiddenCharactersApplyToBothFieldsBeforeDispatch()
    {
        var text = new string('a', 4000);
        Assert.Equal(new LoopCommand(LoopAction.Start, text, Until: text), LoopCommand.Parse($"{text} --until {text}"));
        Assert.Throws<ArgumentException>(() => LoopCommand.Parse(text + "a"));
        Assert.Throws<ArgumentException>(() => LoopCommand.Parse("check --until " + text + "a"));
        foreach (char hidden in new[] { '\0', '\b', '\u001b', '\u200b', '\u202e', '\u2067', '\ud800' })
        {
            Assert.Throws<ArgumentException>(() => LoopCommand.Parse($"check{hidden}now"));
            Assert.Throws<ArgumentException>(() => LoopCommand.Parse($"check --until all{hidden}done"));
        }
        var error = Assert.Throws<ArgumentException>(() => LoopCommand.Parse("check --times private-value"));
        Assert.DoesNotContain("private-value", error.Message);
    }

    [Fact]
    public void FractionalIntervalsUseInvariantUnitsRegardlessOfTheHostCulture()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("pl-PL");
            Assert.Equal(90, LoopCommand.Parse("1.5m poll").IntervalSeconds);
            Assert.Throws<ArgumentException>(() => LoopCommand.Parse("1,5m poll"));
        }
        finally { CultureInfo.CurrentCulture = original; }
    }
}
