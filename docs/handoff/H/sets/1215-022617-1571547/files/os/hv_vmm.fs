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

// VMM-side per-vCPU fields (vCPU block, after the vendor layer's fields)
let VX_HALTED = 0x200
let VX_KVMCLK = 0x208
let VX_RUNSTATE = 0x210         // 0 running, 1 waiting for SIPI, 2 stopped
let VX_YIELDTSC = 0x218
let VX_SIPI = 0x220             // pending SIPI: vector + 1 (applied when this vCPU is loaded)

let VM_KICK = 0x2B08            // an IPI went to another vCPU: end the current turn
let vmVcpu (vm: int) (i: int) = ptrRead64 (vm + VM_VCPUS + i * 8)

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

let vmCreate (vendor: int) (ramBytes: int) (id: int) : int =
    let vm = pageAllocContiguous VM_PAGES
    if vm = 0 then 0
    else
        memzero vm (VM_PAGES * 4096)
        ptrWrite64 (vm + VM_VENDOR) vendor
        ptrWrite64 (vm + VM_ID) id
        ptrWrite64 (vm + VM_TSCHZ) (if tscPerUs > 0 then tscPerUs * 1000000 else 2000000000)
        ptrWrite64 (vm + VM_BOOTTSC) (cpuRdtsc ())
        let raw = pageAllocContiguous ((ramBytes + 0x200000) / 4096)
        if raw = 0 then
            putS "[HV] no memory for guest RAM\n"
            0
        else
            let ram = (raw + 0x1FFFFF) &&& ~~~0x1FFFFF
            memzero ram ramBytes
            ptrWrite64 (vm + VM_RAMHPA) ram
            ptrWrite64 (vm + VM_RAMSIZE) ramBytes
            let root = pageAlloc ()
            if root = 0 then 0
            else
                memzero root 4096
                ptrWrite64 (vm + VM_NPTROOT) root
                let mutable g = 0
                let mutable ok = 1
                while g < ramBytes && ok = 1 do
                    ok <- hvNptMap2M vendor root g (ram + g)
                    g <- g + 0x200000
                if ok = 0 then 0
                else
                    vIoapicReset vm
                    vPitReset vm
                    vUartReset vm
                    ptrWrite64 (vm + VM_PICMASK) 0xFFFF
                    vm

let vmHost (vm: int) (gpa: int) = ptrRead64 (vm + VM_RAMHPA) + gpa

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

let hvIpi (vm: int) (la: int) (icr: int) =
    let vec = icr &&& 0xFF
    let mode = (icr >>> 8) &&& 7
    let me = ptrRead64 (la + LA_ID)
    let n = ptrRead64 (vm + VM_NVCPU)
    let mutable i = 0
    while i < n do
        if vmIpiTarget vm me icr i = 1 then
            let tv = vmVcpu vm i
            let tla = vmLapic vm i
            if mode = 0 || mode = 1 then vLapicAccept tla vec 0
            elif mode = 5 then
                // INIT (the level-deassert form is a no-op)
                if not ((icr >>> 15) &&& 1 = 1 && (icr >>> 14) &&& 1 = 0) && i <> 0 then
                    ptrWrite64 (tv + VX_RUNSTATE) 1
                    ptrWrite64 (tv + VX_SIPI) 0
            elif mode = 6 then
                if ptrRead64 (tv + VX_RUNSTATE) = 1 then ptrWrite64 (tv + VX_SIPI) (vec + 1)
            if i <> me then ptrWrite64 (vm + VM_KICK) 1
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
    elif port >= 0xCF8 && port <= 0xCFF then ()
    elif port >= 0x2E8 && port <= 0x2FF then ()
    elif port >= 0x3E8 && port <= 0x3EF then ()
    else vmLogIo vm port 0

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
        if isIn = 1 then
            let r = hvIoRead vm port size
            let m = hvSizeMask size
            let old = hvGpr v GR_RAX
            let nv = if size = 4 then r &&& hvM32 else (old &&& ~~~m) ||| (r &&& m)
            hvSetGpr v GR_RAX nv
        else hvIoWrite vm port size (hvGpr v GR_RAX &&& hvSizeMask size)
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
let hvMmioRead (vm: int) (v: int) (gpa: int) (size: int) : int =
    let page = gpa &&& ~~~0xFFF
    if page = IOAPIC_GPA then vIoapicRead vm (gpa &&& 0xFF)
    elif gpa >= VIRTIO_MMIO_GPA && gpa < VIRTIO_MMIO_GPA + VIRTIO_SLOTS * 0x1000 then
        vioMmioReadSized vm ((gpa - VIRTIO_MMIO_GPA) >>> 12) (gpa &&& 0xFFF) size
    else
        vmLogMmio vm gpa 0 0 (hvRip v)
        hvSizeMask size

