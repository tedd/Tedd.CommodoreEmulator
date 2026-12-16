using Tedd.Commodore.Emulator.Machines;
using Tedd.Commodore.Hosting;

namespace Tedd.Commodore.Embedding;

/// <summary>Settings for an <see cref="EmbeddedEmulator"/>; everything has a usable default.</summary>
public sealed class EmbeddedEmulatorOptions
{
    /// <summary>
    /// Rate of the audio the host plays, in Hz; the SID is resampled to exactly this rate. Use the rate the audio
    /// device was opened with. Default 48000.
    /// </summary>
    public int SampleRate { get; set; } = 48000;

    /// <summary>Attach a 1541 drive as device 8 when the ROM set includes the 1541 DOS ROM. Default true.</summary>
    public bool AttachDrive { get; set; } = true;

    /// <summary>Physical key (W3C <c>KeyboardEvent.code</c>) to C64 key/joystick table; null = the default table for the machine.</summary>
    public KeyBindings? Bindings { get; set; }

    /// <summary>C128 only: start with the 40/80 DISPLAY key down, so it boots on the 80 column VDC screen.</summary>
    public bool Columns80 { get; set; }

    /// <summary>Queued audio beyond which incoming blocks are dropped (<see cref="AudioOutput.MaxLatencySeconds"/>). Default 0.15 s.</summary>
    public double AudioMaxLatencySeconds { get; set; } = 0.15;

    /// <summary>Silence put in front of audio that finds the queue empty (<see cref="AudioOutput.PrimeSeconds"/>). Default 0.06 s.</summary>
    public double AudioPrimeSeconds { get; set; } = 0.06;

    /// <summary>Video timing standard (PAL 0.985248 MHz or NTSC 1.022727 MHz). Default PAL.</summary>
    public VideoStandard VideoStandard { get; set; } = VideoStandard.Pal;

    /// <summary>When true, overrides the PAL/NTSC preset frequency with <see cref="CustomFrequencyMhz"/>.</summary>
    public bool UseCustomFrequency { get; set; }

    /// <summary>Optional custom frequency in MHz (finite positive double).</summary>
    public double? CustomFrequencyMhz { get; set; }

    /// <summary>Controls whether custom MHz scales only the active CPU or the whole machine. Default <see cref="ClockScalingMode.CpuOnly"/>.</summary>
    public ClockScalingMode ClockScalingMode { get; set; } = ClockScalingMode.CpuOnly;

    /// <summary>
    /// Optional modular video sink (for example <see cref="SurfaceVideoSink"/>, <c>AvaloniaVideoSink</c>,
    /// <c>VulkanVideoSink</c>, <c>OpenGLVideoSink</c>, <c>MauiVideoSink</c>, or a custom <see cref="IVideoSink"/>).
    /// When null, <see cref="EmbeddedEmulator"/> uses its built-in triple-buffered <see cref="EmbeddedEmulator.Video"/>.
    /// </summary>
    public IVideoSink? VideoSink { get; set; }

    /// <summary>
    /// Optional modular audio sink (for example <c>WaveOutAudioSink</c>, <c>NAudioWasapiAudioSink</c>,
    /// <c>SdlAudioSink</c>, or a custom <see cref="IAudioSink"/>).
    /// When set, the session's SID resampler uses <see cref="IAudioSink.SampleRate"/> instead of <see cref="SampleRate"/>.
    /// When null, <see cref="EmbeddedEmulator"/> uses its built-in pull/push ring buffer <see cref="EmbeddedEmulator.Audio"/>.
    /// </summary>
    public IAudioSink? AudioSink { get; set; }
}
