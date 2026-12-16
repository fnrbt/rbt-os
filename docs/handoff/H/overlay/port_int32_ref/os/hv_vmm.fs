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
//
// int32 port: VM blocks, vCPU blocks and LAPIC pages are KPtr; 64-bit slots
// hold small ints (hvRdI/hvWrI) or int64 quantities (TSC, GPAs, registers,
// MSR values). Guest-physical addresses are int64 (small fixed GPAs below
// 16 MiB stay int constants). Rings and msg handles stay int.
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

let VX_RING = 0x228             // this vCPU proc's inbound ring
let VX_POWER = 0x230            // last power state reported to the VMM (0/1, -1 = none yet)
let VX_VS = 0x238               // the vCPU proc's private VM-block copy


let vmPutHexLine (tag: string) (x: int) =
    putS tag
    putx x
    nl ()

// 64-bit hex, same format as putx ("0x" + 16 digits)
let hvPutxL (x: int64) =
    putc 48
    putc 120
    let mutable i = 60
    while i >= 0 do
        let d = int ((x >>> i) &&& 15L)
        putc (if d < 10 then 48 + d else 87 + d)
        i <- i - 4

// ============================================================================
// fw_cfg: directory lookup with size, DMA reads straight into guest RAM
// ============================================================================

let hvBswap32 (x: int) =
    ((x &&& 0xFF) <<< 24) ||| ((x &&& 0xFF00) <<< 8) ||| ((x >>> 8) &&& 0xFF00) ||| ((x >>> 24) &&& 0xFF)

// Returns sel | size << 16 (0 = absent). int64: a file of 32 KiB or more
// does not fit an int32 after the shift.
let hvFwcfgFile (name: string) : int64 =
    if fwcfgPresent () = 0 then 0L
    else
        fwcfgSel 0x19
        let count = fwcfgBE 4
        let mutable found = 0L
        let mutable i = 0
        while i < count && i < 4096 do
            let size = fwcfgBE 4
            let sel = fwcfgBE 2
            let _ = fwcfgBE 2
            if fwcfgNameIs name = 1 && found = 0L then found <- int64 sel ||| ((int64 size &&& hvM32) <<< 16)
            i <- i + 1
        found

let hvFwcfgSel (f: int64) : int = int (f &&& 0xFFFFL)
let hvFwcfgSize (f: int64) : int = int (f >>> 16)

let hvFwcfgHasDma () =
    fwcfgSel 1
    let f = fwcfgByte () ||| (fwcfgByte () <<< 8)
    (f >>> 1) &&& 1

// One DMA transfer: control = sel << 16 | flags (8 select, 4 skip, 2 read).
// desc is a 16-byte scratch below 4 GiB. Returns 1 on success.
let hvFwcfgDma (desc: KPtr) (control: int) (len: int) (dst: int64) : int =
    kWr32 desc 0 (hvBswap32 control)
    kWr32 desc 4 (hvBswap32 len)
    kWr32 desc 8 (hvBswap32 (int ((dst >>> 32) &&& hvM32)))
    kWr32 desc 12 (hvBswap32 (int (dst &&& hvM32)))
    cpuMfence ()
    let dp = hvPa desc
    portOut32 0x514 (hvBswap32 (int ((dp >>> 32) &&& hvM32)))
    portOut32 0x518 (hvBswap32 (int (dp &&& hvM32)))
    let mutable spins = 0
    while (hvBswap32 (kRd32 desc 0) &&& 0xFFFFFFFE) <> 0 && spins < 100000000 do
        cpuPause ()
        spins <- spins + 1
    if hvBswap32 (kRd32 desc 0) = 0 then 1 else 0

// Read [skip, skip+len) of file sel to host address dst (DMA, or byte
// port reads when the DMA interface is absent).
let hvFwcfgRead (desc: KPtr) (sel: int) (skip: int) (len: int) (dst: KPtr) : int =
    if hvFwcfgHasDma () = 1 then
        let ok1 = if skip > 0 then hvFwcfgDma desc ((sel <<< 16) ||| 8 ||| 4) skip 0L else hvFwcfgDma desc ((sel <<< 16) ||| 8) 0 0L
        if ok1 = 0 then 0 else hvFwcfgDma desc 2 len (hvPa dst)
    else
        fwcfgSel sel
        let mutable i = 0
        while i < skip do
            let _ = fwcfgByte ()
            i <- i + 1
        i <- 0
        while i < len do
            kWr8 dst i (fwcfgByte ())
            i <- i + 1
        1

// ============================================================================
// VM creation: block, guest RAM, nested page tables
// ============================================================================

let VM_RAWHPA = 0x2B58         // guest RAM allocation (before 2 MiB alignment)
let VM_RAWPAGES = 0x2B60

// VM_RAMHPA / VM_NPTROOT hold physical addresses; VM_RAWHPA, VM_INPUT kvas
let vmNptRoot (vm: KPtr) : KPtr = kvaOfPaddr (paddrOf (kRd64 vm VM_NPTROOT))

let vmCreate (vendor: int) (ramBytes: int) (id: int) : KPtr =
    let vm = pageAllocContiguousK VM_PAGES
    if hvNull vm then kptrNull
    else
        hvZero vm (VM_PAGES * 4096)
        hvWrI vm VM_VENDOR vendor
        hvWrI vm VM_ID id
        kWr64 vm VM_TSCHZ (if tscPerUs > 0 then int64 tscPerUs * 1000000L else 2000000000L)
        kWr64 vm VM_BOOTTSC (hvTsc ())
        let rawPages = (ramBytes + 0x200000) / 4096
        let raw = pageAllocContiguousK rawPages
        if hvNull raw then
            putS "[HV] no memory for guest RAM\n"
            kptrNull
        else
            let ram = kptrOf ((int64 raw + 0x1FFFFFL) &&& ~~~0x1FFFFFL)
            kWrPtr vm VM_RAWHPA raw
            hvWrI vm VM_RAWPAGES rawPages
            hvZero ram ramBytes
            kWr64 vm VM_RAMHPA (hvPa ram)
            kWr64 vm VM_RAMSIZE (int64 ramBytes)
            let root = pageAllocK ()
            if hvNull root then kptrNull
            else
                hvZero root 4096
                kWr64 vm VM_NPTROOT (hvPa root)
                let mutable g = 0
                let mutable ok = 1
                while g < ramBytes && ok = 1 do
                    ok <- hvNptMap2M vendor root (int64 g) (paddrOfKva (kAdd ram g))
                    g <- g + 0x200000
                if ok = 0 then kptrNull
                else
                    vIoapicReset vm
                    vPitReset vm
                    vUartReset vm
                    hvWrI vm VM_PICMASK 0xFFFF
                    vm

// Host address of a GPA inside guest RAM (no bounds check: loader use)
let vmHost (vm: KPtr) (gpa: int) : KPtr = kAdd (vmRamHost vm) gpa

// Identity page tables (4 GiB, 2 MiB pages) and the boot GDT in guest RAM
let vmBuildBootTables (vm: KPtr) =
    let pml4 = vmHost vm HV_PML4_GPA
    let pdpt = vmHost vm HV_PDPT_GPA
    hvZero pml4 4096
    hvZero pdpt 4096
    kWr64 pml4 0 (int64 HV_PDPT_GPA ||| 3L)
    let mutable i = 0
    while i < 4 do
        let pdg = HV_PD_GPA + i * 4096
        kWr64 pdpt (i * 8) (int64 pdg ||| 3L)
        let pd = vmHost vm pdg
        let mutable j = 0
        while j < 512 do
            kWr64 pd (j * 8) ((int64 (i * 512 + j) * 0x200000L) ||| 0x83L)
            j <- j + 1
        i <- i + 1
    let gdt = vmHost vm HV_GDT_GPA
    hvZero gdt 32
    kWr64 gdt 16 ((0x00AF9A00L <<< 32) ||| 0xFFFFL)   // 0x10: code64
    kWr64 gdt 24 ((0x00CF9200L <<< 32) ||| 0xFFFFL)   // 0x18: data

// ============================================================================
// MP table (no ACPI: the guest boots with acpi=off and finds CPUs, the
// IOAPIC and the ISA IRQ routing here)
// ============================================================================

let mpSum (a: KPtr) (n: int) =
    let mutable s = 0
    let mutable i = 0
    while i < n do
        s <- s + kRd8 a i
        i <- i + 1
    (0x100 - (s &&& 0xFF)) &&& 0xFF

let mpPutStr (a: KPtr) (s: string) (n: int) =
    let p = kptrOf (int64 (objAddr s))
    let len = int ((kRd64 p 0 >>> 16) &&& 0xFFFFL)
    let mutable i = 0
    while i < n do
        kWr8 a i (if i < len then kRd8 p (16 + i) else 32)
        i <- i + 1

let mpIoEntry (e: KPtr) (typ: int) (srcIrq: int) (apic: int) (pin: int) =
    kWr8 e 0 typ
    kWr8 e 1 0
    kWr16 e 2 0
    kWr8 e 4 0
    kWr8 e 5 srcIrq
    kWr8 e 6 apic
    kWr8 e 7 pin

