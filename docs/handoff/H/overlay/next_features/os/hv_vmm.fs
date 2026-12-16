[<AutoOpen>]
module HvVmm

// ============================================================================
// VMM (track H): one native ring-0 proc per guest owns the VM (guest RAM,
// nested page tables, vCPU, platform devices) and runs the exit loop. It
// talks to other procs only through rings. See HYPERVISOR.md.
//
// Boot: -fw_cfg name=opt/fsc/hv,string=<cfg> turns it on (default off).
//   cfg "test"  : built-in test guest (prints, timer IRQ, IOAPIC MMIO, halts)
//   cfg "linux" : Linux 64-bit boot protocol from fw_cfg files
//                 opt/fsc/hv/kernel (bzImage), opt/fsc/hv/initrd (optional),
//                 opt/fsc/hv/cmdline (optional, appended), opt/fsc/hv/input
//                 (optional bytes fed to the guest's COM1 once it listens)
// Guest RAM: GPA [0, size) -> one contiguous 2 MiB-aligned host block from
// the page allocator (never a GC heap), mapped by the NPT/EPT; every other
// GPA is unmapped, so accesses exit (IOAPIC, xAPIC, virtio-mmio, unknown).
// ============================================================================

let HV_RAM_DEFAULT = 512 * 1048576
let HV_KERNEL_GPA = 0x1000000
let HV_GDT_GPA = 0x1000
let HV_PML4_GPA = 0x2000
let HV_PDPT_GPA = 0x3000
let HV_PD_GPA = 0x4000          // 4 PDs: identity map of 4 GiB
let HV_BOOTP_GPA = 0x10000
let HV_CMDLINE_GPA = 0x20000
let HV_MPTABLE_GPA = 0xF0000
let HV_TEST_GPA = 0x100000
let VM_ACPI = 0x2B88            // 1 = ACPI tables + PM fixed hardware

// VMM-side per-vCPU fields (vCPU block, after the vendor layer's fields)
let VX_HALTED = 0x200
let VX_KVMCLK = 0x208
let VX_RUNSTATE = 0x210         // 0 running, 1 waiting for SIPI, 2 stopped
let VX_YIELDTSC = 0x218
let VX_SIPI = 0x220             // pending SIPI: vector + 1 (applied when this vCPU is loaded)

let VX_RING = 0x228             // this vCPU proc's inbound ring
let VX_POWER = 0x230            // last power state reported to the VMM (0/1, -1 = none yet)
let VX_VS = 0x238               // the vCPU proc's private VM-block copy


let vmPutHexLine (tag: string) (x: int) =
    putS tag
    putx x
    nl ()

// ============================================================================
// fw_cfg: directory lookup with size, DMA reads straight into guest RAM
// ============================================================================

let hvBswap32 (x: int) =
    ((x &&& 0xFF) <<< 24) ||| ((x &&& 0xFF00) <<< 8) ||| ((x >>> 8) &&& 0xFF00) ||| ((x >>> 24) &&& 0xFF)

// Returns sel | size << 16 (0 = absent)
let hvFwcfgFile (name: string) : int =
    if fwcfgPresent () = 0 then 0
    else
        fwcfgSel 0x19
        let count = fwcfgBE 4
        let mutable found = 0
        let mutable i = 0
        while i < count && i < 4096 do
            let size = fwcfgBE 4
            let sel = fwcfgBE 2
            let _ = fwcfgBE 2
            if fwcfgNameIs name = 1 && found = 0 then found <- sel ||| (size <<< 16)
            i <- i + 1
        found

let hvFwcfgHasDma () =
    fwcfgSel 1
    let f = fwcfgByte () ||| (fwcfgByte () <<< 8)
    (f >>> 1) &&& 1

// One DMA transfer: control = sel << 16 | flags (8 select, 4 skip, 2 read).
// desc is a 16-byte scratch below 4 GiB. Returns 1 on success.
let hvFwcfgDma (desc: int) (control: int) (len: int) (dst: int) : int =
    ptrWrite32 desc (hvBswap32 control)
    ptrWrite32 (desc + 4) (hvBswap32 len)
    ptrWrite32 (desc + 8) (hvBswap32 ((dst >>> 32) &&& hvM32))
    ptrWrite32 (desc + 12) (hvBswap32 (dst &&& hvM32))
    cpuMfence ()
    portOut32 0x514 (hvBswap32 ((desc >>> 32) &&& hvM32))
    portOut32 0x518 (hvBswap32 (desc &&& hvM32))
    let mutable spins = 0
    while (hvBswap32 (ptrRead32 desc) &&& 0xFFFFFFFE) <> 0 && spins < 100000000 do
        cpuPause ()
        spins <- spins + 1
    if hvBswap32 (ptrRead32 desc) = 0 then 1 else 0

// Read [skip, skip+len) of file sel to host address dst (DMA, or byte
// port reads when the DMA interface is absent).
let hvFwcfgRead (desc: int) (sel: int) (skip: int) (len: int) (dst: int) : int =
    if hvFwcfgHasDma () = 1 then
        let ok1 = if skip > 0 then hvFwcfgDma desc ((sel <<< 16) ||| 8 ||| 4) skip 0 else hvFwcfgDma desc ((sel <<< 16) ||| 8) 0 0
        if ok1 = 0 then 0 else hvFwcfgDma desc 2 len dst
    else
        fwcfgSel sel
        let mutable i = 0
        while i < skip do
            let _ = fwcfgByte ()
            i <- i + 1
        i <- 0
        while i < len do
            ptrWrite8 (dst + i) (fwcfgByte ())
            i <- i + 1
        1

// ============================================================================
// VM creation: block, guest RAM, nested page tables
// ============================================================================

let HV_LOW_MAX = 3 * 1073741824     // RAM below the MMIO hole
let HV_HIGH_BASE = 4 * 1073741824
let VM_RAMLOW = 0x2B90
let VM_RAMHIGH = 0x2B98
let VM_MAPPAGES = 0x2BA0

// One 2 MiB-aligned chunk of 512 pages (the slack around it goes back)
let hvAllocChunk () : int =
    let raw = pageAllocContiguous 1023
    if raw = 0 then 0
    else
        let a = (raw + 0x1FFFFF) &&& ~~~0x1FFFFF
        let mutable p = raw
        while p < a do
            pageFree p
            p <- p + 4096
        p <- a + 0x200000
        while p < raw + 1023 * 4096 do
            pageFree p
            p <- p + 4096
        a

// Free guest RAM: every chunk in the map, then the map
let vmFreeRam (vm: int) =
    let map = ptrRead64 (vm + VM_RAMHPA)
    if map <> 0 then
        let n = ptrRead64 (vm + VM_RAMSIZE) >>> 21
        let mutable i = 0
        while i < n do
            let c = ptrRead64 (map + i * 8)
            if c <> 0 then
                let mutable p = 0
                while p < 512 do
                    pageFree (c + p * 4096)
                    p <- p + 1
            i <- i + 1
        let mutable q = 0
        while q < ptrRead64 (vm + VM_MAPPAGES) do
            pageFree (map + q * 4096)
            q <- q + 1
        ptrWrite64 (vm + VM_RAMHPA) 0

// Map guest-physical [g0, g1) with fresh chunks; 1 = ok
let vmAddRam (vm: int) (g0: int) (g1: int) : int =
    let map = ptrRead64 (vm + VM_RAMHPA)
    let root = ptrRead64 (vm + VM_NPTROOT)
    let vendor = ptrRead64 (vm + VM_VENDOR)
    let mutable g = g0
    let mutable ok = 1
    while g < g1 && ok = 1 do
        let c = hvAllocChunk ()
        if c = 0 then ok <- 0
        else
            memzero c 0x200000
            ptrWrite64 (map + (g >>> 21) * 8) c
            ok <- hvNptMap2M vendor root g c
        g <- g + 0x200000
    ok

let vmCreate (vendor: int) (ramBytes0: int) (id: int) : int =
    let vm = pageAllocContiguous VM_PAGES
    if vm = 0 then 0
    else
        memzero vm (VM_PAGES * 4096)
        ptrWrite64 (vm + VM_VENDOR) vendor
        ptrWrite64 (vm + VM_ID) id
        ptrWrite64 (vm + VM_TSCHZ) (if tscPerUs > 0 then tscPerUs * 1000000 else 2000000000)
        ptrWrite64 (vm + VM_BOOTTSC) (cpuRdtsc ())
        let ramBytes = (ramBytes0 + 0x1FFFFF) &&& ~~~0x1FFFFF
        let low = if ramBytes > HV_LOW_MAX then HV_LOW_MAX else ramBytes
        let high = ramBytes - low
        let top = if high > 0 then HV_HIGH_BASE + high else low
        ptrWrite64 (vm + VM_RAMLOW) low
        ptrWrite64 (vm + VM_RAMHIGH) high
        let mapPages = ((top >>> 21) * 8 + 4095) / 4096
        let map = pageAllocContiguous mapPages
        let root = pageAlloc ()
        if map = 0 || root = 0 then
            putS "[HV] no memory for the guest RAM map\n"
            0
        else
            memzero map (mapPages * 4096)
            memzero root 4096
            ptrWrite64 (vm + VM_RAMHPA) map
            ptrWrite64 (vm + VM_MAPPAGES) mapPages
            ptrWrite64 (vm + VM_RAMSIZE) top
            ptrWrite64 (vm + VM_NPTROOT) root
            let ok1 = vmAddRam vm 0 low
            let ok = if ok1 = 1 && high > 0 then vmAddRam vm HV_HIGH_BASE top else ok1
            if ok = 0 then
                putS "[HV] no memory for guest RAM\n"
                vmFreeRam vm
                hvNptFree root
                0
            else
                vIoapicReset vm
                vPitReset vm
                vUartReset vm
                ptrWrite64 (vm + VM_PICMASK) 0xFFFF
                vm

// Host address of a guest-physical address (within one 2 MiB chunk: loader
// tables in low memory; bulk loads go through vmFwcfgLoad)
let vmHost (vm: int) (gpa: int) = hvGpaHost vm gpa

// fw_cfg file bytes [skip, skip+len) into guest RAM at gpa, chunk by chunk
let vmFwcfgLoad (vm: int) (desc: int) (sel: int) (skip: int) (len: int) (gpa: int) : int =
    let mutable done_ = 0
    let mutable ok = 1
    while done_ < len && ok = 1 do
        let g = gpa + done_
        let room = 0x200000 - (g &&& 0x1FFFFF)
        let take = if room < len - done_ then room else len - done_
        let h = hvGpaHost vm g
        if h = 0 then ok <- 0
        else ok <- hvFwcfgRead desc sel (skip + done_) take h
        done_ <- done_ + take
    ok

// Identity page tables (4 GiB, 2 MiB pages) and the boot GDT in guest RAM
let vmBuildBootTables (vm: int) =
    let pml4 = vmHost vm HV_PML4_GPA
    let pdpt = vmHost vm HV_PDPT_GPA
    memzero pml4 4096
    memzero pdpt 4096
    ptrWrite64 pml4 (HV_PDPT_GPA ||| 3)
    let mutable i = 0
    while i < 4 do
        let pdg = HV_PD_GPA + i * 4096
        ptrWrite64 (pdpt + i * 8) (pdg ||| 3)
        let pd = vmHost vm pdg
        let mutable j = 0
        while j < 512 do
            ptrWrite64 (pd + j * 8) (((i * 512 + j) * 0x200000) ||| 0x83)
            j <- j + 1
        i <- i + 1
    let gdt = vmHost vm HV_GDT_GPA
    memzero gdt 32
    ptrWrite64 (gdt + 16) ((0x00AF9A00 <<< 32) ||| 0xFFFF)   // 0x10: code64
    ptrWrite64 (gdt + 24) ((0x00CF9200 <<< 32) ||| 0xFFFF)   // 0x18: data

// ============================================================================
// MP table (no ACPI: the guest boots with acpi=off and finds CPUs, the
// IOAPIC and the ISA IRQ routing here)
// ============================================================================

let mpSum (a: int) (n: int) =
    let mutable s = 0
    let mutable i = 0
    while i < n do
        s <- s + ptrRead8 (a + i)
        i <- i + 1
    (0x100 - (s &&& 0xFF)) &&& 0xFF

