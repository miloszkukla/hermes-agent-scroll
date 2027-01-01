using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.Views;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static string[] UsageLines(Sheet sheet) => sheet.GetVisualDescendants().OfType<TextBlock>()
        .Where(label => label.IsEffectivelyVisible).Select(label => label.Text ?? "").ToArray();

    [AvaloniaFact]
    public Task ServiceTierReportComparesRequestedAndReportedWithoutDoubleCounting() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var store = host.Store;
        var chat = host.CreateChat("Release review");
        const string model = "atlas-chat";
        await File.WriteAllTextAsync(UsagePricing.FilePath(host.Profile),
            """{"models":{"atlas-chat":{"input":2,"output":8,"cache_read":0.5}}}""", Token);
        store.AddUsage(chat.Id, 4000, 300, model, 200);
        store.AddTierUsage(chat.Id, model, new TokenUsage(12800, 1800, 1600) { Tier = new("normal", "default") });
        store.AddTierUsage(chat.Id, model, new TokenUsage(1450, 120, 100) { Tier = new("priority", "default") });
        store.AddTierUsage(chat.Id, model, new TokenUsage(0, 0) { Tier = new("priority", null, UnknownUsage: true) });
        store.AddTierUsage(chat.Id, model, new TokenUsage(7200, 560, 1200) { Tier = new("priority", "priority") },
            DateTimeOffset.UtcNow.AddDays(-12));
        await window.OpenAsync(chat.Id);
        var usage = window.UsageAsync();
        var sheet = await ModalAsync(window);
        sheet.Height = 744;
        var lines = UsageLines(sheet);
        Assert.Contains("Service tiers", lines);
        Assert.Contains($"{25450:N0}", lines);
        Assert.Contains(lines, line => line.StartsWith("5 recorded requests"));
        Assert.Contains(lines, line => line.StartsWith("Unknown usage for 1 request."));
        Assert.DoesNotContain(lines, line => line.Contains("Mixture requests"));
        Assert.Contains(lines, line => line.StartsWith("~$0.05") && line.Contains("partial"));
        Assert.Contains(lines, line => line.Contains("Actual charges can differ."));
        Assert.Contains("Missing", lines);
        Assert.Equal(2, lines.Count(line => line.Contains("Unpriced") && line.Contains(" cached")));
        var groups = sheet.GetVisualDescendants().OfType<StackPanel>().Select(AutomationProperties.GetName).OfType<string>();
        Assert.Contains(groups, name => name.Contains("Requested priority. Reported default.") && name.Contains("Unpriced"));
        Assert.Contains(groups, name => name.Contains("Reported Missing.") && name.Contains("Usage unknown") && !name.Contains("0 in"));
        var period = sheet.GetVisualDescendants().OfType<ComboBox>().Single();
        period.SelectedIndex = 0;
        await UntilAsync(() => UsageLines(sheet).Any(t => t.StartsWith("4 recorded requests")), "Range did not refresh.");
        Assert.DoesNotContain(groups, name => name.Contains("Requested priority. Reported priority."));
        Assert.Contains($"{18250:N0}", UsageLines(sheet));
        Frame(sheet, "service-tiers");
        Click(sheet.Cancel);
        await usage;
    });

    [AvaloniaFact]
    public Task ServiceTierReportKeepsPathsAndConfiguredKeysOutOfLabels() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var variable = "HERMES_UI_USAGE_" + Guid.NewGuid().ToString("N");
        const string sensitive = "synthetic-billing-key";
        try
        {
            Environment.SetEnvironmentVariable(variable, sensitive);
            host.Configure(host.Settings with { KeyVariable = variable });
            var chat = host.CreateChat("Inspect /private/machine/project");
            foreach (var model in new[] { sensitive, "/private/atlas.gguf", "https://invalid.example/private/v1?query=x" })
                host.Store.AddTierUsage(chat.Id, model, new TokenUsage(12, 3) { Tier = new("fast", "unknown") });
            await window.OpenAsync(chat.Id);
            var usage = window.UsageAsync();
            var sheet = await ModalAsync(window);
            var lines = UsageLines(sheet);
            Assert.Contains("Model withheld", lines);
            Assert.Contains("unknown", lines);
            string visible = string.Join('\n', lines.Concat(sheet.GetVisualDescendants().OfType<Control>()
                .SelectMany(c => new[] { AutomationProperties.GetName(c), ToolTip.GetTip(c)?.ToString() })));
            Assert.DoesNotContain(sensitive, visible);
            Assert.DoesNotContain("private/", visible);
            Assert.DoesNotContain("invalid.example", visible);
            Click(sheet.Cancel);
            await usage;
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    });

    [AvaloniaFact]
    public Task ServiceTierReportLimitsDisplayedGroupsWhileCountingAllRequests() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var chat = host.CreateChat("Range review");
        for (int i = 0; i < 21; i++)
            host.Store.AddTierUsage(chat.Id, $"demo/long-model-name-{i:D2}", new TokenUsage(21, 1)
            {
                Tier = new("ultrafast", "standard")
            });
        var usage = window.UsageAsync();
        var sheet = await ModalAsync(window);
        sheet.Width = 388;
        Frame(sheet, "service-tiers-narrow");
        var lines = UsageLines(sheet);
        Assert.Equal(20, lines.Count(line => line == "ultrafast"));
        Assert.Contains(lines, line => line.StartsWith("Showing 20 of 21 groups."));
        Assert.Contains(lines, line => line.StartsWith("21 recorded requests"));
        Assert.Contains($"{441:N0}", lines);
        Click(sheet.Cancel);
        await usage;
    });
}