let hvMmioWrite (vm: int) (v: int) (gpa: int) (size: int) (x: int) =
    let page = gpa &&& ~~~0xFFF
    if page = IOAPIC_GPA then vIoapicWrite vm (gpa &&& 0xFF) x
    elif gpa >= VIRTIO_MMIO_GPA && gpa < VIRTIO_MMIO_GPA + VIRTIO_SLOTS * 0x1000 then
        vioMmioWrite vm ((gpa - VIRTIO_MMIO_GPA) >>> 12) (gpa &&& 0xFFF) x
    else vmLogMmio vm gpa 1 x (hvRip v)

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
        if isW = 1 then hvMmioWrite vm v gpa sz (hvMmioWriteValue vm v d)
        else hvMmioReadComplete v d (hvMmioRead vm v gpa sz)
        hvSetRip v (hvRip v + len)
        1

// ============================================================================
// Interrupt delivery, timers, input
// ============================================================================

let vmTick (vm: int) =
    let now = cpuRdtsc ()
    let n = ptrRead64 (vm + VM_NVCPU)
    let mutable i = 0
    while i < n do
        let _ = vLapicTimerTick (vmLapic vm i) now
        i <- i + 1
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

// Earliest pending timer deadline (0 = none)
let vmNextDeadline (vm: int) : int =
    let mutable best = 0
    let n = ptrRead64 (vm + VM_NVCPU)
    let mutable i = 0
    while i < n do
        let dl = ptrRead64 (vmLapic vm i + LA_DEADLINE)
        if dl <> 0 && (best = 0 || dl < best) then best <- dl
        i <- i + 1
    let p = ptrRead64 (vPitCh vm 0 + 48)
    if p <> 0 && (best = 0 || p < best) then best <- p
    if ptrRead64 (vm + VM_INPUT) <> 0 && ptrRead64 (vm + VM_INPUTPOS) < ptrRead64 (vm + VM_INPUTLEN) then
        let t = ptrRead64 (vm + VM_INPUTNEXT)
        let t2 = if t = 0 then cpuRdtsc () + ptrRead64 (vm + VM_TSCHZ) / 100 else t
        if best = 0 || t2 < best then best <- t2
    best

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

let vmLoadTestGuest (vm: int) (v: int) =
    let dst = vmHost vm HV_TEST_GPA
    let mutable i = hvStubOff_hv_tguest
    while i < hvStubOff_hv_end do
        ptrWrite8 (dst + i - hvStubOff_hv_tguest) hvStubBytes.[i]
        i <- i + 1
    vmBuildBootTables vm
    hvSetupLongMode v HV_TEST_GPA 0x80000 HV_PML4_GPA HV_GDT_GPA

let vmPutStrAt (h: int) (s: string) : int = vmPutStrAtRaw h s

let vmE820 (bp: int) (idx: int) (bse: int) (size: int) (typ: int) =
    let e = bp + 0x2D0 + idx * 20
    ptrWrite64 e bse
    ptrWrite64 (e + 8) size
    ptrWrite32 (e + 16) typ

