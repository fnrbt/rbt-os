/// dma.fs: memory a device reads or writes. Drivers get a DmaBuf (CPU view + device view + size) and never see
/// page addresses. IOMMU-ready: DmaAddr may differ from the physical address. After page.fs and ipc.fs.
[<AutoOpen>]
module Dma
[<Struct>] type DmaBuf = { K: KPtr; Dma: DmaAddr; Size: int64<bytes> }
/// Zeroed, physically contiguous, cache-coherent (WB) pages (V: rings, SQ/CQ/PRP, command lists; N2: descriptors)
val dmaPages : int<pages> -> DmaBuf                      // 4 KiB granular, page aligned; panics on OOM (boot-time rings)
val dmaPagesTry : int<pages> -> DmaBuf voption          // runtime allocations (V)
val dmaFree : DmaBuf -> unit
val dmaAt : DmaBuf -> int64<bytes> -> DmaAddr
val dmaKAt : DmaBuf -> int64<bytes> -> KPtr
/// Descriptor ring of `count` entries of a RawOverlay record type 'T (layout from the record)
[<Struct>] type DmaRing = { Buf: DmaBuf; Count: int; Entry: int<bytes> }
val dmaRing<'T> : count: int -> DmaRing
val ringSlot<'T> : DmaRing -> index: int -> 'T          // overlayAt on the ring's memory
val ringSlotDma : DmaRing -> index: int -> DmaAddr
/// Arrays of device addresses in DMA memory (xHCI DCBAA, scratchpad array): 64-bit LE at index i (L)
val dmaWrAddrAt : DmaBuf -> index: int -> DmaAddr -> unit
/// Publish a descriptor/TRB: write all fields, dmaWmb, then the ownership/cycle word LAST (L, V, N2)
val ringPublish32 : DmaRing -> index: int -> ownOff: int<bytes> -> ownValue: int -> unit
// ---- IPC buffers (ref-counted, shared) as DMA memory ----
val bufAddrK : BufH -> KPtr
val bufAtK : BufH -> int64<bytes> -> KPtr
val bufDmaK : BufH -> int64<bytes> -> DmaAddr
val bufSize : BufH -> int64<bytes>
val bufAsDma : BufH -> DmaBuf
// driver-visible BufH set (ipc, M): bufH (int -> BufH), bufValid, bufCap, bufRetain, bufRelease
val msgH : int -> MsgH                                   // ring reads deliver ints today (V)
// ---- message payloads (until MsgH carries typed payloads) ----
val msgPayloadK : MsgH -> KPtr                           // (T, V, A6)
val msgRdI64 : MsgH -> int<bytes> -> int64               // any 4-aligned offset (J3)
val msgWrI64 : MsgH -> int<bytes> -> int64 -> unit
