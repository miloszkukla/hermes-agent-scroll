using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Desktop.Views;
using Hermes.Messaging;
using Hermes.Portal;
using Hermes.Portal.Tests;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static string ProfileInfo(Sheet sheet)
    {
        sheet.UpdateLayout();
        return string.Join("\n", sheet.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text));
    }

    [AvaloniaTheory]
    [InlineData("/plugins update", "Updates are unavailable")]
    [InlineData("/plugins auto-update on", "Updates are unavailable")]
    [InlineData("/billing", "Sign in")]
    [InlineData("/billing plan", "Sign in")]
    [InlineData("/billing topup", "Purchases")]
    [InlineData("/billing upgrade", "Purchases")]
    [InlineData("/billing\nplan", "single line")]
    [InlineData("/q /plugins", "idle private chat")]
    [InlineData("/q /platforms pause telegram", "idle private chat")]
    [InlineData("/platform pause telegram", "Use /platforms instead")]
    [InlineData("/gateway resume discord", "Use /platforms instead")]
    [InlineData("/queue /platform pause telegram", "idle private chat")]
    [InlineData("/s /gateway resume slack", "idle private chat")]
    [InlineData("/queue edit 1 /billing", "idle private chat")]
    [InlineData("/s /platforms", "idle private chat")]
    public Task DesktopProfileControlsRejectUpdatersPurchasesAndIndirectRequests(string command, string reason) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = command;
            await window.SendAsync();
            Assert.Contains(reason, chat.Warning);
            Assert.Equal(command, chat.Draft);
            Assert.Empty(chat.LocalQueue);
            Assert.Empty(window.OwnedWindows);
            Assert.Empty(window.Host.Store.List());
            chat.Draft = "";
        });

    [AvaloniaTheory]
    [InlineData("/billing")]
    [InlineData("/billing plan")]
    [InlineData("/plugins")]
    [InlineData("/platforms list")]
    [InlineData("/platform")]
    [InlineData("/gateway")]
    [InlineData("/platforms resume discord")]
    public Task DesktopProfileControlsCannotReachTheDeviceFromAConnectedChat(string command) =>
        WithGatewayWindowAsync(false, async (window, _, _, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = command;
            await window.SendAsync();
            Assert.Contains("idle private chat", chat.Warning);
            Assert.Equal(command, chat.Draft);
            Assert.Empty(window.OwnedWindows);
            Assert.Null(chat.Id);
            Assert.Empty(window.Host.Store.List());
        });

    [AvaloniaFact]
    public Task DesktopProfileControlsSearchManifestsWithoutImportingOrRunningPlugins() =>
        WithWindowAsync(async (window, _) =>
        {
            var home = window.Host.Profile.Home;
            foreach (string name in new[] { "build-notes", "review-dates", "local-calendar" })
            {
                var root = Directory.CreateDirectory(Path.Combine(home, "plugins", name)).FullName;
                File.WriteAllText(Path.Combine(root, "plugin.yaml"),
                    $"name: {name}\nversion: 1.2.3\ndescription: hidden-description\n");
                File.WriteAllText(Path.Combine(root, "__init__.py"), "raise RuntimeError('hidden-code')");
            }
            File.WriteAllText(Path.Combine(home, "config.yaml"), """
                plugins:
                  enabled:
                    - build-notes
                  disabled:
                    - local-calendar
                """);
            var chat = window.CurrentChat;
            chat.Draft = "/PLUGINS";
            var opening = window.SendAsync();
            var dialog = await ModalAsync(window);
            var view = ProfileInfo(dialog);
            Assert.Contains("Python", view);
            Assert.Contains("build-notes", view);
            Assert.Contains("1.2.3", view);
            Assert.Contains("disabled", view);
            Assert.DoesNotContain("hidden-", view);
            Assert.DoesNotContain(home, view);
            Frame(dialog, "installed-plugins");
            var filter = Assert.Single(dialog.Form.Children.OfType<TextBox>());
            filter.Text = "REVIEW";
            await UntilAsync(() => !ProfileInfo(dialog).Contains("local-calendar"), "Plugin list did not filter.");
            Assert.Contains("review-dates", ProfileInfo(dialog));
            filter.Text = "other";
            await UntilAsync(() => ProfileInfo(dialog).Contains("No matching plugins"), "No empty state.");
            Click(dialog.Cancel);
            await opening;
            Assert.Empty(chat.Draft);
            Assert.Null(chat.Warning);
            Assert.Empty(window.Host.Store.List());
        });

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DesktopProfileControlsBillingUsesOneSafeReadAndClosesOnSignOut(bool plan)
    {
        var handler = new Handler((number, _, _) => Task.FromResult(number switch
        {
            1 => Fixture.Device(),
            2 => Fixture.Grant(),
            3 when plan => Fixture.Reply(new
            {
                current = new { tierId = "hidden-identifier", tierName = "Super", monthlyCredits = "1250" },
                details = "hidden-details"
            }),
            3 => Fixture.Reply(new
            {
                balanceUsd = "85.75", monthlyCap = new { limitUsd = "120", spentThisMonthUsd = 34.25 },
                card = "hidden-payment", org = "hidden-org", autoReload = new { enabled = false }
            }),
            _ => throw new InvalidOperationException()
        }));
        using var portal = new NousPortal(handler, Fixture.Models());
        await portal.SignInAsync(_ => { }, Token);
        await WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = plan ? "/billing PLAN" : "/billing";
            var opening = window.SendAsync();
            var sheet = await ModalAsync(window);
            await UntilAsync(() => ProfileInfo(sheet).Contains(plan ? "Super" : "85.75"), "Billing did not display.");
            var text = ProfileInfo(sheet);
            Assert.DoesNotContain("hidden-", text);
            Assert.DoesNotContain(Fixture.Access, text);
            Assert.DoesNotContain(Fixture.Refresh, text);
            Assert.Contains("READ ONLY", text);
            Assert.Equal(3, handler.Requests.Count);
            var request = handler.Requests.Last();
            Assert.Equal("GET", request.Method);
            Assert.EndsWith(plan ? "/api/billing/subscription" : "/api/billing/state", request.Url);
            Assert.Empty(request.Body);
            Frame(sheet, plan ? "nous-plan" : "nous-balance");
            portal.SignOut();
            await opening.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Empty(window.OwnedWindows);
            Assert.Empty(sheet.Form.Children);
            Assert.Empty(chat.Draft);
            Assert.Empty(window.Host.Store.List());
        }, portal: portal);
    }

    [AvaloniaFact]
    public async Task DesktopProfileControlsCancelPendingBillingWhenTheUserClosesTheSheet()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler(async (number, _, token) =>
        {
            if (number == 1) return Fixture.Device();
            if (number == 2) return Fixture.Grant();
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { stopped.TrySetResult(); }
            return Fixture.Error("hidden-error");
        });
        using var portal = new NousPortal(handler, Fixture.Models());
        await portal.SignInAsync(_ => { }, Token);
        await WithWindowAsync(async (window, _) =>
        {
            window.CurrentChat.Draft = "/billing";
            var opening = window.SendAsync();
            var sheet = await ModalAsync(window);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Click(sheet.Cancel);
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            await opening;
            Assert.True(portal.IsSignedIn);
            Assert.Empty(window.Host.Store.List());
            Assert.Equal(3, handler.Requests.Count);
        }, portal: portal);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DesktopProfileControlsShowTheLiveOwnerAndRequireAFreshDecision(bool accept) =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var path = Path.Combine(host.Profile.Home, "messaging.db");
            using var run = PlatformRun.Start(path, ["telegram", "slack", "email"]);
            run.Retry("telegram");
            run.Connected("slack");
            run.Failed("email");
            string State(string name) => host.Platforms.Read(Token).Platforms.Single(p => p.Name == name).State;
            var chat = window.CurrentChat;
            chat.Draft = accept ? "/PLATFORMS list" : "/platforms";
            var opening = window.SendAsync();
            var view = await ModalAsync(window);
            Assert.Equal("Messaging platforms · Hermes", view.Title);
            string text = ProfileInfo(view);
            Assert.Contains("telegram", text);
            Assert.Contains("connected", text);
            Assert.Contains("failed", text);
            Assert.DoesNotContain(host.Profile.Home, text);
            Assert.Equal("retrying", State("telegram"));
            Frame(view, "messaging-platforms");
            Click(ButtonNamed(view, "Pause retries"));
            var review = await ModalAsync(window);
            Assert.Equal("Pause reconnects? · Hermes", review.Title);
            Assert.Equal("retrying", State("telegram"));
            Click(accept ? review.Accept : review.Cancel);
            var again = await ModalAsync(window);
            Assert.Equal("Messaging platforms · Hermes", again.Title);
            Assert.Equal(accept ? "paused" : "retrying", State("telegram"));
            Assert.Equal("connected", State("slack"));
            Click(again.Cancel);
            await opening;
            Assert.Empty(chat.Draft);
            if (accept)
            {
                chat.Draft = "/platforms resume telegram";
                var resume = window.SendAsync();
                review = await ModalAsync(window);
                Assert.Contains("Provider charges", ProfileInfo(review));
                Assert.Equal("paused", State("telegram"));
                Click(review.Accept);
                await resume;
                Assert.Equal("retrying", State("telegram"));
                Assert.Empty(chat.Draft);
            }
            Assert.Empty(host.Store.List());
        });

    [AvaloniaFact]
    public Task DesktopProfileControlsCannotTransferApprovalToAnotherMessagingRun() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var path = Path.Combine(host.Profile.Home, "messaging.db");
            using var old = PlatformRun.Start(path, ["telegram"]);
            old.Retry("telegram");
            var chat = window.CurrentChat;
            chat.Draft = "/platforms pause telegram";
            var opening = window.SendAsync();
            var review = await ModalAsync(window);
            old.Dispose();
            using var next = PlatformRun.Start(path, ["telegram"]);
            next.Retry("telegram");
            Click(review.Accept);
            await opening;
            Assert.Contains("Refresh", chat.Warning);
            Assert.Equal("/platforms pause telegram", chat.Draft);
            Assert.Equal("retrying", Assert.Single(host.Platforms.Read(Token).Platforms).State);
            Assert.Empty(host.Store.List());
            chat.Draft = "";
        });
}
