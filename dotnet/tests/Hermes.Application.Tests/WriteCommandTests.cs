namespace Hermes.Application.Tests;

public class WriteCommandTests
{
    private const string Id = "1234567890abcdef1234567890abcdef";

    [Theory]
    [InlineData("approval on", true)]
    [InlineData("mode enable", true)]
    [InlineData("APPROVAL Yes", true)]
    [InlineData("approval 1", true)]
    [InlineData("mode disabled", false)]
    [InlineData("approval false", false)]
    [InlineData("approval", null)]
    [InlineData("mode status", null)]
    public void ModeSupportsMainAliases(string input, bool? enabled)
    {
        Assert.Equal(new WriteCommand("skills", WriteAction.Mode, Enabled: enabled), WriteCommand.Parse("/skills", input));
        Assert.Equal(new WriteCommand("memory", WriteAction.Mode, Enabled: enabled), WriteCommand.Parse("/MEMORY", input));
    }

    [Theory]
    [InlineData("approve", WriteAction.Approve)]
    [InlineData("apply", WriteAction.Approve)]
    [InlineData("reject", WriteAction.Reject)]
    [InlineData("deny", WriteAction.Reject)]
    [InlineData("drop", WriteAction.Reject)]
    public void IndividualDecisionsAndAllHaveDistinctTargets(string verb, WriteAction action)
    {
        Assert.Equal(new WriteCommand("memory", action, Id), WriteCommand.Parse("/memory", $"{verb} {Id}"));
        Assert.Equal(new WriteCommand("skills", action, "all"), WriteCommand.Parse("/skills", $"{verb} ALL"));
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("approve 0")]
    [InlineData("pending all")]
    [InlineData("reject latest")]
    [InlineData("diff all")]
    [InlineData("mode random")]
    [InlineData("approval on off")]
    [InlineData("approve\nall")]
    [InlineData("apply all extra")]
    [InlineData("apply 1234567890abcdef1234567890abcde!")]
    public void AWriteCommandNeverAcceptsAmbiguousInput(string input) =>
        Assert.Throws<ArgumentException>(() => WriteCommand.Parse("/memory", input));

    [Fact]
    public void OtherLibraryCommandsRetainTheirOwnDispatch()
    {
        Assert.Null(WriteCommand.Parse("/memory", "user"));
        Assert.Null(WriteCommand.Parse("/skills", "search tests"));
        Assert.Null(WriteCommand.Parse("/skill", "approve all"));
        Assert.Null(WriteCommand.Parse("/memory", ""));
        Assert.Equal(new WriteCommand("memory", WriteAction.Pending), WriteCommand.Parse("/memory", "pending"));
        Assert.Equal(new WriteCommand("skills", WriteAction.Diff, Id), WriteCommand.Parse("/skills", "diff " + Id));
    }
}