// Linux x86 64-bit boot protocol. Returns 1 on success.
let vmLoadLinux (vm: int) (v: int) : int =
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
    let ok = hvFwcfgRead desc ksel setupBytes pmSize (vmHost vm HV_KERNEL_GPA)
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
    let ram = ptrRead64 (vm + VM_RAMSIZE)
    // initrd near the top of RAM (below initrd_addr_max)
    let inf = hvFwcfgFile "opt/fsc/hv/initrd"
    if inf <> 0 then
        let isize = inf >>> 16
        let maxA = ptrRead32 (hdr + 0x22C)
        let top = if ram - 1 < maxA then ram else maxA + 1
        let at = (top - isize - 4096) &&& ~~~0xFFF
        let ok2 = hvFwcfgRead desc (inf &&& 0xFFFF) 0 isize (vmHost vm at)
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
    let mutable n = vmPutStrAt cl "console=ttyS0,115200 earlyprintk=serial,ttyS0,115200 nokaslr acpi=off pci=off no_timer_check tsc=reliable rdinit=/init panic=-1 i8042.noaux i8042.nokbd"
    n <- n + vioCmdline vm (cl + n)
    // hvboot=N: which boot this is (1 = first; a guest reboot reloads with N+1)
    n <- n + vmPutStrAt (cl + n) " hvboot="
    ptrWrite8 (cl + n) (48 + (ptrRead64 (vm + VM_BOOTS) % 10))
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
    vmE820 bp 2 0xF0000 0x10000 2
    vmE820 bp 3 0x100000 (ram - 0x100000) 1
    ptrWrite8 (bp + 0x1E8) 4
    // console input script
    let ipf = hvFwcfgFile "opt/fsc/hv/input"
    if ipf <> 0 then
        let ilen = ipf >>> 16
        let buf = pageAllocContiguous ((ilen + 4095) / 4096 + 1)
        if buf <> 0 then
            let _ = hvFwcfgRead desc (ipf &&& 0xFFFF) 0 ilen buf
            ptrWrite64 (vm + VM_INPUT) buf
            ptrWrite64 (vm + VM_INPUTLEN) ilen
    vmBuildBootTables vm
    hvSetupLongMode v (HV_KERNEL_GPA + 0x200) 0x8F000 HV_PML4_GPA HV_GDT_GPA
    hvSetGpr v GR_RSI HV_BOOTP_GPA
    1

// virtio backends: each its own proc, reached only through rings
let HV_BLK_SECTORS = 16384     // 8 MiB RAM disk
let vmAddDevices (vm: int) (vmmRing: int) =
    let id = ptrRead64 (vm + VM_ID)
    let conRing = ringCreate 64
    let conPid = spawnWith 262144 0 0 (fun () -> hvConProc conRing vmmRing 0 id)
    vioAdd vm 0 3 5 2 0 conRing
    let blkRing = ringCreate 64
    let blkPid = spawnWith 262144 0 0 (fun () -> hvBlkProc blkRing vmmRing 1 HV_BLK_SECTORS)
    // VIRTIO_BLK_F_FLUSH (9); config: capacity in 512-byte sectors
    vioAdd vm 1 2 6 1 (1 <<< 9) blkRing
    ptrWrite64 (vioSlot vm 1 + VIO_CFG) HV_BLK_SECTORS
    let netRing = ringCreate 64
    let netPid = spawnWith 262144 0 0 (fun () -> hvNetProc netRing vmmRing 2)
    // VIRTIO_NET_F_MAC (5); config: guest MAC 52:54:00:12:34:56
    vioAdd vm 2 1 7 2 (1 <<< 5) netRing
    let nc = vioSlot vm 2 + VIO_CFG
    ptrWrite8 nc 0x52
    ptrWrite8 (nc + 1) 0x54
    ptrWrite8 (nc + 2) 0
    ptrWrite8 (nc + 3) 0x12
    ptrWrite8 (nc + 4) 0x34
    ptrWrite8 (nc + 5) 0x56
    putS "[HV] virtio backends: net pid="
    putd netPid
    putS " console pid="
    putd conPid
    putS " blk pid="
    putd blkPid
    nl ()

