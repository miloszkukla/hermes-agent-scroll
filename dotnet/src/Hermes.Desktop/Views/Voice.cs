using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Hermes.Application;
using Hermes.Desktop.ViewModels;
using Hermes.Speech;

namespace Hermes.Desktop.Views;

internal sealed class SpeechEditor
{
    private readonly Func<SpeechOptions?> _transcription;
    private readonly Func<SpeechOptions?> _speech;
    public StackPanel Form { get; } = new() { Spacing = 16, Margin = new(0, 10, 0, 0) };
    public SpeechOptions? Synthesis => _speech();
    public SpeechOptions? Transcription => _transcription();

    public SpeechEditor(Preferences preferences)
    {
        Form.Children.Add(Ui.Label(
            "Transcribe a voice note into an editable draft or listen to a spoken reply. Hermes asks before sending audio or text to each service.", "muted"));
        _transcription = AddRoute(preferences.Transcription, false);
        Form.Children.Add(new Separator());
        _speech = AddRoute(preferences.Speech, true);
    }

    private Func<SpeechOptions?> AddRoute(SpeechOptions? original, bool synthesis)
    {
        var enabled = new CheckBox { Content = synthesis ? "Text to speech" : "Voice-note transcription", IsChecked = original != null };
        var route = original ?? new SpeechOptions("", "");
        var provider = new ComboBox { ItemsSource = Enum.GetValues<SpeechProvider>(), SelectedItem = route.Provider };
        var model = Ui.Input(route.Model, "Speech model");
        var endpoint = Ui.Input(route.BaseUrl, "API root including version");
        var variable = Ui.Input(route.KeyVariable, "Credential variable name");
        var language = Ui.Input(route.Language, "Optional language code");
        var voice = Ui.Input(route.Voice, "Voice ID");
        var hints = Ui.Input(synthesis ? route.Instructions : route.Prompt, synthesis ? "Optional speaking instructions" : "Optional transcription prompt", 2);
        var format = new ComboBox { ItemsSource = new[] { "mp3", "wav", "opus", "flac", "aac" }, SelectedItem = route.Format == "ogg" ? "opus" : route.Format };
        var speed = new NumericUpDown { Minimum = .25m, Maximum = 4, Increment = .05m, Value = (decimal)route.Speed };
        var panel = new StackPanel { Spacing = 10, IsVisible = enabled.IsChecked == true };
        panel.Children.Add(Ui.Columns(Ui.Field("Protocol", provider), Ui.Field("Model", model)));
        panel.Children.Add(Ui.Field("Service URL", endpoint, "Use HTTPS or a loopback service. Provider credentials are configured separately from chat."));
        panel.Children.Add(Ui.Columns(Ui.Field("Key variable", variable), Ui.Field("Language", language)));
        if (synthesis)
            panel.Children.Add(Ui.Columns(Ui.Field("Voice", voice), Ui.Columns(Ui.Field("Format", format), Ui.Field("Speed", speed))));
        panel.Children.Add(Ui.Field(synthesis ? "Instructions" : "Prompt", hints, "These hints are stored in the profile and may be sent to this service."));
        enabled.IsCheckedChanged += (_, _) => panel.IsVisible = enabled.IsChecked == true;
        endpoint.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty) return;
            variable.Text = "";
            hints.Text = "";
            voice.Text = "";
        };
        Form.Children.Add(enabled);
        Form.Children.Add(panel);
        return () => enabled.IsChecked != true ? null : route with
        {
            Provider = (SpeechProvider)provider.SelectedItem!, Model = model.Text?.Trim() ?? "",
            BaseUrl = endpoint.Text?.Trim().TrimEnd('/') ?? "", KeyVariable = variable.Text?.Trim(),
            Voice = voice.Text?.Trim(), Language = language.Text?.Trim(), Speed = (double)(speed.Value ?? 1m),
            Instructions = synthesis ? hints.Text?.Trim() : null, Prompt = synthesis ? null : hints.Text?.Trim(),
            Format = format.SelectedItem as string ?? "mp3"
        };
    }
}

