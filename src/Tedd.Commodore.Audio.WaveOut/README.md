# Tedd.Commodore.Audio.WaveOut

Zero-dependency Windows WinMM (`winmm.dll`) WaveOut audio output sink (`IAudioSink`) for [Tedd.CommodoreEmulator](https://github.com/tedd/Tedd.CommodoreEmulator).

## Quick start

```csharp
using Tedd.Commodore.Audio.WaveOut;
using Tedd.Commodore.Embedding;
using Tedd.Commodore.Emulator.C64;

using var audio = WaveOutAudioSink.TryCreate(sampleRate: 44100);
using var c64 = new EmbeddedEmulator(RomSet.Load("roms"), new EmbeddedEmulatorOptions
{
    AudioSink = audio,
});
c64.Start();
```
