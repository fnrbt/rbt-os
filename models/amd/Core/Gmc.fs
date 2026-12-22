/// GMC v9: the two VM hubs (GFXHUB in GC 9.1, MMHUB 9.1) of a Raven APU.
/// Each hub owns its MC_VM aperture registers, 16 VM contexts, 18 invalidation
/// engines and a page-table walker.  Translation (MC/VM address + VMID ->
/// guest-physical) follows the gfx9 rules amdgpu programs (gmc_v9_0.c,
/// gfxhub_v1_0.c, mmhub_v1_0.c):
///  * VMID 0: GART range -> flat PTE table at CONTEXT0_PAGE_TABLE_BASE; FB
///    aperture -> FB_OFFSET-relative; AGP aperture; else the default page.
///  * VMID 1..15: multi-level walk (PAGE_TABLE_DEPTH + 1 levels of 9 bits +
///    BLOCK_SIZE), PDE bit 54 (P) = huge page, PTE bit 0 VALID.
namespace FakeAmd

open System.Collections.Generic

type HubKind = GfxHub | MmHub

[<Struct>]
type Xlate =
    | Phys of uint64
    | Fault of reason: string

/// Register layout of one hub: absolute dword addresses.
type HubRegs =
    { L2Cntl: int; L2Cntl2: int; L2Cntl3: int; L2Status: int; L2Cntl4: int
      FaultCntl: int; FaultCntl2: int; FaultStatus: int; FaultAddrLo: int; FaultAddrHi: int
      FaultDefLo: int; FaultDefHi: int
      Ctx0Cntl: int; ContextsDisable: int
      Eng0Sem: int; Eng0Req: int; Eng0Ack: int; Eng0RangeLo: int
      Ctx0PtbLo: int; Ctx0StartLo: int; Ctx0EndLo: int
      FbOffset: int; SysDefLsb: int; SysDefMsb: int
      FbBase: int; FbTop: int; AgpTop: int; AgpBot: int; AgpBase: int
      SysLow: int; SysHigh: int; L1TlbCntl: int }

