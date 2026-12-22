/// Scanout sampling: PLANE_SURF -> GGTT -> DMA RAM, fb-signature fallbacks,
/// checksum bookkeeping.
module FakeGpu.Scanout

open System
open FakeGpu.Regs

let private findFbSignature (data: byte[]) : (int * string) option =
    if isNull data || data.Length = 0 then None
    else
        I915_FB_SIGNATURES
        |> List.tryPick (fun (primary, secondary, label) ->
            let pos = Bytes.find data primary 0 data.Length
            if pos = -1 then None
            else
                let second = pos + I915_FB_WRITE_SECONDARY_OFFSET
                if second + secondary.Length <= data.Length && Bytes.spanEq data second secondary then
                    Some(pos, "dual-" + label)
                else Some(pos, "primary-" + label))

let private ggttAddressForPhys (g: Gpu) (phys: uint64) : uint64 option =
    let ps = uint64 I915_GGTT_PAGE_SIZE
    let pagePhys = phys &&& ~~~(ps - 1UL)
    let pageOff = phys &&& (ps - 1UL)
    g.Ggtt |> Seq.tryPick (fun kv -> if kv.Value = pagePhys then Some(uint64 kv.Key * ps + pageOff) else None)

let private record (g: Gpu) (checksum: uint32) (nonzero: int) =
    g.SawPixels <- true
    g.LastChecksum <- checksum
    g.LastNonzero <- nonzero

/// Python _i915_try_dma_fb_write_sample: scan every DMA mapping for the fb
/// signatures.  Python searches the mmap directly; we stream it through
/// IDmaMemory.Read in chunks (overlapping by signature length - 1).
let private tryDmaFbWriteSample (g: Gpu) (reason: string) =
    match g.Dma with
    | None -> false
    | Some dma ->
        let chunkSize = 8 * 1024 * 1024
        let maps = Seq.toArray g.DmaMaps
        let readAt (addr: uint64) (len: int) =
            let b = Array.zeroCreate len
            if dma.Read(addr, b, 0, len) then Some b else None
        let mutable found = false
        let mutable mi = 0
        while not found && mi < maps.Length do
            let struct (mapAddr, mapSize) = maps.[mi]
            let mapEnd = mapAddr + mapSize
            for (primary, secondary, label) in I915_FB_SIGNATURES do
                if not found then
                    let mutable cur = mapAddr
                    let mutable readable = true
                    while not found && readable && cur < mapEnd && mapEnd - cur >= uint64 primary.Length do
                        let len = int (min (uint64 chunkSize) (mapEnd - cur))
                        match readAt cur len with
                        | None -> readable <- false
                        | Some chunk ->
                            let mutable p = Bytes.find chunk primary 0 chunk.Length
                            while not found && p <> -1 do
                                let phys = cur + uint64 p
                                let second = phys + uint64 I915_FB_WRITE_SECONDARY_OFFSET
                                let isDual =
                                    second + uint64 secondary.Length <= mapEnd
                                    && (match readAt second secondary.Length with
                                        | Some s -> Bytes.spanEq s 0 secondary
                                        | None -> false)
                                let sigKind = (if isDual then "dual-" else "primary-") + label
                                g.SigHits.Add(struct (phys, sigKind))
                                if not isDual then
                                    if g.Opts.TraceAccess && g.FbWriteWeakLogCount < 8 then
                                        g.Log($"[vfio-fakegpu] i915 fb-write weak-candidate {reason} ram=0x{phys:x} signature={sigKind}")
                                        g.FbWriteWeakLogCount <- g.FbWriteWeakLogCount + 1
                                else
                                    let sampleLen = int (min (16UL * 1024UL) (mapEnd - phys))
                                    if sampleLen > 0 then
                                        match readAt phys sampleLen with
                                        | Some sample ->
                                            let checksum, nonzero = Bytes.sampleChecksum sample 0 sample.Length
                                            if nonzero <> 0 then
                                                let ggttText =
                                                    match ggttAddressForPhys g phys with
                                                    | None -> "-"
                                                    | Some a -> $"0x{a:x}"
                                                record g checksum nonzero
                                                g.EmitSample("dma-signature", reason, checksum, nonzero,
                                                             [ "ram", box phys; "len", box sampleLen
                                                               "ggtt", (match ggttAddressForPhys g phys with Some a -> box a | None -> null) ])
                                                g.Log($"[vfio-fakegpu] i915 fb-write {reason} ram=0x{phys:x} ggtt={ggttText} signature={sigKind} checksum=0x{checksum:x8} samples={nonzero}")
                                                found <- true
                                        | None -> ()
                                if not found then p <- Bytes.find chunk primary (p + 1) chunk.Length
                            // advance, keeping an overlap so straddling matches are seen once
                            let step = uint64 (max 1 (len - (primary.Length - 1)))
                            cur <- if uint64 len < mapEnd - cur then cur + step else mapEnd
            mi <- mi + 1
        found

