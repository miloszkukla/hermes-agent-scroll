namespace Hermes.Application.Tests;

public sealed class QueueCommandTests
{
    [Theory]
    [InlineData("/queue", QueueAction.List)]
    [InlineData("  /Q \n\t ", QueueAction.List)]
    [InlineData("/queue list", QueueAction.List)]
    [InlineData("/q LS ", QueueAction.List)]
    [InlineData("/q show", QueueAction.List)]
    [InlineData("/QUEUE CLEAR", QueueAction.Clear)]
    [InlineData("/q drain", QueueAction.Drain)]
    [InlineData("/QUEUE hold", QueueAction.Hold)]
    [InlineData(" /StoP\r\n", QueueAction.Stop)]
    public void BareControlsHaveNoPromptOrPosition(string line, QueueAction action)
    {
        Assert.True(QueueCommand.IsCommand(line));
        Assert.Equal(new QueueCommand(action), QueueCommand.Parse(line));
    }

    [Theory]
    [InlineData("/queue clear the logs", "clear the logs")]
    [InlineData("/queue edit the config", "edit the config")]
    [InlineData("/queue edit 3D assets", "edit 3D assets")]
    [InlineData("/queue list all changes", "list all changes")]
    [InlineData("/q show totals", "show totals")]
    [InlineData("/q remove the extra space", "remove the extra space")]
    [InlineData("/q move this later", "move this later")]
    [InlineData("/q hold this thought", "hold this thought")]
    [InlineData("/q drain pending", "drain pending")]
    [InlineData("/q review", "review")]
    [InlineData("/q resume", "resume")]
    [InlineData("/q run", "run")]
    [InlineData("/q add clear", "clear")]
    [InlineData("/q add list", "list")]
    [InlineData("/q add drain", "drain")]
    [InlineData("/q add hold", "hold")]
    [InlineData("/q ADD rm 2", "rm 2")]
    [InlineData("/q add edit 1 replacement", "edit 1 replacement")]
    [InlineData("/q add add test", "add test")]
    [InlineData("/q add /stop", "/stop")]
    [InlineData("/q /q clear", "/q clear")]
    [InlineData("/q\tadd \t  Mixed  CASE\r\n  /quit  ", "Mixed  CASE\r\n  /quit")]
    [InlineData("/q rm\t1", "rm\t1")]
    [InlineData("/q move\n1 2", "move\n1 2")]
    [InlineData("/q -- list", "-- list")]
    [InlineData(" /q\u00a0résumé 🙂 ", "résumé 🙂")]
    public void OrdinaryPromptsAndEscapedControlsAlwaysAddLiteralText(string line, string text)
    {
        Assert.True(QueueCommand.IsCommand(line));
        Assert.Equal(new QueueCommand(QueueAction.Add, text), QueueCommand.Parse(line));
    }

    [Theory]
    [InlineData("/q rm 1", QueueAction.Remove, 1, 0, "")]
    [InlineData("/q remove 2", QueueAction.Remove, 2, 0, "")]
    [InlineData("/q delete 3", QueueAction.Remove, 3, 0, "")]
    [InlineData("/queue DEL 4", QueueAction.Remove, 4, 0, "")]
    [InlineData("/q pop 5", QueueAction.Remove, 5, 0, "")]
    [InlineData("/q edit 1\treplacement", QueueAction.Edit, 1, 0, "replacement")]
    [InlineData("/q SET 000012 \n  /q clear", QueueAction.Edit, 12, 0, "/q clear")]
    [InlineData("/q edit 4 replace\r\n  /stop", QueueAction.Edit, 4, 0, "replace\r\n  /stop")]
    [InlineData("/q move 1 1", QueueAction.Move, 1, 1, "")]
    [InlineData("/queue Move  13\t 2", QueueAction.Move, 13, 2, "")]
    [InlineData("/q move  999999\n999998 ", QueueAction.Move, 999999, 999998, "")]
    public void PositionsRemainOneBasedForTheQueueOwnerToResolve(string input, QueueAction action,
        int index, int destination, string text)
    {
        var expected = new QueueCommand(action, text, index, destination);
        Assert.Equal(expected, QueueCommand.Parse(input));
        int separator = input.IndexOf(' ');
        Assert.Equal(expected, QueueCommand.Parse(input[..separator], input[separator..]));
    }

