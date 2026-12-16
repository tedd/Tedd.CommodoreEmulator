using System;
using System.Runtime.InteropServices;
using System.Threading;
using Tedd.Commodore.Hosting;

namespace Tedd.Commodore.Embedding;

/// <summary>
/// Describes a caller-owned pixel buffer target (a <see cref="Memory{T}"/> or unmanaged pointer) that
/// <see cref="SurfaceVideoSink"/> can write a rendered frame directly into.
/// </summary>
public readonly struct SurfaceTarget
{
    private readonly Memory<byte> _managed;
    private readonly IntPtr _pointer;
    private readonly int _length;

    /// <summary>Creates a target backed by a managed <see cref="byte"/> array or slice.</summary>
    public SurfaceTarget(Memory<byte> buffer, int rowPitch, FramePixelFormat format = FramePixelFormat.Bgra8888, bool flipVertically = false)
    {
        if (rowPitch <= 0) throw new ArgumentOutOfRangeException(nameof(rowPitch));
        _managed = buffer;
        _pointer = IntPtr.Zero;
        _length = buffer.Length;
        RowPitch = rowPitch;
        Format = format;
        FlipVertically = flipVertically;
    }

    /// <summary>Creates a target backed by a pinned or unmanaged pointer (mapped GPU buffer, locked bitmap, etc.).</summary>
    public SurfaceTarget(IntPtr pointer, int byteLength, int rowPitch, FramePixelFormat format = FramePixelFormat.Bgra8888, bool flipVertically = false)
    {
        if (pointer == IntPtr.Zero) throw new ArgumentNullException(nameof(pointer));
        if (byteLength < 0) throw new ArgumentOutOfRangeException(nameof(byteLength));
        if (rowPitch <= 0) throw new ArgumentOutOfRangeException(nameof(rowPitch));
        _managed = default;
        _pointer = pointer;
        _length = byteLength;
        RowPitch = rowPitch;
        Format = format;
        FlipVertically = flipVertically;
    }

    /// <summary>True when no target buffer is available (e.g. a surface provider opted to skip this frame).</summary>
    public bool IsEmpty => _pointer == IntPtr.Zero && _managed.IsEmpty;

    /// <summary>Distance in bytes between the start of consecutive rows.</summary>
    public int RowPitch { get; }

    /// <summary>Pixel format to write into the target buffer.</summary>
    public FramePixelFormat Format { get; }

    /// <summary>When true, writes the bottom row first (e.g. OpenGL/Unity textures).</summary>
    public bool FlipVertically { get; }

    /// <summary>Total writable length of the target buffer in bytes.</summary>
    public int ByteLength => _length;

    internal unsafe bool TryCopy(in RawFrame frame)
    {
        if (IsEmpty) return false;
        int rowBytes = frame.GetRowBytes(Format);
        if (RowPitch < rowBytes) return false;
        long required = (long)RowPitch * (frame.Height - 1) + rowBytes;
        if (_length < required) return false;

        if (_pointer != IntPtr.Zero)
            frame.CopyTo(_pointer, _length, RowPitch, Format, FlipVertically);
        else
            frame.CopyTo(_managed.Span, RowPitch, Format, FlipVertically);
        return true;
    }
}

/// <summary>Metadata for a frame written into a caller-owned surface by <see cref="SurfaceVideoSink"/>.</summary>
public readonly struct SurfaceFrameInfo
{
    public SurfaceFrameInfo(int width, int height, long frameNumber, VideoSource source, FramePixelFormat format, int rowPitch)
    {
        Width = width;
        Height = height;
        FrameNumber = frameNumber;
        Source = source;
        Format = format;
        RowPitch = rowPitch;
    }

    public int Width { get; }
    public int Height { get; }
    public long FrameNumber { get; }
    public VideoSource Source { get; }
    public FramePixelFormat Format { get; }
    public int RowPitch { get; }
}

/// <summary>
/// Bring-your-own-surface <see cref="IVideoSink"/>: writes each emulator frame directly into a caller-owned
/// bitmap array (<see cref="byte"/>[], <see cref="uint"/>[], <see cref="Memory{T}"/>), unmanaged pointer, or
/// dynamically-acquired <see cref="SurfaceTarget"/> (for surfaces that resize when switching between PAL/NTSC/VDC).
/// </summary>
public sealed class SurfaceVideoSink : IVideoSink
{
    private readonly Func<int, int, SurfaceTarget>? _provider;
    private readonly Action<SurfaceFrameInfo>? _onFrameWritten;
    private readonly uint[]? _uintBuffer;
    private readonly int _uintStride;
    private readonly bool _flipVertically;
    private readonly object _sync = new();
    private SurfaceTarget _staticTarget;
    private long _framesWritten;
    private long _framesSkipped;
    private int _width;
    private int _height;
    private long _lastFrameNumber;
    private VideoSource _lastSource;

    /// <summary>Writes frames into a fixed <see cref="byte"/> array (tightly packed or with explicit <paramref name="rowPitch"/>).</summary>
    public SurfaceVideoSink(
        byte[] buffer,
        int rowPitch,
        FramePixelFormat format = FramePixelFormat.Bgra8888,
        bool flipVertically = false,
        Action<SurfaceFrameInfo>? onFrameWritten = null)
        : this(new SurfaceTarget(buffer ?? throw new ArgumentNullException(nameof(buffer)), rowPitch, format, flipVertically), onFrameWritten)
    {
    }

