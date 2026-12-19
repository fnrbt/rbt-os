/// Cx0 PHYs (display 14, MTL): C10 on ports A/B, C20 on the Type-C ports.
/// i915 reaches every PHY register through the per-port message bus
/// (XELPDP_PORT_M2P_MSGBUS_CTL(port, lane), intel_cx0_phy.c): a register
/// write is a bus transaction that lands in the lane's register file when
/// i915 commits it.
///
/// Register layout: i915 display/intel_cx0_phy_regs.h. Bus transfers and
/// lane power transitions complete synchronously in the model.
module FakeGpu.Cx0

open FakeGpu.Regs

/// PLL programming of one port's PHY as i915 left it.
type Cx0Pll =
    /// C10: the 20 PLL bytes PHY_C10_VDR_PLL(0..19) (lane 0, 0xC00..0xC13).
    | C10Pll of byte[]
    /// C20: the active context's SRAM words (TX, CMN, MPLLA/MPLLB).
    | C20Ctx of uint16[]
    | NoPll

/// Lane register file key: port (0..8), lane (0..1), 16-bit PHY address.
let key (port: int) (lane: int) (addr: int) = (port <<< 20) ||| ((lane &&& 0xF) <<< 16) ||| (addr &&& 0xFFFF)

/// Fired after every committed PHY register write: g port lane addr value.
let onLaneCommit : (Gpu -> int -> int -> int -> byte -> unit) list ref = ref []

/// Current value of a PHY register (0 if never written).
let laneReg (g: Gpu) (port: int) (lane: int) (addr: int) : byte =
    match g.Cx0.TryGetValue(key port lane addr) with
    | true, v -> v
    | _ -> 0uy

/// Commit a PHY register write (message-bus write transaction) and run the hooks.
let commit (g: Gpu) (port: int) (lane: int) (addr: int) (v: byte) =
    g.Cx0.[key port lane addr] <- v
    for h in onLaneCommit.Value do h g port lane addr v

let private portBase port =
    if port < 2 then 0x64000 + port * 0x100 else 0x16F200 + (port - 3) * 0x200

let private bufCtl1 port = portBase port + (if port < 2 then 4 else 0)

let reset (g: Gpu) =
    g.Cx0.Clear()
    for port in 0 .. 6 do
        if Platform.isCx0 g.Desc port then
            g.Put(bufCtl1 port, (1u <<< 24) ||| I915_DDI_BUF_CTL_IS_IDLE_BIT)

let ddiEnable (g: Gpu) port enabled =
    let reg = bufCtl1 port
    let v = g.U32 reg &&& ~~~I915_DDI_BUF_CTL_IS_IDLE_BIT
    g.Put(reg, if enabled then v else v ||| I915_DDI_BUF_CTL_IS_IDLE_BIT)

let private message (g: Gpu) port lane reg (v: uint32) =
    let status = reg + 8
    // Reset the transport, never the already-programmed PHY. i915 issues
    // this reset even after a successful write (intel_cx0_bus_reset).
    if v &&& 0x8000u <> 0u then
        g.Put(reg, 0u)
        g.Put(status, 0u)
    else
        g.Put(reg, v &&& ~~~0x81000000u)
        if v &&& 0x80000000u <> 0u then
            let addr = int (v &&& 0xFFFu)
            match (v >>> 27) &&& 0xFu with
            | 1u -> commit g port lane addr (byte (v >>> 16)) // posted write: no ACK
            | 2u ->
                commit g port lane addr (byte (v >>> 16))
                g.Put(status, 0xA8000000u) // READY | WRITE_ACK
            | 3u ->
                g.Put(status, 0xA0000000u ||| (uint32 (laneReg g port lane addr) <<< 16))
            | _ -> g.Put(status, 0x80008000u) // READY | ERROR_SET

let write (g: Gpu) (reg: int) (v: uint32) =
    let port =
        if reg >= 0x64000 && reg < 0x64200 then (reg - 0x64000) / 0x100
        elif reg >= 0x16F200 && reg < 0x16FA00 then 3 + (reg - 0x16F200) / 0x200
        else -1
    if port < 0 then false
    else
        let offset = reg - portBase port
        if offset = 0x40 || offset = 0x44 then
            message g port ((offset - 0x40) / 4) reg v
            true
        elif offset = 0x48 || offset = 0x4C then
            g.Put(reg, g.U32 reg &&& ~~~(v &&& 0x80008000u)) // READY and ERROR_SET are W1C
            true
        elif reg = bufCtl1 port then
            // D2D link and TCSS power state follow request; SOC_READY and
            // PHY_IDLE reflect the PHY, not software's last write.
            let state = (v &&& 0x20000020u) >>> 1
            g.Put(reg, (v &&& ~~~0x11000090u) ||| state ||| (g.U32 reg &&& 0x01000080u))
            true
        elif reg = bufCtl1 port + 4 then
            // Current lane status follows PIPE_RESET; POWERDOWN_UPDATE
            // clears after the new power state is applied.
            g.Put(reg, (v &&& ~~~0x33000000u) ||| ((v &&& 0xC0000000u) >>> 2))
            true
        elif offset = (if port < 2 then 0xE0 else 0x60) then
            // Two lane PLL and reference clocks plus the TBT clock.
            g.Put(reg, (v &&& ~~~0x55040000u) ||| ((v &&& 0xAA080000u) >>> 1))
            true
        else false

/// PHY_C10_VDR_PLL(0) and the PLL byte count.
let C10_VDR_PLL0 = 0xC00
let C10_PLL_BYTES = 20

/// The PLL programming of `port`'s PHY.  C20 contexts arrive with the C20
/// SRAM model (indirect PHY_C20_WR/RD_ADDRESS/DATA); until then NoPll.
let pllState (g: Gpu) (port: int) : Cx0Pll =
    match Platform.phyOfPort g.Desc port with
    | Platform.C10 _ ->
        let b = Array.init C10_PLL_BYTES (fun i -> laneReg g port 0 (C10_VDR_PLL0 + i))
        if Array.forall ((=) 0uy) b then NoPll else C10Pll b
    | _ -> NoPll
