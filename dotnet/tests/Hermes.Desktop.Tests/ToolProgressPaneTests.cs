using Avalonia.Headless.XUnit;
using Hermes.Application;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task ToolProgressRemainsOnTheBusyPaneUntilTheReplyEnds() => WithWindowAsync(async (window, provider) =>
    {
        var left = window.CurrentChat;
        left.Draft = "Pause to check the release notes";
        var first = window.SendAsync();
        await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        await UntilAsync(() => left.Items.LastOrDefault()?.Text == "In progress", "The left conversation did not start.");
        left.Draft = "Preserve my draft";
        await window.SplitAsync();
        var right = window.CurrentChat;
        right.Draft = "/verbose focus on";
        await window.SendAsync();
        Assert.True(right.ShowFocus);
        Assert.False(left.ShowFocus);
        Assert.Contains("Tools all", left.ActivityLabel);
        Assert.Equal("In progress", left.Items.Last().Text);
        provider.Finish.TrySetResult();
        await first;
        Assert.True(left.ShowFocus);
        Assert.Equal(ToolProgressMode.Off, left.Progress.Mode);
        Assert.Equal("Finished", left.Items.Last().Text);
        Assert.Equal("Preserve my draft", left.Draft);
    });
}
