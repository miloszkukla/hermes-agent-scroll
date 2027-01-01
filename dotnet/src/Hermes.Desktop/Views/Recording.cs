using System.Security.Cryptography;
using Avalonia.Controls;
using Hermes.Audio;
using Hermes.Speech;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal IVoiceDevices AudioDevices { get; set; } = new VoiceDevices();
    internal Func<SpeechClient> CreateSpeechClient { get; set; } = () => new SpeechClient();

    internal async Task RecordVoiceAsync()
    {
        RequireComposer();
        if (_host.Settings.Transcription == null && !await SettingsAsync(voice: true)) return;
        if (_host.Settings.Transcription is not { } config) return;
        var chat = _current;
        if (!await ConfirmAsync("Record a voice note?",
            "Use the default microphone for up to three minutes. The note stays in memory until you review it and choose Transcribe.",
            "Start recording")) return;

        var bytes = await CaptureAsync();
        if (bytes == null) return;
        try
        {
            var audio = new SpeechAudio(bytes, "audio/wav", ".wav");
            string review = $"Send this voice note to {config.BaseUrl} for transcription with {config.Model}? " +
                "Your provider may charge for this request. The transcript will be added to your draft.";
            if (!await ReviewAudioAsync(audio, "Review voice note", review, "Transcribe")) return;
            using var input = new MemoryStream(bytes, false);
            await TranscribeIntoAsync(chat, config, "voice-note.wav", input);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private async Task<byte[]?> CaptureAsync()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var sheet = new Sheet("Recording voice note", "Finish", 480, 310);
        sheet.Cancel.Content = "Discard";
        var elapsed = Ui.Label("00:00  /  03:00", "section");
        var level = new ProgressBar { Minimum = 0, Maximum = 1, Height = 8 };
        sheet.Form.Children.Add(elapsed);
        sheet.Form.Children.Add(level);
        sheet.Form.Children.Add(Ui.Label("Microphone on. Choose Finish to listen and review before transcription.", "muted"));
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = sheet.OpenAsync(this, sheet.Cancel, stop.Token);
        try
        {
            var recording = AudioDevices.RecordAsync(finish.Task, (time, peak) =>
            {
                elapsed.Text = $"{(int)time.TotalMinutes:00}:{time.Seconds:00}  /  03:00";
                level.Value = Math.Sqrt(peak);
            }, stop.Token);
            if (await Task.WhenAny(recording, dialog) == dialog)
            {
                if (await dialog) finish.TrySetResult();
                else await stop.CancelAsync();
            }
            byte[] data = await recording;
            if (stop.IsCancellationRequested || dialog.IsCompletedSuccessfully && !await dialog)
            {
                CryptographicOperations.ZeroMemory(data);
                return null;
            }
            return data;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return null; }
        finally
        {
            if (sheet.IsVisible) sheet.Close();
            await dialog;
        }
    }

    private async Task<bool> ReviewAudioAsync(SpeechAudio audio, string title, string detail, string confirm)
    {
        var sheet = new Sheet(title, confirm, 560, 355);
        sheet.Form.Children.Add(Ui.Label(detail));
        sheet.Form.Children.Add(Ui.Label($"{audio.Extension.TrimStart('.').ToUpperInvariant()}   ·   {audio.Data.Length / 1024d:N1} KiB", "signal"));
        CancellationTokenSource? playing = null;
        Task playback = Task.CompletedTask;
        var toggle = new Button { Content = "Play", Classes = { "outline" } };
        async Task ListenAsync(CancellationTokenSource cancel)
        {
            try
            {
                toggle.Content = "Stop playback";
                await AudioDevices.PlayAsync(audio.Data, audio.Extension, cancel.Token);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception ex) { sheet.Fail(ex); }
            finally
            {
                playing = null;
                toggle.Content = "Play";
                cancel.Dispose();
            }
        }
        toggle.Click += (_, _) =>
        {
            if (playing != null) { playing.Cancel(); return; }
            playing = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            playback = ListenAsync(playing);
        };
        if (audio.Extension is ".wav" or ".mp3") sheet.Form.Children.Add(toggle);
        else sheet.Form.Children.Add(Ui.Label("Save this format to open it in your audio player.", "muted"));
        try { return await sheet.OpenAsync(this, sheet.Cancel, _lifetime.Token); }
        finally
        {
            playing?.Cancel();
            await playback;
        }
    }
}
