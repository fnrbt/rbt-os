/// GT memory access for the engines: GGTT and per-context PPGTT (Gen8+
/// 4-level, 48-bit) address translation as the Gen12 (Xe-LP) GAM does it,
/// over the guest-physical DMA interface.
///
/// PPGTT walk (i915 gen8_ppgtt.c / intel_gtt.h):
///   PML4[47:39] -> PDP[38:30] -> PD[29:21] -> PT[20:12]
///   entries: bit0 PRESENT, bit1 RW, bits 47:12 address
///   PDP entry bit7 PS: 1 GiB page; PD entry bit7 PS (GEN8_PDE_PS_2M): 2 MiB
///   page; PD entry bit11 (GEN8_PDE_IPS_64K): the page table holds 64 KiB
///   entries, the hardware uses only every 16th PTE (index rounded down).
///   A write through a PTE without RW is dropped (read-only objects).
///
/// Physical pages are cached for the duration of one engine slice
/// (`BeginSlice`): CPU writes cannot interleave with a slice (the model runs
/// under its lock), and GPU writes go through the cache (write-through).
module FakeGpu.Ppgtt

open System
open System.Collections.Generic

/// An engine address space: GGTT, or a PPGTT rooted at a PML4 (physical).
[<Struct>]
type Space =
    | Ggtt
    | Ppgtt of pml4: uint64

[<Struct>]
type Fault = { Va: uint64; Write: bool; Level: int }

let private PAGE = 4096UL
let private ADDR = 0x0000_FFFF_FFFF_F000UL

