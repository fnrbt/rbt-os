[<AutoOpen>]
module HvGpu

// ============================================================================
// virtio-gpu 2D backend proc for VMM guests (track H). Device 16; controlq
// q0, cursorq q1; one scanout; VIRTIO_GPU_F_EDID.
//
// The guest's resources live in host memory owned by this proc (page
// allocator, bounded in total). TRANSFER_TO_HOST_2D copies rows out of the
// guest's backing pages, bounds-checked against guest RAM and the declared
// backing. RESOURCE_FLUSH of the scanout resource copies only the damaged
// rect (plus the cursor) into one of 3 out-of-heap bufs and presents it to
// the compositor (comp_proto.fs, SURF_PRESENT with damage). A buf is written
// only while this proc holds its only reference (bufRefs = 1); a buf that
// missed frames gets their damage too (per-buf dirty box).
// Everything the guest sends is hostile: ids, rects, offsets, entry counts.
// ============================================================================

let VGPU_ST_PAGES = 4
let VGPU_RES_MAX = 64
let VGPU_RES_SZ = 128
let VGPU_STG_PAGES = 33            // request staging: header + 8192 backing entries
let VGPU_MAX_ENTS = 8192
let VGPU_HOST_LIMIT = 96 * 1048576 // all resources together
let VGPU_MAX_DIM = 4096

// state block
let GS_CTRLQ = 0x000
let GS_CURQ = 0x040
let GS_SCANRES = 0x100        // scanout resource id (0 = disabled)
let GS_SCANX = 0x108
let GS_SCANY = 0x110
let GS_SCANW = 0x118
let GS_SCANH = 0x120
let GS_DISPW = 0x128          // display size offered to the guest
let GS_DISPH = 0x130
let GS_CURRES = 0x138         // cursor resource (0 = none)
let GS_CURX = 0x140
let GS_CURY = 0x148
let GS_HOTX = 0x150
let GS_HOTY = 0x158
let GS_HOSTBYTES = 0x160
let GS_SID = 0x168            // compositor surface (-1 none)
let GS_SURFW = 0x170
let GS_SURFH = 0x178
let GS_SERIAL = 0x180         // last CONFIGURE serial honoured
let GS_PENDSER = 0x188        // CONFIGURE serial waiting for the guest's re-mode
let GS_PRESENTS = 0x190
let GS_BOS = 0x1A0            // 3 x (buf, dirty x0 y0 x1 y1) = 3 x 40
let GS_OLDCUR = 0x220         // last drawn cursor box x0 y0 x1 y1
let GS_RESP = 0x800           // response buffer (up to 0x500)
let GS_RES = 0x1000           // resource table (VGPU_RES_MAX x VGPU_RES_SZ)
// resource entry
let GR_ID = 0
let GR_FMT = 8
let GR_W = 16
let GR_H = 24
let GR_MEM = 32
let GR_PAGES = 40
let GR_ENTS = 48              // backing: n x (gpa, len, start offset)
let GR_NENTS = 56
let GR_ENTPAGES = 64
let GR_BTOTAL = 72            // backing total bytes

// commands / responses
let VG_GET_DISPLAY_INFO = 0x0100
let VG_RES_CREATE_2D = 0x0101
let VG_RES_UNREF = 0x0102
let VG_SET_SCANOUT = 0x0103
let VG_RES_FLUSH = 0x0104
let VG_XFER_TO_HOST_2D = 0x0105
let VG_ATTACH_BACKING = 0x0106
let VG_DETACH_BACKING = 0x0107
let VG_GET_EDID = 0x010A
let VG_UPDATE_CURSOR = 0x0300
let VG_MOVE_CURSOR = 0x0301
let VG_OK_NODATA = 0x1100
let VG_OK_DISPLAY_INFO = 0x1101
let VG_OK_EDID = 0x1104
let VG_ERR_UNSPEC = 0x1200
let VG_ERR_OOM = 0x1201
let VG_ERR_SCANOUT = 0x1202
let VG_ERR_RESOURCE = 0x1203
let VG_ERR_PARAM = 0x1205

let vgRes (st: int) (i: int) = st + GS_RES + i * VGPU_RES_SZ

let vgFind (st: int) (id: int) : int =
    let mutable r = 0
    if id <> 0 then
        let mutable i = 0
        while i < VGPU_RES_MAX && r = 0 do
            let e = vgRes st i
            if ptrRead64 (e + GR_ID) = id then r <- e
            i <- i + 1
    r

// 1 if the format is one of the 8 32-bpp formats virtio-gpu defines
let vgFmtOk (f: int) =
    if f = 1 || f = 2 || f = 3 || f = 4 || f = 67 || f = 68 || f = 121 || f = 134 then 1 else 0

let vgFreePages (a: int) (n: int) =
    let mutable i = 0
    while i < n do
        pageFree (a + i * 4096)
        i <- i + 1

let vgDetach (e: int) =
    if ptrRead64 (e + GR_ENTS) <> 0 then vgFreePages (ptrRead64 (e + GR_ENTS)) (ptrRead64 (e + GR_ENTPAGES))
    ptrWrite64 (e + GR_ENTS) 0
    ptrWrite64 (e + GR_NENTS) 0
    ptrWrite64 (e + GR_ENTPAGES) 0
    ptrWrite64 (e + GR_BTOTAL) 0