let vmBuildMpTable (vm: KPtr) (cpuSig: int) (cpuFeat: int) =
    let fp = vmHost vm HV_MPTABLE_GPA
    hvZero fp 4096
    let ct = kAdd fp 16
    let nc = hvRdI vm VM_NVCPU
    let ioapicId = nc
    // entries after the 44-byte header
    let mutable eo = 44
    let mutable count = 0
    let mutable c = 0
    while c < nc do
        let e = kAdd ct eo
        kWr8 e 0 0
        kWr8 e 1 c
        kWr8 e 2 0x14
        kWr8 e 3 (if c = 0 then 3 else 1)
        kWr32 e 4 cpuSig
        kWr32 e 8 cpuFeat
        eo <- eo + 20
        count <- count + 1
        c <- c + 1
    let eb = kAdd ct eo
    kWr8 eb 0 1
    kWr8 eb 1 0
    mpPutStr (kAdd eb 2) "ISA" 6
    eo <- eo + 8
    count <- count + 1
    let ea = kAdd ct eo
    kWr8 ea 0 2
    kWr8 ea 1 ioapicId
    kWr8 ea 2 0x11
    kWr8 ea 3 1
    kWr32 ea 4 (int IOAPIC_GPA)
    eo <- eo + 8
    count <- count + 1
    let mutable irq = 0
    while irq < 16 do
        if irq <> 2 then
            mpIoEntry (kAdd ct eo) 3 irq ioapicId (if irq = 0 then 2 else irq)
            eo <- eo + 8
            count <- count + 1
        irq <- irq + 1
    // LINT0 = ExtINT, LINT1 = NMI on all local APICs
    let l0 = kAdd ct eo
    kWr8 l0 0 4
    kWr8 l0 1 3
    kWr16 l0 2 0
    kWr8 l0 4 0
    kWr8 l0 5 0
    kWr8 l0 6 0xFF
    kWr8 l0 7 0
    eo <- eo + 8
    let l1 = kAdd ct eo
    kWr8 l1 0 4
    kWr8 l1 1 1
    kWr16 l1 2 0
    kWr8 l1 4 0
    kWr8 l1 5 0
    kWr8 l1 6 0xFF
    kWr8 l1 7 1
    eo <- eo + 8
    count <- count + 2
    let len = eo
    mpPutStr ct "PCMP" 4
    kWr16 ct 4 len
    kWr8 ct 6 4
    mpPutStr (kAdd ct 8) "FSCHV" 8
    mpPutStr (kAdd ct 16) "VMM" 12
    kWr16 ct 34 count
    kWr32 ct 36 (int (0xFEEL <<< 20))
    kWr8 ct 7 (mpSum ct len)
    // floating pointer
    mpPutStr fp "_MP_" 4
    kWr32 fp 4 (HV_MPTABLE_GPA + 16)
    kWr8 fp 8 1
    kWr8 fp 9 4
    kWr8 fp 10 (mpSum fp 16)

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

// Leaves and EAX values compared as unsigned 32-bit (int64): leaf
// 0x8000_0000 and up is negative as an int32.
let hvU32 (x: int) : int64 = int64 x &&& hvM32

let hvCpuidEmulate (vm: KPtr) (v: KPtr) =
    let s = hvS v
    let leafL = hvGpr v GR_RAX &&& hvM32
    let leaf = int leafL
    let sub = int (hvGpr v GR_RCX &&& hvM32)
    let id = hvRdI v VC_ID
    let nc = hvRdI vm VM_NVCPU
    let extBase = 0x80000000L
    let kvmBase = 0x40000000L
    hvCpuidRaw s leaf sub
    let mutable a = hvCpuidA s
    let mutable b = hvCpuidB s
    let mutable c = hvCpuidC s
    let mutable d = hvCpuidD s
    if leafL = 0L then
        if hvU32 a > 0xDL then a <- 0xD
    elif leafL = 1L then
        b <- (b &&& 0xFFFF) ||| (nc <<< 16) ||| (id <<< 24)
        let osx = if (hvCr4 v >>> 18) &&& 1L = 1L then hvBit 27 else 0
        c <- (c &&& cpuidKeep1C) ||| hvBit 21 ||| hvBit 24 ||| hvBit 31 ||| osx
        d <- (d &&& cpuidKeep1D) ||| (if nc > 1 then hvBit 28 else 0)
    elif leafL = 2L || leafL = 4L then ()
    elif leafL = 7L then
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
    elif leafL = 0xBL then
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
    elif leafL = 0xDL then
        if sub = 0 then
            a <- a &&& 7
            d <- 0
            let avx = (a >>> 2) &&& 1
            let gx = kRd64 v VC_GXCR0
            b <- if gx &&& 4L <> 0L then 832 else 576
            c <- if avx = 1 then 832 else 576
        elif sub = 1 then
            // XSAVEOPT/XSAVEC/XGETBV1, no XSAVES. EBX = compacted size for
            // XCR0|XSS (Linux uses it as the kernel buffer size with XSAVEC)
            a <- a &&& 7
            let gx = kRd64 v VC_GXCR0
            b <- if gx &&& 4L <> 0L then 832 else 576
            c <- 0
            d <- 0
        elif sub = 2 then ()
        else
            a <- 0
            b <- 0
            c <- 0
            d <- 0
    elif leafL = kvmBase then
        a <- int (kvmBase ||| 1L)
        b <- 0x4B4D564B
        c <- 0x564B4D56
        d <- 0x4D
    elif leafL = (kvmBase ||| 1L) then
        // CLOCKSOURCE2, NOP_IO_DELAY, CLOCKSOURCE_STABLE
        a <- hvBit 3 ||| hvBit 1 ||| hvBit 24
        b <- 0
        c <- 0
        d <- 0
    elif leafL = extBase then
        if hvU32 a > extBase + 8L then a <- int (extBase + 8L)
    elif leafL = extBase + 1L then
        b <- 0
        c <- c &&& cpuidKeepX1C
        d <- (d &&& cpuidKeepX1D) ||| (d &&& cpuidKeep1D &&& 0x1FFFF)
    elif leafL >= extBase + 2L && leafL <= extBase + 6L then ()
    elif leafL = extBase + 7L then
        a <- 0
        b <- 0
        c <- 0
        d <- d &&& hvBit 8
    elif leafL = extBase + 8L then
        b <- 0
        c <- nc - 1
        d <- 0
    else
        a <- 0
        b <- 0
        c <- 0
        d <- 0
    // CPUID zero-extends into RAX..RDX: no sign extension of bit 31
    hvSetGpr v GR_RAX (hvU32 a)
    hvSetGpr v GR_RBX (hvU32 b)
    hvSetGpr v GR_RCX (hvU32 c)
    hvSetGpr v GR_RDX (hvU32 d)

// ============================================================================
// MSRs
// ============================================================================

let MSR_KVM_WALL = (0x4B56 <<< 16) ||| 0x4D00
let MSR_KVM_SYSTIME = (0x4B56 <<< 16) ||| 0x4D01

// Small sticky table for harmless MSRs the guest reads back (KVM keeps
// these too): 32 entries of (msr, value) at VM + 0x3000. Returns the value
// slot, or null.
let vmMsrSlot (vm: KPtr) (msr: int) (create: int) : KPtr =
    let t = kAdd vm 0x3000
    let key = hvU32 msr + 1L
    let mutable r = kptrNull
    let mutable i = 0
    while i < 32 && hvNull r do
        let m = kRd64 t (i * 16)
        if m = key then r <- kAdd t (i * 16 + 8)
        elif m = 0L && create = 1 then
            kWr64 t (i * 16) key
            r <- kAdd t (i * 16 + 8)
        i <- i + 1
    r

// Accepted with reads of 0 / last write (no host effect)
let hvMsrHarmless (msr: int) : int =
    let hi = (msr >>> 16) &&& 0xFFFF
    if msr = 0x8B || msr = 0x79 || msr = 0x17 then 1
    elif hi = 0xC001 then
        let lo = msr &&& 0xFFFF
        if lo = 0x0015 || lo = 0x1029 || lo = 0x001F || lo = 0x0010 || lo = 0x1022 || lo = 0x1020 || lo = 0x1023 || lo = 0x00140 || lo = 0x0141 then 1
        else 0
    else 0

let hvKvmclockUpdate (vm: KPtr) (v: KPtr) =
    let m = kRd64 v VX_KVMCLK
    if m &&& 1L = 1L then
        let h = hvGpaHost vm (m &&& ~~~1L)
        if not (hvNull h) then
            let hz = vmHz vm
            // ns = (tsc_delta << shift) * mul >> 32
            let mutable shift = 0
            let mutable mul = (1000000000L <<< 32) / hz
            while mul >= (1L <<< 32) do
                shift <- shift + 1
                mul <- (1000000000L <<< 32) / (hz <<< shift)
            while mul < (1L <<< 31) && shift > -8 do
                shift <- shift - 1
                mul <- ((1000000000L <<< 32) / hz) <<< (0 - shift)
            let now = hvTsc ()
            let ver = kRd32 h 0
            kWr32 h 0 (ver + 1)
            cpuMfence ()
            kWr64 h 8 now
            kWr64 h 16 (hvTscToNs vm (now - kRd64 vm VM_BOOTTSC))
            kWr32 h 24 (int (mul &&& hvM32))
            kWr8 h 28 (shift &&& 0xFF)
            kWr8 h 29 1          // PVCLOCK_TSC_STABLE_BIT
            cpuMfence ()
            kWr32 h 0 (ver + 2)

let hvKvmWallClock (vm: KPtr) (gpa: int64) =
    let h = hvGpaHost vm gpa
    if not (hvNull h) then
        let ver = kRd32 h 0
        kWr32 h 0 (ver + 1)
        kWr32 h 4 (int HV_EPOCH)
        kWr32 h 8 0
        kWr32 h 0 (ver + 2)

// Half of a 64-bit register pair as a 32-bit x2APIC register
let hvHalf64 (p: KPtr) (off: int) (idx: int) : int64 =
    (kRd64 p (off + (idx / 2) * 8) >>> (32 * (idx &&& 1))) &&& hvM32

// x2APIC register read (msr 0x800..0x8FF). -1 = #GP
let hvX2apicRead (vm: KPtr) (la: KPtr) (reg: int) : int64 =
    if reg = 0x02 then kRd64 la LA_ID
    elif reg = 0x03 then 0x50014L
    elif reg = 0x08 then kRd64 la LA_TPR
    elif reg = 0x0A then int64 (vLapicPpr la)
    elif reg = 0x0D then kRd64 la LA_LDR
    elif reg = 0x0F then kRd64 la LA_SVR
    elif reg >= 0x10 && reg < 0x18 then hvHalf64 la LA_ISR (reg - 0x10)
    elif reg >= 0x18 && reg < 0x20 then hvHalf64 la LA_TMR (reg - 0x18)
    elif reg >= 0x20 && reg < 0x28 then hvHalf64 la LA_IRR (reg - 0x20)
    elif reg = 0x28 then kRd64 la LA_ESR
    elif reg = 0x2F then kRd64 (vLapicLvt la 6) 0
    elif reg = 0x30 then kRd64 la LA_ICR
    elif reg >= 0x32 && reg <= 0x37 then kRd64 (vLapicLvt la (reg - 0x32)) 0
    elif reg = 0x38 then kRd64 la LA_TMICT
    elif reg = 0x39 then vLapicCurrentCount vm la
    elif reg = 0x3E then kRd64 la LA_TDCR
    else -1L