type GtMem(g: Gpu) =
    let pages = Dictionary<uint64, byte[]>()
    // (space key, va page) -> phys page | read-only flag in bit 0
    let tlb = Dictionary<struct (uint64 * uint64), uint64>()
    let mutable faults = 0L

    /// Guest-physical page (cached for the slice), or null if not readable.
    member _.PhysPage(pa: uint64) : byte[] =
        let p = pa &&& ~~~(PAGE - 1UL)
        match pages.TryGetValue p with
        | true, b -> b
        | _ ->
            let b = Array.zeroCreate<byte> 4096
            if Mem.read g p b 0 4096 then
                pages.[p] <- b
                b
            else null

    member this.PhysRead64(pa: uint64) =
        let b = this.PhysPage pa
        if isNull b then 0UL else BitConverter.ToUInt64(b, int (pa &&& 0xFF8UL))

    /// Write guest-physical bytes (within one page) and keep the cache coherent.
    member _.PhysWrite(pa: uint64, src: byte[], off: int, len: int) =
        // (System memory: the cache follows whenever DMA exists, as before.)
        if Mem.write g pa src off len || g.Dma.IsSome then
            match pages.TryGetValue(pa &&& ~~~(PAGE - 1UL)) with
            | true, b -> Buffer.BlockCopy(src, off, b, int (pa &&& (PAGE - 1UL)), len)
            | _ -> ()

    member _.Faults = faults
    member val LastFault = { Va = 0UL; Write = false; Level = -1 } with get, set

    /// Drop cached memory and translations (start of a slice, TLB invalidate).
    member _.BeginSlice() =
        pages.Clear()
        tlb.Clear()
    member _.InvalidateTlb() = tlb.Clear()

    /// XeHP (DG2) PPGTT walk.  Every paging structure lives in device-local
    /// memory (i915 alloc_pt_lmem; the PML4 root and PDEs carry no LM bit),
    /// so table addresses are LMEM offsets.  Leaf entries (PTE, 2M PDE, 1G
    /// PDPE) select LMEM with GEN12_PPGTT_PTE_LM (bit 11), else system memory.
    /// GEN12_PDE_64K (PDE bit 6): compact page table, 32 entries of 64 KiB;
    /// GEN12_PTE_PS64 (PTE bit 8) is a TLB hint over 16 filled 4K entries.
    member this.WalkXeHp(root: uint64, va: uint64) : uint64 =
        let idx (shift: int) = (va >>> shift) &&& 0x1FFUL
        let tbl (e: uint64) = (e &&& ADDR) ||| Mem.LocalTag
        let leaf (e: uint64) (mask: uint64) (off: uint64) =
            (Mem.ppgttAddr g e mask + off) ||| (if e &&& 2UL = 0UL then 1UL else 0UL)
        let pml4e = this.PhysRead64(tbl root + 8UL * idx 39)
        if pml4e &&& 1UL = 0UL then UInt64.MaxValue
        else
        let pdpe = this.PhysRead64(tbl pml4e + 8UL * idx 30)
        if pdpe &&& 1UL = 0UL then UInt64.MaxValue
        elif pdpe &&& 0x80UL <> 0UL then leaf pdpe (ADDR &&& ~~~0x3FFF_FFFFUL) (va &&& 0x3FFF_F000UL)
        else
        let pde = this.PhysRead64(tbl pdpe + 8UL * idx 21)
        if pde &&& 1UL = 0UL then UInt64.MaxValue
        elif pde &&& 0x80UL <> 0UL then leaf pde (ADDR &&& ~~~0x1F_FFFFUL) (va &&& 0x1F_F000UL)
        elif pde &&& 0x40UL <> 0UL then
            let pte = this.PhysRead64(tbl pde + 8UL * (idx 12 >>> 4))
            if pte &&& 1UL = 0UL then UInt64.MaxValue
            else leaf pte (ADDR &&& ~~~0xFFFFUL) (va &&& 0xF000UL)
        else
            let pte = this.PhysRead64(tbl pde + 8UL * idx 12)
            if pte &&& 1UL = 0UL then UInt64.MaxValue
            else leaf pte ADDR 0UL

    /// Translate a GPU virtual address.  Returns phys | 1 if read-only,
    /// UInt64.MaxValue if not mapped.
    member this.Walk(space: Space, va: uint64) : uint64 =
        let vpage = va &&& 0x0000_FFFF_FFFF_F000UL
        let key = struct ((match space with Ggtt -> 1UL | Ppgtt r -> r), vpage)
        match tlb.TryGetValue key with
        | true, v -> v
        | _ ->
            let r =
                match space with
                | Ggtt ->
                    if vpage >= (1UL <<< 32) then UInt64.MaxValue
                    else
                        match g.Ggtt.TryGetValue(int64 (vpage >>> 12)) with
                        | true, phys -> phys
                        | _ -> UInt64.MaxValue
                | Ppgtt root when g.Desc.IsDgfx -> this.WalkXeHp(root, va)
                | Ppgtt root ->
                    let idx (shift: int) = (va >>> shift) &&& 0x1FFUL
                    let pml4e = this.PhysRead64((root &&& ADDR) + 8UL * idx 39)
                    if pml4e &&& 1UL = 0UL then UInt64.MaxValue
                    else
                    let pdpe = this.PhysRead64((pml4e &&& ADDR) + 8UL * idx 30)
                    if pdpe &&& 1UL = 0UL then UInt64.MaxValue
                    elif pdpe &&& 0x80UL <> 0UL then
                        (Mem.ppgttAddr g pdpe (ADDR &&& ~~~0x3FFF_FFFFUL) + (va &&& 0x3FFF_F000UL))
                        ||| (if pdpe &&& 2UL = 0UL then 1UL else 0UL)
                    else
                    let pde = this.PhysRead64((pdpe &&& ADDR) + 8UL * idx 21)
                    if pde &&& 1UL = 0UL then UInt64.MaxValue
                    elif pde &&& 0x80UL <> 0UL then
                        (Mem.ppgttAddr g pde (ADDR &&& ~~~0x1F_FFFFUL) + (va &&& 0x1F_F000UL))
                        ||| (if pde &&& 2UL = 0UL then 1UL else 0UL)
                    elif pde &&& 0x800UL <> 0UL then
                        // 64K page table: every 16th entry, 64K-aligned target.
                        let pte = this.PhysRead64((pde &&& ADDR) + 8UL * (idx 12 &&& ~~~0xFUL))
                        if pte &&& 1UL = 0UL then UInt64.MaxValue
                        else (Mem.ppgttAddr g pte (ADDR &&& ~~~0xFFFFUL) + (va &&& 0xF000UL)) ||| (if pte &&& 2UL = 0UL then 1UL else 0UL)
                    else
                        let pte = this.PhysRead64((pde &&& ADDR) + 8UL * idx 12)
                        if pte &&& 1UL = 0UL then UInt64.MaxValue
                        else Mem.ppgttAddr g pte ADDR ||| (if pte &&& 2UL = 0UL then 1UL else 0UL)
            tlb.[key] <- r
            r

    /// Engine id (class << 3 | instance) of the engine whose accesses go
    /// through this GtMem right now (set by the CS before each slice).
    member val EngineId = 0u with get, set

    /// Gen12 fault reporting (i915 gen8_check_faults with GEN12_* regs):
    /// GEN12_RING_FAULT_REG 0xCEC4 = engine id 16:12 | SRCID 10:3 | type 2:1
    /// | valid 0, VA in GEN12_FAULT_TLB_DATA0 0xCEB8 (VA 43:12) / DATA1 0xCEBC
    /// (VA 47:44, bit 4 = GGTT).  The first fault is held until software
    /// clears the valid bit (i915: rmw clearing RING_FAULT_VALID).  Type 0:
    /// page not present, 1: write to a read-only page.
    member private this.Latch(space: Space, va: uint64, faultType: uint32) =
        let faultReg, dataReg = if g.Desc.GraphicsVer = 900 then 0x4094, 0x4B10 else 0xCEC4, 0xCEB8
        if g.U32 faultReg &&& 1u = 0u then
            let ggtt = match space with Ggtt -> 0x10u | _ -> 0u
            g.Put(dataReg, uint32 ((va >>> 12) &&& 0xFFFFFFFFUL))
            g.Put(dataReg + 4, (uint32 (va >>> 44) &&& 0xFu) ||| ggtt)
            g.Put(faultReg, ((this.EngineId &&& 0x1Fu) <<< 12) ||| ((faultType &&& 3u) <<< 1) ||| 1u)

    member private this.Fault(space: Space, va: uint64, write: bool) =
        this.Latch(space, va, 0u)
        faults <- faults + 1L
        this.LastFault <- { Va = va; Write = write; Level = 0 }
        if faults <= 8L then
            let kind = if write then "write" else "read"
            g.Log($"[vfio-fakegpu] i915 gt page fault va=0x{va:x} {kind}")

    /// Read `len` bytes at a GPU VA into dst.  Unmapped pages read as zero
    /// (scratch); returns false if any page was unmapped.
    member this.Read(space: Space, va: uint64, dst: byte[], dstOff: int, len: int) : bool =
        let mutable ok = true
        let mutable done' = 0
        while done' < len do
            let a = (va + uint64 done') &&& 0x0000_FFFF_FFFF_FFFFUL
            let po = int (a &&& 0xFFFUL)
            let n = min (len - done') (4096 - po)
            let t = this.Walk(space, a)
            let page = if t = UInt64.MaxValue then null else this.PhysPage(t &&& ~~~0xFFFUL)
            if isNull page then
                if t = UInt64.MaxValue then this.Fault(space, a, false)
                ok <- false
                Array.Clear(dst, dstOff + done', n)
            else Buffer.BlockCopy(page, po, dst, dstOff + done', n)
            done' <- done' + n
        ok

    /// Write bytes at a GPU VA; writes to unmapped or read-only pages are dropped.
    member this.Write(space: Space, va: uint64, src: byte[], srcOff: int, len: int) : bool =
        let mutable ok = true
        let mutable done' = 0
        while done' < len do
            let a = (va + uint64 done') &&& 0x0000_FFFF_FFFF_FFFFUL
            let po = int (a &&& 0xFFFUL)
            let n = min (len - done') (4096 - po)
            let t = this.Walk(space, a)
            if t = UInt64.MaxValue then
                this.Fault(space, a, true)
                ok <- false
            elif t &&& 1UL <> 0UL then                           // read-only PTE: dropped, reported
                this.Latch(space, a, 1u)
                ok <- false
            else this.PhysWrite((t &&& ~~~0xFFFUL) + uint64 po, src, srcOff + done', n)
            done' <- done' + n
        ok

    member this.Read32(space: Space, va: uint64) : uint32 =
        let a = va &&& 0x0000_FFFF_FFFF_FFFFUL
        let po = int (a &&& 0xFFFUL)
        if po <= 4092 then
            let t = this.Walk(space, a)
            let page = if t = UInt64.MaxValue then null else this.PhysPage(t &&& ~~~0xFFFUL)
            if isNull page then
                if t = UInt64.MaxValue then this.Fault(space, a, false)
                0u
            else BitConverter.ToUInt32(page, po)
        else
            let b = Array.zeroCreate 4
            this.Read(space, va, b, 0, 4) |> ignore
            BitConverter.ToUInt32(b, 0)

    member this.Read64(space: Space, va: uint64) : uint64 =
        let b = Array.zeroCreate 8
        this.Read(space, va, b, 0, 8) |> ignore
        BitConverter.ToUInt64(b, 0)

    member this.Write32(space: Space, va: uint64, v: uint32) =
        this.Write(space, va, BitConverter.GetBytes v, 0, 4) |> ignore
    member this.Write64(space: Space, va: uint64, v: uint64) =
        this.Write(space, va, BitConverter.GetBytes v, 0, 8) |> ignore

    /// Command fetch: the page holding `va` (null if unmapped) and the offset in it.
    member this.FetchPage(space: Space, va: uint64) : struct (byte[] * int) =
        let a = va &&& 0x0000_FFFF_FFFF_FFFFUL
        let t = this.Walk(space, a)
        if t = UInt64.MaxValue then struct (null, 0)
        else struct (this.PhysPage(t &&& ~~~0xFFFUL), int (a &&& 0xFFFUL))