let vgUnref (st: int) (e: int) =
    vgDetach e
    if ptrRead64 (e + GR_MEM) <> 0 then
        vgFreePages (ptrRead64 (e + GR_MEM)) (ptrRead64 (e + GR_PAGES))
        ptrWrite64 (st + GS_HOSTBYTES) (ptrRead64 (st + GS_HOSTBYTES) - ptrRead64 (e + GR_PAGES) * 4096)
    memzero e VGPU_RES_SZ

let vgCreate (st: int) (q: int) : int =
    let id = ptrRead32 (q + 24)
    let fmt = ptrRead32 (q + 28)
    let w = ptrRead32 (q + 32)
    let h = ptrRead32 (q + 36)
    if id = 0 || vgFind st id <> 0 then VG_ERR_RESOURCE
    elif vgFmtOk fmt = 0 || w = 0 || h = 0 || w > VGPU_MAX_DIM || h > VGPU_MAX_DIM then VG_ERR_PARAM
    else
        let pages = (w * h * 4 + 4095) / 4096
        if ptrRead64 (st + GS_HOSTBYTES) + pages * 4096 > VGPU_HOST_LIMIT then VG_ERR_OOM
        else
            let mutable slot = 0
            let mutable i = 0
            while i < VGPU_RES_MAX && slot = 0 do
                if ptrRead64 (vgRes st i + GR_ID) = 0 then slot <- vgRes st i
                i <- i + 1
            if slot = 0 then VG_ERR_OOM
            else
                let mem = pageAllocContiguous pages
                if mem = 0 then VG_ERR_OOM
                else
                    memzero mem (pages * 4096)
                    memzero slot VGPU_RES_SZ
                    ptrWrite64 (slot + GR_ID) id
                    ptrWrite64 (slot + GR_FMT) fmt
                    ptrWrite64 (slot + GR_W) w
                    ptrWrite64 (slot + GR_H) h
                    ptrWrite64 (slot + GR_MEM) mem
                    ptrWrite64 (slot + GR_PAGES) pages
                    ptrWrite64 (st + GS_HOSTBYTES) (ptrRead64 (st + GS_HOSTBYTES) + pages * 4096)
                    VG_OK_NODATA

// ATTACH_BACKING: entries follow the 32-byte request; each one must lie in
// guest RAM (bq holds the RAM bounds). Copied, so the guest cannot change
// them afterwards.
let vgAttach (st: int) (q: int) (qlen: int) : int =
    let bq = st + GS_CTRLQ
    let e = vgFind st (ptrRead32 (q + 24))
    let n = ptrRead32 (q + 28)
    if e = 0 then VG_ERR_RESOURCE
    elif n = 0 || n > VGPU_MAX_ENTS || 32 + n * 16 > qlen then VG_ERR_PARAM
    else
        vgDetach e
        let pages = (n * 24 + 4095) / 4096
        let ents = pageAllocContiguous pages
        if ents = 0 then VG_ERR_OOM
        else
            let mutable ok = 1
            let mutable total = 0
            let mutable i = 0
            while i < n && ok = 1 do
                let gpa = ptrRead64 (q + 32 + i * 16)
                let len = ptrRead32 (q + 32 + i * 16 + 8)
                if len = 0 || bqHost bq gpa len = 0 then ok <- 0
                else
                    ptrWrite64 (ents + i * 24) gpa
                    ptrWrite64 (ents + i * 24 + 8) len
                    ptrWrite64 (ents + i * 24 + 16) total
                    total <- total + len
                i <- i + 1
            if ok = 0 then
                vgFreePages ents pages
                VG_ERR_PARAM
            else
                ptrWrite64 (e + GR_ENTS) ents
                ptrWrite64 (e + GR_NENTS) n
                ptrWrite64 (e + GR_ENTPAGES) pages
                ptrWrite64 (e + GR_BTOTAL) total
                VG_OK_NODATA

// Copy n bytes at backing offset off into dst (the caller checked
// off + n <= backing total). Binary search for the first entry.
let vgBackingCopy (st: int) (e: int) (off: int) (dst: int) (n: int) =
    let bq = st + GS_CTRLQ
    let ents = ptrRead64 (e + GR_ENTS)
    let cnt = ptrRead64 (e + GR_NENTS)
    let mutable lo = 0
    let mutable hi = cnt - 1
    while lo < hi do
        let mid = (lo + hi + 1) / 2
        if ptrRead64 (ents + mid * 24 + 16) <= off then lo <- mid else hi <- mid - 1
    let mutable i = lo
    let mutable done_ = 0
    while done_ < n && i < cnt do
        let start = ptrRead64 (ents + i * 24 + 16)
        let len = ptrRead64 (ents + i * 24 + 8)
        let inOff = off + done_ - start
        let take0 = len - inOff
        let take = if take0 > n - done_ then n - done_ else take0
        if take > 0 then
            let h = bqHost bq (ptrRead64 (ents + i * 24) + inOff) take
            if h <> 0 then memCopy (dst + done_) h take
            done_ <- done_ + take
        i <- i + 1

// rect (x y w h at r) inside a w x h resource, no overflow
let vgRectIn (r: int) (w: int) (h: int) : int =
    let x = ptrRead32 r
    let y = ptrRead32 (r + 4)
    let rw = ptrRead32 (r + 8)
    let rh = ptrRead32 (r + 12)
    if x <= w && y <= h && rw <= w - x && rh <= h - y then 1 else 0

