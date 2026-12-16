# Tedd.Commodore.Video.OpenGL

OpenGL (`Silk.NET.OpenGL`) video rendering target (`IVideoSink`) for [Tedd.CommodoreEmulator](https://github.com/tedd/Tedd.CommodoreEmulator).

## Quick start

```csharp
using Tedd.Commodore.Embedding;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Video.OpenGL;

var video = new OpenGLVideoSink(FramePixelFormat.Rgba8888, flipVertically: true);
using var c64 = new EmbeddedEmulator(RomSet.Load("roms"), new EmbeddedEmulatorOptions
{
    VideoSink = video,
});

uint textureId = video.CreateTexture(gl);

// In your OpenGL render loop:
video.Upload(gl, textureId, out bool resized);
```
