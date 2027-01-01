using System.Net;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Audio;
using Hermes.Desktop.Views;
using Hermes.Speech;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private sealed class SyntheticAudio : IVoiceDevices
    {
        public int Recordings { get; private set; }
        public int Plays { get; private set; }
        public byte[]? LastRecording { get; private set; }
        public static byte[] SilentWav()
        {
            byte[] wave = new byte[8044];
            Convert.FromHexString("52494646641F000057415645666D74201000000001000100803E0000007D00000200100064617461401F0000").CopyTo(wave, 0);
            return wave;
        }

        public async Task<byte[]> RecordAsync(Task finish, Action<TimeSpan, double> level, CancellationToken token)
        {
            Recordings++;
            level(TimeSpan.FromSeconds(4), .45);
            await finish.WaitAsync(token);
            return LastRecording = SilentWav();
        }

        public Task PlayAsync(byte[] audio, string extension, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(".wav", extension);
            Assert.Equal(SilentWav(), audio);
            Plays++;
            return Task.CompletedTask;
        }
    }

    private sealed class VoiceService : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request };
            if (request.RequestUri!.AbsolutePath.EndsWith("/transcriptions", StringComparison.Ordinal))
            {
                Assert.IsType<MultipartFormDataContent>(request.Content);
                response.Content = new StringContent("""{"text":"Voice transcript"}""", System.Text.Encoding.UTF8, "application/json");
            }
            else
            {
                Assert.EndsWith("/speech", request.RequestUri.AbsolutePath);
                response.Content = new ByteArrayContent(SyntheticAudio.SilentWav());
                response.Content.Headers.ContentType = new("audio/wav");
            }
            return Task.FromResult(response);
        }
    }

    private static async Task<Sheet> VoiceSheet(MainWindow window, string title)
    {
        await UntilAsync(() => window.OwnedWindows.OfType<Sheet>().Any(w => w.IsVisible && w.Title == title + " · Hermes"),
            $"No {title} dialog.");
        return Assert.Single(window.OwnedWindows.OfType<Sheet>(), w => w.IsVisible && w.Title == title + " · Hermes");
    }

    [AvaloniaFact]
    public Task VoiceRecordingRequiresSeparatePermissionToRecordAndTranscribe() => WithWindowAsync(async (window, _) =>
    {
        var devices = new SyntheticAudio();
        var service = new VoiceService();
        window.AudioDevices = devices;
        window.CreateSpeechClient = () => new SpeechClient(service);
        window.Host.Configure(window.Host.Settings with { Transcription = new SpeechOptions("http://127.0.0.1:8000/v1", "fixture") });
        window.CurrentChat.Draft = "Existing draft";
        var denied = window.RecordVoiceAsync();
        Click((await VoiceSheet(window, "Record a voice note?")).Cancel);
        await denied;
        Assert.Equal(0, devices.Recordings);
        var discarded = window.RecordVoiceAsync();
        Click((await VoiceSheet(window, "Record a voice note?")).Accept);
        Click((await VoiceSheet(window, "Recording voice note")).Cancel);
        await discarded;
        Assert.Equal(1, devices.Recordings);
        Assert.Equal(0, service.Calls);
        var record = window.RecordVoiceAsync();
        Click((await VoiceSheet(window, "Record a voice note?")).Accept);
        var live = await VoiceSheet(window, "Recording voice note");
        Frame(live, "recording");
        Click(live.Accept);
        var review = await VoiceSheet(window, "Review voice note");
        Click(review.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Play")));
        Assert.Equal(1, devices.Plays);
        Assert.Equal(0, service.Calls);
        Click(review.Accept);
        await record.WaitAsync(TimeSpan.FromSeconds(15), Token);
        Assert.Equal(1, service.Calls);
        Assert.Equal("Existing draft\nVoice transcript", window.CurrentChat.Draft);
        Assert.Empty(window.Host.Store.List());
        Assert.All(devices.LastRecording!, b => Assert.Equal(0, b));
    });

    [AvaloniaFact]
    public Task SpeechOutputDoesNotPlayOrSaveUntilRequested() => WithWindowAsync(async (window, _) =>
    {
        var devices = new SyntheticAudio();
        var service = new VoiceService();
        window.AudioDevices = devices;
        window.CreateSpeechClient = () => new SpeechClient(service);
        window.Host.Configure(window.Host.Settings with { Speech = new SpeechOptions("http://127.0.0.1:8000/v1", "fixture", Format: "wav") });
        var speech = window.SpeakAsync("Hello");
        var consent = await VoiceSheet(window, "Spoken response");
        Assert.Equal(0, service.Calls);
        Click(consent.Accept);
        await UntilAsync(() => window.OwnedWindows.OfType<Sheet>().Any(w => Equals(w.Accept.Content, "Save audio")),
            "Missing audio review.");
        var preview = await VoiceSheet(window, "Spoken response");
        Assert.Equal(0, devices.Plays);
        Assert.Equal(1, service.Calls);
        Click(preview.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Play")));
        Assert.Equal(1, devices.Plays);
        Click(preview.Cancel);
        await speech;
    });
}