let vgTransfer (st: int) (q: int) : int =
    let r = q + 24
    let off = ptrRead64 (q + 40)
    let e = vgFind st (ptrRead32 (q + 48))
    if e = 0 then VG_ERR_RESOURCE
    elif ptrRead64 (e + GR_ENTS) = 0 then VG_ERR_UNSPEC
    else
        let w = ptrRead64 (e + GR_W)
        let h = ptrRead64 (e + GR_H)
        if vgRectIn r w h = 0 then VG_ERR_PARAM
        else
            let x = ptrRead32 r
            let y = ptrRead32 (r + 4)
            let rw = ptrRead32 (r + 8)
            let rh = ptrRead32 (r + 12)
            let stride = w * 4
            let total = ptrRead64 (e + GR_BTOTAL)
            if rh > 0 && rw > 0 && (off < 0 || off + (rh - 1) * stride + rw * 4 > total) then VG_ERR_PARAM
            else
                let mem = ptrRead64 (e + GR_MEM)
                let mutable j = 0
                while j < rh do
                    vgBackingCopy st e (off + j * stride) (mem + ((y + j) * w + x) * 4) (rw * 4)
                    j <- j + 1
                VG_OK_NODATA

// ---- presenting ----------------------------------------------------------

// Convert one pixel of resource format fmt to XRGB8888 (little endian B G R X)
let vgPix (fmt: int) (p: int) : int =
    if fmt = 1 || fmt = 2 then p
    elif fmt = 3 || fmt = 4 then
        // bytes X R G B
        ((p >>> 24) &&& 0xFF) ||| (((p >>> 16) &&& 0xFF) <<< 8) ||| (((p >>> 8) &&& 0xFF) <<< 16)
    elif fmt = 67 || fmt = 134 then
        // bytes R G B X
        ((p >>> 16) &&& 0xFF) ||| (p &&& 0xFF00) ||| ((p &&& 0xFF) <<< 16)
    else
        // bytes X B G R
        ((p >>> 8) &&& 0xFF) ||| (((p >>> 16) &&& 0xFF) <<< 8) ||| (((p >>> 24) &&& 0xFF) <<< 16)

// Copy box [x0,x1) x [y0,y1) of the scanout (surface coordinates) from the
// scanout resource into buf address dst (stride sw*4)
let vgCopyBox (st: int) (e: int) (dst: int) (x0: int) (y0: int) (x1: int) (y1: int) =
    let w = ptrRead64 (e + GR_W)
    let fmt = ptrRead64 (e + GR_FMT)
    let mem = ptrRead64 (e + GR_MEM)
    let sx = ptrRead64 (st + GS_SCANX)
    let sy = ptrRead64 (st + GS_SCANY)
    let sw = ptrRead64 (st + GS_SURFW)
    let mutable y = y0
    while y < y1 do
        let src = mem + ((sy + y) * w + sx + x0) * 4
        let d = dst + (y * sw + x0) * 4
        if fmt = 1 || fmt = 2 then memCopy d src ((x1 - x0) * 4)
        else
            let mutable x = 0
            while x < x1 - x0 do
                ptrWrite32 (d + x * 4) (vgPix fmt (ptrRead32 (src + x * 4)))
                x <- x + 1
        y <- y + 1

// Alpha-blend the cursor resource (64x64 max) at its position
let vgDrawCursor (st: int) (dst: int) =
    let c = vgFind st (ptrRead64 (st + GS_CURRES))
    if c <> 0 then
        let cw = if ptrRead64 (c + GR_W) < 64 then ptrRead64 (c + GR_W) else 64
        let ch = if ptrRead64 (c + GR_H) < 64 then ptrRead64 (c + GR_H) else 64
        let ox = ptrRead64 (st + GS_CURX) - ptrRead64 (st + GS_HOTX)
        let oy = ptrRead64 (st + GS_CURY) - ptrRead64 (st + GS_HOTY)
        let sw = ptrRead64 (st + GS_SURFW)
        let sh = ptrRead64 (st + GS_SURFH)
        let mem = ptrRead64 (c + GR_MEM)
        let fmt = ptrRead64 (c + GR_FMT)
        let mutable y = 0
        while y < ch do
            let py = oy + y
            if py >= 0 && py < sh then
                let mutable x = 0
                while x < cw do
                    let px = ox + x
                    if px >= 0 && px < sw then
                        let raw = ptrRead32 (mem + (y * ptrRead64 (c + GR_W) + x) * 4)
                        // alpha byte position follows the format's byte order
                        let a = if fmt = 1 || fmt = 2 then (raw >>> 24) &&& 0xFF elif fmt = 67 || fmt = 134 then (raw >>> 24) &&& 0xFF else raw &&& 0xFF
                        let s = vgPix fmt raw
                        if a = 255 then ptrWrite32 (dst + (py * sw + px) * 4) s
                        elif a > 0 then
                            let da = dst + (py * sw + px) * 4
                            let d = ptrRead32 da
                            let mutable o = 0
                            let mutable k = 0
                            while k < 24 do
                                let sc = (s >>> k) &&& 0xFF
                                let dc = (d >>> k) &&& 0xFF
                                o <- o ||| (((sc * a + dc * (255 - a)) / 255) <<< k)
                                k <- k + 8
                            ptrWrite32 da o
                    x <- x + 1
            y <- y + 1

