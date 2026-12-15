using System;
using System.Collections.Generic;

namespace Tedd.Commodore.Assembler;

/// <summary>
/// Built-in virtual hardware include files accessible via <c>.include &lt;c64.inc&gt;</c>,
/// <c>.include &lt;c128.inc&gt;</c>, <c>.include &lt;vic2.inc&gt;</c>, <c>.include &lt;sid.inc&gt;</c>,
/// <c>.include &lt;cia.inc&gt;</c>, <c>.include &lt;kernal.inc&gt;</c>, <c>.include &lt;vdc.inc&gt;</c>,
/// and <c>.include &lt;mmu.inc&gt;</c>.
/// </summary>
public static class BuiltInIncludes
{
    private static readonly Dictionary<string, string> Files = new(StringComparer.OrdinalIgnoreCase)
    {
        ["vic2.inc"] = """
            ; VIC-II (6567/6569/8564/8566) Register Definitions
            .const VIC_BASE       = $D000
            .const VIC_SP0X       = $D000
            .const VIC_SP0Y       = $D001
            .const VIC_SP1X       = $D002
            .const VIC_SP1Y       = $D003
            .const VIC_SP2X       = $D004
            .const VIC_SP2Y       = $D005
            .const VIC_SP3X       = $D006
            .const VIC_SP3Y       = $D007
            .const VIC_SP4X       = $D008
            .const VIC_SP4Y       = $D009
            .const VIC_SP5X       = $D00A
            .const VIC_SP5Y       = $D00B
            .const VIC_SP6X       = $D00C
            .const VIC_SP6Y       = $D00D
            .const VIC_SP7X       = $D00E
            .const VIC_SP7Y       = $D00F
            .const VIC_MSIGX      = $D010
            .const VIC_CTRL1      = $D011
            .const VIC_RASTER     = $D012
            .const VIC_LPX        = $D013
            .const VIC_LPY        = $D014
            .const VIC_SPENA      = $D015
            .const VIC_CTRL2      = $D016
            .const VIC_YXPAND     = $D017
            .const VIC_MEMPTR     = $D018
            .const VIC_IRR        = $D019
            .const VIC_IMR        = $D01A
            .const VIC_SPBGPR     = $D01B
            .const VIC_SPMC       = $D01C
            .const VIC_XXPAND     = $D01D
            .const VIC_SPSPCL     = $D01E
            .const VIC_SPBGCL     = $D01F
            .const VIC_BORDER     = $D020
            .const VIC_BG0        = $D021
            .const VIC_BG1        = $D022
            .const VIC_BG2        = $D023
            .const VIC_BG3        = $D024
            .const VIC_SPMC0      = $D025
            .const VIC_SPMC1      = $D026
            .const VIC_SP0COL     = $D027
            .const VIC_SP1COL     = $D028
            .const VIC_SP2COL     = $D029
            .const VIC_SP3COL     = $D02A
            .const VIC_SP4COL     = $D02B
            .const VIC_SP5COL     = $D02C
            .const VIC_SP6COL     = $D02D
            .const VIC_SP7COL     = $D02E

            ; Standard C64/C128 Colors
            .const COLOR_BLACK      = 0
            .const COLOR_WHITE      = 1
            .const COLOR_RED        = 2
            .const COLOR_CYAN       = 3
            .const COLOR_PURPLE     = 4
            .const COLOR_GREEN      = 5
            .const COLOR_BLUE       = 6
            .const COLOR_YELLOW     = 7
            .const COLOR_ORANGE     = 8
            .const COLOR_BROWN      = 9
            .const COLOR_LIGHTRED   = 10
            .const COLOR_DARKGRAY   = 11
            .const COLOR_GRAY       = 12
            .const COLOR_LIGHTGREEN = 13
            .const COLOR_LIGHTBLUE  = 14
            .const COLOR_LIGHTGRAY  = 15
            """,

        ["sid.inc"] = """
            ; SID (6581/8580) Register Definitions
            .const SID_BASE       = $D400
            .const SID_V1_FREQLO  = $D400
            .const SID_V1_FREQHI  = $D401
            .const SID_V1_PWLO    = $D402
            .const SID_V1_PWHI    = $D403
            .const SID_V1_CTRL    = $D404
            .const SID_V1_AD      = $D405
            .const SID_V1_SR      = $D406
            .const SID_V2_FREQLO  = $D407
            .const SID_V2_FREQHI  = $D408
            .const SID_V2_PWLO    = $D409
            .const SID_V2_PWHI    = $D40A
            .const SID_V2_CTRL    = $D40B
            .const SID_V2_AD      = $D40C
            .const SID_V2_SR      = $D40D
            .const SID_V3_FREQLO  = $D40E
            .const SID_V3_FREQHI  = $D40F
            .const SID_V3_PWLO    = $D410
            .const SID_V3_PWHI    = $D411
            .const SID_V3_CTRL    = $D412
            .const SID_V3_AD      = $D413
            .const SID_V3_SR      = $D414
            .const SID_FCLO       = $D415
            .const SID_FCHI       = $D416
            .const SID_RESFILT    = $D417
            .const SID_MODVOL     = $D418
            .const SID_POTX       = $D419
            .const SID_POTY       = $D41A
            .const SID_OSC3       = $D41B
            .const SID_ENV3       = $D41C
            """,

        ["cia.inc"] = """
            ; CIA1 ($DC00) & CIA2 ($DD00) Register Definitions
            .const CIA1_BASE      = $DC00
            .const CIA1_PRA       = $DC00
            .const CIA1_PRB       = $DC01
            .const CIA1_DDRA      = $DC02
            .const CIA1_DDRB      = $DC03
            .const CIA1_TALO      = $DC04
            .const CIA1_TAHI      = $DC05
            .const CIA1_TBLO      = $DC06
            .const CIA1_TBHI      = $DC07
            .const CIA1_TOD10TH   = $DC08
            .const CIA1_TODSEC    = $DC09
            .const CIA1_TODMIN    = $DC0A
            .const CIA1_TODHR     = $DC0B
            .const CIA1_SDR       = $DC0C
            .const CIA1_ICR       = $DC0D
            .const CIA1_CRA       = $DC0E
            .const CIA1_CRB       = $DC0F

            .const CIA2_BASE      = $DD00
            .const CIA2_PRA       = $DD00
            .const CIA2_PRB       = $DD01
            .const CIA2_DDRA      = $DD02
            .const CIA2_DDRB      = $DD03
            .const CIA2_TALO      = $DD04
            .const CIA2_TAHI      = $DD05
            .const CIA2_TBLO      = $DD06
            .const CIA2_TBHI      = $DD07
            .const CIA2_TOD10TH   = $DD08
            .const CIA2_TODSEC    = $DD09
            .const CIA2_TODMIN    = $DD0A
            .const CIA2_TODHR     = $DD0B
            .const CIA2_SDR       = $DD0C
            .const CIA2_ICR       = $DD0D
            .const CIA2_CRA       = $DD0E
            .const CIA2_CRB       = $DD0F
            """,

        ["kernal.inc"] = """
            ; Commodore KERNAL Jump Table
            .const KERNAL_SCINIT  = $FF81
            .const KERNAL_IOINIT  = $FF84
            .const KERNAL_RAMTAS  = $FF87
            .const KERNAL_RESTOR  = $FF8A
            .const KERNAL_VECTOR  = $FF8D
            .const KERNAL_SETMSG  = $FF90
            .const KERNAL_SECOND  = $FF93
            .const KERNAL_TKSA    = $FF96
            .const KERNAL_MEMTOP  = $FF99
            .const KERNAL_MEMBOT  = $FF9C
            .const KERNAL_SCNKEY  = $FF9F
            .const KERNAL_SETTMO  = $FFA2
            .const KERNAL_ACPTR   = $FFA5
            .const KERNAL_CIOUT   = $FFA8
            .const KERNAL_UNTLK   = $FFAB
            .const KERNAL_UNLSN   = $FFAE
            .const KERNAL_LISTEN  = $FFB1
            .const KERNAL_TALK    = $FFB4
            .const KERNAL_READST  = $FFB7
            .const KERNAL_SETLFS  = $FFBA
            .const KERNAL_SETNAM  = $FFBD
            .const KERNAL_OPEN    = $FFC0
            .const KERNAL_CLOSE   = $FFC3
            .const KERNAL_CHKIN   = $FFC6
            .const KERNAL_CHKOUT  = $FFC9
            .const KERNAL_CLRCHN  = $FFCC
            .const KERNAL_CHRIN   = $FFCF
            .const KERNAL_CHROUT  = $FFD2
            .const KERNAL_LOAD    = $FFD5
            .const KERNAL_SAVE    = $FFD8
            .const KERNAL_SETTIM  = $FFDB
            .const KERNAL_RDTIM   = $FFDE
            .const KERNAL_STOP    = $FFE1
            .const KERNAL_GETIN   = $FFE4
            .const KERNAL_CLALL   = $FFE7
            .const KERNAL_UDTIM   = $FFEA
            .const KERNAL_SCREEN  = $FFED
            .const KERNAL_PLOT    = $FFF0
            .const KERNAL_IOBASE  = $FFF3
            """,

        ["mmu.inc"] = """
            ; Commodore 128 MMU 8722 Registers
            .const MMU_CR         = $D500
            .const MMU_PCRA       = $D501
            .const MMU_PCRB       = $D502
            .const MMU_PCRC       = $D503
            .const MMU_PCRD       = $D504
            .const MMU_MCR        = $D505
            .const MMU_RCR        = $D506
            .const MMU_P0L        = $D507
            .const MMU_P0H        = $D508
            .const MMU_P1L        = $D509
            .const MMU_P1H        = $D50A
            .const MMU_VER        = $D50B

            ; Fast MMU window in all configurations ($FF00-$FF04)
            .const MMU_FF_CR      = $FF00
            .const MMU_FF_LCRA    = $FF01
            .const MMU_FF_LCRB    = $FF02
            .const MMU_FF_LCRC    = $FF03
            .const MMU_FF_LCRD    = $FF04
            """,

        ["vdc.inc"] = """
            ; Commodore 128 VDC 8563 Registers
            .const VDC_ADDR       = $D600
            .const VDC_DATA       = $D601
            .const VDC_UPDATE_HI  = 18
            .const VDC_UPDATE_LO  = 19
            .const VDC_ATTR_HI    = 20
            .const VDC_ATTR_LO    = 21
            .const VDC_WORD_COUNT = 30
            .const VDC_RW_DATA    = 31
            """,

        ["c64.inc"] = """
            ; Commodore 64 Hardware & Memory Map
            .include <vic2.inc>
            .include <sid.inc>
            .include <cia.inc>
            .include <kernal.inc>

            .const CPU_DDR        = $0000
            .const CPU_PORT       = $0001
            .const SCREEN_RAM     = $0400
            .const BASIC_START    = $0801
            .const COLOR_RAM      = $D800
            .const IRQ_VEC        = $0314
            .const NMI_VEC        = $0318
            .const HW_NMI_VEC     = $FFFA
            .const HW_RESET_VEC   = $FFFC
            .const HW_IRQ_VEC     = $FFFE
            """,

        ["c128.inc"] = """
            ; Commodore 128 Hardware & Memory Map
            .include <vic2.inc>
            .include <sid.inc>
            .include <cia.inc>
            .include <kernal.inc>
            .include <mmu.inc>
            .include <vdc.inc>

            .const CPU_DDR        = $0000
            .const CPU_PORT       = $0001
            .const VIC_KEY        = $D02F
            .const VIC_CLK        = $D030
            .const SCREEN_RAM     = $0400
            .const BASIC_START    = $1C01
            .const COLOR_RAM      = $D800
            .const IRQ_VEC        = $0314
            .const NMI_VEC        = $0318
            .const KERNAL_SWAPPER = $FF5F
            .const KERNAL_SETBNK  = $FF68
            .const KERNAL_JSRFAR  = $FF6E
            .const KERNAL_JMPFAR  = $FF71
            .const KERNAL_INDFET  = $FF74
            .const KERNAL_INDSTA  = $FF77
            .const KERNAL_INDCMP  = $FF7A
            .const KERNAL_PRIMM   = $FF7D
            """,
    };

    /// <summary>Attempts to retrieve a built-in hardware include by name (e.g. <c>c64.inc</c>).</summary>
    public static bool TryGet(string name, out string content) => Files.TryGetValue(name, out content!);

    /// <summary>Names of all built-in virtual include files.</summary>
    public static IReadOnlyCollection<string> Names => Files.Keys;
}
