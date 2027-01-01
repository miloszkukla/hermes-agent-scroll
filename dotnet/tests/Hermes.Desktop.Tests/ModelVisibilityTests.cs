using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hermes.Desktop.Views;
using Hermes.Gateway.Tests;
using Hermes.Runtime;
using Microsoft.AspNetCore.Builder;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static Button VisibilityAction(Sheet picker, string action, string id)
    {
        picker.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        return Assert.Single(picker.GetVisualDescendants().OfType<Button>(),
            button => AutomationProperties.GetName(button) == action + " · " + id && button.IsEffectivelyVisible);
    }

    private static void VisibilityEdit(Sheet picker, string command)
    {
        var menu = Assert.IsType<MenuFlyout>(ButtonNamed(picker, "Edit").Flyout);
        var item = Assert.Single(menu.Items.OfType<MenuItem>(), i => i.Header as string == command);
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task ModelVisibilityKeyboardDiscoveryAndSearchDoNotSwitchOrReload()
    {
        int requests = 0;
        var models = Enumerable.Range(1, 1200).Select(i => new { id = $"pick-{i:D4}" }).ToArray();
        await using var catalog = await TestGateway.StartAsync(app => app.MapGet("/v1/models", () =>
        {
            Interlocked.Increment(ref requests);
            return new { data = models };
        }));
        await WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var uri = new Uri(catalog.BaseUrl, "/v1").AbsoluteUri;
            host.Configure(host.Settings with { BaseUrl = uri }, "fixture-token");
            var source = host.OpenFavoriteModels()!;
            var opening = window.ChooseModelAsync();
            var model = await ModalAsync(window);
            Assert.Equal(0, requests);
            Click(ButtonNamed(model, "Load models"));
            var picker = await ChildEditorAsync(model, "Choose model");
            var rows = Assert.Single(picker.Form.Children.OfType<ListBox>());
            var search = SetupInput(picker, "Filter models");
            Assert.Equal(51, rows.ItemCount);
            Assert.Empty(Directory.GetFiles(host.Profile.Home, "model-visibility-*.json"));
            Assert.True(search.Focus());
            picker.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
            picker.KeyReleaseQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
            Assert.Equal(1, rows.SelectedIndex);
            picker.KeyPressQwerty(PhysicalKey.H, RawInputModifiers.Alt);
            picker.KeyReleaseQwerty(PhysicalKey.H, RawInputModifiers.Alt);
            Assert.Equal(50, rows.ItemCount);
            Assert.Equal(1, rows.SelectedIndex);
            search.Text = "pick-00";
            await UntilAsync(() => rows.ItemCount == 99, "Partial search did not span all hidden IDs.");
            Assert.DoesNotContain(picker.GetVisualDescendants().OfType<Button>(), b =>
                b.Content as string == "Add ID" && b.IsEffectivelyVisible);
            search.Text = "pIcK-0001";
            await UntilAsync(() => rows.ItemCount == 1, "The search did not reveal the hidden model.");
            Click(VisibilityAction(picker, "Show model", "pick-0001"));
            search.Text = "1200";
            await UntilAsync(() => picker.GetVisualDescendants().OfType<TextBlock>().Any(label =>
                label.Text == "pick-1200"), "The last ID was outside the search.");
            Click(FavoriteStar(picker, "pick-1200"));
            search.Text = "";
            await UntilAsync(() => rows.ItemCount == 52, "Favorites were not pinned over the default cutoff.");
            VisibilityEdit(picker, "Hide all models");
            Assert.Equal(2, rows.ItemCount);
            var show = Assert.IsType<ToggleButton>(ButtonNamed(picker, "Show hidden"));
            show.IsChecked = true;
            Assert.Equal(1201, rows.ItemCount);
            Frame(picker, "visibility-catalog");
            Assert.Contains(picker, model.OwnedWindows);
            Assert.True(rows.Bounds.Height >= 300);
            Assert.True(picker.Bounds.Height < window.Bounds.Height);
            show.IsChecked = false;
            Assert.Equal(2, rows.ItemCount);
            VisibilityEdit(picker, "Show all models");
            Assert.Equal(1201, rows.ItemCount);
            VisibilityEdit(picker, "Reset visibility…");
            var review = await ChildEditorAsync(picker, "Reset model visibility?");
            Click(review.Cancel);
            Assert.Equal(1201, rows.ItemCount);
            VisibilityEdit(picker, "Reset visibility…");
            var confirm = await ChildEditorAsync(picker, "Reset model visibility?");
            Click(confirm.Accept);
            await UntilAsync(() => rows.ItemCount == 52, "Reset did not restore the default cutoff.");
            Assert.Equal(["pick-1200"], source.Read());
            Click(picker.Cancel);
            Click(model.Cancel);
            await opening;
            Assert.Equal("local-model", window.CurrentChat.Model);
            Assert.Empty(host.Store.List());
            Assert.Equal(1, requests);
        });
    }

    [AvaloniaFact]
    public async Task ModelVisibilityManualIdsAndCurrentModelDoNotDisturbAnActiveGrant()
    {
        var requests = new List<ProviderOptions>();
        await WithWindowAsync(async (window, _) =>
        {
            window.Height = window.MinHeight;
            window.UpdateLayout();
            var host = window.Host;
            var chat = window.CurrentChat;
            chat.Draft = "/fast auto";
            var selecting = window.SendAsync();
            var consent = await ModalAsync(window);
            Click(consent.Accept);
            await selecting;
            var grant = chat.Fast;
            Assert.NotNull(grant);
            chat.Draft = "A deliberate private draft.";
            var opening = window.ChooseModelAsync();
            var model = await ModalAsync(window);
            var picker = await StarsAsync(model);
            var source = host.OpenFavoriteModels()!;
            var search = SetupInput(picker, "Filter models");
            var list = Assert.Single(picker.Form.Children.OfType<ListBox>());
            const string id = "Operator/Fine-tuned-forecast-model-2027:latest";
            search.Text = id;
            await UntilAsync(() => list.ItemCount == 0, "Manual input selected an existing model.");
            Assert.Empty(source.Visibility().Models);
            Frame(picker, "visibility-add");
            Click(ButtonNamed(picker, "Add ID"));
            Assert.False(picker.Error.IsVisible, picker.Error.Text);
            Assert.Equal([id], source.Visibility().Models);
            Assert.Equal(1, list.ItemCount);
            picker.Width = picker.MinWidth;
            Frame(picker, "visibility-minimum");
            Assert.Contains(picker, model.OwnedWindows);
            Assert.True(picker.Bounds.Height <= window.MinHeight - 35);
            Assert.InRange(list.Bounds.Height, 146, 180);
            var viewport = Assert.IsType<ScrollViewer>(picker.Form.Parent);
            Assert.True(viewport.Extent.Height <= viewport.Viewport.Height + 1);
            Assert.True(viewport.Extent.Width <= viewport.Viewport.Width + 1);
            var forget = VisibilityAction(picker, "Forget manual ID", id);
            Assert.True(forget.IsEffectivelyVisible);
            Click(VisibilityAction(picker, "Hide model", id));
            search.Text = "";
            await UntilAsync(() => list.ItemCount == 1, "Clearing the filter did not hide the manual record.");
            Click(VisibilityAction(picker, "Hide model", chat.Model!));
            Assert.Equal(1, list.ItemCount);
            Click(VisibilityAction(picker, "Show model", chat.Model!));
            Click(picker.Cancel);
            picker = await StarsAsync(model);
            var show = Assert.IsType<ToggleButton>(ButtonNamed(picker, "Show hidden"));
            show.IsChecked = true;
            Click(VisibilityAction(picker, "Forget manual ID", id));
            Assert.Empty(source.Visibility().Models);
            Click(picker.Cancel);
            Click(model.Cancel);
            await opening;
            Assert.Equal("A deliberate private draft.", chat.Draft);
            Assert.Equal("gpt-6-astra", chat.Model);
            Assert.Same(grant, chat.Fast);
            Assert.Empty(source.Read());
            Assert.Empty(host.Store.List());
            Assert.Empty(requests);
        }, SpeedSetup, observed: requests.Add);
    }

    [AvaloniaFact]
    public Task ModelVisibilitySwitchingProfilesScopesManualRowsAndInvalidatesEditors() =>
        WithWindowAsync(async (window, _) =>
        {
            var first = window.Host.OpenFavoriteModels()!.Visibility();
            first.Add("private-model");
            await window.SwitchProfileAsync("reviewer");
            SpeedSetup(window.Host);
            Assert.Throws<InvalidOperationException>(first.Reset);
            var second = window.Host.OpenFavoriteModels()!.Visibility();
            Assert.Empty(second.Models);
            second.Add("work-model");
            var opening = window.ChooseModelAsync();
            var model = await ModalAsync(window);
            var picker = await StarsAsync(model);
            Assert.True(VisibilityAction(picker, "Forget manual ID", "work-model").IsEffectivelyVisible);
            Assert.DoesNotContain(picker.GetVisualDescendants().OfType<TextBlock>(), label => label.Text == "private-model");
            Click(picker.Cancel);
            Click(model.Cancel);
            await opening;
            await window.SwitchProfileAsync("default");
            SpeedSetup(window.Host);
            Assert.Equal(["private-model"], window.Host.OpenFavoriteModels()!.Visibility().Models);
            Assert.Throws<InvalidOperationException>(second.Reset);
        }, SpeedSetup);

    [AvaloniaFact]
    public Task ModelVisibilityRefusesStaleDialogsWithoutWritingTheNewRoute() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var current = window.CurrentChat.Model!;
            var opening = window.ChooseModelAsync();
            var model = await ModalAsync(window);
            var picker = await StarsAsync(model);
            var edit = VisibilityAction(picker, "Hide model", current);
            host.Configure(host.Settings with { BaseUrl = "https://another.invalid/v1" });
            Click(edit);
            Assert.True(picker.Error.IsVisible);
            Assert.Empty(Directory.GetFiles(host.Profile.Home, "model-visibility-*.json"));
            Click(picker.Cancel);
            Click(model.Cancel);
            await opening;
            Assert.Equal(current, window.CurrentChat.Model);
            Assert.Empty(host.Store.List());
        }, SpeedSetup);

    [AvaloniaFact]
    public Task ModelVisibilityHiddenSelectionStillRequiresAReviewOfModelAndCharges() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var chat = window.CurrentChat;
            chat.Draft = "/reasoning high";
            var selecting = window.SendAsync();
            Click((await ModalAsync(window)).Accept);
            await selecting;
            var reasoning = chat.Reasoning;
            Assert.NotNull(reasoning);
            var visible = host.OpenFavoriteModels()!.Visibility();
            visible.Add("hidden-model");
            visible.SetAll(false);
            var opening = window.ChooseModelAsync();
            var model = await ModalAsync(window);
            var picker = await StarsAsync(model);
            var search = SetupInput(picker, "Filter models");
            search.Text = "hidden-model";
            await UntilAsync(() => picker.GetVisualDescendants().OfType<Button>().Any(b =>
                AutomationProperties.GetName(b) == "Show model · hidden-model"), "The hidden model was unavailable.");
            search.Focus();
            picker.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await UntilAsync(() => !model.IsVisible, "The model picker did not advance to review.");
            var review = await ModalAsync(window);
            review.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Equal("Review model and charges · Hermes", review.Title);
            Assert.Contains("hidden-model", Assert.Single(review.Form.Children.OfType<TextBox>()).Text);
            Click(review.Cancel);
            await opening;
            Assert.Equal("gpt-6-astra", window.CurrentChat.Model);
            Assert.Same(reasoning, chat.Reasoning);
            Assert.True(host.OpenFavoriteModels()!.Visibility().IsHidden("hidden-model"));
        }, SpeedSetup);
}
