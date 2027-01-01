namespace Hermes.Cli.Tests;

public sealed class TerminalPaletteTests
{
    private static ConsoleKeyInfo Key(ConsoleKey key, bool ctrl = false) => new('\0', key, false, false, ctrl);
    private static readonly ConsoleKeyInfo Open = Key(ConsoleKey.P, true);
    private static readonly ConsoleKeyInfo Enter = new('\r', ConsoleKey.Enter, false, false, false);
    private static readonly ConsoleKeyInfo Escape = new('\u001b', ConsoleKey.Escape, false, false, false);
    private static IEnumerable<ConsoleKeyInfo> Text(string text) => text.Select(c =>
        c == '\u001b' ? Escape : new ConsoleKeyInfo(c, 0, false, false, false));

    // Each array is one burst of buffered input. Further arrays arrive after a new blocking read.
    private static TerminalEditor Editor(TextWriter terminal, params ConsoleKeyInfo[][] bursts)
    {
        var input = new Queue<ConsoleKeyInfo[]>(bursts);
        var ready = new Queue<ConsoleKeyInfo>();
        var keys = new TerminalPaste(() =>
        {
            if (ready.Count == 0) ready = new(input.Dequeue());
            return ready.Dequeue();
        }, () => ready.Count != 0);
        return new TerminalEditor(terminal, [], keys)
        {
            PaletteEntries = () => TerminalCatalog.BuiltIns(TerminalSurface.Private)
        };
    }

    [Fact]
    public void RankingFollowsExactPrefixSubstringSubsequenceAndDescriptionInStableOrder()
    {
        TerminalCommand[] rows =
        [
            new("/later", "Work", "Steer a running job."),
            new("/st-ep-e-r", "Work", ""),
            new("/re-steer", "Work", ""),
            new("/steering", "Work", ""),
            new("/steer", "Work", ""),
            new("/steer-again", "Work", ""),
            new("/other", "steer", "st e e r"),
        ];
        Assert.Equal(["/steer", "/steering", "/steer-again", "/re-steer", "/st-ep-e-r", "/later"],
            TerminalPalette.Search(rows, "  Steer  ").Select(r => r.Name));
        Assert.DoesNotContain(TerminalPalette.Search(rows, "/steer"), row => row.Name == "/later");
        Assert.Same(rows, TerminalPalette.Search(rows, ""));
        Assert.Equal(rows.Length, TerminalPalette.Search(rows, "/").Count);
    }

    [Fact]
    public void FilteringIsGraphemeAwareAndResetsTheViewport()
    {
        var menu = new TerminalPalette([new("/cafe", "Skill", "Cafe\u0301 😃"), new("/other", "Skill", "")], "", false);
        menu.Handle(Key(ConsoleKey.End), out _);
        Assert.Equal(1, menu.Index);
        foreach (var key in Text("e\u0301 😃")) menu.Handle(key, out _);
        Assert.Equal("e\u0301 😃", menu.Query);
        Assert.Equal(0, menu.Index);
        Assert.Equal("/cafe", Assert.Single(menu.Rows).Name);
        menu.Handle(Key(ConsoleKey.Backspace), out _);
        Assert.Equal("e\u0301 ", menu.Query);
        menu.Handle(Key(ConsoleKey.Backspace), out _);
        menu.Handle(Key(ConsoleKey.Backspace), out _);
        Assert.Equal("", menu.Query);
        Assert.Equal(2, menu.Rows.Count);
        foreach (var key in Text(new string('x', 500))) menu.Handle(key, out _);
        Assert.Equal(TerminalPalette.Limit, menu.Query.Length);
        Assert.Empty(menu.Rows);
        Assert.False(menu.Handle(Enter, out string? selected));
        Assert.Null(selected);
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(4, 3)]
    [InlineData(11, 6)]
    [InlineData(36, 12)]
    [InlineData(120, 25)]
    public void PaletteAndEditorStayWithinSmallUnicodeViewports(int width, int height)
    {
        var rows = Enumerable.Range(1, 24).Select(i => new TerminalCommand($"/skill-{i}", "Skills", "界界 e\u0301 🟦")).ToArray();
        var menu = new TerminalPalette(rows, "界", false);
        menu.Handle(Key(ConsoleKey.End), out _);
        var last = menu.Layout(width, height);
        if (width > 12) Assert.Contains(last.Lines, line => line.Contains("/skill-24"));
        menu.Handle(Key(ConsoleKey.PageUp), out _);
        Assert.InRange(menu.Index, 0, 22);
        foreach (var frame in new[] { last, menu.Layout(width, height), TerminalEditor.Layout("abc\t界🟦", 7, width, height) })
        {
            Assert.InRange(frame.Lines.Length, 1, Math.Max(1, height - 1));
            Assert.InRange(frame.Row, 0, frame.Lines.Length - 1);
            Assert.InRange(frame.Column, 0, width - 1);
            Assert.All(frame.Lines, line =>
            {
                Assert.DoesNotContain('\ufffd', line);
                Assert.InRange(TerminalPalette.Measure(line), 0, width - 1);
            });
        }
    }

