module BtHogp

// ============================================================================
// Tier 3 Disposable Worker: `bt-hogp` (64 KiB Heap / 16 KiB Stack)
// ============================================================================
// BLE ATT/GATT (CID 0x0004) + HID-over-GATT (HOGP) mouse & keyboard worker.
//   - Capabilities held: ONLY scoped `BtAclPipe(conn_handle)` + `Input/1`!
//   - IMPOSSIBLE BY CONSTRUCTION to touch AudioOut/1, Mic/1, disk, net, HCI
//     link keys, or another device's `conn_handle`.
//   - Zero-copy off-heap `OwnedBuf` ATT notification decoding; dies in O(1) on
//     disconnect releasing all held keys and all OwnedBufs via heap cleaners!
// ============================================================================

type HogpEvent =
    | KeyEdge of usageCode: int * pressed: bool
    | MouseMove of buttons: int * dx: int * dy: int * wheel: int

type HogpError =
    | PacketTooShort
    | WrongChannel of cid: int
    | UnsupportedAttOpcode of opcode: int
    | UnknownReportHandle of handle: int

// Exclusive capability bundle wired into `bt-hogp` at spawn time (NO other caps!).
type HogpWorker = {
    BoundConnHandle: int
    KeyboardReportHandle: int
    MouseReportHandle: int
    EmitInput: HogpEvent -> unit
    HeldKeys: bool[] // 256 HID usages; automatically released on disconnect/exit
    mutable PrevMods: int
    mutable Active: bool
    mutable ReportsProcessed: int64
}

let createWorker (connHandle: int) (kbdHandle: int) (mouseHandle: int) (emitInput: HogpEvent -> unit) : HogpWorker =
    { BoundConnHandle = connHandle &&& 0x0FFF
      KeyboardReportHandle = kbdHandle
      MouseReportHandle = mouseHandle
      EmitInput = emitInput
      HeldKeys = Array.zeroCreate<bool> 256
      PrevMods = 0
      Active = true
      ReportsProcessed = 0L }

let private emitKey (w: HogpWorker) (code: int) (down: bool) =
    if code >= 0 && code < 256 && w.HeldKeys.[code] <> down then
        w.HeldKeys.[code] <- down
        w.EmitInput (KeyEdge (code, down))

/// Process one incoming ACL packet directly from off-heap `OwnedBuf` (0 copies!):
/// Layout: [0..3] HCI ACL hdr, [4..5] L2CAP len, [6..7] L2CAP CID (0x0004 = ATT),
///         [8] ATT opcode (0x1B = Handle Value Notification), [9..10] attr handle,
///         [11..] HID boot keyboard (8 B) or boot mouse (3-4 B) report!
let processAclOwned (w: HogpWorker) (pkt: OwnedBuf.OwnedBuf) : Result<int, HogpError> =
    if not w.Active || not (OwnedBuf.isAlive pkt) then Error PacketTooShort
    elif int (OwnedBuf.length pkt) < 11 then Error PacketTooShort
    else
        let l2capLen = OwnedBuf.rd16 pkt 4<bytes>
        let cid = OwnedBuf.rd16 pkt 6<bytes>
        if cid <> BtWire.l2capCidAtt then Error (WrongChannel cid)
        elif 8 + l2capLen > int (OwnedBuf.length pkt) || l2capLen < 3 then Error PacketTooShort
        else
            let attOp = OwnedBuf.rd8 pkt 8<bytes>
            if attOp <> 0x1B then Error (UnsupportedAttOpcode attOp)
            else
                let attrHandle = OwnedBuf.rd16 pkt 9<bytes>
                let reportLen = l2capLen - 3
                if attrHandle = w.KeyboardReportHandle && reportLen >= 8 then
                    let mods = OwnedBuf.rd8 pkt 11<bytes>
                    let changed = mods ^^^ w.PrevMods
                    for bit = 0 to 7 do
                        if (changed &&& (1 <<< bit)) <> 0 then
                            emitKey w (0xE0 + bit) ((mods &&& (1 <<< bit)) <> 0)
                    w.PrevMods <- mods
                    let cur = Array.zeroCreate<bool> 256
                    for i = 0 to 5 do
                        let k = OwnedBuf.rd8 pkt ((13 + i) * 1<bytes>)
                        if k >= 4 && k < 256 then cur.[k] <- true
                    // Release keys no longer held, then press newly pressed keys
                    for k = 4 to 0xDF do
                        if w.HeldKeys.[k] && not cur.[k] then emitKey w k false
                    for k = 4 to 0xDF do
                        if cur.[k] && not w.HeldKeys.[k] then emitKey w k true
                    w.ReportsProcessed <- w.ReportsProcessed + 1L
                    OwnedBuf.markBoundary ()
                    Ok 1
                elif attrHandle = w.MouseReportHandle && reportLen >= 3 then
                    let btns = OwnedBuf.rd8 pkt 11<bytes> &&& 0x1F
                    let s8 v = if v >= 128 then v - 256 else v
                    let dx = s8 (OwnedBuf.rd8 pkt 12<bytes>)
                    let dy = s8 (OwnedBuf.rd8 pkt 13<bytes>)
                    let wheel = if reportLen >= 4 then s8 (OwnedBuf.rd8 pkt 14<bytes>) else 0
                    w.EmitInput (MouseMove (btns, dx, dy, wheel))
                    w.ReportsProcessed <- w.ReportsProcessed + 1L
                    OwnedBuf.markBoundary ()
                    Ok 1
                else
                    Error (UnknownReportHandle attrHandle)

/// Release every held key and deactivate on disconnect/exit (O(1) teardown).
let teardown (w: HogpWorker) : unit =
    w.Active <- false
    for k = 0 to 255 do
        if w.HeldKeys.[k] then
            w.HeldKeys.[k] <- false
            w.EmitInput (KeyEdge (k, false))
    w.PrevMods <- 0
    OwnedBuf.markBoundary ()
