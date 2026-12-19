/// Meteor Lake GSCCS firmware-load and privileged HECI packets. The GSC
/// boots from its own GGTT allocation, not the GuC DMA/WOPCM window. Model
/// the image layout and driver-visible protocol, not signed-code execution.
/// See i915 gt/uc/intel_gsc_fw.c and intel_huc_fw.c.
module FakeGpu.Gsc

open FakeGpu.Ppgtt

let FW_LOAD = 0x40400002u
let HECI_CMD_PKT = 0x40000006u
let FWSTS1 = 0x116C40
let FWSTS5 = 0x116C68
let private initComplete = 1u <<< 9
let private authDone = 1u <<< 19
let private marker = 0xA578875Au
let private cpdMarker = 0x44504324u

let private range (limit: uint32) off size = off <= limit && size <= limit - off

/// Follow layout.boot1 -> BPDT -> GSC_RBE code partition directory.
let private validBoot (mem: GtMem) addr size =
    let rd off = mem.Read32(Ggtt, addr + uint64 off)
    let boot = rd 32u
    let len = rd 36u
    if not (range size boot len) || len < 36u || rd boot <> 0x55AAu then false
    else
        let count = rd (boot + 4u) &&& 0xFFFFu
        let mutable i = 0u
        let mutable found = false
        while not found && i < count && 24u + 12u * count <= len do
            let entry = boot + 24u + 12u * i
            if rd entry &&& 0xFFFFu = 1u then
                let off = rd (entry + 4u)
                let bytes = rd (entry + 8u)
                found <- bytes >= 20u && range len off bytes && rd (boot + off) = cpdMarker
                         && rd (boot + off + 12u) = 0x50454252u // RBEP
            i <- i + 1u
        found

/// MTL two-stage HuC load: the GuC has accepted the CSS image and PXP
/// now receives the enclosing HUCP directory, not a second DMA request.
let private validHuc (mem: GtMem) addr size =
    let rd off = mem.Read32(Ggtt, addr + uint64 off)
    if size < 44u || rd 0u <> cpdMarker || rd 12u <> 0x50435548u then false
    else
        let count = rd 4u
        let mutable i = 0u
        let mutable found = false
        while not found && i < count && count <= (size - 20u) / 24u do
            let entry = 20u + 24u * i
            if rd entry = 0x5F637568u && rd (entry + 4u) = 0x7766u then // huc_fw
                let off = rd (entry + 12u) &&& 0x1FFFFFFu
                let bytes = rd (entry + 16u)
                found <- bytes >= 128u && range size off bytes && rd off = 6u && rd (off + 16u) = 0x8086u
            i <- i + 1u
        found

let private heci (g: Gpu) (mem: GtMem) src requestBytes dst capacity =
    let rd off = mem.Read32(Ggtt, src + off)
    let wr off v = mem.Write32(Ggtt, dst + off, v)
    let reply len =
        // Preserve the session and message handles. Publish validity last.
        for i in 1 .. 5 do wr (4UL * uint64 i) (rd (4UL * uint64 i))
        wr 24UL len
        wr 28UL 0u
        wr 32UL 0u
        wr 0UL marker
    if requestBytes < 36u || rd 0UL <> marker || rd 24UL <> requestBytes then false
    else
        match rd 4UL with
        | 0x10007u when requestBytes = 40u && capacity >= 56u && rd 36UL = 0x4230u ->
            // MKHI GFX_SRV_GET_HOST_COMPATIBILITY_VERSION: cv1.0.
            wr 36UL 0xC230u
            wr 40UL 0x10000u
            for i in 11 .. 13 do wr (4UL * uint64 i) 0u
            reply 56u
            true
        | 0x10011u when requestBytes = 64u && capacity >= 52u && rd 36UL = 0x40003u
                         && rd 40UL = 0x3Fu && rd 48UL = 12u ->
            let image = mem.Read64(Ggtt, src + 52UL)
            let ok = g.U32(Regs.MTL_MEDIA_GSI + 0xC1DC) &&& 1u <> 0u && validHuc mem image (rd 60UL)
            if ok then g.Put(FWSTS5, g.U32 FWSTS5 ||| authDone)
            wr 36UL 0x40003u
            wr 40UL 0x3Fu
            wr 44UL (if ok then 0u else 1u)
            wr 48UL 0u
            reply 52u
            true
        | _ -> false

let execute (g: Gpu) (mem: GtMem) (cmd: uint32[]) =
    let addr i = uint64 cmd.[i] ||| (uint64 cmd.[i + 1] <<< 32)
    let src = addr 1
    let ready = g.U32 FWSTS1 &&& initComplete <> 0u
    if cmd.[0] = FW_LOAD then
        let pages = cmd.[3] &&& 0x7FFFFFFFu
        if not ready && cmd.[3] >>> 31 = 1u && pages > 0u && pages <= 0xFFFFFu
           && src &&& 0xFFFUL = 0UL && validBoot mem src (pages <<< 12) then
            // Proxy establishment is separate from firmware init.
            g.Put(FWSTS1, initComplete)
            g.Log($"[vfio-fakegpu] i915 gsc firmware initialized at GGTT 0x{src:x}")
        else g.Log("[vfio-fakegpu] i915 gsc rejected firmware load")
    elif not ready || not (heci g mem src cmd.[3] (addr 4) cmd.[6]) then
        g.Log($"[vfio-fakegpu] i915 gsc rejected HECI request at GGTT 0x{src:x}, length {cmd.[3]}")