    [Fact]
    public async Task SelectionNeedsFreshEnterAndInsertsOnlyTheExactCommand()
    {
        using var display = new StringWriter();
        using var editor = Editor(display, [Open, .. Text("hstry"), Enter, Enter, .. Text("untrusted")],
            [.. Text("explicit"), Enter]);
        Assert.Equal("/history explicit", await editor.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Contains("Command palette", display.ToString());
        Assert.Contains("you › /history ", display.ToString());
        Assert.DoesNotContain("untrusted", display.ToString());
        Assert.False(editor.LiteralInput);
    }

    [Fact]
    public async Task SlashRequestFiltersAndNeverConsumesASecondBufferedSubmit()
    {
        using var display = new StringWriter();
        using var editor = Editor(display, [Enter, Enter], [.. Text("full"), Enter]);
        editor.PaletteRequest = "resum";
        Assert.Equal("/resume full", await editor.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Null(editor.PaletteRequest);
        Assert.Contains("Find › resum", display.ToString());
        Assert.True(TerminalEditor.IsPrivateCommand("/palette query"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrowsingKeepsUnrelatedDraftAndCursorOnEscapeOrEnter(bool select)
    {
        using var display = new StringWriter();
        using var editor = Editor(display, [.. Text("ab"), Key(ConsoleKey.LeftArrow), Open,
            .. Text("new"), select ? Enter : Escape, Enter], [.. Text("界"), Enter]);
        Assert.Equal("a界b", await editor.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Contains("Browse only", display.ToString());
    }

    [Theory]
    [InlineData("ask")]
    [InlineData("edit")]
    [InlineData("pick")]
    [InlineData("add")]
    [InlineData("command")]
    [InlineData("local")]
    public async Task ProtectedInputNeverOpensThePalette(string purpose)
    {
        using var display = new StringWriter();
        using var editor = Editor(display, [Open, .. Text("n"), Enter]);
        Assert.Equal("n", await editor.ReadAsync(TestContext.Current.CancellationToken, purpose));
        Assert.DoesNotContain("palette", display.ToString());
    }

    [Fact]
    public async Task PastedAndRestoredSteeringTextStayLiteral()
    {
        using var display = new StringWriter();
        using var editor = Editor(display, [.. Text("\u001b[200~/palette\u001b[201~"), Enter],
            [Open, Enter], [Open, Enter]);
        Assert.Equal("/palette", await editor.ReadAsync(TestContext.Current.CancellationToken));
        Assert.True(editor.LiteralInput);
        editor.SaveDraft("/new", steering: true);
        Assert.Equal("/new", await editor.ReadAsync(TestContext.Current.CancellationToken));
        Assert.True(editor.LiteralInput);
        Assert.True(editor.RestoredSteering);
        Assert.DoesNotContain("Command palette", display.ToString());
    }

    [Fact]
    public async Task PasteCannotChooseOrSubmitAndRedrawPreservesTheFilter()
    {
        using var display = new StringWriter();
        using var editor = Editor(display, [Open, .. Text("hist"), Key(ConsoleKey.L, true),
            .. Text("\u001b[200~/approve\n/quit\u001b[201~"), Enter], [Enter], [Enter]);
        Assert.Equal("/history ", await editor.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Contains("Paste ignored", display.ToString());
        Assert.Contains("\u001b[2J\u001b[H", display.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b[3J", display.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("/approve", display.ToString());
        Assert.Contains("Find › hist", display.ToString());
    }
}
