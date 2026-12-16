#!/usr/bin/env python3
# uac_xhci_patch.py OS_DIR : track A's add-on to track W's class-driver
# interface in OS_DIR/xhci.fs (run after uvc_xhci_patch.py; to be merged into
# it).  Exact-string patcher, every anchor asserted.
#
# Adds request op 16 ISO_OUT (isochronous OUT, e.g. USB audio playback):
#   +8 unit (slot<<8 | dci of an iso OUT endpoint, EP type 1)
#   +16 TD count (1..32), +24 TD stride in the data buf, +32 data buf,
#   +56 offset in the data buf, +64 lengths/results buf: one i64 per TD.
#   On submit the client writes each TD's byte length (1..Max ESIT) into the
#   results buf (a TD may also be 0 bytes: an empty frame); on completion
#   the driver overwrites it with actual | cc<<32, like ISO_IN.  The data of
#   TD i starts at offset + i * stride.
import sys, pathlib

p = pathlib.Path(sys.argv[1]) / "xhci.fs"
s = p.read_text()


def sub(old, new, count=1):
    global s
    n = s.count(old)
    assert n == count, f"anchor found {n}x (want {count}): {old[:70]!r}"
    s = s.replace(old, new)


assert "usbClassRing" in s, "run uvc_xhci_patch.py first"
assert "usbClsIsoOut" not in s, "already patched"

# both iso ops own a results buf reference
sub("""    let r = ptrRead64 (p + 64)
    if ptrRead64 p = 14 && r <> 0 then""", """    let r = ptrRead64 (p + 64)
    let isoOp = ptrRead64 p
    if (isoOp = 14 || isoOp = 16) && r <> 0 then""")
sub("""    if ptrRead64 p = 14 then ptrWrite64 (p + 64) 0
    usbClsDone m status""", """    let isoOp = ptrRead64 p
    if isoOp = 14 || isoOp = 16 then ptrWrite64 (p + 64) 0
    usbClsDone m status""")

# per-TD length: ISO_IN uses the fixed TD length at +24, ISO_OUT the length
# the client wrote into the TD's results slot
sub("""// ISO TD finished: record actual | cc<<32; the request completes after its last TD
let usbClsIsoTd (e: int) (m: int) (cc: int) (resid: int) =
    let p = msgPayload m
    let td = usbCeTd.[e]
    let len = ptrRead64 (p + 24)
""", """// Byte length of TD td of an iso request (ISO_OUT: the client's per-TD length)
let usbClsIsoTdLen (p: int) (td: int) =
    if ptrRead64 p = 16 then
        let q = bufAt (ptrRead64 (p + 64)) (td * 8) 8
        if q <> 0 then ptrRead64 q &&& 0xFFFFFFFF else 0
    else ptrRead64 (p + 24)

// ISO TD finished: record actual | cc<<32; the request completes after its last TD
let usbClsIsoTd (e: int) (m: int) (cc: int) (resid: int) =
    let p = msgPayload m
    let td = usbCeTd.[e]
    let len = usbClsIsoTdLen p td
""")
sub("""        if ptrRead64 p = 14 then usbClsIsoTd e m cc resid""",
    """        let xop = ptrRead64 p
        if xop = 14 || xop = 16 then usbClsIsoTd e m cc resid""")

# the OUT request itself
sub("""let usbClsStop (m: int) (slot: int) (dci: int) =""", """// ISO_OUT: N TDs, TD i = lens[i] bytes at offset + i * stride (track A)
let usbClsIsoOutLensOk (res: int) (n: int) (esit: int) (stride: int) =
    let mutable ok = 1
    let mutable i = 0
    while i < n do
        let q = bufAt res (i * 8) 8
        let l = if q <> 0 then ptrRead64 q else -1
        if l < 0 || l > esit || l > stride then ok <- 0
        i <- i + 1
    ok

let usbClsIsoOut (m: int) (slot: int) (dci: int) =
    let p = msgPayload m
    let n = ptrRead64 (p + 16)
    let stride = ptrRead64 (p + 24)
    let buf = ptrRead64 (p + 32)
    let off = ptrRead64 (p + 56)
    let res = ptrRead64 (p + 64)
    let mp = usbClsEpMp.[slot * 32 + dci]
    let esit = (mp &&& 0x7FF) * (((mp >>> 11) &&& 3) + 1)
    let okBuf = bufValid buf = 1 && bufValid res = 1 && off >= 0 && n >= 1 && n <= 32 && off + n * stride <= bufCap buf && n * 8 <= bufCap res
    let a0 = if okBuf then bufAddr buf + off else 0
    // no TD may cross a 64 KiB boundary
    let cross = if stride <= 0 || 0x10000 % stride <> 0 || a0 % stride <> 0 then 1 else 0
    let lensOk = if a0 <> 0 && cross = 0 then usbClsIsoOutLensOk res n esit stride else 0
    if a0 = 0 || cross = 1 || lensOk = 0 || (dci &&& 1) <> 0 || usbClsEpTy.[slot * 32 + dci] <> 1 || usbClsEpReady slot dci = 0 then usbClsReject m USB_EBADREQ
    elif usbCePush slot dci m n < 0 then usbClsReject m USB_EAGAIN
    else
        bufRetain buf
        bufRetain res
        let mutable i = 0
        while i < n do
            usbClsIsoTrb slot dci (a0 + i * stride) (ptrRead64 (bufAt res (i * 8) 8)) (mp &&& 0x7FF)
            i <- i + 1
        xhciRingDoorbell slot dci

let usbClsStop (m: int) (slot: int) (dci: int) =""")
sub("""    elif op = 14 then usbClsIso m slot dci
""", """    elif op = 14 then usbClsIso m slot dci
    elif op = 16 then usbClsIsoOut m slot dci
""")

p.write_text(s)
print("uac_xhci_patch: ISO_OUT (op 16) added")