let mpPutStr (a: int) (s: string) (n: int) =
    let p = objAddr s
    let len = (ptrRead64 p >>> 16) &&& 0xFFFF
    let mutable i = 0
    while i < n do
        ptrWrite8 (a + i) (if i < len then ptrRead8 (p + 16 + i) else 32)
        i <- i + 1

let vmBuildMpTable (vm: int) (cpuSig: int) (cpuFeat: int) =
    let fp = vmHost vm HV_MPTABLE_GPA
    memzero fp 4096
    let ct = fp + 16
    let nc = ptrRead64 (vm + VM_NVCPU)
    let ioapicId = nc
    // entries after the 44-byte header
    let mutable e = ct + 44
    let mutable count = 0
    let mutable c = 0
    while c < nc do
        ptrWrite8 e 0
        ptrWrite8 (e + 1) c
        ptrWrite8 (e + 2) 0x14
        ptrWrite8 (e + 3) (if c = 0 then 3 else 1)
        ptrWrite32 (e + 4) cpuSig
        ptrWrite32 (e + 8) cpuFeat
        e <- e + 20
        count <- count + 1
        c <- c + 1
    ptrWrite8 e 1
    ptrWrite8 (e + 1) 0
    mpPutStr (e + 2) "ISA" 6
    e <- e + 8
    count <- count + 1
    ptrWrite8 e 2
    ptrWrite8 (e + 1) ioapicId
    ptrWrite8 (e + 2) 0x11
    ptrWrite8 (e + 3) 1
    ptrWrite32 (e + 4) IOAPIC_GPA
    e <- e + 8
    count <- count + 1
    let mutable irq = 0
    while irq < 16 do
        if irq <> 2 then
            ptrWrite8 e 3
            ptrWrite8 (e + 1) 0
            ptrWrite16 (e + 2) 0
            ptrWrite8 (e + 4) 0
            ptrWrite8 (e + 5) irq
            ptrWrite8 (e + 6) ioapicId
            ptrWrite8 (e + 7) (if irq = 0 then 2 else irq)
            e <- e + 8
            count <- count + 1
        irq <- irq + 1
    // LINT0 = ExtINT, LINT1 = NMI on all local APICs
    ptrWrite8 e 4
    ptrWrite8 (e + 1) 3
    ptrWrite16 (e + 2) 0
    ptrWrite8 (e + 4) 0
    ptrWrite8 (e + 5) 0
    ptrWrite8 (e + 6) 0xFF
    ptrWrite8 (e + 7) 0
    e <- e + 8
    ptrWrite8 e 4
    ptrWrite8 (e + 1) 1
    ptrWrite16 (e + 2) 0
    ptrWrite8 (e + 4) 0
    ptrWrite8 (e + 5) 0
    ptrWrite8 (e + 6) 0xFF
    ptrWrite8 (e + 7) 1
    e <- e + 8
    count <- count + 2
    let len = e - ct
    mpPutStr ct "PCMP" 4
    ptrWrite16 (ct + 4) len
    ptrWrite8 (ct + 6) 4
    mpPutStr (ct + 8) "FSCHV" 8
    mpPutStr (ct + 16) "VMM" 12
    ptrWrite16 (ct + 34) count
    ptrWrite32 (ct + 36) (0xFEE <<< 20)
    ptrWrite8 (ct + 7) (mpSum ct len)
    // floating pointer
    mpPutStr fp "_MP_" 4
    ptrWrite32 (fp + 4) (HV_MPTABLE_GPA + 16)
    ptrWrite8 (fp + 8) 1
    ptrWrite8 (fp + 9) 4
    ptrWrite8 (fp + 10) (mpSum fp 16)

// ============================================================================
// CPUID the guest sees: host values filtered to what this VMM supports,
// plus the KVM signature (kvmclock, x2APIC, TSC-deadline).
// ============================================================================

let hvBit (n: int) = 1 <<< n
let hvMaskBits (lst: int[]) =
    let mutable m = 0
    let mutable i = 0
    while i < Array.length lst do
        m <- m ||| (1 <<< lst.[i])
        i <- i + 1
    m

let cpuidKeep1C = hvMaskBits [| 0; 1; 9; 12; 13; 17; 19; 20; 22; 23; 25; 26; 28; 29; 30 |]
let cpuidKeep1D = hvMaskBits [| 0; 1; 2; 3; 4; 5; 6; 8; 9; 11; 13; 15; 16; 17; 19; 23; 24; 25; 26 |]
let cpuidKeep7B = hvMaskBits [| 0; 3; 5; 7; 8; 9; 10; 18; 19; 20; 23; 24; 29 |]
let cpuidKeep7C = hvMaskBits [| 8; 9; 10 |]
let cpuidKeepX1C = hvMaskBits [| 0; 5; 6; 7; 8; 11; 16; 21 |]
let cpuidKeepX1D = hvMaskBits [| 11; 20; 22; 25; 26; 29 |]

let hvCpuidEmulate (vm: int) (v: int) =
    let s = hvS v
    let leaf = hvGpr v GR_RAX &&& hvM32
    let sub = hvGpr v GR_RCX &&& hvM32
    let id = ptrRead64 (v + VC_ID)
    let nc = ptrRead64 (vm + VM_NVCPU)
    let extBase = 0x8000 <<< 16
    hvCpuidRaw s leaf sub
    let mutable a = hvCpuidA s
    let mutable b = hvCpuidB s
    let mutable c = hvCpuidC s
    let mutable d = hvCpuidD s
    if leaf = 0 then
        if a > 0xD then a <- 0xD
    elif leaf = 1 then
        b <- (b &&& 0xFFFF) ||| (nc <<< 16) ||| (id <<< 24)
        let osx = if (hvCr4 v >>> 18) &&& 1 = 1 then hvBit 27 else 0
        c <- (c &&& cpuidKeep1C) ||| hvBit 21 ||| hvBit 24 ||| hvBit 31 ||| osx
        d <- (d &&& cpuidKeep1D) ||| (if nc > 1 then hvBit 28 else 0)
    elif leaf = 2 || leaf = 4 then ()
    elif leaf = 7 then
        if sub = 0 then
            a <- 0
            b <- b &&& cpuidKeep7B
            c <- c &&& cpuidKeep7C
            d <- d &&& hvBit 4
        else
            a <- 0
            b <- 0
            c <- 0
            d <- 0
    elif leaf = 0xB then
        if sub = 0 then
            a <- 0
            b <- 1
            c <- 0x100
        elif sub = 1 then
            let mutable sh = 0
            while (1 <<< sh) < nc do sh <- sh + 1
            a <- sh
            b <- nc
            c <- 0x201
        else
            a <- 0
            b <- 0
            c <- sub
        d <- id
    elif leaf = 0xD then
        if sub = 0 then
            a <- a &&& 7
            d <- 0
            let avx = (a >>> 2) &&& 1
            let gx = ptrRead64 (v + VC_GXCR0)
            b <- if gx &&& 4 <> 0 then 832 else 576
            c <- if avx = 1 then 832 else 576
        elif sub = 1 then
            // XSAVEOPT/XSAVEC/XGETBV1, no XSAVES. EBX = compacted size for
            // XCR0|XSS (Linux uses it as the kernel buffer size with XSAVEC)
            a <- a &&& 7
            let gx = ptrRead64 (v + VC_GXCR0)
            b <- if gx &&& 4 <> 0 then 832 else 576
            c <- 0
            d <- 0
        elif sub = 2 then ()
        else
            a <- 0
            b <- 0
            c <- 0
            d <- 0
    elif leaf = (0x4000 <<< 16) then
        a <- (0x4000 <<< 16) ||| 1
        b <- 0x4B4D564B
        c <- 0x564B4D56
        d <- 0x4D
    elif leaf = ((0x4000 <<< 16) ||| 1) then
        // CLOCKSOURCE2, NOP_IO_DELAY, CLOCKSOURCE_STABLE
        a <- hvBit 3 ||| hvBit 1 ||| hvBit 24
        b <- 0
        c <- 0
        d <- 0
    elif leaf = extBase then
        if a > extBase + 8 then a <- extBase + 8
    elif leaf = extBase + 1 then
        b <- 0
        c <- c &&& cpuidKeepX1C
        d <- (d &&& cpuidKeepX1D) ||| (d &&& cpuidKeep1D &&& 0x1FFFF)
    elif leaf >= extBase + 2 && leaf <= extBase + 6 then ()
    elif leaf = extBase + 7 then
        a <- 0
        b <- 0
        c <- 0
        d <- d &&& hvBit 8
    elif leaf = extBase + 8 then
        b <- 0
        c <- nc - 1
        d <- 0
    else
        a <- 0
        b <- 0
        c <- 0
        d <- 0
    hvSetGpr v GR_RAX a
    hvSetGpr v GR_RBX b
    hvSetGpr v GR_RCX c
    hvSetGpr v GR_RDX d

// ============================================================================
// MSRs
// ============================================================================

let MSR_KVM_WALL = (0x4B56 <<< 16) ||| 0x4D00
let MSR_KVM_SYSTIME = (0x4B56 <<< 16) ||| 0x4D01

// Small sticky table for harmless MSRs the guest reads back (KVM keeps
// these too): 32 entries of (msr, value) at VM + 0x3000.
let vmMsrSlot (vm: int) (msr: int) (create: int) : int =
    let t = vm + 0x3000
    let mutable r = 0
    let mutable i = 0
    while i < 32 && r = 0 do
        let m = ptrRead64 (t + i * 16)
        if m = msr + 1 then r <- t + i * 16 + 8
        elif m = 0 && create = 1 then
            ptrWrite64 (t + i * 16) (msr + 1)
            r <- t + i * 16 + 8
        i <- i + 1
    r

// Accepted with reads of 0 / last write (no host effect)
let hvMsrHarmless (msr: int) : int =
    let hi = msr >>> 16
    if msr = 0x8B || msr = 0x79 || msr = 0x17 then 1
    elif hi = 0xC001 then
        let lo = msr &&& 0xFFFF
        if lo = 0x0015 || lo = 0x1029 || lo = 0x001F || lo = 0x0010 || lo = 0x1022 || lo = 0x1020 || lo = 0x1023 || lo = 0x00140 || lo = 0x0141 then 1
        else 0
    else 0

let hvKvmclockUpdate (vm: int) (v: int) =
    let m = ptrRead64 (v + VX_KVMCLK)
    if m &&& 1 = 1 then
        let h = hvGpaHost vm (m &&& ~~~1)
        if h <> 0 then
            let hz = ptrRead64 (vm + VM_TSCHZ)
            // ns = (tsc_delta << shift) * mul >> 32
            let mutable shift = 0
            let mutable mul = (1000000000 <<< 32) / hz
            while mul >= (1 <<< 32) do
                shift <- shift + 1
                mul <- (1000000000 <<< 32) / (hz <<< shift)
            while mul < (1 <<< 31) && shift > -8 do
                shift <- shift - 1
                mul <- ((1000000000 <<< 32) / hz) <<< (0 - shift)
            let now = cpuRdtsc ()
            let ver = ptrRead32 h
            ptrWrite32 h (ver + 1)
            cpuMfence ()
            ptrWrite64 (h + 8) now
            ptrWrite64 (h + 16) (hvTscToNs vm (now - ptrRead64 (vm + VM_BOOTTSC)))
            ptrWrite32 (h + 24) (mul &&& hvM32)
            ptrWrite8 (h + 28) (shift &&& 0xFF)
            ptrWrite8 (h + 29) 1          // PVCLOCK_TSC_STABLE_BIT
            cpuMfence ()
            ptrWrite32 h (ver + 2)

let hvKvmWallClock (vm: int) (gpa: int) =
    let h = hvGpaHost vm gpa
    if h <> 0 then
        let ver = ptrRead32 h
        ptrWrite32 h (ver + 1)
        ptrWrite32 (h + 4) HV_EPOCH
        ptrWrite32 (h + 8) 0
        ptrWrite32 h (ver + 2)

