using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Hermes.Audio;

public interface IVoiceDevices
{
    Task<byte[]> RecordAsync(Task finish, Action<TimeSpan, double> level, CancellationToken token);
    Task PlayAsync(byte[] audio, string extension, CancellationToken token);
}

/// <summary>On-demand default audio devices. Instances open no devices at construction or startup.</summary>
public sealed class VoiceDevices : IVoiceDevices
{
    public const int LimitSeconds = 180;
    private const int RecordBytesPerSecond = VoicePcm.RecordingRate * 2;
    private static readonly SemaphoreSlim Device = new(1, 1);
    private readonly bool _dummyOnly;

    public VoiceDevices() { }
    internal VoiceDevices(bool dummyOnly) => _dummyOnly = dummyOnly;

    // Keep SDL initialization and teardown on the caller's UI synchronization context.
    public async Task<byte[]> RecordAsync(Task finish, Action<TimeSpan, double> level, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (finish.IsCompleted) throw new OperationCanceledException("Recording stopped before it started.");
        if (!Device.Wait(0, token)) throw new InvalidOperationException("Another voice note is active.");
        byte[]? samples = null;
        try
        {
            using var input = new DeviceStream(true, VoicePcm.RecordingRate, 1, _dummyOnly);
            samples = new byte[LimitSeconds * RecordBytesPerSecond];
            var timer = Stopwatch.StartNew();
            int offset = 0;
            input.Resume();
            while (offset < samples.Length && timer.Elapsed.TotalSeconds < LimitSeconds)
            {
                token.ThrowIfCancellationRequested();
                int count = input.Read(samples.AsSpan(offset));
                level(timer.Elapsed, Peak(samples.AsSpan(offset, count)));
                offset += count;
                if (finish.IsCompleted) break;
                if (offset == 0 && timer.Elapsed.TotalSeconds > 5)
                    throw new IOException("No audio arrived from the microphone. Check the selected input device.");
                await Task.Delay(45, token);
            }
            token.ThrowIfCancellationRequested();
            if (offset < RecordBytesPerSecond / 5) throw new InvalidDataException("Record a longer voice note.");
            return VoicePcm.Wav(samples.AsSpan(0, offset));
        }
        finally
        {
            if (samples != null) CryptographicOperations.ZeroMemory(samples);
            Device.Release();
        }
    }

    private static double Peak(ReadOnlySpan<byte> data)
    {
        int peak = 0;
        for (int i = 0; i < data.Length; i += 2)
            peak = Math.Max(peak, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(data[i..])));
        return peak / 32768d;
    }

    public async Task PlayAsync(byte[] audio, string extension, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Device.Wait(0, token)) throw new InvalidOperationException("Another voice note is active.");
        try
        {
            var pcm = await Task.Run(() => VoicePcm.Decode(audio, extension, token), token);
            token.ThrowIfCancellationRequested();
            using var output = new DeviceStream(false, pcm.Rate, pcm.Channels, _dummyOnly);
            var timer = Stopwatch.StartNew();
            var timeout = TimeSpan.FromSeconds(10 + pcm.Data.Length / (double)pcm.BytesPerSecond);
            int position = 0;
            while (position < pcm.Data.Length || output.Pending > 0)
            {
                token.ThrowIfCancellationRequested();
                if (timer.Elapsed > timeout) throw new IOException("The playback device stopped responding.");
                if (position < pcm.Data.Length && output.Pending < pcm.BytesPerSecond / 4)
                {
                    int count = Math.Min(pcm.BytesPerSecond / 2, pcm.Data.Length - position);
                    output.Write(pcm.Data.Span.Slice(position, count));
                    if (position == 0) output.Resume();
                    position += count;
                    if (position == pcm.Data.Length) output.Finish();
                }
                await Task.Delay(32, token);
            }
            // The final samples may already be in the physical device buffer.
            await Task.Delay(130, token);
        }
        finally { Device.Release(); }
    }
}
