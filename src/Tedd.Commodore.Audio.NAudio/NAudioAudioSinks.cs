using System;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Tedd.Commodore.Hosting;

namespace Tedd.Commodore.Audio.NAudio;

/// <summary>
/// <see cref="IAudioSink"/> backed by NAudio's <see cref="WasapiOut"/> (shared or exclusive mode) and a
/// <see cref="BufferedWaveProvider"/> for 16-bit mono PCM from the SID resampler.
/// </summary>
public sealed class NAudioWasapiAudioSink : IAudioSink, IDisposable
{
    private readonly WasapiOut _out;
    private readonly BufferedWaveProvider _buffer;
    private readonly byte[] _bytes = new byte[16384];
    private bool _disposed;

    /// <summary>
    /// Opens the default WASAPI output device.
    /// </summary>
    /// <param name="sampleRate">PCM sample rate in Hz (default 44100).</param>
    /// <param name="latencyMilliseconds">WASAPI latency in milliseconds (default 60).</param>
    /// <param name="bufferMilliseconds">Software ring buffer capacity in milliseconds (default 500).</param>
    /// <param name="shareMode">Shared (default) or Exclusive WASAPI mode.</param>
    public NAudioWasapiAudioSink(
        int sampleRate = 44100,
        int latencyMilliseconds = 60,
        int bufferMilliseconds = 500,
        AudioClientShareMode shareMode = AudioClientShareMode.Shared)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (latencyMilliseconds <= 0) throw new ArgumentOutOfRangeException(nameof(latencyMilliseconds));
        if (bufferMilliseconds <= 0) throw new ArgumentOutOfRangeException(nameof(bufferMilliseconds));

        SampleRate = sampleRate;
        _buffer = new BufferedWaveProvider(new WaveFormat(sampleRate, 16, 1))
        {
            BufferDuration = TimeSpan.FromMilliseconds(bufferMilliseconds),
            DiscardOnBufferOverflow = true,
        };
        _out = new WasapiOut(shareMode, latencyMilliseconds);
        _out.Init(_buffer);
        _out.Play();
    }

    /// <summary>Opens the default WASAPI output device, or returns null when unavailable.</summary>
    public static NAudioWasapiAudioSink? TryCreate(
        int sampleRate = 44100,
        int latencyMilliseconds = 60,
        int bufferMilliseconds = 500,
        AudioClientShareMode shareMode = AudioClientShareMode.Shared)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return null;
        try
        {
            return new NAudioWasapiAudioSink(sampleRate, latencyMilliseconds, bufferMilliseconds, shareMode);
        }
        catch
        {
            return null;
        }
    }

    /// <inheritdoc />
    public int SampleRate { get; }

    /// <summary>Bytes currently buffered waiting to play.</summary>
    public int BufferedBytes => _buffer.BufferedBytes;

    /// <summary>Buffered audio duration.</summary>
    public TimeSpan BufferedDuration => _buffer.BufferedDuration;

    /// <inheritdoc />
    public void Write(ReadOnlySpan<short> samples)
    {
        if (_disposed || samples.IsEmpty) return;
        while (!samples.IsEmpty)
        {
            int n = Math.Min(samples.Length, _bytes.Length / 2);
            MemoryMarshal.AsBytes(samples.Slice(0, n)).CopyTo(_bytes);
            _buffer.AddSamples(_bytes, 0, n * 2);
            samples = samples.Slice(n);
        }
    }

    /// <inheritdoc />
    public void Clear()
    {
        if (!_disposed)
            _buffer.ClearBuffer();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _out.Stop();
        _out.Dispose();
    }
}

/// <summary>
/// <see cref="IAudioSink"/> backed by NAudio's <see cref="WaveOutEvent"/> and a
/// <see cref="BufferedWaveProvider"/> for 16-bit mono PCM from the SID resampler.
/// </summary>
public sealed class NAudioWaveOutAudioSink : IAudioSink, IDisposable
{
    private readonly WaveOutEvent _out;
    private readonly BufferedWaveProvider _buffer;
    private readonly byte[] _bytes = new byte[16384];
    private bool _disposed;

    /// <summary>
    /// Opens a WaveOut device via NAudio.
    /// </summary>
    /// <param name="sampleRate">PCM sample rate in Hz (default 44100).</param>
    /// <param name="deviceNumber">WaveOut device number (-1 for default).</param>
    /// <param name="desiredLatencyMilliseconds">Desired WaveOut latency in milliseconds (default 80).</param>
    /// <param name="bufferMilliseconds">Software buffer capacity in milliseconds (default 500).</param>
    public NAudioWaveOutAudioSink(
        int sampleRate = 44100,
        int deviceNumber = -1,
        int desiredLatencyMilliseconds = 80,
        int bufferMilliseconds = 500)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (desiredLatencyMilliseconds <= 0) throw new ArgumentOutOfRangeException(nameof(desiredLatencyMilliseconds));
        if (bufferMilliseconds <= 0) throw new ArgumentOutOfRangeException(nameof(bufferMilliseconds));

        SampleRate = sampleRate;
        _buffer = new BufferedWaveProvider(new WaveFormat(sampleRate, 16, 1))
        {
            BufferDuration = TimeSpan.FromMilliseconds(bufferMilliseconds),
            DiscardOnBufferOverflow = true,
        };
        _out = new WaveOutEvent
        {
            DeviceNumber = deviceNumber,
            DesiredLatency = desiredLatencyMilliseconds,
        };
        _out.Init(_buffer);
        _out.Play();
    }

    /// <summary>Opens a WaveOut device via NAudio, or returns null when unavailable.</summary>
    public static NAudioWaveOutAudioSink? TryCreate(
        int sampleRate = 44100,
        int deviceNumber = -1,
        int desiredLatencyMilliseconds = 80,
        int bufferMilliseconds = 500)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return null;
        try
        {
            return new NAudioWaveOutAudioSink(sampleRate, deviceNumber, desiredLatencyMilliseconds, bufferMilliseconds);
        }
        catch
        {
            return null;
        }
    }

    /// <inheritdoc />
    public int SampleRate { get; }

    /// <summary>Bytes currently buffered waiting to play.</summary>
    public int BufferedBytes => _buffer.BufferedBytes;

    /// <summary>Buffered audio duration.</summary>
    public TimeSpan BufferedDuration => _buffer.BufferedDuration;

    /// <inheritdoc />
    public void Write(ReadOnlySpan<short> samples)
    {
        if (_disposed || samples.IsEmpty) return;
        while (!samples.IsEmpty)
        {
            int n = Math.Min(samples.Length, _bytes.Length / 2);
            MemoryMarshal.AsBytes(samples.Slice(0, n)).CopyTo(_bytes);
            _buffer.AddSamples(_bytes, 0, n * 2);
            samples = samples.Slice(n);
        }
    }

    /// <inheritdoc />
    public void Clear()
    {
        if (!_disposed)
            _buffer.ClearBuffer();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _out.Stop();
        _out.Dispose();
    }
}
