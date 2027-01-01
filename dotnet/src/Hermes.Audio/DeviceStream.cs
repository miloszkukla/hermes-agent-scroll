using SDL;
using static SDL.SDL3;

namespace Hermes.Audio;

/// <summary>One SDL recording or playback stream. SDL owns the device and copies the buffers synchronously.</summary>
internal sealed unsafe class DeviceStream : IDisposable
{
    private SDL_AudioStream* _handle;
    private readonly bool _recording;

    internal DeviceStream(bool recording, int frequency, int channels, bool dummyOnly)
    {
        _recording = recording;
        if (!SDL_InitSubSystem(SDL_InitFlags.SDL_INIT_AUDIO))
            throw new InvalidOperationException("The operating system could not start the audio service.");
        try
        {
            if (dummyOnly && SDL_GetCurrentAudioDriver() != "dummy")
                throw new InvalidOperationException("Tests require the SDL dummy audio driver.");
            var format = new SDL_AudioSpec { channels = channels, freq = frequency, format = SDL_AudioFormat.SDL_AUDIO_S16LE };
            _handle = SDL_OpenAudioDeviceStream(recording ? SDL_AUDIO_DEVICE_DEFAULT_RECORDING : SDL_AUDIO_DEVICE_DEFAULT_PLAYBACK,
                &format, null, IntPtr.Zero);
            if (_handle == null)
                throw new InvalidOperationException(recording
                    ? "The default microphone is unavailable. Check your system microphone permissions."
                    : "The default playback device is unavailable.");
        }
        catch
        {
            SDL_QuitSubSystem(SDL_InitFlags.SDL_INIT_AUDIO);
            throw;
        }
    }

    private SDL_AudioStream* Handle => _handle != null ? _handle : throw new ObjectDisposedException(nameof(DeviceStream));

    internal void Resume()
    {
        if (!SDL_ResumeAudioStreamDevice(Handle))
            throw new InvalidOperationException("The audio device could not start.");
    }

    internal int Read(Span<byte> destination)
    {
        if (!_recording) throw new InvalidOperationException();
        fixed (byte* buffer = destination)
        {
            int read = SDL_GetAudioStreamData(Handle, (IntPtr)buffer, destination.Length);
            if (read < 0 || read > destination.Length || (read & 1) != 0)
                throw new IOException("The microphone stopped delivering audio.");
            return read;
        }
    }

    internal void Write(ReadOnlySpan<byte> source)
    {
        if (_recording) throw new InvalidOperationException();
        fixed (byte* buffer = source)
            if (!SDL_PutAudioStreamData(Handle, (IntPtr)buffer, source.Length))
                throw new IOException("Could not buffer the voice note.");
    }

    internal void Finish()
    {
        if (!SDL_FlushAudioStream(Handle)) throw new IOException("Audio playback was interrupted.");
    }

    internal int Pending => SDL_GetAudioStreamQueued(Handle) is >= 0 and var bytes
        ? bytes : throw new IOException("The playback device was disconnected.");

    public void Dispose()
    {
        if (_handle == null) return;
        SDL_DestroyAudioStream(_handle);
        _handle = null;
        SDL_QuitSubSystem(SDL_InitFlags.SDL_INIT_AUDIO);
    }
}