// IPI from the x2APIC ICR (single vCPU for now: self / all-incl-self)
// Is vCPU i a destination of this ICR (x2APIC: 32-bit dest, cluster logical)?
let vmIpiTarget (vm: KPtr) (me: int) (icr: int64) (i: int) : int =
    let sh = int ((icr >>> 18) &&& 3L)
    let dest = (icr >>> 32) &&& hvM32
    if sh = 1 then (if i = me then 1 else 0)
    elif sh = 2 then 1
    elif sh = 3 then (if i <> me then 1 else 0)
    elif dest = hvM32 then 1
    elif (icr >>> 11) &&& 1L = 1L then
        if (dest >>> 16) = int64 (i >>> 4) && (dest &&& 0xFFFFL) &&& (1L <<< (i &&& 15)) <> 0L then 1 else 0
    elif dest = int64 i then 1
    else 0

// ICR write (vCPU proc). Self-IPIs stay local; the rest go up to the VMM
// proc, which forwards them to the target's down ring.
let hvIpi (vm: KPtr) (la: KPtr) (icr: int64) =
    let vec = int (icr &&& 0xFFL)
    let mode = int ((icr >>> 8) &&& 7L)
    let me = hvRdI la LA_ID
    let n = hvRdI vm VM_NVCPU
    // INIT level de-assert is a no-op
    let deassert = if mode = 5 && (icr >>> 15) &&& 1L = 1L && (icr >>> 14) &&& 1L = 0L then 1 else 0
    let mutable i = 0
    while i < n do
        if vmIpiTarget vm me icr i = 1 then
            if i = me then
                if mode = 0 || mode = 1 then vLapicAccept la vec 0
            elif deassert = 0 && (mode = 0 || mode = 1 || mode = 5 || mode = 6) then
                let _ = ringTryWriteWake (hvRdI vm VM_RING) (HVM_IPI ||| vec ||| (mode <<< 8) ||| (i <<< 12))
                ()
        i <- i + 1

let hvX2apicWrite (vm: KPtr) (la: KPtr) (reg: int) (x: int64) : int =
    if reg = 0x08 then
        kWr64 la LA_TPR (x &&& 0xFFL)
        1
    elif reg = 0x0B then
        vLapicEoi vm la
        1
    elif reg = 0x0F then
        kWr64 la LA_SVR (x &&& 0x13FFL)
        1
    elif reg = 0x28 then
        kWr64 la LA_ESR 0L
        1
    elif reg = 0x2F then
        kWr64 (vLapicLvt la 6) 0 (x &&& 0x117FFL)
        1
    elif reg = 0x30 then
        kWr64 la LA_ICR x
        hvIpi vm la x
        1
    elif reg = 0x32 then
        let old = vLapicTimerMode la
        kWr64 (vLapicLvt la LVT_TIMER) 0 (x &&& 0x701FFL)
        let mode = vLapicTimerMode la
        if mode <> old then
            kWr64 la LA_DEADLINE 0L
            kWr64 la LA_TSCDL 0L
            kWr64 la LA_TMICT 0L
        1
    elif reg >= 0x33 && reg <= 0x37 then
        kWr64 (vLapicLvt la (reg - 0x32)) 0 (x &&& 0x1F7FFL)
        1
    elif reg = 0x38 then
        if vLapicTimerMode la <> 2 then
            kWr64 la LA_TMICT (x &&& hvM32)
            vLapicTimerArmCount vm la
        1
    elif reg = 0x3E then
        kWr64 la LA_TDCR (x &&& 0xBL)
        1
    elif reg = 0x3F then
        vLapicAccept la (int (x &&& 0xFFL)) 0
        1
    else 0

let vmLogMsr (vm: KPtr) (msr: int) (isWrite: int) =
    let n = hvRdI vm VM_MSRLOG
    if n < 64 then
        hvWrI vm VM_MSRLOG (n + 1)
        putS (if isWrite = 1 then "[HV] unhandled wrmsr " else "[HV] unhandled rdmsr ")
        hvPutxL (hvU32 msr)
        nl ()

// Returns 1 if handled (value in RDX:RAX), 0 = inject #GP
let hvRdmsr (vm: KPtr) (v: KPtr) (msr: int) : int =
    let la = vmLapic vm (hvRdI v VC_ID)
    let mutable value = 0L
    let mutable ok = 1
    if msr = 0x1B then value <- kRd64 la LA_BASE
    elif msr = 0x10 then value <- hvTsc ()
    elif msr = 0x6E0 then value <- kRd64 la LA_TSCDL
    elif msr >= 0x800 && msr <= 0x8FF then
        let r = hvX2apicRead vm la (msr - 0x800)
        if r = -1L then ok <- 0 else value <- r
    elif msr = hvMsrEfer then value <- hvEfer v
    elif msr = MSR_KVM_SYSTIME then value <- kRd64 v VX_KVMCLK
    elif msr = MSR_KVM_WALL then value <- 0L
    elif hvMsrHarmless msr = 1 then
        let slot = vmMsrSlot vm msr 0
        value <- if hvNull slot then 0L else kRd64 slot 0
    else ok <- 0
    if ok = 1 then
        hvSetGpr v GR_RAX (value &&& hvM32)
        hvSetGpr v GR_RDX ((value >>> 32) &&& hvM32)
    else vmLogMsr vm msr 0
    ok

let hvWrmsr (vm: KPtr) (v: KPtr) (msr: int) : int =
    let la = vmLapic vm (hvRdI v VC_ID)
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
        kWr64 v VX_KVMCLK value
        hvKvmclockUpdate vm v
    elif msr = MSR_KVM_WALL then hvKvmWallClock vm value
    elif hvMsrHarmless msr = 1 then
        let slot = vmMsrSlot vm msr 1
        if not (hvNull slot) then kWr64 slot 0 value
    else ok <- 0
    if ok = 0 then vmLogMsr vm msr 1
    ok

// ============================================================================
// Port I/O
// ============================================================================

let vmLogIo (vm: KPtr) (port: int) (isIn: int) =
    let n = hvRdI vm VM_IOLOG
    // Super I/O config ports are probed by the 8250 driver; absent is normal
    let quiet = if port = 0x2E || port = 0x2F || port = 0x4E || port = 0x4F then 1 else 0
    if n < 32 && quiet = 0 then
        hvWrI vm VM_IOLOG (n + 1)
        putS (if isIn = 1 then "[HV] io in " else "[HV] io out ")
        putx port
        nl ()

let hvIoRead (vm: KPtr) (port: int) (size: int) : int64 =
    if port >= 0x3F8 && port <= 0x3FF then int64 (vUartRead vm (port - 0x3F8))
    elif (port >= 0x40 && port <= 0x43) || port = 0x61 then int64 (vPitRead vm port)
    elif port = 0x21 then int64 (hvRdI vm VM_PICMASK &&& 0xFF)
    elif port = 0xA1 then int64 ((hvRdI vm VM_PICMASK >>> 8) &&& 0xFF)
    elif port = 0x20 || port = 0xA0 then 0L
    elif port = 0x71 then int64 (vCmosRead vm)
    elif port = 0x70 then kRd64 vm VM_CMOSIDX
    elif port = 0x60 || port = 0x64 then 0xFFL
    elif port >= 0x2F8 && port <= 0x2FF then 0xFFL          // no COM2-4
    elif port >= 0x3E8 && port <= 0x3EF then 0xFFL
    elif port >= 0x2E8 && port <= 0x2EF then 0xFFL
    elif port = 0xCF8 || port = 0xCFC || port = 0xCFE || port = 0xCFA then hvSizeMask size
    elif port = 0x80 || port = 0xED then 0xFFL
    else
        vmLogIo vm port 1
        hvSizeMask size

let hvIoWrite (vm: KPtr) (port: int) (size: int) (x: int) =
    if port >= 0x3F8 && port <= 0x3FF then vUartWrite vm (port - 0x3F8) x
    elif (port >= 0x40 && port <= 0x43) || port = 0x61 then vPitWrite vm port x
    elif port = 0x21 then hvWrI vm VM_PICMASK ((hvRdI vm VM_PICMASK &&& 0xFF00) ||| (x &&& 0xFF))
    elif port = 0xA1 then hvWrI vm VM_PICMASK ((hvRdI vm VM_PICMASK &&& 0xFF) ||| ((x &&& 0xFF) <<< 8))
    elif port = 0x20 || port = 0xA0 then ()
    elif port = 0x70 then hvWrI vm VM_CMOSIDX (x &&& 0xFF)
    elif port = 0x71 then ()
    elif port = 0x64 then
        if x &&& 0xFF = 0xFE then
            putS "[HV] guest reset (i8042)\n"
            hvWrI vm VM_STATE 2
    elif port = 0xCF9 then
        if x &&& 4 <> 0 then
            putS "[HV] guest reset (0xCF9)\n"
            hvWrI vm VM_STATE 2
    elif port = 0x92 then
        if x &&& 1 <> 0 then hvWrI vm VM_STATE 2
    elif port = 0x80 || port = 0xED || port = 0x60 then ()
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
let hvVcpuSend (vs: KPtr) (v: KPtr) (x: int) =
    let r = hvRdI vs VM_RING
    while ringTryWriteWake r x = 0 do
        hvVcpuPut v
        yield_ ()
        let _ = hvVcpuLoad v
        ()

