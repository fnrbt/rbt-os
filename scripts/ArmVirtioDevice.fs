/// Host-only virtio-mmio window. The device walks bus addresses, not the driver's pointers.
module ArmVirtioDevice

open System
open System.Collections.Generic
open HostLayer

let fault text = raise (HostFault text)

// ---- Device ----

let dmaBytes (at: int64) count =
    let bytes = Array.zeroCreate<byte> count
    HostMem.dmaRead at bytes 0 count
    bytes
let dmaPut (at: int64) (bytes: byte[]) = HostMem.dmaWrite at bytes 0 bytes.Length
let dma16 at = BitConverter.ToUInt16(dmaBytes at 2, 0)

type Descriptor = { Addr: int64; Size: uint32; Flags: uint16; Next: uint16 }
/// One chain as the device saw it: Sent is all the device-readable data, Written a byte count.
type Request = { Chain: Descriptor list; Sent: byte[]; Written: int }
/// How the used entry differs from an honest one, and how far the used index moves.
type Completion = { IdOf: uint32 -> uint32; LenOf: uint32 -> uint32; Step: uint16 }
let honest = { IdOf = id; LenOf = id; Step = 1us }

/// Byte `i` of what the device writes for its request number `serial` (from 0).
let filler serial i = byte (serial * 37 + i * 7 + 0x51)