    [Theory]
    [InlineData("/s do it now", "do it now")]
    [InlineData("/STEER /q clear", "/q clear")]
    [InlineData("/s\t/stop", "/stop")]
    [InlineData(" /steer\n  Keep\n  spacing. \t", "Keep\n  spacing.")]
    public void SteeringTextIsNeverParsedAsAnotherControl(string input, string text)
    {
        Assert.True(QueueCommand.IsCommand(input));
        Assert.Equal(new QueueCommand(QueueAction.Steer, text), QueueCommand.Parse(input));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" queue")]
    [InlineData("/")]
    [InlineData("//q")]
    [InlineData("/quit")]
    [InlineData("/query")]
    [InlineData("/queueing")]
    [InlineData("/q=clear")]
    [InlineData("/q:")]
    [InlineData("/q\u200b rm 2")]
    [InlineData("/speak")]
    [InlineData("/steerable")]
    [InlineData("/steer/hello")]
    [InlineData("/stop-all")]
    [InlineData("/stop!")]
    [InlineData("previous line\n/stop")]
    public void SimilarNamesPassThroughWithoutBeingClaimed(string input)
    {
        Assert.False(QueueCommand.IsCommand(input));
        Assert.Throws<ArgumentException>(() => QueueCommand.Parse(input));
    }

    [Theory]
    [InlineData("/q add")]
    [InlineData("/queue add \n")]
    [InlineData("/q edit")]
    [InlineData("/q set 3")]
    [InlineData("/q edit 2 \t")]
    [InlineData("/q rm")]
    [InlineData("/q rm 1 extra")]
    [InlineData("/q pop 5 1")]
    [InlineData("/q move")]
    [InlineData("/q move 2")]
    [InlineData("/q move 1 2 3")]
    [InlineData("/q move 1 somewhere")]
    [InlineData("/q move 0 2")]
    [InlineData("/q move 2 0")]
    [InlineData("/q rm 000000")]
    [InlineData("/q rm -1")]
    [InlineData("/q edit +2 text")]
    [InlineData("/q move −2 1")]
    [InlineData("/q move 1.1 2")]
    [InlineData("/q rm 1_000")]
    [InlineData("/q rm ②")]
    [InlineData("/q edit ² old")]
    [InlineData("/q move ⑦ 1")]
    [InlineData("/q move 1 ⑦")]
    [InlineData("/q rm １２")]
    [InlineData("/q rm ١")]
    [InlineData("/q edit 1000000 draft")]
    [InlineData("/q move 2 0000001")]
    [InlineData("/q rm 2\0")]
    [InlineData("/q move 1 2\0")]
    [InlineData("/q add not\0valid")]
    [InlineData("/q edit 1 broken\0text")]
    [InlineData("/steer \t")]
    [InlineData("/s")]
    [InlineData("/s bad\0message")]
    [InlineData("/stop now")]
    [InlineData("/stop\n/queue")]
    public void MalformedCommandsAreClaimedAndRejectedWithoutTurningIntoPrompts(string line)
    {
        Assert.True(QueueCommand.IsCommand(line));
        Assert.Throws<ArgumentException>(() => QueueCommand.Parse(line));
    }

    [Theory]
    [InlineData("/q move 1", "/queue move A B")]
    [InlineData("/q set ② private", "/queue edit N TEXT")]
    [InlineData("/q delete 0", "/queue rm N")]
    public void InvalidPositionsExplainTheExpectedManagementSyntax(string input, string usage)
    {
        var error = Assert.Throws<ArgumentException>(() => QueueCommand.Parse(input));
        Assert.Contains(usage, error.Message);
        Assert.DoesNotContain("private", error.Message);
    }

    [Fact]
    public void InvalidOrOversizedValuesDoNotEchoPromptText()
    {
        foreach (var value in new[] { "rm " + new string('9', 5000), "move 3 " + new string('9', 40000),
                     "edit 2 \ud800", "add \udfff", "add " + new string('x', 131073) })
        {
            var error = Assert.Throws<ArgumentException>(() => QueueCommand.Parse("/q", value + " sensitive"));
            Assert.DoesNotContain("sensitive", error.Message);
        }
    }

    [Fact]
    public void QueueTextBudgetCountsBytesAfterRemovingTheCommand()
    {
        string boundary = new('λ', 65536);
        Assert.Equal(boundary, QueueCommand.Parse("/q", boundary).Text);
        Assert.Equal(boundary, QueueCommand.Parse("/queue edit 1 " + boundary).Text);
        Assert.Throws<ArgumentException>(() => QueueCommand.Parse("/q", "add " + boundary + "x"));
        Assert.Throws<ArgumentException>(() => QueueCommand.Parse("/q", "edit 3 " + boundary + "x"));
    }

    [Fact]
    public void SteeringUsesTheExistingRuntimeCharacterLimit()
    {
        var boundary = new string('λ', 262144);
        Assert.Equal(boundary, QueueCommand.Parse("/steer", boundary).Text);
        Assert.Throws<ArgumentException>(() => QueueCommand.Parse("/s", boundary + "x"));
        Assert.Throws<ArgumentException>(() => QueueCommand.Parse("/s", "\ud800"));
    }

    [Fact]
    public void SeparateCommandAndArgumentFieldsCannotSmuggleAnAdditionalVerb()
    {
        Assert.False(QueueCommand.IsCommand(null));
        Assert.Equal(new QueueCommand(QueueAction.List), QueueCommand.Parse("/Q", null));
        Assert.Equal(new QueueCommand(QueueAction.Stop), QueueCommand.Parse("/stop", " "));
        Assert.Throws<ArgumentException>(() => QueueCommand.Parse("/q add", "clear"));
        Assert.Throws<ArgumentException>(() => QueueCommand.Parse("/q", "clear\0"));
        Assert.Throws<ArgumentException>(() => QueueCommand.Parse("/stop", "more"));
    }
}