// x2APIC register read (msr 0x800..0x8FF). -1 = #GP
let hvX2apicRead (vm: int) (la: int) (reg: int) : int =
    if reg = 0x02 then ptrRead64 (la + LA_ID)
    elif reg = 0x03 then 0x50014
    elif reg = 0x08 then ptrRead64 (la + LA_TPR)
    elif reg = 0x0A then vLapicPpr la
    elif reg = 0x0D then ptrRead64 (la + LA_LDR)
    elif reg = 0x0F then ptrRead64 (la + LA_SVR)
    elif reg >= 0x10 && reg < 0x18 then (ptrRead64 (la + LA_ISR + ((reg - 0x10) / 2) * 8) >>> (32 * ((reg - 0x10) &&& 1))) &&& hvM32
    elif reg >= 0x18 && reg < 0x20 then (ptrRead64 (la + LA_TMR + ((reg - 0x18) / 2) * 8) >>> (32 * ((reg - 0x18) &&& 1))) &&& hvM32
    elif reg >= 0x20 && reg < 0x28 then (ptrRead64 (la + LA_IRR + ((reg - 0x20) / 2) * 8) >>> (32 * ((reg - 0x20) &&& 1))) &&& hvM32
    elif reg = 0x28 then ptrRead64 (la + LA_ESR)
    elif reg = 0x2F then ptrRead64 (vLapicLvt la 6)
    elif reg = 0x30 then ptrRead64 (la + LA_ICR)
    elif reg >= 0x32 && reg <= 0x37 then ptrRead64 (vLapicLvt la (reg - 0x32))
    elif reg = 0x38 then ptrRead64 (la + LA_TMICT)
    elif reg = 0x39 then vLapicCurrentCount vm la
    elif reg = 0x3E then ptrRead64 (la + LA_TDCR)
    else -1

// IPI from the x2APIC ICR (single vCPU for now: self / all-incl-self)
// Is vCPU i a destination of this ICR (x2APIC: 32-bit dest, cluster logical)?
let vmIpiTarget (vm: int) (me: int) (icr: int) (i: int) : int =
    let sh = (icr >>> 18) &&& 3
    let dest = (icr >>> 32) &&& hvM32
    if sh = 1 then (if i = me then 1 else 0)
    elif sh = 2 then 1
    elif sh = 3 then (if i <> me then 1 else 0)
    elif dest = hvM32 then 1
    elif (icr >>> 11) &&& 1 = 1 then
        if (dest >>> 16) = (i >>> 4) && (dest &&& 0xFFFF) &&& (1 <<< (i &&& 15)) <> 0 then 1 else 0
    elif dest = i then 1
    else 0

// ICR write (vCPU proc). Self-IPIs stay local; the rest go up to the VMM
// proc, which forwards them to the target's down ring.
let hvIpi (vm: int) (la: int) (icr: int) =
    let vec = icr &&& 0xFF
    let mode = (icr >>> 8) &&& 7
    let me = ptrRead64 (la + LA_ID)
    let n = ptrRead64 (vm + VM_NVCPU)
    // INIT level de-assert is a no-op
    let deassert = if mode = 5 && (icr >>> 15) &&& 1 = 1 && (icr >>> 14) &&& 1 = 0 then 1 else 0
    let mutable i = 0
    while i < n do
        if vmIpiTarget vm me icr i = 1 then
            if i = me then
                if mode = 0 || mode = 1 then vLapicAccept la vec 0
            elif deassert = 0 && (mode = 0 || mode = 1 || mode = 5 || mode = 6) then
                let _ = ringTryWriteWake (ptrRead64 (vm + VM_RING)) (HVM_IPI ||| vec ||| (mode <<< 8) ||| (i <<< 12))
                ()
        i <- i + 1

let hvX2apicWrite (vm: int) (la: int) (reg: int) (x: int) : int =
    if reg = 0x08 then
        ptrWrite64 (la + LA_TPR) (x &&& 0xFF)
        1
    elif reg = 0x0B then
        vLapicEoi vm la
        1
    elif reg = 0x0F then
        ptrWrite64 (la + LA_SVR) (x &&& 0x13FF)
        1
    elif reg = 0x28 then
        ptrWrite64 (la + LA_ESR) 0
        1
    elif reg = 0x2F then
        ptrWrite64 (vLapicLvt la 6) (x &&& 0x117FF)
        1
    elif reg = 0x30 then
        ptrWrite64 (la + LA_ICR) x
        hvIpi vm la x
        1
    elif reg = 0x32 then
        let old = vLapicTimerMode la
        ptrWrite64 (vLapicLvt la LVT_TIMER) (x &&& 0x701FF)
        let mode = vLapicTimerMode la
        if mode <> old then
            ptrWrite64 (la + LA_DEADLINE) 0
            ptrWrite64 (la + LA_TSCDL) 0
            ptrWrite64 (la + LA_TMICT) 0
        1
    elif reg >= 0x33 && reg <= 0x37 then
        ptrWrite64 (vLapicLvt la (reg - 0x32)) (x &&& 0x1F7FF)
        1
    elif reg = 0x38 then
        if vLapicTimerMode la <> 2 then
            ptrWrite64 (la + LA_TMICT) (x &&& hvM32)
            vLapicTimerArmCount vm la
        1
    elif reg = 0x3E then
        ptrWrite64 (la + LA_TDCR) (x &&& 0xB)
        1
    elif reg = 0x3F then
        vLapicAccept la (x &&& 0xFF) 0
        1
    else 0

let vmLogMsr (vm: int) (msr: int) (isWrite: int) =
    let n = ptrRead64 (vm + VM_MSRLOG)
    if n < 64 then
        ptrWrite64 (vm + VM_MSRLOG) (n + 1)
        putS (if isWrite = 1 then "[HV] unhandled wrmsr " else "[HV] unhandled rdmsr ")
        putx msr
        nl ()

// Returns 1 if handled (value in RDX:RAX), 0 = inject #GP
let hvRdmsr (vm: int) (v: int) (msr: int) : int =
    let la = vmLapic vm (ptrRead64 (v + VC_ID))
    let mutable value = 0
    let mutable ok = 1
    if msr = 0x1B then value <- ptrRead64 (la + LA_BASE)
    elif msr = 0x10 then value <- cpuRdtsc ()
    elif msr = 0x6E0 then value <- ptrRead64 (la + LA_TSCDL)
    elif msr >= 0x800 && msr <= 0x8FF then
        let r = hvX2apicRead vm la (msr - 0x800)
        if r = -1 then ok <- 0 else value <- r
    elif msr = hvMsrEfer then value <- hvEfer v
    elif msr = MSR_KVM_SYSTIME then value <- ptrRead64 (v + VX_KVMCLK)
    elif msr = MSR_KVM_WALL then value <- 0
    elif hvMsrHarmless msr = 1 then
        let slot = vmMsrSlot vm msr 0
        value <- if slot = 0 then 0 else ptrRead64 slot
    else ok <- 0
    if ok = 1 then
        hvSetGpr v GR_RAX (value &&& hvM32)
        hvSetGpr v GR_RDX ((value >>> 32) &&& hvM32)
    else vmLogMsr vm msr 0
    ok

let hvWrmsr (vm: int) (v: int) (msr: int) : int =
    let la = vmLapic vm (ptrRead64 (v + VC_ID))
    let value = (hvGpr v GR_RAX &&& hvM32) ||| ((hvGpr v GR_RDX &&& hvM32) <<< 32)
    let mutable ok = 1
    if msr = 0x1B then
        // x2APIC stays enabled; keep EN/EXTD/BSP as they are
        ()
    elif msr = 0x10 then ()
    elif msr = 0x6E0 then vLapicSetTscDeadline la value
    elif msr >= 0x800 && msr <= 0x8FF then ok <- hvX2apicWrite vm la (msr - 0x800) value
    elif msr = hvMsrEfer then hvSetEfer v value
    elif msr = MSR_KVM_SYSTIME then
        ptrWrite64 (v + VX_KVMCLK) value
        hvKvmclockUpdate vm v
    elif msr = MSR_KVM_WALL then hvKvmWallClock vm value
    elif hvMsrHarmless msr = 1 then
        let slot = vmMsrSlot vm msr 1
        if slot <> 0 then ptrWrite64 slot value
    else ok <- 0
    if ok = 0 then vmLogMsr vm msr 1
    ok

// ============================================================================
// Port I/O
// ============================================================================

let vmLogIo (vm: int) (port: int) (isIn: int) =
    let n = ptrRead64 (vm + VM_IOLOG)
    // Super I/O config ports are probed by the 8250 driver; absent is normal
    let quiet = if port = 0x2E || port = 0x2F || port = 0x4E || port = 0x4F then 1 else 0
    if n < 32 && quiet = 0 then
        ptrWrite64 (vm + VM_IOLOG) (n + 1)
        putS (if isIn = 1 then "[HV] io in " else "[HV] io out ")
        putx port
        nl ()

let hvIoRead (vm: int) (port: int) (size: int) : int =
    if port >= 0x3F8 && port <= 0x3FF then vUartRead vm (port - 0x3F8)
    elif (port >= 0x40 && port <= 0x43) || port = 0x61 then vPitRead vm port
    elif port = 0x21 then ptrRead64 (vm + VM_PICMASK) &&& 0xFF
    elif port = 0xA1 then (ptrRead64 (vm + VM_PICMASK) >>> 8) &&& 0xFF
    elif port = 0x20 || port = 0xA0 then 0
    elif port = 0x71 then vCmosRead vm
    elif port = 0x70 then ptrRead64 (vm + VM_CMOSIDX)
    elif port = 0x60 || port = 0x64 then 0xFF
    elif port >= 0x2F8 && port <= 0x2FF then 0xFF          // no COM2-4
    elif port >= 0x3E8 && port <= 0x3EF then 0xFF
    elif port >= 0x2E8 && port <= 0x2EF then 0xFF
    elif port = 0xCF8 || port = 0xCFC || port = 0xCFE || port = 0xCFA then hvSizeMask size
    elif port = 0x80 || port = 0xED then 0xFF
    elif port >= HV_PM_BASE && port < HV_PM_BASE + 12 && ptrRead64 (vm + VM_ACPI) = 1 then vmPmRead vm port size
    else
        vmLogIo vm port 1
        hvSizeMask size

let hvIoWrite (vm: int) (port: int) (size: int) (x: int) =
    if port >= 0x3F8 && port <= 0x3FF then vUartWrite vm (port - 0x3F8) x
    elif (port >= 0x40 && port <= 0x43) || port = 0x61 then vPitWrite vm port x
    elif port = 0x21 then ptrWrite64 (vm + VM_PICMASK) ((ptrRead64 (vm + VM_PICMASK) &&& 0xFF00) ||| (x &&& 0xFF))
    elif port = 0xA1 then ptrWrite64 (vm + VM_PICMASK) ((ptrRead64 (vm + VM_PICMASK) &&& 0xFF) ||| ((x &&& 0xFF) <<< 8))
    elif port = 0x20 || port = 0xA0 then ()
    elif port = 0x70 then ptrWrite64 (vm + VM_CMOSIDX) (x &&& 0xFF)
    elif port = 0x71 then ()
    elif port = 0x64 then
        if x &&& 0xFF = 0xFE then
            putS "[HV] guest reset (i8042)\n"
            ptrWrite64 (vm + VM_STATE) 2
    elif port = 0xCF9 then
        if x &&& 4 <> 0 then
            putS "[HV] guest reset (0xCF9)\n"
            ptrWrite64 (vm + VM_STATE) 2
    elif port = 0x92 then
        if x &&& 1 <> 0 then ptrWrite64 (vm + VM_STATE) 2
    elif port = 0x80 || port = 0xED || port = 0x60 then ()
    elif port >= HV_PM_BASE && port < HV_PM_BASE + 12 && ptrRead64 (vm + VM_ACPI) = 1 then
        if vmPmWrite vm port size x = 1 then
            putS "[HV] guest entered S5 (power off)\n"
            ptrWrite64 (vm + VM_STATE) 1
    elif port >= 0xCF8 && port <= 0xCFF then ()
    elif port >= 0x2E8 && port <= 0x2FF then ()
    elif port >= 0x3E8 && port <= 0x3EF then ()
    else vmLogIo vm port 0

