using System;
using System.Runtime.InteropServices;
using NUnit.Framework;
using Silk.NET.OpenGL;
using Silk.NET.Vulkan;
using Tedd.Commodore.Embedding;
using Tedd.Commodore.Emulator.Video;
using Tedd.Commodore.Hosting;
using Tedd.Commodore.Video.Avalonia;
using Tedd.Commodore.Video.Maui;
using Tedd.Commodore.Video.OpenGL;
using Tedd.Commodore.Video.Sdl;
using Tedd.Commodore.Video.Vulkan;

namespace Tedd.Commodore.Tests.Video;

[TestFixture]
public class ModularVideoSinkTests
{
    private static VideoFrame MakeFrame(int width, int height, long number, VideoSource source = VideoSource.VicII)
    {
        var palette = source == VideoSource.Vdc ? Vdc8563.Palette : VicII.Palette;
        var pixels = new uint[width * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                pixels[y * width + x] = palette[(x + y) & 15];
        return new VideoFrame(pixels, number, source, width, height, 0, 0, width, height);
    }

    [Test]
    public void AvaloniaVideoSink_TripleBuffersAndTracksSkipCount()
    {
        using var sink = new AvaloniaVideoSink(autoDispatch: false);
        int notified = 0;
        sink.FramePresented += () => notified++;

        var f1 = MakeFrame(384, 272, 1);
        var f2 = MakeFrame(384, 272, 2);

        sink.PresentFrame(in f1);
        sink.PresentFrame(in f2);

        Assert.That(notified, Is.EqualTo(2));
        Assert.That(sink.FramesPresented, Is.EqualTo(2));
        Assert.That(sink.FramesSkipped, Is.EqualTo(1));
        Assert.That(sink.HasNewFrame, Is.True);
        Assert.That(sink.Output.TryAcquire(out var acquired), Is.True);
        Assert.That(acquired.FrameNumber, Is.EqualTo(2));
        Assert.That(sink.HasNewFrame, Is.False);
    }

    [Test]
    public void MauiVideoSink_GatesFramesAndDetectsSizeChange()
    {
        using var sink = new MauiVideoSink();
        Assert.That(sink.Width, Is.EqualTo(VicII.VisibleArea.Width));
        Assert.That(sink.Height, Is.EqualTo(VicII.VisibleArea.Height));
        Assert.That(sink.SizeChanged, Is.False);

        var pal = MakeFrame(384, 272, 1);
        sink.PresentFrame(in pal);
        Assert.That(sink.FramesPresented, Is.EqualTo(1));
        Assert.That(sink.FramesPublished, Is.EqualTo(1));

        // Without RequestFrame(), next frame is dropped cleanly
        sink.PresentFrame(in pal);
        Assert.That(sink.FramesPresented, Is.EqualTo(2));
        Assert.That(sink.FramesPublished, Is.EqualTo(1));

        // RequestFrame() grants another token
        sink.RequestFrame();
        sink.PresentFrame(in pal);
        Assert.That(sink.FramesPublished, Is.EqualTo(2));

        // Switch to VDC 768x272 triggers SizeChanged
        var vdc = MakeFrame(768, 272, 4, VideoSource.Vdc);
        sink.RequestFrame();
        sink.PresentFrame(in vdc);
        Assert.That(sink.SizeChanged, Is.True);

        sink.RecreateBitmap();
        Assert.That(sink.Width, Is.EqualTo(768));
        Assert.That(sink.Height, Is.EqualTo(272));
        Assert.That(sink.SizeChanged, Is.False);
    }

    [Test]
    public void VulkanVideoSink_FormatMappingAndStagingCopy()
    {
        Assert.That(VulkanVideoSink.GetVulkanFormat(FramePixelFormat.Bgra8888, false), Is.EqualTo(Format.B8G8R8A8Unorm));
        Assert.That(VulkanVideoSink.GetVulkanFormat(FramePixelFormat.Bgra8888, true), Is.EqualTo(Format.B8G8R8A8Srgb));
        Assert.That(VulkanVideoSink.GetVulkanFormat(FramePixelFormat.Rgba8888, false), Is.EqualTo(Format.R8G8B8A8Unorm));
        Assert.That(VulkanVideoSink.GetVulkanFormat(FramePixelFormat.Rgba8888, true), Is.EqualTo(Format.R8G8B8A8Srgb));
        Assert.That(VulkanVideoSink.GetVulkanFormat(FramePixelFormat.Indexed8, false), Is.EqualTo(Format.R8Uint));
        Assert.That(VulkanVideoSink.GetRequiredStagingSize(384, 272, FramePixelFormat.Bgra8888), Is.EqualTo(384 * 272 * 4));

        var sink = new VulkanVideoSink(FramePixelFormat.Bgra8888, srgb: true);
        Assert.That(sink.VulkanFormat, Is.EqualTo(Format.B8G8R8A8Srgb));

        var pal = MakeFrame(384, 272, 10);
        sink.PresentFrame(in pal);

        var staging = new byte[VulkanVideoSink.MaxStagingBufferSize];
        Assert.That(sink.TryCopyToBuffer(staging, out bool resized), Is.True);
        Assert.That(resized, Is.False);
        Assert.That(sink.Width, Is.EqualTo(384));
        Assert.That(sink.Height, Is.EqualTo(272));

        // Second acquire without a new frame returns false
        Assert.That(sink.TryCopyToBuffer(staging, out _), Is.False);

        // Mapped pointer copy + size change to VDC
        var vdc = MakeFrame(768, 272, 11, VideoSource.Vdc);
        sink.PresentFrame(in vdc);
        IntPtr ptr = Marshal.AllocHGlobal(VulkanVideoSink.MaxStagingBufferSize);
        try
        {
            Assert.That(sink.TryCopyToMappedBuffer(ptr, VulkanVideoSink.MaxStagingBufferSize, out bool vdcResized), Is.True);
            Assert.That(vdcResized, Is.True);
            Assert.That(sink.Width, Is.EqualTo(768));
            uint pixel0 = unchecked((uint)Marshal.ReadInt32(ptr));
            Assert.That(pixel0, Is.EqualTo(Vdc8563.Palette[0]));
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    [Test]
    public void OpenGLVideoSink_FormatMappingAndFlippedCopy()
    {
        var (rgbaInt, rgbaFmt, rgbaType) = OpenGLVideoSink.GetGlFormats(FramePixelFormat.Rgba8888);
        Assert.That(rgbaInt, Is.EqualTo(InternalFormat.Rgba8));
        Assert.That(rgbaFmt, Is.EqualTo(PixelFormat.Rgba));
        Assert.That(rgbaType, Is.EqualTo(PixelType.UnsignedByte));

        var (idxInt, idxFmt, _) = OpenGLVideoSink.GetGlFormats(FramePixelFormat.Indexed8);
        Assert.That(idxInt, Is.EqualTo(InternalFormat.R8ui));
        Assert.That(idxFmt, Is.EqualTo(PixelFormat.RedInteger));

        var sink = new OpenGLVideoSink(FramePixelFormat.Indexed8, flipVertically: true);
        var frame = MakeFrame(16, 8, 5);
        sink.PresentFrame(in frame);

        var buf = new byte[16 * 8];
        Assert.That(sink.TryCopyToBuffer(buf, out int w, out int h, out bool resized), Is.True);
        Assert.That(w, Is.EqualTo(16));
        Assert.That(h, Is.EqualTo(8));
        Assert.That(resized, Is.True); // initial default was 384x272
        // Because flipVertically is true, row 0 of buf is row 7 of source
        Assert.That(buf[0], Is.EqualTo((byte)7));
    }

    [Test]
    public void SdlVideoSink_AcquiresCopiesAndDetectsSizeChange()
    {
        var sink = new SdlVideoSink();
        var pal = MakeFrame(384, 272, 1);
        sink.PresentFrame(in pal);

        Assert.That(sink.HasNewFrame, Is.True);
        Assert.That(sink.Acquire(out bool resized), Is.True);
        Assert.That(resized, Is.False);
        Assert.That(sink.FrontFrameNumber, Is.EqualTo(1));

        var copy = new uint[384 * 272];
        Assert.That(sink.CopyFront(copy), Is.True);
        Assert.That(copy[0], Is.EqualTo(VicII.Palette[0]));

        var vdc = MakeFrame(768, 272, 2, VideoSource.Vdc);
        sink.PresentFrame(in vdc);
        Assert.That(sink.Acquire(out bool vdcResized), Is.True);
        Assert.That(vdcResized, Is.True);
        Assert.That(sink.Width, Is.EqualTo(768));
        Assert.That(sink.Pitch, Is.EqualTo(768 * 4));
    }
}
