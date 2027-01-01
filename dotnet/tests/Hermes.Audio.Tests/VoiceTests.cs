using System.Buffers.Binary;
using System.Reflection;
using SDL;

namespace Hermes.Audio.Tests;

public sealed class VoiceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static VoiceDevices Dummy()
    {
        Assert.True(SDL3.SDL_SetHintWithPriority("SDL_AUDIO_DRIVER", "dummy", SDL_HintPriority.SDL_HINT_OVERRIDE));
        // VoiceDevices verifies SDL_GetCurrentAudioDriver before opening either device.
        return new VoiceDevices(dummyOnly: true);
    }

    [Fact]
    public void MonoWavPreservesSampleBytes()
    {
        byte[] source = [0, 0, 1, 0, 255, 127, 0, 128];
        var bytes = VoicePcm.Wav(source);
        var audio = VoicePcm.Decode(bytes, ".wav", Token);
        Assert.Equal(16000, audio.Rate);
        Assert.Equal(1, audio.Channels);
        Assert.Equal(source, audio.Data.ToArray());
        Assert.Throws<InvalidDataException>(() => VoicePcm.Wav([255]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(16)]
    [InlineData(20)]
    [InlineData(22)]
    [InlineData(24)]
    [InlineData(28)]
    [InlineData(32)]
    [InlineData(34)]
    [InlineData(36)]
    [InlineData(40)]
    public void InvalidPcmNeverReachesTheDevice(int offset)
    {
        byte[] file = VoicePcm.Wav(new byte[320]);
        file[offset] ^= 128;
        Assert.Throws<InvalidDataException>(() => VoicePcm.Decode(file, ".wav", Token));
    }

    [Fact]
    public void StreamingWavMayHaveUnknownLength()
    {
        byte[] file = VoicePcm.Wav(new byte[300]);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(40), uint.MaxValue);
        Assert.Equal(300, VoicePcm.Decode(file, ".wav", Token).Data.Length);
    }

    [Fact]
    public void Mp3DecodesSyntheticSilence()
    {
        using var sample = Assembly.GetExecutingAssembly().GetManifestResourceStream("Silence")!;
        var bytes = new byte[sample.Length];
        sample.ReadExactly(bytes);
        var audio = VoicePcm.Decode(bytes, ".mp3", Token);
        Assert.Equal(1, audio.Channels);
        Assert.Equal(16000, audio.Rate);
        Assert.True(audio.Data.Length >= 9600);
        Assert.All(audio.Data.ToArray(), b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task DummyDriverRecordsAndPlaysWithoutHardware()
    {
        var devices = Dummy();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var wav = await devices.RecordAsync(finish.Task, (elapsed, peak) =>
        {
            Assert.InRange(peak, 0, 1);
            if (elapsed.TotalSeconds > .65) finish.TrySetResult();
        }, timeout.Token);
        Assert.True(wav.Length > 6500);
        await devices.PlayAsync(wav, ".wav", timeout.Token);
    }

    [Fact]
    public async Task CancellationDisposesStreamAndAllowsNextRequest()
    {
        var devices = Dummy();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var recording = devices.RecordAsync(finish.Task, (_, _) => { }, stop.Token);
        var data = VoicePcm.Wav(new byte[32000]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => devices.PlayAsync(data, ".wav", Token));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => recording);
        await devices.PlayAsync(VoicePcm.Wav(new byte[6400]), ".wav", Token);
    }

    [Fact]
    public async Task NoDeviceIsNeededForUnsupportedInputOrACancelledRequest()
    {
        var devices = new VoiceDevices(dummyOnly: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => devices.PlayAsync([1, 2], ".ogg", Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => devices.PlayAsync([1, 2], ".mp3", Token));
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => devices.PlayAsync([], ".mp3", stop.Token));
    }
}