// ---- vCPU proc side: device accesses become requests to the VMM proc ----
// Request (msgAlloc 64): +0 kind (1 port I/O, 2 MMIO), +8 port/gpa, +16 size,
// +24 value, +32 write, +40 reply ring, +48 guest RIP, +56 result.
// Writes are posted (the VMM releases the message); reads wait for the reply,
// which is the same message handle coming back on the vCPU's ring.
let HVR_PIO = 1
let HVR_MMIO = 2
let HVR_UARTACK = 4           // posted: the guest read IIR = THRE (the VMM clears it, as a real read would)

// Send a code/handle to the VMM ring; never drops (yields while it is full)
let hvVcpuSend (vs: int) (v: int) (x: int) =
    let r = ptrRead64 (vs + VM_RING)
    while ringTryWriteWake r x = 0 do
        hvVcpuPut v
        yield_ ()
        let _ = hvVcpuLoad v
        ()

// Inbound message for a vCPU proc (anything but a reply)
let hvVcpuOnMsg (vs: int) (v: int) (x: int) =
    let k = x &&& 0xF0000
    if x >= 0x100000 then ()
    elif k = HVM_IRQ then vLapicAccept (vmLapic vs (ptrRead64 (v + VC_ID))) (x &&& 0xFF) ((x >>> 8) &&& 1)
    elif k = HVM_INIT then
        if ptrRead64 (v + VC_ID) <> 0 && ptrRead64 (v + VX_RUNSTATE) = 0 then
            ptrWrite64 (v + VX_RUNSTATE) 1
            ptrWrite64 (v + VX_SIPI) 0
            ptrWrite64 (v + VX_HALTED) 0
    elif k = HVM_SIPI then
        if ptrRead64 (v + VX_RUNSTATE) = 1 then ptrWrite64 (v + VX_SIPI) ((x &&& 0xFF) + 1)
    elif k = HVM_PARK then ptrWrite64 (vs + VM_STOPPING) 1
    elif k = HVM_EXIT then ptrWrite64 (vs + VM_STOPPING) 2
    elif k = HVM_START then
        ptrWrite64 (vs + VM_STOPPING) (0x100 ||| (x &&& 0xFF))
        vUartReset vs
    elif k = HVM_UART then ptrWrite64 (vs + VM_UART + 64) (if x &&& 1 = 1 then 0 else -1)
    else ()

let hvVcpuRequest (vs: int) (v: int) (kind: int) (addr: int) (size: int) (isW: int) (value: int) : int =
    let m = msgAlloc 64
    if m = 0 then hvSizeMask size
    else
        let ring = ptrRead64 (v + VX_RING)
        msgWriteI64 m 0 kind
        msgWriteI64 m 8 addr
        msgWriteI64 m 16 size
        msgWriteI64 m 24 value
        msgWriteI64 m 32 isW
        msgWriteI64 m 40 ring
        msgWriteI64 m 48 (hvRip v)
        msgWriteI64 m 56 (hvSizeMask size)
        hvVcpuSend vs v m
        if isW = 1 then 0
        else
            hvVcpuPut v
            let t0 = cpuRdtsc ()
            let mutable got = 0
            while got = 0 do
                let x = sync (Recv ring) 0
                if x = m then got <- 1 else hvVcpuOnMsg vs v x
            let hz = ptrRead64 (vs + VM_TSCHZ)
            if cpuRdtsc () - t0 > hz then
                putS "[HV] vcpu "
                putd (ptrRead64 (v + VC_ID))
                putS " waited "
                putd ((cpuRdtsc () - t0) / (hz / 1000))
                putS " ms for the VMM: kind "
                putd kind
                putS " addr "
                putx addr
                nl ()
            let _ = hvVcpuLoad v
            let r = msgReadI64 m 56
            msgRelease m
            r

// COM1 register shadow in the vCPU's private block: every write still goes
// to the VMM (posted). With one vCPU only RBR reads need the VMM's answer:
// LSR (the console's per-character poll), IIR, IER, LCR, MCR, MSR, SCR and
// the divisor come from the shadow (a THRE IIR read is posted as an ack).
// With several vCPUs a shadow would go stale when another vCPU writes, so
// only LSR is local there (THRE/TEMT always set; DR comes from the VMM's
// HVM_UART broadcasts, which reach every vCPU).
let hvUartLocalRead (vs: int) (off: int) : int =
    let u = vs + VM_UART
    let dlab = (ptrRead64 (u + 8) >>> 7) &&& 1
    if ptrRead64 (vs + VM_NVCPU) > 1 then
        if off = 5 then (if ptrRead64 (u + 64) >= 0 then 0x61 else 0x60) else -1
    elif off = 0 then (if dlab = 1 then ptrRead64 (u + 32) else -1)
    elif off = 1 then (if dlab = 1 then ptrRead64 (u + 40) else ptrRead64 u)
    elif off = 2 then
        // IIR from the shadow (same rules as vUartIir)
        let ier = ptrRead64 u
        let fifo = if ptrRead64 (u + 48) &&& 1 <> 0 then 0xC0 else 0
        if ier &&& 1 <> 0 && ptrRead64 (u + 64) >= 0 then 0x04 ||| fifo
        elif ier &&& 2 <> 0 && ptrRead64 (u + 56) = 1 then 0x02 ||| fifo
        else 0x01 ||| fifo
    elif off = 3 then ptrRead64 (u + 8)
    elif off = 4 then ptrRead64 (u + 16)
    elif off = 5 then (if ptrRead64 (u + 64) >= 0 then 0x61 else 0x60)
    elif off = 6 then
        let mcr = ptrRead64 (u + 16)
        if mcr &&& 0x10 <> 0 then
            ((mcr &&& 1) <<< 5) ||| ((mcr &&& 2) <<< 3) ||| ((mcr &&& 4) <<< 4) ||| ((mcr &&& 8) <<< 4)
        else 0xB0
    else ptrRead64 (u + 24)

let hvUartLocalWrite (vs: int) (off: int) (value: int) =
    let u = vs + VM_UART
    let x = value &&& 0xFF
    let dlab = (ptrRead64 (u + 8) >>> 7) &&& 1
    if off = 0 then (if dlab = 1 then ptrWrite64 (u + 32) x else ptrWrite64 (u + 56) 1)
    elif off = 1 then
        if dlab = 1 then ptrWrite64 (u + 40) x
        else
            if x &&& 2 <> 0 && ptrRead64 u &&& 2 = 0 then ptrWrite64 (u + 56) 1
            ptrWrite64 u (x &&& 0x0F)
    elif off = 2 then ptrWrite64 (u + 48) x
    elif off = 3 then ptrWrite64 (u + 8) x
    elif off = 4 then ptrWrite64 (u + 16) (x &&& 0x1F)
    elif off = 7 then ptrWrite64 (u + 24) x

// Ports whose reads are constants (no device behind them): answered by the
// vCPU itself. Linux's i8042 reset path polls 0x64 up to 64K times.
let hvIoLocalConst (port: int) (size: int) : int =
    if port = 0x60 || port = 0x64 || port = 0x80 || port = 0xED then 0xFF
    elif (port >= 0x2F8 && port <= 0x2FF) || (port >= 0x3E8 && port <= 0x3EF) || (port >= 0x2E8 && port <= 0x2EF) then 0xFF
    elif port = 0x20 || port = 0xA0 then 0
    elif port = 0xCF8 || port = 0xCFC || port = 0xCFE || port = 0xCFA then hvSizeMask size
    else -1

let hvHandleIo (vm: int) (v: int) =
    let port = ptrRead64 (v + VC_Q1)
    let q = ptrRead64 (v + VC_Q2)
    let size = q &&& 0xFF
    let isIn = (q >>> 8) &&& 1
    let str = (q >>> 9) &&& 1
    if str = 1 then
        vmLogIo vm port isIn
        hvSkip v
    else
        let uoff = port - 0x3F8
        let isUart = if uoff >= 0 && uoff < 8 && size = 1 then 1 else 0
        let local = if isUart = 1 && isIn = 1 then hvUartLocalRead vm uoff elif isIn = 1 then hvIoLocalConst port size else -1
        if isUart = 1 && isIn = 0 then hvUartLocalWrite vm uoff (hvGpr v GR_RAX)
        // a THRE IIR read acknowledges the interrupt: clear it here and post it
        if isUart = 1 && isIn = 1 && uoff = 2 && local &&& 0x0F = 0x02 then
            ptrWrite64 (vm + VM_UART + 56) 0
            let _ = hvVcpuRequest vm v HVR_UARTACK 0 1 1 0
            ()
        if isIn = 1 then
            let r = if local >= 0 then local else hvVcpuRequest vm v HVR_PIO port size 0 0
            let m = hvSizeMask size
            let old = hvGpr v GR_RAX
            let nv = if size = 4 then r &&& hvM32 else (old &&& ~~~m) ||| (r &&& m)
            hvSetGpr v GR_RAX nv
        else
            let _ = hvVcpuRequest vm v HVR_PIO port size 1 (hvGpr v GR_RAX &&& hvSizeMask size)
            ()
        hvSkip v

// ============================================================================
// MMIO (nested page faults on unmapped GPAs)
// ============================================================================

let VIRTIO_MMIO_GPA = VIRTIO_MMIO_BASE
let VIRTIO_SLOTS = VIRTIO_NSLOTS

let vmLogMmio (vm: int) (gpa: int) (isWrite: int) (value: int) (rip: int) =
    let n = ptrRead64 (vm + VM_MMIOLOG)
    if n < 64 then
        ptrWrite64 (vm + VM_MMIOLOG) (n + 1)
        putS (if isWrite = 1 then "[HV] mmio W " else "[HV] mmio R ")
        putx gpa
        putS " = "
        putx value
        putS " rip="
        putx rip
        nl ()

// x2APIC is enabled from reset, so xAPIC MMIO reads as all ones (as on
// hardware once EXTD is set); IOAPIC and virtio-mmio are real devices.
let hvMmioIsDev (gpa: int) =
    if (gpa &&& ~~~0xFFF) = IOAPIC_GPA then 1
    elif gpa >= VIRTIO_MMIO_GPA && gpa < VIRTIO_MMIO_GPA + VIRTIO_SLOTS * 0x1000 then 1
    else 0

// VMM proc: device MMIO
let hvMmioRead (vm: int) (gpa: int) (size: int) (rip: int) : int =
    let page = gpa &&& ~~~0xFFF
    if page = IOAPIC_GPA then vIoapicRead vm (gpa &&& 0xFF)
    elif gpa >= VIRTIO_MMIO_GPA && gpa < VIRTIO_MMIO_GPA + VIRTIO_SLOTS * 0x1000 then
        vioMmioReadSized vm ((gpa - VIRTIO_MMIO_GPA) >>> 12) (gpa &&& 0xFFF) size
    else
        vmLogMmio vm gpa 0 0 rip
        hvSizeMask size

let hvMmioWrite (vm: int) (gpa: int) (size: int) (x: int) (rip: int) =
    let page = gpa &&& ~~~0xFFF
    if page = IOAPIC_GPA then vIoapicWrite vm (gpa &&& 0xFF) x
    elif gpa >= VIRTIO_MMIO_GPA && gpa < VIRTIO_MMIO_GPA + VIRTIO_SLOTS * 0x1000 then
        vioMmioWrite vm ((gpa - VIRTIO_MMIO_GPA) >>> 12) (gpa &&& 0xFFF) x
    else vmLogMmio vm gpa 1 x rip

// vCPU proc: decode the faulting instruction here (guest registers are
// ours), then send device accesses to the VMM proc. x2APIC is enabled from
// reset, so other unmapped MMIO (xAPIC page included) reads as all ones.
// Returns 1 if emulated, 0 if the instruction could not be decoded.
let hvHandleNpf (vm: int) (v: int) : int =
    let gpa = ptrRead64 (v + VC_Q1)
    let d = hvDecodeMmio vm v
    if d < 0 then
        putS "[HV] MMIO decode failed gpa="
        putx gpa
        putS " rip="
        putx (hvRip v)
        nl ()
        0
    else
        let sz = (d >>> 8) &&& 15
        let isW = (d >>> 12) &&& 1
        let len = (d >>> 16) &&& 0xFF
        let dev = hvMmioIsDev gpa
        if isW = 1 then
            let x = hvMmioWriteValue vm v d
            if dev = 1 then
                let _ = hvVcpuRequest vm v HVR_MMIO gpa sz 1 x
                ()
            else vmLogMmio vm gpa 1 x (hvRip v)
        else
            let r =
                if dev = 1 then hvVcpuRequest vm v HVR_MMIO gpa sz 0 0
                else
                    vmLogMmio vm gpa 0 0 (hvRip v)
                    hvSizeMask sz
            hvMmioReadComplete v d r
        hvSetRip v (hvRip v + len)
        1