// Inbound message for a vCPU proc (anything but a reply)
let hvVcpuOnMsg (vs: KPtr) (v: KPtr) (x: int) =
    let k = x &&& 0xF0000
    if x >= 0x100000 then ()
    elif k = HVM_IRQ then vLapicAccept (vmLapic vs (hvRdI v VC_ID)) (x &&& 0xFF) ((x >>> 8) &&& 1)
    elif k = HVM_INIT then
        if hvRdI v VC_ID <> 0 && hvRdI v VX_RUNSTATE = 0 then
            hvWrI v VX_RUNSTATE 1
            hvWrI v VX_SIPI 0
            hvWrI v VX_HALTED 0
    elif k = HVM_SIPI then
        if hvRdI v VX_RUNSTATE = 1 then hvWrI v VX_SIPI ((x &&& 0xFF) + 1)
    elif k = HVM_PARK then hvWrI vs VM_STOPPING 1
    elif k = HVM_EXIT then hvWrI vs VM_STOPPING 2
    elif k = HVM_START then
        hvWrI vs VM_STOPPING (0x100 ||| (x &&& 0xFF))
        vUartReset vs
    elif k = HVM_UART then hvWrI vs (VM_UART + 64) (if x &&& 1 = 1 then 0 else -1)
    else ()

let hvVcpuRequest (vs: KPtr) (v: KPtr) (kind: int) (addr: int64) (size: int) (isW: int) (value: int64) : int64 =
    let m = msgAlloc 64
    if m = 0 then hvSizeMask size
    else
        let ring = hvRdI v VX_RING
        msgWriteI64 m 0 kind
        hvMsgWrL m 8 addr
        msgWriteI64 m 16 size
        hvMsgWrL m 24 value
        msgWriteI64 m 32 isW
        msgWriteI64 m 40 ring
        hvMsgWrL m 48 (hvRip v)
        hvMsgWrL m 56 (hvSizeMask size)
        hvVcpuSend vs v m
        if isW = 1 then 0L
        else
            hvVcpuPut v
            let t0 = hvTsc ()
            let mutable got = 0
            while got = 0 do
                let x = sync (Recv ring) 0
                if x = m then got <- 1 else hvVcpuOnMsg vs v x
            let hz = vmHz vs
            if hvTsc () - t0 > hz then
                putS "[HV] vcpu "
                putd (hvRdI v VC_ID)
                putS " waited "
                putd (int ((hvTsc () - t0) / (hz / 1000L)))
                putS " ms for the VMM: kind "
                putd kind
                putS " addr "
                hvPutxL addr
                nl ()
            let _ = hvVcpuLoad v
            let r = hvMsgRdL m 56
            msgRelease m
            r

// COM1 register shadow in the vCPU's private block: every write still goes
// to the VMM (posted). With one vCPU only RBR reads need the VMM's answer:
// LSR (the console's per-character poll), IIR, IER, LCR, MCR, MSR, SCR and
// the divisor come from the shadow (a THRE IIR read is posted as an ack).
// With several vCPUs a shadow would go stale when another vCPU writes, so
// only LSR is local there (THRE/TEMT always set; DR comes from the VMM's
// HVM_UART broadcasts, which reach every vCPU). -1 = not local.
let hvUartLocalRead (vs: KPtr) (off: int) : int =
    let u = kAdd vs VM_UART
    let dlab = (hvRdI u 8 >>> 7) &&& 1
    let dr = if kRd64 u 64 >= 0L then 1 else 0
    if hvRdI vs VM_NVCPU > 1 then
        if off = 5 then (if dr = 1 then 0x61 else 0x60) else -1
    elif off = 0 then (if dlab = 1 then hvRdI u 32 else -1)
    elif off = 1 then (if dlab = 1 then hvRdI u 40 else hvRdI u 0)
    elif off = 2 then
        // IIR from the shadow (same rules as vUartIir)
        let ier = hvRdI u 0
        let fifo = if hvRdI u 48 &&& 1 <> 0 then 0xC0 else 0
        if ier &&& 1 <> 0 && dr = 1 then 0x04 ||| fifo
        elif ier &&& 2 <> 0 && hvRdI u 56 = 1 then 0x02 ||| fifo
        else 0x01 ||| fifo
    elif off = 3 then hvRdI u 8
    elif off = 4 then hvRdI u 16
    elif off = 5 then (if dr = 1 then 0x61 else 0x60)
    elif off = 6 then
        let mcr = hvRdI u 16
        if mcr &&& 0x10 <> 0 then
            ((mcr &&& 1) <<< 5) ||| ((mcr &&& 2) <<< 3) ||| ((mcr &&& 4) <<< 4) ||| ((mcr &&& 8) <<< 4)
        else 0xB0
    else hvRdI u 24

let hvUartLocalWrite (vs: KPtr) (off: int) (value: int) =
    let u = kAdd vs VM_UART
    let x = value &&& 0xFF
    let dlab = (hvRdI u 8 >>> 7) &&& 1
    if off = 0 then (if dlab = 1 then hvWrI u 32 x else hvWrI u 56 1)
    elif off = 1 then
        if dlab = 1 then hvWrI u 40 x
        else
            if x &&& 2 <> 0 && hvRdI u 0 &&& 2 = 0 then hvWrI u 56 1
            hvWrI u 0 (x &&& 0x0F)
    elif off = 2 then hvWrI u 48 x
    elif off = 3 then hvWrI u 8 x
    elif off = 4 then hvWrI u 16 (x &&& 0x1F)
    elif off = 7 then hvWrI u 24 x

// Ports whose reads are constants (no device behind them): answered by the
// vCPU itself. Linux's i8042 reset path polls 0x64 up to 64K times.
// -1 = not constant (a 4-byte all-ones read is 0xFFFFFFFF, not -1).
let hvIoLocalConst (port: int) (size: int) : int64 =
    if port = 0x60 || port = 0x64 || port = 0x80 || port = 0xED then 0xFFL
    elif (port >= 0x2F8 && port <= 0x2FF) || (port >= 0x3E8 && port <= 0x3EF) || (port >= 0x2E8 && port <= 0x2EF) then 0xFFL
    elif port = 0x20 || port = 0xA0 then 0L
    elif port = 0xCF8 || port = 0xCFC || port = 0xCFE || port = 0xCFA then hvSizeMask size
    else -1L

let hvHandleIo (vm: KPtr) (v: KPtr) =
    let port = int (kRd64 v VC_Q1)
    let q = int (kRd64 v VC_Q2)
    let size = q &&& 0xFF
    let isIn = (q >>> 8) &&& 1
    let str = (q >>> 9) &&& 1
    if str = 1 then
        vmLogIo vm port isIn
        hvSkip v
    else
        let uoff = port - 0x3F8
        let isUart = if uoff >= 0 && uoff < 8 && size = 1 then 1 else 0
        let local =
            if isUart = 1 && isIn = 1 then int64 (hvUartLocalRead vm uoff)
            elif isIn = 1 then hvIoLocalConst port size
            else -1L
        if isUart = 1 && isIn = 0 then hvUartLocalWrite vm uoff (int (hvGpr v GR_RAX &&& 0xFFL))
        // a THRE IIR read acknowledges the interrupt: clear it here and post it
        if isUart = 1 && isIn = 1 && uoff = 2 && local &&& 0x0FL = 0x02L then
            hvWrI vm (VM_UART + 56) 0
            let _ = hvVcpuRequest vm v HVR_UARTACK 0L 1 1 0L
            ()
        if isIn = 1 then
            let r = if local >= 0L then local else hvVcpuRequest vm v HVR_PIO (int64 port) size 0 0L
            let m = hvSizeMask size
            let old = hvGpr v GR_RAX
            let nv = if size = 4 then r &&& hvM32 else (old &&& ~~~m) ||| (r &&& m)
            hvSetGpr v GR_RAX nv
        else
            let _ = hvVcpuRequest vm v HVR_PIO (int64 port) size 1 (hvGpr v GR_RAX &&& hvSizeMask size)
            ()
        hvSkip v

// ============================================================================
// MMIO (nested page faults on unmapped GPAs)
// ============================================================================

let VIRTIO_MMIO_GPA = VIRTIO_MMIO_BASE
let VIRTIO_SLOTS = VIRTIO_NSLOTS
let VIRTIO_MMIO_END = VIRTIO_MMIO_GPA + int64 (VIRTIO_SLOTS * 0x1000)

let vmLogMmio (vm: KPtr) (gpa: int64) (isWrite: int) (value: int64) (rip: int64) =
    let n = hvRdI vm VM_MMIOLOG
    if n < 64 then
        hvWrI vm VM_MMIOLOG (n + 1)
        putS (if isWrite = 1 then "[HV] mmio W " else "[HV] mmio R ")
        hvPutxL gpa
        putS " = "
        hvPutxL value
        putS " rip="
        hvPutxL rip
        nl ()

// x2APIC is enabled from reset, so xAPIC MMIO reads as all ones (as on
// hardware once EXTD is set); IOAPIC and virtio-mmio are real devices.
let hvMmioIsDev (gpa: int64) =
    if (gpa &&& ~~~0xFFFL) = IOAPIC_GPA then 1
    elif gpa >= VIRTIO_MMIO_GPA && gpa < VIRTIO_MMIO_END then 1
    else 0

// VMM proc: device MMIO
let hvMmioRead (vm: KPtr) (gpa: int64) (size: int) (rip: int64) : int64 =
    let page = gpa &&& ~~~0xFFFL
    if page = IOAPIC_GPA then vIoapicRead vm (int (gpa &&& 0xFFL))
    elif gpa >= VIRTIO_MMIO_GPA && gpa < VIRTIO_MMIO_END then
        vioMmioReadSized vm (int ((gpa - VIRTIO_MMIO_GPA) >>> 12)) (int (gpa &&& 0xFFFL)) size
    else
        vmLogMmio vm gpa 0 0L rip
        hvSizeMask size

let hvMmioWrite (vm: KPtr) (gpa: int64) (size: int) (x: int64) (rip: int64) =
    let page = gpa &&& ~~~0xFFFL
    if page = IOAPIC_GPA then vIoapicWrite vm (int (gpa &&& 0xFFL)) x
    elif gpa >= VIRTIO_MMIO_GPA && gpa < VIRTIO_MMIO_END then
        vioMmioWrite vm (int ((gpa - VIRTIO_MMIO_GPA) >>> 12)) (int (gpa &&& 0xFFFL)) x
    else vmLogMmio vm gpa 1 x rip

