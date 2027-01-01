using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Desktop.Views;
using Hermes.Runtime;
using Hermes.Server;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static Button FavoriteStar(Sheet picker, string model, bool saved = false)
    {
        picker.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var action = saved ? "Remove from favorites" : "Add to favorites";
        return Assert.Single(picker.GetVisualDescendants().OfType<Button>(),
            button => AutomationProperties.GetName(button) == action + " · " + model && button.IsEffectivelyVisible);
    }

    private static async Task<Sheet> StarsAsync(Sheet owner)
    {
        Click(ButtonNamed(owner, "Favorites"));
        var sheet = await ChildEditorAsync(owner, "Favorite models");
        sheet.UpdateLayout();
        return sheet;
    }

    [AvaloniaFact]
    public async Task FavoriteModelsFilterAndStarOfflineWithoutChangingModelOrDraft()
    {
        var requests = new List<ProviderOptions>();
        await WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var chat = window.CurrentChat;
            chat.Draft = "Existing notes";
            var opening = window.ChooseModelAsync();
            var model = await ModalAsync(window);
            Frame(model, "favorites-entry");
            SetupInput(model, "Model ID").Text = "vendor/Small:latest";
            var saved = host.OpenFavoriteModels()!;
            var picker = await StarsAsync(model);
            var search = SetupInput(picker, "Filter models");
            var list = Assert.Single(picker.Form.Children.OfType<ListBox>());
            Assert.Equal(2, list.ItemCount);
            Click(FavoriteStar(picker, "vendor/Small:latest"));
            Assert.True(picker.IsVisible);
            Assert.True(Assert.IsType<Avalonia.Controls.Primitives.ToggleButton>(
                FavoriteStar(picker, "vendor/Small:latest", true)).IsChecked);
            Assert.Equal(["vendor/Small:latest"], saved.Read());
            search.Text = "No matches";
            await UntilAsync(() => !picker.Accept.IsEnabled, "An empty search still had a selection.");
            Assert.Equal(0, list.ItemCount);
            search.Text = "AsTrA";
            await UntilAsync(() => list.ItemCount == 1, "The model filter did not update.");
            Assert.True(search.Focus());
            picker.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
            picker.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
            Assert.True(picker.IsVisible);
            Assert.Equal(["vendor/Small:latest", "gpt-6-astra"], saved.Read());
            search.Text = "";
            await UntilAsync(() => list.ItemCount == 2, "Clearing the filter did not restore both rows.");
            Frame(picker, "favorites-list");
            picker.Width = 388;
            Frame(picker, "favorites-narrow");
            var viewport = Assert.IsType<ScrollViewer>(picker.Form.Parent);
            Assert.True(viewport.Extent.Height <= viewport.Viewport.Height + 1);
            var only = Assert.Single(picker.GetVisualDescendants().OfType<CheckBox>());
            only.IsChecked = true;
            var label = Assert.Single(list.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "gpt-6-astra");
            var point = label.TranslatePoint(new Point(5, 5), picker)!.Value;
            picker.MouseDown(point, MouseButton.Left, RawInputModifiers.Shift);
            picker.MouseUp(point, MouseButton.Left, RawInputModifiers.Shift);
            Assert.Equal(1, list.ItemCount);
            Assert.Equal(["vendor/Small:latest"], saved.Read());
            Click(picker.Cancel);
            Click(model.Cancel);
            await opening;
            Assert.Equal("Existing notes", chat.Draft);
            Assert.Equal("gpt-6-astra", chat.Model);
            Assert.Equal(chat.Model, host.Profile.Load().Model);
            Assert.Empty(host.Store.List());
            Assert.Empty(requests);
        }, SpeedSetup, observed: requests.Add);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task FavoriteModelsRequireChargeAndDestinationReviewFromTheChatSelector(bool accept) =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var id = host.CreateInteractiveChat().Id;
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            chat.Draft = "Do not send this.";
            host.Configure(host.Settings with { BaseUrl = "https://new.invalid/path/v1", Model = "new-default" });
            host.OpenFavoriteModels()!.Set("Vendor/favorite", true);
            var opening = window.ChooseModelAsync();
            var provider = await ModalAsync(window);
            Assert.Equal("Review provider · Hermes", provider.Title);
            var picker = await StarsAsync(provider);
            Click(picker.Accept);
            await UntilAsync(() => !provider.IsVisible, "Provider selector did not close.");
            var review = await ModalAsync(window);
            Assert.Equal("Review model and charges · Hermes", review.Title);
            var details = Assert.Single(review.Form.Children.OfType<TextBox>()).Text;
            Assert.Contains("Vendor/favorite", details);
            Assert.Contains("https://new.invalid/path/v1/chat/completions", details);
            Assert.Contains("Previous provider", details);
            Assert.Contains("Costs may change", details);
            Assert.Equal("gpt-6-astra", chat.Model);
            Assert.True(host.ReviewProvider(id).NeedsConfirmation);
            Click(accept ? review.Accept : review.Cancel);
            await opening;
            Assert.Equal(!accept, host.ReviewProvider(id).NeedsConfirmation);
            Assert.Equal(accept ? "Vendor/favorite" : "gpt-6-astra", host.Store.Get(id)!.Model);
            Assert.Equal(host.Store.Get(id)!.Model, chat.Model);
            Assert.Equal("new-default", host.Profile.Load().Model);
            Assert.Equal("Do not send this.", chat.Draft);
            Assert.Empty(host.Store.Messages(id));
        }, SpeedSetup);

    [AvaloniaTheory]
    [InlineData("pick")]
    [InlineData("reset")]
    [InlineData("gpt-5.4")]
    public Task FavoriteModelsInSlashPickerAreLiteralAndStillRequireReview(string choice) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            var host = window.Host;
            host.OpenFavoriteModels()!.Set(choice, true);
            chat.SavedText = "My notes";
            chat.Draft = "/model";
            var opening = window.SendAsync();
            var model = await ModalAsync(window);
            var picker = await StarsAsync(model);
            Click(picker.Accept);
            await UntilAsync(() => SetupInput(model, "Model ID").Text == choice, "Favorite did not fill the model ID.");
            Assert.Equal("gpt-6-astra", chat.Model);
            Assert.Equal("/model", chat.Draft);
            Click(model.Accept);
            var review = await ModalAsync(window);
            Assert.Equal("Review model and charges · Hermes", review.Title);
            Assert.Contains("Model   " + choice, Assert.Single(review.Form.Children.OfType<TextBox>()).Text);
            Click(review.Accept);
            await opening;
            Assert.Equal(choice, chat.Model);
            Assert.Equal("My notes", chat.Draft);
            Assert.Equal("gpt-6-astra", host.Settings.Model);
            Assert.Empty(host.Store.List());
        }, SpeedSetup);

    [AvaloniaFact]
    public Task FavoriteModelsRejectAnOpenPickerAfterProviderChanges() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var opening = window.ChooseModelAsync();
        var model = await ModalAsync(window);
        var picker = await StarsAsync(model);
        host.Configure(host.Settings with { BaseUrl = "https://changed.invalid/v1" });
        Click(FavoriteStar(picker, "gpt-6-astra"));
        Assert.True(picker.Error.IsVisible);
        Assert.Empty(host.OpenFavoriteModels()!.Read());
        Click(picker.Accept);
        Assert.True(picker.IsVisible);
        Assert.False(File.Exists(Path.Combine(host.Profile.Home, "favorite-models.json")));
        Click(picker.Cancel);
        Click(model.Cancel);
        await opening;
        Assert.Empty(host.Store.List());
    }, SpeedSetup);

    [AvaloniaFact]
    public Task FavoriteModelsAreUnavailableForAProvisionalProvider() => WithWindowAsync(async (window, _) =>
    {
        window.Host.ConfigureTemporary(window.Host.Settings with { BaseUrl = "https://changed.invalid/v1" });
        var opening = window.ChooseModelAsync();
        var model = await ModalAsync(window);
        Assert.DoesNotContain(model.GetVisualDescendants().OfType<Button>(), b => b.Content as string == "Favorites");
        Assert.True(ButtonNamed(model, "Load models").IsEnabled);
        Click(model.Cancel);
        await opening;
    }, SpeedSetup);

    [AvaloniaFact]
    public Task FavoriteModelsLoadOnlyOnExplicitRequestAndKeepStarsAfterTheCatalogStops() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            using var remote = new AgentHost(new Profile(host.Profile.Root, "catalog"), _ => new FixtureProvider());
            remote.Configure(new Preferences { Model = "catalog-model" });
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secret = Guid.NewGuid().ToString("N");
            var server = HermesApi.RunCoreAsync(remote, secret, 0, stop.Token, started: uri => ready.TrySetResult(uri));
            try
            {
                var origin = await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
                host.Configure(host.Settings with { BaseUrl = new Uri(origin, "/v1").AbsoluteUri }, secret);
                var opening = window.ChooseModelAsync();
                var model = await ModalAsync(window);
                var picker = await StarsAsync(model);
                var list = Assert.Single(picker.Form.Children.OfType<ListBox>());
                Assert.Equal(1, list.ItemCount);
                var load = ButtonNamed(picker, "Load models");
                Click(load);
                await UntilAsync(() => load.IsEnabled, "Model discovery did not finish.");
                Assert.False(picker.Error.IsVisible, picker.Error.Text);
                Click(FavoriteStar(picker, "hermes-agent"));
                Assert.DoesNotContain(secret, File.ReadAllText(Path.Combine(host.Profile.Home, "favorite-models.json")));
                Click(picker.Cancel);
                await stop.CancelAsync();
                await server.WaitAsync(TimeSpan.FromSeconds(25), Token);
                picker = await StarsAsync(model);
                Click(FavoriteStar(picker, "hermes-agent", true));
                Assert.Empty(host.OpenFavoriteModels()!.Read());
                Click(picker.Cancel);
                Click(model.Cancel);
                await opening;
                Assert.Empty(host.Store.List());
                Assert.Empty(remote.Store.List());
            }
            finally
            {
                await stop.CancelAsync();
                await server.WaitAsync(TimeSpan.FromSeconds(25), Token);
            }
        });
}
