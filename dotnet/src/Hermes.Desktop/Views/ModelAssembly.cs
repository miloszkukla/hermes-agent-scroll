using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Hermes.Application;
using Hermes.Core;
using Hermes.LocalModels;
using static Hermes.LocalModels.LocalModelInspector;

namespace Hermes.Desktop.Views;

// Keep one pending sample. Large local reads must not queue a dispatcher
// callback for every block or make the Cancel button unresponsive.
internal sealed class ModelFileProgress : IProgress<ModelStageProgress>, IDisposable
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(125) };
    private readonly TextBlock _caption = Ui.Label("", "muted");
    private readonly ProgressBar _bar = new() { Height = 4, Maximum = 100 };
    private ModelStageProgress? _latest;

    internal StackPanel View { get; }

    internal ModelFileProgress()
    {
        View = new StackPanel { IsVisible = false, Spacing = 8, Children = { _caption, _bar } };
        _timer.Tick += (_, _) => Refresh();
    }

    internal void Start(string caption)
    {
        _caption.Text = caption;
        _bar.IsIndeterminate = View.IsVisible = true;
        AutomationProperties.SetName(_bar, caption);
        _timer.Start();
    }

    public void Report(ModelStageProgress value) => Interlocked.Exchange(ref _latest, value);

    internal void Refresh()
    {
        if (Interlocked.Exchange(ref _latest, null) is not { } sample) return;
        _bar.IsIndeterminate = sample.TotalBytes <= 0;
        AutomationProperties.SetName(_bar, sample.Phase);
        _caption.Text = sample.Phase;
        if (_bar.IsIndeterminate) return;
        long done = Math.Clamp(sample.CompletedBytes, 0, sample.TotalBytes);
        _bar.Value = done * 100d / sample.TotalBytes;
        _caption.Text += $"  ·  {Size(done)} of {Size(sample.TotalBytes)}  ·  {Math.Floor(_bar.Value)}%";
    }

    internal void Stop()
    {
        _timer.Stop();
        View.IsVisible = false;
        Interlocked.Exchange(ref _latest, null);
    }

    public void Dispose() => Stop();
}

public sealed partial class MainWindow
{
    private static SelectableTextBlock ModelDetails(string text) => new()
    {
        FontFamily = Ui.Font("MonoFont"), Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, LineHeight = 19
    };