// vCPU proc: decode the faulting instruction here (guest registers are
// ours), then send device accesses to the VMM proc. x2APIC is enabled from
// reset, so other unmapped MMIO (xAPIC page included) reads as all ones.
// Returns 1 if emulated, 0 if the instruction could not be decoded.
let hvHandleNpf (vm: KPtr) (v: KPtr) : int =
    let gpa = kRd64 v VC_Q1
    let d = hvDecodeMmio vm v
    if d < 0 then
        putS "[HV] MMIO decode failed gpa="
        hvPutxL gpa
        putS " rip="
        hvPutxL (hvRip v)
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
                if dev = 1 then hvVcpuRequest vm v HVR_MMIO gpa sz 0 0L
                else
                    vmLogMmio vm gpa 0 0L (hvRip v)
                    hvSizeMask sz
            hvMmioReadComplete v d r
        hvSetRip v (hvRip v + int64 len)
        1

// ============================================================================
// Timers and input
// ============================================================================

// VMM proc: PIT and scripted console input
let vmTick (vm: KPtr) =
    let now = hvTsc ()
    let _ = vPitTick vm now
    // scripted console input: one byte whenever the guest listens
    let inp = kRdPtr vm VM_INPUT
    if not (hvNull inp) then
        let pos = hvRdI vm VM_INPUTPOS
        if pos < hvRdI vm VM_INPUTLEN && now >= kRd64 vm VM_INPUTNEXT then
            if hvRdI vm VM_UART &&& 1 <> 0 && hvRdI vm VM_FLAGS &&& 2 <> 0 then
                let ch = kRd8 inp pos
                if vUartRx vm ch = 1 then
                    // one command line per prompt
                    if ch = 10 || ch = 13 then hvWrI vm VM_FLAGS (hvRdI vm VM_FLAGS &&& ~~~2)
                    hvWrI vm VM_INPUTPOS (pos + 1)
                    kWr64 vm VM_INPUTNEXT (now + vmHz vm / 1000L)

// VMM proc: earliest PIT / input deadline (0 = none)
let vmNextDeadline (vm: KPtr) : int64 =
    let mutable best = 0L
    let p = kRd64 (vPitCh vm 0) 48
    if p <> 0L then best <- p
    if not (hvNull (kRdPtr vm VM_INPUT)) && hvRdI vm VM_INPUTPOS < hvRdI vm VM_INPUTLEN then
        let t = kRd64 vm VM_INPUTNEXT
        let t2 = if t = 0L then hvTsc () + vmHz vm / 100L else t
        if best = 0L || t2 < best then best <- t2
    best

// vCPU proc: deliver the highest pending LAPIC vector, or ask for a window
let vmInjectPending (vm: KPtr) (v: KPtr) =
    let la = vmLapic vm (hvRdI v VC_ID)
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
let vmLoadTestGuest (vm: KPtr) =
    let dst = vmHost vm HV_TEST_GPA
    let mutable i = hvStubOff_hv_tguest
    while i < hvStubOff_hv_end do
        kWr8 dst (i - hvStubOff_hv_tguest) hvStubBytes.[i]
        i <- i + 1
    vmBuildBootTables vm

let vmEntryRegs (v: KPtr) (mode: int) =
    if mode = 1 then hvSetupLongMode v (int64 HV_TEST_GPA) 0x80000L (int64 HV_PML4_GPA) (int64 HV_GDT_GPA)
    else
        hvSetupLongMode v (int64 (HV_KERNEL_GPA + 0x200)) 0x8F000L (int64 HV_PML4_GPA) (int64 HV_GDT_GPA)
        hvSetGpr v GR_RSI (int64 HV_BOOTP_GPA)

let vmPutStrAt (h: KPtr) (s: string) : int = vmPutStrAtRaw h s

let vmE820 (bp: KPtr) (idx: int) (bse: int64) (size: int64) (typ: int) =
    let e = kAdd bp (0x2D0 + idx * 20)
    kWr64 e 0 bse
    kWr64 e 8 size
    kWr32 e 16 typ

// Linux x86 64-bit boot protocol. Returns 1 on success.
let vmLoadLinux (vm: KPtr) : int =
    let desc = kAdd vm 0x3800
    let kf = hvFwcfgFile "opt/fsc/hv/kernel"
    if kf = 0L then
        putS "[HV] no opt/fsc/hv/kernel\n"
        0
    else
    let ksel = hvFwcfgSel kf
    let ksize = hvFwcfgSize kf
    let bp = vmHost vm HV_BOOTP_GPA
    hvZero bp 4096
    // setup sectors first (into the zero page area, then fixed up)
    let hdr = vmHost vm 0x30000
    let _ = hvFwcfgRead desc ksel 0 0x1000 hdr
    let setupSects0 = kRd8 hdr 0x1F1
    let setupSects = if setupSects0 = 0 then 4 else setupSects0
    let setupBytes = (setupSects + 1) * 512
    let magic = kRd32 hdr 0x202
    let ver = kRd16 hdr 0x206
    let xlf = kRd16 hdr 0x236
    if magic <> 0x53726448 || ver < 0x20C || xlf &&& 1 = 0 then
        putS "[HV] not a 64-bit bzImage (protocol "
        putx ver
        putS ")\n"
        0
    else
    let hdrEnd = 0x202 + kRd8 hdr 0x201
    let mutable i = 0x1F1
    while i < hdrEnd do
        kWr8 bp i (kRd8 hdr i)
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
    putx (kRd32 hdr 0x260)
    nl ()
    let ram = vmRamSize vm
    // initrd near the top of RAM (below initrd_addr_max, unsigned 32-bit)
    let inf = hvFwcfgFile "opt/fsc/hv/initrd"
    if inf <> 0L then
        let isize = hvFwcfgSize inf
        let maxA = hvU32 (kRd32 hdr 0x22C)
        let top = if ram - 1L < maxA then ram else maxA + 1L
        let at = int ((top - int64 isize - 4096L) &&& ~~~0xFFFL)
        let ok2 = hvFwcfgRead desc (hvFwcfgSel inf) 0 isize (vmHost vm at)
        if ok2 = 1 then
            kWr32 bp 0x218 at
            kWr32 bp 0x21C isize
            putS "[HV] initrd "
            putd isize
            putS " bytes at "
            putx at
            nl ()
    // command line
    let cl = vmHost vm HV_CMDLINE_GPA
    hvZero cl 4096
    let mutable n = vmPutStrAt cl "console=ttyS0,115200 earlyprintk=serial,ttyS0,115200 nokaslr acpi=off pci=off no_timer_check tsc=reliable rdinit=/init panic=-1 i8042.noaux i8042.nokbd"
    n <- n + vioCmdline vm (kAdd cl n)
    // hvboot=N: which boot this is (1 = first; a guest reboot reloads with N+1)
    n <- n + vmPutStrAt (kAdd cl n) " hvboot="
    let bt = hvRdI vm VM_BOOTS
    if bt >= 10 then
        kWr8 cl n (48 + (bt / 10) % 10)
        n <- n + 1
    kWr8 cl n (48 + bt % 10)
    n <- n + 1
    let cf = hvFwcfgFile "opt/fsc/hv/cmdline"
    if cf <> 0L then
        let clen = hvFwcfgSize cf
        if clen > 0 && clen < 3000 then
            kWr8 cl n 32
            let _ = hvFwcfgRead desc (hvFwcfgSel cf) 0 clen (kAdd cl (n + 1))
            n <- n + 1 + clen
            // drop a trailing newline / NULs
            while n > 0 && (kRd8 cl (n - 1) = 10 || kRd8 cl (n - 1) = 0) do
                n <- n - 1
            kWr8 cl n 0
    kWr32 bp 0x228 HV_CMDLINE_GPA
    kWr8 bp 0x210 0xFF
    kWr8 bp 0x211 (kRd8 bp 0x211 ||| 0x80)
    kWr16 bp 0x224 0xFE00
    // e820
    vmE820 bp 0 0L 0x9FC00L 1
    vmE820 bp 1 0x9FC00L 0x400L 2
    vmE820 bp 2 0xF0000L 0x10000L 2
    vmE820 bp 3 0x100000L (ram - 0x100000L) 1
    kWr8 bp 0x1E8 4
    // console input script
    // (read once: the buffer lives as long as the VM; input continues across reboots)
    let ipf = hvFwcfgFile "opt/fsc/hv/input"
    if ipf <> 0L && hvNull (kRdPtr vm VM_INPUT) then
        let ilen = hvFwcfgSize ipf
        let pages = (ilen + 4095) / 4096 + 1
        let buf = pageAllocContiguousK pages
        if not (hvNull buf) then
            hvWrI vm 0x2B28 pages     // VM_INPUTPAGES
            let _ = hvFwcfgRead desc (hvFwcfgSel ipf) 0 ilen buf
            kWrPtr vm VM_INPUT buf
            hvWrI vm VM_INPUTLEN ilen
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
let vmAddExtra (vm: KPtr) (r: int) =
    let k = hvRdI vm VM_NXTRA
    if k < 16 then
        hvWrI vm (VM_XTRA + k * 8) r
        hvWrI vm VM_NXTRA (k + 1)
let vmUp (vm: KPtr) (k: int) : int = hvRdI vm (VM_UPR + k * 8)
let vmAddUp (vm: KPtr) (r: int) =
    let k = hvRdI vm VM_NUP
    hvWrI vm (VM_UPR + k * 8) r
    hvWrI vm VM_NUP (k + 1)

// VMM -> vCPU i. Never dropped: waits while the ring is full.
let vmDown (vm: KPtr) (i: int) (x: int) =
    let r = hvRdI vm (VM_VCPUS + i * 8)
    if r <> 0 then
        while ringTryWriteWake r x = 0 do yield_ ()

let vmDownAll (vm: KPtr) (x: int) =
    let n = hvRdI vm VM_NVCPU
    let mutable i = 0
    while i < n do
        vmDown vm i x
        i <- i + 1

