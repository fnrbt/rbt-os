/// Host build: the simulated machine the layer runs on. Physical RAM is sparse 4 KiB pages; the kernel sees
/// it at KvaBase + phys, devices at DmaBase + phys, so a driver that hands a device a kernel address (or reads
/// through a bus address) touches unmapped memory and fails loudly instead of silently working.
/// MMIO windows live in their own VA range and dispatch to device models; port I/O has its own registry.
namespace HostLayer

open System
open System.Collections.Generic

/// An access the simulated machine cannot satisfy: unmapped address, misaligned window access, or an
/// operation the host build does not model.
exception HostFault of string

/// A register window (MMIO BAR, port range): offsets are relative to the window start; width 1/2/4/8.
type IIoWindow =
    abstract Read : off: int64 * width: int -> int64
    abstract Write : off: int64 * width: int * value: int64 -> unit

module HostMem =
    /// Kernel virtual = KvaBase + phys (high half, like the real kernel's direct map would be).
    let KvaBase = 0x7F00_0000_0000_0000L
    /// Device bus address = DmaBase + phys (an IOMMU-style offset; identity on the real machine today).
    let DmaBase = 0x0000_4000_0000_0000L
    /// MMIO windows are mapped at MmioBase + n * MmioStride.
    let MmioBase = 0x7E00_0000_0000_0000L
    let MmioStride = 0x0000_0100_0000_0000L
    let PageSize = 4096L
    /// Physical RAM the host machine hands out starts here (low memory is left unmapped: a null-ish pointer faults).
    let PhysStart = 0x0010_0000L

    let private pages = Dictionary<int64, byte[]>()
    let mutable private nextPhys = PhysStart
    let private windows = ResizeArray<int64 * int64 * IIoWindow>()   // (kva start, size, window)
    let private ports = ResizeArray<int * int * IIoWindow>()         // (first port, count, window)

    let private fault fmt = Printf.ksprintf (fun s -> raise (HostFault s)) fmt

    /// Allocate `bytes` (rounded up to pages) of zeroed physical RAM; returns the physical address.
    let allocPhys (bytes: int64) : int64 =
        if bytes <= 0L then fault "allocPhys: size %d" bytes
        let n = (bytes + PageSize - 1L) / PageSize
        let p = nextPhys
        for i in 0L .. n - 1L do pages[(p / PageSize) + i] <- Array.zeroCreate (int PageSize)
        // one unmapped guard page between allocations: running off the end faults
        nextPhys <- p + (n + 1L) * PageSize
        p

    /// Unmap physical pages (a freed DMA buffer must not stay readable).
    let freePhys (phys: int64) (bytes: int64) =
        let n = (bytes + PageSize - 1L) / PageSize
        for i in 0L .. n - 1L do pages.Remove((phys / PageSize) + i) |> ignore

    let physToKva (p: int64) = p + KvaBase
    let kvaToPhys (k: int64) =
        let p = k - KvaBase
        if p < 0L || p >= 0x0000_1000_0000_0000L then fault "not a kernel virtual address: 0x%X" k
        p
    let physToDma (p: int64) = p + DmaBase
    let dmaToPhys (d: int64) =
        let p = d - DmaBase
        if p < 0L || p >= 0x0000_1000_0000_0000L then fault "not a device (DMA) address: 0x%X" d
        p

    let private windowPhys = ResizeArray<int64 * int64 * int64>()    // (phys start, size, kva start)
    let mutable private nextBarPhys = 0xE000_0000L

    /// Place a register window in the physical address space (a device BAR); returns its physical base.
    /// The CPU reaches it only through `mmioMap` (Raw.mmioMap), like an uncached ioremap.
    let addWindow (size: int64) (w: IIoWindow) : int64 =
        let size = max PageSize ((size + PageSize - 1L) / PageSize * PageSize)
        let phys = (nextBarPhys + size - 1L) / size * size              // naturally aligned, like a BAR
        nextBarPhys <- phys + size
        let start = MmioBase + int64 windows.Count * MmioStride
        windows.Add((start, size, w))
        windowPhys.Add((phys, size, start))
        phys

    /// Place a register window at a fixed physical address (LAPIC, IOAPIC, ECAM: architectural addresses).
    let addWindowAt (phys: int64) (size: int64) (w: IIoWindow) : int64 =
        let start = MmioBase + int64 windows.Count * MmioStride
        windows.Add((start, size, w))
        windowPhys.Add((phys, size, start))
        phys

    /// Raw.mmioMap: the kernel VA of [phys, phys+size) inside one register window.
    let mmioMap (phys: int64) (size: int64) : int64 =
        let mutable found = None
        for (p, n, k) in windowPhys do
            if phys >= p && phys + size <= p + n then found <- Some(k + (phys - p))
        match found with
        | Some k -> k
        | None -> fault "mmioMap: no device window covers phys 0x%X size 0x%X" phys size

    let mapPorts (first: int) (count: int) (w: IIoWindow) = ports.Add((first, count, w))

    let private windowAt (k: int64) =
        let mutable found = None
        for (s, n, w) in windows do
            if k >= s && k < s + n then found <- Some(w, k - s)
        found

    let private page (phys: int64) (what: string) (addr: int64) =
        match pages.TryGetValue(phys / PageSize) with
        | true, b -> b
        | _ -> fault "%s: unmapped address 0x%X (phys 0x%X)" what addr phys

    // ---- physical RAM access (little-endian; may cross pages) ----
    let readPhys (phys: int64) (width: int) (addr: int64) : int64 =
        let mutable v = 0L
        for i in 0 .. width - 1 do
            let p = phys + int64 i
            let b = page p "read" addr
            v <- v ||| (int64 b[int (p % PageSize)] <<< (8 * i))
        v
    let writePhys (phys: int64) (width: int) (value: int64) (addr: int64) =
        for i in 0 .. width - 1 do
            let p = phys + int64 i
            let b = page p "write" addr
            b[int (p % PageSize)] <- byte ((value >>> (8 * i)) &&& 0xFFL)

    let private signExtendTo32 (width: int) (v: int64) =
        match width with
        | 1 | 2 -> v                        // byte/word reads are zero-extended (rd8/rd16 return 0..255/0..65535)
        | 4 -> int64 (int32 v)              // 32-bit words are held sign-extended (units.fs sx32 convention)
        | _ -> v

    /// A CPU load at a kernel virtual address (RAM or MMIO window). 4-byte results are sign-extended.
    let read (k: int64) (width: int) : int64 =
        match windowAt k with
        | Some(w, off) -> signExtendTo32 width (w.Read(off, width))
        | None -> signExtendTo32 width (readPhys (kvaToPhys k) width k)

    /// A CPU store at a kernel virtual address.
    let write (k: int64) (width: int) (value: int64) =
        match windowAt k with
        | Some(w, off) -> w.Write(off, width, value)
        | None -> writePhys (kvaToPhys k) width value k

    // ---- device side (DMA): bus addresses only ----
    let dmaRead (d: int64) (buf: byte[]) (off: int) (len: int) =
        let p = dmaToPhys d
        for i in 0 .. len - 1 do buf[off + i] <- byte (readPhys (p + int64 i) 1 d)
    let dmaWrite (d: int64) (buf: byte[]) (off: int) (len: int) =
        let p = dmaToPhys d
        for i in 0 .. len - 1 do writePhys (p + int64 i) 1 (int64 buf[off + i]) d

    // ---- port I/O ----
    let private portAt (port: int) =
        let mutable found = None
        for (f, n, w) in ports do
            if port >= f && port < f + n then found <- Some(w, port - f)
        match found with
        | Some x -> x
        | None -> fault "port I/O: no device at port 0x%X" port
    let portIn (port: int) (width: int) : int =
        let w, off = portAt port
        int (w.Read(int64 off, width))
    let portOut (port: int) (width: int) (value: int) =
        let w, off = portAt port
        w.Write(int64 off, width, int64 value)

    /// Forget all memory, windows and ports (each test starts from an empty machine).
    let reset () =
        pages.Clear()
        nextPhys <- PhysStart
        windows.Clear()
        windowPhys.Clear()
        nextBarPhys <- 0xE000_0000L
        ports.Clear()