// cursor box in surface coordinates into st+off (x0 y0 x1 y1); empty if none
let vgCursorBox (st: int) (off: int) =
    let c = vgFind st (ptrRead64 (st + GS_CURRES))
    if c = 0 then
        ptrWrite64 (st + off) 0
        ptrWrite64 (st + off + 8) 0
        ptrWrite64 (st + off + 16) 0
        ptrWrite64 (st + off + 24) 0
    else
        let x0 = ptrRead64 (st + GS_CURX) - ptrRead64 (st + GS_HOTX)
        let y0 = ptrRead64 (st + GS_CURY) - ptrRead64 (st + GS_HOTY)
        ptrWrite64 (st + off) x0
        ptrWrite64 (st + off + 8) y0
        ptrWrite64 (st + off + 16) (x0 + 64)
        ptrWrite64 (st + off + 24) (y0 + 64)

// box (at a: x0 y0 x1 y1) |= other box; empty = x1 <= x0
let vgBoxUnion (a: int) (x0: int) (y0: int) (x1: int) (y1: int) =
    if x1 > x0 && y1 > y0 then
        if ptrRead64 (a + 16) <= ptrRead64 a then
            ptrWrite64 a x0
            ptrWrite64 (a + 8) y0
            ptrWrite64 (a + 16) x1
            ptrWrite64 (a + 24) y1
        else
            if x0 < ptrRead64 a then ptrWrite64 a x0
            if y0 < ptrRead64 (a + 8) then ptrWrite64 (a + 8) y0
            if x1 > ptrRead64 (a + 16) then ptrWrite64 (a + 16) x1
            if y1 > ptrRead64 (a + 24) then ptrWrite64 (a + 24) y1

let vgBo (st: int) (k: int) = st + GS_BOS + k * 40

// Drop the buf pool (surface size changed or teardown)
let vgBosFree (st: int) =
    let mutable k = 0
    while k < 3 do
        let b = ptrRead64 (vgBo st k)
        if b <> 0 then bufRelease b
        memzero (vgBo st k) 40
        k <- k + 1

// ---- compositor client (comp_proto.fs) ------------------------------------
// Rings: req/resp/ev (this proc writes req, reads resp and ev). GS_CONN*:
let GS_CREQ = 0x240
let GS_CRESP = 0x248
let GS_CEV = 0x250
let GS_VMMUP = 0x258          // up ring to the VMM (IRQ, config change)
let GS_SLOT = 0x260
let GS_KBD = 0x268            // ring to the keyboard backend (input events)
let GS_TAB = 0x270            // ring to the tablet backend
let GS_SCRATCH = 0x280        // 4 x i64 box scratch

// One request, one reply (rc). The request message's reference goes with it.
let vgCall (st: int) (m: int) : int =
    if ringTryWriteWake (ptrRead64 (st + GS_CREQ)) m = 0 then
        msgRelease m
        -1
    else
        let r = sync (Recv (ptrRead64 (st + GS_CRESP))) 0
        let rc = if compMsgOk r COMP_REPLY_HDR = 1 then (structAt<CompReply> r).Rc else -1
        if r > 0 then msgRelease r
        rc

let vgSurfCreate (st: int) (w: int) (h: int) : int =
    let m = msgAlloc 64
    if m = 0 then -1
    else
        let _ = compMsgInit m COMP_SURF_CREATE_HDR
        let mutable c = structAt<CompSurfCreate> m
        c.W <- w
        c.H <- h
        c.Flags <- COMP_F_OPAQUE ||| COMP_F_DECORATED ||| COMP_F_RESIZABLE ||| COMP_F_HIDE_POINTER
        c.X <- 0
        c.Y <- 0
        vgCall st m

let vgSurfResize (st: int) (sid: int) (w: int) (h: int) : int =
    let m = msgAlloc 64
    if m = 0 then -1
    else
        let _ = compMsgInit m COMP_SURF_RESIZE_HDR
        let mutable c = structAt<CompSurfResize> m
        c.Sid <- sid
        c.W <- w
        c.H <- h
        vgCall st m

// The surface follows the scanout rect size
let vgEnsureSurface (st: int) =
    let w = ptrRead64 (st + GS_SCANW)
    let h = ptrRead64 (st + GS_SCANH)
    if w > 0 && h > 0 then
        let sid = ptrRead64 (st + GS_SID)
        if sid < 0 then
            let s = vgSurfCreate st w h
            ptrWrite64 (st + GS_SID) s
            vgBosFree st
            ptrWrite64 (st + GS_SURFW) w
            ptrWrite64 (st + GS_SURFH) h
        elif w <> ptrRead64 (st + GS_SURFW) || h <> ptrRead64 (st + GS_SURFH) then
            let _ = vgSurfResize st sid w h
            vgBosFree st
            ptrWrite64 (st + GS_SURFW) w
            ptrWrite64 (st + GS_SURFH) h

let vgClamp (v: int) (lo: int) (hi: int) = if v < lo then lo elif v > hi then hi else v

