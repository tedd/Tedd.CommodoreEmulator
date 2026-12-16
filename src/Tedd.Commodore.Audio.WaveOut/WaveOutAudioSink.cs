using System;
using System.Runtime.InteropServices;
using System.Threading;
using Tedd.Commodore.Embedding;
using Tedd.Commodore.Hosting;

namespace Tedd.Commodore.Audio.WaveOut;

/// <summary>Raised when a Windows WinMM <c>waveOut*</c> call fails.</summary>
public sealed class WaveOutException : Exception
{
    public WaveOutException(string operation, uint mmResult)
        : base($"{operation} failed with MMRESULT {mmResult}.")
    {
        MmResult = mmResult;
    }

    public uint MmResult { get; }
}

/// <summary>
/// Zero-dependency Windows <c>winmm.dll</c> WaveOut <see cref="IAudioSink"/>.
/// Uses a lock-free <see cref="AudioOutput"/> ring buffer on the emulation thread and a background feeder thread
/// driven by <c>CALLBACK_EVENT</c> so <see cref="Write"/> never blocks and shutdown never deadlocks.
/// </summary>
public sealed unsafe class WaveOutAudioSink : IAudioSink, IDisposable
{
    private const uint WAVE_MAPPER = unchecked((uint)-1);
    private const ushort WAVE_FORMAT_PCM = 1;
    private const uint CALLBACK_EVENT = 0x00050000;
    private const uint WHDR_DONE = 0x00000001;
    private const uint WHDR_PREPARED = 0x00000002;
    private const uint MMSYSERR_NOERROR = 0;

    private readonly AudioOutput _queue;
    private readonly AutoResetEvent _bufferEvent = new(false);
    private readonly ManualResetEventSlim _stopEvent = new(false);
    private readonly BufferSlot[] _slots;
    private readonly Thread _playbackThread;
    private IntPtr _hWaveOut;
    private volatile bool _disposed;

    /// <summary>
    /// Opens a Windows WaveOut device for 16-bit mono PCM playback.
    /// </summary>
    /// <param name="sampleRate">PCM sample rate in Hz (default 44100).</param>
    /// <param name="deviceId">WaveOut device index, or -1 for the system default (<c>WAVE_MAPPER</c>).</param>
    /// <param name="bufferMilliseconds">Duration of each WaveOut buffer in milliseconds (default 20 ms).</param>
    /// <param name="bufferCount">Number of rotating WaveOut buffers (default 4).</param>
    /// <param name="maxLatencySeconds">Maximum queued audio before dropping incoming blocks (default 0.15 s).</param>
    /// <param name="primeSeconds">Initial silence queued on empty buffer to absorb jitter (default 0.06 s).</param>
    public WaveOutAudioSink(
        int sampleRate = 44100,
        int deviceId = -1,
        int bufferMilliseconds = 20,
        int bufferCount = 4,
        double maxLatencySeconds = 0.15,
        double primeSeconds = 0.06)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            throw new PlatformNotSupportedException("WaveOutAudioSink is only supported on Windows.");
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (bufferMilliseconds < 5 || bufferMilliseconds > 500) throw new ArgumentOutOfRangeException(nameof(bufferMilliseconds));
        if (bufferCount < 2 || bufferCount > 16) throw new ArgumentOutOfRangeException(nameof(bufferCount));

        SampleRate = sampleRate;
        _queue = new AudioOutput(sampleRate, maxLatencySeconds, primeSeconds);

        var format = new WAVEFORMATEX
        {
            wFormatTag = WAVE_FORMAT_PCM,
            nChannels = 1,
            nSamplesPerSec = (uint)sampleRate,
            wBitsPerSample = 16,
            nBlockAlign = 2,
            nAvgBytesPerSec = (uint)(sampleRate * 2),
            cbSize = 0,
        };

        uint dev = deviceId < 0 ? WAVE_MAPPER : (uint)deviceId;
        IntPtr eventHandle = _bufferEvent.SafeWaitHandle.DangerousGetHandle();
        uint res = waveOutOpen(out _hWaveOut, dev, ref format, eventHandle, IntPtr.Zero, CALLBACK_EVENT);
        if (res != MMSYSERR_NOERROR)
        {
            _bufferEvent.Dispose();
            _stopEvent.Dispose();
            throw new WaveOutException("waveOutOpen", res);
        }

        int samplesPerBuffer = Math.Max(64, (int)Math.Round(sampleRate * (bufferMilliseconds / 1000.0)));
        _slots = new BufferSlot[bufferCount];
        try
        {
            for (int i = 0; i < bufferCount; i++)
                _slots[i] = new BufferSlot(_hWaveOut, samplesPerBuffer);
        }
        catch
        {
            CleanupSlotsAndDevice();
            throw;
        }

