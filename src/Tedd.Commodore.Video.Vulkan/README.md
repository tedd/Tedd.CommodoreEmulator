# Tedd.Commodore.Video.Vulkan

Vulkan (`Silk.NET.Vulkan`) video rendering target (`IVideoSink`) for [Tedd.CommodoreEmulator](https://github.com/tedd/Tedd.CommodoreEmulator).

## Quick start

```csharp
using Tedd.Commodore.Embedding;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Video.Vulkan;

var video = new VulkanVideoSink(FramePixelFormat.Bgra8888, srgb: false);
using var c64 = new EmbeddedEmulator(RomSet.Load("roms"), new EmbeddedEmulatorOptions
{
    VideoSink = video,
});

// In your Vulkan render loop:
if (video.TryCopyToMappedBuffer(stagingMappedPtr, VulkanVideoSink.MaxStagingBufferSize, out bool resized))
{
    if (resized)
        RecreateTargetImage(video.Width, video.Height, video.VulkanFormat);
    video.RecordUploadCommands(vk, commandBuffer, stagingBuffer, targetImage);
}
```
