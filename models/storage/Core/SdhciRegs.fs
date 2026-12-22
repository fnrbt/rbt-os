/// SD Host Controller Simplified Specification v3.00 register map, bit fields,
/// ADMA2 descriptor constants, and PCI configuration offsets for a standard
/// PCIe SDHCI host controller (class 0x080501).
namespace FakeStorage

/// SDHCI 3.0 MMIO register offsets within BAR0 (4 KiB).
module SdhciReg =
    let SDMA_ADDR       = 0x00 // 32-bit SDMA System Address / Argument 2
    let BLOCK_SIZE      = 0x04 // 16-bit Block Size (bits 11:0) + SDMA Boundary (bits 14:12)
    let BLOCK_COUNT     = 0x06 // 16-bit Block Count
    let ARGUMENT        = 0x08 // 32-bit Argument 1
    let TRANSFER_MODE   = 0x0C // 16-bit Transfer Mode
    let COMMAND         = 0x0E // 16-bit Command
    let RESPONSE0       = 0x10 // 32-bit Response[31:0]   (spec bits [39:8] for R2)
    let RESPONSE1       = 0x14 // 32-bit Response[63:32]  (spec bits [71:40] for R2)
    let RESPONSE2       = 0x18 // 32-bit Response[95:64]  (spec bits [103:72] for R2)
    let RESPONSE3       = 0x1C // 32-bit Response[127:96] (spec bits [135:104] for R2)
    let BUFFER_DATA     = 0x20 // 32-bit Buffer Data Port (PIO FIFO)
    let PRESENT_STATE   = 0x24 // 32-bit Present State (RO)
    let HOST_CTRL1      = 0x28 // 8-bit Host Control 1
    let POWER_CTRL      = 0x29 // 8-bit Power Control
    let BLOCK_GAP_CTRL  = 0x2A // 8-bit Block Gap Control
    let WAKEUP_CTRL     = 0x2B // 8-bit Wakeup Control
    let CLOCK_CTRL      = 0x2C // 16-bit Clock Control
    let TIMEOUT_CTRL    = 0x2E // 8-bit Timeout Control
    let SW_RESET        = 0x2F // 8-bit Software Reset
    let INT_STATUS      = 0x30 // 16-bit Normal Interrupt Status (W1C except bit 15)
    let ERR_INT_STATUS  = 0x32 // 16-bit Error Interrupt Status (W1C)
    let INT_ENABLE      = 0x34 // 16-bit Normal Interrupt Status Enable
    let ERR_INT_ENABLE  = 0x36 // 16-bit Error Interrupt Status Enable
    let INT_SIGNAL_EN   = 0x38 // 16-bit Normal Interrupt Signal Enable
    let ERR_SIGNAL_EN   = 0x3A // 16-bit Error Interrupt Signal Enable
    let AUTO_CMD_ERR    = 0x3C // 16-bit Auto CMD Error Status
    let HOST_CTRL2      = 0x3E // 16-bit Host Control 2
    let CAPABILITIES0   = 0x40 // 32-bit Capabilities 0 (RO)
    let CAPABILITIES1   = 0x44 // 32-bit Capabilities 1 (RO)
    let MAX_CURRENT     = 0x48 // 32-bit Maximum Current Capabilities (RO)
    let MAX_CURRENT1    = 0x4C // 32-bit Maximum Current Capabilities High (RO)
    let FORCE_AUTO_CMD  = 0x50 // 16-bit Force Event for Auto CMD Error Status (WO)
    let FORCE_ERR_INT   = 0x52 // 16-bit Force Event for Error Interrupt Status (WO)
    let ADMA_ERR_STATUS = 0x54 // 8-bit ADMA Error Status
    let ADMA_ADDR_LO    = 0x58 // 32-bit ADMA System Address [31:0]
    let ADMA_ADDR_HI    = 0x5C // 32-bit ADMA System Address [63:32]
    let PRESET_INIT     = 0x60 // 16-bit Preset Value for Initialization (RO)
    let PRESET_DS       = 0x62 // 16-bit Preset Value for Default Speed (RO)
    let PRESET_HS       = 0x64 // 16-bit Preset Value for High Speed (RO)
    let PRESET_SDR12    = 0x66 // 16-bit Preset Value for SDR12 (RO)
    let PRESET_SDR25    = 0x68 // 16-bit Preset Value for SDR25 (RO)
    let PRESET_SDR50    = 0x6A // 16-bit Preset Value for SDR50 (RO)
    let PRESET_SDR104   = 0x6C // 16-bit Preset Value for SDR104 (RO)
    let PRESET_DDR50    = 0x6E // 16-bit Preset Value for DDR50 (RO)
    let SHARED_BUS_CTRL = 0xE0 // 32-bit Shared Bus Control
    let SLOT_INT_STATUS = 0xFC // 16-bit Slot Interrupt Status (RO)
    let HOST_VERSION    = 0xFE // 16-bit Host Controller Version (RO)

    let BAR_SIZE        = 0x1000 // 4 KiB BAR0

