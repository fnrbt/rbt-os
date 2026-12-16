/// Cx0 PHYs (display 14, MTL): C10 on ports A/B, C20 on the Type-C ports.
/// i915 reaches every PHY register through the per-port message bus
/// (XELPDP_PORT_M2P_MSGBUS_CTL(port, lane), intel_cx0_phy.c): a register
/// write is a bus transaction that lands in the lane's register file when
/// i915 commits it.
///
/// This module is the shared state + API (agreed with G1, who builds the
/// link model on it): the lane register file, commit hooks and the PLL
/// state view.  The MMIO message-bus front end (M2P/P2M handshakes,
/// XELPDP_PORT_BUF_CTL1..2 power-state handshakes, PORT_CLOCK_CTL) lands
/// with the MTL display stage; until then `commit` is the only writer.
module FakeGpu.Cx0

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
