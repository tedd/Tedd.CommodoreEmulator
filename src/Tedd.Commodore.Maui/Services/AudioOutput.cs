using System.Diagnostics;
using Tedd.Commodore.Hosting;
#if WINDOWS
using Tedd.Commodore.Audio.NAudio;
#endif

namespace Tedd.Commodore.Maui.Services;

/// <summary>
/// <see cref="IAudioSink"/> wrapper for MAUI: delegates to <see cref="NAudioWasapiAudioSink"/> on Windows.
/// </summary>
public sealed class AudioOutput : IAudioSink, IDisposable
{
#if WINDOWS
    private readonly NAudioWasapiAudioSink _inner;
#endif

    private AudioOutput(int sampleRate)
    {
        SampleRate = sampleRate;
#if WINDOWS
        _inner = new NAudioWasapiAudioSink(sampleRate);
#endif
    }

    /// <summary>Opens the default output device, or returns null when there is none (the reason is traced).</summary>
    public static AudioOutput? TryCreate(int sampleRate)
    {
#if WINDOWS
        try
        {
            return new AudioOutput(sampleRate);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Audio disabled: " + ex.Message);
            return null;
        }
#else
        Debug.WriteLine("Audio disabled: no output implementation for this platform.");
        return null;
#endif
    }

    public int SampleRate { get; }

    /// <summary>Queues samples for playback (called on the emulator thread).</summary>
    public void Write(ReadOnlySpan<short> samples)
    {
#if WINDOWS
        _inner.Write(samples);
#endif
    }

    /// <summary>Drops queued audio (warp mode / resume after a pause).</summary>
    public void Clear()
    {
#if WINDOWS
        _inner.Clear();
#endif
    }

    public void Dispose()
    {
#if WINDOWS
        _inner.Dispose();
#endif
    }
}