/// One queue. The register and DMA checks are independent of the driver under test.
type Device(queue: uint64) =
    let accepted = [| 0u; 0u |]
    let address = Dictionary<int, uint32>()
    let mutable featureSel = 0u
    let mutable driverSel = 0u
    let mutable queueSel = 0u
    let mutable irq = 0u
    let mutable usedIdx = 0us
    member val OfferLow = 0x244u with get, set           // FLUSH (0x200) and two others
    member val OfferHigh = 0x5u with get, set            // VERSION_1 and RING_PACKED
    member val RejectFeatures = false with get, set
    member val NumMax = 16u with get, set
    member val Ready = 0u with get, set
    member val Completion = honest with get, set
    member val Status = 0u with get, set
    member val Num = 0u with get, set
    member _.Accepted = List.ofArray accepted
    member val StatusWrites = ResizeArray<uint32>()
    member val Requests = ResizeArray<Request>()
    member val RefuseReset = false with get, set
    member val Config : int -> int64 = (fun off -> fault (sprintf "unexpected config read 0x%x" off)) with get, set
    member val Respond : Descriptor list -> byte[] -> int -> byte[] =
        (fun _ _ size -> Array.init size (filler (int usedIdx))) with get, set
    member _.AddressWrites = address.Count
    /// A queue address from its low/high register pair: 0x80 descriptors, 0x90 avail, 0xA0 used.
    member _.Area offset = (int64 address.[offset + 4] <<< 32) ||| int64 address.[offset]
    member d.AvailIdx = dma16 (d.Area 0x90 + 2L)

    member private d.Notify(value: uint32) : unit =
        if uint64 value <> queue || d.Status <> 15u || d.Ready <> 1u then fault "notify of a queue that is not live"
        if d.AvailIdx <> usedIdx + 1us then fault "avail index did not advance by one"
        let slot = int64 usedIdx % int64 d.Num
        let head = dma16 (d.Area 0x90 + 4L + 2L * slot)
        let rec walk (index: uint16) (left: uint32) : Descriptor list =
            if left = 0u || uint32 index >= d.Num then fault "descriptor chain is cyclic or out of range"
            let raw = dmaBytes (d.Area 0x80 + 16L * int64 index) 16
            let item =
                { Addr = BitConverter.ToInt64(raw, 0); Size = BitConverter.ToUInt32(raw, 8)
                  Flags = BitConverter.ToUInt16(raw, 12); Next = BitConverter.ToUInt16(raw, 14) }
            if item.Size = 0u || item.Size > 4096u then fault "descriptor length"
            item :: (if item.Flags &&& 1us <> 0us then walk item.Next (left - 1u) else [])
        let chain = walk head d.Num
        let sent = ResizeArray<byte>()
        let mutable written = 0
        for item in chain do
            if item.Flags &&& 2us <> 0us then
                written <- written + int item.Size
            elif written > 0 then fault "readable descriptor after a writable one"
            else sent.AddRange(dmaBytes item.Addr (int item.Size))
        let request = sent.ToArray()
        let response = d.Respond chain request written
        if response.Length > written then fault "device reply larger than the writable chain"
        written <- 0
        for item in chain do
            if item.Flags &&& 2us <> 0us && written < response.Length then
                let n = min (int item.Size) (response.Length - written)
                HostMem.dmaWrite item.Addr response written n
                written <- written + n
        d.Requests.Add { Chain = chain; Sent = request; Written = written }
        let entry = d.Area 0xA0 + 4L + 8L * (int64 usedIdx % int64 d.Num)
        dmaPut entry (BitConverter.GetBytes(d.Completion.IdOf(uint32 head)))
        dmaPut (entry + 4L) (BitConverter.GetBytes(d.Completion.LenOf(uint32 written)))
        usedIdx <- usedIdx + d.Completion.Step
        dmaPut (d.Area 0xA0 + 2L) (BitConverter.GetBytes usedIdx)
        irq <- 1u

    member private d.SetStatus(value: uint32) : unit =
        d.StatusWrites.Add value
        if value = 0u then
            Array.fill accepted 0 2 0u
            address.Clear()
            d.Ready <- 0u
            d.Num <- 0u
            irq <- 0u
            usedIdx <- 0us
        let refused =
            d.RejectFeatures || accepted.[0] &&& ~~~d.OfferLow <> 0u || accepted.[1] &&& ~~~d.OfferHigh <> 0u
            || accepted.[1] &&& 1u = 0u
        d.Status <- if refused then value &&& ~~~8u else value

    interface IIoWindow with
        member d.Read(off, width) =
            if width <> 4 then fault "register access is not 32 bits"
            match int off with
            | 0x000 -> 0x74726976L
            | 0x004 | 0x008 -> 2L                        // version 2, block device
            | 0x010 -> int64 (match featureSel with 0u -> d.OfferLow | 1u -> d.OfferHigh | _ -> 0u)
            | 0x034 -> if uint64 queueSel = queue then int64 d.NumMax else 0L
            | 0x044 -> int64 d.Ready
            | 0x060 -> int64 irq
            | 0x070 -> int64 d.Status
            | 0xfc | 0x100 | 0x104 as offset -> d.Config offset
            | other -> fault (sprintf "read of register 0x%x" other)
        member d.Write(off, width, raw) =
            if width <> 4 then fault "register access is not 32 bits"
            let value = uint32 raw
            match int off with
            | 0x014 -> featureSel <- value
            | 0x020 ->
                if d.Status &&& 8u <> 0u then fault "feature write after FEATURES_OK"
                accepted.[int driverSel] <- value
            | 0x024 -> driverSel <- value
            | 0x030 -> queueSel <- value
            | 0x050 -> d.Notify value
            | 0x064 -> irq <- irq &&& ~~~value
            | 0x070 when value = 0u && d.RefuseReset -> d.StatusWrites.Add value
            | 0x070 -> d.SetStatus value
            | 0x038 | 0x044 | 0x080 | 0x084 | 0x090 | 0x094 | 0x0A0 | 0x0A4 as register ->
                if uint64 queueSel <> queue then fault "write to a queue that does not exist"
                if register = 0x044 then d.Ready <- value
                elif d.Ready <> 0u then fault "queue changed while ready"
                elif register = 0x038 then
                    if value = 0u || value > d.NumMax || value &&& (value - 1u) <> 0u then fault "invalid queue size"
                    d.Num <- value
                else address.[register] <- value
            | other -> fault (sprintf "write of register 0x%x" other)