module HubRegs =
    open FakeAmd.RavenRegs
    let gfx : HubRegs =
        { L2Cntl = Gc.VM_L2_CNTL; L2Cntl2 = Gc.VM_L2_CNTL2; L2Cntl3 = Gc.VM_L2_CNTL3; L2Status = Gc.VM_L2_STATUS
          L2Cntl4 = Gc.VM_L2_CNTL4
          FaultCntl = Gc.VM_L2_PROTECTION_FAULT_CNTL; FaultCntl2 = Gc.VM_L2_PROTECTION_FAULT_CNTL2
          FaultStatus = Gc.VM_L2_PROTECTION_FAULT_STATUS
          FaultAddrLo = Gc.VM_L2_PROTECTION_FAULT_ADDR_LO32; FaultAddrHi = Gc.VM_L2_PROTECTION_FAULT_ADDR_HI32
          FaultDefLo = Gc.VM_L2_PROTECTION_FAULT_DEFAULT_ADDR_LO32; FaultDefHi = Gc.VM_L2_PROTECTION_FAULT_DEFAULT_ADDR_HI32
          Ctx0Cntl = Gc.VM_CONTEXT0_CNTL; ContextsDisable = Gc.VM_CONTEXTS_DISABLE
          Eng0Sem = Gc.VM_INVALIDATE_ENG0_SEM; Eng0Req = Gc.VM_INVALIDATE_ENG0_REQ; Eng0Ack = Gc.VM_INVALIDATE_ENG0_ACK
          Eng0RangeLo = Gc.VM_INVALIDATE_ENG0_ADDR_RANGE_LO32
          Ctx0PtbLo = Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32; Ctx0StartLo = Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32
          Ctx0EndLo = Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32
          FbOffset = Gc.MC_VM_FB_OFFSET; SysDefLsb = Gc.MC_VM_SYSTEM_APERTURE_DEFAULT_ADDR_LSB
          SysDefMsb = Gc.MC_VM_SYSTEM_APERTURE_DEFAULT_ADDR_MSB
          FbBase = Gc.MC_VM_FB_LOCATION_BASE; FbTop = Gc.MC_VM_FB_LOCATION_TOP
          AgpTop = Gc.MC_VM_AGP_TOP; AgpBot = Gc.MC_VM_AGP_BOT; AgpBase = Gc.MC_VM_AGP_BASE
          SysLow = Gc.MC_VM_SYSTEM_APERTURE_LOW_ADDR; SysHigh = Gc.MC_VM_SYSTEM_APERTURE_HIGH_ADDR
          L1TlbCntl = Gc.MC_VM_MX_L1_TLB_CNTL }
    let mm : HubRegs =
        { L2Cntl = Mmhub.VM_L2_CNTL; L2Cntl2 = Mmhub.VM_L2_CNTL2; L2Cntl3 = Mmhub.VM_L2_CNTL3; L2Status = Mmhub.VM_L2_STATUS
          L2Cntl4 = Mmhub.VM_L2_CNTL4
          FaultCntl = Mmhub.VM_L2_PROTECTION_FAULT_CNTL; FaultCntl2 = Mmhub.VM_L2_PROTECTION_FAULT_CNTL2
          FaultStatus = Mmhub.VM_L2_PROTECTION_FAULT_STATUS
          FaultAddrLo = Mmhub.VM_L2_PROTECTION_FAULT_ADDR_LO32; FaultAddrHi = Mmhub.VM_L2_PROTECTION_FAULT_ADDR_HI32
          FaultDefLo = Mmhub.VM_L2_PROTECTION_FAULT_DEFAULT_ADDR_LO32; FaultDefHi = Mmhub.VM_L2_PROTECTION_FAULT_DEFAULT_ADDR_HI32
          Ctx0Cntl = Mmhub.VM_CONTEXT0_CNTL; ContextsDisable = Mmhub.VM_CONTEXTS_DISABLE
          Eng0Sem = Mmhub.VM_INVALIDATE_ENG0_SEM; Eng0Req = Mmhub.VM_INVALIDATE_ENG0_REQ; Eng0Ack = Mmhub.VM_INVALIDATE_ENG0_ACK
          Eng0RangeLo = Mmhub.VM_INVALIDATE_ENG0_ADDR_RANGE_LO32
          Ctx0PtbLo = Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32; Ctx0StartLo = Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32
          Ctx0EndLo = Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32
          FbOffset = Mmhub.MC_VM_FB_OFFSET; SysDefLsb = Mmhub.MC_VM_SYSTEM_APERTURE_DEFAULT_ADDR_LSB
          SysDefMsb = Mmhub.MC_VM_SYSTEM_APERTURE_DEFAULT_ADDR_MSB
          FbBase = Mmhub.MC_VM_FB_LOCATION_BASE; FbTop = Mmhub.MC_VM_FB_LOCATION_TOP
          AgpTop = Mmhub.MC_VM_AGP_TOP; AgpBot = Mmhub.MC_VM_AGP_BOT; AgpBase = Mmhub.MC_VM_AGP_BASE
          SysLow = Mmhub.MC_VM_SYSTEM_APERTURE_LOW_ADDR; SysHigh = Mmhub.MC_VM_SYSTEM_APERTURE_HIGH_ADDR
          L1TlbCntl = Mmhub.MC_VM_MX_L1_TLB_CNTL }