/// Transfer Mode register (0x0C) bit masks.
module SdhciTrns =
    let DMA             = 0x0001us
    let BLK_CNT_EN      = 0x0002us
    let AUTO_CMD_MASK   = 0x000Cus
    let AUTO_CMD12      = 0x0004us
    let AUTO_CMD23      = 0x0008us
    let READ            = 0x0010us
    let MULTI           = 0x0020us

/// Command register (0x0E) bit masks and response type encodings.
module SdhciCmd =
    let RESP_NONE       = 0x0000us
    let RESP_LONG       = 0x0001us // 136-bit (R2)
    let RESP_SHORT      = 0x0002us // 48-bit (R1, R3, R6, R7)
    let RESP_SHORT_BUSY = 0x0003us // 48-bit with DAT0 busy (R1b)
    let RESP_MASK       = 0x0003us
    let CRC_CHECK       = 0x0008us
    let INDEX_CHECK     = 0x0010us
    let DATA_PRESENT    = 0x0020us
    let TYPE_MASK       = 0x00C0us
    let TYPE_NORMAL     = 0x0000us
    let TYPE_SUSPEND    = 0x0040us
    let TYPE_RESUME     = 0x0080us
    let TYPE_ABORT      = 0x00C0us

    let inline make (index: int) (flags: uint16) : uint16 =
        uint16 ((index &&& 0x3F) <<< 8) ||| (flags &&& 0xFFus)

    let inline indexOf (cmdReg: uint16) : int =
        int ((cmdReg >>> 8) &&& 0x3Fus)

/// Present State register (0x24) bit masks.
module SdhciState =
    let CMD_INHIBIT     = 0x00000001u
    let DATA_INHIBIT    = 0x00000002u
    let DAT_ACTIVE      = 0x00000004u
    let DOING_WRITE     = 0x00000100u
    let DOING_READ      = 0x00000200u
    let SPACE_AVAILABLE = 0x00000400u // Buffer Write Enable
    let DATA_AVAILABLE  = 0x00000800u // Buffer Read Enable
    let CARD_PRESENT    = 0x00010000u // Card Inserted
    let CARD_STABLE     = 0x00020000u // Card State Stable
    let CD_PIN_LEVEL    = 0x00040000u // Card Detect Pin Level (1 = present)
    let WRITE_PROTECT   = 0x00080000u // WP Switch Pin Level (1 = unlocked / writable)
    let DAT_LVL_MASK    = 0x00F00000u // DAT[3:0] line levels
    let CMD_LVL         = 0x01000000u // CMD line level

/// Host Control 1 register (0x28) bit masks.
module SdhciHostCtrl =
    let LED             = 0x01uy
    let BUS_4BIT        = 0x02uy
    let HISPD           = 0x04uy
    let DMA_MASK        = 0x18uy
    let DMA_SDMA        = 0x00uy
    let DMA_ADMA1       = 0x08uy
    let DMA_ADMA32      = 0x10uy
    let DMA_ADMA64      = 0x18uy
    let BUS_8BIT        = 0x20uy
    let CD_TEST_LVL     = 0x40uy
    let CD_TEST_SEL     = 0x80uy

/// Host Control 2 register (0x3E) bit masks.
module SdhciHostCtrl2 =
    let UHS_MASK        = 0x0007us
    let VDD_180         = 0x0008us
    let DRV_TYPE_MASK   = 0x0030us
    let EXEC_TUNING     = 0x0040us
    let TUNED_CLK       = 0x0080us
    let ASYNC_INT_EN    = 0x4000us
    let PRESET_VAL_EN   = 0x8000us

/// Power Control register (0x29) bit masks.
module SdhciPower =
    let ON              = 0x01uy
    let VDD_180         = 0x0Auy
    let VDD_300         = 0x0Cuy
    let VDD_330         = 0x0Euy
    let VDD_MASK        = 0x0Euy

/// Clock Control register (0x2C) bit masks.
module SdhciClock =
    let INT_EN          = 0x0001us
    let INT_STABLE      = 0x0002us
    let CARD_EN         = 0x0004us
    let PROG_CLKS       = 0x0020us
    let DIV_HI_SHIFT    = 6
    let DIV_LO_SHIFT    = 8

/// Software Reset register (0x2F) bit masks.
module SdhciReset =
    let ALL             = 0x01uy
    let CMD             = 0x02uy
    let DATA            = 0x04uy

/// Normal Interrupt Status / Enable / Signal Enable (0x30 / 0x34 / 0x38) bit masks.
module SdhciInt =
    let RESPONSE        = 0x0001us // Command Complete
    let DATA_END        = 0x0002us // Transfer Complete
    let BLOCK_GAP       = 0x0004us // Block Gap Event
    let DMA_END         = 0x0008us // DMA Interrupt
    let SPACE_AVAIL     = 0x0010us // Buffer Write Ready
    let DATA_AVAIL      = 0x0020us // Buffer Read Ready
    let CARD_INSERT     = 0x0040us // Card Insertion
    let CARD_REMOVE     = 0x0080us // Card Removal
    let CARD_INT        = 0x0100us // Card Interrupt
    let RETUNE          = 0x1000us // Re-Tuning Event
    let ERROR           = 0x8000us // Error Interrupt (RO summary in INT_STATUS)
    let NORMAL_RW_MASK  = 0x7FFFus