// Present damage box (surface coords, clamped here) of the scanout
let vgPresent (st: int) (dx0: int) (dy0: int) (dx1: int) (dy1: int) =
    let e = vgFind st (ptrRead64 (st + GS_SCANRES))
    let sid = ptrRead64 (st + GS_SID)
    if e <> 0 && sid >= 0 then
        let sw = ptrRead64 (st + GS_SURFW)
        let sh = ptrRead64 (st + GS_SURFH)
        let d = st + GS_SCRATCH
        memzero d 32
        vgBoxUnion d (vgClamp dx0 0 sw) (vgClamp dy0 0 sh) (vgClamp dx1 0 sw) (vgClamp dy1 0 sh)
        // the cursor's old and new boxes
        let oc = st + GS_OLDCUR
        vgBoxUnion d (vgClamp (ptrRead64 oc) 0 sw) (vgClamp (ptrRead64 (oc + 8)) 0 sh) (vgClamp (ptrRead64 (oc + 16)) 0 sw) (vgClamp (ptrRead64 (oc + 24)) 0 sh)
        vgCursorBox st GS_OLDCUR
        vgBoxUnion d (vgClamp (ptrRead64 oc) 0 sw) (vgClamp (ptrRead64 (oc + 8)) 0 sh) (vgClamp (ptrRead64 (oc + 16)) 0 sw) (vgClamp (ptrRead64 (oc + 24)) 0 sh)
        if ptrRead64 (d + 16) > ptrRead64 d then
            // every buf misses this damage until it is written
            let mutable k = 0
            while k < 3 do
                let b = vgBo st k
                vgBoxUnion (b + 8) (ptrRead64 d) (ptrRead64 (d + 8)) (ptrRead64 (d + 16)) (ptrRead64 (d + 24))
                k <- k + 1
            // a buf only we hold; a new one gets the whole surface
            let mutable pick = -1
            k <- 0
            while k < 3 && pick < 0 do
                let b = vgBo st k
                if ptrRead64 b <> 0 && bufRefs (ptrRead64 b) = 1 then pick <- k
                k <- k + 1
            k <- 0
            while k < 3 && pick < 0 do
                let b = vgBo st k
                if ptrRead64 b = 0 then
                    let h = bufAlloc (sw * sh * 4)
                    if h <> 0 then
                        ptrWrite64 b h
                        ptrWrite64 (b + 8) 0
                        ptrWrite64 (b + 16) 0
                        ptrWrite64 (b + 24) sw
                        ptrWrite64 (b + 32) sh
                        pick <- k
                k <- k + 1
            if pick >= 0 then
                let b = vgBo st pick
                let h = ptrRead64 b
                let dst = bufAddr h
                vgCopyBox st e dst (ptrRead64 (b + 8)) (ptrRead64 (b + 16)) (ptrRead64 (b + 24)) (ptrRead64 (b + 32))
                vgDrawCursor st dst
                memzero (b + 8) 32
                // the cursor pixels drawn here must be redrawn from the
                // resource when this buf is reused
                vgBoxUnion (b + 8) (vgClamp (ptrRead64 oc) 0 sw) (vgClamp (ptrRead64 (oc + 8)) 0 sh) (vgClamp (ptrRead64 (oc + 16)) 0 sw) (vgClamp (ptrRead64 (oc + 24)) 0 sh)
                let m = msgAlloc 64
                if m <> 0 then
                    bufRetain h
                    let _ = compMsgInit m COMP_SURF_PRESENT_HDR
                    let mutable p = structAt<CompSurfPresent> m
                    p.Sid <- sid
                    p.Stride <- sw * 4
                    p.Buf <- h
                    p.Fence <- 0
                    p.Fmt <- COMP_FMT_XRGB8888
                    p.Serial <- ptrRead64 (st + GS_SERIAL)
                    p.Dx <- ptrRead64 d
                    p.Dy <- ptrRead64 (d + 8)
                    p.Dw <- ptrRead64 (d + 16) - ptrRead64 d
                    p.Dh <- ptrRead64 (d + 24) - ptrRead64 (d + 8)
                    let _ = vgCall st m
                    ptrWrite64 (st + GS_PRESENTS) (ptrRead64 (st + GS_PRESENTS) + 1)

// ---- control queue --------------------------------------------------------

let vgRespHdr (st: int) (q: int) (typ: int) =
    let r = st + GS_RESP
    ptrWrite32 r typ
    // echo the fence flag and id (we complete in order, so the fence is done)
    ptrWrite32 (r + 4) (ptrRead32 (q + 4) &&& 1)
    ptrWrite64 (r + 8) (ptrRead64 (q + 8))
    ptrWrite32 (r + 16) (ptrRead32 (q + 16))
    ptrWrite32 (r + 20) 0

let vgDisplayInfo (st: int) (q: int) : int =
    vgRespHdr st q VG_OK_DISPLAY_INFO
    let r = st + GS_RESP
    memzero (r + 24) (16 * 24)
    ptrWrite32 (r + 24 + 8) (ptrRead64 (st + GS_DISPW))
    ptrWrite32 (r + 24 + 12) (ptrRead64 (st + GS_DISPH))
    ptrWrite32 (r + 24 + 16) 1
    24 + 16 * 24

let vgSetScanout (st: int) (q: int) : int =
    let rid = ptrRead32 (q + 44)
    if ptrRead32 (q + 40) <> 0 then VG_ERR_SCANOUT
    elif rid = 0 then
        ptrWrite64 (st + GS_SCANRES) 0
        VG_OK_NODATA
    else
        let e = vgFind st rid
        if e = 0 then VG_ERR_RESOURCE
        elif vgRectIn (q + 24) (ptrRead64 (e + GR_W)) (ptrRead64 (e + GR_H)) = 0 then VG_ERR_PARAM
        else
            ptrWrite64 (st + GS_SCANRES) rid
            ptrWrite64 (st + GS_SCANX) (ptrRead32 (q + 24))
            ptrWrite64 (st + GS_SCANY) (ptrRead32 (q + 28))
            ptrWrite64 (st + GS_SCANW) (ptrRead32 (q + 32))
            ptrWrite64 (st + GS_SCANH) (ptrRead32 (q + 36))
            // the guest honoured a CONFIGURE once it scans out at that size
            if ptrRead32 (q + 32) = ptrRead64 (st + GS_DISPW) && ptrRead32 (q + 36) = ptrRead64 (st + GS_DISPH) then
                ptrWrite64 (st + GS_SERIAL) (ptrRead64 (st + GS_PENDSER))
            vgEnsureSurface st
            vgPresent st 0 0 (ptrRead64 (st + GS_SURFW)) (ptrRead64 (st + GS_SURFH))
            VG_OK_NODATA