// Guest reboot: platform devices back to power-on state (guest RAM is not
// cleared; the loader rewrites what it needs)
let vmResetVcpu (vm: int) (v: int) (i: int) =
    hvVcpuResetState v
    ptrWrite64 (v + VX_HALTED) 0
    ptrWrite64 (v + VX_KVMCLK) 0
    ptrWrite64 (v + VX_SIPI) 0
    ptrWrite64 (v + VX_RUNSTATE) (if i = 0 then 0 else 1)
    vLapicReset (vmLapic vm i) i (if i = 0 then 1 else 0)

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

let vmLoad (vm: int) (v: int) (mode: int) : int =
    if mode = 1 then
        vmLoadTestGuest vm v
        1
    else vmLoadLinux vm v

// ============================================================================
// The exit loop (one vCPU)
// ============================================================================

let vmDump (vm: int) (v: int) (why: string) =
    putS "[HV] stop: "
    putS why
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
        if ptrRead64 (vm + VM_NVCPU) > 1 then ptrWrite64 (vm + VM_KICK) 1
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
        ptrWrite64 (vm + VM_STATE) 3
        1
    else
        vmDump vm v "unhandled exit"
        ptrWrite64 (vm + VM_STATE) 3
        1

// Wait (sleeping, not spinning) until the next timer deadline or a ring
// message. The proc is off the CPU meanwhile; no vCPU is loaded.
let vmWait (vm: int) =
    let dl = vmNextDeadline vm
    let now = cpuRdtsc ()
    let hz = ptrRead64 (vm + VM_TSCHZ)
    let maxWait = hz / 10
    let t = if dl = 0 then maxWait elif dl <= now then 0 else dl - now
    if t > 0 then
        let r = sync (Recv (ptrRead64 (vm + VM_RING))) (if t > maxWait then maxWait else t)
        if r <> NOT_READY && r &&& 0xF000 = VIO_CODE_IRQ then vioRaise vm (r &&& 0xFF)
    else yield_ ()

// Every vCPU is either waiting for SIPI or halted with interrupts off
let vmAllOff (vm: int) : int =
    let n = ptrRead64 (vm + VM_NVCPU)
    let mutable off = 1
    let mutable i = 0
    while i < n do
        let v = vmVcpu vm i
        if ptrRead64 (v + VX_RUNSTATE) = 0 then
            if ptrRead64 (v + VX_HALTED) = 0 || hvRflags v &&& 0x200 <> 0 then off <- 0
        i <- i + 1
    off

// Make vCPU i the loaded one (VMX: one current VMCS per CPU); returns its block
let vmEnter (vm: int) (cur: int) (i: int) : int =
    let v = vmVcpu vm i
    if cur <> i then
        if cur >= 0 then hvVcpuPut (vmVcpu vm cur)
        let _ = hvVcpuLoad v
        ()
    v

let vmLeave (vm: int) (cur: int) =
    if cur >= 0 then hvVcpuPut (vmVcpu vm cur)

// Pending SIPI / halt wake-ups; returns runnable vCPUs. May load vCPUs.
let vmPoll (vm: int) (cur0: int) (curOut: int) : int =
    let n = ptrRead64 (vm + VM_NVCPU)
    let mutable cur = cur0
    let mutable runnable = 0
    let mutable i = 0
    while i < n do
        let v0 = vmVcpu vm i
        let sipi = ptrRead64 (v0 + VX_SIPI)
        if sipi <> 0 then
            let v = vmEnter vm cur i
            cur <- i
            hvVcpuResetState v
            hvSetupRealMode v ((sipi - 1) <<< 8) 0
            ptrWrite64 (v + VX_SIPI) 0
            ptrWrite64 (v + VX_RUNSTATE) 0
            ptrWrite64 (v + VX_HALTED) 0
        if ptrRead64 (v0 + VX_RUNSTATE) = 0 then
            if ptrRead64 (v0 + VX_HALTED) = 1 then
                let la = vmLapic vm i
                if vLapicPending la >= 0 && hvRflags v0 &&& 0x200 <> 0 then ptrWrite64 (v0 + VX_HALTED) 0
            if ptrRead64 (v0 + VX_HALTED) = 0 then runnable <- runnable + 1
        i <- i + 1
    ptrWrite64 curOut cur
    runnable

