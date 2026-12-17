# Tedd.Commodore.Audio.Sdl

Cross-platform SDL2 audio output sink (`IAudioSink`) for [Tedd.Commodore](https://github.com/tedd/Tedd.Commodore).

## Quick start

```csharp
using Tedd.Commodore.Audio.Sdl;
using Tedd.Commodore.Embedding;
using Tedd.Commodore.Emulator.C64;

using var audio = SdlAudioSink.TryCreate(requestedSampleRate: 48000);
using var c64 = new EmbeddedEmulator(RomSet.Load("roms"), new EmbeddedEmulatorOptions
{
    AudioSink = audio,
});
c64.Start();
```