let vgFlush (st: int) (q: int) : int =
    let rid = ptrRead32 (q + 40)
    let e = vgFind st rid
    if e = 0 then VG_ERR_RESOURCE
    else
        if rid = ptrRead64 (st + GS_SCANRES) then
            // resource rect -> surface coordinates
            let x = ptrRead32 (q + 24) - ptrRead64 (st + GS_SCANX)
            let y = ptrRead32 (q + 28) - ptrRead64 (st + GS_SCANY)
            vgPresent st x y (x + ptrRead32 (q + 32)) (y + ptrRead32 (q + 36))
        VG_OK_NODATA

// Handle one control request (q = gathered bytes, qlen); returns response length
let vgCtrl (st: int) (q: int) (qlen: int) : int =
    if qlen < 24 then
        vgRespHdr st q VG_ERR_UNSPEC
        24
    else
        let typ = ptrRead32 q
        if typ = VG_GET_DISPLAY_INFO then vgDisplayInfo st q
        else
            let rc =
                if typ = VG_RES_CREATE_2D && qlen >= 40 then vgCreate st q
                elif typ = VG_RES_UNREF && qlen >= 32 then
                    let e = vgFind st (ptrRead32 (q + 24))
                    if e = 0 then VG_ERR_RESOURCE
                    else
                        if ptrRead64 (e + GR_ID) = ptrRead64 (st + GS_SCANRES) then ptrWrite64 (st + GS_SCANRES) 0
                        if ptrRead64 (e + GR_ID) = ptrRead64 (st + GS_CURRES) then ptrWrite64 (st + GS_CURRES) 0
                        vgUnref st e
                        VG_OK_NODATA
                elif typ = VG_SET_SCANOUT && qlen >= 48 then vgSetScanout st q
                elif typ = VG_RES_FLUSH && qlen >= 48 then vgFlush st q
                elif typ = VG_XFER_TO_HOST_2D && qlen >= 56 then vgTransfer st q
                elif typ = VG_ATTACH_BACKING && qlen >= 32 then vgAttach st q qlen
                elif typ = VG_DETACH_BACKING && qlen >= 32 then
                    let e = vgFind st (ptrRead32 (q + 24))
                    if e = 0 then VG_ERR_RESOURCE
                    else
                        vgDetach e
                        VG_OK_NODATA
                else VG_ERR_UNSPEC
            vgRespHdr st q rc
            24

// cursorq: UPDATE_CURSOR / MOVE_CURSOR (no response payload)
let vgCursor (st: int) (q: int) (qlen: int) =
    if qlen >= 56 then
        let typ = ptrRead32 q
        if ptrRead32 (q + 24) = 0 then
            ptrWrite64 (st + GS_CURX) (ptrRead32 (q + 28))
            ptrWrite64 (st + GS_CURY) (ptrRead32 (q + 32))
            if typ = VG_UPDATE_CURSOR then
                let rid = ptrRead32 (q + 40)
                ptrWrite64 (st + GS_CURRES) (if vgFind st rid <> 0 then rid else 0)
                ptrWrite64 (st + GS_HOTX) (vgClamp (ptrRead32 (q + 44)) 0 63)
                ptrWrite64 (st + GS_HOTY) (vgClamp (ptrRead32 (q + 48)) 0 63)
            // redraw the old and new cursor boxes
            vgPresent st 0 0 0 0

// Drain one queue; returns chains completed
let vgDrain (st: int) (bq: int) (stg: int) (isCursor: int) : int =
    let mutable n = 0
    let mutable again = 1
    while again = 1 do
        bqNoNotify bq 1
        let mutable head = bqPop bq
        while head >= 0 do
            let len = bqGather bq head stg (VGPU_STG_PAGES * 4096)
            if isCursor = 1 then
                vgCursor st stg len
                bqPush bq head 0
            else
                let rl = vgCtrl st stg len
                let w = bqScatter bq head (st + GS_RESP) rl
                bqPush bq head w
            n <- n + 1
            head <- bqPop bq
        bqNoNotify bq 0
        again <- bqHasWork bq
    n

// ---- compositor events ----------------------------------------------------

// Forward an event message (reference included) to an input backend
let vgForward (ring: int) (m: int) =
    if ring = 0 || ringTryWriteWake ring m = 0 then msgRelease m

