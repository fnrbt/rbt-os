/// GGTT PTE tracking (BAR0 0x800000..0x1000000) and GGTT-address reads.
module FakeGpu.Ggtt

open FakeGpu.Regs

let ggttWrite (g: Gpu) (off: int64) (data: byte[]) =
    let endp = off + int64 data.Length
    let tableStart = int64 I915_GGTT_BASE
    let tableEnd = int64 (I915_GGTT_BASE + I915_GGTT_SIZE)
    if not (endp <= tableStart || off >= tableEnd) then
        let first = max off tableStart
        let last = min endp tableEnd
        let ps = int64 I915_GGTT_PTE_SIZE
        let mutable pteOff = tableStart + ((first - tableStart) / ps) * ps
        while pteOff < last do
            if pteOff + ps <= g.Bar0Len then
                let pte = g.Bar0.GetU64(int pteOff)
                let page = (pteOff - tableStart) / ps
                Lint.onPte g page pte
                // System page, or (dGPU) LMEM page tagged by Mem.LocalTag.
                match Mem.ggttPte g pte with
                | ValueSome a -> g.Ggtt.[page] <- a
                | ValueNone -> g.Ggtt.Remove page |> ignore
                if g.Opts.TraceAccess && g.GgttLogCount < 32 then
                    g.Log($"[vfio-fakegpu] i915 ggtt-pte page=0x{page:x} pte=0x{pte:x16}")
                    g.GgttLogCount <- g.GgttLogCount + 1
            pteOff <- pteOff + ps

/// Store GGTT PTEs `firstIdx..` as if written through the GSM (BAR0
/// I915_GGTT_BASE + 8 * idx) and update the page tracking: the CS side of
/// MI_UPDATE_GTT (MTL under a hypervisor binds through the ring).
let updateEntries (g: Gpu) (firstIdx: int) (ptes: uint64[]) =
    let off = int64 I915_GGTT_BASE + int64 firstIdx * int64 I915_GGTT_PTE_SIZE
    let len = int64 ptes.Length * int64 I915_GGTT_PTE_SIZE
    if firstIdx >= 0 && off + len <= int64 (I915_GGTT_BASE + I915_GGTT_SIZE) && off + len <= g.Bar0Len then
        let data = Array.zeroCreate<byte> (int len)
        ptes |> Array.iteri (fun i pte -> System.Buffer.BlockCopy(System.BitConverter.GetBytes pte, 0, data, 8 * i, 8))
        g.Bar0.Write(off, data, 0, data.Length)
        ggttWrite g off data

/// Python _i915_ggtt_read: None on a missing PTE or unmapped DMA.
let ggttRead (g: Gpu) (address: int64) (count: int) : byte[] option =
    let out = Array.zeroCreate<byte> count
    let pageSize = int64 I915_GGTT_PAGE_SIZE
    let mutable cursor = address
    let mutable filled = 0
    let mutable ok = true
    while ok && filled < count do
        let page = cursor / pageSize
        let pageOff = cursor % pageSize
        match g.Ggtt.TryGetValue page with
        | false, _ ->
            if g.Opts.TraceAccess && not g.ScanoutLogged then
                g.Log($"[vfio-fakegpu] i915 scanout missing ggtt page=0x{page:x}")
                g.ScanoutLogged <- true
            ok <- false
        | true, phys ->
            let chunk = int (min (int64 (count - filled)) (pageSize - pageOff))
            match Mem.readBytes g (phys + uint64 pageOff) chunk with
            | None -> ok <- false
            | Some d ->
                System.Buffer.BlockCopy(d, 0, out, filled, chunk)
                cursor <- cursor + int64 chunk
                filled <- filled + chunk
    if ok then Some out else None

let private translate (g: Gpu) (address: int64) =
    match g.Ggtt.TryGetValue(address / int64 I915_GGTT_PAGE_SIZE) with
    | true, phys -> Some(phys + uint64 (address % int64 I915_GGTT_PAGE_SIZE))
    | _ -> None

/// Write bytes at a GGTT address (does not cross pages for <= 8-byte aligned writes).
let ggttWriteBytes (g: Gpu) (address: int64) (data: byte[]) =
    let mutable i = 0
    while i < data.Length do
        let a = address + int64 i
        let n = min (data.Length - i) (int (int64 I915_GGTT_PAGE_SIZE - a % int64 I915_GGTT_PAGE_SIZE))
        match translate g a with
        | Some phys -> Mem.writeBytes g phys data.[i .. i + n - 1] |> ignore
        | None -> ()
        i <- i + n

let ggttWrite32 (g: Gpu) (address: int64) (v: uint32) = ggttWriteBytes g address (System.BitConverter.GetBytes v)

let ggttRead32 (g: Gpu) (address: int64) : uint32 option =
    ggttRead g address 4 |> Option.map (fun b -> System.BitConverter.ToUInt32(b, 0))