// ============================================================================
// Timers and input
// ============================================================================

// VMM proc: PIT and scripted console input
let vmTick (vm: int) =
    let now = cpuRdtsc ()
    let _ = vPitTick vm now
    // scripted console input: one byte whenever the guest listens
    let inp = ptrRead64 (vm + VM_INPUT)
    if inp <> 0 then
        let pos = ptrRead64 (vm + VM_INPUTPOS)
        if pos < ptrRead64 (vm + VM_INPUTLEN) && now >= ptrRead64 (vm + VM_INPUTNEXT) then
            if ptrRead64 (vm + VM_UART) &&& 1 <> 0 && ptrRead64 (vm + VM_FLAGS) &&& 2 <> 0 then
                let ch = ptrRead8 (inp + pos)
                if vUartRx vm ch = 1 then
                    // one command line per prompt
                    if ch = 10 || ch = 13 then ptrWrite64 (vm + VM_FLAGS) (ptrRead64 (vm + VM_FLAGS) &&& ~~~2)
                    ptrWrite64 (vm + VM_INPUTPOS) (pos + 1)
                    ptrWrite64 (vm + VM_INPUTNEXT) (now + ptrRead64 (vm + VM_TSCHZ) / 1000)

// VMM proc: earliest PIT / input deadline (0 = none)
let vmNextDeadline (vm: int) : int =
    let mutable best = 0
    let p = ptrRead64 (vPitCh vm 0 + 48)
    if p <> 0 then best <- p
    if ptrRead64 (vm + VM_INPUT) <> 0 && ptrRead64 (vm + VM_INPUTPOS) < ptrRead64 (vm + VM_INPUTLEN) then
        let t = ptrRead64 (vm + VM_INPUTNEXT)
        let t2 = if t = 0 then cpuRdtsc () + ptrRead64 (vm + VM_TSCHZ) / 100 else t
        if best = 0 || t2 < best then best <- t2
    best

// vCPU proc: deliver the highest pending LAPIC vector, or ask for a window
let vmInjectPending (vm: int) (v: int) =
    let la = vmLapic vm (ptrRead64 (v + VC_ID))
    let vec = vLapicPending la
    if vec < 0 then hvIrqWindow v 0
    elif hvInterruptible v = 1 then
        vLapicAck la vec
        hvInjectIrq v vec
        hvIrqWindow v 0
    else hvIrqWindow v 1

// ============================================================================
// Loaders
// ============================================================================

// Loaders write guest memory (VMM proc); vCPU 0's proc sets its registers
// for the entry point when it gets START (vmEntryRegs).
let vmLoadTestGuest (vm: int) =
    let dst = vmHost vm HV_TEST_GPA
    let mutable i = hvStubOff_hv_tguest
    while i < hvStubOff_hv_end do
        ptrWrite8 (dst + i - hvStubOff_hv_tguest) hvStubBytes.[i]
        i <- i + 1
    vmBuildBootTables vm

let vmEntryRegs (v: int) (mode: int) =
    if mode = 1 then hvSetupLongMode v HV_TEST_GPA 0x80000 HV_PML4_GPA HV_GDT_GPA
    else
        hvSetupLongMode v (HV_KERNEL_GPA + 0x200) 0x8F000 HV_PML4_GPA HV_GDT_GPA
        hvSetGpr v GR_RSI HV_BOOTP_GPA

let vmPutStrAt (h: int) (s: string) : int = vmPutStrAtRaw h s

let vmE820 (bp: int) (idx: int) (bse: int) (size: int) (typ: int) =
    let e = bp + 0x2D0 + idx * 20
    ptrWrite64 e bse
    ptrWrite64 (e + 8) size
    ptrWrite32 (e + 16) typ

// Linux x86 64-bit boot protocol. Returns 1 on success.
let vmLoadLinux (vm: int) : int =
    let desc = vm + 0x3800
    let kf = hvFwcfgFile "opt/fsc/hv/kernel"
    if kf = 0 then
        putS "[HV] no opt/fsc/hv/kernel\n"
        0
    else
    let ksel = kf &&& 0xFFFF
    let ksize = kf >>> 16
    let bp = vmHost vm HV_BOOTP_GPA
    memzero bp 4096
    // setup sectors first (into the zero page area, then fixed up)
    let hdr = vmHost vm 0x30000
    let _ = hvFwcfgRead desc ksel 0 0x1000 hdr
    let setupSects0 = ptrRead8 (hdr + 0x1F1)
    let setupSects = if setupSects0 = 0 then 4 else setupSects0
    let setupBytes = (setupSects + 1) * 512
    let magic = ptrRead32 (hdr + 0x202)
    let ver = ptrRead16 (hdr + 0x206)
    let xlf = ptrRead16 (hdr + 0x236)
    if magic <> 0x53726448 || ver < 0x20C || xlf &&& 1 = 0 then
        putS "[HV] not a 64-bit bzImage (protocol "
        putx ver
        putS ")\n"
        0
    else
    let hdrEnd = 0x202 + ptrRead8 (hdr + 0x201)
    let mutable i = 0x1F1
    while i < hdrEnd do
        ptrWrite8 (bp + i) (ptrRead8 (hdr + i))
        i <- i + 1
    // protected-mode kernel at 16 MiB
    let pmSize = ksize - setupBytes
    let ok = vmFwcfgLoad vm desc ksel setupBytes pmSize HV_KERNEL_GPA
    if ok = 0 then
        putS "[HV] kernel read failed\n"
        0
    else
    putS "[HV] kernel "
    putd pmSize
    putS " bytes at 16M, protocol "
    putx ver
    putS " init_size "
    putx (ptrRead32 (hdr + 0x260))
    nl ()
    let ram = ptrRead64 (vm + VM_RAMLOW)
    // initrd near the top of RAM (below initrd_addr_max)
    let inf = hvFwcfgFile "opt/fsc/hv/initrd"
    if inf <> 0 then
        let isize = inf >>> 16
        let maxA = ptrRead32 (hdr + 0x22C)
        let top = if ram - 1 < maxA then ram else maxA + 1
        let at = (top - isize - 4096) &&& ~~~0xFFF
        let ok2 = vmFwcfgLoad vm desc (inf &&& 0xFFFF) 0 isize at
        if ok2 = 1 then
            ptrWrite32 (bp + 0x218) at
            ptrWrite32 (bp + 0x21C) isize
            putS "[HV] initrd "
            putd isize
            putS " bytes at "
            putx at
            nl ()
    // command line
    let cl = vmHost vm HV_CMDLINE_GPA
    memzero cl 4096
    let mutable n = vmPutStrAt cl "console=ttyS0,115200 earlyprintk=serial,ttyS0,115200 nokaslr pci=off no_timer_check tsc=reliable rdinit=/init panic=-1 i8042.noaux i8042.nokbd"
    // ACPI (opt/fsc/hv/acpi): RSDP via boot_params, else the MP table only
    if ptrRead64 (vm + VM_ACPI) = 1 then
        let rsdp = vmBuildAcpi (vmHost vm HV_ACPI_GPA) (ptrRead64 (vm + VM_NVCPU))
        ptrWrite64 (bp + 0x070) rsdp
    else n <- n + vmPutStrAt (cl + n) " acpi=off"
    n <- n + vioCmdline vm (cl + n)
    // hvboot=N: which boot this is (1 = first; a guest reboot reloads with N+1)
    n <- n + vmPutStrAt (cl + n) " hvboot="
    let bt = ptrRead64 (vm + VM_BOOTS)
    if bt >= 10 then
        ptrWrite8 (cl + n) (48 + (bt / 10) % 10)
        n <- n + 1
    ptrWrite8 (cl + n) (48 + bt % 10)
    n <- n + 1
    let cf = hvFwcfgFile "opt/fsc/hv/cmdline"
    if cf <> 0 then
        let clen = cf >>> 16
        if clen > 0 && clen < 3000 then
            ptrWrite8 (cl + n) 32
            let _ = hvFwcfgRead desc (cf &&& 0xFFFF) 0 clen (cl + n + 1)
            n <- n + 1 + clen
            // drop a trailing newline / NULs
            while n > 0 && (ptrRead8 (cl + n - 1) = 10 || ptrRead8 (cl + n - 1) = 0) do
                n <- n - 1
            ptrWrite8 (cl + n) 0
    ptrWrite32 (bp + 0x228) HV_CMDLINE_GPA
    ptrWrite8 (bp + 0x210) 0xFF
    ptrWrite8 (bp + 0x211) (ptrRead8 (bp + 0x211) ||| 0x80)
    ptrWrite16 (bp + 0x224) 0xFE00
    // e820
    vmE820 bp 0 0 0x9FC00 1
    vmE820 bp 1 0x9FC00 0x400 2
    vmE820 bp 2 0xE0000 0x20000 2
    vmE820 bp 3 0x100000 (ram - 0x100000) 1
    let high = ptrRead64 (vm + VM_RAMHIGH)
    if high > 0 then vmE820 bp 4 HV_HIGH_BASE high 1
    ptrWrite8 (bp + 0x1E8) (if high > 0 then 5 else 4)
    // console input script
    // (read once: the buffer lives as long as the VM; input continues across reboots)
    let ipf = hvFwcfgFile "opt/fsc/hv/input"
    if ipf <> 0 && ptrRead64 (vm + VM_INPUT) = 0 then
        let ilen = ipf >>> 16
        let buf = pageAllocContiguous ((ilen + 4095) / 4096 + 1)
        if buf <> 0 then
            ptrWrite64 (vm + 0x2B28) ((ilen + 4095) / 4096 + 1)     // VM_INPUTPAGES
            let _ = hvFwcfgRead desc (ipf &&& 0xFFFF) 0 ilen buf
            ptrWrite64 (vm + VM_INPUT) buf
            ptrWrite64 (vm + VM_INPUTLEN) ilen
    vmBuildBootTables vm
    1

// ============================================================================
// Proc layout (one guest):
//   VMM proc        platform devices (IOAPIC, PIT, 16550, CMOS, i8042 reset),
//                   virtio-mmio transport, guest image loading, power/reboot
//   vCPU proc x N   runs one vCPU: VMRUN/VMLAUNCH, its LAPIC + timer, CPUID,
//                   MSRs, MMIO decode; device accesses go up as requests
//   backend procs   virtio console / blk / net queues (hv_virtio.fs)
// Every ring has one writer and one reader: per vCPU a down and an up ring,
// per backend a down and an up ring. Shared memory is guest RAM only (and
// the NPT the VMM built for it, read by the hardware).
// ============================================================================

let VM_INPUTPAGES = 0x2B28
let VM_NUP = 0x2B30            // up rings the VMM proc reads (vCPUs, then backends)
let VM_POWEROFF = 0x2B38       // bitmask: vCPUs that reported "off"
let VM_PARKED = 0x2B40         // bitmask: vCPUs parked
let VM_GONECNT = 0x2B48        // vCPU + backend procs that acknowledged EXIT
let VM_EXITS = 0x2B50          // exits of the last run (sum of vCPU reports)
let VM_UPR = 0x2C00            // 16 x up ring
let HVR_STATS = 3              // request kind: +8 vCPU, +24 exits (posted)
let HV_RING_CAP = 512          // one page per ring

let VM_NXTRA = 0x2B68         // other one-page rings this VM owns (freed at teardown)
let VM_XTRA = 0x2D00           // 16 x ring
let vmAddExtra (vm: int) (r: int) =
    let k = ptrRead64 (vm + VM_NXTRA)
    if k < 16 then
        ptrWrite64 (vm + VM_XTRA + k * 8) r
        ptrWrite64 (vm + VM_NXTRA) (k + 1)
