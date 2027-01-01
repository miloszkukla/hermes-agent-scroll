namespace Hermes.Application.Tests;

public sealed class FileRecoveryCommandTests
{
    private const string Id = "123456789012345678901234567890ab";

    [Theory]
    [InlineData("/retained", FileRecoveryAction.List, "")]
    [InlineData("/retain-version " + Id + " \"docs/shared note.md\"", FileRecoveryAction.Retain, "docs/shared note.md")]
    [InlineData("/compare-retained " + Id, FileRecoveryAction.Compare, "")]
    [InlineData("/SAVE-RETAINED " + Id + " --as 'new copy.md'", FileRecoveryAction.Save, "new copy.md")]
    [InlineData("/forget-retained " + Id, FileRecoveryAction.Forget, "")]
    public void ParsesExactCommands(string text, FileRecoveryAction action, string path)
    {
        Assert.True(FileRecoveryCommand.Matches(text));
        Assert.True(FileRecoveryCommand.TryParse(text, out var command));
        Assert.Equal(action, command.Action);
        Assert.Equal(path, command.Path);
        Assert.Equal(action == FileRecoveryAction.List ? "" : Id, command.Id);
    }

    [Theory]
    [InlineData("/retained now")]
    [InlineData("/retain-version")]
    [InlineData("/retain-version latest note.md")]
    [InlineData("/retain-version " + Id + " 'filename")]
    [InlineData("/retain-version " + Id + " .git/HEAD")]
    [InlineData("/retain-version " + Id + " ../../escape")]
    [InlineData("/retain-version " + Id + " test\n/quit")]
    [InlineData("/compare-retained " + Id + " --raw")]
    [InlineData("/save-retained " + Id + " --as")]
    [InlineData("/save-retained " + Id + " --as /root.md")]
    [InlineData("/save-retained " + Id + " --as a --as b")]
    [InlineData("/forget-retained 123")]
    [InlineData("/forget-retained " + Id + " yes")]
    public void MalformedCommandsRemainReserved(string text)
    {
        Assert.True(FileRecoveryCommand.Matches(text));
        Assert.Throws<ArgumentException>(() => FileRecoveryCommand.TryParse(text, out _));
    }

    [Theory]
    [InlineData("please /retained")]
    [InlineData("/retained-version")]
    [InlineData("/retain-versioned")]
    public void DoesNotConsumeOtherText(string text)
    {
        Assert.False(FileRecoveryCommand.Matches(text));
        Assert.False(FileRecoveryCommand.TryParse(text, out var command));
        Assert.Null(command);
    }
}