// Run vCPU i for one turn (until its slice ends, it halts, or a kick).
// Returns 1 to stop the VM.
let vmTurn (vm: int) (v: int) (sliceEnd: int) : int =
    let mutable stop = 0
    let mutable go = 1
    ptrWrite64 (vm + VM_KICK) 0
    while go = 1 do
        vmInjectPending vm v
        let now = cpuRdtsc ()
        let dl = vmNextDeadline vm
        let lim = if dl <> 0 && dl < sliceEnd then dl else sliceEnd
        let code = hvVcpuRun v (if lim <= now then now + 1000 else lim)
        if code = HX_FAIL then
            vmDump vm v "VM entry failed"
            ptrWrite64 (vm + VM_STATE) 3
            stop <- 1
        else stop <- vmHandleExit vm v code
        if ptrRead64 (vm + VM_STATE) <> 0 then stop <- 1
        if stop = 1 || ptrRead64 (v + VX_HALTED) = 1 || ptrRead64 (v + VX_RUNSTATE) <> 0 then go <- 0
        elif ptrRead64 (vm + VM_KICK) = 1 || cpuRdtsc () >= sliceEnd then go <- 0
        else
            vmTick vm
            vioDrain vm
    stop

let vmRunLoop (vm: int) =
    let hz = ptrRead64 (vm + VM_TSCHZ)
    let n = ptrRead64 (vm + VM_NVCPU)
    let quantum = hz / 500                    // 2 ms on the host CPU, then yield
    let slice = if n > 1 then hz / 2000 else quantum
    let scratch = vm + VM_IMM + 0x80
    let mutable cur = -1
    let mutable stop = 0
    let mutable lastYield = cpuRdtsc ()
    while stop = 0 do
        vioDrain vm
        vmTick vm
        let runnable = vmPoll vm cur scratch
        cur <- ptrRead64 scratch
        if runnable = 0 then
            if vmAllOff vm = 1 then
                hvConsoleLineFlush vm
                putS "[HV] guest halted with interrupts off (power off)\n"
                ptrWrite64 (vm + VM_STATE) 1
                stop <- 1
            else
                vmLeave vm cur
                cur <- -1
                vmWait vm
                lastYield <- cpuRdtsc ()
        else
            let mutable i = 0
            while i < n && stop = 0 do
                let v0 = vmVcpu vm i
                if ptrRead64 (v0 + VX_RUNSTATE) = 0 && ptrRead64 (v0 + VX_HALTED) = 0 then
                    let v = vmEnter vm cur i
                    cur <- i
                    stop <- vmTurn vm v (cpuRdtsc () + slice)
                i <- i + 1
            if stop = 0 && cpuRdtsc () - lastYield > quantum then
                vmLeave vm cur
                cur <- -1
                yield_ ()
                lastYield <- cpuRdtsc ()
    hvConsoleLineFlush vm
    vmLeave vm cur

// ============================================================================
// The VMM proc
// ============================================================================

