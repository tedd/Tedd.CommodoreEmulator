# Tedd.Commodore.Audio.NAudio

NAudio audio output sinks (`NAudioWasapiAudioSink` and `NAudioWaveOutAudioSink`) implementing `IAudioSink` for [Tedd.CommodoreEmulator](https://github.com/tedd/Tedd.CommodoreEmulator).

## Quick start

```csharp
using Tedd.Commodore.Audio.NAudio;
using Tedd.Commodore.Embedding;
using Tedd.Commodore.Emulator.C64;

using var audio = NAudioWasapiAudioSink.TryCreate(sampleRate: 44100);
using var c64 = new EmbeddedEmulator(RomSet.Load("roms"), new EmbeddedEmulatorOptions
{
    AudioSink = audio,
});
c64.Start();
```
