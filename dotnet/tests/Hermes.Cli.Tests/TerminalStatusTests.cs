using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed class TerminalStatusTests
{
    private static readonly TerminalStatus Status = new(TerminalSurface.Private, "Tiny", 8192, 150, true, 37, true, 5, 95);

    [Theory]
    [InlineData(0, 0)]
    [InlineData(2, 1)]
    [InlineData(9, 3)]
    [InlineData(12, 3)]
    [InlineData(13, 4)]
    [InlineData(18, 8)]
    [InlineData(40, 4)]
    [InlineData(80, 14)]
    [InlineData(2000, 200)]
    public void StatusAndMultilineDraftShareTheAvailableViewport(int width, int height)
    {
        const string input = "my\nlines 界🐈\nnext\nfinal";
        var status = Status with { Model = string.Concat(Enumerable.Repeat("界🐈e\u0301", 30)) };
        var frame = TerminalEditor.Layout(input, input.Length, width, height, status: status);
        int columns = Math.Max(1, (width == 0 ? 80 : width) - 1);
        Assert.InRange(frame.Lines.Length, 1, Math.Max(1, (height == 0 ? 24 : height) - 1));
        Assert.InRange(frame.Row, 0, frame.Lines.Length - 1);
        Assert.InRange(frame.Column, 0, columns);
        Assert.All(frame.Lines, line =>
        {
            Assert.DoesNotContain('\ufffd', line);
            Assert.InRange(TerminalPalette.Measure(line), 0, columns);
        });
        if (columns < 12 || height is > 0 and < 4)
        {
            Assert.Null(status.Render(width, height));
            Assert.Equal(TerminalEditor.Layout(input, input.Length, width, height).Lines, frame.Lines);
        }
        else
        {
            Assert.Equal(status.Render(width, height), frame.Lines[0]);
            Assert.InRange(TerminalPalette.Measure(frame.Lines[0]), 1, 140);
            Assert.True(frame.Row > 0);
        }
    }

    [Theory]
    [InlineData("ask")]
    [InlineData("edit")]
    [InlineData("local")]
    [InlineData("pick")]
    [InlineData("add")]
    [InlineData("command")]
    public void ReviewAndSelectionFieldsDoNotGainAnExtraStatusLine(string purpose)
    {
        var before = TerminalEditor.Layout("visible", 5, 80, 24, purpose);
        var after = TerminalEditor.Layout("visible", 5, 80, 24, purpose, Status);
        Assert.Equal(before.Lines, after.Lines);
        Assert.Equal((before.Row, before.Column), (after.Row, after.Column));
    }

    [Fact]
    public void CompactFieldsLabelEstimatesPendingFilesAndUnknownOwners()
    {
        string? text = Status.Render(160, 24);
        Assert.Contains("ctx ~150/8192", text);
        Assert.Contains("queue held", text);
        Assert.Contains("5 files", text);
        Assert.Contains("battery 95%", text);
        Assert.Contains("last in 37", text);
        var owner = new TerminalStatus(TerminalSurface.Connected, "", 0, null, false, null, true, 0, null);
        Assert.Equal("Connected  ·  check /q", owner.Render(128, 24));
        var local = owner with { Surface = TerminalSurface.Local, Window = 4096, Held = false, Files = 1 };
        Assert.Equal("GGUF  ·  ctx 4096  ·  1 file", local.Render(128, 24));
        Assert.Equal("GGUF ctx 4096", local.Render(15, 5));
    }

    [Fact]
    public void LinuxBatteryReaderSkipsExternalDevicesInvalidCapacitiesAndAbsentPacks()
    {
        using var f = new CliFixture();
        string root = Path.Combine(f.Workspace, "power");
        Assert.Null(TerminalBattery.ReadLinux(root));
        void Pack(string name, string capacity, string scope = "System", string present = "1")
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            File.WriteAllText(Path.Combine(folder, "type"), "Battery\n");
            File.WriteAllText(Path.Combine(folder, "present"), present);
            File.WriteAllText(Path.Combine(folder, "scope"), scope);
            File.WriteAllText(Path.Combine(folder, "capacity"), capacity);
        }
        Pack("A", "70", "Device");
        Pack("B", "101");
        Pack("C", "13", present: "0");
        Pack("D", "42" + new string(' ', 120));
        Pack("E", "unknown");
        Assert.Null(TerminalBattery.ReadLinux(root));
        Pack("F", "73\n");
        Assert.Equal(73, TerminalBattery.ReadLinux(root));
    }

    [Fact]
    public async Task ConnectedDisplayControlsAreTerminalOnlyAndNeverReachTheOwner()
    {
        using var f = new CliFixture();
        DisplayPreferences.SetTimestamps(f.Profile, true);
        var result = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], async peer =>
        {
            var submit = await peer.RequestAsync("prompt.submit");
            Assert.Equal("typed message", submit.Params.GetProperty("text").GetString());
            await peer.ResultAsync(submit, new
            {
                admission_id = "next", @ref = new { profile_id = "default", session_id = "chat" }, status = "queued"
            });
            await peer.EventAsync(new
            {
                type = "message.complete", session_id = "chat", replay_epoch = "epoch", execution_generation = 2, seq = 1,
                admission_id = "next", payload = new { text = "Reply", status = "complete" }
            });
        }, lines: "/ts status\n/ts on\n/indicator ascii\n/battery on\n/sb indicator emoji\n/sb battery status\ntyped message\n/ts off\n/quit\n");
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("timestamps off for this terminal", result.Out);
        Assert.Contains("timestamps on for this terminal", result.Out);
        Assert.Contains("Busy indicator emoji for this terminal", result.Out);
        Assert.Contains("Use /statusbar battery", result.Error);
        Assert.Contains("Use /statusbar indicator", result.Error);
        Assert.Contains("Local battery", result.Out);
        Assert.Matches(@"assistant \[\d\d:\d\d\] › Reply", result.Out);
        Assert.Matches(@"user \[\d\d:\d\d\]", result.Error);
        Assert.Equal(new DisplayPreferences(true), DisplayPreferences.Read(f.Profile));
    }
}
