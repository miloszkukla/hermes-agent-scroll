using System.Text;
using System.Text.RegularExpressions;
using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed class TerminalSkinTests
{
    private static readonly TerminalStatus Status = new(TerminalSurface.Private, "Tiny", 8192, 150, true, 37, true, 5, 95);

    private static string Render(TerminalSkinStyle skin, TerminalEditor.Frame frame, int row = 0)
    {
        var line = new StringBuilder();
        skin.Append(line, frame, row);
        return line.ToString();
    }

    private static string RemoveColors(string line)
    {
        var text = Regex.Replace(line, @"\u001b\[(?:0|1|[34]8;(?:2;\d{1,3};\d{1,3};\d{1,3}|5;\d{1,3}))m", "");
        Assert.DoesNotContain('\u001b', text);
        return text;
    }

    [Fact]
    public async Task SelectionIsExplicitPersistentAndLocalToTheProfile()
    {
        using var f = new CliFixture();
        string file = File.ReadAllText(f.Profile.SettingsPath);
        var list = await f.RunWith("/skin\n/quit\n", true, "chat");
        Assert.True(list.Code == 0, list.Error);
        Assert.Contains("plain (no selection)", list.Out);
        Assert.False(File.Exists(Path.Combine(f.Profile.Home, "display.json")));
        Assert.Equal(Enum.GetValues<TerminalSkin>(), TerminalSkinStyle.Choices.Select(choice => choice.Id));
        foreach (var choice in TerminalSkinStyle.Choices) Assert.Contains(choice.Name, list.Out);

        var selected = await f.RunWith("/ts on\n/skin Warm-LightMode\n/sb indicator emoji\n/quit\n", true, "chat");
        Assert.Contains("Skin warm-lightmode selected for this profile.", selected.Out);
        Assert.Equal(new DisplayPreferences(true, BusyIndicator.Emoji) { Skin = TerminalSkin.WarmLightmode },
            DisplayPreferences.Read(f.Profile));
        var again = await f.RunWith("/skin\n/skin default\n/quit\n", true, "chat");
        Assert.Contains("● warm-lightmode", again.Out);
        Assert.Contains("Skin default selected", again.Out);
        Assert.Equal(TerminalSkin.Default, DisplayPreferences.Read(f.Profile).Skin);
        Assert.Equal(file, File.ReadAllText(f.Profile.SettingsPath));
        Assert.Empty(f.Requests);
        Assert.True(TerminalEditor.IsPrivateCommand("/skin slate"));
    }

    [Fact]
    public async Task ConnectedSelectionDoesNotConsultOrModifyTheLocalProfileOrOwner()
    {
        using var f = new CliFixture();
        DisplayPreferences.SetSkin(f.Profile, TerminalSkin.Slate);
        var result = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/skin\n/skin poseidon\n/skin\n/quit\n");
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("plain (no selection)", result.Out);
        Assert.Contains("Skin poseidon selected for this terminal.", result.Out);
        Assert.Contains("● poseidon", result.Out);
        Assert.Equal(TerminalSkin.Slate, DisplayPreferences.Read(f.Profile).Skin);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("ares mono")]
    [InlineData("../private-value")]
    [InlineData("private-value.yaml")]
    [InlineData("3")]
    [InlineData("warmLightmode")]
    public async Task UnknownNamesAreNeverEchoedOrTreatedAsData(string argument)
    {
        using var f = new CliFixture();
        DisplayPreferences.SetSkin(f.Profile, TerminalSkin.Slate);
        var run = await f.RunWith($"/skin {argument}\n/quit\n", true, "chat");
        Assert.Contains("Unknown skin", run.Error);
        Assert.DoesNotContain(argument, run.Out + run.Error);
        Assert.Equal(TerminalSkin.Slate, DisplayPreferences.Read(f.Profile).Skin);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task RedirectsAndMachineReadableResponsesStayPlain()
    {
        using var f = new CliFixture();
        DisplayPreferences.SetSkin(f.Profile, TerminalSkin.Sisyphus);
        var redirected = await f.RunWith("/skin daylight\nonly prompt\n/quit\n", false, "--interactive");
        Assert.Contains("interactive text terminal", redirected.Error);
        Assert.Equal("only prompt", Assert.Single(f.Requests).Messages[^1].Content);
        Assert.Equal(TerminalSkin.Sisyphus, DisplayPreferences.Read(f.Profile).Skin);
        var plain = await f.Ok("-z", "plain");
        var json = await f.Ok("-z", "json", "--json");
        var stream = await f.Ok("-z", "stream", "--format", "stream-json");
        Assert.Equal("Hello λ", json.Json.GetProperty("text").GetString());
        foreach (var result in new[] { redirected, plain, json, stream })
            Assert.DoesNotContain('\u001b', result.Out + result.Error);
    }

    [Theory]
    [InlineData(null, true, "xterm", null)]
    [InlineData(TerminalSkin.Ares, false, "xterm", null)]
    [InlineData(TerminalSkin.Daylight, true, "DUMB", null)]
    [InlineData(TerminalSkin.Poseidon, true, "xterm", "1")]
    [InlineData(TerminalSkin.Slate, true, "xterm", "")]
    [InlineData((TerminalSkin)100, true, "xterm", null)]
    public void PlainModesDoNotProduceColors(TerminalSkin? choice, bool terminal, string term, string? noColor) =>
        Assert.Null(TerminalSkinStyle.Resolve(choice, terminal, term, "truecolor", noColor, null));

    [Theory]
    [InlineData(2, 2)]
    [InlineData(7, 3)]
    [InlineData(13, 4)]
    [InlineData(28, 7)]
    [InlineData(120, 22)]
    public void AllSkinsRespectCellsCroppedPromptsAndMultilineDrafts(int width, int height)
    {
        foreach (var palette in TerminalSkinStyle.Choices)
        {
            var skin = TerminalSkinStyle.Resolve(palette.Id, true, "xterm-256color", "truecolor", null, null)!;
            Assert.Equal(1, TerminalEditor.Cells(palette.Mark.ToString()));
            foreach (var draft in new[] { "", "λ界", "first\ne\u0301🙃\nnext\nfinal\nlast" })
            {
                var frame = TerminalEditor.Layout(draft, draft.Length, width, height, status: Status, speed: "fast");
                for (int row = 0; row < frame.Lines.Length; row++)
                {
                    var line = frame.Lines[row];
                    var colored = Render(skin, frame, row);
                    var visible = RemoveColors(colored);
                    Assert.Equal(TerminalPalette.Measure(line), TerminalPalette.Measure(visible));
                    Assert.InRange(TerminalPalette.Measure(visible), 0, width - 1);
                    if (frame.HasStatus && row == 0)
                    {
                        Assert.StartsWith("\u001b[48;2;", colored);
                        Assert.EndsWith("\u001b[0m", colored);
                        Assert.Equal(line, visible);
                    }
                    else if (frame.PromptLength > 0 && row == (frame.HasStatus ? 1 : 0))
                    {
                        Assert.Equal(line[..frame.PromptLength].Replace('›', palette.Mark) + line[frame.PromptLength..], visible);
                        Assert.EndsWith("\u001b[0m" + line[frame.PromptLength..], colored);
                    }
                    else Assert.Equal(line, colored);
                }
            }
        }
    }

    [Theory]
    [InlineData("ask")]
    [InlineData("pick")]
    [InlineData("command")]
    [InlineData("edit")]
    [InlineData("local")]
    public void OffPromptInputsNeverReceiveDisplayMarkup(string purpose)
    {
        var skin = TerminalSkinStyle.Resolve(TerminalSkin.Ares, true, "xterm", null, null, null)!;
        var frame = TerminalEditor.Layout("you › /skin", 5, 120, 8, purpose, Status);
        Assert.Equal(Assert.Single(frame.Lines), Render(skin, frame));
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(11, 3)]
    [InlineData(24, 5)]
    [InlineData(100, 19)]
    public void TheSelectedRowKeepsItsOwnBackgroundAfterScrollingOrFiltering(int width, int height)
    {
        var skin = TerminalSkinStyle.Resolve(TerminalSkin.Ares, true, "xterm-256color", null, null, null)!;
        var rows = TerminalCatalog.BuiltIns(TerminalSurface.Private);
        var menu = new TerminalPalette(rows, "", false);
        menu.Handle(new('\0', ConsoleKey.End, false, false, false), out _);
        var frame = menu.Layout(width, height);
        int selected = Assert.IsType<int>(frame.PaletteSelection);
        Assert.InRange(selected, 0, frame.Lines.Length - 1);
        for (int row = 0; row < frame.Lines.Length; row++)
        {
            var colored = Render(skin, frame, row);
            Assert.StartsWith("\u001b[48;5;", colored);
            Assert.EndsWith("\u001b[0m", colored);
            Assert.Equal(row == selected, colored.Contains("\u001b[1m"));
            Assert.Equal(frame.Lines[row], RemoveColors(colored));
        }
        if (width > 12) Assert.Contains(rows[^1].Name, frame.Lines[selected]);
        var none = new TerminalPalette(rows, "this-will-never-match", false).Layout(width, height);
        Assert.Equal(-1, none.PaletteSelection);
        Assert.DoesNotContain("\u001b[1m", Render(skin, none));
    }

    [Fact]
    public void EnvironmentCanOnlySelectAFixedColorVariant()
    {
        var prompt = TerminalEditor.Layout("draft", 5, 80, 8);
        var dark = TerminalSkinStyle.Resolve(TerminalSkin.Default, true, "xterm", "24bit", null, "15;0")!;
        var light = TerminalSkinStyle.Resolve(TerminalSkin.Default, true, "xterm", "24bit", null, "0;15")!;
        Assert.StartsWith("\u001b[38;2;255;248;220m", Render(dark, prompt));
        Assert.StartsWith("\u001b[38;2;92;71;24m", Render(light, prompt));
        const string unsafeValue = "private\u001b]8;;https://example.invalid/\u0007";
        var safe = TerminalSkinStyle.Resolve(TerminalSkin.Default, true, unsafeValue, unsafeValue, null, unsafeValue)!;
        Assert.Equal(Render(dark, prompt), Render(safe, prompt));
    }

    [Fact]
    public void NameCompletionBelongsOnlyToInteractiveCommandSurfaces()
    {
        var tab = new ConsoleKeyInfo('\t', ConsoleKey.Tab, false, false, false);
        foreach (var surface in Enum.GetValues<TerminalSurface>())
        {
            var catalog = TerminalCatalog.BuiltIns(surface);
            Assert.Equal("/skin", TerminalPalette.Search(catalog, "skin").First().Name);
            var prompt = new PromptBuffer([], catalog.Select(row => row.Name).ToArray());
            prompt.Load("/SKIN S");
            Assert.Equal(EditorAction.Continue, prompt.Handle(tab));
            Assert.Equal("/skin sisyphus ", prompt.Text);
            prompt.Handle(tab);
            Assert.Equal("/skin slate ", prompt.Text);
            prompt.Handle(new('\t', ConsoleKey.Tab, true, false, false));
            Assert.Equal("/skin sisyphus ", prompt.Text);
        }
        var protectedInput = new PromptBuffer([], []);
        protectedInput.Load("/skin a");
        protectedInput.Handle(tab);
        Assert.Equal("/skin a    ", protectedInput.Text);
    }
}