let vmUp (vm: int) (k: int) = ptrRead64 (vm + VM_UPR + k * 8)
let vmAddUp (vm: int) (r: int) =
    let k = ptrRead64 (vm + VM_NUP)
    ptrWrite64 (vm + VM_UPR + k * 8) r
    ptrWrite64 (vm + VM_NUP) (k + 1)

// VMM -> vCPU i. Never dropped: waits while the ring is full.
let vmDown (vm: int) (i: int) (x: int) =
    let r = ptrRead64 (vm + VM_VCPUS + i * 8)
    if r <> 0 then
        while ringTryWriteWake r x = 0 do yield_ ()

let vmDownAll (vm: int) (x: int) =
    let n = ptrRead64 (vm + VM_NVCPU)
    let mutable i = 0
    while i < n do
        vmDown vm i x
        i <- i + 1

// fw_cfg decimal number (0 if absent)
let hvFwcfgNum (name: string) : int =
    let f = hvFwcfgFile name
    let mutable r = 0
    if f <> 0 then
        fwcfgSel (f &&& 0xFFFF)
        let mutable k = 0
        let mutable go = 1
        while go = 1 && k < (f >>> 16) && k < 8 do
            let c = fwcfgByte ()
            if c >= 48 && c <= 57 then r <- r * 10 + (c - 48) else go <- 0
            k <- k + 1
    r

// second number of "AxB" (0 if absent)
let hvFwcfgNum2 (name: string) : int =
    let f = hvFwcfgFile name
    let mutable r = 0
    if f <> 0 then
        fwcfgSel (f &&& 0xFFFF)
        let mutable k = 0
        let mutable phase = 0
        while phase < 2 && k < (f >>> 16) && k < 16 do
            let c = fwcfgByte ()
            if phase = 0 && c = 120 then phase <- 1
            elif phase = 1 && c >= 48 && c <= 57 then r <- r * 10 + (c - 48)
            elif phase = 1 then phase <- 2
            k <- k + 1
    r

// virtio backends: each its own proc, reached only through rings
let HV_BLK_SECTORS = 16384     // 8 MiB RAM disk
let vmAddDevices (vm: int) =
    let id = ptrRead64 (vm + VM_ID)
    let conRing = ringCreate HV_RING_CAP
    let conUp = ringCreate HV_RING_CAP
    let conPid = spawnWith 262144 0 0 (fun () -> hvConProc conRing conUp 0 id)
    vioAdd vm 0 3 5 2 0 conRing conUp
    vmAddUp vm conUp
    let blkRing = ringCreate HV_RING_CAP
    let blkUp = ringCreate HV_RING_CAP
    let blkPid = spawnWith 262144 0 0 (fun () -> hvBlkProc blkRing blkUp 1 HV_BLK_SECTORS)
    // VIRTIO_BLK_F_FLUSH (9); config: capacity in 512-byte sectors
    vioAdd vm 1 2 6 1 (1 <<< 9) blkRing blkUp
    vmAddUp vm blkUp
    ptrWrite64 (vioSlot vm 1 + VIO_CFG) HV_BLK_SECTORS
    let netRing = ringCreate HV_RING_CAP
    let netUp = ringCreate HV_RING_CAP
    let netPid = spawnWith 262144 0 0 (fun () -> hvNetProc netRing netUp 2)
    // VIRTIO_NET_F_MAC (5); config: guest MAC 52:54:00:12:34:56
    vioAdd vm 2 1 7 2 (1 <<< 5) netRing netUp
    vmAddUp vm netUp
    let nc = vioSlot vm 2 + VIO_CFG
    ptrWrite8 nc 0x52
    ptrWrite8 (nc + 1) 0x54
    ptrWrite8 (nc + 2) 0
    ptrWrite8 (nc + 3) 0x12
    ptrWrite8 (nc + 4) 0x34
    ptrWrite8 (nc + 5) 0x56
    // virtio-gpu (opt/fsc/hv/gpu = "WxH") plus virtio-input keyboard and
    // tablet: a window in the compositor. Until J's GPU proc takes clients, a
    // stub compositor blits it to GOP. Input: compositor -> gpu backend ->
    // input backends (rings).
    let gw = hvFwcfgNum "opt/fsc/hv/gpu"
    if gw > 0 then
        let gh0 = hvFwcfgNum2 "opt/fsc/hv/gpu"
        let gh = if gh0 > 0 then gh0 else 768
        let kbdEv = ringCreate 256
        let tabEv = ringCreate 256
        let kbdRing = ringCreate HV_RING_CAP
        let kbdUp = ringCreate HV_RING_CAP
        let kbdPid = spawnWith 262144 0 0 (fun () -> hvInputProc kbdRing kbdUp 4 kbdEv)
        vioAdd vm 4 18 11 2 0 kbdRing kbdUp
        ptrWrite64 (vioSlot vm 4 + VIO_KIND) 1
        vmAddUp vm kbdUp
        let tabRing = ringCreate HV_RING_CAP
        let tabUp = ringCreate HV_RING_CAP
        let tabPid = spawnWith 262144 0 0 (fun () -> hvInputProc tabRing tabUp 5 tabEv)
        vioAdd vm 5 18 12 2 0 tabRing tabUp
        ptrWrite64 (vioSlot vm 5 + VIO_KIND) 2
        vmAddUp vm tabUp
        let gpuRing = ringCreate HV_RING_CAP
        let gpuUp = ringCreate HV_RING_CAP
        let conn = ringCreate 16
        vmAddExtra vm kbdEv
        vmAddExtra vm tabEv
        vmAddExtra vm conn
        let stubPid = spawnWith 262144 0 0 (fun () -> hvStubCompProc conn)
        let gpuPid = spawnWith 262144 0 0 (fun () -> hvGpuProc gpuRing gpuUp 3 conn kbdEv tabEv gw gh)
        vioAdd vm 3 16 10 2 0 gpuRing gpuUp
        vmAddUp vm gpuUp
        ptrWrite32 (vioSlot vm 3 + VIO_CFG + 8) 1          // num_scanouts
        putS "[HV] virtio-gpu pid="
        putd gpuPid
        putS " kbd pid="
        putd kbdPid
        putS " tablet pid="
        putd tabPid
        putS " stub compositor pid="
        putd stubPid
        putS " mode "
        putd gw
        putc 120
        putd gh
        nl ()
    putS "[HV] virtio backends: net pid="
    putd netPid
    putS " console pid="
    putd conPid
    putS " blk pid="
    putd blkPid
    nl ()

let vmNumBackends (vm: int) : int =
    let mutable c = 0
    let mutable i = 0
    while i < VIRTIO_SLOTS do
        if ptrRead64 (vioSlot vm i + VIO_DEVID) <> 0 then c <- c + 1
        i <- i + 1
    c

// Guest reboot: platform devices back to power-on state (guest RAM is not
// cleared; the loader rewrites what it needs)
let vmResetPlatform (vm: int) =
    vIoapicReset vm
    vPitReset vm
    vUartReset vm
    ptrWrite64 (vm + VM_PICMASK) 0xFFFF
    ptrWrite64 (vm + VM_LINELEN) 0
    ptrWrite64 (vm + VM_FLAGS) (ptrRead64 (vm + VM_FLAGS) &&& ~~~2)
    let mutable i = 0
    while i < VIRTIO_SLOTS do
        let s = vioSlot vm i
        if ptrRead64 (s + VIO_DEVID) <> 0 then vioReset s
        i <- i + 1
    ptrWrite64 (vm + VM_STATE) 0

let vmLoad (vm: int) (mode: int) : int =
    if mode = 1 then
        vmLoadTestGuest vm
        1
    else vmLoadLinux vm

// ============================================================================
// vCPU proc
// ============================================================================

let vmDump (vm: int) (v: int) (why: string) =
    putS "[HV] stop: "
    putS why
    putS " vcpu="
    putd (ptrRead64 (v + VC_ID))
    putS " exit="
    putd (ptrRead64 (v + VC_EXIT))
    putS " raw="
    putx (ptrRead64 (v + VC_RAW))
    putS " q1="
    putx (ptrRead64 (v + VC_Q1))
    putS " q2="
    putx (ptrRead64 (v + VC_Q2))
    putS " rip="
    putx (hvRip v)
    putS " cr0="
    putx (hvCr0 v)
    putS " cr3="
    putx (hvCr3 v)
    putS " efer="
    putx (hvEfer v)
    putS " exits="
    putd (ptrRead64 (v + VC_EXITS))
    nl ()

// Handle one exit. Returns 0 to continue, 1 to stop the VM.
let vmHandleExit (vm: int) (v: int) (code: int) : int =
    if code = HX_IO then
        hvHandleIo vm v
        0
    elif code = HX_HLT then
        hvSkip v
        ptrWrite64 (v + VX_HALTED) 1
        0
    elif code = HX_PAUSE then
        // a spinning vCPU gives up the CPU (the peer it waits for may need it)
        ptrWrite64 (v + VX_YIELDTSC) 1
        0
    elif code = HX_INTR || code = HX_PREEMPT || code = HX_NMI then 0
    elif code = HX_IRQWIN then
        hvIrqWindow v 0
        0
    elif code = HX_RDMSR then
        if hvRdmsr vm v (ptrRead64 (v + VC_Q1)) = 1 then hvSkip v else hvInjectGp v
        0
    elif code = HX_WRMSR then
        if hvWrmsr vm v (ptrRead64 (v + VC_Q1)) = 1 then hvSkip v else hvInjectGp v
        0
    elif code = HX_CPUID then
        hvCpuidEmulate vm v
        hvSkip v
        0
    elif code = HX_NPF then
        if hvHandleNpf vm v = 1 then 0
        else
            vmDump vm v "mmio"
            1
    elif code = HX_XSETBV then
        let x = (hvGpr v GR_RAX &&& hvM32) ||| ((hvGpr v GR_RDX &&& hvM32) <<< 32)
        let sup = ptrRead64 (v + VC_HXCR0)
        if hvGpr v GR_RCX &&& hvM32 <> 0 || x &&& 1 = 0 || x &&& ~~~sup <> 0 || (x &&& 4 <> 0 && x &&& 2 = 0) then hvInjectGp v
        else
            hvSetXcr0 v x
            hvSkip v
        0
    elif code = HX_VMCALL then
        hvSetGpr v GR_RAX (-1000)
        hvSkip v
        0
    elif code = HX_UD then
        hvInjectUd v
        0
    elif code = HX_INVD then
        hvSkip v
        0
    elif code = HX_SHUTDOWN then
        vmDump vm v "triple fault"
        1
    else
        vmDump vm v "unhandled exit"
        1

// Power-on state of this vCPU (loaded): BSP runs, APs wait for SIPI
let vmResetVcpu (vs: int) (v: int) (i: int) =
    hvVcpuResetState v
    ptrWrite64 (v + VX_HALTED) 0
    ptrWrite64 (v + VX_KVMCLK) 0
    ptrWrite64 (v + VX_SIPI) 0
    ptrWrite64 (v + VX_YIELDTSC) 0
    ptrWrite64 (v + VX_POWER) (-1)
    ptrWrite64 (v + VX_RUNSTATE) (if i = 0 then 0 else 1)
    vLapicReset (vmLapic vs i) i (if i = 0 then 1 else 0)

// Off = waiting for SIPI, stopped, or halted with interrupts disabled.
// Reported to the VMM on every change (it powers the guest off when all are).
let vcPower (vs: int) (v: int) (i: int) =
    let rs = ptrRead64 (v + VX_RUNSTATE)
    let off =
        if rs <> 0 then 1
        elif ptrRead64 (v + VX_HALTED) = 1 && hvRflags v &&& 0x200 = 0 then 1
        else 0
    if off <> ptrRead64 (v + VX_POWER) then
        ptrWrite64 (v + VX_POWER) off
        hvVcpuSend vs v (HVM_POWER ||| (off <<< 8) ||| (i <<< 12))

// Pending SIPI and halt wake-up (loaded)
let vcPoll (vs: int) (v: int) (la: int) =
    let sipi = ptrRead64 (v + VX_SIPI)
    if sipi <> 0 then
        hvVcpuResetState v
        hvSetupRealMode v ((sipi - 1) <<< 8) 0
        ptrWrite64 (v + VX_SIPI) 0
        ptrWrite64 (v + VX_RUNSTATE) 0
        ptrWrite64 (v + VX_HALTED) 0
    if ptrRead64 (v + VX_RUNSTATE) = 0 && ptrRead64 (v + VX_HALTED) = 1 then
        if vLapicPending la >= 0 && hvRflags v &&& 0x200 <> 0 then ptrWrite64 (v + VX_HALTED) 0