/// One VM hub.  The SBIOS has programmed the FB location/offset (both hubs
/// hold the same values) before the OS runs.
type VmHub(ctx: Ctx, kind: HubKind, rg: HubRegs, mem: PhysMem, fbMcBase: uint64, useSemaphore: bool) =
    let r = ctx.Regs
    let semOwned = Array.zeroCreate<bool> 18
    let mutable faultLatched = false
    let u64 lo hi = uint64 r.[lo] ||| (uint64 r.[hi] <<< 32)
    let ptb vmid = u64 (rg.Ctx0PtbLo + 2 * vmid) (rg.Ctx0PtbLo + 2 * vmid + 1)
    let startPfn vmid = u64 (rg.Ctx0StartLo + 2 * vmid) (rg.Ctx0StartLo + 2 * vmid + 1) &&& 0xFFFFFFFFFUL
    let endPfn vmid = u64 (rg.Ctx0EndLo + 2 * vmid) (rg.Ctx0EndLo + 2 * vmid + 1) &&& 0xFFFFFFFFFUL
    let fbStart () = uint64 (r.[rg.FbBase] &&& 0xFFFFFFu) <<< 24
    let fbEnd () = (uint64 (r.[rg.FbTop] &&& 0xFFFFFFu) <<< 24) ||| 0xFFFFFFUL
    let fbOffset () = uint64 (r.[rg.FbOffset] &&& 0xFFFFFFu) <<< 24
    let agpBot () = uint64 (r.[rg.AgpBot] &&& 0xFFFFFFu) <<< 24
    let agpTop () = (uint64 (r.[rg.AgpTop] &&& 0xFFFFFFu) <<< 24) ||| 0xFFFFFFUL
    let agpBase () = uint64 (r.[rg.AgpBase] &&& 0x3FFFFu) <<< 24
    let defaultPage () = (uint64 r.[rg.SysDefLsb] ||| (uint64 (r.[rg.SysDefMsb] &&& 0xFu) <<< 32)) <<< 12
    let addrMask = 0x0000FFFFFFFFF000UL

    /// MC address outside the VM context: system aperture (FB/AGP) or default page.
    let systemAperture (a: uint64) =
        if a >= fbStart () && a <= fbEnd () then Phys (a - fbStart () + fbOffset ())
        elif agpBot () <= agpTop () && a >= agpBot () && a <= agpTop () then Phys (a - agpBot () + agpBase ())
        else Fault ($"""MC 0x{a:x} outside FB/AGP apertures""")

    let pteToPhys (pte: uint64) (a: uint64) (pageShift: int) =
        let pageMask = (1UL <<< pageShift) - 1UL
        ((pte &&& addrMask) &&& ~~~pageMask) ||| (a &&& pageMask)

    let walk (vmid: int) (va: uint64) (write: bool) =
        let cntl = r.[rg.Ctx0Cntl + vmid]
        if cntl &&& 1u = 0u then Fault ($"""VMID {vmid} context disabled""")
        else
            let depth = int ((cntl >>> 1) &&& 3u)
            let blockSize = int ((cntl >>> 3) &&& 0xFu)
            let s = startPfn vmid <<< 12
            let e = (endPfn vmid <<< 12) ||| 0xFFFUL
            if va < s || va > e then Fault ($"""VMID {vmid} va 0x{va:x} outside [0x{s:x},0x{e:x}]""")
            else
                let off = va - s
                let root = ptb vmid
                if depth = 0 then
                    // flat table (VMID 0 GART, or a single-level context)
                    let pte = mem.Read64((root &&& addrMask) + (off >>> 12) * 8UL)
                    if pte &&& 1UL = 0UL then Fault ($"""VMID {vmid} va 0x{va:x} PTE invalid (0x{pte:x})""")
                    elif write && pte &&& 0x40UL = 0UL && false then Fault "write to read-only"
                    else Phys (pteToPhys pte off 12)
                else
                    // levels: PDB(depth-1) .. PDB0 then PTB; PTB index bits = 9 + blockSize
                    let ptbBits = 9 + blockSize
                    let mutable table = root &&& addrMask
                    let mutable result = ValueNone
                    let mutable level = depth          // PDB level number (depth-1 .. 0), then PTB
                    // shift of the PDB at level L: 12 + ptbBits + 9*L
                    while result.IsNone do
                        if level > 0 then
                            let L = level - 1
                            let shift = 12 + ptbBits + 9 * L
                            let idx = (off >>> shift) &&& 0x1FFUL
                            let pde = mem.Read64(table + idx * 8UL)
                            if pde &&& 1UL = 0UL then
                                result <- ValueSome (Fault ($"""VMID {vmid} va 0x{va:x} PDE{L} invalid (0x{pde:x})"""))
                            elif pde &&& (1UL <<< 54) <> 0UL then
                                result <- ValueSome (Phys (pteToPhys pde off shift))   // PDE as PTE (huge page)
                            else
                                table <- pde &&& 0x0000FFFFFFFFFFC0UL
                                level <- level - 1
                        else
                            let idx = (off >>> 12) &&& ((1UL <<< ptbBits) - 1UL)
                            let pte = mem.Read64(table + idx * 8UL)
                            result <-
                                ValueSome (
                                    if pte &&& 1UL = 0UL then Fault ($"""VMID {vmid} va 0x{va:x} PTE invalid (0x{pte:x})""")
                                    else Phys (pteToPhys pte off 12))
                    result.Value

    member _.Kind = kind
    member _.FbMcBase = fbStart ()
    member _.FbOffset = fbOffset ()

    /// Translate an MC/VM address for `vmid`.
    member _.Translate(vmid: int, a: uint64, write: bool) : Xlate =
        if vmid = 0 then
            let cntl = r.[rg.Ctx0Cntl]
            let s = startPfn 0 <<< 12
            let e = (endPfn 0 <<< 12) ||| 0xFFFUL
            if cntl &&& 1u <> 0u && a >= s && a <= e then
                let pte = mem.Read64((ptb 0 &&& addrMask) + ((a - s) >>> 12) * 8UL)
                if pte &&& 1UL = 0UL then Fault ($"""GART 0x{a:x} PTE invalid (0x{pte:x})""")
                else Phys (pteToPhys pte (a - s) 12)
            else systemAperture a
        else walk vmid a write

    member _.Reset() =
        System.Array.Clear semOwned
        faultLatched <- false
        // SBIOS-programmed FB location: MC [fbMcBase, +size), backed by the carve-out.
        let sizeMb24 = uint32 (max 1UL (ctx.VramSize >>> 24))
        r.Plain(rg.FbBase, uint32 (fbMcBase >>> 24))
        r.Plain(rg.FbTop, uint32 (fbMcBase >>> 24) + sizeMb24 - 1u)
        r.Plain(rg.FbOffset, uint32 (ctx.VramBase >>> 24))
        r.Plain(rg.AgpTop, 0u)
        r.Plain(rg.AgpBot, 0xFFFFFFu)
        r.Plain(rg.AgpBase, 0u)
        r.Plain(rg.SysLow, uint32 (fbMcBase >>> 18))
        let sysEnd = if ctx.VramSize = 0UL then fbMcBase else fbMcBase + ctx.VramSize - 1UL
        r.Plain(rg.SysHigh, uint32 (sysEnd >>> 18))
        r.Plain(rg.SysDefLsb, 0u); r.Plain(rg.SysDefMsb, 0u)
        // reset defaults (gc_9_0_default.h / mmhub_1_0_default.h)
        r.Plain(rg.L2Cntl, 0x00080602u)
        r.Plain(rg.L2Cntl2, 0u)
        r.Plain(rg.L2Cntl3, 0x80100007u)
        r.Plain(rg.L2Cntl4, 0x000000C1u)
        r.Plain(rg.L2Status, 0u)                              // idle
        r.Plain(rg.FaultCntl2, 0x000A0000u)
        r.Plain(rg.FaultDefLo, 0u); r.Plain(rg.FaultDefHi, 0u)
        r.Plain(rg.FaultStatus, 0u); r.Plain(rg.FaultAddrLo, 0u); r.Plain(rg.FaultAddrHi, 0u)
        r.Plain(rg.L1TlbCntl, 0x00002501u)
        r.Plain(rg.ContextsDisable, 0u)
        // write 1 to CLEAR_PROTECTION_FAULT_STATUS_ADDR (bit 0) clears the latched fault
        r.Plain(rg.FaultCntl, 0x3FFFFFFCu)
        r.OnWrite(rg.FaultCntl, fun a v ->
            if v &&& 1u <> 0u then
                r.[rg.FaultStatus] <- 0u; r.[rg.FaultAddrLo] <- 0u; r.[rg.FaultAddrHi] <- 0u
                faultLatched <- false
            r.[a] <- v)
        for i in 0 .. 15 do
            r.Plain(rg.Ctx0Cntl + i, (if i <= 1 then 0x007FFE80u else 0x007FFE80u))
            for k in 0 .. 1 do
                r.Plain(rg.Ctx0PtbLo + 2 * i + k, 0u)
                r.Plain(rg.Ctx0StartLo + 2 * i + k, 0u)
                r.Plain(rg.Ctx0EndLo + 2 * i + k, 0u)
        for e in 0 .. 17 do
            r.Plain(rg.Eng0RangeLo + 2 * e, 0u); r.Plain(rg.Eng0RangeLo + 2 * e + 1, 0u)
            r.Plain(rg.Eng0Ack + e, 0u)
            r.Plain(rg.Eng0Req + e, 0u)
            // Invalidation request: the walker has no TLB to drop (every access walks
            // the tables), so the request completes at once: ACK bits = requested VMIDs.
            r.OnWrite(rg.Eng0Req + e, fun a v ->
                r.[a] <- v
                r.[rg.Eng0Ack + e] <- v &&& 0xFFFFu)
            // Semaphore: a read returning 1 acquires it; writing 0 releases.
            r.Plain(rg.Eng0Sem + e, 0u)
            if useSemaphore then
                r.OnRead(rg.Eng0Sem + e, fun _ ->
                    if semOwned.[e] then 0u else (semOwned.[e] <- true; 1u))
                r.OnWrite(rg.Eng0Sem + e, fun a v ->
                    if v &&& 1u = 0u then semOwned.[e] <- false
                    r.[a] <- v)

    /// Latch a protection fault (first one wins; later ones set MORE_FAULTS).
    member _.LatchFault(vmid: int, a: uint64, write: bool) =
        if faultLatched then r.[rg.FaultStatus] <- r.[rg.FaultStatus] ||| 1u
        else
            faultLatched <- true
            r.[rg.FaultStatus] <- (uint32 vmid <<< 20) ||| (if write then 1u <<< 18 else 0u) ||| (1u <<< 8)
            r.[rg.FaultAddrLo] <- uint32 (a >>> 12)
            r.[rg.FaultAddrHi] <- uint32 (a >>> 44) &&& 0xFu
    member _.DefaultPage = defaultPage ()
    member _.ContextCntl(vmid: int) = r.[rg.Ctx0Cntl + vmid]

