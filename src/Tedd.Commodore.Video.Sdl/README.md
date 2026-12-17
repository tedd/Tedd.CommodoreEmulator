# Tedd.Commodore.Video.Sdl

Cross-platform SDL2 streaming texture video sink (`IVideoSink`) for [Tedd.Commodore](https://github.com/tedd/Tedd.Commodore).

## Quick start

```csharp
using Tedd.Commodore.Embedding;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Video.Sdl;

var video = new SdlVideoSink();
using var c64 = new EmbeddedEmulator(RomSet.Load("roms"), new EmbeddedEmulatorOptions
{
    VideoSink = video,
});

// On the SDL render thread:
if (video.Acquire(out bool resized))
{
    if (resized) texture = video.CreateTexture(renderer);
    video.Upload(texture);
}
```
