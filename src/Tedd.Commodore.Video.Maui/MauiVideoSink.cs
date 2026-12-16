using System;
using System.Threading;
using Tedd.Commodore.Emulator.Video;
using Tedd.Commodore.Hosting;
using Tedd.Maui;

namespace Tedd.Commodore.Video.Maui;

/// <summary>
/// <see cref="IVideoSink"/> for .NET MAUI, on top of <see cref="Tedd.Maui.WriteableBitmap"/>: the emulator thread
/// leases one of the bitmap's native back buffers, writes the visible picture into it and publishes it, which
/// asks every attached <see cref="WriteableBitmapView"/> for one redraw. The view hands the buffer to Skia as a
/// texture and the GPU does the magnification with nearest-neighbor sampling.
/// </summary>
public sealed class MauiVideoSink : IVideoSink, IDisposable
{
    /// <summary>
    /// True when the platform's native pixel layout is the frame's own 0xAARRGGBB, so rows copy verbatim.
    /// Asked of the package rather than assumed, because the layout differs between Windows and mobile heads.
    /// </summary>
    private static readonly bool NativeMatchesFrame =
        WriteableBitmap.FromRgba(0x12, 0x34, 0x56, 0xFF) == 0xFF123456u;

    /// <summary>1 while the UI thread wants a frame; see <see cref="RequestFrame"/>.</summary>
    private int _frameWanted = 1;
    private readonly object _lock = new();
    private int _pendingWidth;
    private int _pendingHeight;
    private bool _disposed;

    public MauiVideoSink()
    {
        _pendingWidth = VicII.VisibleArea.Width;
        _pendingHeight = VicII.VisibleArea.Height;
        Bitmap = new WriteableBitmap(_pendingWidth, _pendingHeight);
    }

    /// <summary>The pixels, to be handed to a <see cref="WriteableBitmapView"/>'s Source.</summary>
    public WriteableBitmap Bitmap { get; private set; }

    public int Width => Bitmap.Width;
    public int Height => Bitmap.Height;

    /// <summary>True when incoming frames have a different size (e.g. PAL 384x272 vs NTSC 384x235 vs C128 VDC 768x272).</summary>
    public bool SizeChanged => _pendingWidth != Width || _pendingHeight != Height;

    /// <summary>Recreates <see cref="Bitmap"/> at the pending frame dimensions. Call from the UI thread.</summary>
    public WriteableBitmap RecreateBitmap()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var previous = Bitmap;
            Bitmap = new WriteableBitmap(_pendingWidth, _pendingHeight);
            previous.Dispose();
            Volatile.Write(ref _frameWanted, 1);
            return Bitmap;
        }
    }

    /// <summary>Frames received so far.</summary>
    public long FramesPresented { get; private set; }

    /// <summary>Of those, the ones actually put on screen; the rest arrived without a token and were dropped.</summary>
    public long FramesPublished { get; private set; }

    /// <summary>
    /// Signals that the UI thread is ready for another frame. Call from a UI timer so warp mode never outruns the compositor.
    /// </summary>
    public void RequestFrame() => Volatile.Write(ref _frameWanted, 1);

    /// <summary>Called on the emulator thread.</summary>
    public void PresentFrame(in VideoFrame frame)
    {
        FramesPresented++;
        _pendingWidth = frame.Width;
        _pendingHeight = frame.Height;
        if (frame.Width != Width || frame.Height != Height) return;
        if (Interlocked.Exchange(ref _frameWanted, 0) == 0) return;
        lock (_lock)
        {
            if (_disposed || frame.Width != Width || frame.Height != Height) return;
            // Non-blocking: a tick is dropped only while the GPU still holds every back buffer.
            if (!Bitmap.TryBeginWrite(out var write)) return;
            try
            {
                var destination = write.Pixels;
                int destinationStride = Bitmap.Stride / sizeof(uint);
                int width = Width;
                int height = Height;
                for (int y = 0; y < height; y++)
                {
                    var source = frame.Pixels.AsSpan((frame.VisibleY + y) * frame.FullWidth + frame.VisibleX, width);
                    var row = destination.Slice(y * destinationStride, width);
                    if (NativeMatchesFrame)
                    {
                        source.CopyTo(row);
                    }
                    else
                    {
                        for (int x = 0; x < width; x++)
                        {
                            uint p = source[x];
                            row[x] = WriteableBitmap.FromRgba((byte)(p >> 16), (byte)(p >> 8), (byte)p, 0xFF);
                        }
                    }
                }
            }
            finally
            {
                // Publishes the buffer as the newest frame and asks the view for one coalesced redraw.
                write.Dispose();
                FramesPublished++;
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            Bitmap.Dispose();
        }
    }
}
