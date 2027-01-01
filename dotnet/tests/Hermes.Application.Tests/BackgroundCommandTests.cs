using Hermes.Context;

namespace Hermes.Application.Tests;

public sealed class BackgroundCommandTests
{
    [Theory]
    [InlineData("/bg", "list files in the project", BackgroundAction.Run, "list files in the project")]
    [InlineData("/background", "stop any unused services", BackgroundAction.Run, "stop any unused services")]
    [InlineData("/bg", "-- --list", BackgroundAction.Run, "--list")]
    [InlineData("/bg", "-- /stop", BackgroundAction.Run, "/stop")]
    [InlineData("/bg", "  --list\t", BackgroundAction.List, "")]
    [InlineData("/bg", "--show bg_abc123", BackgroundAction.Show, "bg_abc123")]
    [InlineData("/background", "--stop\t123456", BackgroundAction.Stop, "123456")]
    [InlineData("/review", "", BackgroundAction.Review, "")]
    [InlineData("/review", "  review\nthis  ", BackgroundAction.Review, "review\nthis")]
    [InlineData("/review", "-- --stop ID", BackgroundAction.Review, "--stop ID")]
    public void SeparatesTasksFromControls(string command, string argument, BackgroundAction action, string value)
    {
        Assert.True(BackgroundCommand.IsCommand(command));
        Assert.Equal(new BackgroundCommand(action, value), BackgroundCommand.Parse(command, argument));
    }

    [Theory]
    [InlineData("/bgg", "thing")]
    [InlineData("/bg", "")]
    [InlineData("/bg", "--")]
    [InlineData("/bg", "--stop")]
    [InlineData("/bg", "--show this one")]
    [InlineData("/bg", "--list now")]
    [InlineData("/bg", "--stop ab\u200dcd")]
    [InlineData("/bg", "--unsafe")]
    [InlineData("/review", "--list")]
    [InlineData("/review", "--show x")]
    [InlineData("/review", "line\u001b")]
    [InlineData("/review", "abc\u202Edef")]
    [InlineData("/review", "check @folder:docs")]
    [InlineData("/bg", "-- @file:readme")]
    public void RejectsMalformedControlsAndUnsafeInput(string command, string argument)
    {
        Assert.Throws<ArgumentException>(() => BackgroundCommand.Parse(command, argument));
    }

    [Fact]
    public void BoundsBothCodeUnitsAndBytesAndRejectsFrozenAttachments()
    {
        foreach (var value in new[] { new string('a', 4000), new string('界', 2730) + "ab" })
            Assert.Equal(value, BackgroundCommand.Parse("/bg", value).Value);
        string[] invalid = [new string('a', 4001), new string('界', 2731), "x\ud800", "prompt" + AttachedContext.Marker + "text",
            "--show " + new string('a', 257)];
        foreach (string value in invalid)
            Assert.Throws<ArgumentException>(() => BackgroundCommand.Parse("/bg", value));
    }
}