// fw_cfg decimal number (0 if absent)
let hvFwcfgNum (name: string) : int =
    let f = hvFwcfgFile name
    let mutable r = 0
    if f <> 0L then
        fwcfgSel (hvFwcfgSel f)
        let len = hvFwcfgSize f
        let mutable k = 0
        let mutable go = 1
        while go = 1 && k < len && k < 8 do
            let c = fwcfgByte ()
            if c >= 48 && c <= 57 then r <- r * 10 + (c - 48) else go <- 0
            k <- k + 1
    r

// second number of "AxB" (0 if absent)
let hvFwcfgNum2 (name: string) : int =
    let f = hvFwcfgFile name
    let mutable r = 0
    if f <> 0L then
        fwcfgSel (hvFwcfgSel f)
        let len = hvFwcfgSize f
        let mutable k = 0
        let mutable phase = 0
        while phase < 2 && k < len && k < 16 do
            let c = fwcfgByte ()
            if phase = 0 && c = 120 then phase <- 1
            elif phase = 1 && c >= 48 && c <= 57 then r <- r * 10 + (c - 48)
            elif phase = 1 then phase <- 2
            k <- k + 1
    r

let VM_DISKPI = 0x2BB0          // guest disk: bdev partition index + 1 (0 = RAM disk)

// fw_cfg opt/fsc/hv/disk = GPT name of a FSCVM-* partition: the guest's disk
let vmDiskLookup (vm: KPtr) =
    let f = hvFwcfgFile "opt/fsc/hv/disk"
    if f <> 0L then
        let n = hvFwcfgSize f
        let tmp = pageAllocK ()
        if not (hvNull tmp) && n > 0 && n < 64 then
            fwcfgSel (hvFwcfgSel f)
            let mutable k = 0
            let mutable len = 0
            while k < n do
                let c = fwcfgByte ()
                // stop at NUL / newline (a file with a trailing newline)
                if len = k && c > 32 then
                    kWr8 tmp k c
                    len <- len + 1
                k <- k + 1
            let pi = hvDiskFind tmp len 10000
            if pi < 0 then
                putS "[HV] guest disk: no FSCVM partition named "
                let mutable i = 0
                while i < len do
                    putc (kRd8 tmp i)
                    i <- i + 1
                putS "; using the RAM disk\n"
            else hvWrI vm VM_DISKPI (pi + 1)
        if not (hvNull tmp) then hvPageFree tmp

// virtio backends: each its own proc, reached only through rings
let HV_BLK_SECTORS = 16384     // 8 MiB RAM disk
let vmAddDevices (vm: KPtr) =
    let id = hvRdI vm VM_ID
    let conRing = ringCreate HV_RING_CAP
    let conUp = ringCreate HV_RING_CAP
    let conPid = spawnWith 262144 0 0 (fun () -> hvConProc conRing conUp 0 id)
    vioAdd vm 0 3 5 2 0L conRing conUp
    vmAddUp vm conUp
    let blkRing = ringCreate HV_RING_CAP
    let blkUp = ringCreate HV_RING_CAP
    let dpi = hvRdI vm VM_DISKPI - 1
    let blkPid =
        if dpi >= 0 then spawnWith 262144 0 0 (fun () -> hvBlkDevProc blkRing blkUp 1 dpi)
        else spawnWith 262144 0 0 (fun () -> hvBlkProc blkRing blkUp 1 HV_BLK_SECTORS)
    // VIRTIO_BLK_F_FLUSH (9), VIRTIO_BLK_F_BLK_SIZE (6) on a disk;
    // config: capacity in 512-byte sectors (+0), blk_size (+20)
    let bs = if dpi >= 0 then hvDiskBs dpi else 512
    vioAdd vm 1 2 6 1 ((1L <<< 9) ||| (if dpi >= 0 then 1L <<< 6 else 0L)) blkRing blkUp
    vmAddUp vm blkUp
    kWr64 (vioSlot vm 1) VIO_CFG (if dpi >= 0 then hvDiskSectors dpi else int64 HV_BLK_SECTORS)
    kWr32 (vioSlot vm 1) (VIO_CFG + 20) bs
    let netRing = ringCreate HV_RING_CAP
    let netUp = ringCreate HV_RING_CAP
    let netPid = spawnWith 262144 0 0 (fun () -> hvNetProc netRing netUp 2)
    // VIRTIO_NET_F_MAC (5); config: guest MAC 52:54:00:12:34:56
    vioAdd vm 2 1 7 2 (1L <<< 5) netRing netUp
    vmAddUp vm netUp
    let nc = kAdd (vioSlot vm 2) VIO_CFG
    kWr8 nc 0 0x52
    kWr8 nc 1 0x54
    kWr8 nc 2 0
    kWr8 nc 3 0x12
    kWr8 nc 4 0x34
    kWr8 nc 5 0x56
    putS "[HV] virtio backends: net pid="
    putd netPid
    putS " console pid="
    putd conPid
    putS " blk pid="
    putd blkPid
    nl ()

let vmNumBackends (vm: KPtr) : int =
    let mutable c = 0
    let mutable i = 0
    while i < VIRTIO_SLOTS do
        if hvRdI (vioSlot vm i) VIO_DEVID <> 0 then c <- c + 1
        i <- i + 1
    c

// Guest reboot: platform devices back to power-on state (guest RAM is not
// cleared; the loader rewrites what it needs)
let vmResetPlatform (vm: KPtr) =
    vIoapicReset vm
    vPitReset vm
    vUartReset vm
    hvWrI vm VM_PICMASK 0xFFFF
    hvWrI vm VM_LINELEN 0
    hvWrI vm VM_FLAGS (hvRdI vm VM_FLAGS &&& ~~~2)
    let mutable i = 0
    while i < VIRTIO_SLOTS do
        let s = vioSlot vm i
        if hvRdI s VIO_DEVID <> 0 then vioReset s
        i <- i + 1
    hvWrI vm VM_STATE 0

let vmLoad (vm: KPtr) (mode: int) : int =
    if mode = 1 then
        vmLoadTestGuest vm
        1
    else vmLoadLinux vm

// ============================================================================
// vCPU proc
// ============================================================================

let vmDump (vm: KPtr) (v: KPtr) (why: string) =
    putS "[HV] stop: "
    putS why
    putS " vcpu="
    putd (hvRdI v VC_ID)
    putS " exit="
    putd (hvRdI v VC_EXIT)
    putS " raw="
    hvPutxL (kRd64 v VC_RAW)
    putS " q1="
    hvPutxL (kRd64 v VC_Q1)
    putS " q2="
    hvPutxL (kRd64 v VC_Q2)
    putS " rip="
    hvPutxL (hvRip v)
    putS " cr0="
    hvPutxL (hvCr0 v)
    putS " cr3="
    hvPutxL (hvCr3 v)
    putS " efer="
    hvPutxL (hvEfer v)
    putS " exits="
    putd (hvRdI v VC_EXITS)
    nl ()

// Handle one exit. Returns 0 to continue, 1 to stop the VM.
let vmHandleExit (vm: KPtr) (v: KPtr) (code: int) : int =
    if code = HX_IO then
        hvHandleIo vm v
        0
    elif code = HX_HLT then
        hvSkip v
        hvWrI v VX_HALTED 1
        0
    elif code = HX_PAUSE then
        // a spinning vCPU gives up the CPU (the peer it waits for may need it)
        hvWrI v VX_YIELDTSC 1
        0
    elif code = HX_INTR || code = HX_PREEMPT || code = HX_NMI then 0
    elif code = HX_IRQWIN then
        hvIrqWindow v 0
        0
    elif code = HX_RDMSR then
        if hvRdmsr vm v (int (kRd64 v VC_Q1)) = 1 then hvSkip v else hvInjectGp v
        0
    elif code = HX_WRMSR then
        if hvWrmsr vm v (int (kRd64 v VC_Q1)) = 1 then hvSkip v else hvInjectGp v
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
        let sup = kRd64 v VC_HXCR0
        if hvGpr v GR_RCX &&& hvM32 <> 0L || x &&& 1L = 0L || x &&& ~~~sup <> 0L || (x &&& 4L <> 0L && x &&& 2L = 0L) then hvInjectGp v
        else
            hvSetXcr0 v x
            hvSkip v
        0
    elif code = HX_VMCALL then
        hvSetGpr v GR_RAX (-1000L)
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
let vmResetVcpu (vs: KPtr) (v: KPtr) (i: int) =
    hvVcpuResetState v
    hvWrI v VX_HALTED 0
    kWr64 v VX_KVMCLK 0L
    hvWrI v VX_SIPI 0
    hvWrI v VX_YIELDTSC 0
    hvWrI v VX_POWER (-1)
    hvWrI v VX_RUNSTATE (if i = 0 then 0 else 1)
    vLapicReset (vmLapic vs i) i (if i = 0 then 1 else 0)

// Off = waiting for SIPI, stopped, or halted with interrupts disabled.
// Reported to the VMM on every change (it powers the guest off when all are).
let vcPower (vs: KPtr) (v: KPtr) (i: int) =
    let rs = hvRdI v VX_RUNSTATE
    let off =
        if rs <> 0 then 1
        elif hvRdI v VX_HALTED = 1 && hvIf v = 0 then 1
        else 0
    if off <> hvRdI v VX_POWER then
        hvWrI v VX_POWER off
        hvVcpuSend vs v (HVM_POWER ||| (off <<< 8) ||| (i <<< 12))

// Pending SIPI and halt wake-up (loaded)
let vcPoll (vs: KPtr) (v: KPtr) (la: KPtr) =
    let sipi = hvRdI v VX_SIPI
    if sipi <> 0 then
        hvVcpuResetState v
        hvSetupRealMode v ((sipi - 1) <<< 8) 0
        hvWrI v VX_SIPI 0
        hvWrI v VX_RUNSTATE 0
        hvWrI v VX_HALTED 0
    if hvRdI v VX_RUNSTATE = 0 && hvRdI v VX_HALTED = 1 then
        if vLapicPending la >= 0 && hvIf v = 1 then hvWrI v VX_HALTED 0