// Enter the guest once, up to the LAPIC deadline or the end of the quantum
let vcEnter (vs: int) (v: int) (la: int) (sliceEnd: int) =
    vmInjectPending vs v
    let now = cpuRdtsc ()
    let dl = ptrRead64 (la + LA_DEADLINE)
    let lim = if dl <> 0 && dl < sliceEnd then dl else sliceEnd
    let code = hvVcpuRun v (if lim <= now then now + 1000 else lim)
    let stop =
        if code = HX_FAIL then
            vmDump vs v "VM entry failed"
            1
        else vmHandleExit vs v code
    if stop = 1 then
        ptrWrite64 (v + VX_RUNSTATE) 2
        hvVcpuSend vs v (HVM_CRASH ||| (ptrRead64 (v + VC_ID) <<< 12))

// Sleep until a message or this vCPU's LAPIC deadline (unloaded meanwhile)
let vcSleep (vs: int) (v: int) (la: int) =
    hvVcpuPut v
    let hz = ptrRead64 (vs + VM_TSCHZ)
    let now = cpuRdtsc ()
    let dl = ptrRead64 (la + LA_DEADLINE)
    let t = if dl = 0 then hz / 10 elif dl <= now then 0 elif dl - now > hz / 10 then hz / 10 else dl - now
    if t > 0 then
        let r = sync (Recv (ptrRead64 (v + VX_RING))) t
        if r <> NOT_READY then hvVcpuOnMsg vs v r
    let _ = hvVcpuLoad v
    ()

// Run until the VMM parks this vCPU (or tells it to exit)
let vcLoop (vs: int) (v: int) =
    let i = ptrRead64 (v + VC_ID)
    let hz = ptrRead64 (vs + VM_TSCHZ)
    let quantum = hz / 500                     // 2 ms on the host CPU, then yield
    let la = vmLapic vs i
    let down = ptrRead64 (v + VX_RING)
    let mutable lastYield = cpuRdtsc ()
    // scheduling health: the longest gap between two passes of this loop
    let mutable prevTop = cpuRdtsc ()
    let mutable maxGap = 0
    let _ = hvVcpuLoad v
    while ptrRead64 (vs + VM_STOPPING) = 0 do
        let top = cpuRdtsc ()
        if top - prevTop > maxGap then maxGap <- top - prevTop
        if top - prevTop > hz then
            putS "[HV] vcpu "
            putd i
            putS " was not run for "
            putd ((top - prevTop) / (hz / 1000))
            putS " ms\n"
        prevTop <- top
        let mutable x = ringTryRead down
        while x <> -1 do
            hvVcpuOnMsg vs v x
            x <- ringTryRead down
        vcPoll vs v la
        let _ = vLapicTimerTick la (cpuRdtsc ())
        vcPoll vs v la
        vcPower vs v i
        if ptrRead64 (vs + VM_STOPPING) = 0 then
            if ptrRead64 (v + VX_RUNSTATE) = 0 && ptrRead64 (v + VX_HALTED) = 0 then
                vcEnter vs v la (lastYield + quantum)
                if ptrRead64 (v + VX_YIELDTSC) = 1 || cpuRdtsc () - lastYield > quantum then
                    ptrWrite64 (v + VX_YIELDTSC) 0
                    hvVcpuPut v
                    yield_ ()
                    let _ = hvVcpuLoad v
                    lastYield <- cpuRdtsc ()
            else
                vcSleep vs v la
                lastYield <- cpuRdtsc ()
    hvVcpuPut v
    if maxGap > hz / 10 then
        putS "[HV] vcpu "
        putd i
        putS " longest gap between runs="
        putd (maxGap / (hz / 1000))
        putS " ms\n"

// pm: parameters (msgAlloc, released here): +0 index, +8 vendor, +16 RAM
// host address, +24 RAM size, +32 NPT root, +40 vCPU count, +48 TSC Hz,
// +56 boot TSC, +64 up ring, +72 down ring, +80 VM id, +88 flags
let hvVcpuProc (pm: int) =
    let i = msgReadI64 pm 0
    let up = msgReadI64 pm 64
    let down = msgReadI64 pm 72
    let vs = pageAllocContiguous VM_PAGES
    let mutable v = 0
    if vs <> 0 then
        memzero vs (VM_PAGES * 4096)
        ptrWrite64 (vs + VM_ROLE) 1
        ptrWrite64 (vs + VM_VENDOR) (msgReadI64 pm 8)
        ptrWrite64 (vs + VM_RAMHPA) (msgReadI64 pm 16)
        ptrWrite64 (vs + VM_RAMSIZE) (msgReadI64 pm 24)
        ptrWrite64 (vs + VM_NPTROOT) (msgReadI64 pm 32)
        ptrWrite64 (vs + VM_NVCPU) (msgReadI64 pm 40)
        ptrWrite64 (vs + VM_TSCHZ) (msgReadI64 pm 48)
        ptrWrite64 (vs + VM_BOOTTSC) (msgReadI64 pm 56)
        ptrWrite64 (vs + VM_RING) up
        ptrWrite64 (vs + VM_ID) (msgReadI64 pm 80)
        ptrWrite64 (vs + VM_FLAGS) (msgReadI64 pm 88)
        v <- hvVcpuAlloc (msgReadI64 pm 8) vs i (msgReadI64 pm 32)
    msgRelease pm
    let mutable ok = 0
    if v <> 0 then
        ptrWrite64 (v + VX_RING) down
        ptrWrite64 (v + VX_VS) vs
        ptrWrite64 (v + VX_RUNSTATE) 2
        if hvVcpuLoad v = 0 then putS "[HV] cannot enable virtualization on this CPU\n"
        else ok <- 1
        hvVcpuPut v
    else putS "[HV] vCPU alloc failed\n"
    if ok = 1 then
        while ringTryWriteWake up (HVM_PARKED ||| (i <<< 12)) = 0 do yield_ ()
    else
        while ringTryWriteWake up (HVM_CRASH ||| (i <<< 12)) = 0 do yield_ ()
    let mutable alive = 1
    while alive = 1 do
        let st = if vs <> 0 then ptrRead64 (vs + VM_STOPPING) else 0
        if st = 2 then alive <- 0
        elif st >= 0x100 && ok = 1 then
            ptrWrite64 (vs + VM_STOPPING) 0
            let _ = hvVcpuLoad v
            vmResetVcpu vs v i
            if i = 0 then vmEntryRegs v (st &&& 0xFF)
            vcLoop vs v
            // report the run's exits, then park
            let m = msgAlloc 64
            if m <> 0 then
                msgWriteI64 m 0 HVR_STATS
                msgWriteI64 m 8 i
                msgWriteI64 m 16 0
                msgWriteI64 m 24 (ptrRead64 (v + VC_EXITS))
                msgWriteI64 m 32 1
                hvVcpuSend vs v m
            ptrWrite64 (v + VC_EXITS) 0
            ptrWrite64 (v + VX_RUNSTATE) 2
            if ptrRead64 (vs + VM_STOPPING) = 1 then ptrWrite64 (vs + VM_STOPPING) 0
            hvVcpuSend vs v (HVM_PARKED ||| (i <<< 12))
        else
            let r = sync (Recv down) 0
            if r >= 0x100000 then msgRelease r
            elif r <> NOT_READY && vs <> 0 && v <> 0 then hvVcpuOnMsg vs v r
            elif r &&& 0xF0000 = HVM_EXIT then alive <- 0
    if v <> 0 then hvVcpuFree v
    if vs <> 0 then
        let mutable p = 0
        while p < VM_PAGES do
            pageFree (vs + p * 4096)
            p <- p + 1
    while ringTryWriteWake up (HVM_GONE ||| (i <<< 12)) = 0 do yield_ ()

// ============================================================================
// VMM proc
// ============================================================================

// VMM: serve one request from a vCPU proc
// Tell the vCPUs when the 16550's DR bit changes (they answer LSR locally).
// Sent before any reply / IRQ that follows on the same down ring.
let vmUartSync (vm: int) =
    let u = vm + VM_UART
    let dr = if ptrRead64 (u + 64) >= 0 then 1 else 0
    if dr <> ptrRead64 (u + 80) then
        ptrWrite64 (u + 80) dr
        vmDownAll vm (HVM_UART ||| dr)

let vmServe (vm: int) (m: int) =
    let kind = msgReadI64 m 0
    let addr = msgReadI64 m 8
    let size = msgReadI64 m 16
    let value = msgReadI64 m 24
    let isW = msgReadI64 m 32
    let rip = msgReadI64 m 48
    let mutable r = hvSizeMask size
    if kind = HVR_PIO then
        if isW = 1 then hvIoWrite vm addr size value else r <- hvIoRead vm addr size
    elif kind = HVR_MMIO then
        if isW = 1 then hvMmioWrite vm addr size value rip else r <- hvMmioRead vm addr size rip
    elif kind = HVR_UARTACK then
        ptrWrite64 (vm + VM_UART + 56) 0
        vUartUpdateIrq vm
    elif kind = HVR_STATS then ptrWrite64 (vm + VM_EXITS) (ptrRead64 (vm + VM_EXITS) + value)
    vmUartSync vm
    if isW = 1 then msgRelease m
    else
        msgWriteI64 m 56 r
        let reply = msgReadI64 m 40
        while ringTryWriteWake reply m = 0 do yield_ ()

let vmBit (x: int) = 1 <<< ((x >>> 12) &&& 15)

// One message from an up ring (vCPU or backend)
// Read requests wait until every up ring is empty: a vCPU's posted writes
// (its own up ring) must reach the devices before another vCPU's read that
// the guest ordered after them (e.g. under the 8250 port lock), and the VMM
// drains the rings in no particular order. VM_RDQ: count, then 16 msgs.
let VM_RDQ = 0x2F00
let VM_RDQMAX = 16

let vmOnUp (vm: int) (x: int) =
    if x >= 0x100000 then
        let n = ptrRead64 (vm + VM_RDQ)
        if msgReadI64 x 32 = 1 || n >= VM_RDQMAX then vmServe vm x
        else
            ptrWrite64 (vm + VM_RDQ + 8 + n * 8) x
            ptrWrite64 (vm + VM_RDQ) (n + 1)
    else
        let k = x &&& 0xF0000
        if k = 0 then
            if x &&& 0xF000 = VIO_CODE_IRQ then
                if ptrRead64 (vm + VM_STATE) = 0 then vioRaise vm (x &&& 0xFF)
            elif x &&& 0xF000 = VIO_CODE_GONE then ptrWrite64 (vm + VM_GONECNT) (ptrRead64 (vm + VM_GONECNT) + 1)
            elif x &&& 0xF000 = VIO_CODE_PWRBTN then
                if ptrRead64 (vm + VM_ACPI) = 1 && ptrRead64 (vm + VM_STATE) = 0 then vmPowerButton vm
            elif x &&& 0xF000 = VIO_CODE_CFG then
                if ptrRead64 (vm + VM_STATE) = 0 then vioConfigChanged vm (x &&& 0xFF)
        elif k = HVM_EOI then vIoapicEoi vm (x &&& 0xFF)
        elif k = HVM_POWER then
            let b = vmBit x
            let old = ptrRead64 (vm + VM_POWEROFF)
            ptrWrite64 (vm + VM_POWEROFF) (if (x >>> 8) &&& 1 = 1 then old ||| b else old &&& ~~~b)
        elif k = HVM_IPI then
            let tgt = (x >>> 12) &&& 15
            let mode = (x >>> 8) &&& 7
            let vec = x &&& 0xFF
            if tgt < ptrRead64 (vm + VM_NVCPU) then
                if mode = 0 || mode = 1 then vmDown vm tgt (HVM_IRQ ||| vec)
                elif mode = 5 then vmDown vm tgt HVM_INIT
                elif mode = 6 then vmDown vm tgt (HVM_SIPI ||| vec)
        elif k = HVM_CRASH then
            if ptrRead64 (vm + VM_STATE) = 0 then ptrWrite64 (vm + VM_STATE) 3
            ptrWrite64 (vm + VM_POWEROFF) (ptrRead64 (vm + VM_POWEROFF) ||| vmBit x)
        elif k = HVM_PARKED then ptrWrite64 (vm + VM_PARKED) (ptrRead64 (vm + VM_PARKED) ||| vmBit x)
        elif k = HVM_GONE then ptrWrite64 (vm + VM_GONECNT) (ptrRead64 (vm + VM_GONECNT) + 1)

