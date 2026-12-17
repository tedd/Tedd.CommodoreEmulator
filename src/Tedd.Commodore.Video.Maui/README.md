# Tedd.Commodore.Video.Maui

.NET MAUI GPU-backed `WriteableBitmap` video rendering target (`IVideoSink`) for [Tedd.Commodore](https://github.com/tedd/Tedd.Commodore), built on `Tedd.WriteableBitmap.Maui`.

## Quick start

```csharp
using Tedd.Commodore.Embedding;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Video.Maui;

var video = new MauiVideoSink();
writeableBitmapView.Source = video.Bitmap;

var c64 = new EmbeddedEmulator(RomSet.Load("roms"), new EmbeddedEmulatorOptions
{
    VideoSink = video,
});
c64.Start();
```