// Enter the guest once, up to the LAPIC deadline or the end of the quantum
let vcEnter (vs: KPtr) (v: KPtr) (la: KPtr) (sliceEnd: int64) =
    vmInjectPending vs v
    let now = hvTsc ()
    let dl = kRd64 la LA_DEADLINE
    let lim = if dl <> 0L && dl < sliceEnd then dl else sliceEnd
    let code = hvVcpuRun v (if lim <= now then now + 1000L else lim)
    let stop =
        if code = HX_FAIL then
            vmDump vs v "VM entry failed"
            1
        else vmHandleExit vs v code
    if stop = 1 then
        hvWrI v VX_RUNSTATE 2
        hvVcpuSend vs v (HVM_CRASH ||| (hvRdI v VC_ID <<< 12))

// Wait time (TSC ticks, at most 100 ms) until a deadline; 0 = due
let hvWaitTicks (hz: int64) (dl: int64) (now: int64) : int64 =
    if dl = 0L then hz / 10L elif dl <= now then 0L elif dl - now > hz / 10L then hz / 10L else dl - now

// Sleep until a message or this vCPU's LAPIC deadline (unloaded meanwhile)
let vcSleep (vs: KPtr) (v: KPtr) (la: KPtr) =
    hvVcpuPut v
    let t = hvWaitTicks (vmHz vs) (kRd64 la LA_DEADLINE) (hvTsc ())
    if t > 0L then
        let r = sync (Recv (hvRdI v VX_RING)) (int t)
        if r <> NOT_READY then hvVcpuOnMsg vs v r
    let _ = hvVcpuLoad v
    ()

// Run until the VMM parks this vCPU (or tells it to exit)
let vcLoop (vs: KPtr) (v: KPtr) =
    let i = hvRdI v VC_ID
    let hz = vmHz vs
    let quantum = hz / 500L                    // 2 ms on the host CPU, then yield
    let la = vmLapic vs i
    let down = hvRdI v VX_RING
    let mutable lastYield = hvTsc ()
    // scheduling health: the longest gap between two passes of this loop
    let mutable prevTop = hvTsc ()
    let mutable maxGap = 0L
    let _ = hvVcpuLoad v
    while hvRdI vs VM_STOPPING = 0 do
        let top = hvTsc ()
        if top - prevTop > maxGap then maxGap <- top - prevTop
        if top - prevTop > hz then
            putS "[HV] vcpu "
            putd i
            putS " was not run for "
            putd (int ((top - prevTop) / (hz / 1000L)))
            putS " ms\n"
        prevTop <- top
        let mutable x = ringTryRead down
        while x <> -1 do
            hvVcpuOnMsg vs v x
            x <- ringTryRead down
        vcPoll vs v la
        let _ = vLapicTimerTick la (hvTsc ())
        vcPoll vs v la
        vcPower vs v i
        if hvRdI vs VM_STOPPING = 0 then
            if hvRdI v VX_RUNSTATE = 0 && hvRdI v VX_HALTED = 0 then
                vcEnter vs v la (lastYield + quantum)
                if hvRdI v VX_YIELDTSC = 1 || hvTsc () - lastYield > quantum then
                    hvWrI v VX_YIELDTSC 0
                    hvVcpuPut v
                    yield_ ()
                    let _ = hvVcpuLoad v
                    lastYield <- hvTsc ()
            else
                vcSleep vs v la
                lastYield <- hvTsc ()
    hvVcpuPut v
    if maxGap > hz / 10L then
        putS "[HV] vcpu "
        putd i
        putS " longest gap between runs="
        putd (int (maxGap / (hz / 1000L)))
        putS " ms\n"

// pm: parameters (msgAlloc, released here): +0 index, +8 vendor, +16 RAM
// host physical address, +24 RAM size, +32 NPT root (physical), +40 vCPU
// count, +48 TSC Hz, +56 boot TSC, +64 up ring, +72 down ring, +80 VM id,
// +88 flags
let hvVcpuInitVs (vs: KPtr) (pm: int) =
    hvZero vs (VM_PAGES * 4096)
    hvWrI vs VM_ROLE 1
    hvWrI vs VM_VENDOR (msgReadI64 pm 8)
    kWr64 vs VM_RAMHPA (hvMsgRdL pm 16)
    kWr64 vs VM_RAMSIZE (hvMsgRdL pm 24)
    kWr64 vs VM_NPTROOT (hvMsgRdL pm 32)
    hvWrI vs VM_NVCPU (msgReadI64 pm 40)
    kWr64 vs VM_TSCHZ (hvMsgRdL pm 48)
    kWr64 vs VM_BOOTTSC (hvMsgRdL pm 56)
    hvWrI vs VM_RING (msgReadI64 pm 64)
    hvWrI vs VM_ID (msgReadI64 pm 80)
    hvWrI vs VM_FLAGS (msgReadI64 pm 88)

// Report the run's exits to the VMM (posted)
let hvVcpuStats (vs: KPtr) (v: KPtr) (i: int) =
    let m = msgAlloc 64
    if m <> 0 then
        msgWriteI64 m 0 HVR_STATS
        msgWriteI64 m 8 i
        msgWriteI64 m 16 0
        hvMsgWrL m 24 (kRd64 v VC_EXITS)
        msgWriteI64 m 32 1
        hvVcpuSend vs v m

let hvVcpuProc (pm: int) =
    let i = msgReadI64 pm 0
    let up = msgReadI64 pm 64
    let down = msgReadI64 pm 72
    let vs = pageAllocContiguousK VM_PAGES
    let mutable v = kptrNull
    if not (hvNull vs) then
        hvVcpuInitVs vs pm
        v <- hvVcpuAlloc (msgReadI64 pm 8) vs i (paddrOf (hvMsgRdL pm 32))
    msgRelease pm
    let mutable ok = 0
    if not (hvNull v) then
        hvWrI v VX_RING down
        kWrPtr v VX_VS vs
        hvWrI v VX_RUNSTATE 2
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
        let st = if not (hvNull vs) then hvRdI vs VM_STOPPING else 0
        if st = 2 then alive <- 0
        elif st >= 0x100 && ok = 1 then
            hvWrI vs VM_STOPPING 0
            let _ = hvVcpuLoad v
            vmResetVcpu vs v i
            if i = 0 then vmEntryRegs v (st &&& 0xFF)
            vcLoop vs v
            // report the run's exits, then park
            hvVcpuStats vs v i
            hvWrI v VC_EXITS 0
            hvWrI v VX_RUNSTATE 2
            if hvRdI vs VM_STOPPING = 1 then hvWrI vs VM_STOPPING 0
            hvVcpuSend vs v (HVM_PARKED ||| (i <<< 12))
        else
            let r = sync (Recv down) 0
            if r >= 0x100000 then msgRelease r
            elif r <> NOT_READY && not (hvNull vs) && not (hvNull v) then hvVcpuOnMsg vs v r
            elif r &&& 0xF0000 = HVM_EXIT then alive <- 0
    if not (hvNull v) then hvVcpuFree v
    if not (hvNull vs) then
        let mutable p = 0
        while p < VM_PAGES do
            hvPageFree (kAdd vs (p * 4096))
            p <- p + 1
    while ringTryWriteWake up (HVM_GONE ||| (i <<< 12)) = 0 do yield_ ()

// ============================================================================
// VMM proc
// ============================================================================

// VMM: serve one request from a vCPU proc
// Tell the vCPUs when the 16550's DR bit changes (they answer LSR locally).
// Sent before any reply / IRQ that follows on the same down ring.
let vmUartSync (vm: KPtr) =
    let u = kAdd vm VM_UART
    let dr = if kRd64 u 64 >= 0L then 1 else 0
    if dr <> hvRdI u 80 then
        hvWrI u 80 dr
        vmDownAll vm (HVM_UART ||| dr)

let vmServe (vm: KPtr) (m: int) =
    let kind = msgReadI64 m 0
    let addr = hvMsgRdL m 8
    let size = msgReadI64 m 16
    let value = hvMsgRdL m 24
    let isW = msgReadI64 m 32
    let rip = hvMsgRdL m 48
    let mutable r = hvSizeMask size
    if kind = HVR_PIO then
        if isW = 1 then hvIoWrite vm (int addr) size (int value) else r <- hvIoRead vm (int addr) size
    elif kind = HVR_MMIO then
        if isW = 1 then hvMmioWrite vm addr size value rip else r <- hvMmioRead vm addr size rip
    elif kind = HVR_UARTACK then
        hvWrI vm (VM_UART + 56) 0
        vUartUpdateIrq vm
    elif kind = HVR_STATS then kWr64 vm VM_EXITS (kRd64 vm VM_EXITS + value)
    vmUartSync vm
    if isW = 1 then msgRelease m
    else
        hvMsgWrL m 56 r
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

let vmOnUpCode (vm: KPtr) (x: int) =
    let k = x &&& 0xF0000
    if k = 0 then
        if x &&& 0xF000 = VIO_CODE_IRQ then
            if hvRdI vm VM_STATE = 0 then vioRaise vm (x &&& 0xFF)
        elif x &&& 0xF000 = VIO_CODE_GONE then hvWrI vm VM_GONECNT (hvRdI vm VM_GONECNT + 1)
        elif x &&& 0xF000 = VIO_CODE_CFG then
            if hvRdI vm VM_STATE = 0 then vioConfigChanged vm (x &&& 0xFF)
    elif k = HVM_EOI then vIoapicEoi vm (x &&& 0xFF)
    elif k = HVM_POWER then
        let b = vmBit x
        let old = hvRdI vm VM_POWEROFF
        hvWrI vm VM_POWEROFF (if (x >>> 8) &&& 1 = 1 then old ||| b else old &&& ~~~b)
    elif k = HVM_IPI then
        let tgt = (x >>> 12) &&& 15
        let mode = (x >>> 8) &&& 7
        let vec = x &&& 0xFF
        if tgt < hvRdI vm VM_NVCPU then
            if mode = 0 || mode = 1 then vmDown vm tgt (HVM_IRQ ||| vec)
            elif mode = 5 then vmDown vm tgt HVM_INIT
            elif mode = 6 then vmDown vm tgt (HVM_SIPI ||| vec)
    elif k = HVM_CRASH then
        if hvRdI vm VM_STATE = 0 then hvWrI vm VM_STATE 3
        hvWrI vm VM_POWEROFF (hvRdI vm VM_POWEROFF ||| vmBit x)
    elif k = HVM_PARKED then hvWrI vm VM_PARKED (hvRdI vm VM_PARKED ||| vmBit x)
    elif k = HVM_GONE then hvWrI vm VM_GONECNT (hvRdI vm VM_GONECNT + 1)