let vgOnEvent (st: int) (m: int) =
    let k = compMsgKind m
    if compMsgOk m COMP_EV_CONFIGURE_HDR = 1 then
        let c = structAt<CompEvConfigure> m
        let w = vgClamp c.W 64 VGPU_MAX_DIM
        let h = vgClamp c.H 64 VGPU_MAX_DIM
        ptrWrite64 (st + GS_PENDSER) c.Serial
        if w = ptrRead64 (st + GS_DISPW) && h = ptrRead64 (st + GS_DISPH) then
            ptrWrite64 (st + GS_SERIAL) c.Serial
        else
            ptrWrite64 (st + GS_DISPW) w
            ptrWrite64 (st + GS_DISPH) h
            // VIRTIO_GPU_EVENT_DISPLAY: the guest re-reads display info
            let _ = ringTryWriteWake (ptrRead64 (st + GS_VMMUP)) (VIO_CODE_CFG ||| ptrRead64 (st + GS_SLOT))
            ()
        msgRelease m
    elif compMsgOk m COMP_EV_KEY_HDR = 1 || compMsgOk m COMP_EV_FOCUS_HDR = 1 then vgForward (ptrRead64 (st + GS_KBD)) m
    elif compMsgOk m COMP_EV_POINTER_HDR = 1 then
        // surface 24.8 -> tablet 0..32767
        let mutable p = structAt<CompEvPointer> m
        let sw = if ptrRead64 (st + GS_SURFW) > 1 then ptrRead64 (st + GS_SURFW) else 1
        let sh = if ptrRead64 (st + GS_SURFH) > 1 then ptrRead64 (st + GS_SURFH) else 1
        p.X <- vgClamp ((p.X * 32767) / ((sw - 1) * 256)) 0 32767
        p.Y <- vgClamp ((p.Y * 32767) / ((sh - 1) * 256)) 0 32767
        vgForward (ptrRead64 (st + GS_TAB)) m
    elif compMsgOk m COMP_EV_BUTTON_HDR = 1 || compMsgOk m COMP_EV_AXIS_HDR = 1 then vgForward (ptrRead64 (st + GS_TAB)) m
    else
        // CLOSE (power button: later, with ACPI), FRAME_DONE (pacing: later)
        if k = COMP_EV_CLOSE_KIND then
            putS "[HV] display: close requested (ACPI power button)\n"
            let _ = ringTryWriteWake (ptrRead64 (st + GS_VMMUP)) (VIO_CODE_PWRBTN ||| ptrRead64 (st + GS_SLOT))
            ()
        msgRelease m

// Connect to the compositor (conn = its connect ring). 1 = connected.
let vgConnect (st: int) (conn: int) : int =
    let req = ringCreate 16
    let resp = ringCreate 16
    let ev = ringCreate 64
    let m = msgAlloc 64
    if req = 0 || resp = 0 || ev = 0 || m = 0 || conn = 0 then 0
    else
        ptrWrite64 (st + GS_CREQ) req
        ptrWrite64 (st + GS_CRESP) resp
        ptrWrite64 (st + GS_CEV) ev
        let _ = compMsgInit m COMP_CONNECT_HDR
        let mutable c = structAt<CompConnect> m
        c.Pid <- getMyPid ()
        c.Req <- req
        c.Resp <- resp
        c.Ev <- ev
        if ringTryWriteWake conn m = 0 then
            msgRelease m
            0
        else
            let r = sync (Recv resp) 0
            let ok = if compMsgOk r COMP_CONNECT_REPLY_HDR = 1 && (structAt<CompConnectReply> r).Cid >= 0 then 1 else 0
            // the lease buf: we hold it for the life of this proc
            if r > 0 then msgRelease r
            ok

// The backend proc. ring: VMM -> us; up: us -> VMM; conn: compositor connect
// ring; kbd / tab: rings to the virtio-input backends (0 = none).
let hvGpuProc (ring: int) (up: int) (slot: int) (conn: int) (kbd: int) (tab: int) (w0: int) (h0: int) =
    let st = pageAllocContiguous VGPU_ST_PAGES
    let stg = pageAllocContiguous VGPU_STG_PAGES
    if st <> 0 && stg <> 0 then
        memzero st (VGPU_ST_PAGES * 4096)
        ptrWrite64 (st + GS_SID) (-1)
        ptrWrite64 (st + GS_DISPW) w0
        ptrWrite64 (st + GS_DISPH) h0
        ptrWrite64 (st + GS_VMMUP) up
        ptrWrite64 (st + GS_SLOT) slot
        ptrWrite64 (st + GS_KBD) kbd
        ptrWrite64 (st + GS_TAB) tab
        let connected = vgConnect st conn
        putS (if connected = 1 then "[HV] virtio-gpu: compositor connected\n" else "[HV] virtio-gpu: no compositor (frames dropped)\n")
        let ctrl = st + GS_CTRLQ
        let cur = st + GS_CURQ
        let ev = ptrRead64 (st + GS_CEV)
        let mutable running = 1
        while running = 1 do
            // tag: bit 40 = from the compositor's event ring
            let x =
                if ev <> 0 then sync (Choose (Recv ring, Wrap (Recv ev, fun v -> v ||| (1 <<< 40)))) 0
                else sync (Recv ring) 0
            let mutable irq = 0
            if x >= (1 <<< 40) then vgOnEvent st (x &&& ((1 <<< 40) - 1))
            elif x >= 0x100000 then
                let q = msgReadI64 x 0
                if q = 0 then bqSetup ctrl x
                elif q = 1 then bqSetup cur x
                msgRelease x
            elif x &&& 0xF000 = VIO_CODE_RESET then
                // device reset: drop every resource and the scanout
                let mutable i = 0
                while i < VGPU_RES_MAX do
                    let e = vgRes st i
                    if ptrRead64 (e + GR_ID) <> 0 then vgUnref st e
                    i <- i + 1
                memzero st 0x80
                ptrWrite64 (st + GS_SCANRES) 0
                ptrWrite64 (st + GS_CURRES) 0
            elif x &&& 0xF000 = VIO_CODE_EXIT then running <- 0
            elif x &&& 0xF000 = VIO_CODE_NOTIFY then
                if x &&& 0xFF = 0 then irq <- vgDrain st ctrl stg 0
                else irq <- vgDrain st cur stg 1
            if irq > 0 then
                let _ = ringTryWriteWake up (VIO_CODE_IRQ ||| slot)
                ()
        let mutable i = 0
        while i < VGPU_RES_MAX do
            let e = vgRes st i
            if ptrRead64 (e + GR_ID) <> 0 then vgUnref st e
            i <- i + 1
        vgBosFree st
        // leave the compositor: destroy the surface, then drop our rings
        if ptrRead64 (st + GS_SID) >= 0 then
            let m = msgAlloc 64
            if m <> 0 then
                let _ = compMsgInit m COMP_SURF_DESTROY_HDR
                let mutable d = structAt<CompSurfDestroy> m
                d.Sid <- ptrRead64 (st + GS_SID)
                let _ = vgCall st m
                ()
        if ptrRead64 (st + GS_CREQ) <> 0 then
            pageFree (ptrRead64 (st + GS_CREQ))
            pageFree (ptrRead64 (st + GS_CRESP))
            pageFree (ptrRead64 (st + GS_CEV))
        vgFreePages stg VGPU_STG_PAGES
        vgFreePages st VGPU_ST_PAGES
    while ringTryWriteWake up (VIO_CODE_GONE ||| slot) = 0 do yield_ ()

