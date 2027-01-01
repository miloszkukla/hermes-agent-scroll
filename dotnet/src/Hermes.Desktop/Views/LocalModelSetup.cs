using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Hermes.Application;
using Hermes.Core;
using Hermes.LocalModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private LocalModelSession? _ownedModel;
    private bool _openingModel;
    private string LocalModelAction => _ownedModel == null ? "Open a GGUF file…" : "Return to local model";

    private void RequireStoppedModel()
    {
        if (_ownedCodex != null || _openingCodex)
            throw new InvalidOperationException("End the Codex chat before switching connections or agents. Use /codex to return.");
        if (_ownedModel != null || _openingModel)
            throw new InvalidOperationException("Stop the local model before switching connections or agents. Use /local to return to its chat.");
    }

    private void ReturnToModel(object? sender, RoutedEventArgs e) => Run(ManageLocalModelAsync);

    internal async Task ManageLocalModelAsync()
    {
        if (_openingModel || _closing) return;
        if (_gateway != null) throw new InvalidOperationException("Return to this device before opening a local model.");
        if (_ownedModel is { } running)
        {
            if (_host.Store.Get(running.SessionId) == null)
                await ReleaseLocalModelAsync(running, false);
            else if (_current.LocalModel == running)
                await StopModelAsync(running);
            else
                await OpenAsync(running.SessionId);
            return;
        }

        _openingModel = true;
        try
        {
            var host = _host;
            var model = await SelectLocalModelAsync(host);
            if (model == null) return;
            if (_closing || _host != host || _gateway != null)
            {
                await model.DisposeAsync();
                return;
            }
            _ownedModel = model;
            try
            {
                await OpenAsync(model.SessionId);
                if (!_closing && _ownedModel == model)
                {
                    RefreshHeader();
                    Run(() => WatchLocalModelAsync(model, _lifetime.Token));
                }
            }
            catch
            {
                await ReleaseLocalModelAsync(model, false);
                throw;
            }
        }
        finally { _openingModel = false; }
    }

    private async Task WatchLocalModelAsync(LocalModelSession model, CancellationToken token)
    {
        try { await model.Completion.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        finally
        {
            if (!token.IsCancellationRequested && model == _ownedModel)
                await ReleaseLocalModelAsync(model, true);
        }
    }

    internal async Task StopModelAsync(LocalModelSession model)
    {
        if (_ownedModel != model) return;
        if (!await ConfirmAsync("Stop local model?", "This ends any active reply and releases the model. Your transcript and draft stay on this device. Choose a provider before sending this history again.", "Stop model"))
            return;
        await ReleaseLocalModelAsync(model, false);
    }

    private async Task ReleaseLocalModelAsync(LocalModelSession model, bool unexpected)
    {
        if (model != _ownedModel) return;
        _ownedModel = null;
        if (_open.TryGetValue(model.SessionId, out var chat))
        {
            chat.Turn?.Cancel();
            chat.LocalModel = null;
            chat.NeedsProviderReview = true;
            if (unexpected) chat.Warning = "The local server stopped. Your transcript is saved. No other provider was used.";
        }
        if (!_closing) RefreshHeader();
        await model.DisposeAsync();
    }

    private async Task<LocalModelSession?> SelectLocalModelAsync(AgentHost host)
    {
        bool supported = LocalServerSupport.IsSupported;
        var sheet = new Sheet("Open a local model", supported ? "Review launch" : null, 760, 696);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var ct = lifetime.Token;
        var model = Ui.Input(null, "Absolute path to a GGUF file");
        var executable = Ui.Input(null, "Absolute path to llama-server");
        var context = Ui.Input(null, "Automatic");
        var output = Ui.Input("1024", "Output token limit");
        var report = new StackPanel { Spacing = 6, IsVisible = false };
        var fields = new StackPanel { Spacing = 14 };
        var progress = new ProgressBar { Height = 3, IsIndeterminate = true, IsVisible = false };
        var status = Ui.Label("", "muted");
        Task? work = null;
        bool inspected = false;
        LocalModelSession? launched = null;
        sheet.Accept.IsEnabled = false;
        sheet.Form.Children.Add(Ui.Label("Inspect a GGUF file on this device. Inspection reads the model header and estimates CPU memory use without running a program.", "muted"));
        sheet.Form.Children.Add(fields);
        fields.Children.Add(FileRow("Model file", model, true));
        fields.Children.Add(Ui.Columns(Ui.Field("Context window", context), Ui.Field("Maximum reply", output)));
        var actions = new WrapPanel();
        fields.Children.Add(actions);
        var copy = ModelButton("Copy to profile…", CopyAsync);
        copy.IsEnabled = false;
        actions.Children.Add(ModelButton("Inspect file", InspectAsync));
        actions.Children.Add(copy);
        actions.Children.Add(ModelButton("Assemble parts…", AssembleAsync));
        actions.Children.Add(ModelButton("Model library…", LibraryAsync));
        Button ModelButton(string name, Func<Task> run)
        {
            var button = Ui.Button(name, async (_, _) =>
            {
                if (work is { IsCompleted: false } || !sheet.IsVisible) return;
                work = run();
                try { await work; }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception ex) { if (sheet.IsVisible) sheet.Fail(ex); }
            }, "outline");
            button.Margin = new(0, 0, 8, 4);
            return button;
        }
        fields.Children.Add(report);
        if (supported)
        {
            fields.Children.Add(FileRow("Server executable", executable, false));
            fields.Children.Add(Ui.Label("Choose a trusted llama-server binary. Launching starts a separate text chat. Your default provider and other chats stay unchanged.", "muted"));
        }
        else
        {
            fields.Children.Add(Ui.Label(LocalServerSupport.Detail +
                " You can connect to a running local server in model settings.", "muted"));
            output.IsEnabled = false;
        }
        sheet.Form.Children.Add(progress);
        sheet.Form.Children.Add(status);
        model.TextChanging += Invalidate;
        context.TextChanging += Invalidate;
        sheet.Save = async () =>
        {
            if (!supported || !inspected || work is { IsCompleted: false })
                throw new InvalidOperationException("Inspect the selected model first.");
            work = LaunchAsync();
            await work;
        };
        bool accepted = false;
        try
        {
            accepted = await sheet.OpenAsync(this, model, ct);
            if (accepted) return launched;
            return null;
        }
        finally
        {
            await lifetime.CancelAsync();
            if (work != null)
            {
                try { await work; }
                catch (Exception) when (!accepted) { /* Submit or Inspect already displayed the error. */ }
            }
            if (!accepted && launched != null) await launched.DisposeAsync();
        }

        Control FileRow(string title, TextBox input, bool weights)
        {
            var browse = Ui.Button("Browse…", async (_, _) =>
            {
                try
                {
                    var choices = await sheet.StorageProvider.OpenFilePickerAsync(new()
                    {
                        Title = weights ? "Select a GGUF model" : "Select llama-server",
                        FileTypeFilter = weights ? [new("GGUF model") { Patterns = ["*.gguf", "*.GGUF"] }] : null
                    });
                    if (choices.FirstOrDefault()?.TryGetLocalPath() is { } path && !ct.IsCancellationRequested)
                        input.Text = path;
                }
                catch (Exception ex) { if (sheet.IsVisible) sheet.Fail(ex); }
            }, "outline");
            return Ui.Field(title, Ui.Columns(input, browse, "*,Auto"));
        }

        void Invalidate(object? sender, EventArgs e)
        {
            inspected = sheet.Accept.IsEnabled = report.IsVisible = false;
            copy.IsEnabled = !string.IsNullOrWhiteSpace(model.Text);
            if (!progress.IsVisible) status.Text = "";
            sheet.Error.IsVisible = false;
        }

        static int? Tokens(TextBox input)
        {
            if (string.IsNullOrWhiteSpace(input.Text)) return null;
            if (int.TryParse(input.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int tokens) && tokens > 0)
                return tokens;
            throw new InvalidOperationException("Token limits must be positive whole numbers.");
        }

        void SetBusy(string message)
        {
            sheet.Error.IsVisible = false;
            status.Text = message;
            progress.IsVisible = true;
            fields.IsEnabled = sheet.Accept.IsEnabled = false;
        }

        void Ready()
        {
            progress.IsVisible = false;
            status.Text = "";
            fields.IsEnabled = true;
            sheet.Accept.IsEnabled = supported && inspected;
        }

        async Task InspectAsync()
        {
            SetBusy("Reading the model header…");
            inspected = report.IsVisible = false;
            try
            {
                var info = await LocalModelInspector.InspectAsync(model.Text ?? "", Tokens(context), ct);
                ct.ThrowIfCancellationRequested();
                report.Children.Clear();
                var caption = info.Fit.State switch
                {
                    LocalFitState.LikelyFits => "Likely to fit",
                    LocalFitState.UnsupportedContext => "Context exceeds model limit",
                    LocalFitState.TooLarge => "Exceeds memory budget",
                    _ => "Memory estimate uncertain"
                };
                report.Children.Add(Ui.Label(caption + "  ·  " + info.Model, "section"));
                string Size(long? bytes) => LocalModelInspector.Size(bytes);
                string limit = info.Header.ContextLength?.ToString("N0") ?? "Unknown";
                report.Children.Add(Ui.Label($"File  {Size(info.Header.FileBytes)}     /     Context  {info.ContextLength:N0}     /     Model limit  {limit}"));
                report.Children.Add(Ui.Label($"RAM estimate  {Size(info.Fit.RequiredBytes)}     /     Budget  {Size(info.Fit.BudgetBytes)}"));
                report.Children.Add(Ui.Label(info.Fit.Detail, "muted"));
                report.IsVisible = true;
                LocalModelInspector.ValidateLaunch(info);
                inspected = true;
            }
            finally { Ready(); }
        }

        bool Current() => sheet.IsVisible && _host == host && _gateway == null &&
            !_closing && !_checkingClose && !ct.IsCancellationRequested;

        void SelectCopy(StagedModel item)
        {
            inspected = sheet.Accept.IsEnabled = report.IsVisible = false;
            model.Text = item.ModelPath;
            status.Text = $"Selected {item.Model} from this profile. Inspect the file before launch.";
        }

        async Task LibraryAsync()
        {
            SetBusy("Checking profile copies and available memory…");
            StagedModel? selected = null;
            try { selected = await ChooseStagedModelAsync(sheet, host, ct); }
            finally { Ready(); }
            if (selected != null && Current()) SelectCopy(selected);
        }

        async Task AssembleAsync()
        {
            string? path = model.Text;
            SetBusy("Preparing split model assembly…");
            StagedModel? staged;
            try { staged = await AssemblePartsAsync(sheet, host, path, () => Current() && model.Text == path, ct); }
            finally { Ready(); }
            if (!Current()) return;
            if (staged == null) status.Text = "Selection unchanged. Completed copies appear in Model library.";
            else if (model.Text == path) SelectCopy(staged);
            else status.Text = "The copy is in your model library. Your new selection is unchanged.";
        }

        async Task CopyAsync()
        {
            string path = model.Text ?? "";
            SetBusy("Checking the complete source file and available disk space…");
            StagedModel? staged = null;
            try
            {
                if (!Current()) return;
                staged = await host.StageModelAsync(path, (request, token) => OnDispatcherAsync(async () =>
                {
                    if (!Current() || token.IsCancellationRequested || model.Text != path) return false;
                    var review = new Sheet("Copy model to profile", "Copy file", 740, 610);
                    review.Cancel.Content = "Deny";
                    review.Form.Children.Add(Ui.Label(host.Profile.Name, "section"));
                    review.Form.Children.Add(Ui.Label(request.Description));
                    review.Form.Children.Add(new SelectableTextBlock
                    {
                        FontFamily = Ui.Font("MonoFont"), Text = request.Details, TextWrapping = TextWrapping.Wrap, FontSize = 13
                    });
                    if (!await review.OpenAsync(sheet, review.Cancel, token) || !Current() || model.Text != path) return false;
                    status.Text = "Copying and verifying the model. Close this window to cancel.";
                    return true;
                }, token), ct);
            }
            finally { Ready(); }
            if (!Current()) return;
            if (staged == null) status.Text = "Copy declined. Your selection is unchanged.";
            else if (model.Text == path) SelectCopy(staged);
            else status.Text = "The copy is in your model library. Your new selection is unchanged.";
        }

        async Task LaunchAsync()
        {
            if (string.IsNullOrWhiteSpace(executable.Text))
                throw new InvalidOperationException("Choose the llama-server executable before reviewing launch.");
            SetBusy("Checking the model and executable…");
            try
            {
                launched = await host.StartLocalModelAsync(model.Text ?? "", executable.Text, Review, Tokens(context), Tokens(output), ct);
                if (launched == null) throw new InvalidOperationException("Launch declined. No process was started.");
            }
            finally { Ready(); }
        }

        Task<bool> Review(ApprovalRequest request, CancellationToken token) => OnDispatcherAsync(async () =>
        {
            if (!sheet.IsVisible || token.IsCancellationRequested) return false;
            var approval = new Sheet("Run this local model?", "Launch once", 715, 660);
            approval.Cancel.Content = "Deny";
            approval.Form.Children.Add(Ui.Label(request.Description, "section"));
            approval.Form.Children.Add(new SelectableTextBlock
            {
                FontFamily = Ui.Font("MonoFont"), Text = request.Details, TextWrapping = TextWrapping.Wrap, FontSize = 13
            });
            if (!await approval.OpenAsync(sheet, approval.Cancel, token)) return false;
            status.Text = "Loading the model and verifying a test reply…";
            return true;
        }, token);
    }
}
