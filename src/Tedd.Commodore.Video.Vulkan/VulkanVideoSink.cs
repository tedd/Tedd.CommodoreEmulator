using System;
using System.Threading;
using Silk.NET.Vulkan;
using Tedd.Commodore.Embedding;
using Tedd.Commodore.Emulator.Video;
using Tedd.Commodore.Hosting;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace Tedd.Commodore.Video.Vulkan;

/// <summary>
/// <see cref="IVideoSink"/> for Vulkan via Silk.NET (<see cref="Vk"/>).
/// Triple-buffers frames on the emulation thread without touching Vulkan; the rendering thread acquires the latest
/// frame, writes it into a mapped staging buffer (or linear image), and records the layout-transition and
/// <c>vkCmdCopyBufferToImage</c> commands.
/// </summary>
public sealed class VulkanVideoSink : IVideoSink
{
    /// <summary>Maximum staging buffer size needed to hold any C64/C128 picture (768 x 272 x 4 bytes).</summary>
    public const int MaxStagingBufferSize = Vdc8563.FrameWidth * Vdc8563.FrameHeight * 4;

    private readonly VideoOutput _output = new();
    private int _width = VicII.VisibleArea.Width;
    private int _height = VicII.VisibleArea.Height;

    /// <summary>
    /// Creates a Vulkan video sink.
    /// </summary>
    /// <param name="pixelFormat">Pixel layout to write into the staging buffer (default <see cref="FramePixelFormat.Bgra8888"/>).</param>
    /// <param name="srgb">When true, <see cref="VulkanFormat"/> selects the sRGB variant for 8-bit color formats.</param>
    /// <param name="flipVertically">When true, writes the bottom row first.</param>
    public VulkanVideoSink(
        FramePixelFormat pixelFormat = FramePixelFormat.Bgra8888,
        bool srgb = false,
        bool flipVertically = false)
    {
        PixelFormat = pixelFormat;
        IsSrgb = srgb;
        FlipVertically = flipVertically;
    }

    /// <summary>Pixel format written into staging buffers.</summary>
    public FramePixelFormat PixelFormat { get; }

    /// <summary>Whether <see cref="VulkanFormat"/> uses sRGB.</summary>
    public bool IsSrgb { get; }

    /// <summary>Whether rows are written bottom-up.</summary>
    public bool FlipVertically { get; }

    /// <summary>Corresponding Vulkan <see cref="Format"/> for <see cref="PixelFormat"/> and <see cref="IsSrgb"/>.</summary>
    public Format VulkanFormat => GetVulkanFormat(PixelFormat, IsSrgb);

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

