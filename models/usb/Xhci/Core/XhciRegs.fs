/// xHCI 1.1 register map, TRB and context encodings (section numbers in the
/// comments are those of the xHCI specification, revision 1.1).
namespace FakeXhci

open System

/// What the PCI function needs from its host (QEMU, or a test bench).
type IXhciHost =
    /// false = the DMA did not complete (bad address): Host System Error
    abstract DmaRead : addr: uint64 * dst: byte[] * off: int * len: int -> bool
    abstract DmaWrite : addr: uint64 * src: byte[] * off: int * len: int -> bool
    /// MSI/MSI-X message
    abstract IrqRaise : vector: int -> unit
    /// INTx level
    abstract IrqSetLevel : bool -> unit
    /// true while the guest has MSI or MSI-X enabled
    abstract MsgIrqEnabled : unit -> bool

module Regs =
    // ---- BAR0 layout
    let BarSize = 0x4000UL
    let CapLength = 0x40
    let PortBase = 0x440
    let ExtCap = 0x800
    let RtsOff = 0x1000
    let DbOff = 0x2000
    let MsixTable = 0x3000
    let MsixPba = 0x3800

    // ---- PCI config space
    let CfgPm = 0x40
    let CfgSbrn = 0x60
    let CfgMsix = 0x70
    let CfgMsi = 0xC0

    // ---- USBCMD (5.4.1) / USBSTS (5.4.2)
    let CMD_RS, CMD_HCRST, CMD_INTE, CMD_HSEE = 1u, 2u, 4u, 8u
    let CMD_LHCRST, CMD_CSS, CMD_CRS, CMD_EWE = 0x80u, 0x100u, 0x200u, 0x400u
    let STS_HCH, STS_HSE, STS_EINT, STS_PCD, STS_SRE = 1u, 4u, 8u, 0x10u, 0x400u

    // ---- PORTSC (5.4.8)
    let PORT_CCS, PORT_PED, PORT_PR, PORT_PP, PORT_LWS = 1u, 2u, 0x10u, 0x200u, 0x10000u
    let PORT_CSC, PORT_PEC, PORT_WRC, PORT_OCC = 0x20000u, 0x40000u, 0x80000u, 0x100000u
    let PORT_PRC, PORT_PLC, PORT_CEC, PORT_WPR = 0x200000u, 0x400000u, 0x800000u, 0x80000000u
    let PORT_CHANGES = 0xFE0000u
    let PORT_WAKES = 0x0E000000u
    let PLS_U0, PLS_U3, PLS_DISABLED, PLS_RXDETECT, PLS_POLLING, PLS_RESUME = 0u, 3u, 4u, 5u, 7u, 15u

    // ---- TRB types (6.4.6)
    let TRB_NORMAL, TRB_SETUP, TRB_DATA, TRB_STATUS, TRB_ISOCH, TRB_LINK, TRB_EVDATA, TRB_NOOP = 1, 2, 3, 4, 5, 6, 7, 8
    let CR_ENABLE_SLOT, CR_DISABLE_SLOT, CR_ADDRESS, CR_CONFIG_EP, CR_EVAL_CTX = 9, 10, 11, 12, 13
    let CR_RESET_EP, CR_STOP_EP, CR_SET_DEQ, CR_RESET_DEV, CR_FORCE_HEADER, CR_NOOP = 14, 15, 16, 17, 22, 23
    let EV_TRANSFER, EV_COMMAND, EV_PORT, EV_HC, EV_MFWRAP = 32, 33, 34, 37, 39
    // control dword bits
    let TRB_C, TRB_TC, TRB_ISP, TRB_CH, TRB_IOC, TRB_IDT, TRB_BEI = 1u, 2u, 4u, 0x10u, 0x20u, 0x40u, 0x200u
    let TRB_SIA = 0x80000000u

    // ---- completion codes (6.4.5)
    let CC_SUCCESS, CC_BABBLE, CC_TRANSACTION, CC_TRB, CC_STALL = 1, 3, 4, 5, 6
    let CC_NO_SLOTS, CC_SLOT_DISABLED, CC_EP_DISABLED, CC_SHORT, CC_UNDERRUN, CC_OVERRUN = 9, 11, 12, 13, 14, 15
    let CC_PARAMETER, CC_CTX_STATE, CC_ER_FULL, CC_MISSED, CC_CMD_STOPPED, CC_STOPPED = 17, 19, 21, 23, 24, 26

    // ---- slot (6.2.2) and endpoint (6.2.3) states
    let SLOT_ENABLED, SLOT_DEFAULT, SLOT_ADDRESSED, SLOT_CONFIGURED = 0, 1, 2, 3
    let EP_DISABLED, EP_RUNNING, EP_HALTED, EP_STOPPED, EP_ERROR = 0, 1, 2, 3, 4

    let u16 (b: byte[]) o = uint16 b.[o] ||| (uint16 b.[o + 1] <<< 8)
    let u32 (b: byte[]) o = BitConverter.ToUInt32(b, o)
    let u64 (b: byte[]) o = BitConverter.ToUInt64(b, o)
    let put32 (b: byte[]) (o: int) (v: uint32) = BitConverter.TryWriteBytes(Span<byte>(b, o, 4), v) |> ignore
    let put64 (b: byte[]) (o: int) (v: uint64) = BitConverter.TryWriteBytes(Span<byte>(b, o, 8), v) |> ignore

[<Struct>]
type Trb =
    { Addr: uint64
      Param: uint64
      Status: uint32
      Ctrl: uint32 }
    member t.Type = int (t.Ctrl >>> 10) &&& 0x3f
    member t.Len = int (t.Status &&& 0x1FFFFu)
    member t.Intr = int (t.Status >>> 22)
    member t.Has(bit: uint32) = t.Ctrl &&& bit <> 0u
