/// GMBUS (PCH I2C engine for HDMI DDC), as i915's intel_gmbus.c drives it:
/// GMBUS0 pin select, GMBUS1 command (SW_RDY starts a cycle), GMBUS2 status,
/// GMBUS3 data (4 bytes per access), GMBUS5 2-byte index.  A transfer to an
/// address nobody answers completes with SATOER (NAK) and the bus idle, as on
/// hardware; an HDMI sink on DDC pin 11 (TC3) answers at 0x50 (EDID) and
/// 0x30 (segment pointer).
module FakeGpu.Gmbus

open FakeGpu.Regs

let GMBUS0 = 0xC5100
let GMBUS1 = 0xC5104
let GMBUS2 = 0xC5108
let GMBUS3 = 0xC510C
let private SW_CLR_INT = 1u <<< 31
let private SW_RDY = 1u <<< 30
let private CYCLE_INDEX = 2u <<< 25
let private CYCLE_STOP = 4u <<< 25
let private HW_WAIT_PHASE = 1u <<< 14
let private HW_RDY = 1u <<< 11
let private SATOER = 1u <<< 10
let private ACTIVE = 1u <<< 9

let isGmbus (reg: int) = reg = GMBUS1 || reg = GMBUS3

let private hdmiOnPin (g: Gpu) =
    match g.Ext with
    | Some k when k.Spec.Kind = "hdmi" && k.Connected && (g.U32 GMBUS0 &&& 0x1Fu) = g.ExtGmbusPin -> Some k
    | _ -> None

/// GMBUS1/GMBUS3 writes.
let write (g: Gpu) (reg: int) (v: uint32) =
    g.Put(reg, v)
    if reg = GMBUS3 then
        // Write data: the first dword precedes the command; later ones follow HW_RDY.
        if g.U32 GMBUS2 &&& ACTIVE <> 0u then
            g.Put(GMBUS2, ACTIVE ||| HW_RDY ||| HW_WAIT_PHASE)
            match hdmiOnPin g with
            | Some k -> Hdcp.ddcWriteData g k v      // continues an HDCP write cycle, if one is open
            | None -> ()
    elif v &&& SW_CLR_INT <> 0u then
        g.GmbusRead.Clear()
        g.Put(GMBUS2, 0u)
    elif v &&& SW_RDY <> 0u then
        let addr = int ((v >>> 1) &&& 0x7Fu)
        let count = int ((v >>> 16) &&& 0x1FFu)
        if v &&& CYCLE_STOP <> 0u && count = 0 then
            g.GmbusRead.Clear()
            g.Put(GMBUS2, 0u)                               // STOP: bus idle
        else
            match hdmiOnPin g with
            | Some k when addr = 0x54 && k.Spec.Scdc ->
                // SCDC (HDMI 2.0): write = offset byte then data; read from
                // the index (GMBUS1 15:8 on an index cycle) or the last offset.
                if v &&& 1u = 0u then
                    let d = g.U32 GMBUS3
                    let bytes = [| for i in 0 .. min 3 (count - 1) -> byte (d >>> (8 * i)) |]
                    if bytes.Length > 0 then
                        k.EdidOffset <- int bytes.[0]       // (SCDC offset shares the DDC cursor)
                        for i in 1 .. bytes.Length - 1 do Hdmi.scdcWrite g k (int bytes.[0] + i - 1) bytes.[i]
                    g.Put(GMBUS2, ACTIVE ||| HW_RDY ||| HW_WAIT_PHASE)
                else
                    if v &&& CYCLE_INDEX <> 0u then k.EdidOffset <- int ((v >>> 8) &&& 0xFFu)
                    g.GmbusRead.Clear()
                    for i in 0 .. count - 1 do g.GmbusRead.Enqueue(Hdmi.scdcRead g k ((k.EdidOffset + i) &&& 0xFF))
                    k.EdidOffset <- (k.EdidOffset + count) &&& 0xFF
                    g.Put(GMBUS2, ACTIVE ||| (if count > 0 then HW_RDY else HW_WAIT_PHASE))
            | Some k when addr = 0x3A ->
                // HDCP 1.4 receiver (DDC 0x74/0x75).  GMBUS0 AKSV_SELECT: the
                // hardware supplies the Aksv bytes (intel_gmbus_output_aksv).
                let index = if v &&& CYCLE_INDEX <> 0u then ValueSome(int ((v >>> 8) &&& 0xFFu)) else ValueNone
                if v &&& 1u = 0u then
                    Hdcp.ddcWriteBegin g k index count (g.U32 GMBUS0 &&& (1u <<< 11) <> 0u)
                    Hdcp.ddcWriteData g k (g.U32 GMBUS3)
                    g.Put(GMBUS2, ACTIVE ||| HW_RDY ||| HW_WAIT_PHASE)
                else
                    g.GmbusRead.Clear()
                    for b in Hdcp.ddcRead g k index count do g.GmbusRead.Enqueue b
                    g.Put(GMBUS2, ACTIVE ||| (if count > 0 then HW_RDY else HW_WAIT_PHASE))
            | Some k when addr = 0x50 || addr = 0x30 ->
                if v &&& 1u = 0u then
                    // Write: offset (0x50) or segment (0x30), low byte of GMBUS3.
                    let b0 = int (g.U32 GMBUS3 &&& 0xFFu)
                    if addr = 0x30 then k.EdidSegment <- b0 else k.EdidOffset <- b0
                    g.Put(GMBUS2, ACTIVE ||| HW_RDY ||| HW_WAIT_PHASE)
                else
                    if addr = 0x30 then g.Put(GMBUS2, SATOER)  // segment pointer is write-only
                    else
                        if v &&& CYCLE_INDEX <> 0u then k.EdidOffset <- int ((v >>> 8) &&& 0xFFu)
                        let edid = k.Spec.Edid
                        g.GmbusRead.Clear()
                        for i in 0 .. count - 1 do
                            let a = k.EdidSegment * 256 + k.EdidOffset + i
                            g.GmbusRead.Enqueue(if a < edid.Length then edid.[a] else 0xFFuy)
                        k.EdidOffset <- (k.EdidOffset + count) &&& 0xFF
                        k.EdidSegment <- 0
                        g.Put(GMBUS2, ACTIVE ||| (if count > 0 then HW_RDY else HW_WAIT_PHASE))
            | _ ->
                g.GmbusRead.Clear()
                g.Put(GMBUS2, SATOER)                       // NAK, bus idle

/// GMBUS3 read: next 4 bytes of the read cycle.
let readData (g: Gpu) =
    let mutable v = 0u
    for i in 0..3 do
        if g.GmbusRead.Count > 0 then v <- v ||| (uint32 (g.GmbusRead.Dequeue()) <<< (8 * i))
    if g.U32 GMBUS2 &&& ACTIVE <> 0u then
        g.Put(GMBUS2, ACTIVE ||| (if g.GmbusRead.Count > 0 then HW_RDY else HW_WAIT_PHASE))
    v