// mode: 1 = test guest, 2 = Linux
let hvVmmProc (mode: int) (ring: int) (ncpu: int) =
    let vendor = hvHwVendor ()
    putS "[HV] VMM proc pid="
    putd (getMyPid ())
    putS (if vendor = HV_SVM then " AMD SVM" elif vendor = HV_VMX then " Intel VMX" else " none")
    putS " vcpus="
    putd ncpu
    nl ()
    if vendor <> HV_NONE then
        let ram = if mode = 1 then 16 * 1048576 else HV_RAM_DEFAULT
        let vm = vmCreate vendor ram 0
        if vm = 0 then putS "[HV] VM create failed\n"
        else
            ptrWrite64 (vm + VM_RING) ring
            ptrWrite64 (vm + VM_NVCPU) ncpu
            let mutable allOk = 1
            let mutable i = 0
            while i < ncpu do
                vLapicReset (vmLapic vm i) i (if i = 0 then 1 else 0)
                let vi = hvVcpuAlloc vendor vm i (ptrRead64 (vm + VM_NPTROOT))
                ptrWrite64 (vm + VM_VCPUS + i * 8) vi
                if vi = 0 then allOk <- 0
                else ptrWrite64 (vi + VX_RUNSTATE) (if i = 0 then 0 else 1)
                i <- i + 1
            let v = vmVcpu vm 0
            if allOk = 0 then putS "[HV] vCPU alloc failed\n"
            elif hvVcpuLoad v = 0 then putS "[HV] cannot enable virtualization on this CPU\n"
            else
                let s = hvS v
                hvCpuidRaw s 1 0
                vmBuildMpTable vm (hvCpuidA s) (hvCpuidD s)
                if mode = 2 then vmAddDevices vm ring
                let mutable again = 1
                while again = 1 do
                    ptrWrite64 (vm + VM_BOOTS) (ptrRead64 (vm + VM_BOOTS) + 1)
                    let ok = vmLoad vm v mode
                    again <- 0
                    if ok = 1 then
                        putS "[HV] guest start, RAM "
                        putd (ram / 1048576)
                        putS " MiB at host "
                        putx (ptrRead64 (vm + VM_RAMHPA))
                        putS " boot "
                        putd (ptrRead64 (vm + VM_BOOTS))
                        nl ()
                        hvVcpuPut v
                        vmRunLoop vm
                        let mutable ex = 0
                        let mutable j = 0
                        while j < ncpu do
                            ex <- ex + ptrRead64 (vmVcpu vm j + VC_EXITS)
                            j <- j + 1
                        putS "[HV] VM stopped state="
                        putd (ptrRead64 (vm + VM_STATE))
                        putS " exits="
                        putd ex
                        nl ()
                        // reboot: reset the platform and boot again (bounded)
                        if ptrRead64 (vm + VM_STATE) = 2 && mode = 2 && ptrRead64 (vm + VM_BOOTS) < 4 then
                            let mutable k = ncpu - 1
                            while k >= 0 do
                                let vk = vmVcpu vm k
                                let _ = hvVcpuLoad vk
                                vmResetVcpu vm vk k
                                if k > 0 then hvVcpuPut vk
                                k <- k - 1
                            vmResetPlatform vm
                            putS "[HV] guest reboot\n"
                            again <- 1

// Kernel boot hook (kernel.fs): starts a VMM proc when fw_cfg opt/fsc/hv
// is present. Default off: no CPU state is touched otherwise.
let hvBoot () =
    let f = hvFwcfgFile "opt/fsc/hv"
    if f <> 0 then
        fwcfgSel (f &&& 0xFFFF)
        let c = fwcfgByte ()
        let mode = if c = 0x6C then 2 else 1          // 'l'inux, else test
        // opt/fsc/hv/smp: vCPU count (one digit, 1..8; default 1)
        let sf = hvFwcfgFile "opt/fsc/hv/smp"
        let mutable ncpu = 1
        if sf <> 0 then
            fwcfgSel (sf &&& 0xFFFF)
            let d = fwcfgByte () - 48
            if d >= 1 && d <= 8 then ncpu <- d
        let ring = ringCreate 64
        let pid = spawnWith (1048576) 0 0 (fun () -> hvVmmProc mode ring ncpu)
        putS "[HV] opt/fsc/hv mode="
        putd mode
        putS " vmm pid="
        putd pid
        nl ()
