/// Host build: the page.fs functions layer files call (dev.fs: DMA pages, BAR mapping), over HostMem.
/// page.fs is the kernel's allocator, not part of the layer, so the host fakes it. Compiled after addr.fs.
[<AutoOpen>]
module HostPage
open HostLayer

let private paddr (p: int64) : PAddr = LanguagePrimitives.Int64WithMeasure p
let private kptr (k: int64) : KPtr = LanguagePrimitives.Int64WithMeasure k
let private allocated = System.Collections.Generic.HashSet<int64>()

/// `count` zeroed, contiguous 4 KiB pages (a guard page follows); 0 if count <= 0.
let pageAllocContiguousP (count: int) : PAddr =
    if count <= 0 then paddr 0L
    else
        let p = HostMem.allocPhys (int64 count * 4096L)
        for i in 0 .. count - 1 do allocated.Add(p + int64 i * 4096L) |> ignore
        paddr p
let pageAllocContiguousK (count: int) : KPtr =
    let p = pageAllocContiguousP count
    if int64 p = 0L then kptr 0L else kptr (HostMem.physToKva (int64 p))
let pageFreeP (p: PAddr) =
    if not (allocated.Remove(int64 p)) then
        raise (HostFault(sprintf "pageFreeP 0x%X: not an allocated page" (int64 p)))
    HostMem.freePhys (int64 p) 4096L
let pageFreeK (k: KPtr) = pageFreeP (paddrOfKva k)
/// Identity mapping is implicit on the host (RAM and device windows are mapped by HostMem).
/// Like page.fs, return 1 for success.
let pageMapIdentityRangeP (_: PAddr) (_: int) : int = 1
/// Write-back variant (RC.29 dev.fs barMapMem); same on the host.
let pageMapIdentityRangeWbP (_: PAddr) (_: int) : int = 0
/// Nothing to unmap on the host; nothing is ever reported mapped (RC.29 dev.fs).
let pageUnmapRangeP (_: PAddr) (_: int) = ()
let pageAnyMappedP (_: PAddr) (_: int) : int = 0
/// No TLB on the host (page.fs, M7a).
let pageTlbFlushAll () = ()
