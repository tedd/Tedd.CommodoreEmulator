# Tedd.Commodore.Video.Avalonia

Avalonia UI video rendering target (`IVideoSink`) and ready-to-use `CommodoreView` control for [Tedd.Commodore](https://github.com/tedd/Tedd.Commodore).

## Quick start

```csharp
using Tedd.Commodore.Embedding;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Video.Avalonia;

var video = new AvaloniaVideoSink(autoDispatch: true);
var c64 = new EmbeddedEmulator(RomSet.Load("roms"), new EmbeddedEmulatorOptions
{
    VideoSink = video,
});

var view = new CommodoreView
{
    Sink = video,
    Emulator = c64,
};
c64.Start();
```
