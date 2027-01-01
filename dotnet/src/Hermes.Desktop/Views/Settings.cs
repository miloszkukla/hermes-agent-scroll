using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;
using Hermes.Portal;
using Hermes.Runtime;
using Hermes.Tools;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private void ShowSettings(object? sender, RoutedEventArgs e) => Run(() => SettingsAsync());

    internal async Task<bool> SettingsAsync(bool voice = false, bool images = false, bool connections = false)
    {
        RequireStoppedApi();
        if (_settingsOpen) return false;
        bool openLocal = false;
        bool openCodex = false;
        _settingsOpen = true;
        try
        {
            var original = _host.Settings;
            var sheet = new Sheet("Settings", "Save changes", 750, 810);
            var preset = new ComboBox
            {
                ItemsSource = ProviderPreset.All.Select(p => p.Name).Append("Custom endpoint").ToArray(),
                SelectedIndex = ProviderPreset.All.ToList().FindIndex(p => p.BaseUrl == original.BaseUrl)
            };
            if (preset.SelectedIndex == -1) preset.SelectedIndex = ProviderPreset.All.Count;
            var protocol = new ComboBox { ItemsSource = Enum.GetValues<ProviderKind>(), SelectedItem = original.Protocol };
            var url = Ui.Input(original.BaseUrl, "Provider base URL");
            var model = Ui.Input(original.Model, "Model ID");
            var variable = Ui.Input(original.KeyVariable, "Optional environment variable");
            var key = Ui.Input(null, "Optional key for this app session");
            key.PasswordChar = '●';
            var clearKey = new CheckBox { Content = "Forget the temporary key" };
            var context = new NumericUpDown { Minimum = 4096, Maximum = 10000000, Increment = 1024, Value = original.ContextWindow };
            var output = new NumericUpDown { Minimum = 1, Maximum = 1000000, Increment = 512, Value = original.OutputTokens };
            var iterations = new NumericUpDown { Minimum = 1, Maximum = 500, Value = original.MaxIterations };
            var effort = new ComboBox { ItemsSource = new[] { "Provider default", "none", "minimal", "low", "medium", "high", "xhigh", "max" },
                SelectedItem = original.Effort ?? "Provider default" };
            var look = original;
            var fallbacks = original.Fallbacks;
            var access = new ComboBox { ItemsSource = Enum.GetValues<AccessMode>(), SelectedItem = original.Access };
            var vision = new CheckBox { Content = "Allow images for vision-capable models", IsChecked = original.Vision };
            var project = new CheckBox { Content = "Include project instructions in new chats", IsChecked = original.ReadProjectFiles };
            var review = new CheckBox { Content = "Offer memory and skill reviews after useful work", IsChecked = original.AutoReview };
            var summaries = new CheckBox { Content = "Offer model summaries of earlier chats", IsChecked = original.RecallSummaries };
            var catchUp = new CheckBox { Content = "Run eligible missed routines after startup", IsChecked = original.CatchUpMissed };
            var toolsets = new ToolsetEditor(original);
            var container = new CheckBox { Content = "Run terminal commands in Docker", IsChecked = original.Docker != null };
            var image = Ui.Input(original.Docker?.Image, "Local image name or digest");
            var cli = Ui.Input(original.Docker?.Executable, "Optional absolute Docker CLI path");
            var network = new CheckBox { Content = "Allow container networking", IsChecked = original.Docker?.AllowNetwork ?? false };
            var writable = new CheckBox { Content = "Allow writes to the project mount", IsChecked = original.Docker?.WritableWorkspace ?? false };
            var ssh = new SshEditor(original.Ssh, container);
            var code = new CodeEditor(original.Code);
            var enter = new CheckBox { Content = "Press Enter to send", IsChecked = original.SendOnEnter };
            var tray = new CheckBox { Content = "Show Hermes in the system tray", IsChecked = original.ShowTrayIcon };
            var instructions = Ui.Input(original.Instructions, "Additional guidance for new chats", 4);
            var children = new SubagentEditor(original);
            var speech = new SpeechEditor(original);
            var generation = new ImageSettings(original.Images);
            var tip = Ui.Label("Choose a provider and enter a model ID, or load models from the endpoint. A local server can run without a key.", "muted");

            Preferences Values() => original with
            {
                BaseUrl = url.Text?.Trim().TrimEnd('/') ?? "", Model = model.Text?.Trim() ?? "",
                Protocol = (ProviderKind)protocol.SelectedItem!, KeyVariable = variable.Text?.Trim() ?? "",
                ContextWindow = (int)(context.Value ?? 64000), OutputTokens = (int)(output.Value ?? 4096),
                MaxIterations = (int)(iterations.Value ?? 25), Vision = vision.IsChecked == true,
                Effort = effort.SelectedIndex > 0 ? effort.SelectedItem as string : null,
                Theme = look.Theme, Artwork = look.Artwork, Accent = look.Accent, Skin = look.Skin,
                ChatFont = look.ChatFont, ChatTextSize = look.ChatTextSize,
                Access = (AccessMode)access.SelectedItem!, ReadProjectFiles = project.IsChecked == true,
                SendOnEnter = enter.IsChecked == true, Instructions = instructions.Text?.Trim() ?? "",
                ShowTrayIcon = tray.IsChecked == true,
                Subagents = children.Route, SubagentLimit = children.Limit, SubagentIterations = children.Iterations,
                Fallbacks = fallbacks, ToolSearch = toolsets.ToolSearch,
                Speech = speech.Synthesis, Transcription = speech.Transcription, AutoReview = review.IsChecked == true,
                RecallSummaries = summaries.IsChecked == true, Images = generation.Value,
                DisabledToolsets = toolsets.Disabled, CatchUpMissed = catchUp.IsChecked == true, Ssh = ssh.Value, Code = code.Value,
                Docker = container.IsChecked != true ? null : new DockerTerminalOptions(image.Text?.Trim() ?? "",
                    string.IsNullOrWhiteSpace(cli.Text) ? null : cli.Text.Trim(), network.IsChecked == true, writable.IsChecked == true)
            };

            string? Temporary() => clearKey.IsChecked == true ? "" : string.IsNullOrWhiteSpace(key.Text) ? null : key.Text.Trim();

            url.PropertyChanged += (_, e) =>
            {
                if (e.Property != TextBox.TextProperty) return;
                variable.Text = "";
                key.Text = "";
                if (preset.SelectedItem is string name && !ProviderPreset.All.Any(p => p.Name == name && p.BaseUrl == url.Text))
                    preset.SelectedIndex = ProviderPreset.All.Count;
            };
            key.PropertyChanged += (_, e) =>
            {
                if (e.Property == TextBox.TextProperty && !string.IsNullOrWhiteSpace(key.Text)) clearKey.IsChecked = false;
            };

            preset.SelectionChanged += (_, _) =>
            {
                if (preset.SelectedIndex < 0 || preset.SelectedIndex >= ProviderPreset.All.Count) return;
                var entry = ProviderPreset.All[preset.SelectedIndex];
                url.Text = entry.BaseUrl;
                protocol.SelectedItem = entry.Kind;
                variable.Text = entry.KeyVariable;
                key.Text = "";
                model.Text = "";
            };

            var load = Ui.Button("Load models", async (s, _) =>
            {
                var button = (Button)s!;
                button.IsEnabled = false;
                try
                {
                    sheet.Error.IsVisible = false;
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    var models = await _host.ModelsAsync(Values(), Temporary(), timeout.Token);
                    if (models.Count == 0) throw new InvalidOperationException("The endpoint returned no models. Enter a model ID manually.");
                    if (!sheet.IsVisible) return;
                    var choice = await PickAsync(sheet, "Choose model", models);
                    if (choice != null) model.Text = choice;
                }
                catch (Exception ex) { sheet.Fail(ex); }
                finally { button.IsEnabled = true; }
            });
            load.VerticalAlignment = VerticalAlignment.Center;

            var main = new StackPanel { Spacing = 14, Margin = new(0, 10, 0, 0) };
            var behavior = new StackPanel { Spacing = 16, Margin = new(0, 10, 0, 0) };
            var tabs = new TabControl
            {
                ItemsSource = new[]
                {
                    new TabItem { Header = "Model", Content = main },
                    new TabItem { Header = "Behavior", Content = behavior },
                    new TabItem { Header = "Subagents", Content = children.Form },
                    new TabItem { Header = "Connections", Content = ConnectionSettings(sheet) },
                    new TabItem { Header = "Voice", Content = speech.Form },
                    new TabItem { Header = "Tools", Content = toolsets.Form },
                    new TabItem { Header = "Images", Content = generation.Form }
                },
                SelectedIndex = voice ? 4 : images ? 6 : connections ? 3 : 0
            };
            sheet.Form.Children.Add(tabs);
            var form = main.Children;
            form.Add(Ui.Label($"NATIVE AGENT  //  {_host.Profile.Name.ToUpperInvariant()}", "signal"));
            form.Add(tip);
            form.Add(Ui.Columns(Ui.Field("Provider", preset), Ui.Field("API protocol", protocol)));
            form.Add(Ui.Field("Base URL", url, "Chat history and provider credentials are sent to this address."));
            form.Add(Ui.Field("Model", Ui.Columns(model, load, "*,Auto")));
            if (_gateway == null)
            {
                form.Add(Ui.Button(LocalModelAction, (_, _) => { openLocal = true; sheet.Close(false); }, "outline"));
                form.Add(Ui.Button(CodexAction, (_, _) => { openCodex = true; sheet.Close(false); }, "outline"));
            }
            form.Add(PortalOptions(sheet, url, () =>
            {
                preset.SelectedIndex = ProviderPreset.All.ToList().FindIndex(p => p.Name == "Nous");
                url.Text = NousPortal.InferenceBaseUrl;
                protocol.SelectedItem = ProviderKind.ChatCompletions;
                variable.Text = "";
                key.Text = "";
                clearKey.IsChecked = true;
            }));
            form.Add(Ui.Columns(Ui.Field("Key variable", variable), Ui.Field("Temporary API key", key)));
            form.Add(clearKey);
            form.Add(Ui.Columns(Ui.Field("Context window", context), Ui.Field("Maximum response tokens", output)));
            form.Add(Ui.Columns(Ui.Field("Tool round limit", iterations), Ui.Field("Reasoning effort", effort)));
            form.Add(vision);
            var routeSummary = Ui.Label("", "muted");
            void ShowFallbacks() => routeSummary.Text = fallbacks == null ? "Off" :
                string.Join("  →  ", fallbacks.Routes().Select(route => route.Model));
            ShowFallbacks();
            routeSummary.VerticalAlignment = VerticalAlignment.Center;
            form.Add(Ui.Columns(Ui.Button("Fallback models", async (_, _) =>
            {
                try
                {
                    await new FallbackEditor(fallbacks).ShowAsync(sheet, Values, value => fallbacks = value, _lifetime.Token);
                    ShowFallbacks();
                }
                catch (Exception ex) { sheet.Fail(ex); }
            }, "outline"), routeSummary, "Auto,*"));
            form.Add(Ui.Button("Token prices", async (_, _) =>
            {
                try { await ConnectionEditorAsync(sheet, "Token prices", "pricing.json"); }
                catch (Exception ex) { sheet.Fail(ex); }
            }, "outline"));
            form = behavior.Children;
            form.Add(Ui.Columns(Ui.Button("Appearance", async (_, _) =>
            {
                try { await PickAppearanceAsync(sheet, look, choice => look = choice); }
                catch (Exception ex) { sheet.Fail(ex); }
            }, "outline"), Ui.Button("Reading settings", async (_, _) =>
            {
                try { await ReadingSettingsAsync(sheet, look); }
                catch (Exception ex) { sheet.Fail(ex); }
            }, "outline")));
            if (_gateway == null) form.Add(Ui.Button("Quick reactions", async (_, _) =>
            {
                try { await QuickReactionsAsync(sheet); }
                catch (Exception ex) { sheet.Fail(ex); }
            }, "outline"));
            form.Add(Ui.Field("Tool access", access, "Ask requires permission for changes and shell commands. ReadOnly allows project reads. Chat sends no tools."));
            form.Add(project);
            form.Add(enter);
            form.Add(tray);
            form.Add(Ui.Label("Use the tray menu on supported desktops. Minimize keeps Hermes running. Closing the window still quits.", "muted"));
            form.Add(review);
            form.Add(Ui.Label("Automatic reviews ask permission before an extra model call and again before saving a memory or skill. You can also use /learn.", "muted"));
            form.Add(summaries);
            form.Add(Ui.Label("When the agent requests a summary, review the excerpts before sharing them with your model. The extra call can incur charges. Direct recall stays local.", "muted"));
            form.Add(catchUp);
            form.Add(Ui.Button("Edit agent identity", (_, _) => Run(() => IdentityAsync(sheet)), "outline"));
            form.Add(container);
            var dockerFields = new StackPanel { IsVisible = container.IsChecked == true, Spacing = 8 };
            dockerFields.Children.Add(Ui.Field("Docker image", image, "Use a trusted, preinstalled image. Commands require approval and can read the entire project mount. File tools still run locally."));
            dockerFields.Children.Add(Ui.Field("Docker CLI", cli));
            dockerFields.Children.Add(network);
            dockerFields.Children.Add(writable);
            container.IsCheckedChanged += (_, _) => dockerFields.IsVisible = container.IsChecked == true;
            form.Add(dockerFields);
            form.Add(ssh.Form);
            form.Add(code.Form);
            form.Add(Ui.Field("Agent instructions", instructions, "Existing conversations keep their original system prompt."));
            form.Add(Ui.Label(_host.Profile.Home, "muted"));
            sheet.Save = () =>
            {
                var next = Values();
                ApplyPreferences(original, next, Temporary());
                return Task.CompletedTask;
            };
            if (await sheet.OpenAsync(this, voice ? tabs : model, _lifetime.Token)) return true;
        }
        finally
        {
            _settingsOpen = false;
            ApplyLook(_host.Settings);
        }
        if (openLocal && !_closing) await ManageLocalModelAsync();
        if (openCodex && !_closing) await ManageCodexAsync();
        return false;
    }

    private void ApplyPreferences(Preferences original, Preferences next, string? temporaryKey)
    {
        bool permissionsChanged = next.Access != original.Access || next.Docker != original.Docker || next.Ssh != original.Ssh ||
            next.DisabledToolsets != original.DisabledToolsets || next.Images != original.Images || next.Code != original.Code ||
            next.RecallSummaries != original.RecallSummaries || next.ToolSearch != original.ToolSearch ||
            next.Fallbacks != original.Fallbacks;
        if (permissionsChanged && _open.Values.Any(c => c.Busy && !c.Remote))
            throw new InvalidOperationException("Wait for active turns to finish before changing permissions.");
        _host.Configure(next, temporaryKey);
        if (permissionsChanged) HideInspector();
        foreach (var chat in _open.Values)
            if (chat is { Id: { } sessionId, Remote: false, ApiManaged: false } && _host.Store.Get(sessionId) != null)
                chat.NeedsProviderReview = !chat.RunsLocalModel && _host.ReviewProvider(sessionId).NeedsConfirmation;
        if (!_current.RunsLocalModel && !_current.Remote && !_current.ApiManaged && !_current.Busy && !_current.WorkingElsewhere && !_current.Removed && !_current.NeedsProviderReview &&
            (next.Model != original.Model || next.BaseUrl != original.BaseUrl || string.IsNullOrWhiteSpace(_current.Model)))
        {
            if (_current.Id is { } id && !_current.Archived && !string.IsNullOrWhiteSpace(next.Model))
                _host.ChooseChatModel(_host.ReviewProvider(id), next.Model);
            if (_current.Id == null || !string.IsNullOrWhiteSpace(next.Model)) _current.Model = next.Model;
        }
        if (_fresh is { Remote: false }) _fresh.Model = next.Model;
        ApplyLook(next);
        ApplyTrayPreference();
        RefreshHeader();
    }

    private static async Task<string?> PickAsync(Window owner, string title, IReadOnlyList<string> values, string? search = null)
    {
        var picker = new Sheet(title, "Select", 540, 540);
        var filter = Ui.Input(search, "Filter");
        var list = new ListBox { ItemsSource = values, SelectedIndex = 0, Height = Math.Min(300, owner.Bounds.Height * .42) };
        void Refresh()
        {
            list.ItemsSource = values.Where(v => v.Contains(filter.Text ?? "", StringComparison.OrdinalIgnoreCase)).ToArray();
            list.SelectedIndex = 0;
            picker.Accept.IsEnabled = list.SelectedItem != null;
        }
        filter.TextChanged += (_, _) => Refresh();
        if (search != null) Refresh();
        list.DoubleTapped += (_, _) => { if (list.SelectedItem != null) picker.Close(true); };
        filter.KeyDown += (_, e) => { if (e.Key == Key.Enter && list.SelectedItem != null) picker.Close(true); };
        picker.Form.Children.Add(filter);
        picker.Form.Children.Add(list);
        return await picker.OpenAsync(owner, filter) ? list.SelectedItem as string : null;
    }

    internal async Task ChooseModelAsync()
    {
        if (_current.Codex != null) { await ManageCodexAsync(); return; }
        if (_current.RunsLocalModel) { await ManageLocalModelAsync(); return; }
        if (_current.ApiManaged) throw new InvalidOperationException("Start a private branch before changing models.");
        if (_current.IsGroup) return;
        if (_current.Remote)
        {
            var model = await PromptAsync("Gateway model", "Model ID", _current.Model);
            if (model != null) await GatewayCommandAsync("/model " + model);
            return;
        }
        if (string.IsNullOrWhiteSpace(_host.Settings.Model))
        {
            await SetUpModelAsync();
            return;
        }
        var chat = _current;
        var choice = chat.Id == null ? null : _host.ReviewProvider(chat.Id);
        bool confirm = choice?.NeedsConfirmation == true;
        var sheet = confirm ? new Sheet("Review provider", "Switch provider", 620, 490) :
            new Sheet("Choose model", "Use model", 580, 450);
        var name = Ui.Input(choice?.SuggestedModel ?? chat.Model, "Model ID");
        var defaults = new CheckBox { Content = "Set as the default for new chats" };
        var noModel = Ui.Label("The model applies to this conversation on the configured provider.", "muted");
        Func<CancellationToken, Task>? discover = null;
        var fetch = Ui.Button("Load models", async (s, _) =>
        {
            var button = (Button)s!;
            button.IsEnabled = false;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                if (discover != null && defaults.IsChecked != true)
                {
                    await discover(timeout.Token);
                    return;
                }
                var ids = await _host.ModelsAsync(_host.Settings, token: timeout.Token);
                if (!sheet.IsVisible) return;
                if (ids.Count == 0) throw new InvalidOperationException("The provider returned no models.");
                if (await PickAsync(sheet, "Choose model", ids) is { } id) name.Text = id;
            }
            catch (Exception ex) { sheet.Fail(ex); }
            finally { button.IsEnabled = true; }
        });
        if (confirm)
        {
            sheet.Form.Children.Add(Ui.Label("Previous provider", "section"));
            sheet.Form.Children.Add(Ui.Label((choice!.PreviousOrigin ?? "Unknown") + "  ·  " + (choice.PreviousModel ?? "No model")));
            sheet.Form.Children.Add(Ui.Label("New provider", "section"));
            sheet.Form.Children.Add(Ui.Label(choice.Endpoint + "  ·  " + choice.Protocol));
            if (choice.KeyVariable.Length > 0) sheet.Form.Children.Add(Ui.Label("Key variable  ·  " + choice.KeyVariable, "muted"));
            sheet.Form.Children.Add(Ui.Label("Sending a message will share this chat’s context, including attachments and tool results, with the new provider. Switching here does not send anything.", "muted"));
        }
        else sheet.Form.Children.Add(Ui.Label(_host.Settings.BaseUrl, "muted"));
        FavoritePick? favorite = null;
        var favorites = FavoriteButton(sheet, chat, name, true, pick =>
        {
            favorite = pick;
            sheet.Close(false);
        }, out discover);
        if (favorites != null)
            defaults.IsCheckedChanged += (_, _) => favorites.IsEnabled = defaults.IsChecked != true;
        sheet.Form.Children.Add(Ui.Field("Model ID", Ui.Columns(name, favorites == null ? fetch : Ui.Row(favorites, fetch), "*,Auto")));
        if (!confirm) sheet.Form.Children.Add(noModel);
        sheet.Form.Children.Add(defaults);
        bool configure = false;
        bool codex = false;
        if (!confirm)
            sheet.Form.Children.Add(Ui.Button(CodexAction, (_, _) => { codex = true; sheet.Close(false); }, "outline"));
        sheet.Actions.Children.Insert(0, Ui.Button("Provider settings", (_, _) => { configure = true; sheet.Close(false); }, "flat"));
        sheet.Save = () =>
        {
            if (chat.Busy) throw new InvalidOperationException("Stop the current turn before switching models.");
            var selected = name.Text?.Trim();
            if (string.IsNullOrWhiteSpace(selected)) throw new ArgumentException("Enter a model ID.");
            if (choice != null) _host.ChooseChatModel(choice, selected, confirm);
            chat.Model = selected;
            chat.NeedsProviderReview = false;
            if (defaults.IsChecked == true)
            {
                _host.Configure(_host.Settings with { Model = selected });
                if (_fresh != null) _fresh.Model = selected;
            }
            return Task.CompletedTask;
        };
        await sheet.OpenAsync(this, name, _lifetime.Token);
        if (favorite != null) await SessionModelAsync(chat, favorite: favorite);
        else if (configure) await SettingsAsync();
        else if (codex) await ManageCodexAsync();
    }

    internal void PermissionsMenu(Control target) => Ui.Menu(target,
    [
        ("Ask before changes", () => SetMode(AccessMode.Ask)),
        ("Read only", () => SetMode(AccessMode.ReadOnly)),
        ("Chat only", () => SetMode(AccessMode.Chat))
    ]);

    private void SetMode(AccessMode mode) => Run(() =>
    {
        if (_open.Values.Any(c => c.Busy)) throw new InvalidOperationException("Finish active turns before changing permissions.");
        _host.Configure(_host.Settings with { Access = mode });
        HideInspector();
        RefreshHeader();
        return Task.CompletedTask;
    });

    private async Task<string?> PromptAsync(string title, string name, string? value = null, bool multiline = false)
    {
        var sheet = new Sheet(title, "Confirm", 520, multiline ? 410 : 264);
        var input = Ui.Input(value, name, multiline ? 6 : 1);
        sheet.Form.Children.Add(Ui.Field(name, input));
        sheet.Save = () =>
        {
            if (string.IsNullOrWhiteSpace(input.Text)) throw new ArgumentException($"Enter {name.ToLowerInvariant()}.");
            return Task.CompletedTask;
        };
        if (!multiline) sheet.Accept.IsDefault = true;
        return await sheet.OpenAsync(this, input, _lifetime.Token) ? input.Text?.Trim() : null;
    }

    private Task<bool> ConfirmAsync(string title, string detail, string yes)
    {
        var sheet = new Sheet(title, yes, 510, 280);
        sheet.Form.Children.Add(Ui.Label(detail));
        return sheet.OpenAsync(this, sheet.Cancel, _lifetime.Token);
    }

    private async Task<T> OnDispatcherAsync<T>(Func<Task<T>> action, CancellationToken token)
    {
        await _questions.WaitAsync(token).ConfigureAwait(false);
        try { return await Dispatcher.UIThread.InvokeAsync(action); }
        finally { _questions.Release(); }
    }

    private Task<bool> ApproveAsync(ChatViewModel chat, ApprovalRequest request, CancellationToken token, RequestOwner? owner = null)
    {
        bool project = request.ToolName is "inspect_project" or "save_instructions" or "save_plan";
        bool strict = project || Toolsets.Group(request.ToolName) == Toolset.Desktop;
        return RequestAsync(owner, "approval", strict, ct =>
        {
            if ((strict || chat.HasBrowser) && (chat != _current || _closing || _settingsOpen))
                return Task.FromResult(false);
            var sheet = request.ToolName switch
            {
                "save_plan" => new Sheet("Review project plan", "Save plan", 760, 640),
                "inspect_project" => new Sheet("Review project access", "Inspect project", 760, 600),
                "save_instructions" => new Sheet("Review project guidance", "Save AGENTS.md", 780, 680),
                _ => new Sheet("Approval needed", "Allow once", 690, 510)
            };
            sheet.Cancel.Content = request.ToolName is "save_plan" or "save_instructions" ? "Preview only" : "Deny";
            sheet.Form.Children.Add(Ui.Label(chat.Title + "  /  " + request.ToolName, "section"));
            if (chat.Workspace != null) sheet.Form.Children.Add(Ui.Label(chat.Workspace, "muted"));
            sheet.Form.Children.Add(Ui.Label(request.Description));
            sheet.Form.Children.Add(new SelectableTextBlock
            {
                FontFamily = Ui.Font("MonoFont"), Text = request.Details, TextWrapping = TextWrapping.Wrap, FontSize = 13
            });
            return sheet.OpenAsync(this, sheet.Cancel, ct);
        }, token, false);
    }

    private Task<string?> AskAsync(ChatViewModel chat, Question question, CancellationToken token, RequestOwner? owner = null) =>
        RequestAsync<string?>(owner, "question", false, async ct =>
        {
            var sheet = new Sheet("Hermes asks", "Submit", 560, 480);
            sheet.Cancel.Content = "Skip";
            sheet.Form.Children.Add(Ui.Label(chat.Title, "muted"));
            sheet.Form.Children.Add(Ui.Label(question.Text));
            var choices = question.Choices.Select(choice => new CheckBox { Content = Ui.Label(choice) }).ToArray();
            foreach (var choice in choices)
            {
                if (!question.Multiple)
                    choice.IsCheckedChanged += (_, _) =>
                    {
                        if (choice.IsChecked == true)
                            foreach (var other in choices.Where(c => c != choice)) other.IsChecked = false;
                    };
                sheet.Form.Children.Add(choice);
            }
            var input = Ui.Input(null, "Your answer", 3);
            sheet.Form.Children.Add(input);
            if (!await sheet.OpenAsync(this, input, ct)) return null;
            var answers = question.Choices.Where((_, i) => choices[i].IsChecked == true).ToList();
            if (!string.IsNullOrWhiteSpace(input.Text)) answers.Add(input.Text.Trim());
            return answers.Count == 0 ? null : string.Join("\n", answers);
        }, token, null);
}