    private async Task<StagedModel?> AssemblePartsAsync(Sheet owner, AgentHost host, string? selected,
        Func<bool> current, CancellationToken token)
    {
        if (!current()) return null;
        var picker = new Sheet("Assemble split model", "Review parts", 720, 467);
        var first = Ui.Input(selected?.Contains("-00001-of-", StringComparison.Ordinal) == true ? selected : null,
            "Absolute path to the first GGUF part");
        var browse = new Button { Content = "Browse…", Classes = { "outline" } };
        var source = Ui.Field("First part", Ui.Columns(first, browse, "*,Auto"));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = lifetime.Token;
        browse.Click += Browse;
        using var progress = new ModelFileProgress();
        picker.Form.Children.Add(Ui.Label(host.Profile.Name + "  ·  Local files", "section"));
        picker.Form.Children.Add(Ui.Label("Choose the first of 2–32 numbered GGUF files in the same folder. For example, choose model-00001-of-00003.gguf for a three-part model."));
        picker.Form.Children.Add(source);
        picker.Form.Children.Add(Ui.Label("Review reads the parts and calculates checksums. You decide whether to create one profile copy. Launch requires a separate review.", "muted"));
        picker.Form.Children.Add(progress.View);
        picker.Accept.IsEnabled = !string.IsNullOrWhiteSpace(first.Text);
        first.TextChanged += (_, _) =>
        {
            if (!source.IsEnabled) return;
            picker.Error.IsVisible = false;
            picker.Accept.IsEnabled = !string.IsNullOrWhiteSpace(first.Text);
        };
        Task? work = null;
        StagedModel? staged = null;
        picker.Save = () => work = RunAsync();
        try { return await picker.OpenAsync(owner, first, token, this) ? staged : null; }
        finally
        {
            await lifetime.CancelAsync();
            if (work != null)
            {
                try { await work; }
                catch (Exception) when (!picker.IsVisible) { /* Submit displayed errors while the picker was open. */ }
            }
        }

        async void Browse(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            try
            {
                var files = await picker.StorageProvider.OpenFilePickerAsync(new()
                {
                    Title = "Select the first GGUF part",
                    FileTypeFilter = [new("First GGUF part") { Patterns = ["*-00001-of-*.gguf"] }]
                });
                if (files.FirstOrDefault()?.TryGetLocalPath() is { } path && !ct.IsCancellationRequested && source.IsEnabled)
                    first.Text = path;
            }
            catch (Exception ex) { if (picker.IsVisible) picker.Fail(ex); }
        }

        async Task RunAsync()
        {
            string path = first.Text ?? "";
            bool Valid() => picker.IsVisible && first.Text == path && current() && !ct.IsCancellationRequested;
            if (!Valid()) return;
            picker.Error.IsVisible = false;
            source.IsEnabled = false;
            progress.Start("Reading GGUF parts…");
            try
            {
                var copy = await host.MergeModelAsync(path, Review, progress, ct);
                if (Valid()) staged = copy;
            }
            finally
            {
                progress.Stop();
                source.IsEnabled = true;
            }

            Task<bool> Review(ApprovalRequest request, CancellationToken cancellation) => OnDispatcherAsync(async () =>
            {
                if (!Valid() || request.ToolName != "merge_model" || cancellation.IsCancellationRequested) return false;
                var review = new Sheet("Review model assembly", "Assemble copy", 755, 720);
                review.Cancel.Content = "Deny";
                review.Form.Children.Add(Ui.Label(host.Profile.Name + "  ·  " + request.Description, "section"));
                review.Form.Children.Add(ModelDetails(request.Details));
                return await review.OpenAsync(picker, review.Cancel, cancellation, this) &&
                    Valid() && !cancellation.IsCancellationRequested;
            }, cancellation);
        }
    }

    private async Task VerifyProfileCopyAsync(Sheet owner, AgentHost host, StagedModel item, CancellationToken token)
    {
        var sheet = new Sheet("Verify profile copy", null, 690, 499);
        sheet.Cancel.Content = "Cancel";
        sheet.Form.Children.Add(Ui.Label(host.Profile.Name + "  ·  " + item.Model, "section"));
        sheet.Form.Children.Add(ModelDetails(host.RedactCredentials(item.ModelPath)));
        sheet.Form.Children.Add(Ui.Label("This checks the entire file against its saved SHA-256. It cannot verify the publisher or the safety of a model.", "muted"));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var progress = new ModelFileProgress();
        sheet.Form.Children.Add(progress.View);
        progress.Start("Checking the profile copy…");
        var opened = sheet.OpenAsync(owner, sheet.Cancel, token, this);
        var work = CheckAsync();
        try { await opened; }
        finally
        {
            await lifetime.CancelAsync();
            await work;
        }

        async Task CheckAsync()
        {
            try
            {
                var result = await host.VerifyStagedModelAsync(item.ModelPath, progress, lifetime.Token);
                if (!sheet.IsVisible || host != _host || _closing || _gateway != null || lifetime.IsCancellationRequested) return;
                if (result.Copy != item)
                    throw new InvalidOperationException("The selected file changed. Reopen the model library.");
                sheet.Form.Children.Add(Ui.Label("Checksum matches  ·  " + Size(item.FileBytes), "section"));
                sheet.Form.Children.Add(ModelDetails("SHA-256\n" + result.Sha256));
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception ex) { if (sheet.IsVisible) sheet.Fail(ex); }
            finally
            {
                progress.Stop();
                sheet.Cancel.Content = "Close";
            }
        }
    }
}
