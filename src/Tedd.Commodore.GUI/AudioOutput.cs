using System;
using Tedd.Commodore.Audio.NAudio;
using Tedd.Commodore.Hosting;

namespace Tedd.Commodore.GUI;

/// <summary>
/// <see cref="IAudioSink"/> wrapper around <see cref="NAudioWasapiAudioSink"/> for the WPF front-end.
/// </summary>
public sealed class AudioOutput : IAudioSink, IDisposable
{
    private readonly NAudioWasapiAudioSink _inner;

    public AudioOutput(int sampleRate)
    {
        _inner = new NAudioWasapiAudioSink(sampleRate);
    }

    public int SampleRate => _inner.SampleRate;
    public void Write(ReadOnlySpan<short> samples) => _inner.Write(samples);
    public void Clear() => _inner.Clear();
    public void Dispose() => _inner.Dispose();
}