let private tryFbWriteSample (g: Gpu) (reason: string) =
    let ps = int64 I915_GGTT_PAGE_SIZE
    let entries = g.Ggtt |> Seq.map (fun kv -> kv.Key, kv.Value) |> Seq.toArray
    let mutable result = false
    let mutable i = 0
    while not result && i < entries.Length do
        let page, phys = entries.[i]
        i <- i + 1
        let address = page * ps
        let data = Ggtt.ggttRead g address I915_GGTT_PAGE_SIZE
        match findFbSignature (defaultArg data null) with
        | None -> ()
        | Some(sigOff, kind0) ->
            let secondary = Ggtt.ggttRead g (address + int64 sigOff + int64 I915_FB_WRITE_SECONDARY_OFFSET) I915_FB_WRITE_SECONDARY_SIGNATURE.Length
            let kind =
                match secondary with
                | Some s when Bytes.spanEq s 0 I915_FB_WRITE_SECONDARY_SIGNATURE && s.Length = I915_FB_WRITE_SECONDARY_SIGNATURE.Length -> "dual"
                | _ -> kind0
            let sample =
                match Ggtt.ggttRead g (address + int64 sigOff) (16 * 1024) with
                | None -> Ggtt.ggttRead g (address + int64 sigOff) I915_GGTT_PAGE_SIZE
                | s -> s
            match sample with
            | Some s when s.Length > 0 ->
                let checksum, nonzero = Bytes.sampleChecksum s 0 s.Length
                if nonzero <> 0 then
                    record g checksum nonzero
                    g.EmitSample("ggtt-signature", reason, checksum, nonzero,
                                 [ "ggtt", box (address + int64 sigOff); "ram", box (phys + uint64 sigOff); "len", box s.Length ])
                    g.Log((let ga, pa = address + int64 sigOff, phys + uint64 sigOff in $"[vfio-fakegpu] i915 fb-write {reason} ggtt=0x{ga:x} phys=0x{pa:x} signature={kind} checksum=0x{checksum:x8} samples={nonzero}"))
                    result <- true
            | _ -> ()
    if result then true
    elif reason = "finish" then tryDmaFbWriteSample g reason
    else false

let private samplePlane (g: Gpu) (struct (pipe: int, plane: int)) (state: Collections.Generic.Dictionary<string, uint32>) (reason: string) =
    let get n = match state.TryGetValue n with | true, v -> v | _ -> 0u
    let ctl = get "ctl"
    if ctl &&& I915_PLANE_CTL_ENABLE = 0u then false
    else
        let surf = get "surf" &&& I915_PLANE_SURF_ADDR_MASK
        if surf = 0u then false
        else
            let size = get "size"
            let width = if size <> 0u then int (size &&& 0xFFFFu) + 1 else g.Opts.Width
            let height = if size <> 0u then int ((size >>> 16) &&& 0xFFFFu) + 1 else g.Opts.Height
            let strideUnits = int (get "stride" &&& I915_PLANE_STRIDE_MASK)
            let tiled = ctl &&& I915_PLANE_CTL_TILED_MASK
            let stride = strideUnits * strideUnitForTile tiled
            let sampleLen =
                if tiled = I915_PLANE_CTL_TILED_LINEAR && stride > 0 then
                    min (max (stride * min height 16) I915_GGTT_PAGE_SIZE) (256 * 1024)
                else 256 * 1024
            match Dpt.readBytes g (Dpt.usesDpt g ctl) (int64 surf) 0L sampleLen with
            | Some data when data.Length > 0 ->
                let checksum, nonzero = Bytes.sampleChecksum data 0 data.Length
                if nonzero = 0 then false
                else
                    record g checksum nonzero
                    g.EmitSample("plane", reason, checksum, nonzero, [ "ggtt", box surf; "len", box sampleLen ])
                    let fmt = ctl &&& I915_PLANE_CTL_FORMAT_MASK
                    g.Log($"[vfio-fakegpu] i915 scanout {reason} pipe={pipeName pipe} plane={plane + 1} ggtt=0x{surf:x} size={width}x{height} stride={stride} tile={tileName tiled} fmt=0x{fmt:x} checksum=0x{checksum:x8} samples={nonzero}")
                    true
            | _ -> false

/// Python _i915_try_scanout_sample.
let trySample (g: Gpu) (reason: string) =
    if g.SawPixels then true
    else
        let planes = g.Planes |> Seq.map (fun kv -> kv.Key, kv.Value) |> Seq.toArray
        if planes |> Array.exists (fun (k, s) -> samplePlane g k s reason) then true
        elif tryFbWriteSample g reason then true
        else
            if g.Opts.TraceAccess && reason = "finish" && not g.ScanoutLogged then
                let active =
                    planes
                    |> Array.choose (fun (struct (pipe, plane), s) ->
                        match s.TryGetValue "ctl" with
                        | true, c when c &&& I915_PLANE_CTL_ENABLE <> 0u -> Some(pipeName pipe + string (plane + 1))
                        | _ -> None)
                let activeText = if active.Length = 0 then "-" else String.Join(",", active)
                g.Log($"[vfio-fakegpu] i915 scanout no pixels active={activeText} ggtt_entries={g.Ggtt.Count}")
                g.ScanoutLogged <- true
            false