    /// <summary>Writes frames directly as 0xAARRGGBB words into a caller-owned <see cref="uint"/> array.</summary>
    public SurfaceVideoSink(
        uint[] buffer,
        int pixelStride = 0,
        bool flipVertically = false,
        Action<SurfaceFrameInfo>? onFrameWritten = null)
    {
        _uintBuffer = buffer ?? throw new ArgumentNullException(nameof(buffer));
        if (pixelStride < 0) throw new ArgumentOutOfRangeException(nameof(pixelStride));
        _uintStride = pixelStride;
        _flipVertically = flipVertically;
        _onFrameWritten = onFrameWritten;
    }

    /// <summary>Writes frames into a fixed <see cref="SurfaceTarget"/> (managed <see cref="Memory{T}"/> or unmanaged pointer).</summary>
    public SurfaceVideoSink(SurfaceTarget target, Action<SurfaceFrameInfo>? onFrameWritten = null)
    {
        if (target.IsEmpty) throw new ArgumentException("Target surface cannot be empty.", nameof(target));
        _staticTarget = target;
        _onFrameWritten = onFrameWritten;
    }

    /// <summary>
    /// Calls <paramref name="surfaceProvider"/> with the current frame's <c>(width, height)</c> on each frame to obtain
    /// the destination <see cref="SurfaceTarget"/>. Return <c>default</c> to skip a frame.
    /// </summary>
    public SurfaceVideoSink(Func<int, int, SurfaceTarget> surfaceProvider, Action<SurfaceFrameInfo>? onFrameWritten = null)
    {
        _provider = surfaceProvider ?? throw new ArgumentNullException(nameof(surfaceProvider));
        _onFrameWritten = onFrameWritten;
    }

    /// <summary>Raised on the emulation thread immediately after a frame has been written into the target surface.</summary>
    public event Action<SurfaceFrameInfo>? FrameWritten;

    /// <summary>Number of frames successfully copied into the surface.</summary>
    public long FramesWritten => Interlocked.Read(ref _framesWritten);

    /// <summary>Number of frames skipped because the target surface was empty or smaller than the incoming frame.</summary>
    public long FramesSkipped => Interlocked.Read(ref _framesSkipped);

    /// <summary>Width of the last written frame in pixels.</summary>
    public int Width => Volatile.Read(ref _width);

    /// <summary>Height of the last written frame in pixels.</summary>
    public int Height => Volatile.Read(ref _height);

    /// <summary>Frame number of the last written frame.</summary>
    public long LastFrameNumber => Interlocked.Read(ref _lastFrameNumber);

    /// <summary>Video chip that produced the last written frame.</summary>
    public VideoSource LastSource => _lastSource;

    /// <summary>Replaces the static <see cref="SurfaceTarget"/> (thread-safe with <see cref="PresentFrame"/>).</summary>
    public void SetTarget(SurfaceTarget target)
    {
        if (target.IsEmpty) throw new ArgumentException("Target surface cannot be empty.", nameof(target));
        lock (_sync)
            _staticTarget = target;
    }

    /// <inheritdoc />
    public void PresentFrame(in VideoFrame frame)
    {
        var raw = new RawFrame(in frame);

        if (_uintBuffer is not null)
        {
            int stride = _uintStride > 0 ? _uintStride : raw.Width;
            long required = (long)stride * (raw.Height - 1) + raw.Width;
            if (stride < raw.Width || _uintBuffer.Length < required)
            {
                Interlocked.Increment(ref _framesSkipped);
                return;
            }

            lock (_sync)
            {
                for (int y = 0; y < raw.Height; y++)
                {
                    var src = raw.GetRow(_flipVertically ? raw.Height - 1 - y : y);
                    src.CopyTo(_uintBuffer.AsSpan(y * stride, raw.Width));
                }
            }

            RecordSuccess(raw.Width, raw.Height, raw.FrameNumber, raw.Source, FramePixelFormat.Bgra8888, stride * sizeof(uint));
            return;
        }

        SurfaceTarget target;
        if (_provider is not null)
        {
            target = _provider(raw.Width, raw.Height);
        }
        else
        {
            lock (_sync)
                target = _staticTarget;
        }

        bool copied;
        lock (_sync)
            copied = target.TryCopy(in raw);

        if (!copied)
        {
            Interlocked.Increment(ref _framesSkipped);
            return;
        }

        RecordSuccess(raw.Width, raw.Height, raw.FrameNumber, raw.Source, target.Format, target.RowPitch);
    }

    private void RecordSuccess(int width, int height, long frameNumber, VideoSource source, FramePixelFormat format, int rowPitch)
    {
        Volatile.Write(ref _width, width);
        Volatile.Write(ref _height, height);
        Interlocked.Exchange(ref _lastFrameNumber, frameNumber);
        _lastSource = source;
        Interlocked.Increment(ref _framesWritten);

        var info = new SurfaceFrameInfo(width, height, frameNumber, source, format, rowPitch);
        _onFrameWritten?.Invoke(info);
        FrameWritten?.Invoke(info);
    }
}