public sealed partial class MainWindow
{
    internal async Task TranscribeAsync()
    {
        RequireComposer();
        if (_host.Settings.Transcription == null && !await SettingsAsync(voice: true)) return;
        if (_host.Settings.Transcription is not { } config) return;
        var chat = _current;
        var files = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = "Choose a voice note", AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Voice note")
            {
                Patterns = SpeechClient.SupportedExtensions.Select(extension => "*" + extension).ToArray()
            }]
        });
        if (files.FirstOrDefault() is not { } file) return;
        if (!await ConfirmAsync("Transcribe voice note",
            $"Send “{file.Name}” to {config.BaseUrl} for transcription with {config.Model}? Provider charges may apply.", "Transcribe")) return;
        await using var input = await file.OpenReadAsync();
        await TranscribeIntoAsync(chat, config, file.Name, input);
    }

    private async Task TranscribeIntoAsync(ChatViewModel chat, SpeechOptions config, string name, Stream input)
    {
        using var speech = CreateSpeechClient();
        var transcript = await RunSpeechAsync("Transcribing voice note", config, token =>
            speech.TranscribeAsync(config, name, input, token));
        if (string.IsNullOrWhiteSpace(transcript)) return;
        chat.Draft = string.IsNullOrWhiteSpace(chat.Draft) ? transcript : chat.Draft + "\n" + transcript;
        if (chat == _current)
        {
            Chat.Composer.Focus();
            Chat.Composer.CaretIndex = chat.Draft.Length;
        }
    }

    internal async Task SpeakAsync(string text)
    {
        if (_host.Settings.Speech == null && !await SettingsAsync(voice: true)) return;
        if (_host.Settings.Speech is not { } config) return;
        var sheet = new Sheet("Spoken response", "Generate audio", 640, 570);
        var editor = Ui.Input(text, "Text for the voice service", 10);
        sheet.Form.Children.Add(Ui.Label(
            $"Send this text and your voice settings to {config.BaseUrl}. Provider charges may apply. Limit {config.MaxTextLength:N0} characters.", "muted"));
        sheet.Form.Children.Add(editor);
        sheet.Save = () =>
        {
            if (string.IsNullOrWhiteSpace(editor.Text) || editor.Text.Length > config.MaxTextLength)
                throw new ArgumentException("Enter a shorter passage within the character limit.");
            return Task.CompletedTask;
        };
        if (!await sheet.OpenAsync(this, editor, _lifetime.Token)) return;
        using var client = CreateSpeechClient();
        var input = editor.Text!;
        var audio = await RunSpeechAsync("Generating speech", config, token => client.SynthesizeAsync(config, input, token));
        try
        {
            if (await ReviewAudioAsync(audio, "Spoken response", "Listen to the result or save the audio file.", "Save audio"))
                await SaveSpeechAsync(audio);
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(audio.Data); }
    }

    private async Task SaveSpeechAsync(SpeechAudio audio)
    {
        var target = await StorageProvider.SaveFilePickerAsync(new()
        {
            Title = "Save spoken response", SuggestedFileName = $"hermes-{DateTime.Now:yyyyMMdd-HHmmss}{audio.Extension}"
        });
        if (target == null) return;
        await using var output = await target.OpenWriteAsync();
        if (output.CanSeek) output.SetLength(0);
        await output.WriteAsync(audio.Data, _lifetime.Token);
        Status.Text = "Saved " + target.Name;
    }

    private async Task<T> RunSpeechAsync<T>(string title, SpeechOptions route, Func<CancellationToken, Task<T>> action)
    {
        _host.Pause.EnsureRunning();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var progress = new Sheet(title, null, 520, 265);
        progress.Form.Children.Add(Ui.Label(route.BaseUrl, "muted"));
        progress.Form.Children.Add(new ProgressBar { IsIndeterminate = true });
        progress.Cancel.Content = "Cancel";
        progress.Closed += (_, _) => stop.Cancel();
        var open = progress.OpenAsync(this, progress.Cancel, stop.Token);
        try
        {
            var result = await action(stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            if (progress.IsVisible) progress.Close();
            await open;
        }
    }
}
