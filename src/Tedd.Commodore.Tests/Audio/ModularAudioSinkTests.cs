using System;
using NUnit.Framework;
using Tedd.Commodore.Audio.NAudio;
using Tedd.Commodore.Audio.Sdl;
using Tedd.Commodore.Audio.WaveOut;

namespace Tedd.Commodore.Tests.Audio;

[TestFixture]
public class ModularAudioSinkTests
{
    [Test]
    public void WaveOutAudioSink_ValidatesArgumentsAndSmokeTestsIfAvailable()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new WaveOutAudioSink(sampleRate: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WaveOutAudioSink(bufferMilliseconds: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WaveOutAudioSink(bufferCount: 1));

        using var sink = WaveOutAudioSink.TryCreate(sampleRate: 44100);
        if (sink is null)
            Assert.Pass("No WaveOut audio device available in this environment.");

        Assert.That(sink!.SampleRate, Is.EqualTo(44100));
        sink.Write(new short[512]);
        sink.Clear();
    }

    [Test]
    public void NAudioSinks_ValidateArgumentsAndSmokeTestIfAvailable()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new NAudioWasapiAudioSink(sampleRate: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NAudioWaveOutAudioSink(sampleRate: -1));

        using var wasapi = NAudioWasapiAudioSink.TryCreate(sampleRate: 44100);
        if (wasapi is not null)
        {
            Assert.That(wasapi.SampleRate, Is.EqualTo(44100));
            wasapi.Write(new short[256]);
            wasapi.Clear();
        }

        using var waveOut = NAudioWaveOutAudioSink.TryCreate(sampleRate: 44100);
        if (waveOut is not null)
        {
            Assert.That(waveOut.SampleRate, Is.EqualTo(44100));
            waveOut.Write(new short[256]);
            waveOut.Clear();
        }
    }

    [Test]
    public void SdlAudioSink_SmokeTestIfAvailable()
    {
        using var sink = SdlAudioSink.TryCreate(requestedSampleRate: 44100);
        if (sink is null)
            Assert.Pass("No SDL2 audio device available in this environment.");

        Assert.That(sink!.SampleRate, Is.GreaterThan(0));
        sink.Write(new short[512]);
        sink.Pause(true);
        sink.Clear();
        sink.Pause(false);
    }
}