    /// <summary>Maps a <see cref="FramePixelFormat"/> to the corresponding Vulkan <see cref="Format"/>.</summary>
    public static Format GetVulkanFormat(FramePixelFormat format, bool srgb = false) => format switch
    {
        FramePixelFormat.Bgra8888 => srgb ? Format.B8G8R8A8Srgb : Format.B8G8R8A8Unorm,
        FramePixelFormat.Rgba8888 => srgb ? Format.R8G8B8A8Srgb : Format.R8G8B8A8Unorm,
        FramePixelFormat.Indexed8 => Format.R8Uint,
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    /// <summary>Minimum tightly-packed staging buffer size in bytes for the given dimensions and format.</summary>
    public static int GetRequiredStagingSize(int width, int height, FramePixelFormat format) =>
        checked(width * height * format.BytesPerPixel());

    /// <inheritdoc />
    public void PresentFrame(in VideoFrame frame)
    {
        _output.PresentFrame(in frame);
        FramePresented?.Invoke();
    }

    /// <summary>
    /// Acquires the newest frame if one arrived since the last call.
    /// <paramref name="sizeChanged"/> is true when the frame's dimensions differ from the previously acquired frame
    /// (meaning your <c>VkImage</c> should be recreated).
    /// </summary>
    public bool TryAcquire(out RawFrame frame, out bool sizeChanged)
    {
        sizeChanged = false;
        if (!_output.TryAcquire(out frame) || frame.IsEmpty)
            return false;

        int prevW = Volatile.Read(ref _width);
        int prevH = Volatile.Read(ref _height);
        sizeChanged = frame.Width != prevW || frame.Height != prevH;
        Volatile.Write(ref _width, frame.Width);
        Volatile.Write(ref _height, frame.Height);
        return true;
    }

    /// <summary>
    /// Acquires the newest frame and copies it into an already-mapped host-visible staging buffer.
    /// Returns true if a new frame was copied.
    /// </summary>
    public bool TryCopyToMappedBuffer(IntPtr mappedPointer, int mappedSizeBytes, out bool sizeChanged, int? rowPitch = null)
    {
        if (!TryAcquire(out var frame, out sizeChanged))
            return false;

        int pitch = rowPitch ?? frame.GetRowBytes(PixelFormat);
        frame.CopyTo(mappedPointer, mappedSizeBytes, pitch, PixelFormat, FlipVertically);
        return true;
    }

    /// <summary>
    /// Acquires the newest frame and copies it into a managed staging buffer span (useful for tests or CPU staging).
    /// </summary>
    public bool TryCopyToBuffer(Span<byte> destination, out bool sizeChanged, int? rowPitch = null)
    {
        if (!TryAcquire(out var frame, out sizeChanged))
            return false;

        int pitch = rowPitch ?? frame.GetRowBytes(PixelFormat);
        frame.CopyTo(destination, pitch, PixelFormat, FlipVertically);
        return true;
    }

    /// <summary>
    /// Maps <paramref name="stagingMemory"/>, copies the acquired frame into it, and unmaps it.
    /// For best performance, prefer keeping the staging buffer persistently mapped and calling
    /// <see cref="TryCopyToMappedBuffer"/>.
    /// </summary>
    public unsafe bool TryUploadToStagingMemory(
        Vk vk,
        Device device,
        DeviceMemory stagingMemory,
        ulong offset,
        ulong size,
        out bool sizeChanged,
        int? rowPitch = null)
    {
        if (vk is null) throw new ArgumentNullException(nameof(vk));
        if (!TryAcquire(out var frame, out sizeChanged))
            return false;

        void* mapped = null;
        var res = vk.MapMemory(device, stagingMemory, offset, size, 0, &mapped);
        if (res != Result.Success)
            throw new InvalidOperationException($"vkMapMemory failed: {res}");
        try
        {
            int pitch = rowPitch ?? frame.GetRowBytes(PixelFormat);
            int len = size > int.MaxValue ? int.MaxValue : (int)size;
            frame.CopyTo((IntPtr)mapped, len, pitch, PixelFormat, FlipVertically);
        }
        finally
        {
            vk.UnmapMemory(device, stagingMemory);
        }
        return true;
    }

    /// <summary>
    /// Records the pipeline barriers and <c>vkCmdCopyBufferToImage</c> needed to upload the current frame from
    /// <paramref name="stagingBuffer"/> into <paramref name="targetImage"/>.
    /// </summary>
    public unsafe void RecordUploadCommands(
        Vk vk,
        CommandBuffer commandBuffer,
        VkBuffer stagingBuffer,
        Image targetImage,
        ImageLayout currentLayout = ImageLayout.Undefined,
        ImageLayout finalLayout = ImageLayout.ShaderReadOnlyOptimal,
        ulong bufferOffset = 0,
        uint bufferRowLength = 0)
    {
        if (vk is null) throw new ArgumentNullException(nameof(vk));

        var range = new ImageSubresourceRange
        {
            AspectMask = ImageAspectFlags.ColorBit,
            BaseMipLevel = 0,
            LevelCount = 1,
            BaseArrayLayer = 0,
            LayerCount = 1,
        };

        var toTransfer = new ImageMemoryBarrier
        {
            SType = StructureType.ImageMemoryBarrier,
            OldLayout = currentLayout,
            NewLayout = ImageLayout.TransferDstOptimal,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = targetImage,
            SubresourceRange = range,
            SrcAccessMask = currentLayout == ImageLayout.ShaderReadOnlyOptimal ? AccessFlags.ShaderReadBit : AccessFlags.None,
            DstAccessMask = AccessFlags.TransferWriteBit,
        };

        vk.CmdPipelineBarrier(
            commandBuffer,
            currentLayout == ImageLayout.ShaderReadOnlyOptimal ? PipelineStageFlags.FragmentShaderBit : PipelineStageFlags.TopOfPipeBit,
            PipelineStageFlags.TransferBit,
            0,
            0, null,
            0, null,
            1, &toTransfer);

        var copyRegion = new BufferImageCopy
        {
            BufferOffset = bufferOffset,
            BufferRowLength = bufferRowLength,
            BufferImageHeight = 0,
            ImageSubresource = new ImageSubresourceLayers
            {
                AspectMask = ImageAspectFlags.ColorBit,
                MipLevel = 0,
                BaseArrayLayer = 0,
                LayerCount = 1,
            },
            ImageOffset = new Offset3D(0, 0, 0),
            ImageExtent = new Extent3D((uint)Width, (uint)Height, 1),
        };

        vk.CmdCopyBufferToImage(commandBuffer, stagingBuffer, targetImage, ImageLayout.TransferDstOptimal, 1, &copyRegion);

        var toFinal = new ImageMemoryBarrier
        {
            SType = StructureType.ImageMemoryBarrier,
            OldLayout = ImageLayout.TransferDstOptimal,
            NewLayout = finalLayout,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = targetImage,
            SubresourceRange = range,
            SrcAccessMask = AccessFlags.TransferWriteBit,
            DstAccessMask = finalLayout == ImageLayout.ShaderReadOnlyOptimal ? AccessFlags.ShaderReadBit : AccessFlags.MemoryReadBit,
        };

        vk.CmdPipelineBarrier(
            commandBuffer,
            PipelineStageFlags.TransferBit,
            finalLayout == ImageLayout.ShaderReadOnlyOptimal ? PipelineStageFlags.FragmentShaderBit : PipelineStageFlags.BottomOfPipeBit,
            0,
            0, null,
            0, null,
            1, &toFinal);
    }
}