let vmOnUp (vm: KPtr) (x: int) =
    if x >= 0x100000 then
        let n = hvRdI vm VM_RDQ
        if msgReadI64 x 32 = 1 || n >= VM_RDQMAX then vmServe vm x
        else
            hvWrI vm (VM_RDQ + 8 + n * 8) x
            hvWrI vm VM_RDQ (n + 1)
    else vmOnUpCode vm x

// Drain every up ring; returns how many messages were handled
let vmDrainUp (vm: KPtr) : int =
    let n = hvRdI vm VM_NUP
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
    let q = hvRdI vm VM_RDQ
    let mutable j = 0
    while j < q do
        vmServe vm (hvRdI vm (VM_RDQ + 8 + j * 8))
        j <- j + 1
    hvWrI vm VM_RDQ 0
    c

// Sleep until any up ring has a message, or t TSC ticks. The event is built
// per call (it lives in this proc's GC heap).
let vmWaitUp (vm: KPtr) (t: int64) =
    let n = hvRdI vm VM_NUP
    let mutable e = Recv (vmUp vm 0)
    let mutable k = 1
    while k < n do
        e <- Choose (Recv (vmUp vm k), e)
        k <- k + 1
    let r = sync e (int t)
    if r <> NOT_READY then
        vmOnUp vm r
        let _ = vmDrainUp vm
        ()

// Wait (bounded) until cond vm holds, serving the up rings meanwhile
let vmWaitFor (vm: KPtr) (field: int) (want: int) (maxMs: int) : int =
    let hz = vmHz vm
    let deadline = hvTsc () + (hz / 1000L) * int64 maxMs
    while hvRdI vm field <> want && hvTsc () < deadline do
        let _ = vmDrainUp vm
        if hvRdI vm field <> want then vmWaitUp vm (hz / 100L)
    if hvRdI vm field = want then 1 else 0

// One guest run: START every vCPU, serve until the guest stops (power off,
// reset, crash), then PARK them all
let vmRun (vm: KPtr) (mode: int) =
    let n = hvRdI vm VM_NVCPU
    let all = (1 <<< n) - 1
    let hz = vmHz vm
    hvWrI vm VM_POWEROFF 0
    hvWrI vm VM_PARKED 0
    kWr64 vm VM_EXITS 0L
    vmDownAll vm (HVM_START ||| mode)
    let mutable parking = 0
    let mutable fin = 0
    while fin = 0 do
        let _ = vmDrainUp vm
        vmTick vm
        vmUartSync vm
        if hvRdI vm VM_STATE = 0 && hvRdI vm VM_POWEROFF = all then
            hvConsoleLineFlush vm
            putS "[HV] guest halted with interrupts off (power off)\n"
            hvWrI vm VM_STATE 1
        if hvRdI vm VM_STATE <> 0 && parking = 0 then
            parking <- 1
            vmDownAll vm HVM_PARK
        if parking = 1 && hvRdI vm VM_PARKED = all then fin <- 1
        else
            let t = hvWaitTicks hz (vmNextDeadline vm) (hvTsc ())
            if t > 0L then vmWaitUp vm t else yield_ ()
    // exit reports precede PARKED on each up ring, so they are in
    hvConsoleLineFlush vm

// Free the rings, guest RAM, input buffer, NPT and the VM block
let vmFreeAll (vm: KPtr) =
    let n = hvRdI vm VM_NVCPU
    let mutable i = 0
    while i < n do
        pageFree (hvRdI vm (VM_VCPUS + i * 8))
        i <- i + 1
    i <- 0
    while i < VIRTIO_SLOTS do
        let s = vioSlot vm i
        if hvRdI s VIO_DEVID <> 0 then pageFree (hvRdI s VIO_RING)
        i <- i + 1
    i <- 0
    while i < hvRdI vm VM_NUP do
        pageFree (vmUp vm i)
        i <- i + 1
    i <- 0
    while i < hvRdI vm VM_NXTRA do
        pageFree (hvRdI vm (VM_XTRA + i * 8))
        i <- i + 1
    let raw = kRdPtr vm VM_RAWHPA
    i <- 0
    while i < hvRdI vm VM_RAWPAGES do
        hvPageFree (kAdd raw (i * 4096))
        i <- i + 1
    let inp = kRdPtr vm VM_INPUT
    i <- 0
    while not (hvNull inp) && i < hvRdI vm VM_INPUTPAGES do
        hvPageFree (kAdd inp (i * 4096))
        i <- i + 1
    hvNptFree (vmNptRoot vm)
    i <- 0
    while i < VM_PAGES do
        hvPageFree (kAdd vm (i * 4096))
        i <- i + 1

// Leave nothing behind: vCPU and backend procs exit, then rings, guest RAM,
// NPT and the VM block go back to the page allocator
let vmTeardown (vm: KPtr) (nb: int) =
    let n = hvRdI vm VM_NVCPU
    hvWrI vm VM_GONECNT 0
    vmDownAll vm HVM_EXIT
    let mutable i = 0
    while i < VIRTIO_SLOTS do
        let s = vioSlot vm i
        if hvRdI s VIO_DEVID <> 0 then vioSend s VIO_CODE_EXIT
        i <- i + 1
    let ok = vmWaitFor vm VM_GONECNT (n + nb) 5000
    if ok = 0 then
        putS "[HV] teardown: procs not gone ("
        putd (hvRdI vm VM_GONECNT)
        putS " of "
        putd (n + nb)
        putS ")\n"
    else vmFreeAll vm

// Spawn vCPU proc i (rings first; the proc copies its parameters)
let vmSpawnVcpu (vm: KPtr) (i: int) : int =
    let up = ringCreate HV_RING_CAP
    let down = ringCreate HV_RING_CAP
    let pm = msgAlloc 96
    if up = 0 || down = 0 || pm = 0 then 0
    else
        hvWrI vm (VM_VCPUS + i * 8) down
        vmAddUp vm up
        msgWriteI64 pm 0 i
        msgWriteI64 pm 8 (hvRdI vm VM_VENDOR)
        hvMsgWrL pm 16 (kRd64 vm VM_RAMHPA)
        hvMsgWrL pm 24 (kRd64 vm VM_RAMSIZE)
        hvMsgWrL pm 32 (kRd64 vm VM_NPTROOT)
        msgWriteI64 pm 40 (hvRdI vm VM_NVCPU)
        hvMsgWrL pm 48 (kRd64 vm VM_TSCHZ)
        hvMsgWrL pm 56 (kRd64 vm VM_BOOTTSC)
        msgWriteI64 pm 64 up
        msgWriteI64 pm 72 down
        msgWriteI64 pm 80 (hvRdI vm VM_ID)
        msgWriteI64 pm 88 (hvRdI vm VM_FLAGS)
        spawnWith 262144 0 0 (fun () -> hvVcpuProc pm)

let vmReport (vm: KPtr) =
    putS "[HV] VM stopped state="
    putd (hvRdI vm VM_STATE)
    putS " exits="
    putd (int (kRd64 vm VM_EXITS))
    putS " free pages="
    putd freePages
    nl ()

// Boot the guest until it stops for good (reboots bounded by maxBoots)
let vmBootLoop (vm: KPtr) (mode: int) (ram: int) (maxBoots: int) =
    let mutable again = 1
    while again = 1 do
        again <- 0
        hvWrI vm VM_BOOTS (hvRdI vm VM_BOOTS + 1)
        if vmLoad vm mode = 1 then
            putS "[HV] guest start, RAM "
            putd (ram / 1048576)
            putS " MiB at host "
            hvPutxL (kRd64 vm VM_RAMHPA)
            putS " boot "
            putd (hvRdI vm VM_BOOTS)
            putS " free pages="
            putd freePages
            nl ()
            vmRun vm mode
            vmReport vm
            // reboot: reset the platform and boot again (bounded)
            if hvRdI vm VM_STATE = 2 && mode = 2 && hvRdI vm VM_BOOTS < maxBoots then
                vmResetPlatform vm
                putS "[HV] guest reboot\n"
                again <- 1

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
        let ram = if mode = 1 then 16 * 1048576 else HV_RAM_DEFAULT
        let vm = vmCreate vendor ram 0
        if hvNull vm then putS "[HV] VM create failed\n"
        else
            hvWrI vm VM_NVCPU ncpu
            let mutable i = 0
            while i < ncpu do
                let pid = vmSpawnVcpu vm i
                putS "[HV] vcpu "
                putd i
                putS " pid="
                putd pid
                nl ()
                i <- i + 1
            if mode = 2 then
                vmDiskLookup vm
                vmAddDevices vm
            let nb = vmNumBackends vm
            let all = (1 <<< ncpu) - 1
            let ready = vmWaitFor vm VM_PARKED all 5000
            if ready = 0 || hvRdI vm VM_POWEROFF <> 0 then putS "[HV] vCPU procs failed to start\n"
            else
                // a stub page of our own for CPUID (the vCPUs have theirs)
                let s = kAdd vm 0xF000
                hvStubInstall s
                hvCpuidRaw s 1 0
                vmBuildMpTable vm (hvCpuidA s) (hvCpuidD s)
                vmBootLoop vm mode ram maxBoots
            let tscHz = vmHz vm
            vmTeardown vm nb
            // let the scheduler reap the exited procs, then account
            let _ = sync Never (int (tscHz / 5L))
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
    if f <> 0L then
        fwcfgSel (hvFwcfgSel f)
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