// ============================================================================
// Stub compositor (test only, until J's GPU proc speaks comp_proto): one
// client, its surface blitted at the top-left of the GOP framebuffer. Same
// message shapes and the same hostile-client checks on buf and damage.
// ============================================================================

let stubReply (resp: int) (rc: int) =
    let m = msgAlloc 64
    if m <> 0 then
        let _ = compMsgInit m COMP_REPLY_HDR
        let mutable r = structAt<CompReply> m
        r.Rc <- rc
        while ringTryWriteWake resp m = 0 do yield_ ()

// Blit a present's damage (validated) to the framebuffer
let stubBlit (m: int) (sw: int) (sh: int) (fb: int) (fbw: int) (fbh: int) (fbs: int) : int =
    let p = structAt<CompSurfPresent> m
    let h = p.Buf
    let stride = p.Stride
    if bufValid h = 0 then 0
    elif stride < sw * 4 || stride * sh > bufCap h then
        bufRelease h
        0
    else
        let mutable dx = p.Dx
        let mutable dy = p.Dy
        let mutable dw = p.Dw
        let mutable dh = p.Dh
        if dw = 0 || dh = 0 then
            dx <- 0
            dy <- 0
            dw <- sw
            dh <- sh
        let x0 = vgClamp dx 0 sw
        let y0 = vgClamp dy 0 sh
        let x1 = vgClamp (dx + dw) x0 (if sw < fbw then sw else fbw)
        let y1 = vgClamp (dy + dh) y0 (if sh < fbh then sh else fbh)
        let src = bufAddr h
        let mutable y = y0
        while y < y1 do
            if x1 > x0 then memCopy (fb + y * fbs + x0 * 4) (src + y * stride + x0 * 4) ((x1 - x0) * 4)
            y <- y + 1
        bufRelease h
        1

let hvStubCompProc (conn: int) =
    let gi = bootGopInfo ()
    let fb = if gi <> 0 then ptrRead64 gi else 0
    let fbw = if gi <> 0 then ptrRead32 (gi + 0x10) else 0
    let fbh = if gi <> 0 then ptrRead32 (gi + 0x14) else 0
    let fbs = if gi <> 0 then ptrRead32 (gi + 0x18) * 4 else 0
    putS "[HV] stub compositor: GOP "
    putd fbw
    putc 120
    putd fbh
    nl ()
    let c = sync (Recv conn) 0
    if compMsgOk c COMP_CONNECT_HDR = 1 then
        let cc = structAt<CompConnect> c
        let req = cc.Req
        let resp = cc.Resp
        msgRelease c
        let m0 = msgAlloc 64
        if m0 <> 0 then
            let _ = compMsgInit m0 COMP_CONNECT_REPLY_HDR
            let mutable r = structAt<CompConnectReply> m0
            r.Cid <- 1
            r.Lease <- 0
            while ringTryWriteWake resp m0 = 0 do yield_ ()
        let mutable sw = 0
        let mutable sh = 0
        let mutable presents = 0
        let mutable live = 1
        while live = 1 do
            let m = sync (Recv req) 0
            let mutable rc = 0
            if compMsgOk m COMP_SURF_DESTROY_HDR = 1 then
                // one client, one surface: done
                rc <- 1
                live <- 0
            elif compMsgOk m COMP_SURF_CREATE_HDR = 1 then
                let s = structAt<CompSurfCreate> m
                if s.W > 0 && s.H > 0 && s.W <= 8192 && s.H <= 8192 then
                    sw <- s.W
                    sh <- s.H
                    rc <- 1
                else rc <- -1
            elif compMsgOk m COMP_SURF_RESIZE_HDR = 1 then
                let s = structAt<CompSurfResize> m
                if s.W > 0 && s.H > 0 && s.W <= 8192 && s.H <= 8192 then
                    sw <- s.W
                    sh <- s.H
                    rc <- 1
            elif compMsgOk m COMP_SURF_PRESENT_HDR = 1 then
                rc <- stubBlit m sw sh fb fbw fbh fbs
                presents <- presents + 1
                if presents = 1 || presents % 500 = 0 then
                    putS "[HV] stub compositor: presents="
                    putd presents
                    putS " surface "
                    putd sw
                    putc 120
                    putd sh
                    nl ()
            else rc <- 1
            if m > 0 then msgRelease m
            stubReply resp rc
    else if c > 0 then msgRelease c
