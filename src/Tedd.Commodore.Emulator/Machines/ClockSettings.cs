namespace Tedd.Commodore.Emulator.Machines;

/// <summary>
/// Video timing standard for the machine's VIC-II, system clock, and CIA Time-of-Day mains reference.
/// </summary>
public enum VideoStandard
{
    /// <summary>
    /// PAL-B (MOS 6569 / 8566): 0.985248 MHz system clock, 63 cycles x 312 lines (19,656 cycles/frame, ~50.125 Hz),
    /// 50 Hz CIA Time-of-Day input.
    /// </summary>
    Pal = 0,

    /// <summary>
    /// NTSC-M (MOS 6567R8 / 8564): 1.022727 MHz system clock, 65 cycles x 263 lines (17,095 cycles/frame, ~59.826 Hz),
    /// 60 Hz CIA Time-of-Day input.
    /// </summary>
    Ntsc = 1,
}

/// <summary>
/// Controls how a custom MHz frequency scales execution relative to the active PAL or NTSC system clock.
/// </summary>
public enum ClockScalingMode
{
    /// <summary>
    /// Only the active CPU scales to the target MHz frequency; VIC-II video refresh, SID audio pitch,
    /// CIA timers/TOD, and the 1541 drive remain at real-time PAL or NTSC timing.
    /// </summary>
    CpuOnly = 0,

    /// <summary>
    /// The entire machine (CPU, VIC-II, SID, CIAs, and 1541 drive) advances in 1:1 cycle lockstep,
    /// and host frame pacing scales proportionally to the target MHz frequency.
    /// </summary>
    WholeMachine = 1,
}