        _playbackThread = new Thread(PlaybackLoop)
        {
            Name = "Commodore.WaveOut",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
        };
        _playbackThread.Start();
    }

    /// <summary>Opens the default WaveOut device, or returns null if unavailable (non-Windows or headless).</summary>
    public static WaveOutAudioSink? TryCreate(
        int sampleRate = 44100,
        int deviceId = -1,
        int bufferMilliseconds = 20,
        int bufferCount = 4,
        double maxLatencySeconds = 0.15,
        double primeSeconds = 0.06)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return null;
        try
        {
            return new WaveOutAudioSink(sampleRate, deviceId, bufferMilliseconds, bufferCount, maxLatencySeconds, primeSeconds);
        }
        catch
        {
            return null;
        }
    }

    /// <inheritdoc />
    public int SampleRate { get; }

    /// <summary>Samples waiting in the software ring buffer.</summary>
    public int AvailableSamples => _queue.Available;

    /// <summary>Buffered audio latency in seconds.</summary>
    public double BufferedSeconds => _queue.BufferedSeconds;

    /// <summary>Samples dropped because the emulator ran ahead of the audio device.</summary>
    public long DroppedSamples => _queue.DroppedSamples;

    /// <summary>Sample frames padded with silence due to buffer underruns.</summary>
    public long Underruns => _queue.Underruns;

    /// <inheritdoc />
    public void Write(ReadOnlySpan<short> samples)
    {
        if (_disposed || samples.IsEmpty) return;
        _queue.Write(samples);
    }

    /// <inheritdoc />
    public void Clear()
    {
        if (_disposed) return;
        _queue.Clear();
    }

    private void PlaybackLoop()
    {
        // Submit all buffers initially with silence/available audio.
        foreach (var slot in _slots)
            SubmitSlot(slot);

        var handles = new WaitHandle[] { _stopEvent.WaitHandle, _bufferEvent };
        while (!_disposed)
        {
            int signaled = WaitHandle.WaitAny(handles, 50);
            if (signaled == 0 || _disposed)
                break;

            foreach (var slot in _slots)
            {
                if (_disposed) break;
                if (slot.IsDone)
                    SubmitSlot(slot);
            }
        }
    }

    private void SubmitSlot(BufferSlot slot)
    {
        _queue.Fill(slot.Samples, channels: 1);
        slot.ClearDoneFlag();
        waveOutWrite(_hWaveOut, slot.HeaderPtr, (uint)Marshal.SizeOf<WAVEHDR>());
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stopEvent.Set();
        _bufferEvent.Set();
        if (_playbackThread.IsAlive)
            _playbackThread.Join(1000);
        CleanupSlotsAndDevice();
    }

    private void CleanupSlotsAndDevice()
    {
        if (_hWaveOut != IntPtr.Zero)
        {
            waveOutReset(_hWaveOut);
            if (_slots is not null)
            {
                foreach (var slot in _slots)
                    slot?.Dispose(_hWaveOut);
            }
            waveOutClose(_hWaveOut);
            _hWaveOut = IntPtr.Zero;
        }
        _bufferEvent.Dispose();
        _stopEvent.Dispose();
    }

    private sealed class BufferSlot
    {
        private readonly short[] _samples;
        private readonly GCHandle _samplesPin;
        private readonly IntPtr _headerMem;
        private bool _prepared;

        public BufferSlot(IntPtr hWaveOut, int sampleCount)
        {
            _samples = new short[sampleCount];
            _samplesPin = GCHandle.Alloc(_samples, GCHandleType.Pinned);
            _headerMem = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEHDR>());

            var hdr = new WAVEHDR
            {
                lpData = _samplesPin.AddrOfPinnedObject(),
                dwBufferLength = (uint)(sampleCount * sizeof(short)),
                dwFlags = 0,
                dwLoops = 0,
            };
            Marshal.StructureToPtr(hdr, _headerMem, false);

            uint res = waveOutPrepareHeader(hWaveOut, _headerMem, (uint)Marshal.SizeOf<WAVEHDR>());
            if (res != MMSYSERR_NOERROR)
            {
                Marshal.FreeHGlobal(_headerMem);
                _samplesPin.Free();
                throw new WaveOutException("waveOutPrepareHeader", res);
            }
            _prepared = true;
        }

        public short[] Samples => _samples;
        public IntPtr HeaderPtr => _headerMem;

        public bool IsDone => (((WAVEHDR*)_headerMem)->dwFlags & WHDR_DONE) != 0;

        public void ClearDoneFlag()
        {
            ((WAVEHDR*)_headerMem)->dwFlags &= ~WHDR_DONE;
        }

        public void Dispose(IntPtr hWaveOut)
        {
            if (_prepared)
            {
                if ((((WAVEHDR*)_headerMem)->dwFlags & WHDR_PREPARED) != 0)
                    waveOutUnprepareHeader(hWaveOut, _headerMem, (uint)Marshal.SizeOf<WAVEHDR>());
                _prepared = false;
            }
            if (_headerMem != IntPtr.Zero)
                Marshal.FreeHGlobal(_headerMem);
            if (_samplesPin.IsAllocated)
                _samplesPin.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")]
    private static extern uint waveOutOpen(out IntPtr phwo, uint uDeviceID, ref WAVEFORMATEX pwfx, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern uint waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveOutReset(IntPtr hwo);

    [DllImport("winmm.dll")]
    private static extern uint waveOutClose(IntPtr hwo);
}