// Drain every up ring; returns how many messages were handled
let vmDrainUp (vm: int) : int =
    let n = ptrRead64 (vm + VM_NUP)
    let mutable c = 0
    // passes until one finds every ring empty (bounded: a flood of posted
    // writes from one vCPU must not starve another's read)
    let mutable pass = 0
    let mutable again = 1
    while again = 1 && pass < 8 do
        again <- 0
        pass <- pass + 1
        let mutable k = 0
        while k < n do
            let r = vmUp vm k
            let mutable x = ringTryRead r
            while x <> -1 do
                vmOnUp vm x
                c <- c + 1
                again <- 1
                x <- ringTryRead r
            k <- k + 1
    // every ring was empty at its last read: answer the deferred reads
    let q = ptrRead64 (vm + VM_RDQ)
    let mutable j = 0
    while j < q do
        vmServe vm (ptrRead64 (vm + VM_RDQ + 8 + j * 8))
        j <- j + 1
    ptrWrite64 (vm + VM_RDQ) 0
    c

// Sleep until any up ring has a message, or t TSC ticks. The event is built
// per call (it lives in this proc's GC heap).
let vmWaitUp (vm: int) (t: int) =
    let n = ptrRead64 (vm + VM_NUP)
    let mutable e = Recv (vmUp vm 0)
    let mutable k = 1
    while k < n do
        e <- Choose (Recv (vmUp vm k), e)
        k <- k + 1
    let r = sync e t
    if r <> NOT_READY then
        vmOnUp vm r
        let _ = vmDrainUp vm
        ()

// Wait (bounded) until cond vm holds, serving the up rings meanwhile
let vmWaitFor (vm: int) (field: int) (want: int) (maxMs: int) : int =
    let hz = ptrRead64 (vm + VM_TSCHZ)
    let deadline = cpuRdtsc () + (hz / 1000) * maxMs
    while ptrRead64 (vm + field) <> want && cpuRdtsc () < deadline do
        let _ = vmDrainUp vm
        if ptrRead64 (vm + field) <> want then vmWaitUp vm (hz / 100)
    if ptrRead64 (vm + field) = want then 1 else 0

// One guest run: START every vCPU, serve until the guest stops (power off,
// reset, crash), then PARK them all
let vmRun (vm: int) (mode: int) =
    let n = ptrRead64 (vm + VM_NVCPU)
    let all = (1 <<< n) - 1
    let hz = ptrRead64 (vm + VM_TSCHZ)
    ptrWrite64 (vm + VM_POWEROFF) 0
    ptrWrite64 (vm + VM_PARKED) 0
    ptrWrite64 (vm + VM_EXITS) 0
    vmDownAll vm (HVM_START ||| mode)
    let mutable parking = 0
    let mutable fin = 0
    while fin = 0 do
        let _ = vmDrainUp vm
        vmTick vm
        vmUartSync vm
        if ptrRead64 (vm + VM_STATE) = 0 && ptrRead64 (vm + VM_POWEROFF) = all then
            hvConsoleLineFlush vm
            putS "[HV] guest halted with interrupts off (power off)\n"
            ptrWrite64 (vm + VM_STATE) 1
        if ptrRead64 (vm + VM_STATE) <> 0 && parking = 0 then
            parking <- 1
            vmDownAll vm HVM_PARK
        if parking = 1 && ptrRead64 (vm + VM_PARKED) = all then fin <- 1
        else
            let dl = vmNextDeadline vm
            let now = cpuRdtsc ()
            let t = if dl = 0 then hz / 10 elif dl <= now then 0 elif dl - now > hz / 10 then hz / 10 else dl - now
            if t > 0 then vmWaitUp vm t else yield_ ()
    // exit reports precede PARKED on each up ring, so they are in
    hvConsoleLineFlush vm

// Leave nothing behind: vCPU and backend procs exit, then rings, guest RAM,
// NPT and the VM block go back to the page allocator
let vmTeardown (vm: int) (nb: int) =
    let n = ptrRead64 (vm + VM_NVCPU)
    ptrWrite64 (vm + VM_GONECNT) 0
    vmDownAll vm HVM_EXIT
    let mutable i = 0
    while i < VIRTIO_SLOTS do
        let s = vioSlot vm i
        if ptrRead64 (s + VIO_DEVID) <> 0 then vioSend s VIO_CODE_EXIT
        i <- i + 1
    let ok = vmWaitFor vm VM_GONECNT (n + nb) 5000
    if ok = 0 then
        putS "[HV] teardown: procs not gone ("
        putd (ptrRead64 (vm + VM_GONECNT))
        putS " of "
        putd (n + nb)
        putS ")\n"
    else
        i <- 0
        while i < n do
            pageFree (ptrRead64 (vm + VM_VCPUS + i * 8))
            i <- i + 1
        i <- 0
        while i < VIRTIO_SLOTS do
            let s = vioSlot vm i
            if ptrRead64 (s + VIO_DEVID) <> 0 then pageFree (ptrRead64 (s + VIO_RING))
            i <- i + 1
        i <- 0
        while i < ptrRead64 (vm + VM_NUP) do
            pageFree (vmUp vm i)
            i <- i + 1
        i <- 0
        while i < ptrRead64 (vm + VM_NXTRA) do
            pageFree (ptrRead64 (vm + VM_XTRA + i * 8))
            i <- i + 1
        vmFreeRam vm
        let inp = ptrRead64 (vm + VM_INPUT)
        i <- 0
        while inp <> 0 && i < ptrRead64 (vm + VM_INPUTPAGES) do
            pageFree (inp + i * 4096)
            i <- i + 1
        hvNptFree (ptrRead64 (vm + VM_NPTROOT))
        i <- 0
        while i < VM_PAGES do
            pageFree (vm + i * 4096)
            i <- i + 1

// Spawn vCPU proc i (rings first; the proc copies its parameters)
let vmSpawnVcpu (vm: int) (i: int) : int =
    let up = ringCreate HV_RING_CAP
    let down = ringCreate HV_RING_CAP
    let pm = msgAlloc 96
    if up = 0 || down = 0 || pm = 0 then 0
    else
        ptrWrite64 (vm + VM_VCPUS + i * 8) down
        vmAddUp vm up
        msgWriteI64 pm 0 i
        msgWriteI64 pm 8 (ptrRead64 (vm + VM_VENDOR))
        msgWriteI64 pm 16 (ptrRead64 (vm + VM_RAMHPA))
        msgWriteI64 pm 24 (ptrRead64 (vm + VM_RAMSIZE))
        msgWriteI64 pm 32 (ptrRead64 (vm + VM_NPTROOT))
        msgWriteI64 pm 40 (ptrRead64 (vm + VM_NVCPU))
        msgWriteI64 pm 48 (ptrRead64 (vm + VM_TSCHZ))
        msgWriteI64 pm 56 (ptrRead64 (vm + VM_BOOTTSC))
        msgWriteI64 pm 64 up
        msgWriteI64 pm 72 down
        msgWriteI64 pm 80 (ptrRead64 (vm + VM_ID))
        msgWriteI64 pm 88 (ptrRead64 (vm + VM_FLAGS))
        spawnWith 262144 0 0 (fun () -> hvVcpuProc pm)

let vmReport (vm: int) =
    putS "[HV] VM stopped state="
    putd (ptrRead64 (vm + VM_STATE))
    putS " exits="
    putd (ptrRead64 (vm + VM_EXITS))
    putS " free pages="
    putd freePages
    nl ()

// mode: 1 = test guest, 2 = Linux
let hvVmmProc (mode: int) (ncpu: int) (maxBoots: int) =
    let vendor = hvHwVendor ()
    let free0 = freePages
    putS "[HV] VMM proc pid="
    putd (getMyPid ())
    putS (if vendor = HV_SVM then " AMD SVM" elif vendor = HV_VMX then " Intel VMX" else " none")
    putS " vcpus="
    putd ncpu
    nl ()
    if vendor <> HV_NONE then
        // opt/fsc/hv/mem: guest RAM in MiB (Linux; default 512)
        let memMiB = hvFwcfgNum "opt/fsc/hv/mem"
        let ram = if mode = 1 then 16 * 1048576 elif memMiB >= 64 then memMiB * 1048576 else HV_RAM_DEFAULT
        let vm = vmCreate vendor ram 0
        if vm = 0 then putS "[HV] VM create failed\n"
        else
            ptrWrite64 (vm + VM_NVCPU) ncpu
            ptrWrite64 (vm + VM_ACPI) (if hvFwcfgNum "opt/fsc/hv/acpi" = 1 then 1 else 0)
            let mutable i = 0
            while i < ncpu do
                let pid = vmSpawnVcpu vm i
                putS "[HV] vcpu "
                putd i
                putS " pid="
                putd pid
                nl ()
                i <- i + 1
            if mode = 2 then vmAddDevices vm
            let nb = vmNumBackends vm
            let all = (1 <<< ncpu) - 1
            let ready = vmWaitFor vm VM_PARKED all 5000
            if ready = 0 || ptrRead64 (vm + VM_POWEROFF) <> 0 then putS "[HV] vCPU procs failed to start\n"
            else
                // a stub page of our own for CPUID (the vCPUs have theirs)
                let s = vm + 0xF000
                hvStubInstall s
                hvCpuidRaw s 1 0
                vmBuildMpTable vm (hvCpuidA s) (hvCpuidD s)
                let mutable again = 1
                while again = 1 do
                    again <- 0
                    ptrWrite64 (vm + VM_BOOTS) (ptrRead64 (vm + VM_BOOTS) + 1)
                    if vmLoad vm mode = 1 then
                        putS "[HV] guest start, RAM "
                        putd (ram / 1048576)
                        putS " MiB at host "
                        putx (ptrRead64 (vm + VM_RAMHPA))
                        putS " boot "
                        putd (ptrRead64 (vm + VM_BOOTS))
                        putS " free pages="
                        putd freePages
                        nl ()
                        vmRun vm mode
                        vmReport vm
                        // reboot: reset the platform and boot again (bounded)
                        if ptrRead64 (vm + VM_STATE) = 2 && mode = 2 && ptrRead64 (vm + VM_BOOTS) < maxBoots then
                            vmResetPlatform vm
                            putS "[HV] guest reboot\n"
                            again <- 1
            vmTeardown vm nb
            // let the scheduler reap the exited procs, then account
            let _ = sync Never (ptrRead64 (vm + VM_TSCHZ) / 5)
            procReapDead ()
            putS "[HV] teardown: free pages before="
            putd free0
            putS " after="
            putd freePages
            putS (if freePages >= free0 then " OK\n" else " LEAK\n")

// Kernel boot hook (kernel.fs): starts a VMM proc when fw_cfg opt/fsc/hv
// is present. Default off: no CPU state is touched otherwise.
let hvBoot () =
    let f = hvFwcfgFile "opt/fsc/hv"
    if f <> 0 then
        fwcfgSel (f &&& 0xFFFF)
        let c = fwcfgByte ()
        let mode = if c = 0x6C then 2 else 1          // 'l'inux, else test
        // opt/fsc/hv/smp: vCPU count (1..8; default 1)
        let sn = hvFwcfgNum "opt/fsc/hv/smp"
        let ncpu = if sn >= 1 && sn <= 8 then sn else 1
        // opt/fsc/hv/boots: most guest boots (reboots + 1) before teardown (default 4)
        let bn = hvFwcfgNum "opt/fsc/hv/boots"
        let maxBoots = if bn >= 1 then bn else 4
        let pid = spawnWith (1048576) 0 0 (fun () -> hvVmmProc mode ncpu maxBoots)
        putS "[HV] opt/fsc/hv mode="
        putd mode
        putS " vmm pid="
        putd pid
        nl ()
