using System;
using System.Threading;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Tedd.Commodore.Embedding;
using Tedd.Commodore.Hosting;

namespace Tedd.Commodore.Video.Avalonia;

/// <summary>
/// <see cref="IVideoSink"/> for Avalonia UI: triple-buffers incoming frames on the emulation thread and copies
/// the latest frame into an Avalonia <see cref="WriteableBitmap"/> on the UI thread with zero per-frame allocations.
/// Automatically recreates the bitmap when the picture dimensions change (e.g. PAL 384x272, NTSC 384x235, C128 VDC 768x272).
/// </summary>
public sealed class AvaloniaVideoSink : IVideoSink, IDisposable
{
    private readonly VideoOutput _output = new();
    private WriteableBitmap? _bitmap;
    private int _dispatchPending;
    private long _framesRendered;
    private bool _disposed;

    /// <summary>
    /// Creates an Avalonia video sink.
    /// </summary>
    /// <param name="autoDispatch">
    /// When true, each presented frame posts a coalesced <see cref="UpdateBitmap()"/> call to
    /// <see cref="Dispatcher.UIThread"/>. Set to false if you drive <see cref="UpdateBitmap()"/> from your own timer or render loop.
    /// </param>
    public AvaloniaVideoSink(bool autoDispatch = false)
    {
        AutoDispatch = autoDispatch;
    }

    /// <summary>Whether frames automatically post coalesced updates to <see cref="Dispatcher.UIThread"/>.</summary>
    public bool AutoDispatch { get; set; }

    /// <summary>Current bitmap containing the latest rendered frame, or null until the first <see cref="UpdateBitmap()"/>.</summary>
    public WriteableBitmap? Bitmap => _bitmap;

    /// <summary>Width of <see cref="Bitmap"/> in pixels (0 before the first frame).</summary>
    public int Width => _bitmap?.PixelSize.Width ?? 0;

    /// <summary>Height of <see cref="Bitmap"/> in pixels (0 before the first frame).</summary>
    public int Height => _bitmap?.PixelSize.Height ?? 0;

    /// <summary>Underlying triple-buffered <see cref="VideoOutput"/>.</summary>
    public VideoOutput Output => _output;

    /// <summary>Total frames delivered by the emulator.</summary>
    public long FramesPresented => _output.FramesPresented;

    /// <summary>Total frames copied into <see cref="Bitmap"/>.</summary>
    public long FramesRendered => Interlocked.Read(ref _framesRendered);

    /// <summary>Frames dropped because a newer frame arrived before the UI thread consumed the previous one.</summary>
    public long FramesSkipped => _output.FramesSkipped;

    /// <summary>True when a newer frame is waiting to be copied into <see cref="Bitmap"/>.</summary>
    public bool HasNewFrame => _output.HasNewFrame;

    /// <summary>Raised on the emulation thread when a new frame is available.</summary>
    public event Action? FramePresented;

    /// <summary>Raised on the UI thread after <see cref="Bitmap"/> has been updated (argument is true if the bitmap instance was recreated due to a size change).</summary>
    public event Action<bool>? BitmapUpdated;

    /// <inheritdoc />
    public void PresentFrame(in VideoFrame frame)
    {
        if (_disposed) return;
        _output.PresentFrame(in frame);
        FramePresented?.Invoke();

        if (AutoDispatch && Interlocked.Exchange(ref _dispatchPending, 1) == 0)
        {
            Dispatcher.UIThread.Post(DispatchCallback, DispatcherPriority.Render);
        }
    }

    /// <summary>
    /// Acquires the newest frame and copies it into <see cref="Bitmap"/>. Call on the Avalonia UI thread.
    /// Returns true if a new frame was copied; <paramref name="bitmapRecreated"/> is true when <see cref="Bitmap"/>
    /// was created or resized.
    /// </summary>
    public bool UpdateBitmap(out bool bitmapRecreated)
    {
        bitmapRecreated = false;
        if (_disposed) return false;
        if (!_output.TryAcquire(out var frame) || frame.IsEmpty)
            return false;

        if (_bitmap is null || _bitmap.PixelSize.Width != frame.Width || _bitmap.PixelSize.Height != frame.Height)
        {
            var previous = _bitmap;
            _bitmap = new WriteableBitmap(
                new PixelSize(frame.Width, frame.Height),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Opaque);
            previous?.Dispose();
            bitmapRecreated = true;
        }

        using (var fb = _bitmap.Lock())
        {
            var format = fb.Format == PixelFormat.Rgba8888
                ? FramePixelFormat.Rgba8888
                : FramePixelFormat.Bgra8888;
            frame.CopyTo(fb.Address, fb.RowBytes * fb.Size.Height, fb.RowBytes, format);
        }

        Interlocked.Increment(ref _framesRendered);
        BitmapUpdated?.Invoke(bitmapRecreated);
        return true;
    }

    /// <summary>Convenience overload of <see cref="UpdateBitmap(out bool)"/>.</summary>
    public bool UpdateBitmap() => UpdateBitmap(out _);

    private void DispatchCallback()
    {
        Interlocked.Exchange(ref _dispatchPending, 0);
        if (!_disposed)
            UpdateBitmap(out _);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _bitmap?.Dispose();
        _bitmap = null;
    }
}
