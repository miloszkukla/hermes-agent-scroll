using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed class TerminalTests
{
    private static ConsoleKeyInfo Key(ConsoleKey key, bool ctrl = false, bool alt = false, bool shift = false) =>
        new('\0', key, shift, alt, ctrl);

    private static void Type(PromptBuffer buffer, string value)
    {
        foreach (char character in value)
            buffer.Handle(new ConsoleKeyInfo(character, (ConsoleKey)0, false, false, false));
    }

    [Fact]
    public void MultilineEditorNavigatesTextElementsAndPreservesCurrentDraft()
    {
        var buffer = new PromptBuffer(["old", "new"], []);
        Type(buffer, "a😀b");
        buffer.Handle(Key(ConsoleKey.LeftArrow));
        buffer.Handle(Key(ConsoleKey.Backspace));
        Assert.Equal("ab", buffer.Text);
        buffer.Handle(Key(ConsoleKey.End));
        buffer.Handle(Key(ConsoleKey.Enter, alt: true));
        Type(buffer, "e\u0301!");
        buffer.Handle(Key(ConsoleKey.LeftArrow));
        buffer.Handle(Key(ConsoleKey.Backspace));
        Assert.Equal("ab\n!", buffer.Text);
        buffer.Handle(Key(ConsoleKey.UpArrow));
        Assert.Equal(0, buffer.Cursor);
        buffer.Handle(Key(ConsoleKey.UpArrow));
        Assert.Equal("new", buffer.Text);
        buffer.Handle(Key(ConsoleKey.P, ctrl: true));
        Assert.Equal("old", buffer.Text);
        buffer.Handle(Key(ConsoleKey.N, ctrl: true));
        buffer.Handle(Key(ConsoleKey.DownArrow));
        Assert.Equal("ab\n!", buffer.Text);
        Assert.Equal(EditorAction.Submit, buffer.Handle(Key(ConsoleKey.Enter)));
    }

    [Fact]
    public void CompletionCyclesOnlyMatchingSlashCommandsInBothDirections()
    {
        var buffer = new PromptBuffer([], ["/history", "/help", "/model"]);
        Type(buffer, "/h");
        buffer.Handle(Key(ConsoleKey.Tab));
        Assert.Equal("/help ", buffer.Text);
        buffer.Handle(Key(ConsoleKey.Tab));
        Assert.Equal("/history ", buffer.Text);
        buffer.Handle(Key(ConsoleKey.Tab, shift: true));
        Assert.Equal("/help ", buffer.Text);
        buffer.Handle(Key(ConsoleKey.Escape));
        Type(buffer, "text");
        buffer.Handle(Key(ConsoleKey.Tab));
        Assert.Equal("text    ", buffer.Text);
    }

    [Fact]
    public void BackslashContinuesAndCtrlDOnlyExitsFromAnEmptyBuffer()
    {
        var buffer = new PromptBuffer([], []);
        Type(buffer, "one\\");
        Assert.Equal(EditorAction.Continue, buffer.Handle(Key(ConsoleKey.Enter)));
        Type(buffer, "two");
        Assert.Equal("one\ntwo", buffer.Text);
        Assert.Equal(EditorAction.Continue, buffer.Handle(Key(ConsoleKey.D, ctrl: true)));
        buffer.Handle(Key(ConsoleKey.Escape));
        Assert.Equal(EditorAction.End, buffer.Handle(Key(ConsoleKey.D, ctrl: true)));
    }

    [Fact]
    public void LayoutWrapsWideGlyphsAndKeepsCursorInTheViewport()
    {
        var frame = TerminalEditor.Layout("ab界c", 3, 11, 10);
        Assert.Equal(["you › ab界", "      c"], frame.Lines);
        Assert.Equal(1, frame.Row);
        Assert.Equal(6, frame.Column);
        var clipped = TerminalEditor.Layout("1\n2\n3\n4\n5", 9, 80, 3);
        Assert.Equal(["  … › 4", "  … › 5"], clipped.Lines);
        Assert.Equal(1, clipped.Row);
        Assert.Equal(7, clipped.Column);
    }

    [Fact]
    public void PrefilledEditDisplaysTabsWithoutLosingCursorPosition()
    {
        var frame = TerminalEditor.Layout("a\tb", 3, 80, 24, "edit");
        Assert.Equal(["edit › a    b"], frame.Lines);
        Assert.Equal(0, frame.Row);
        Assert.Equal(13, frame.Column);
    }

    [Fact]
    public void EarlyUnixEnterSupportsMultilineAndSubmit()
    {
        var buffer = new PromptBuffer([], []);
        Type(buffer, "one\\");
        var lf = new ConsoleKeyInfo('\n', ConsoleKey.J, false, false, true);
        Assert.Equal(EditorAction.Continue, buffer.Handle(lf));
        Type(buffer, "two");
        Assert.Equal(EditorAction.Submit, buffer.Handle(lf));
        Assert.Equal("one\ntwo", buffer.Text);
    }

    [Fact]
    public async Task ManualLearningUsesSeparateReviewAndKeepsProposalsOutOfHistory()
    {
        using var f = new CliFixture();
        f.Answer = (request, _) => Task.FromResult(new ChatMessage("assistant",
            request.Tools.Count == 0 ? """{"suggestions":[]}""" : "First reply."));
        var response = await f.RunWith("Review our conventions\n/learn build conventions\n/quit\n", true, "chat");
        Assert.Equal(0, response.Code);
        Assert.Equal(2, f.Requests.Count);
        Assert.Empty(f.Requests[1].Tools);
        Assert.Contains("No durable changes", response.Out);
        Assert.DoesNotContain("suggestions", (await f.Ok("history", "--json")).Out);
    }

    [Fact]
    public async Task ScriptedInputDoesNotReceiveTerminalEscapes()
    {
        using var f = new CliFixture();
        var result = await f.RunWith("hello\n/quit\n", false, "--interactive");
        Assert.Equal(0, result.Code);
        Assert.DoesNotContain("\u001b[", result.Out + result.Error);
        Assert.Single(f.Requests);
    }

    [Theory]
    [InlineData("y", false)]
    [InlineData("n", true)]
    public async Task CheckpointRestoreIsBoundToCurrentChatAndConfirmedAgain(string answer, bool remains)
    {
        using var f = new CliFixture();
        f.Answer = (request, _) => Task.FromResult(request.Messages.Last().Role == "tool"
            ? new ChatMessage("assistant", "Saved.")
            : new ChatMessage("assistant", "", [new("edit", "write_file", """{"path":"sample.md","content":"new"}""")]));
        var response = await f.RunWith($"edit\ny\n/checkpoints\n/rollback\n{answer}\n/quit\n", true, "chat", "--yes");
        Assert.Equal(0, response.Code);
        Assert.Contains("sample.md", response.Out);
        Assert.Contains("rollback", response.Error);
        Assert.Equal(remains, File.Exists(Path.Combine(f.Workspace, "sample.md")));
    }

    [Fact]
    public async Task DatedUsageIncludesCacheAndTemporaryModelButDoesNotOverwriteProfile()
    {
        using var f = new CliFixture();
        string id = (await f.Ok("-z", "first", "--json")).Json.GetProperty("session_id").GetString()!;
        await f.Ok("-z", "next", "-r", id, "-m", "temporary", "-Q");
        var report = (await f.Ok("usage", "--from", "2000-01-01", "--through", "2200-01-01", "--json")).Json;
        Assert.Equal(2, report.GetProperty("requests").GetInt64());
        Assert.Equal(4, report.GetProperty("totals").GetProperty("cachedTokens").GetInt64());
        Assert.Equal(2, report.GetProperty("models").GetArrayLength());
        Assert.Equal("stored-model", f.Profile.Load().Model);
        Assert.Equal(2, (await f.Run("usage", "--from", "2000-02-01", "--through", "2000-01-01")).Code);
        Assert.Equal(2, (await f.Run("usage", "--from", "yesterday")).Code);
    }
}
