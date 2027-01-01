namespace Hermes.Cli.Tests;

public sealed class TerminalPasteTests
{
    private const string Start = "\u001b[200~";
    private const string End = "\u001b[201~";

    private sealed class Keyboard
    {
        private readonly Queue<ConsoleKeyInfo> _input = [];
        internal TerminalPaste Decoder { get; }

        internal Keyboard() => Decoder = new(() => _input.Dequeue(), () => _input.Count > 0);

        internal void Send(string value)
        {
            foreach (char c in value)
                _input.Enqueue(new(c, c switch
                {
                    '\u001b' => ConsoleKey.Escape, '\r' or '\n' => ConsoleKey.Enter, _ => (ConsoleKey)0
                }, false, false, false));
        }
    }

    [Fact]
    public void WholePasteIsOneInsertWithNoCommandOrSubmissionEvents()
    {
        var keyboard = new Keyboard();
        keyboard.Send(Start + "/new hidden\r\n/approve\rHello λ\n" + End);
        var item = keyboard.Decoder.Read();
        Assert.Equal("/new hidden\n/approve\nHello λ\n", item.Paste);
        Assert.Equal('\0', item.KeyChar);
        Assert.False(keyboard.Decoder.TryRead(out _));
        var buffer = new PromptBuffer([], []);
        buffer.Load("AB");
        buffer.Handle(new('\0', ConsoleKey.LeftArrow, false, false, false));
        Assert.True(buffer.Paste(item.Paste!));
        Assert.Equal("A/new hidden\n/approve\nHello λ\nB", buffer.Text);
        Assert.Equal(buffer.Text.Length - 1, buffer.Cursor);
    }

    [Theory]
    [InlineData("\u001b[31mred\u001b[0m")]
    [InlineData("\u001b]8;;link\a")]
    [InlineData("\u001b[200~nested")]
    [InlineData("\u001b[20x~/approve\n")]
    [InlineData("invalid\u202e")]
    [InlineData("bad\0character")]
    public void EmbeddedCommandsAndControlsRejectTheWholeEnvelope(string unsafeValue)
    {
        var keyboard = new Keyboard();
        keyboard.Send(Start + "prefix\n" + unsafeValue + "\n/new after\n" + End + "x");
        Assert.Empty(keyboard.Decoder.Read().Paste!);
        Assert.Equal('x', keyboard.Decoder.Read().KeyChar);
        Assert.False(keyboard.Decoder.TryRead(out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void IncompleteEndMarkerCannotReleaseAnyPartialCommand(int count)
    {
        var keyboard = new Keyboard();
        keyboard.Send(Start + "/new\n/approve\ny\n" + End[..count]);
        Assert.False(keyboard.Decoder.TryRead(out _));
        keyboard.Send(End[count..] + "z");
        Assert.Equal("/new\n/approve\ny\n", keyboard.Decoder.Read().Paste);
        Assert.Equal('z', keyboard.Decoder.Read().KeyChar);
    }

    [Fact]
    public void DiscardWhileWaitingForApprovalDropsTheRemainderIncludingLateAnswers()
    {
        var keyboard = new Keyboard();
        keyboard.Send(Start + "/approve\n");
        keyboard.Decoder.DiscardAvailable();
        keyboard.Send("yes\n" + End);
        Assert.Empty(keyboard.Decoder.Read().Paste!);
        Assert.False(keyboard.Decoder.TryRead(out _));
        keyboard.Send(Start + "ok" + End + "\r");
        keyboard.Decoder.DiscardAvailable();
        Assert.False(keyboard.Decoder.TryRead(out _));
    }

    [Fact]
    public void LargeInputIsRejectedWithoutReleasingATrailingCommand()
    {
        var keyboard = new Keyboard();
        foreach (var letter in new[] { 'x', 'λ' })
        {
            keyboard.Send(Start + new string(letter, TerminalPaste.Limit / (letter == 'x' ? 1 : 2) + 1) + "\n/new\n" + End);
            Assert.Empty(keyboard.Decoder.Read().Paste!);
            Assert.False(keyboard.Decoder.TryRead(out _));
        }
    }

    [Fact]
    public void EscapeShortcutsAndPlainSlashInputRemainOrdinaryKeys()
    {
        var keyboard = new Keyboard();
        keyboard.Send("\u001b\r\u001b\u001b/q");
        Assert.Equal(ConsoleKey.Escape, keyboard.Decoder.Read().Key);
        Assert.True(keyboard.Decoder.TryFollowingEscape(out var enter));
        Assert.Equal(ConsoleKey.Enter, enter.Key);
        Assert.Equal(ConsoleKey.Escape, keyboard.Decoder.Read().Key);
        Assert.True(keyboard.Decoder.TryFollowingEscape(out var escape));
        Assert.Equal(ConsoleKey.Escape, escape.Key);
        Assert.Equal('/', keyboard.Decoder.Read().KeyChar);
        Assert.Equal('q', keyboard.Decoder.Read().KeyChar);
    }

    [Fact]
    public void LeavingEditorRestoresTerminalModeOnceIncludingCancellation()
    {
        using var output = new StringWriter();
        using var editor = new TerminalEditor(output, []);
        Assert.Throws<OperationCanceledException>((Action)(() =>
        {
            using (editor)
            {
                editor.EnableBracketedPaste();
                editor.EnableBracketedPaste();
                throw new OperationCanceledException();
            }
        }));
        editor.Dispose();
        Assert.Equal("\u001b[?2004h\u001b[?2004l", output.ToString());
    }
}
