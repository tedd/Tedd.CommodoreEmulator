using System;
using System.Threading;
using Silk.NET.SDL;
using SdlApi = Silk.NET.SDL.Sdl;
using Tedd.Commodore.Emulator.Video;
using Tedd.Commodore.Hosting;

namespace Tedd.Commodore.Video.Sdl;

/// <summary>Raised when an SDL2 video call returns an error.</summary>
public sealed class SdlVideoException : Exception
{
    public SdlVideoException(string operation, string? sdlError = null)
        : base($"{operation} failed: {sdlError ?? SdlApi.GetApi().GetErrorS()}") { }
}

/// <summary>
/// An <see cref="IVideoSink"/> that keeps the latest visible picture (0xAARRGGBB) ready for upload into a streaming
/// <c>SDL_PIXELFORMAT_ARGB8888</c> texture via Silk.NET.SDL. The picture is 384 x 272 for the VIC-II and 768 x 272
/// for the C128's VDC; the size travels with each frame and <see cref="Width"/>/<see cref="Height"/> follow the front
/// buffer, so the renderer recreates its texture when <see cref="Acquire"/> reports a size change.
/// </summary>
public sealed class SdlVideoSink : IVideoSink
{
    /// <summary>Width of the C64 picture in pixels (384).</summary>
    public static readonly int DefaultWidth = VicII.VisibleArea.Width;
    /// <summary>Height of the picture in pixels (272).</summary>
    public static readonly int DefaultHeight = VicII.VisibleArea.Height;
    /// <summary>The SDL pixel format the buffers are laid out in (<c>SDL_PIXELFORMAT_ARGB8888</c>).</summary>
    public static readonly uint PixelFormat = SdlApi.PixelformatArgb8888;

    private readonly object _lock = new();
    private uint[] _back = new uint[Vdc8563.FrameWidth * Vdc8563.FrameHeight];
    private uint[] _shared = new uint[Vdc8563.FrameWidth * Vdc8563.FrameHeight];
    private uint[] _front = new uint[Vdc8563.FrameWidth * Vdc8563.FrameHeight];
    private int _sharedWidth, _sharedHeight;
    private bool _hasNew;
    private bool _hasFront;
    private long _sharedFrame;
    private long _frontFrame;
    private long _received;
    private long _skipped;

    public SdlVideoSink()
    {
        Width = DefaultWidth;
        Height = DefaultHeight;
    }

    /// <summary>Width of the picture in the front buffer.</summary>
    public int Width { get; private set; }
    /// <summary>Height of the picture in the front buffer.</summary>
    public int Height { get; private set; }
    /// <summary>Bytes per row of the front buffer.</summary>
    public int Pitch => Width * sizeof(uint);

    /// <summary>Number of frames delivered by the emulator.</summary>
    public long FramesReceived => Interlocked.Read(ref _received);
    /// <summary>Frames that were replaced by a newer one before the renderer picked them up (warp mode, mostly).</summary>
    public long FramesSkipped => Interlocked.Read(ref _skipped);
    /// <summary>Emulator frame number of the picture currently in the front buffer.</summary>
    public long FrontFrameNumber => _frontFrame;
    /// <summary>True when a frame newer than the front buffer is waiting.</summary>
    public bool HasNewFrame
    {
        get { lock (_lock) return _hasNew; }
    }

    /// <inheritdoc />
    public void PresentFrame(in VideoFrame frame)
    {
        int needed = frame.Width * frame.Height;
        if (_back.Length < needed)
            _back = new uint[needed];
        frame.CopyVisible(_back);
        lock (_lock)
        {
            (_back, _shared) = (_shared, _back);
            _sharedFrame = frame.FrameNumber;
            _sharedWidth = frame.Width;
            _sharedHeight = frame.Height;
            if (_hasNew) Interlocked.Increment(ref _skipped);
            _hasNew = true;
        }
        Interlocked.Increment(ref _received);
    }

    /// <summary>
    /// Moves the newest waiting frame into the front buffer. Returns false when nothing new has arrived since the last
    /// call; <paramref name="sizeChanged"/> tells whether the picture size differs from the previous front buffer.
    /// Call from the rendering thread only.
    /// </summary>
    public bool Acquire(out bool sizeChanged)
    {
        sizeChanged = false;
        lock (_lock)
        {
            if (!_hasNew) return false;
            (_front, _shared) = (_shared, _front);
            _frontFrame = _sharedFrame;
            sizeChanged = _sharedWidth != Width || _sharedHeight != Height;
            Width = _sharedWidth;
            Height = _sharedHeight;
            _hasNew = false;
            _hasFront = true;
            return true;
        }
    }

    /// <summary>Uploads the front buffer (whatever <see cref="Acquire"/> last produced) into the SDL_Texture pointer.</summary>
    public unsafe void Upload(IntPtr texture)
    {
        var sdl = SdlApi.GetApi();
        fixed (uint* p = _front)
        {
            if (sdl.UpdateTexture((Texture*)texture, null, p, Pitch) != 0)
                throw new SdlVideoException("SDL_UpdateTexture", sdl.GetErrorS());
        }
    }

    /// <summary>
    /// Copies the front buffer (row-major 0xAARRGGBB, <see cref="Width"/> x <see cref="Height"/>) to
    /// <paramref name="destination"/>, e.g. for screenshots. Returns false if no frame has been acquired yet.
    /// </summary>
    public bool CopyFront(Span<uint> destination)
    {
        if (!_hasFront) return false;
        _front.AsSpan(0, Width * Height).CopyTo(destination);
        return true;
    }

    /// <summary>Creates a streaming SDL_Texture of the front buffer's current size from an SDL_Renderer pointer.</summary>
    public unsafe IntPtr CreateTexture(IntPtr renderer)
    {
        var sdl = SdlApi.GetApi();
        var texture = sdl.CreateTexture((Renderer*)renderer, PixelFormat, (int)TextureAccess.Streaming, Width, Height);
        if (texture == null)
            throw new SdlVideoException("SDL_CreateTexture", sdl.GetErrorS());
        return (IntPtr)texture;
    }
}
