using System;
using System.Threading;
using Silk.NET.OpenGL;
using Tedd.Commodore.Embedding;
using Tedd.Commodore.Emulator.Video;
using Tedd.Commodore.Hosting;

namespace Tedd.Commodore.Video.OpenGL;

/// <summary>
/// <see cref="IVideoSink"/> for OpenGL via Silk.NET (<see cref="GL"/>).
/// Triple-buffers frames on the emulation thread without touching OpenGL; the rendering thread calls
/// <see cref="Upload(GL, uint, out bool)"/> to push the newest frame into an OpenGL 2D texture via <c>glTexSubImage2D</c>
/// (automatically reallocating with <c>glTexImage2D</c> on first upload or when dimensions change).
/// </summary>
public sealed class OpenGLVideoSink : IVideoSink
{
    private readonly VideoOutput _output = new();
    private byte[] _uploadBuffer = new byte[Vdc8563.FrameWidth * Vdc8563.FrameHeight * 4];
    private int _textureWidth;
    private int _textureHeight;
    private int _width = VicII.VisibleArea.Width;
    private int _height = VicII.VisibleArea.Height;

    /// <summary>
    /// Creates an OpenGL video sink.
    /// </summary>
    /// <param name="pixelFormat">Pixel format to upload (default <see cref="FramePixelFormat.Rgba8888"/>).</param>
    /// <param name="flipVertically">When true (default), writes bottom-up rows matching standard OpenGL texture coordinates.</param>
    public OpenGLVideoSink(
        FramePixelFormat pixelFormat = FramePixelFormat.Rgba8888,
        bool flipVertically = true)
    {
        PixelFormat = pixelFormat;
        FlipVertically = flipVertically;
    }

    /// <summary>Pixel format uploaded to OpenGL.</summary>
    public FramePixelFormat PixelFormat { get; }

    /// <summary>Whether rows are written bottom-up for OpenGL textures.</summary>
    public bool FlipVertically { get; }

    /// <summary>Underlying triple-buffered <see cref="VideoOutput"/>.</summary>
    public VideoOutput Output => _output;

    /// <summary>Width of the last acquired frame in pixels.</summary>
    public int Width => Volatile.Read(ref _width);

    /// <summary>Height of the last acquired frame in pixels.</summary>
    public int Height => Volatile.Read(ref _height);

    /// <summary>Total frames delivered by the emulator.</summary>
    public long FramesPresented => _output.FramesPresented;

    /// <summary>Total frames acquired by the renderer.</summary>
    public long FramesAcquired => _output.FramesAcquired;

    /// <summary>Frames dropped before the renderer acquired them.</summary>
    public long FramesSkipped => _output.FramesSkipped;

    /// <summary>True when a newer frame is waiting.</summary>
    public bool HasNewFrame => _output.HasNewFrame;

    /// <summary>Raised on the emulation thread after each frame is published.</summary>
    public event Action? FramePresented;

    /// <summary>Returns the OpenGL internal format, upload pixel format, and pixel type for <paramref name="format"/>.</summary>
    public static (InternalFormat InternalFormat, PixelFormat GlFormat, PixelType GlType) GetGlFormats(FramePixelFormat format) => format switch
    {
        FramePixelFormat.Rgba8888 => (InternalFormat.Rgba8, global::Silk.NET.OpenGL.PixelFormat.Rgba, PixelType.UnsignedByte),
        FramePixelFormat.Bgra8888 => (InternalFormat.Rgba8, global::Silk.NET.OpenGL.PixelFormat.Bgra, PixelType.UnsignedByte),
        FramePixelFormat.Indexed8 => (InternalFormat.R8ui, global::Silk.NET.OpenGL.PixelFormat.RedInteger, PixelType.UnsignedByte),
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    /// <inheritdoc />
    public void PresentFrame(in VideoFrame frame)
    {
        _output.PresentFrame(in frame);
        FramePresented?.Invoke();
    }

    /// <summary>
    /// Creates an OpenGL 2D texture configured with nearest-neighbor filtering and clamp-to-edge wrapping.
    /// Call on the thread with an active OpenGL context.
    /// </summary>
    public uint CreateTexture(GL gl)
    {
        if (gl is null) throw new ArgumentNullException(nameof(gl));
        uint tex = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, tex);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.Nearest);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Nearest);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)GLEnum.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)GLEnum.ClampToEdge);
        gl.BindTexture(TextureTarget.Texture2D, 0);
        return tex;
    }

    /// <summary>
    /// Acquires the newest frame and copies it into <paramref name="destination"/> in <see cref="PixelFormat"/>.
    /// Useful for PBOs or custom upload paths.
    /// </summary>
    public bool TryCopyToBuffer(Span<byte> destination, out int width, out int height, out bool sizeChanged)
    {
        sizeChanged = false;
        if (!_output.TryAcquire(out var frame) || frame.IsEmpty)
        {
            width = Width;
            height = Height;
            return false;
        }

        int prevW = Volatile.Read(ref _width);
        int prevH = Volatile.Read(ref _height);
        sizeChanged = frame.Width != prevW || frame.Height != prevH;
        Volatile.Write(ref _width, frame.Width);
        Volatile.Write(ref _height, frame.Height);
        width = frame.Width;
        height = frame.Height;

        frame.CopyTo(destination, PixelFormat, FlipVertically);
        return true;
    }

    /// <summary>
    /// Acquires the newest frame and uploads it to <paramref name="textureId"/> on the active OpenGL context.
    /// Returns true if a new frame was uploaded; <paramref name="sizeChanged"/> is true when texture storage was allocated or resized.
    /// </summary>
    public unsafe bool Upload(GL gl, uint textureId, out bool sizeChanged)
    {
        if (gl is null) throw new ArgumentNullException(nameof(gl));
        sizeChanged = false;
        if (!_output.TryAcquire(out var frame) || frame.IsEmpty)
            return false;

        int required = frame.GetSizeInBytes(PixelFormat);
        if (_uploadBuffer.Length < required)
            _uploadBuffer = new byte[required];

        frame.CopyTo(_uploadBuffer.AsSpan(0, required), PixelFormat, FlipVertically);

        Volatile.Write(ref _width, frame.Width);
        Volatile.Write(ref _height, frame.Height);

        var (internalFormat, glFormat, glType) = GetGlFormats(PixelFormat);
        bool reallocate = frame.Width != _textureWidth || frame.Height != _textureHeight;
        sizeChanged = reallocate;

        gl.BindTexture(TextureTarget.Texture2D, textureId);
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, PixelFormat == FramePixelFormat.Indexed8 ? 1 : 4);
        fixed (byte* p = _uploadBuffer)
        {
            if (reallocate)
            {
                gl.TexImage2D(TextureTarget.Texture2D, 0, internalFormat, (uint)frame.Width, (uint)frame.Height, 0, glFormat, glType, p);
                _textureWidth = frame.Width;
                _textureHeight = frame.Height;
            }
            else
            {
                gl.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, (uint)frame.Width, (uint)frame.Height, glFormat, glType, p);
            }
        }
        return true;
    }

    /// <summary>Convenience overload of <see cref="Upload(GL, uint, out bool)"/>.</summary>
    public bool Upload(GL gl, uint textureId) => Upload(gl, textureId, out _);
}