/// GMC: both hubs plus the memory helpers every engine uses.
type Gmc9(ctx: Ctx, mem: PhysMem) =
    inherit IpBlock(ctx, MMHUB)
    /// MC address of the FB aperture as a Raven SBIOS programs it.
    static member FbMcBase = 0xF400000000UL
    // MMHUB invalidation semaphore: Raven1/Raven2 yes, Picasso no (gmc_v9_0.c:768-780).
    member val Gfx = VmHub(ctx, GfxHub, HubRegs.gfx, mem, Gmc9.FbMcBase, false)
    member val Mm = VmHub(ctx, MmHub, HubRegs.mm, mem, Gmc9.FbMcBase, ctx.Chip.DeviceId <> 0x15D8)
    member _.Mem = mem
    override this.Reset() =
        this.Gfx.Reset()
        this.Mm.Reset()
        let r = ctx.Regs
        // Context-1 identity aperture (disabled by amdgpu: LOW > HIGH) and the
        // MMHUB system-aperture-window context: storage.  Neither is used for
        // translation on Raven (amdgpu programs the identity window empty and
        // keeps every SAW context disabled).
        for a in [ FakeAmd.RavenRegs.Gc.VM_L2_CONTEXT1_IDENTITY_APERTURE_LOW_ADDR_LO32 .. FakeAmd.RavenRegs.Gc.VM_L2_CONTEXT_IDENTITY_PHYSICAL_OFFSET_HI32 ] do r.Claim a
        for a in [ FakeAmd.RavenRegs.Mmhub.VM_L2_CONTEXT1_IDENTITY_APERTURE_LOW_ADDR_LO32 .. FakeAmd.RavenRegs.Mmhub.VM_L2_CONTEXT_IDENTITY_PHYSICAL_OFFSET_HI32 ] do r.Claim a
        for a in [ FakeAmd.RavenRegs.Mmhub.VM_L2_SAW_CNTL4 .. FakeAmd.RavenRegs.Mmhub.VM_L2_SAW_CONTEXTS_DISABLE ] do r.Claim a
        // On Raven, MMHUB 0x8f is DAGB0_CNTL_MISC2 (mmhub_v1_0.c),
        // not Vega10's DAGB1_RDCLI15 in mmhub_1_0_offset.h.
        r.Plain(FakeAmd.RavenRegs.Mmhub.DAGB1_RDCLI15, 0u)
        r.Plain(FakeAmd.RavenRegs.Mmhub.PCTL_MMHUB_DEEPSLEEP, 0u)

