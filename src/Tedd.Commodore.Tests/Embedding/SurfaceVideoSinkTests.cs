using System;
using System.Runtime.InteropServices;
using NUnit.Framework;
using Tedd.Commodore.Embedding;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.Video;
using Tedd.Commodore.Hosting;

namespace Tedd.Commodore.Tests.Embedding;

[TestFixture]
public class SurfaceVideoSinkTests
{
    private static VideoFrame MakeTestFrame(int width, int height, long frameNumber, VideoSource source = VideoSource.VicII)
    {
        var palette = source == VideoSource.Vdc ? Vdc8563.Palette : VicII.Palette;
        var pixels = new uint[width * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                pixels[y * width + x] = palette[(x + y) & 15];
            }
        }
        return new VideoFrame(pixels, frameNumber, source, width, height, 0, 0, width, height);
    }

    [Test]
    public void ByteArraySurface_WritesBgraRgbaAndIndexed8()
    {
        var frame = MakeTestFrame(16, 8, 1);

        // BGRA8888
        var bgra = new byte[16 * 8 * 4];
        SurfaceFrameInfo? lastInfo = null;
        var bgraSink = new SurfaceVideoSink(bgra, 16 * 4, FramePixelFormat.Bgra8888, onFrameWritten: i => lastInfo = i);
        bgraSink.PresentFrame(in frame);

        Assert.That(bgraSink.FramesWritten, Is.EqualTo(1));
        Assert.That(bgraSink.FramesSkipped, Is.EqualTo(0));
        Assert.That(lastInfo, Is.Not.Null);
        Assert.That(lastInfo!.Value.Width, Is.EqualTo(16));
        Assert.That(lastInfo.Value.Height, Is.EqualTo(8));
        Assert.That(lastInfo.Value.FrameNumber, Is.EqualTo(1));

        uint expected0 = VicII.Palette[0];
        Assert.That(bgra[0], Is.EqualTo((byte)(expected0 & 0xFF)));
        Assert.That(bgra[1], Is.EqualTo((byte)((expected0 >> 8) & 0xFF)));
        Assert.That(bgra[2], Is.EqualTo((byte)((expected0 >> 16) & 0xFF)));
        Assert.That(bgra[3], Is.EqualTo(0xFF));

        // RGBA8888
        var rgba = new byte[16 * 8 * 4];
        var rgbaSink = new SurfaceVideoSink(rgba, 16 * 4, FramePixelFormat.Rgba8888);
        rgbaSink.PresentFrame(in frame);
        uint expected1 = VicII.Palette[1];
        Assert.That(rgba[4], Is.EqualTo((byte)((expected1 >> 16) & 0xFF)));
        Assert.That(rgba[5], Is.EqualTo((byte)((expected1 >> 8) & 0xFF)));
        Assert.That(rgba[6], Is.EqualTo((byte)(expected1 & 0xFF)));
        Assert.That(rgba[7], Is.EqualTo(0xFF));

        // Indexed8 with vertical flip
        var indexed = new byte[16 * 8];
        var idxSink = new SurfaceVideoSink(indexed, 16, FramePixelFormat.Indexed8, flipVertically: true);
        idxSink.PresentFrame(in frame);
        // Bottom row (y=7) of source is written to row 0 of target
        Assert.That(indexed[0], Is.EqualTo((byte)((0 + 7) & 15)));
        Assert.That(indexed[1], Is.EqualTo((byte)((1 + 7) & 15)));
    }

    [Test]
    public void UintArraySurface_WritesPixelsWithStrideAndFlip()
    {
        var frame = MakeTestFrame(8, 4, 42);
        var buffer = new uint[12 * 4]; // stride 12 pixels
        var sink = new SurfaceVideoSink(buffer, pixelStride: 12, flipVertically: true);

        sink.PresentFrame(in frame);

        Assert.That(sink.FramesWritten, Is.EqualTo(1));
        Assert.That(sink.LastFrameNumber, Is.EqualTo(42));
        // Row 0 of target should be row 3 of source
        Assert.That(buffer[0], Is.EqualTo(VicII.Palette[3]));
        Assert.That(buffer[7], Is.EqualTo(VicII.Palette[(7 + 3) & 15]));
        // Padding pixels untouched
        Assert.That(buffer[8], Is.EqualTo(0u));
    }

    [Test]
    public void UnmanagedPointerSurface_CopiesCorrectly()
    {
        var frame = MakeTestFrame(8, 4, 7);
        int byteSize = 8 * 4 * 4;
        IntPtr ptr = Marshal.AllocHGlobal(byteSize);
        try
        {
            var sink = new SurfaceVideoSink(new SurfaceTarget(ptr, byteSize, 8 * 4, FramePixelFormat.Bgra8888));
            sink.PresentFrame(in frame);

            Assert.That(sink.FramesWritten, Is.EqualTo(1));
            uint firstPixel = unchecked((uint)Marshal.ReadInt32(ptr));
            Assert.That(firstPixel, Is.EqualTo(VicII.Palette[0]));
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    [Test]
    public void DynamicProvider_HandlesResizingAndSkipping()
    {
        byte[]? backing = null;
        int allocations = 0;

        var sink = new SurfaceVideoSink((w, h) =>
        {
            if (w == 0) return default;
            int needed = w * h * 4;
            if (backing is null || backing.Length < needed)
            {
                backing = new byte[needed];
                allocations++;
            }
            return new SurfaceTarget(backing, w * 4, FramePixelFormat.Bgra8888);
        });

        var pal = MakeTestFrame(384, 272, 1, VideoSource.VicII);
        var vdc = MakeTestFrame(768, 272, 2, VideoSource.Vdc);

        sink.PresentFrame(in pal);
        Assert.That(sink.Width, Is.EqualTo(384));
        Assert.That(sink.LastSource, Is.EqualTo(VideoSource.VicII));
        Assert.That(allocations, Is.EqualTo(1));

        sink.PresentFrame(in vdc);
        Assert.That(sink.Width, Is.EqualTo(768));
        Assert.That(sink.LastSource, Is.EqualTo(VideoSource.Vdc));
        Assert.That(allocations, Is.EqualTo(2));

        // Undersized static target skips instead of throwing
        var tiny = new SurfaceVideoSink(new byte[16], 16, FramePixelFormat.Bgra8888);
        tiny.PresentFrame(in pal);
        Assert.That(tiny.FramesWritten, Is.EqualTo(0));
        Assert.That(tiny.FramesSkipped, Is.EqualTo(1));
    }

    [Test]
    public void EmbeddedEmulatorOptions_PlugsCustomVideoAndAudioSinks()
    {
        var basic = new byte[8192];
        var kernal = new byte[8192];
        var chargen = new byte[4096];
        // Minimal reset vector -> $E000 with JMP $E000
        kernal[0x1FFC] = 0x00;
        kernal[0x1FFD] = 0xE0;
        kernal[0x0000] = 0x4C;
        kernal[0x0001] = 0x00;
        kernal[0x0002] = 0xE0;

        var bitmap = new uint[384 * 272];
        var videoSink = new SurfaceVideoSink(bitmap);
        var audioSink = new RecordingAudioSink(22050);

        using var emu = EmbeddedEmulator.CreateC64(basic, kernal, chargen, options: new EmbeddedEmulatorOptions
        {
            VideoSink = videoSink,
            AudioSink = audioSink,
            AttachDrive = false,
        });

        Assert.That(emu.VideoSink, Is.SameAs(videoSink));
        Assert.That(emu.AudioSink, Is.SameAs(audioSink));
        Assert.That(emu.SampleRate, Is.EqualTo(22050));

        emu.RunFrame();

        Assert.That(videoSink.FramesWritten, Is.EqualTo(1));
        Assert.That(videoSink.Width, Is.EqualTo(384));
        Assert.That(videoSink.Height, Is.EqualTo(272));
        Assert.That(audioSink.TotalSamples, Is.GreaterThan(0));
    }

    private sealed class RecordingAudioSink : IAudioSink
    {
        public RecordingAudioSink(int sampleRate) => SampleRate = sampleRate;
        public int SampleRate { get; }
        public long TotalSamples { get; private set; }
        public void Write(ReadOnlySpan<short> samples) => TotalSamples += samples.Length;
        public void Clear() { }
    }
}
