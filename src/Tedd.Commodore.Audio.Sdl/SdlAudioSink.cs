using System;
using System.Threading;
using Silk.NET.SDL;
using SdlApi = Silk.NET.SDL.Sdl;
using Tedd.Commodore.Hosting;

namespace Tedd.Commodore.Audio.Sdl;

/// <summary>Raised when an SDL2 audio call returns an error.</summary>
public sealed class SdlAudioException : Exception
{
    public SdlAudioException(string operation, string? sdlError = null)
        : base($"{operation} failed: {sdlError ?? SdlApi.GetApi().GetErrorS()}") { }
}

/// <summary>
/// Cross-platform <see cref="IAudioSink"/> on top of an SDL2 audio device in queue mode (<c>SDL_QueueAudio</c>) via
/// Silk.NET.SDL: 16-bit signed mono PCM at the hardware's negotiated sample rate.
/// </summary>
public sealed unsafe class SdlAudioSink : IAudioSink, IDisposable
{
    private readonly SdlApi _sdl;
    private readonly uint _device;
    private readonly uint _maxQueuedBytes;
    private readonly byte[] _silence;
    private long _dropped;
    private long _underruns;
    private bool _disposed;

    /// <param name="requestedSampleRate">Preferred sample rate; the device may choose another one (see <see cref="SampleRate"/>).</param>
    /// <param name="bufferSamples">Device buffer size in samples (power of two).</param>
    /// <param name="maxQueuedSeconds">Queued audio above this is considered running ahead and new samples are dropped.</param>
    /// <param name="primeSeconds">Silence queued whenever the queue is found empty, to absorb scheduling jitter.</param>
    /// <exception cref="SdlAudioException">No audio device could be opened.</exception>
    public SdlAudioSink(int requestedSampleRate = 44100, int bufferSamples = 1024, double maxQueuedSeconds = 0.15, double primeSeconds = 0.06)
    {
        _sdl = SdlApi.GetApi();
        if (_sdl.InitSubSystem(SdlApi.InitAudio) != 0)
            throw new SdlAudioException("SDL_InitSubSystem(SDL_INIT_AUDIO)", _sdl.GetErrorS());

        var desired = new AudioSpec
        {
            Freq = requestedSampleRate,
            Format = SdlApi.AudioS16Sys,
            Channels = 1,
            Samples = (ushort)Math.Clamp(bufferSamples, 64, 8192),
            Callback = default,
            Userdata = null,
        };
        AudioSpec obtained = default;
        _device = _sdl.OpenAudioDevice((byte*)null, 0, &desired, &obtained, SdlApi.AudioAllowFrequencyChange);
        if (_device == 0)
        {
            _sdl.QuitSubSystem(SdlApi.InitAudio);
            throw new SdlAudioException("SDL_OpenAudioDevice", _sdl.GetErrorS());
        }

        SampleRate = obtained.Freq;
        DeviceBufferSamples = obtained.Samples;
        _maxQueuedBytes = (uint)(SampleRate * maxQueuedSeconds) * sizeof(short);
        _silence = new byte[(uint)(SampleRate * Math.Max(0, primeSeconds)) * sizeof(short)];
        _sdl.PauseAudioDevice(_device, 0);
    }

    /// <summary>Opens the default SDL2 audio device, or returns null when unavailable.</summary>
    public static SdlAudioSink? TryCreate(int requestedSampleRate = 44100, int bufferSamples = 1024, double maxQueuedSeconds = 0.15, double primeSeconds = 0.06)
    {
        try
        {
            return new SdlAudioSink(requestedSampleRate, bufferSamples, maxQueuedSeconds, primeSeconds);
        }
        catch
        {
            return null;
        }
    }

    /// <inheritdoc />
    public int SampleRate { get; }
    /// <summary>The device buffer size SDL settled on, in samples.</summary>
    public int DeviceBufferSamples { get; }
    /// <summary>Samples discarded because the queue was already more than the allowed amount ahead.</summary>
    public long DroppedSamples => Interlocked.Read(ref _dropped);
    /// <summary>Times the queue was found empty when new samples arrived (after the initial start).</summary>
    public long Underruns => Interlocked.Read(ref _underruns);
    /// <summary>Audio currently queued for the device, in seconds.</summary>
    public double QueuedSeconds => _disposed ? 0 : _sdl.GetQueuedAudioSize(_device) / (double)sizeof(short) / SampleRate;

    /// <inheritdoc />
    public void Write(ReadOnlySpan<short> samples)
    {
        if (_disposed || samples.IsEmpty) return;

        uint queued = _sdl.GetQueuedAudioSize(_device);
        if (queued > _maxQueuedBytes)
        {
            Interlocked.Add(ref _dropped, samples.Length);
            return;
        }
        if (queued == 0 && _silence.Length > 0)
        {
            Interlocked.Increment(ref _underruns);
            fixed (byte* s = _silence)
                _sdl.QueueAudio(_device, s, (uint)_silence.Length);
        }
        fixed (short* p = samples)
            _sdl.QueueAudio(_device, p, (uint)(samples.Length * sizeof(short)));
    }

    /// <inheritdoc />
    public void Clear()
    {
        if (!_disposed)
            _sdl.ClearQueuedAudio(_device);
    }

    /// <summary>Pauses or resumes the device (queued audio is kept).</summary>
    public void Pause(bool paused)
    {
        if (!_disposed)
            _sdl.PauseAudioDevice(_device, paused ? 1 : 0);
    }

    /// <summary>Closes the device. Stop the emulation thread first so no <see cref="Write"/> is in flight.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sdl.CloseAudioDevice(_device);
        _sdl.QuitSubSystem(SdlApi.InitAudio);
    }
}