/// An engine's view of memory through one hub and VMID.  Accesses are split
/// at 4 KiB pages and translated page by page; a fault is reported to the
/// caller (and latched in the hub) and the access is dropped / reads zero.
type VmView(hub: VmHub, mem: PhysMem, vmid: int) =
    let mutable lastFault : string = null
    member _.Vmid = vmid
    member _.Hub = hub
    member _.LastFault = lastFault
    member this.ReadBytes(va: uint64, buf: byte[], off: int, len: int) : bool =
        if len < 0 || off < 0 || off > buf.Length || len > buf.Length - off || (len > 0 && va > System.UInt64.MaxValue - uint64 (len - 1)) then
            false
        else
            let mutable ok = true
            let mutable done' = 0
            while ok && done' < len do
                let a = va + uint64 done'
                let n = min (len - done') (int (0x1000UL - (a &&& 0xFFFUL)))
                match hub.Translate(vmid, a, false) with
                | Phys p ->
                    if mem.Read(p, buf, off + done', n) then
                        done' <- done' + n
                    else
                        lastFault <- $"physical read fault at 0x{p:x}"
                        System.Array.Clear(buf, off + done', len - done')
                        ok <- false
                | Fault why ->
                    lastFault <- why
                    hub.LatchFault(vmid, a, false)
                    System.Array.Clear(buf, off + done', len - done')
                    ok <- false
            ok
    member this.WriteBytes(va: uint64, buf: byte[], off: int, len: int) : bool =
        if len < 0 || off < 0 || off > buf.Length || len > buf.Length - off || (len > 0 && va > System.UInt64.MaxValue - uint64 (len - 1)) then
            false
        elif len = 0 then
            true
        else
            let firstOff = int (va &&& 0xFFFUL)
            if len <= 4096 - firstOff then
                match hub.Translate(vmid, va, true) with
                | Phys p ->
                    if mem.Write(p, buf, off, len) then true
                    else
                        lastFault <- $"physical write fault at 0x{p:x}"
                        false
                | Fault why ->
                    lastFault <- why
                    hub.LatchFault(vmid, va, true)
                    false
            else
                // Two-phase translate-then-write (with best-effort rollback on mem.Write failure)
                // so a fault or failed write on a later page leaves earlier pages untouched.
                let pageCount = int ((int64 firstOff + int64 len + 4095L) >>> 12)
                let segs = Array.zeroCreate<struct (uint64 * int * int)> pageCount
                let mutable done' = 0
                let mutable i = 0
                let mutable ok = true
                while ok && done' < len do
                    let a = va + uint64 done'
                    let n = min (len - done') (int (0x1000UL - (a &&& 0xFFFUL)))
                    match hub.Translate(vmid, a, true) with
                    | Phys p ->
                        segs.[i] <- struct (p, off + done', n)
                        i <- i + 1
                        done' <- done' + n
                    | Fault why ->
                        lastFault <- why
                        hub.LatchFault(vmid, a, true)
                        ok <- false
                if ok then
                    let backups = Array.zeroCreate<byte[]> (i - 1)
                    let mutable j = 0
                    while ok && j < i do
                        let struct (p, sOff, n) = segs.[j]
                        if j < i - 1 then
                            let prev = Array.zeroCreate<byte> n
                            if mem.Read(p, prev, 0, n) then
                                backups.[j] <- prev
                        ok <- mem.Write(p, buf, sOff, n)
                        if not ok then
                            lastFault <- $"physical write fault at 0x{p:x}"
                            for k = j - 1 downto 0 do
                                let prev = backups.[k]
                                if not (isNull prev) then
                                    let struct (pPhys, _, pLen) = segs.[k]
                                    mem.Write(pPhys, prev, 0, pLen) |> ignore
                        j <- j + 1
                ok
    member this.Read32(va: uint64) =
        let b = Array.zeroCreate<byte> 4
        this.ReadBytes(va, b, 0, 4) |> ignore
        System.BitConverter.ToUInt32(b, 0)
    member this.Read64(va: uint64) =
        let b = Array.zeroCreate<byte> 8
        this.ReadBytes(va, b, 0, 8) |> ignore
        System.BitConverter.ToUInt64(b, 0)
    member this.Write32(va: uint64, v: uint32) =
        this.WriteBytes(va, System.BitConverter.GetBytes v, 0, 4) |> ignore
    member this.Write64(va: uint64, v: uint64) =
        this.WriteBytes(va, System.BitConverter.GetBytes v, 0, 8) |> ignore

[<Struct; RequireQualifiedAccess>]
type internal WrappedRingFetch =
    | Data of buf: uint32[]
    | Overflow
    | ReadFault of faultAddr: uint64

/// Shared 2-segment wrapped ring fetch helpers for CP, SDMA, and VCN rings.
module internal WrappedRing =
    /// Pure overflow check for `availDw` dwords starting at dword index `rpDw`
    /// inside a ring of `sizeDw` dwords at `baseAddr`.
    let hasOverflow (baseAddr: uint64) (sizeDw: uint64) (rpDw: uint64) (availDw: int) : bool =
        if availDw <= 0 then false
        else
            let availU = uint64 availDw
            if rpDw >= sizeDw || rpDw > System.UInt64.MaxValue / 4UL || availU > uint64 (System.Int32.MaxValue / 4) then true
            else
                let first = min availU (sizeDw - rpDw)
                let rOff = rpDw * 4UL
                let firstBytes = first * 4UL
                let firstOverflow =
                    baseAddr > System.UInt64.MaxValue - rOff ||
                    baseAddr + rOff > System.UInt64.MaxValue - (firstBytes - 1UL)
                let wrapBytes = (availU - first) * 4UL
                let wrapOverflow =
                    availU > first &&
                    baseAddr > System.UInt64.MaxValue - (wrapBytes - 1UL)
                firstOverflow || wrapOverflow

    /// Fetch `availDw` dwords from a wrapped ring in at most two contiguous reads.
    /// Overflow is checked for both segments before any ReadBytes call, and a first-
    /// segment fault short-circuits the wrap segment so hub MORE_FAULTS stays 0.
    let fetch (view: VmView) (baseAddr: uint64) (sizeDw: uint64) (rpDw: uint64) (availDw: int) : WrappedRingFetch =
        if availDw <= 0 then WrappedRingFetch.Data [||]
        elif hasOverflow baseAddr sizeDw rpDw availDw then WrappedRingFetch.Overflow
        else
            let first = int (min (uint64 availDw) (sizeDw - rpDw))
            let rOff = rpDw * 4UL
            let raw = Array.zeroCreate<byte> (availDw * 4)
            let firstOk = view.ReadBytes(baseAddr + rOff, raw, 0, first * 4)
            if not firstOk then
                WrappedRingFetch.ReadFault (baseAddr + rOff)
            elif availDw > first && not (view.ReadBytes(baseAddr, raw, first * 4, (availDw - first) * 4)) then
                WrappedRingFetch.ReadFault baseAddr
            else
                let buf = Array.zeroCreate<uint32> availDw
                System.Buffer.BlockCopy(raw, 0, buf, 0, raw.Length)
                WrappedRingFetch.Data buf

[<Struct; RequireQualifiedAccess>]
type internal AtomicResult =
    | Complete of previous: uint64
    | Retry
    | Rejected

/// Integer TC_OPs (vega10_enum.h). SDMA ATOMIC and PM4 ATOMIC_MEM share
/// addr/src/cmp/interval layout. The device clock serializes engine callbacks:
/// no other GPU packet runs between the read and write. A failed looping CAS
/// yields to the runner instead of spinning inside that callback.
type internal TcAtomic(ctx: Ctx) =
    let scratch = Array.zeroCreate<byte> 8
    member _.Execute(view: VmView, op: uint32, command: uint32, buf: uint32[], pos: int) =
        let pair i = uint64 buf.[pos + i] ||| (uint64 buf.[pos + i + 1] <<< 32)
        let addr = pair 0
        // Bit 5 selects 64 bits. SDMA also accepts non-returning variants
        // (bit 6); only the CP exposes a return register to COPY_DATA.
        let wide = op &&& 0x20u <> 0u
        let size = if wide then 8 else 4
        let code = op &&& 0x1Fu
        if (code <> 7u && code <> 8u && (code < 0xFu || code > 0x19u)) ||
           (command <> 0u && not (command = 1u && code = 8u)) then
            ctx.Lint("tc_atomic", $"{op:x}:{command}:unsupported", $"Invalid or unsupported TC atomic op 0x{op:x}, command {command}, address 0x{addr:x}")
            AtomicResult.Rejected
        elif addr > System.UInt64.MaxValue - uint64 (size - 1) then
            ctx.Lint("tc_atomic_fault", $"{op:x}:overflow", $"TC atomic address overflow at 0x{addr:x} (op 0x{op:x}, {size} B, vmid {view.Vmid})")
            AtomicResult.Rejected
        elif addr &&& uint64 (size - 1) <> 0UL then
            ctx.Lint("tc_atomic", $"{op:x}:{command}:align", $"Unaligned TC atomic op 0x{op:x}, command {command}, address 0x{addr:x} ({size} B)")
            AtomicResult.Rejected
        elif not (view.ReadBytes(addr, scratch, 0, size)) then
            ctx.Lint("tc_atomic_fault", $"{view.Vmid}:read", $"TC atomic read fault at 0x{addr:x} (op 0x{op:x}, {size} B, vmid {view.Vmid})")
            AtomicResult.Rejected
        else
            let old = if wide then System.BitConverter.ToUInt64(scratch, 0) else uint64 (System.BitConverter.ToUInt32(scratch, 0))
            let operand i = if wide then pair i else uint64 buf.[pos + i]
            if code = 8u && old <> operand 4 then
                if command = 1u then AtomicResult.Retry else AtomicResult.Complete old
            else
                let src = operand 2
                let sign = if wide then 1UL <<< 63 else 1UL <<< 31
                let value =
                    match code with
                    | 7u | 8u -> src                            // SWAP, CMPSWAP
                    | 0x0Fu -> old + src
                    | 0x10u -> old - src
                    | 0x11u -> if (old ^^^ sign) < (src ^^^ sign) then old else src
                    | 0x12u -> min old src
                    | 0x13u -> if (old ^^^ sign) > (src ^^^ sign) then old else src
                    | 0x14u -> max old src
                    | 0x15u -> old &&& src
                    | 0x16u -> old ||| src
                    | 0x17u -> old ^^^ src
                    | 0x18u -> if old >= src then 0UL else old + 1UL
                    | _ -> if old = 0UL || old > src then src else old - 1UL  // DEC
                System.BitConverter.TryWriteBytes(System.Span scratch, value) |> ignore
                if view.WriteBytes(addr, scratch, 0, size) then AtomicResult.Complete old
                else
                    ctx.Lint("tc_atomic_fault", $"{view.Vmid}:write", $"TC atomic write fault at 0x{addr:x} (op 0x{op:x}, {size} B, vmid {view.Vmid})")
                    AtomicResult.Rejected