/// Error Interrupt Status / Enable / Signal Enable (0x32 / 0x36 / 0x3A) bit masks.
module SdhciErr =
    let CMD_TIMEOUT     = 0x0001us
    let CMD_CRC         = 0x0002us
    let CMD_END_BIT     = 0x0004us
    let CMD_INDEX       = 0x0008us
    let DATA_TIMEOUT    = 0x0010us
    let DATA_CRC        = 0x0020us
    let DATA_END_BIT    = 0x0040us
    let BUS_POWER       = 0x0080us
    let AUTO_CMD        = 0x0100us
    let ADMA            = 0x0200us
    let TUNING          = 0x0400us
    let ALL_MASK        = 0x07FFus

/// Auto CMD Error Status register (0x3C) bit masks.
module SdhciAutoCmdErr =
    let NOT_EXEC        = 0x0001us
    let TIMEOUT         = 0x0002us
    let CRC             = 0x0004us
    let END_BIT         = 0x0008us
    let INDEX           = 0x0010us
    let NOT_ISSUED      = 0x0080us

/// Capabilities 0 register (0x40) bit masks.
module SdhciCap0 =
    let TOUT_CLK_UNIT_MHZ = 0x00000080u
    let MAX_BLOCK_512     = 0x00000000u
    let MAX_BLOCK_1024    = 0x00010000u
    let MAX_BLOCK_2048    = 0x00020000u
    let ADMA2_SUPPORT     = 0x00080000u
    let HISPD_SUPPORT     = 0x00200000u
    let SDMA_SUPPORT      = 0x00400000u
    let SUSPEND_SUPPORT   = 0x00800000u
    let VDD_330           = 0x01000000u
    let VDD_300           = 0x02000000u
    let VDD_180           = 0x04000000u
    let SYSBUS_64BIT      = 0x10000000u
    let ASYNC_INTR        = 0x20000000u
    let SLOT_REMOVABLE    = 0x00000000u
    let SLOT_EMBEDDED     = 0x40000000u

/// Capabilities 1 register (0x44) bit masks.
module SdhciCap1 =
    let SDR50             = 0x00000001u
    let SDR104            = 0x00000002u
    let DDR50             = 0x00000004u
    let DRIVER_A          = 0x00000010u
    let DRIVER_C          = 0x00000020u
    let DRIVER_D          = 0x00000040u

/// ADMA Error Status register (0x54) constants.
module SdhciAdmaErr =
    let ST_STOP           = 0x00uy
    let ST_FDS            = 0x01uy // Fetch Descriptor
    let ST_TFR            = 0x03uy // Transfer Data
    let LEN_MISMATCH      = 0x04uy

/// ADMA2 descriptor attribute bit masks.
module Adma2Attr =
    let VALID             = 0x0001us
    let END               = 0x0002us
    let INT               = 0x0004us
    let ACT_MASK          = 0x0030us
    let ACT_NOP           = 0x0000us
    let ACT_RSV           = 0x0010us
    let ACT_TRAN          = 0x0020us
    let ACT_LINK          = 0x0030us
    let DESC32_SIZE       = 8
    let DESC64_SIZE       = 12 // SDHCI v3.0 64-bit ADMA2 descriptor (2B attr + 2B len + 8B addr)

/// Host Controller Version register (0xFE) constants.
module SdhciVersion =
    let SPEC_100          = 0x00uy
    let SPEC_200          = 0x01uy
    let SPEC_300          = 0x02uy

/// PCI Configuration Space offsets used by SDHCI PCI controllers.
module PciCfg =
    let VENDOR_ID         = 0x00
    let DEVICE_ID         = 0x02
    let COMMAND           = 0x04
    let STATUS            = 0x06
    let REV_CLASS         = 0x08
    let HEADER_TYPE       = 0x0E
    let BAR0              = 0x10
    let SUBSYS_VENDOR     = 0x2C
    let SUBSYS_ID         = 0x2E
    let CAP_PTR           = 0x34
    let INT_LINE          = 0x3C
    let INT_PIN           = 0x3D
    let SLOT_INFO         = 0x40 // SDHCI PCI slot info: bits 6:4 count-1, bits 2:0 first BAR
    let PM_CAP            = 0x80
    let MSI_CAP           = 0x90

    let CMD_MEM_SPACE     = 0x0002us
    let CMD_BUS_MASTER    = 0x0004us
    let CMD_INTX_DISABLE  = 0x0400us
    let STATUS_INT        = 0x0008us
    let STATUS_CAP_LIST   = 0x0010us

    /// Standard SDHCI PCI class code: Base 0x08, Sub 0x05, ProgIF 0x01 (DMA capable).
    let SDHCI_CLASS_CODE  = 0x080501u
