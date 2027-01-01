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
//                 (optional bytes fed to the guest's COM1 once it listens),
//                 opt/fsc/hv/ram-mib (optional even MiB, 64..4096),
//                 opt/fsc/hv/fb or opt/fsc/hv/gpu (e.g. 800x600).
// Guest RAM consists of independent 2 MiB host chunks mapped by the NPT/EPT;
// only explicitly mapped device apertures are accessible outside RAM.
// ============================================================================

let HV_KERNEL_GPA = 0x1000000
let HV_GDT_GPA = 0x1000
let HV_PML4_GPA = 0x2000
let HV_PDPT_GPA = 0x3000
let HV_PD_GPA = 0x4000          // up to 5 PDs for the boot identity map
let HV_BOOTP_GPA = 0x10000
let HV_CMDLINE_GPA = 0x20000
let HV_MPTABLE_GPA = 0xF0000
let HV_TEST_GPA = 0x100000
let HV_NATIVE_GPA = 0x12000      // SysV entry trampoline of a native guest
let HV_MODE_NATIVE = 3           // HvBootInput.Mode, only run by vmRunNative

// VMM-side per-vCPU fields (vCPU block, after the vendor layer's fields)
let VX_HALTED = 0x200
let VX_KVMCLK = 0x208
let VX_RUNSTATE = 0x210         // 0 running, 1 waiting for SIPI, 2 stopped
let VX_YIELD = 0x218          // PAUSE exit asked to end the current host slice
let VX_SIPI = 0x220             // pending SIPI: vector + 1 (applied when this vCPU is loaded)

let VX_RING = 0x228             // this vCPU proc's inbound ring
let VX_POWER = 0x230            // last power state reported to the VMM (0/1, -1 = none yet)
let VX_UART_TX = 0x238          // count << 24 | pending COM1 data bytes
let private VX_FREEZE_REQ = 0x240<bytes>
let private VX_NATIVE = 0x248<bytes>    // 0 unless this vCPU runs a native guest

// VX_NATIVE bits. A native vCPU has an xAPIC instead of an x2APIC.
let private HV_NATIVE_XAPIC = 1
let private HV_NATIVE_MARKED = 2        // completion marker written, CLI HLT must follow
let private hvIsNative (v: KPtr) = kRd32 v VX_NATIVE <> 0

// A native guest reports success with OUT 0xF4, AL = 0x2A, then CLI and HLT.
let private HV_NATIVE_PORT = 0xF4
let private HV_NATIVE_OK = 0x2AL

// The lifecycle messages are disjoint from device replies and vCPU events.
let private HVM_FREEZE = 0xF0001
let private HVM_FROZEN = 0xF0002
let private HVM_THAWED = 0xF0003
let private HVM_FB_RESUME = 0xF0004
let private HVM_NATIVE_DONE = 0xF0005   // up: marker, then HLT with interrupts off
let private HV_THAW_BYTES = 8
let private VM_PCI_PROFILE = 16L
let private vmSetPciProfile (vm: KPtr) =
    kWr64 vm (VM_FLAGS * 1<bytes>) (kRd64 vm (VM_FLAGS * 1<bytes>) ||| VM_PCI_PROFILE)
let private hvVcpuPciProfile (vs: KPtr) =
    kRd64 vs (VM_FLAGS * 1<bytes>) &&& VM_PCI_PROFILE <> 0L

let vmPutHexLine (tag: string) (x: int) =
    putS tag
    putx x
    nl ()

// ============================================================================
// VM creation: block, guest RAM, nested page tables
// ============================================================================

let vmFreePages (basePtr: KPtr) (pages: int) =
    let mutable i = 0
    while i < pages do
        pageFreeK (kAddL basePtr (int64 i * 4096L<bytes>))
        i <- i + 1

// Convert an offset within the RAM capacity to a guest physical address.
let private vmRamGpa (offset: int64<bytes>) =
    let n = int64 offset
    if n < HV_RAM_LOW_LIMIT then n else HV_RAM_HIGH_BASE + n - HV_RAM_LOW_LIMIT

// Only RAM leaves are owned here. Other NPT mappings may belong to devices.
// Handles whole 2 MiB leaves, balloon-reclaimed 2 MiB holes, and 4 KiB splits cleanly.
let vmFreeRam (root: KPtr) (size: int64<bytes>) =
    let mutable offset = 0L<bytes>
    while offset < size do
        hvNptReleaseGuestChunk root (vmRamGpa offset)
        offset <- offset + 0x200000L<bytes>

// Ensure every 2 MiB guest RAM slot is populated before a fresh boot/reboot
// after balloon / FREE_PAGE_REPORTING reclaim may have punched holes in NPT.
let private vmEnsureRamMapped (vm: KPtr) : bool =
    let root = kvaOfPaddr (paddrOf (kRd64 vm (VM_NPTROOT * 1<bytes>)))
    let vendor = int (kRd64 vm (VM_VENDOR * 1<bytes>))
    let size = kRd64 vm (VM_RAMSIZE * 1<bytes>) * 1L<bytes>
    let mutable offset = 0L<bytes>
    let mutable ok = true
    while offset < size && ok do
        let gpa = vmRamGpa offset
        if hvNptIsUnmapped2M root gpa then
            let chunk = pageAllocGuestRamP ()
            if int64 chunk = 0L then ok <- false
            else
                kZero (kvaOfPaddr chunk) 0x200000<bytes>
                if hvNptMap2M vendor root gpa chunk = 0 then
                    pageFreeGuestRamP chunk
                    ok <- false
        offset <- offset + 0x200000L<bytes>
    ok

// Demand-zero a guest RAM page back into NPT when the guest re-touches a GPA
// previously reclaimed by virtio-balloon or FREE_PAGE_REPORTING.
let private hvDemandZeroRam (vm: KPtr) (gpa: int64) : unit =
    let root = kvaOfPaddr (paddrOf (kRd64 vm (VM_NPTROOT * 1<bytes>)))
    let vendor = int (kRd64 vm (VM_VENDOR * 1<bytes>))
    if kIsNull (hvNptHost root gpa) then
        let gpa2m = gpa &&& ~~~0x1FFFFFL
        if hvNptIsUnmapped2M root gpa2m then
            let chunk = pageAllocGuestRamP ()
            if int64 chunk <> 0L then
                kZero (kvaOfPaddr chunk) 0x200000<bytes>
                if hvNptMap2M vendor root gpa2m chunk = 0 then
                    pageFreeGuestRamP chunk
        else
            let gpa4k = gpa &&& ~~~0xFFFL
            let p = pageAllocK ()
            if not (kIsNull p) then
                kZero p pageBytes
                if hvNptMap4K vendor root gpa4k (paddrOfKva p) = 0 then
                    pageFreeK p

// VMM-owned snapshots: one 64-bit counter for every normalized exit and worker.
let private VM_EXIT_STATS = 0xE410<bytes>
let private vmExitStats (vm: KPtr) = kRdPtr vm VM_EXIT_STATS
let private vmExitStatOff (vcpu: int) (reason: int) = (vcpu * HX_REASON_COUNT + reason) * 8<bytes>

let vmResetExitStats (vm: KPtr) =
    kZero (vmExitStats vm) (int (kRd64 vm (VM_NVCPU * 1<bytes>)) * HX_REASON_COUNT * 8<bytes>)

// The freeze or park acknowledgment follows the snapshot on the same ring.
// vcpu = -1 selects all vCPUs; reason is a normalized HX_* exit code.
let vmExitReasonCount (vm: KPtr) (vcpu: int) (reason: int) =
    let n = int (kRd64 vm (VM_NVCPU * 1<bytes>))
    if reason < 0 || reason >= HX_REASON_COUNT || vcpu < -1 || vcpu >= n then 0L
    else
        let p = vmExitStats vm
        if vcpu >= 0 then kRd64 p (vmExitStatOff vcpu reason)
        else
            let mutable i = 0
            let mutable total = 0L
            while i < n do
                total <- total + kRd64 p (vmExitStatOff i reason)
                i <- i + 1
            total

let vmVcpuExitCount (vm: KPtr) (vcpu: int) =
    let mutable total = 0L
    let mutable reason = 1
    while reason < HX_REASON_COUNT do
        total <- total + vmExitReasonCount vm vcpu reason
        reason <- reason + 1
    total

let vmCreate (vendor: int) (ramBytes: int64<bytes>) (id: int) : KPtr =
    let vm = pageAllocContiguousK VM_PAGES
    if kIsNull vm then kptrNull
    else
        kZero vm ((VM_PAGES * 4096) * 1<bytes>)
        kWr64 vm (VM_VENDOR * 1<bytes>) (int64 vendor)
        kWr64 vm (VM_ID * 1<bytes>) (int64 id)
        let hz = if tscPerUs > 0 then int64 tscPerUs * 1000000L else 2000000000L
        kWr64 vm (VM_TSCHZ * 1<bytes>) hz
        kWr64 vm (VM_BOOTTSC * 1<bytes>) (int64 (cycles ()))
        kWr64 vm (VM_RAMSIZE * 1<bytes>) (int64 ramBytes)
        let root = pageAllocK ()
        let stats = pageAllocK ()
        if kIsNull root || kIsNull stats then
            if not (kIsNull root) then pageFreeK root
            if not (kIsNull stats) then pageFreeK stats
            vmFreePages vm VM_PAGES
            kptrNull
        else
            kZero root 4096<bytes>
            kZero stats 4096<bytes>
            kWrPtr vm VM_EXIT_STATS stats
            kWr64 vm (VM_NPTROOT * 1<bytes>) (int64 (paddrOfKva root))
            let mutable offset = 0L<bytes>
            let mutable ok = true
            while offset < ramBytes && ok do
                let chunk = pageAllocGuestRamP ()
                if int64 chunk = 0L then ok <- false
                elif hvNptMap2M vendor root (vmRamGpa offset) chunk = 0 then
                    pageFreeGuestRamP chunk
                    ok <- false
                else
                    kZero (kvaOfPaddr chunk) 0x200000<bytes>
                    offset <- offset + 0x200000L<bytes>
                    // A second guest must not monopolize its sibling's VMM
                    // CPU while clearing RAM. The new root is still private.
                    if offset % 0x800000L<bytes> = 0L<bytes> && offset < ramBytes then yield_ ()
            if not ok then
                putS "[HV] no memory for guest RAM after MiB="
                putd (int (offset / 1048576L<bytes>))
                putS " free pages="
                putd (pageFreeCount ())
                nl ()
                vmFreeRam root offset
                hvNptFree root
                pageFreeK stats
                vmFreePages vm VM_PAGES
                kptrNull
            else
                if not (hvGuestMemPublish vm) then
                    vmFreeRam root ramBytes
                    hvNptFree root
                    pageFreeK stats
                    vmFreePages vm VM_PAGES
                    kptrNull
                else
                    vIoapicReset vm
                    vPitReset vm
                    vUartReset vm
                    kWr64 vm (VM_PICMASK * 1<bytes>) 0xFFFFL
                    vm

let vmHost (vm: KPtr) (gpa: int64) =
    hvGpaHost vm gpa

// Boot media and guest RAM are independently scattered.
let private vmBootCopy (vm: KPtr) media file (off: int<bytes>) (len: int<bytes>) (gpa: int64) =
    let size = kRd64 vm (VM_RAMSIZE * 1<bytes>)
    if off < 0<bytes> || len < 0<bytes> || off > hvBootFileSize media file - len ||
       not (hvRamRange size gpa (int64 len * 1L<bytes>)) then false
    else
        let mutable done_ = 0<bytes>
        let mutable ok = true
        while done_ < len && ok do
            let at = gpa + int64 done_
            let count = min (len - done_) ((0x200000 - int (at &&& 0x1FFFFFL)) * 1<bytes>)
            let dst = vmHost vm at
            ok <- not (kIsNull dst) && hvBootCopy media file (off + done_) dst count
            done_ <- done_ + count
        ok


// Identity page tables for boot (2 MiB pages) and the GDT in guest RAM.
let vmBuildBootTables (vm: KPtr) =
    let pml4 = vmHost vm (int64 HV_PML4_GPA)
    let pdpt = vmHost vm (int64 HV_PDPT_GPA)
    kZero pml4 4096<bytes>
    kZero pdpt 4096<bytes>
    kWr64 pml4 0<bytes> (int64 HV_PDPT_GPA ||| 3L)
    let ram = kRd64 vm (VM_RAMSIZE * 1<bytes>)
    let pdCount = if ram > HV_RAM_LOW_LIMIT then 5 else 4
    let mutable i = 0
    while i < pdCount do
        let pdg = HV_PD_GPA + i * 4096
        kWr64 pdpt ((i * 8) * 1<bytes>) (int64 pdg ||| 3L)
        let pd = vmHost vm (int64 pdg)
        let mutable j = 0
        while j < 512 do
            let idx = i * 512 + j
            kWr64 pd ((j * 8) * 1<bytes>) ((int64 idx * 0x200000L) ||| 0x83L)
            j <- j + 1
        i <- i + 1
    let gdt = vmHost vm (int64 HV_GDT_GPA)
    kZero gdt 32<bytes>
    kWr32 gdt 16<bytes> 0xFFFF                 // 0x10: code64
    kWr32 gdt 20<bytes> 0x00AF9A00
    kWr32 gdt 24<bytes> 0xFFFF                 // 0x18: data
    kWr32 gdt 28<bytes> 0x00CF9200

// ============================================================================
// MP table (no ACPI: the guest boots with acpi=off and finds CPUs, the
// IOAPIC and the ISA IRQ routing here)
// ============================================================================

let mpSum (a: KPtr) (n: int) =
    let mutable s = 0
    let mutable i = 0
    while i < n do
        s <- s + kRd8 a (i * 1<bytes>)
        i <- i + 1
    (0x100 - (s &&& 0xFF)) &&& 0xFF

// s padded with spaces to n bytes
let mpPutStr (a: KPtr) (s: string) (n: int) =
    let mutable i = int (strCopyBytes s a (n * 1<bytes>))
    while i < n do
        kWr8 a (i * 1<bytes>) 32
        i <- i + 1

let vmBuildMpTable (vm: KPtr) (cpuSig: int) (cpuFeat: int) =
    let fp = vmHost vm (int64 HV_MPTABLE_GPA)
    kZero fp 4096<bytes>
    let ct = kAdd fp 16<bytes>
    let nc = int (kRd64 vm (VM_NVCPU * 1<bytes>))
    let ioapicId = nc
    let mutable off = 44
    let mutable count = 0
    let mutable c = 0
    while c < nc do
        let e = kAdd ct (off * 1<bytes>)
        kWr8 e 0<bytes> 0
        kWr8 e 1<bytes> c
        kWr8 e 2<bytes> 0x14
        kWr8 e 3<bytes> (if c = 0 then 3 else 1)
        kWr32 e 4<bytes> cpuSig
        kWr32 e 8<bytes> cpuFeat
        off <- off + 20
        count <- count + 1
        c <- c + 1
    let bus = kAdd ct (off * 1<bytes>)
    kWr8 bus 0<bytes> 1
    kWr8 bus 1<bytes> 0
    mpPutStr (kAdd bus 2<bytes>) "ISA" 6
    off <- off + 8
    count <- count + 1
    let apic = kAdd ct (off * 1<bytes>)
    kWr8 apic 0<bytes> 2
    kWr8 apic 1<bytes> ioapicId
    kWr8 apic 2<bytes> 0x11
    kWr8 apic 3<bytes> 1
    kWr32 apic 4<bytes> (int IOAPIC_GPA)
    off <- off + 8
    count <- count + 1
    let mutable irq = 0
    while irq < 16 do
        if irq <> 2 then
            let e = kAdd ct (off * 1<bytes>)
            kWr8 e 0<bytes> 3
            kWr8 e 1<bytes> 0
            kWr16 e 2<bytes> 0
            kWr8 e 4<bytes> 0
            kWr8 e 5<bytes> irq
            kWr8 e 6<bytes> ioapicId
            kWr8 e 7<bytes> (if irq = 0 then 2 else irq)
            off <- off + 8
            count <- count + 1
        irq <- irq + 1
    // LINT0 = ExtINT, LINT1 = NMI on all local APICs
    let mutable lint = 0
    while lint < 2 do
        let e = kAdd ct (off * 1<bytes>)
        kWr8 e 0<bytes> 4
        kWr8 e 1<bytes> (if lint = 0 then 3 else 1)
        kWr16 e 2<bytes> 0
        kWr8 e 4<bytes> 0
        kWr8 e 5<bytes> 0
        kWr8 e 6<bytes> 0xFF
        kWr8 e 7<bytes> lint
        off <- off + 8
        lint <- lint + 1
    count <- count + 2
    mpPutStr ct "PCMP" 4
    kWr16 ct 4<bytes> off
    kWr8 ct 6<bytes> 4
    mpPutStr (kAdd ct 8<bytes>) "FSCHV" 8
    mpPutStr (kAdd ct 16<bytes>) "VMM" 12
    kWr16 ct 34<bytes> count
    kWr32 ct 36<bytes> (0xFEE <<< 20)
    kWr8 ct 7<bytes> (mpSum ct off)
    // floating pointer
    mpPutStr fp "_MP_" 4
    kWr32 fp 4<bytes> (HV_MPTABLE_GPA + 16)
    kWr8 fp 8<bytes> 1
    kWr8 fp 9<bytes> 4
    kWr8 fp 10<bytes> (mpSum fp 16)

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

let hvCpuidEmulate (vm: KPtr) (v: KPtr) =
    let s = hvS v
    let leaf = kRd32 v ((GR_RAX * 8) * 1<bytes>)
    let sub = kRd32 v ((GR_RCX * 8) * 1<bytes>)
    let id = int (kRd64 v (VC_ID * 1<bytes>))
    let nc = int (kRd64 vm (VM_NVCPU * 1<bytes>))
    let extBase = 0x8000 <<< 16
    hvCpuidRaw s leaf sub
    let mutable a = sx32 (hvCpuidA s)
    let mutable b = sx32 (hvCpuidB s)
    let mutable c = sx32 (hvCpuidC s)
    let mutable d = sx32 (hvCpuidD s)
    if leaf = 0 then
        if a > 0xD then a <- 0xD
    elif leaf = 1 then
        b <- (b &&& 0xFFFF) ||| (nc <<< 16) ||| (id <<< 24)
        let osx = if (hvCr4 v >>> 18) &&& 1L = 1L then hvBit 27 else 0
        let x2apic = if hvIsNative v then 0 else hvBit 21
        c <- (c &&& cpuidKeep1C) ||| x2apic ||| hvBit 24 ||| hvBit 31 ||| osx
        d <- (d &&& cpuidKeep1D) ||| (if nc > 1 then hvBit 28 else 0)
    elif leaf = 2 || leaf = 4 then ()
    elif leaf = 7 then
        if sub = 0 then
            a <- 0
            b <- b &&& cpuidKeep7B
            // VMX secondary controls leave INVPCID disabled (#UD), even
            // when the host advertises it. Linux uses it for early TLB flushes.
            if not (hvIsSvm v) then b <- b &&& ~~~(hvBit 10)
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
            let gx = kRd64 v (VC_GXCR0 * 1<bytes>)
            b <- if gx &&& 4L <> 0L then 832 else 576
            c <- if avx = 1 then 832 else 576
        elif sub = 1 then
            // XSAVEOPT/XSAVEC/XGETBV1, no XSAVES. EBX = compacted size for
            // XCR0|XSS (Linux uses it as the kernel buffer size with XSAVEC)
            a <- a &&& 7
            let gx = kRd64 v (VC_GXCR0 * 1<bytes>)
            b <- if gx &&& 4L <> 0L then 832 else 576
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
        if a - extBase > 8 then a <- extBase + 8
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
    // CPUID zero-extends: 32-bit halves, so bit 31 never sign-extends
    kWr64 v ((GR_RAX * 8) * 1<bytes>) (int64 a &&& 0xFFFFFFFFL)
    kWr64 v ((GR_RBX * 8) * 1<bytes>) (int64 b &&& 0xFFFFFFFFL)
    kWr64 v ((GR_RCX * 8) * 1<bytes>) (int64 c &&& 0xFFFFFFFFL)
    kWr64 v ((GR_RDX * 8) * 1<bytes>) (int64 d &&& 0xFFFFFFFFL)

// ============================================================================
// MSRs
// ============================================================================

let MSR_KVM_WALL = (0x4B56 <<< 16) ||| 0x4D00
let MSR_KVM_SYSTIME = (0x4B56 <<< 16) ||| 0x4D01

// Small sticky table for harmless MSRs the guest reads back (KVM keeps
// these too): 32 entries of (msr, value) at VM + 0x3000.
let vmMsrSlot (vm: KPtr) (msr: int) (create: int) : KPtr =
    let t = kAdd vm 0x3000<bytes>
    let mutable r = kptrNull
    let mutable i = 0
    while i < 32 && kIsNull r do
        let off = (i * 16) * 1<bytes>
        let m = kRd64 t off
        let key = (int64 msr &&& 0xFFFFFFFFL) + 1L
        if m = key then r <- kAdd t (off + 8<bytes>)
        elif m = 0L && create = 1 then
            kWr64 t off key
            r <- kAdd t (off + 8<bytes>)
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

let hvGuestRange (vm: KPtr) (gpa: int64) (len: int64<bytes>) =
    hvCpuRamRange vm (guestPA gpa) len

let hvGuestRead32 (vm: KPtr) (gpa: int64) =
    if (gpa &&& 0x1FFFFFL) <= 0x1FFFFCL then
        kRd32 (hvGpaHost vm gpa) 0<bytes>
    else
        let mutable value = 0
        let mutable i = 0
        while i < 4 do
            value <- value ||| (kRd8 (hvGpaHost vm (gpa + int64 i)) 0<bytes> <<< (8 * i))
            i <- i + 1
        value

let hvGuestWrite (vm: KPtr) (gpa: int64) (value: int64) (len: int) =
    if (gpa &&& 0x1FFFFFL) + int64 len <= 0x200000L then
        let p = hvGpaHost vm gpa
        if len = 8 then kWr64 p 0<bytes> value
        elif len = 4 then kWr32 p 0<bytes> (int value)
        else kWr8 p 0<bytes> (int value)
    else
        let mutable i = 0
        while i < len do
            kWr8 (hvGpaHost vm (gpa + int64 i)) 0<bytes> (int ((value >>> (i * 8)) &&& 255L))
            i <- i + 1

let hvKvmclockUpdate (vm: KPtr) (v: KPtr) =
    let m = kRd64 v (VX_KVMCLK * 1<bytes>)
    if m &&& 1L = 1L then
        let gpa = m &&& ~~~1L
        if hvGuestRange vm gpa 30L<bytes> then
            let hz = kRd64 vm (VM_TSCHZ * 1<bytes>)
            // ns = (tsc_delta << shift) * mul >> 32
            let mutable shift = 0
            let mutable mul = (1000000000L <<< 32) / hz
            while mul >= (1L <<< 32) do
                shift <- shift + 1
                mul <- (1000000000L <<< 32) / (hz <<< shift)
            while mul < (1L <<< 31) && shift > -8 do
                shift <- shift - 1
                mul <- ((1000000000L <<< 32) / hz) <<< (0 - shift)
            let now = vmClockNow vm
            let ver = hvGuestRead32 vm gpa
            hvGuestWrite vm gpa (int64 (ver + 1)) 4
            cpuMfence ()
            hvGuestWrite vm (gpa + 8L) now 8
            hvGuestWrite vm (gpa + 16L) (hvTscToNs vm (now - kRd64 vm (VM_BOOTTSC * 1<bytes>))) 8
            hvGuestWrite vm (gpa + 24L) mul 4
            hvGuestWrite vm (gpa + 28L) (int64 (shift &&& 0xFF)) 1
            hvGuestWrite vm (gpa + 29L) 1L 1 // PVCLOCK_TSC_STABLE_BIT
            cpuMfence ()
            hvGuestWrite vm gpa (int64 (ver + 2)) 4

let hvKvmWallClock (vm: KPtr) (gpa: int64) =
    if hvGuestRange vm gpa 12L<bytes> then
        let ver = hvGuestRead32 vm gpa
        hvGuestWrite vm gpa (int64 (ver + 1)) 4
        hvGuestWrite vm (gpa + 4L) HV_EPOCH 4
        hvGuestWrite vm (gpa + 8L) 0L 4
        hvGuestWrite vm gpa (int64 (ver + 2)) 4

// Half of a 64-bit register pair as a 32-bit x2APIC register
let hvHalf64 (p: KPtr) (off: int) (idx: int) : int64 =
    (kRd64 p (((off + (idx / 2) * 8)) * 1<bytes>) >>> (32 * (idx &&& 1))) &&& 0xFFFFFFFFL

// x2APIC register read (msr 0x800..0x8FF). -1 = #GP
let hvX2apicRead (vm: KPtr) (la: KPtr) (reg: int) : int64 =
    if reg = 0x02 then kRd64 la ((LA_ID) * 1<bytes>)
    elif reg = 0x03 then 0x50014L
    elif reg = 0x08 then kRd64 la ((LA_TPR) * 1<bytes>)
    elif reg = 0x0A then int64 (vLapicPpr la)
    elif reg = 0x0D then kRd64 la ((LA_LDR) * 1<bytes>)
    elif reg = 0x0F then kRd64 la ((LA_SVR) * 1<bytes>)
    elif reg >= 0x10 && reg < 0x18 then hvHalf64 la LA_ISR (reg - 0x10)
    elif reg >= 0x18 && reg < 0x20 then hvHalf64 la LA_TMR (reg - 0x18)
    elif reg >= 0x20 && reg < 0x28 then hvHalf64 la LA_IRR (reg - 0x20)
    elif reg = 0x28 then kRd64 la ((LA_ESR) * 1<bytes>)
    elif reg = 0x2F then kRd64 (vLapicLvt la 6) ((0) * 1<bytes>)
    elif reg = 0x30 then kRd64 la ((LA_ICR) * 1<bytes>)
    elif reg >= 0x32 && reg <= 0x37 then kRd64 (vLapicLvt la (reg - 0x32)) ((0) * 1<bytes>)
    elif reg = 0x38 then kRd64 la ((LA_TMICT) * 1<bytes>)
    elif reg = 0x39 then vLapicCurrentCount vm la
    elif reg = 0x3E then kRd64 la ((LA_TDCR) * 1<bytes>)
    else -1L

// Inbound message for a vCPU proc (anything but a reply).
let hvVcpuOnMsg (vs: KPtr) (v: KPtr) (x: int) =
    let k = x &&& 0xF0000
    if x = RING_CLOSED then kWr64 vs (VM_STOPPING * 1<bytes>) 2L
    elif hvRingUnpack x <> 0 then ()
    elif k = HVM_IRQ then vLapicAccept (vmLapic vs (int (kRd64 v (VC_ID * 1<bytes>)))) (x &&& 0xFF) ((x >>> 8) &&& 1)
    elif k = HVM_INIT then
        let id = int (kRd64 v (VC_ID * 1<bytes>))
        if id <> 0 && kRd64 v (VX_RUNSTATE * 1<bytes>) <> 2L then
            // Reset the AP's local interrupt state at INIT, not at SIPI:
            // its old timer must stop even while it waits for a new vector.
            // The hardware vCPU may be unloaded here; vcPoll resets it later.
            vLapicReset (vmLapic vs id) id 0
            kWr64 v (VX_RUNSTATE * 1<bytes>) 1L
            kWr64 v (VX_SIPI * 1<bytes>) 0L
            kWr64 v (VX_HALTED * 1<bytes>) 0L
    elif k = HVM_SIPI then
        // Another SIPI in the same ring batch cannot replace the first one.
        if kRd64 v (VX_RUNSTATE * 1<bytes>) = 1L && kRd64 v (VX_SIPI * 1<bytes>) = 0L then
            kWr64 v (VX_SIPI * 1<bytes>) (int64 ((x &&& 0xFF) + 1))
    elif k = HVM_PARK then kWr64 vs (VM_STOPPING * 1<bytes>) 1L
    elif k = HVM_EXIT then kWr64 vs (VM_STOPPING * 1<bytes>) 2L
    elif k = HVM_START then
        kWr64 vs (VM_STOPPING * 1<bytes>) (int64 (0x100 ||| (x &&& 0xFF)))
        vUartReset vs
    elif k = HVM_UART then kWr64 vs ((VM_UART + 64) * 1<bytes>) (if x &&& 1 = 1 then 0L else -1L)
    elif x = HVM_FREEZE then kWr32 v VX_FREEZE_REQ 1

// Reload may happen in the middle of exit emulation. Never return to that
// caller without the vCPU: even its next register access needs the VMCS.
let private hvVcpuReload (v: KPtr) =
    if hvVcpuLoad v = 0 then kernelPanic "HV: vCPU reload failed"

// An up-ring send cannot be waiting for a reply yet. On backpressure
// consume VMM notifications before yielding so both directions can drain.
let private hvVcpuSubmit (vs: KPtr) (v: KPtr) (x: int) =
    let up = int (kRd64 vs (VM_RING * 1<bytes>))
    let sent = ringTryWriteWake up x
    let posted =
        if sent <> 0 then sent = 1
        else
            let down = int (kRd64 v (VX_RING * 1<bytes>))
            let reload = hvIsSvm v || kRd64 v (VC_LOADED * 1<bytes>) = 1L
            hvVcpuPut v
            let evt = Choose (Send (up, x), Recv down)
            let deadline = deadlineInMs 5000L<ms>
            let mutable r = syncUntil evt deadline
            // No reply can be outstanding while sending its request. The
            // up value and the down notifications cannot alias here.
            while r <> x && r <> NOT_READY && r <> RING_CLOSED do
                hvVcpuOnMsg vs v r
                r <- syncUntil evt deadline
            if reload then hvVcpuReload v
            r = x
    if not posted then
        let msg = hvRingUnpack x
        if msg <> 0 then msgRelease msg
        kWr64 vs (VM_STOPPING * 1<bytes>) 2L
    posted

let hvVcpuSend vs v x = hvVcpuSubmit vs v x |> ignore

let hvUartTxFlush (vs: KPtr) (v: KPtr) =
    let packet = kRd32 v (VX_UART_TX * 1<bytes>)
    if packet <> 0 then
        hvVcpuSend vs v (HVM_UART_TX ||| packet)
        kWr32 v (VX_UART_TX * 1<bytes>) 0

let hvUartTxAppend (vs: KPtr) (v: KPtr) (b: int) =
    let packet = kRd32 v (VX_UART_TX * 1<bytes>)
    let count = packet >>> 24
    kWr32 v (VX_UART_TX * 1<bytes>) ((packet + (1 <<< 24)) ||| (b <<< (8 * count)))
    if count = 2 then hvUartTxFlush vs v

// IPI from the x2APIC ICR.
// Is vCPU i a destination of this ICR (x2APIC: 32-bit dest, cluster logical)?
let vmIpiTarget (vm: KPtr) (me: int) (icr: int64) (i: int) : int =
    let sh = int ((icr >>> 18) &&& 3L)
    let dest = (icr >>> 32) &&& 0xFFFFFFFFL
    if sh = 1 then (if i = me then 1 else 0)
    elif sh = 2 then 1
    elif sh = 3 then (if i <> me then 1 else 0)
    elif dest = 0xFFFFFFFFL then 1
    elif (icr >>> 11) &&& 1L = 1L then
        if (dest >>> 16) = int64 (i >>> 4) && (dest &&& 0xFFFFL) &&& (1L <<< (i &&& 15)) <> 0L then 1 else 0
    elif dest = int64 i then 1
    else 0

// ICR write (vCPU proc). Self-IPIs stay local; the rest go up to the VMM
// proc, which forwards them to the target's down ring.
let hvIpi (vm: KPtr) (v: KPtr) (la: KPtr) (icr: int64) =
    let vec = int (icr &&& 0xFFL)
    let mode = int ((icr >>> 8) &&& 7L)
    let me = int (kRd64 la ((LA_ID) * 1<bytes>))
    let n = int (kRd64 vm ((VM_NVCPU) * 1<bytes>))
    // INIT level de-assert is a no-op
    let deassert = if mode = 5 && (icr >>> 15) &&& 1L = 1L && (icr >>> 14) &&& 1L = 0L then 1 else 0
    let mutable i = 0
    while i < n do
        if vmIpiTarget vm me icr i = 1 then
            if i = me then
                if mode = 0 || mode = 1 then vLapicAccept la vec 0
            elif deassert = 0 && (mode = 0 || mode = 1 || mode = 5 || mode = 6) then
                hvVcpuSend vm v (HVM_IPI ||| vec ||| (mode <<< 8) ||| (i <<< 12))
        i <- i + 1

let hvX2apicWrite (vm: KPtr) (v: KPtr) (la: KPtr) (reg: int) (x: int64) : int =
    if reg = 0x08 then
        kWr64 la ((LA_TPR) * 1<bytes>) (x &&& 0xFFL)
        1
    elif reg = 0x0B then
        let vector = vLapicEoi la
        if vector >= 0 then hvVcpuSend vm v (HVM_EOI ||| vector)
        1
    elif reg = 0x0F then
        kWr64 la ((LA_SVR) * 1<bytes>) (x &&& 0x13FFL)
        1
    elif reg = 0x28 then
        kWr64 la ((LA_ESR) * 1<bytes>) 0L
        1
    elif reg = 0x2F then
        kWr64 (vLapicLvt la 6) ((0) * 1<bytes>) (x &&& 0x117FFL)
        1
    elif reg = 0x30 then
        kWr64 la ((LA_ICR) * 1<bytes>) x
        hvIpi vm v la x
        1
    elif reg = 0x32 then
        let old = vLapicTimerMode la
        kWr64 (vLapicLvt la LVT_TIMER) ((0) * 1<bytes>) (x &&& 0x701FFL)
        let mode = vLapicTimerMode la
        if mode <> old then
            kWr64 la ((LA_DEADLINE) * 1<bytes>) 0L
            kWr64 la ((LA_TSCDL) * 1<bytes>) 0L
            kWr64 la ((LA_TMICT) * 1<bytes>) 0L
        1
    elif reg >= 0x33 && reg <= 0x37 then
        kWr64 (vLapicLvt la (reg - 0x32)) ((0) * 1<bytes>) (x &&& 0x1F7FFL)
        1
    elif reg = 0x38 then
        if vLapicTimerMode la <> 2 then
            kWr64 la ((LA_TMICT) * 1<bytes>) (x &&& 0xFFFFFFFFL)
            vLapicTimerArmCount vm la
        1
    elif reg = 0x3E then
        kWr64 la ((LA_TDCR) * 1<bytes>) (x &&& 0xBL)
        1
    elif reg = 0x3F then
        vLapicAccept la (int (x &&& 0xFFL)) 0
        1
    else 0

// ---- native guests: the same register file as an xAPIC ----
// reg is the x2APIC register number, MMIO offset >>> 4. LA_ICR holds the ICR
// in its xAPIC layout here: the destination ID is in bits 56..63.

// 32-bit register value, or -1 if a native guest has no such register.
let private hvXapicRead (vm: KPtr) (la: KPtr) (reg: int) : int64 =
    if reg = 0x02 then kRd64 la (LA_ID * 1<bytes>) <<< 24
    elif reg = 0x30 then kRd64 la (LA_ICR * 1<bytes>) &&& 0xFFFFFFFFL
    elif reg = 0x31 then (kRd64 la (LA_ICR * 1<bytes>) >>> 32) &&& 0xFFFFFFFFL
    elif reg = 0x03 || reg = 0x08 || reg = 0x0A || reg = 0x0F || (reg >= 0x10 && reg <= 0x28) ||
         (reg >= 0x32 && reg <= 0x39) || reg = 0x3E then
        hvX2apicRead vm la reg &&& 0xFFFFFFFFL
    else -1L

// 1 if done, 0 if a native guest has no such writable register.
let private hvXapicWrite (vm: KPtr) (v: KPtr) (la: KPtr) (reg: int) (x: int64) : int =
    if reg = 0x31 then
        let low = kRd64 la (LA_ICR * 1<bytes>) &&& 0xFFFFFFFFL
        kWr64 la (LA_ICR * 1<bytes>) (low ||| ((x &&& 0xFF000000L) <<< 32))
        1
    elif reg = 0x30 then
        // Delivery is immediate, so the delivery status bit never reads as set.
        let low = x &&& 0xCCFFFL
        let high = (kRd64 la (LA_ICR * 1<bytes>) >>> 32) &&& 0xFF000000L
        // There is no LDR, as after reset: a logical destination matches nobody.
        if low &&& 0x800L = 0L || low &&& 0xC0000L <> 0L then
            let id = high >>> 24
            let dest = if id = 0xFFL then 0xFFFFFFFFL else id
            hvX2apicWrite vm v la reg (low ||| (dest <<< 32)) |> ignore
        kWr64 la (LA_ICR * 1<bytes>) (low ||| (high <<< 32))
        1
    elif reg = 0x08 || reg = 0x0B || reg = 0x0F || reg = 0x28 || (reg >= 0x32 && reg <= 0x38) || reg = 0x3E then
        hvX2apicWrite vm v la reg x
    else 0

let vmLogMsr (vm: KPtr) (msr: int) (isWrite: int) =
    let n = int (kRd64 vm ((VM_MSRLOG) * 1<bytes>))
    if n < 64 then
        kWr64 vm ((VM_MSRLOG) * 1<bytes>) (int64 (n + 1))
        putS (if isWrite = 1 then "[HV] unhandled wrmsr " else "[HV] unhandled rdmsr ")
        putxL ((int64 msr &&& 0xFFFFFFFFL))
        nl ()

// Returns 1 if handled (value in RDX:RAX), 0 = inject #GP
let hvRdmsr (vm: KPtr) (v: KPtr) (msr: int) : int =
    let la = vmLapic vm (int (kRd64 v ((VC_ID) * 1<bytes>)))
    let mutable value = 0L
    let mutable ok = 1
    if msr = 0x1B then
        let bse = kRd64 la ((LA_BASE) * 1<bytes>)
        value <- if hvIsNative v then bse &&& ~~~0x400L else bse
    elif msr = 0x10 then value <- vmClockNow vm
    // Intel Linux reads IA32_MISC_ENABLE before installing its #GP handler.
    // Fixed guest policy: fast strings, no BTS/PEBS, no CPUID limit or XD disable.
    elif msr = 0x1A0 && not (hvIsSvm v) then value <- 0x1801L
    elif msr = 0x6E0 then value <- kRd64 la ((LA_TSCDL) * 1<bytes>)
    elif msr >= 0x800 && msr <= 0x8FF then
        let reg = msr - 0x800
        if hvIsNative v then ok <- 0
        elif reg = 2 || reg = 3 || reg = 8 || reg = 0x0A || reg = 0x0D || reg = 0x0F || (reg >= 0x10 && reg <= 0x28) || reg = 0x2F || reg = 0x30 || (reg >= 0x32 && reg <= 0x39) || reg = 0x3E then
            value <- hvX2apicRead vm la reg
        else ok <- 0
    elif msr = hvMsrEfer then value <- hvEfer v
    elif msr = MSR_KVM_SYSTIME then value <- kRd64 v ((VX_KVMCLK) * 1<bytes>)
    elif msr = MSR_KVM_WALL then value <- 0L
    elif hvMsrHarmless msr = 1 then
        let slot = vmMsrSlot vm msr 0
        value <- if kIsNull slot then 0L else kRd64 slot ((0) * 1<bytes>)
    else ok <- 0
    if ok = 1 then
        hvSetGpr v GR_RAX (value &&& 0xFFFFFFFFL)
        hvSetGpr v GR_RDX ((value >>> 32) &&& 0xFFFFFFFFL)
    else vmLogMsr vm msr 0
    ok

let hvWrmsr (vm: KPtr) (v: KPtr) (msr: int) : int =
    let la = vmLapic vm (int (kRd64 v ((VC_ID) * 1<bytes>)))
    let value = (hvGpr v GR_RAX &&& 0xFFFFFFFFL) ||| ((hvGpr v GR_RDX &&& 0xFFFFFFFFL) <<< 32)
    let mutable ok = 1
    if msr = 0x1B then
        // x2APIC stays enabled; keep EN/EXTD/BSP as they are. A native guest
        // keeps its xAPIC, and any other mode or base is an error.
        if hvIsNative v && value <> (kRd64 la (LA_BASE * 1<bytes>) &&& ~~~0x400L) then ok <- 0
    elif msr = 0x10 then ()
    elif msr = 0x6E0 then vLapicSetTscDeadline la value
    elif msr >= 0x800 && msr <= 0x8FF then
        ok <- if hvIsNative v then 0 else hvX2apicWrite vm v la (msr - 0x800) value
    elif msr = hvMsrEfer then hvSetEfer v value
    elif msr = MSR_KVM_SYSTIME then
        kWr64 v ((VX_KVMCLK) * 1<bytes>) value
        hvKvmclockUpdate vm v
    elif msr = MSR_KVM_WALL then hvKvmWallClock vm value
    elif hvMsrHarmless msr = 1 then
        let slot = vmMsrSlot vm msr 1
        if not (kIsNull slot) then kWr64 slot ((0) * 1<bytes>) value
    else ok <- 0
    if ok = 0 then vmLogMsr vm msr 1
    ok

// ============================================================================
// Port I/O
// ============================================================================

let private vmAcpi (vm: KPtr) = kAdd vm 0xC000<bytes>

let hvAcpiInit (vm: KPtr) pciProfile viot =
    hvAcpiConfigure (vmAcpi vm) pciProfile viot

let private vmAcpiUpdateSci (vm: KPtr) =
    vIoapicSetIrq vm HV_SCI (if hvAcpiSci (vmAcpi vm) then 1 else 0)

let hvAcpiPowerButton (vm: KPtr) =
    let acpi = vmAcpi vm
    if not (hvAcpiEnabled acpi) || kRd64 vm (VM_STATE * 1<bytes>) <> 0L then false
    else
        hvAcpiPress acpi
        vmAcpiUpdateSci vm
        true

let vmLogIo (vm: KPtr) (port: int) (isIn: int) =
    let n = int (kRd64 vm ((VM_IOLOG) * 1<bytes>))
    // Super I/O config ports are probed by the 8250 driver; absent is normal
    let quiet = if port = 0x2E || port = 0x2F || port = 0x4E || port = 0x4F then 1 else 0
    if n < 32 && quiet = 0 then
        kWr64 vm ((VM_IOLOG) * 1<bytes>) (int64 (n + 1))
        putS (if isIn = 1 then "[HV] io in " else "[HV] io out ")
        putx port
        nl ()

let private vmVirtioPciPresent (vm: KPtr) (slot: int) =
    slot >= 0 && slot < VIRTIO_NSLOTS && kRd64 (vioSlot vm slot) (VIO_DEVID * 1<bytes>) <> 0L

let private vmResetPciFunction (vm: KPtr) (slot: int) =
    let reset =
        if slot = 6 then
            HvXhci.xhciReset vm
            true
        elif vmVirtioPciPresent vm slot then vPciVirtioDeviceReset vm slot
        else true
    if reset then pciResetEndpoint vm slot
    reset

let private hvPciConfigWrite (vm: KPtr) (slot: int) (off: int) (size: int) (value: int64) =
    if slot >= 0 then
        let old = pciCommand vm slot
        let reset = pciBridgeInReset vm
        if pciConfigWrite vm slot off size value then
            // ECAM and CONFIG_DATA writes are acknowledged, not posted. Do
            // not return the vCPU to Linux until this function has retired.
            if not (vmResetPciFunction vm slot) then kWr64 vm (VM_STATE * 1<bytes>) 3L
        elif not reset && pciBridgeInReset vm then
            let mutable child = 0
            while child < PCI_SLOTS do
                if pciBehindBridge vm child && not (vmResetPciFunction vm child) then
                    kWr64 vm (VM_STATE * 1<bytes>) 3L
                child <- child + 1
        elif vmVirtioPciPresent vm slot then
            let command = pciCommand vm slot
            if command <> old then vPciVirtioCommand vm slot old command
            elif off >= 0x50 && off < 0x68 then vPciVirtioSyncIntx vm slot

let hvIoRead (vm: KPtr) (port: int) (size: int) : int64 =
    if port >= 0x3F8 && port <= 0x3FF then int64 (vUartRead vm (port - 0x3F8))
    elif (port >= 0x40 && port <= 0x43) || port = 0x61 then int64 (vPitRead vm port)
    elif port = 0x21 then int64 (int (kRd64 vm ((VM_PICMASK) * 1<bytes>)) &&& 0xFF)
    elif port = 0xA1 then int64 ((int (kRd64 vm ((VM_PICMASK) * 1<bytes>)) >>> 8) &&& 0xFF)
    elif port = 0x20 || port = 0xA0 then 0L
    elif port = 0x71 then
        if hvAcpiEnabled (vmAcpi vm) then hvSizeMask size else int64 (vCmosRead vm)
    elif port = 0x70 then
        if hvAcpiEnabled (vmAcpi vm) then hvSizeMask size else kRd64 vm (VM_CMOSIDX * 1<bytes>)
    elif port = 0x60 || port = 0x64 then 0xFFL
    elif hvAcpiPmPort port && hvAcpiEnabled (vmAcpi vm) then
        if hvAcpiTimerPort port size then
            hvAcpiTimerRead port size (vmHz vm) (vmClockNow vm - kRd64 vm (VM_BOOTTSC * 1<bytes>))
        else hvAcpiPmRead (vmAcpi vm) port size
    elif port >= 0x2F8 && port <= 0x2FF then 0xFFL          // no COM2-4
    elif port >= 0x3E8 && port <= 0x3EF then 0xFFL
    elif port >= 0x2E8 && port <= 0x2EF then 0xFFL
    elif port >= 0xCFC && port <= 0xCFF then
        let struct (slot, off) = pciPioTarget vm port size
        pciConfigRead vm slot off size
    elif pciPioPort port then pciPioAddressRead vm port size
    elif port = 0x80 || port = 0xED then 0xFFL
    else
        vmLogIo vm port 1
        hvSizeMask size

let hvIoWrite (vm: KPtr) (port: int) (size: int) (x: int) =
    if port >= 0x3F8 && port <= 0x3FF then vUartWrite vm (port - 0x3F8) x
    elif (port >= 0x40 && port <= 0x43) || port = 0x61 then vPitWrite vm port x
    elif port = 0x21 then kWr64 vm ((VM_PICMASK) * 1<bytes>) (int64 ((int (kRd64 vm ((VM_PICMASK) * 1<bytes>)) &&& 0xFF00) ||| (x &&& 0xFF)))
    elif port = 0xA1 then kWr64 vm ((VM_PICMASK) * 1<bytes>) (int64 ((int (kRd64 vm ((VM_PICMASK) * 1<bytes>)) &&& 0xFF) ||| ((x &&& 0xFF) <<< 8)))
    elif port = 0x20 || port = 0xA0 then ()
    elif port = 0x70 then
        if not (hvAcpiEnabled (vmAcpi vm)) then kWr64 vm (VM_CMOSIDX * 1<bytes>) (int64 (x &&& 0xFF))
    elif port = 0x71 then ()
    elif port = 0x64 then
        if x &&& 0xFF = 0xFE then
            putS "[HV] guest reset (i8042)\n"
            kWr64 vm ((VM_STATE) * 1<bytes>) (int64 2)
    elif hvAcpiPmPort port && hvAcpiEnabled (vmAcpi vm) then
        let poweroff = kRd64 vm (VM_STATE * 1<bytes>) = 0L && hvAcpiPmWrite (vmAcpi vm) port size x
        vmAcpiUpdateSci vm
        if poweroff then
            hvConsoleLineFlush vm
            putS "[HV] guest entered ACPI S5 (power off)\n"
            kWr64 vm (VM_STATE * 1<bytes>) 1L
    elif port = HV_ACPI_RESET && size = 1 then
        if x &&& 4 <> 0 then
            putS "[HV] guest reset (0xCF9)\n"
            kWr64 vm ((VM_STATE) * 1<bytes>) (int64 2)
    elif port = 0x92 then
        if x &&& 1 <> 0 then kWr64 vm ((VM_STATE) * 1<bytes>) (int64 2)
    elif port = 0x80 || port = 0xED || port = 0x60 then ()
    elif port >= 0xCFC && port <= 0xCFF then
        let struct (slot, off) = pciPioTarget vm port size
        hvPciConfigWrite vm slot off size (int64 x)
    elif pciPioPort port then pciPioAddressWrite vm port size (int64 x)
    elif port >= 0x2E8 && port <= 0x2FF then ()
    elif port >= 0x3E8 && port <= 0x3EF then ()
    else vmLogIo vm port 0

// ---- vCPU proc side: device accesses become requests to the VMM proc ----
// Scoped request: +0 kind (1 port I/O, 2 MMIO), +8 port/gpa, +16 size,
// +24 value, +32 write, +48 guest RIP, +56 result. The up ring identifies
// the caller and its fixed reply channel; the message supplies neither.
// Posted requests are released by the VMM. Reads and acknowledged writes
// wait for the same message handle to come back on the vCPU's ring.
let HVR_PIO = 1
let HVR_MMIO = 2
let HVR_UARTACK = 4           // posted: the guest read IIR = THRE (the VMM clears it, as a real read would)
let HVR_UART_CONFIG = 5       // acknowledged write on a shared UART, including THR
let HV_WRITE_FENCED = 2

let hvVcpuRequest (vs: KPtr) (v: KPtr) (kind: int) (addr: int64) (size: int) (isW: int) (value: int64) : int64 =
    let ring = int (kRd64 v (VX_RING * 1<bytes>))
    let mutable m = msgAllocScoped 64
    // Don't lose the reset fence, a retained kick, or an ordered UART
    // control write when the message pool is temporarily exhausted.
    if m = 0 && (kind = HVR_MMIO || kind = HVR_UART_CONFIG ||
                 (kind = HVR_PIO && hvVcpuPciProfile vs && pciPioPort (int addr))) then
        hvVcpuPut v
        let command = RingReadable ring
        while m = 0 && kRd64 vs (VM_STOPPING * 1<bytes>) = 0L do
            let generation = msgGeneration ()
            m <- msgAllocScoped 64
            if m = 0 then
                syncUntil (Choose(command, MessagesChanged generation)) deadlineNever |> ignore
                let x = ringTryRead ring
                if x = RING_CLOSED then kWr64 vs (VM_STOPPING * 1<bytes>) 2L
                elif x <> NOT_READY then hvVcpuOnMsg vs v x
        hvVcpuReload v
    if m = 0 then hvSizeMask size
    else
        msgWriteI64 m 0 kind
        kWr64 (msgPayloadK m) ((8) * 1<bytes>) addr
        msgWriteI64 m 16 size
        kWr64 (msgPayloadK m) ((24) * 1<bytes>) value
        msgWriteI64 m 32 isW
        kWr64 (msgPayloadK m) ((48) * 1<bytes>) (hvRip v)
        kWr64 (msgPayloadK m) ((56) * 1<bytes>) (hvSizeMask size)
        if not (hvVcpuSubmit vs v (hvRingPack m)) then hvSizeMask size
        elif isW = 1 then 0L
        else
            hvVcpuPut v
            let t0 = int64 (cycles ())
            let reply = Recv ring
            let deadline = deadlineInMs 5000L<ms>
            let mutable x = syncUntil reply deadline
            while hvRingUnpack x <> m && x <> NOT_READY && x <> RING_CLOSED do
                hvVcpuOnMsg vs v x
                x <- syncUntil reply deadline
            let hz = vmHz vs
            if int64 (cycles ()) - t0 > hz then
                putS "[HV] vcpu "
                putd (int (kRd64 v ((VC_ID) * 1<bytes>)))
                putS " waited "
                putd (int ((int64 (cycles ()) - t0) / (hz / 1000L)))
                putS " ms for the VMM: kind "
                putd kind
                putS " addr "
                putxL addr
                nl ()
            let r =
                if hvRingUnpack x = m then
                    let value = kRd64 (msgPayloadK m) 56<bytes>
                    msgRelease m
                    value
                else
                    kWr64 vs (VM_STOPPING * 1<bytes>) 2L
                    hvSizeMask size
            hvVcpuReload v
            r

// COM1 register shadow in the vCPU's private block. With one vCPU only
// RBR reads need the VMM's answer (writes are posted to the VMM):
// LSR (the console's per-character poll), IIR, IER, LCR, MCR, MSR, SCR and
// the divisor come from the shadow (a THRE IIR read is posted as an ack).
// With several vCPUs a shadow would go stale when another vCPU writes, so
// only LSR is local there (THRE/TEMT always set; DR comes from the VMM's
// HVM_UART broadcasts, which reach every vCPU). -1 = not local.
let hvUartLocalRead (vs: KPtr) (off: int) : int =
    let u = kAdd vs ((VM_UART) * 1<bytes>)
    if off = 5 then (if kRd64 u 64<bytes> >= 0L then 0x61 else 0x60)
    elif kRd64 vs (VM_NVCPU * 1<bytes>) > 1L then -1
    elif off = 0 then (if kRd64 u 8<bytes> &&& 0x80L <> 0L then int (kRd64 u 32<bytes>) else -1)
    elif off = 1 then (if kRd64 u 8<bytes> &&& 0x80L <> 0L then int (kRd64 u 40<bytes>) else int (kRd64 u 0<bytes>))
    elif off = 2 then
        // IIR from the shadow (same rules as vUartIir)
        let ier = int (kRd64 u ((0) * 1<bytes>))
        let fifo = if int (kRd64 u ((48) * 1<bytes>)) &&& 1 <> 0 then 0xC0 else 0
        if ier &&& 1 <> 0 && kRd64 u 64<bytes> >= 0L then 0x04 ||| fifo
        elif ier &&& 2 <> 0 && int (kRd64 u ((56) * 1<bytes>)) = 1 then 0x02 ||| fifo
        else 0x01 ||| fifo
    elif off = 3 then int (kRd64 u ((8) * 1<bytes>))
    elif off = 4 then int (kRd64 u ((16) * 1<bytes>))
    elif off = 6 then
        let mcr = int (kRd64 u ((16) * 1<bytes>))
        if mcr &&& 0x10 <> 0 then
            ((mcr &&& 1) <<< 5) ||| ((mcr &&& 2) <<< 3) ||| ((mcr &&& 4) <<< 4) ||| ((mcr &&& 8) <<< 4)
        else 0xB0
    else int (kRd64 u ((24) * 1<bytes>))

let hvUartLocalWrite (vs: KPtr) (off: int) (value: int) =
    let u = kAdd vs ((VM_UART) * 1<bytes>)
    let x = value &&& 0xFF
    let dlab = (int (kRd64 u ((8) * 1<bytes>)) >>> 7) &&& 1
    if off = 0 then (if dlab = 1 then kWr64 u ((32) * 1<bytes>) (int64 x) else kWr64 u ((56) * 1<bytes>) (int64 1))
    elif off = 1 then
        if dlab = 1 then kWr64 u ((40) * 1<bytes>) (int64 x)
        else
            if x &&& 2 <> 0 && int (kRd64 u ((0) * 1<bytes>)) &&& 2 = 0 then kWr64 u ((56) * 1<bytes>) (int64 1)
            kWr64 u ((0) * 1<bytes>) (int64 (x &&& 0x0F))
    elif off = 2 then kWr64 u ((48) * 1<bytes>) (int64 x)
    elif off = 3 then kWr64 u ((8) * 1<bytes>) (int64 x)
    elif off = 4 then kWr64 u ((16) * 1<bytes>) (int64 (x &&& 0x1F))
    elif off = 7 then kWr64 u ((24) * 1<bytes>) (int64 x)

// Ports whose reads are constants (no device behind them): answered by the
// vCPU itself. Linux's i8042 reset path polls 0x64 up to 64K times.
// -1 = not constant (a 4-byte all-ones read is 0xFFFFFFFF, not -1).
let hvIoLocalConst (port: int) (size: int) : int64 =
    if port = 0x60 || port = 0x64 || port = 0x80 || port = 0xED then 0xFFL
    elif (port >= 0x2F8 && port <= 0x2FF) || (port >= 0x3E8 && port <= 0x3EF) || (port >= 0x2E8 && port <= 0x2EF) then 0xFFL
    elif port = 0x20 || port = 0xA0 then 0L
    elif pciPioPort port then hvSizeMask size
    else -1L

let hvHandleIo (vm: KPtr) (v: KPtr) =
    let port = int (kRd64 v ((VC_Q1) * 1<bytes>))
    let q = int (kRd64 v ((VC_Q2) * 1<bytes>))
    let size = q &&& 0xFF
    let isIn = (q >>> 8) &&& 1
    let str = (q >>> 9) &&& 1
    if str = 1 then
        vmLogIo vm port isIn
        hvSkip v
    elif hvIsNative v && not (port >= 0x3F8 && port <= 0x3FF && size = 1) then
        // COM1 is the only port device of a native guest. Nothing else may
        // reach the VMM's platform devices: reads float, writes are dropped.
        if isIn = 1 then
            vmLogIo vm port 1
            let m = hvSizeMask size
            hvSetGpr v GR_RAX (if size = 4 then m else hvGpr v GR_RAX ||| m)
        elif port = HV_NATIVE_PORT && size = 1 && hvGpr v GR_RAX &&& 0xFFL = HV_NATIVE_OK then
            kWr32 v VX_NATIVE (HV_NATIVE_XAPIC ||| HV_NATIVE_MARKED)
        else vmLogIo vm port 0
        hvSkip v
    else
        let uoff = port - 0x3F8
        let isUart = if uoff >= 0 && uoff < 8 && size = 1 then 1 else 0
        let local =
            if isUart = 1 && isIn = 1 then int64 (hvUartLocalRead vm uoff)
            elif isIn = 1 && not (pciPioPort port && hvVcpuPciProfile vm) then hvIoLocalConst port size
            else -1L
        // a THRE IIR read acknowledges the interrupt: clear it here and post it
        if isUart = 1 && isIn = 1 && uoff = 2 && local &&& 0x0FL = 0x02L then
            kWr64 vm (((VM_UART + 56)) * 1<bytes>) (int64 0)
            hvUartTxFlush vm v
            let _ = hvVcpuRequest vm v HVR_UARTACK 0L 1 1 0L
            ()
        if isIn = 1 then
            if local < 0L then hvUartTxFlush vm v
            let r = if local >= 0L then local else hvVcpuRequest vm v HVR_PIO (int64 port) size 0 0L
            let m = hvSizeMask size
            let old = hvGpr v GR_RAX
            let nv = if size = 4 then r &&& 0xFFFFFFFFL else (old &&& ~~~m) ||| (r &&& m)
            hvSetGpr v GR_RAX nv
        elif isUart = 1 then
            let value = int (hvGpr v GR_RAX &&& 0xFFL)
            let single = kRd64 vm (VM_NVCPU * 1<bytes>) = 1L
            if single then
                hvUartLocalWrite vm uoff value
                if uoff = 0 then hvUartTxAppend vm v value
                else
                    hvUartTxFlush vm v
                    hvVcpuSend vm v (HVM_UART_WRITE ||| (uoff <<< 8) ||| value)
            else
                // Linux can move a tty drain between CPUs at any byte.
                // A partial local packet or two independent posted rings
                // would outlive the guest's port lock and reorder bytes.
                hvVcpuRequest vm v HVR_UART_CONFIG (int64 uoff) 1 0 (int64 value) |> ignore
        else
            hvUartTxFlush vm v
            // CONFIG_ADDRESS and CONFIG_DATA are ordered under a guest lock.
            // A posted write could race the next owner of that lock.
            let how = if pciPioPort port && hvVcpuPciProfile vm then HV_WRITE_FENCED else 1
            let _ = hvVcpuRequest vm v HVR_PIO (int64 port) size how (hvGpr v GR_RAX &&& hvSizeMask size)
            ()
        hvSkip v

// ============================================================================
// MMIO (nested page faults on unmapped GPAs)
// ============================================================================

let VIRTIO_MMIO_GPA = VIRTIO_MMIO_BASE
let VIRTIO_SLOTS = VIRTIO_NSLOTS
let VIRTIO_MMIO_END = VIRTIO_MMIO_GPA + int64 (VIRTIO_SLOTS * 0x1000)

let vmLogMmio (vm: KPtr) (gpa: int64) (isWrite: int) (value: int64) (rip: int64) =
    let n = int (kRd64 vm ((VM_MMIOLOG) * 1<bytes>))
    if n < 64 then
        kWr64 vm ((VM_MMIOLOG) * 1<bytes>) (int64 (n + 1))
        putS (if isWrite = 1 then "[HV] mmio W " else "[HV] mmio R ")
        putxL gpa
        putS " = "
        putxL value
        putS " rip="
        putxL rip
        nl ()

// x2APIC is enabled from reset, so xAPIC MMIO reads as all ones (as on
// hardware once EXTD is set); IOAPIC and virtio-mmio are real devices.
let hvMmioIsDev (pci: bool) (gpa: int64) =
    if (gpa &&& ~~~0xFFFL) = IOAPIC_GPA then 1
    elif pci then if pciEcamAddress gpa || pciBarAddress gpa then 1 else 0
    elif gpa >= VIRTIO_MMIO_GPA && gpa < VIRTIO_MMIO_END then 1
    else 0

let private hvPciBarRead (vm: KPtr) (gpa: int64) (size: int) =
    let struct (slot, off) = pciBarTarget vm gpa size
    if slot < 0 then hvSizeMask size
    elif hvMsixBarOwns vm slot off size then hvMsixBarRead vm slot off size
    elif hvMsiMode vm slot = 2 && off >= 0x8000 && off < 0xA000 then hvSizeMask size
    elif slot = 6 then HvXhci.xhciRead vm off size
    else vPciVirtioRead vm slot off size

let private hvPciBarWrite (vm: KPtr) (gpa: int64) (size: int) (value: int64) =
    let struct (slot, off) = pciBarTarget vm gpa size
    if slot < 0 then ()
    elif hvMsixBarOwns vm slot off size then hvMsixBarWrite vm slot off size value
    elif hvMsiMode vm slot = 2 && off >= 0x8000 && off < 0xA000 then ()
    elif slot = 6 then HvXhci.xhciWrite vm off size value
    else vPciVirtioWrite vm slot off size value

// VMM proc: device MMIO
let hvMmioRead (vm: KPtr) (gpa: int64) (size: int) (rip: int64) : int64 =
    let page = gpa &&& ~~~0xFFFL
    if page = IOAPIC_GPA then vIoapicRead vm (int (gpa &&& 0xFFL))
    elif pciEnabled vm && pciEcamAddress gpa then
        let struct (slot, off) = pciEcamTarget vm gpa size
        pciConfigRead vm slot off size
    elif pciEnabled vm && pciBarAddress gpa then hvPciBarRead vm gpa size
    elif not (pciEnabled vm) && gpa >= VIRTIO_MMIO_GPA && gpa < VIRTIO_MMIO_END then
        vioMmioReadSized vm (int ((gpa - VIRTIO_MMIO_GPA) >>> 12)) (int (gpa &&& 0xFFFL)) size
    else
        vmLogMmio vm gpa 0 0L rip
        hvSizeMask size

let hvMmioWrite (vm: KPtr) (gpa: int64) (size: int) (x: int64) (rip: int64) =
    let page = gpa &&& ~~~0xFFFL
    if hvFbContains vm gpa then hvFbAllowWrites vm
    elif hvRamRange (kRd64 vm (VM_RAMSIZE * 1<bytes>)) gpa 1L<bytes> then hvDemandZeroRam vm gpa
    elif page = IOAPIC_GPA then vIoapicWrite vm (int (gpa &&& 0xFFL)) x
    elif pciEnabled vm && pciEcamAddress gpa then
        let struct (slot, off) = pciEcamTarget vm gpa size
        hvPciConfigWrite vm slot off size x
    elif pciEnabled vm && pciBarAddress gpa then hvPciBarWrite vm gpa size x
    elif not (pciEnabled vm) && gpa >= VIRTIO_MMIO_GPA && gpa < VIRTIO_MMIO_END then
        vioMmioWrite vm (int ((gpa - VIRTIO_MMIO_GPA) >>> 12)) (int (gpa &&& 0xFFFL)) x
    else vmLogMmio vm gpa 1 x rip

// TEST dword [mem], imm32 (F7 /0): the idle wake stub polls the ICR with it
// (os/stubs.fs), and hvDecodeMmio has no form for it. Returns struct (length,
// immediate), length 0 for any other instruction.
let private hvDecodeTest32 (vm: KPtr) (v: KPtr) : struct (int * int64) =
    let rip = hvRip v
    let first = hvGuestByte vm v rip
    let start = if first >= 0x40 && first <= 0x47 then 1 else 0   // REX without W
    let modrm = hvGuestByte vm v (rip + int64 (start + 1))
    let md = modrm >>> 6
    let rm = modrm &&& 7
    if hvCsL v <> 1 || hvGuestByte vm v (rip + int64 start) <> 0xF7 || modrm < 0 ||
       md = 3 || modrm &&& 0x38 <> 0 then struct (0, 0L)
    else
        let mutable pos = start + 2
        let mutable disp = if md = 1 then 1 elif md = 2 || rm = 5 then 4 else 0
        if rm = 4 then
            let sib = hvGuestByte vm v (rip + int64 pos)
            pos <- pos + 1
            if md = 0 && sib &&& 7 = 5 then disp <- 4
        pos <- pos + disp
        let mutable imm = 0L
        let mutable ok = true
        for k = 0 to 3 do
            let b = hvGuestByte vm v (rip + int64 (pos + k))
            if b < 0 then ok <- false
            imm <- imm ||| (int64 (b &&& 0xFF) <<< (8 * k))
        if ok then struct (pos + 4, imm) else struct (0, 0L)

// TEST clears CF and OF and sets PF, ZF and SF from the 32-bit result.
let private hvSetTestFlags (v: KPtr) (result: int64) =
    let mutable ones = 0
    for k = 0 to 7 do ones <- ones + int ((result >>> k) &&& 1L)
    let pf = if ones &&& 1 = 0 then 0x04L else 0L
    let zf = if result = 0L then 0x40L else 0L
    let sf = if result &&& 0x80000000L <> 0L then 0x80L else 0L
    hvSetRflags v ((hvRflags v &&& ~~~0x8C5L) ||| pf ||| zf ||| sf)

// A native guest's only trapped MMIO is its xAPIC page, served right here.
// Anything else is a wild access or a write to the read-only half of the link,
// and never reaches a device. Returns 0 to stop the guest.
let private hvNativeMmio (vm: KPtr) (v: KPtr) (gpa: int64) : int =
    let la = vmLapic vm (int (kRd64 v (VC_ID * 1<bytes>)))
    let isLapic = (gpa &&& ~~~0xFFFL) = 0xFEE00000L
    let reg = if isLapic && gpa &&& 0xFL = 0L then int ((gpa &&& 0xFFFL) >>> 4) else -1
    let fetch = kRd64 v (VC_Q2 * 1<bytes>) &&& 2L <> 0L
    let d = if reg < 0 || fetch then -1 else hvDecodeMmio vm v
    let isW = d <> -1 && (d >>> 12) &&& 1 = 1
    // An interrupt can arrive between the completion marker and CLI. Its
    // handler reads the ID and signals EOI. Any other access cancels the marker.
    if not (reg = 0x02 && not isW) && not (reg = 0x0B && isW) then kWr32 v VX_NATIVE HV_NATIVE_XAPIC
    let mutable len = 0
    if d <> -1 then
        if (d >>> 8) &&& 15 = 4 then
            if isW then
                if hvXapicWrite vm v la reg (hvMmioWriteValue vm v d) = 1 then len <- (d >>> 16) &&& 0xFF
            else
                let value = hvXapicRead vm la reg
                if value >= 0L then
                    hvMmioReadComplete v d value
                    len <- (d >>> 16) &&& 0xFF
    elif reg >= 0 && not fetch then
        let struct (n, imm) = hvDecodeTest32 vm v
        let value = if n > 0 then hvXapicRead vm la reg else -1L
        if value >= 0L then
            hvSetTestFlags v (value &&& imm)
            len <- n
    if len > 0 then
        hvSetRip v (hvRip v + int64 len)
        1
    else
        putS "[HV] native guest: invalid MMIO gpa="
        putxL gpa
        putS " rip="
        putxL (hvRip v)
        nl ()
        0

// vCPU proc: decode the faulting instruction here (guest registers are
// ours), then send device accesses to the VMM proc. x2APIC is enabled from
// reset, so other unmapped MMIO (xAPIC page included) reads as all ones.
// Returns 1 if emulated, 0 if the instruction could not be decoded.
let hvHandleNpf (vm: KPtr) (v: KPtr) : int =
    let gpa = kRd64 v ((VC_Q1) * 1<bytes>)
    let d = hvDecodeMmio vm v
    if d = -1 then
        putS "[HV] MMIO decode failed gpa="
        putxL gpa
        putS " rip="
        putxL (hvRip v)
        nl ()
        0
    else
        let sz = (d >>> 8) &&& 15
        let isW = (d >>> 12) &&& 1
        let len = (d >>> 16) &&& 0xFF
        let pci = hvVcpuPciProfile vm
        let dev = hvMmioIsDev pci gpa
        if isW = 1 then
            let x = hvMmioWriteValue vm v d
            if dev = 1 then
                // Queue disable and reset retire guest buffers before the
                // instruction returns; other writes stay posted.
                let off = gpa &&& 0xFFFL
                let fenced =
                    if pci then pciEcamAddress gpa || pciBarAddress gpa
                    else
                        gpa >= VIRTIO_MMIO_GPA && gpa < VIRTIO_MMIO_END &&
                        ((off = 0x044L && x &&& 1L = 0L) || (off = 0x070L && x &&& hvM32 = 0L))
                let _ = hvVcpuRequest vm v HVR_MMIO gpa sz (if fenced then HV_WRITE_FENCED else 1) x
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

let vmInputReady (vm: KPtr) =
    kRd64 vm (VM_UART * 1<bytes>) &&& 1L <> 0L &&
    kRd64 vm ((VM_UART + 64) * 1<bytes>) < 0L

// VMM proc: PIT and scripted console input
let vmTick (vm: KPtr) media =
    if not (vmClockFrozen vm) then
        let now = vmClockNow vm
        let _ = vPitTick vm now
        let flags = kRd64 vm (VM_FLAGS * 1<bytes>)
        if flags &&& (VM_PROMPT ||| VM_SYNC_ACK) <> 0L && vmInputReady vm then
            if flags &&& VM_SYNC_ACK <> 0L then
                // A drain acknowledgment is independent of the shell script.
                let _ = vUartRx vm 10
                kWr64 vm (VM_FLAGS * 1<bytes>) (flags &&& ~~~VM_SYNC_ACK)
            else
                let pos = kRd64 vm (VM_INPUTPOS * 1<bytes>)
                if pos < kRd64 vm (VM_INPUTLEN * 1<bytes>) && now >= kRd64 vm (VM_INPUTNEXT * 1<bytes>) then
                    let ch = hvBootInputByte media (int pos * 1<bytes>)
                    let _ = vUartRx vm ch
                    if ch = 10 || ch = 13 then kWr64 vm (VM_FLAGS * 1<bytes>) (flags &&& ~~~VM_PROMPT)
                    kWr64 vm (VM_INPUTPOS * 1<bytes>) (pos + 1L)
                    kWr64 vm (VM_INPUTNEXT * 1<bytes>) (now + vmHz vm / 1000L)

// VMM proc: earliest PIT / input deadline (0 = none)
let vmNextDeadline (vm: KPtr) : int64 =
    if vmClockFrozen vm then 0L
    else
        let p = kRd64 (vPitCh vm 0) 48<bytes>
        if kRd64 vm (VM_FLAGS * 1<bytes>) &&& VM_PROMPT <> 0L &&
           vmInputReady vm && kRd64 vm (VM_INPUTPOS * 1<bytes>) < kRd64 vm (VM_INPUTLEN * 1<bytes>) then
            let t = kRd64 vm (VM_INPUTNEXT * 1<bytes>)
            if t = 0L then vmClockNow vm
            elif p = 0L || t < p then t else p
        else p

// vCPU proc: deliver the highest pending LAPIC vector, or ask for a window
let vmInjectPending (vm: KPtr) (v: KPtr) =
    let la = vmLapic vm (int (kRd64 v (VC_ID * 1<bytes>)))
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
    let dst = vmHost vm (int64 HV_TEST_GPA)
    let mutable i = hvStubOff_hv_tguest
    while i < hvStubOff_hv_end do
        kWr8 dst ((i - hvStubOff_hv_tguest) * 1<bytes>) hvStubBytes.[i]
        i <- i + 1
    vmBuildBootTables vm

let vmEntryRegs (v: KPtr) (mode: int) =
    if mode = 1 then hvSetupLongMode v (int64 HV_TEST_GPA) 0x80000L (int64 HV_PML4_GPA) (int64 HV_GDT_GPA)
    elif mode = HV_MODE_NATIVE then
        // vmResetVcpu cleared every GPR, including RBP. Interrupts are off.
        hvSetupLongMode v (int64 HV_NATIVE_GPA) 0x80000L (int64 HV_PML4_GPA) (int64 HV_GDT_GPA)
        // Compiled SysV code uses SSE from its first instruction: PAE plus
        // OSFXSR and OSXMMEXCPT.
        hvSetCr4 v 0x620L
        // vmResetVcpu cleared this too. Every other mode keeps the x2APIC.
        kWr32 v VX_NATIVE HV_NATIVE_XAPIC
        // The entry stubs switch FPU state under the guest's XCR0. With only
        // x87 enabled every exit would replace the guest's XMM registers.
        if kRd64 v (VC_HXCR0 * 1<bytes>) <> 0L then hvSetXcr0 v 3L
    else
        hvSetupLongMode v (int64 (HV_KERNEL_GPA + 0x200)) 0x8F000L (int64 HV_PML4_GPA) (int64 HV_GDT_GPA)
        hvSetGpr v GR_RSI (int64 HV_BOOTP_GPA)

let vmPutStrAt (h: KPtr) (s: string) : int = vmPutStrAtRaw h s

let vmE820 (bp: KPtr) (idx: int) (bse: int64) (size: int64) (typ: int) =
    let e = kAdd bp ((0x2D0 + idx * 20) * 1<bytes>)
    kWr64 e 0<bytes> bse
    kWr64 e 8<bytes> size
    kWr32 e 16<bytes> typ

// Linux x86 64-bit boot protocol. Returns 1 on success.
let vmLoadLinux (vm: KPtr) (boot: HvBootInput) : int =
    let media = boot.Media
    let ksize = int (hvBootFileSize media HvBootFile.Kernel)
    let bp = vmHost vm (int64 HV_BOOTP_GPA)
    kZero bp 4096<bytes>
    let hdr = vmHost vm 0x30000L
    let hdrSize = min ksize 4096
    let hdrOk = hdrSize >= 0x264 && hvBootCopy media HvBootFile.Kernel 0<bytes> hdr (hdrSize * 1<bytes>)
    let setupSects0 = kRd8 hdr 0x1F1<bytes>
    let setupSects = if setupSects0 = 0 then 4 else setupSects0
    let setupBytes = (setupSects + 1) * 512
    let magic = kRd32 hdr 0x202<bytes>
    let ver = kRd16 hdr 0x206<bytes>
    let xlf = kRd16 hdr 0x236<bytes>
    let hdrEnd = 0x202 + kRd8 hdr 0x201<bytes>
    if not hdrOk || hdrEnd > hdrSize || magic <> 0x53726448 || ver < 0x20C || xlf &&& 1 = 0 then
        putS "[HV] not a 64-bit bzImage (protocol "
        putx ver
        putS ")\n"
        0
    else
    let mutable i = 0x1F1
    while i < hdrEnd do
        kWr8 bp (i * 1<bytes>) (kRd8 hdr (i * 1<bytes>))
        i <- i + 1
    // protected-mode kernel at 16 MiB
    let pmSize = if ksize > setupBytes then ksize - setupBytes else -1
    let ram = kRd64 vm (VM_RAMSIZE * 1<bytes>)
    let lowEnd = hvLowRamEnd ram
    let initSize = int64 (kRd32 hdr 0x260<bytes>) &&& 0xFFFFFFFFL
    let kernelEnd = int64 HV_KERNEL_GPA + max (int64 pmSize) initSize
    let ok =
        pmSize > 0 && kernelEnd <= lowEnd &&
        vmBootCopy vm media HvBootFile.Kernel (setupBytes * 1<bytes>) (pmSize * 1<bytes>) (int64 HV_KERNEL_GPA)
    if not ok then
        putS "[HV] kernel read failed\n"
        0
    else
    putS "[HV] kernel "
    putd pmSize
    putS " bytes at 16M, protocol "
    putx ver
    putS " init_size "
    putx (kRd32 hdr 0x260<bytes>)
    nl ()
    // The 32-bit initrd boot fields use low RAM, below initrd_addr_max.
    let isize = hvBootFileSize media HvBootFile.Initrd
    let mutable initrdOk = true
    if isize > 0<bytes> then
        let maxA = int64 (kRd32 hdr 0x22C<bytes>) &&& 0xFFFFFFFFL
        let top = min lowEnd (maxA + 1L)
        let at = (top - int64 isize - 4096L) &&& ~~~0xFFFL
        if at >= kernelEnd && vmBootCopy vm media HvBootFile.Initrd 0<bytes> isize at then
            kWr32 bp 0x218<bytes> (int at)
            kWr32 bp 0x21C<bytes> (int isize)
            putS "[HV] initrd "
            putd (int isize)
            putS " bytes at "
            putxL at
            nl ()
        else
            putS "[HV] initrd read failed\n"
            initrdOk <- false
    // command line
    let cl = vmHost vm (int64 HV_CMDLINE_GPA)
    kZero cl 4096<bytes>
    let acpi = vmAcpi vm
    let pciProfile = hvAcpiEnabled acpi
    let mutable n = vmPutStrAt cl "console=ttyS0,115200 earlyprintk=serial,ttyS0,115200 nokaslr no_timer_check tsc=reliable rdinit=/init panic=-1 i8042.noaux i8042.nokbd"
    if not pciProfile then
        n <- n + vmPutStrAt (kAdd cl (n * 1<bytes>)) " acpi=off pci=off"
    let fbMode = hvFbMode vm
    // A serial-only guest may never print to a VT. Activate simpledrm's
    // fbdev scanout even then, rather than leaving /dev/fb0 in shadow RAM.
    if fbMode <> 0 then
        n <- n + vmPutStrAt (kAdd cl (n * 1<bytes>)) " fbcon=nodefer"
    if not pciProfile then
        n <- n + vioCmdline vm (kAdd cl (n * 1<bytes>))
    // hvboot=N: which boot this is (1 = first; a guest reboot reloads with N+1)
    n <- n + vmPutStrAt (kAdd cl (n * 1<bytes>)) " hvboot="
    let bt = int (kRd64 vm (VM_BOOTS * 1<bytes>))
    if bt >= 10 then
        kWr8 cl (n * 1<bytes>) (48 + (bt / 10) % 10)
        n <- n + 1
    kWr8 cl (n * 1<bytes>) (48 + bt % 10)
    n <- n + 1
    if boot.LinuxSession && hvLinuxTransport boot then
        n <- n + vmPutStrAt (kAdd cl (n * 1<bytes>)) (hvLinuxSessionArgs boot)
        if boot.LinuxX11 then n <- n + vmPutStrAt (kAdd cl (n * 1<bytes>)) " rbt.x11=1"
    let clen = hvBootFileSize media HvBootFile.Cmdline
    let cmdlineOk =
        clen = 0<bytes> || hvBootCopy media HvBootFile.Cmdline 0<bytes> (kAdd cl ((n + 1) * 1<bytes>)) clen
    if cmdlineOk && clen > 0<bytes> then
        kWr8 cl (n * 1<bytes>) 32
        n <- n + 1 + int clen
        // Drop trailing newlines / NULs.
        while n > 0 && (kRd8 cl ((n - 1) * 1<bytes>) = 10 || kRd8 cl ((n - 1) * 1<bytes>) = 0) do
            n <- n - 1
        kWr8 cl (n * 1<bytes>) 0
    kWr32 bp 0x228<bytes> HV_CMDLINE_GPA
    kWr8 bp 0x210<bytes> 0xFF
    kWr8 bp 0x211<bytes> (kRd8 bp 0x211<bytes> ||| 0x80)
    kWr16 bp 0x224<bytes> 0xFE00
    // e820
    vmE820 bp 0 0L 0x9FC00L 1
    vmE820 bp 1 0x9FC00L 0x400L 2
    vmE820 bp 2 0xF0000L 0x10000L 2
    vmE820 bp 3 0x100000L (lowEnd - 0x100000L) 1
    let mutable entries = 4
    if fbMode <> 0 then
        hvFbScreenInfo bp fbMode
        vmE820 bp entries HV_FB_GPA (int64 (int (hvFbReservedBytes fbMode))) 2
        entries <- entries + 1
    if ram > lowEnd then
        vmE820 bp entries HV_RAM_HIGH_BASE (ram - lowEnd) 1
        entries <- entries + 1
    if pciProfile then
        hvAcpiBuild (vmHost vm HV_ACPI_GPA) (vmHost vm HV_FACS_GPA) (int (kRd64 vm (VM_NVCPU * 1<bytes>))) (hvAcpiHasViot acpi)
        kWr64 bp 0x70<bytes> HV_ACPI_GPA
        vmE820 bp entries HV_ACPI_GPA 4096L 3
        vmE820 bp (entries + 1) HV_FACS_GPA 4096L 4
        vmE820 bp (entries + 2) PCI_ECAM_BASE (PCI_ECAM_END - PCI_ECAM_BASE) 2
        entries <- entries + 3
    kWr8 bp 0x1E8<bytes> entries
    if initrdOk && cmdlineOk then
        // Position lives with the VM, so scripted input continues on reboot.
        kWr64 vm (VM_INPUTLEN * 1<bytes>) (int64 (hvBootInputSize media))
        if boot.ConsoleSync then
            kWr64 vm (VM_FLAGS * 1<bytes>) (kRd64 vm (VM_FLAGS * 1<bytes>) ||| VM_SYNC_CONSOLE)
        vmBuildBootTables vm
        1
    else 0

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

let VM_NUP = 0x2B30            // up rings the VMM proc reads (vCPUs, then backends)
let VM_POWEROFF = 0x2B38       // bitmask: vCPUs that reported "off"
let VM_PARKED = 0x2B40         // bitmask: vCPUs parked
let VM_UPR = 0x2C00            // 16 x up ring
let private VM_UP_CLOSED = 0x2B48<bytes>
let private HVM_EXIT_STATS = 0x20000000
let private HV_STAT_FRAGMENT = 0x3FFFF
let HV_RING_CAP = 512          // one page per ring

let vmUp (vm: KPtr) (k: int) = int (kRd64 vm ((VM_UPR + k * 8) * 1<bytes>))

// VMM-only records, in up-ring order: vCPUs first, then backends.
let private VM_WORKERS = 0x2E00 // 16 x (spawn identity, down ring, backend slot or -1)
let private vmWorker (vm: KPtr) (k: int) = kAdd vm ((VM_WORKERS + k * 16) * 1<bytes>)

let private vmAddWorker (vm: KPtr) (identity: ProcIdentity) (up: int) (down: int) (slot: int) =
    let k = int (kRd64 vm (VM_NUP * 1<bytes>))
    let w = vmWorker vm k
    kWr64 w 0<bytes> (int64 identity)
    kWr32 w 8<bytes> down
    kWr32 w 12<bytes> slot
    kWr64 vm ((VM_UPR + k * 8) * 1<bytes>) (int64 up)
    kWr64 vm (VM_NUP * 1<bytes>) (int64 (k + 1))

let private vmWorkerChannels worker =
    let owner = currentProcIdentity ()
    let down = ringCreateBoundMessages HV_RING_CAP owner worker
    let up = if down = 0 then 0 else ringCreateBoundMessages HV_RING_CAP worker owner
    struct (down, up)

// VMM -> vCPU i, with bounded backpressure and a terminal peer failure.
let vmDown (vm: KPtr) (i: int) (x: int) =
    let r = int (kRd64 vm ((VM_VCPUS + i * 8) * 1<bytes>))
    if r <> 0 && not (hvSendBound r x) then kWr64 vm (VM_STATE * 1<bytes>) 3L

let vmDownAll (vm: KPtr) (x: int) =
    let n = int (kRd64 vm (VM_NVCPU * 1<bytes>))
    let mutable i = 0
    while i < n do
        vmDown vm i x
        i <- i + 1

// Track each successful spawn before waiting for startup. FAILED and a
// startup timeout both leave ring ownership with the teardown path.
let private vmStartBackendSized (vm: KPtr) (slot: int) (devId: int) (irq: int) (nq: int) (features: int64)
                   (name: string) (heapBytes: int64<bytes>) (wire: ProcIdentity -> 'R option) ([<HeapEntry>] entry: int * int * 'R -> unit) =
    if int (kRd64 vm (VM_NUP * 1<bytes>)) >= 16 then
        putS "[HV] backend worker table full: "
        putS name
        nl ()
        false
    else
        let mutable ring = 0
        let mutable up = 0
        let targetCpu =
            if rtOnlineCpus >= 5 then
                if name = "hv-gpu" then 4
                elif name = "hv-block" then 4
                elif name = "hv-vsock" then 0
                else 0
            else 0
        let identity =
            spawnWithEndpointWiring name targetCpu (heapSize heapBytes) 0L<bytes> (fun worker ->
                let struct (down, back) = vmWorkerChannels worker
                ring <- down
                up <- back
                if up = 0 || not (hvGuestMemBindDma vm worker slot GuestDmaDirection.GuestDmaReadWrite) then None
                else
                    match wire worker with
                    | Some root -> Some (ring, up, root)
                    | None -> None) entry
        let result =
            if identity = 0L<procidentity> then VIO_CODE_FAILED
            else
                vmAddWorker vm identity up ring slot
                vioAwaitBackend up slot VIO_CODE_READY (deadlineInMs 5000L<ms>)
        if result = VIO_CODE_READY then vioAdd vm slot devId irq nq features ring up
        if result <> VIO_CODE_READY then
            putS "[HV] backend startup failed: "
            putS name
            nl ()
        result = VIO_CODE_READY

let private vmStartBackendWired (vm: KPtr) (slot: int) (devId: int) (irq: int) (nq: int) (features: int64)
                   (name: string) (wire: ProcIdentity -> 'R option) ([<HeapEntry>] entry: int * int * 'R -> unit) =
    vmStartBackendSized vm slot devId irq nq features name 262144L<bytes> wire entry

let vmStartBackend vm slot devId irq nq features name root ([<HeapEntry>] entry: int * int * 'R -> unit) =
    vmStartBackendWired vm slot devId irq nq features name (fun _ -> Some root) entry

let HV_BLK_SECTORS = 16384  // 8 MiB RAM disk

let vmAddDesktop (vm: KPtr) (graphics: GpuPort) (width: int) (height: int) (acpiPower: bool) =
    if width < 320 || width > 1920 || height < 200 || height > 1080 then
        putS "[HV] invalid desktop dimensions\n"
        false
    elif not (gpuPortAvailable graphics) then
        putS "[HV] desktop compositor grant absent\n"
        false
    else
        let struct (keysCtl, keys, keyRx) = endpointCreate 512
        let struct (pointerCtl, pointer, pointerRx) = endpointCreate 512
        let moveInput (rx: RecvEndpoint) owner =
            let moved = endpointMoveRecv rx owner false
            if int64 moved <> 0L then Some moved else None
        let ok =
            if int64 keys = 0L || int64 pointer = 0L then false
            elif not (vmStartBackendWired vm 4 18 11 2 0L "hv-keyboard" (moveInput keyRx)
                        (fun (r, up, ev) -> hvInputProc r up 4 ev)) then false
            elif not (vmStartBackendWired vm 5 18 12 2 0L "hv-tablet" (moveInput pointerRx)
                        (fun (r, up, ev) -> hvInputProc r up 5 ev)) then false
            else
                kWr64 (vioSlot vm 4) (VIO_KIND * 1<bytes>) 1L
                kWr64 (vioSlot vm 5) (VIO_KIND * 1<bytes>) 2L
                let wire owner =
                    let port = gpuBindPort graphics owner
                    let k = endpointMoveSend keys owner false
                    let p = endpointMoveSend pointer owner false
                    if gpuPortAvailable port && int64 k <> 0L && int64 p <> 0L then Some (port, k, p, width, height, acpiPower)
                    else None
                vmStartBackendWired vm 3 16 10 2 2L "hv-gpu" wire
                    (fun (r, up, (port, k, p, w, h, power)) -> hvGpuProc r up 3 port k p w h power None)
        if ok then
            kWr32 (vioSlot vm 3) ((VIO_CFG + 8) * 1<bytes>) 1
            putS "[HV] virtio-gpu + keyboard + tablet\n"
        else
            if int64 keysCtl <> 0L then endpointRevoke keysCtl |> ignore
            if int64 pointerCtl <> 0L then endpointRevoke pointerCtl |> ignore
            gpuClosePort graphics
        ok

// A render-only GPU: no scanout, input device or compositor port. The grant's
// endpoints are both present, for a guest whose windows another worker shows, or
// both zero. They and the worker port move for good. After None the failed spawn
// destroys whatever had already moved.
let private vmAddVirglGpu (vm: KPtr) (grant: HvGpu.WorkerPort) : bool =
    let shared = int64 grant.Exports <> 0L
    let wire (child: ProcIdentity) : HvGpu.WorkerPort option =
        match DirectVirgl.move child false grant.Worker with
        | None -> None
        | Some worker ->
            let exports = if shared then endpointMoveRecv grant.Exports child false else 0L<recvendpoint>
            let images = if shared then endpointMoveSend grant.Images child false else 0L<sendendpoint>
            if shared && (int64 exports = 0L || int64 images = 0L) then None
            else
                let moved: HvGpu.WorkerPort = { Worker = worker; Exports = exports; Images = images }
                Some moved
    if shared <> (int64 grant.Images <> 0L) then false
    // Features: VIRGL and EDID. The backend reports ready only once its worker is.
    // The heap is two semispaces, so 320 MiB leaves 160 MiB usable. That must hold
    // up to 96 MiB of live persistent data plus request and reply bytes, staging,
    // IPC and room for the GC; the 128 MiB from a 256 MiB heap is too tight.
    elif not (vmStartBackendSized vm 3 16 10 2 3L "hv-gpu" 1073741824L<bytes> wire
                (fun (r, up, (port: HvGpu.WorkerPort)) ->
                    hvGpuProc r up 3 gpuNoPort 0L<sendendpoint> 0L<sendendpoint> 0 0 false (Some port))) then false
    else
        let config = kAdd (vioSlot vm 3) (VIO_CFG * 1<bytes>)
        kWr32 config 8<bytes> 0
        kWr32 config 12<bytes> (int HvGpuVirgl.VIRTIO_GPU_CAPSET_COUNT)
        putS "[HV] virtio-gpu delegated headless\n"
        true

// Wave M6 Crostini VirtIO 1.2 PCI GPU: CONTEXT_INIT + RESOURCE_BLOB (64-bit
// PCI SHM BAR4/5 at 0xD4000000, 32 MiB, shmid=1) + Venus (capset=4) direct
// shared-.text `VenusHost` + `cross-domain` (capset=5) zero-copy `WaylandAdapter`
// -> `SurfaceCap` -> `gpu_comp.fs` (`pixel_copies=0`).
// VirGL (`capset=2`) is disabled by default on `GpuCap` (`virgl_submits=0`);
// feature bit 0 is advertised purely for Linux 7.0 `virtio-gpu.ko` 3D ioctl
// transport compatibility while `GpuCap` strictly filters capsets to Venus+CrossDomain.
let private vmAddVenusGpu (vm: KPtr) (graphics: GpuPort) (allowVirglCompat: bool) (badge: string) : bool =
    let vendor = int (kRd64 vm (VM_VENDOR * 1<bytes>))
    let nptRoot = paddrOf (kRd64 vm (VM_NPTROOT * 1<bytes>))
    // Features: bit 0 (Linux 3D transport compat) | EDID (1) | RESOURCE_UUID (2) |
    //           RESOURCE_BLOB (3) | CONTEXT_INIT (4) = 0x1FL
    let feats = 0x1FL
    let wire owner : HvGpu.HvVenusGpuSpec option =
        let port = if gpuPortAvailable graphics then gpuBindPort graphics owner else gpuNoPort
        if gpuPortAvailable graphics && not (gpuPortAvailable port) then None
        else
            Some {
                Port = port
                Vendor = vendor
                NptRoot = nptRoot
                AllowVirglCompat = allowVirglCompat
                CompartmentBadge = badge
            }
    if not (vmStartBackendSized vm 3 16 10 2 feats "hv-gpu" 67108864L<bytes> wire
                (fun (r, up, spec) -> hvGpuVenusProc r up 3 spec)) then
        gpuClosePort graphics
        false
    else
        let config = kAdd (vioSlot vm 3) (VIO_CFG * 1<bytes>)
        kWr32 config 8<bytes> 1
        kWr32 config 12<bytes> (if allowVirglCompat then 3 else 2)
        // Host-internal SHM BAR4/5 metadata picked up by `HvVpci.vPciVirtioInit`
        kWr64 config 16<bytes> HvGpuVenus.HV_GPU_SHM_GPA
        kWr64 config 24<bytes> HvGpuVenus.HV_GPU_SHM_BYTES
        putS "[HV] virtio-gpu PCI slot=3 dev=0x1050 Venus+CrossDomain bar4=0xD4000000 size=32MiB\n"
        true

// Without withConsole, slot 0 stays empty and an agent, which needs it, is refused.
let private vmAddDevices (vm: KPtr) (disk: HvDiskPort option) (network: NdPort) (withConsole: bool) agent =
    let id = int (kRd64 vm (VM_ID * 1<bytes>))
    let consoleOk =
        match agent with
        | None when not withConsole -> true
        | Some _ when not withConsole -> false
        | None -> vmStartBackend vm 0 3 5 2 0L "hv-console" id (fun (r, up, vmId) -> hvConProc r up 0 vmId)
        | Some (grant, server) ->
            let wire child =
                match server with
                | None -> Some (grant, None)
                | Some port ->
                    match hvAgentMoveServer port child false with
                    | Some bound -> Some (grant, Some bound)
                    | None -> None
            vmStartBackendWired vm 0 3 5 2 0L "hv-agent" wire
                (fun (r, up, (g, port)) -> hvAgentConProc r up 0 g port)
    if not consoleOk then false
    else
        // VIRTIO_BLK_F_FLUSH (9); capacity in 512-byte sectors.
        let blkOk =
            match disk with
            | Some backing ->
                vmStartBackendWired vm 1 2 6 1 (1L <<< 9) "hv-block" (fun child -> hvDiskMove backing child false)
                    (fun (r, up, port) -> hvBlkDevProc r up 1 port)
            | None -> vmStartBackend vm 1 2 6 1 (1L <<< 9) "hv-block" HV_BLK_SECTORS (fun (r, up, sectors) -> hvBlkProc r up 1 sectors)
        if not blkOk then false
        else
            kWr64 (vioSlot vm 1) (VIO_CFG * 1<bytes>) (match disk with Some port -> hvDiskCapacity port | None -> int64 HV_BLK_SECTORS)
            if not (ndPortValid network) then true
            elif not (vmStartBackendWired vm 2 1 7 2 (1L <<< 5) "hv-net"
                        (fun child ->
                            let port = ndMovePort network child false
                            if ndPortValid port then Some port else None)
                        (fun (r, up, port) -> hvNetProc r up 2 port)) then false
            else
                let nc = kAdd (vioSlot vm 2) (VIO_CFG * 1<bytes>)
                kWr32 nc 0<bytes> ndGuestMacLo
                kWr16 nc 4<bytes> (ndGuestMacHi (ndVmSubnet network))
                true

let private vmAddSound vm (port: HvSoundPort) =
    if vmStartBackendWired vm hvSoundSlot hvSoundId hvSoundIrq 4 0L "hv-sound"
            (fun child -> hvSoundMove port child false)
            (fun (ring, up, grant) -> hvSoundProc ring up hvSoundSlot grant) then
        let config = kAdd (vioSlot vm hvSoundSlot) (VIO_CFG * 1<bytes>)
        kWr32 config 4<bytes> (hvSoundStreams port)
        true
    else false

let private vmAddRng (vm: KPtr) =
    let ramSize = kRd64 vm (VM_RAMSIZE * 1<bytes>)
    if vmStartBackend vm HvRng.hvRngSlot HvRng.VIRTIO_ID_RNG HvRng.hvRngIrq 1 0L "hv-rng" ramSize
            (fun (ring, up, maxRam) -> HvRng.hvRngProc ring up HvRng.hvRngSlot maxRam) then
        putS "[HV] virtio-rng PCI slot=7 dev=0x1044\n"
        true
    else false

let private vmAddBalloon (vm: KPtr) =
    let ramSize = kRd64 vm (VM_RAMSIZE * 1<bytes>)
    let vendor = int (kRd64 vm (VM_VENDOR * 1<bytes>))
    let nptRoot = paddrOf (kRd64 vm (VM_NPTROOT * 1<bytes>))
    let feats = int64 (HvBalloon.VIRTIO_BALLOON_FEATURES_DEFAULT &&& ~~~HvVirtioPci.VIRTIO_F_VERSION_1)
    if vmStartBackend vm HvBalloon.hvBalloonSlot HvBalloon.VIRTIO_ID_BALLOON HvBalloon.hvBalloonIrq 4 feats "hv-balloon"
            struct (ramSize, vendor, nptRoot)
            (fun (ring, up, struct (maxRam, v, root)) -> HvBalloon.hvBalloonProc ring up HvBalloon.hvBalloonSlot maxRam v root) then
        putS "[HV] virtio-balloon PCI slot=5 dev=0x1045\n"
        true
    else false

let private vmAddPmem (vm: KPtr) : (unit -> unit) option =
    let ramSize = kRd64 vm (VM_RAMSIZE * 1<bytes>)
    match MemRegionCap.createKernelPhysBudget 0L HvPmem.HV_PMEM_BYTES with
    | MemRegionCap.MemResult.Err _ -> None
    | MemRegionCap.MemResult.Ok budget ->
        match MemRegionCap.allocRegion budget HvPmem.HV_PMEM_BYTES MemRegionCap.rightsAll with
        | MemRegionCap.MemResult.Err _ ->
            MemRegionCap.revokeBudget budget
            None
        | MemRegionCap.MemResult.Ok rawRegion ->
            // Stamp deterministic DAX verification headers on page 0 and page 1.
            let hdr0 = [|
                byte 'R'; byte 'B'; byte 'T'; byte '-'; byte 'P'; byte 'M'; byte 'E'; byte 'M'
                byte '-'; byte 'D'; byte 'A'; byte 'X'; byte '-'; byte 'V'; byte '1'; 0uy
                0xDEuy; 0xADuy; 0xBEuy; 0xEFuy
            |]
            let hdr1 = [|
                byte 'R'; byte 'B'; byte 'T'; byte '-'; byte 'P'; byte 'M'; byte 'E'; byte 'M'
                byte '-'; byte 'P'; byte 'A'; byte 'G'; byte 'E'; byte '1'; byte '!'; 0uy
            |]
            let stamped =
                match MemRegionCap.writeBytes rawRegion 0L hdr0 0 hdr0.Length,
                      MemRegionCap.writeBytes rawRegion 4096L hdr1 0 hdr1.Length with
                | MemRegionCap.MemResult.Ok (), MemRegionCap.MemResult.Ok () -> true
                | _ -> false
            if not stamped then
                MemRegionCap.release rawRegion
                MemRegionCap.revokeBudget budget
                None
            else
                match HvPmem.createSharedReadOnlyView rawRegion with
                | MemRegionCap.MemResult.Err _ ->
                    MemRegionCap.release rawRegion
                    MemRegionCap.revokeBudget budget
                    None
                | MemRegionCap.MemResult.Ok roRegion ->
                    match HvCaps.createKernelVmSpace vm HvPmem.hvPmemSlot budget with
                    | HvCaps.Err _ ->
                        MemRegionCap.release roRegion
                        MemRegionCap.release rawRegion
                        MemRegionCap.revokeBudget budget
                        None
                    | HvCaps.Ok vmSpace ->
                        match HvCaps.attenuateShmWindow vmSpace 4 (guestPA HvPmem.HV_PMEM_GPA) (HvPmem.HV_PMEM_BYTES * 1L<bytes>) with
                        | HvCaps.Err _ ->
                            HvCaps.revokeVmSpace vmSpace
                            MemRegionCap.release roRegion
                            MemRegionCap.release rawRegion
                            MemRegionCap.revokeBudget budget
                            None
                        | HvCaps.Ok shmWin ->
                            match HvCaps.shmMap shmWin 0L roRegion with
                            | HvCaps.Err _ ->
                                HvCaps.shmRevoke shmWin
                                HvCaps.revokeVmSpace vmSpace
                                MemRegionCap.release roRegion
                                MemRegionCap.release rawRegion
                                MemRegionCap.revokeBudget budget
                                None
                            | HvCaps.Ok _ ->
                                let pmemFeat = int64 HvPmem.VIRTIO_PMEM_F_SHMEM_REGION
                                if vmStartBackend vm HvPmem.hvPmemSlot HvPmem.VIRTIO_ID_PMEM HvPmem.hvPmemIrq 1 pmemFeat "hv-pmem" ramSize
                                        (fun (ring, up, maxRam) -> HvPmem.hvPmemProc ring up HvPmem.hvPmemSlot maxRam) then
                                    let cfg = kAdd (vioSlot vm HvPmem.hvPmemSlot) (VIO_CFG * 1<bytes>)
                                    kWr64 cfg 0<bytes> HvPmem.HV_PMEM_GPA
                                    kWr64 cfg 8<bytes> HvPmem.HV_PMEM_BYTES
                                    putS "[HV] virtio-pmem PCI slot=4 dev=0x105B bar4=0xD8000000 size=2MiB RO-DAX\n"
                                    let doneFlag = [| false |]
                                    Some (fun () ->
                                        if not doneFlag.[0] then
                                            doneFlag.[0] <- true
                                            HvCaps.shmRevoke shmWin
                                            HvCaps.revokeVmSpace vmSpace
                                            MemRegionCap.release roRegion
                                            MemRegionCap.release rawRegion
                                            MemRegionCap.revokeBudget budget)
                                else
                                    HvCaps.shmRevoke shmWin
                                    HvCaps.revokeVmSpace vmSpace
                                    MemRegionCap.release roRegion
                                    MemRegionCap.release rawRegion
                                    MemRegionCap.revokeBudget budget
                                    None

let private vmInitViommu (vm: KPtr) desktop net =
    let mask = 3 ||| (if net then 4 else 0) ||| (if desktop then 56 else 0)
    viommuInit vm mask && hvGuestMemEnableIommu vm

let private vmAddViommu (vm: KPtr) =
    let writers = Array.create 6 0L<procidentity>
    for i in 0 .. int (kRd64 vm (VM_NUP * 1<bytes>)) - 1 do
        let worker = vmWorker vm i
        let slot = kRd32 worker 12<bytes>
        if slot >= 0 && slot < writers.Length then writers.[slot] <- kRd64 worker 0<bytes> * 1L<procidentity>
    if vmStartBackend vm viommuSlot 23 13 2 viommuFeatures "hv-iommu" writers (fun (r, up, senders) -> hvViommuProc r up senders) then
        viommuConfigure vm
        true
    else false

// ============================================================================
// virtio-vsock (slot 8, dev 19, 3 queues: rx=0, tx=1, event=2) and
// virtio-fs (slot 9, dev 26, 2 queues: hiprio=0, request=1) worker loops.
// Zero module-level mutables; all mux/mount state stays local to the worker.
// ============================================================================

type HvVsockSpec =
    { GuestCid: uint64
      ListenPorts: uint32[]
      CompartmentId: string
      Marking: HvVsock.Rwl1Marking
      SystemLinuxBridge: KPtr
      WaylandBridge: KPtr
      // The xdg app_id a dedicated launch shows; empty for every other VM.
      // It filters presentation only. It never selects or authorizes a launch.
      Presentation: string
      // Graphics, without a clipboard lane, for the one window of an isolated
      // single-application component. It moves to the vsock worker, which spends it
      // on the guest's first toplevel. gpuNoPort for every other VM.
      ScopedWindow: GpuPort
      // Portal grants for one isolated, non-Android component VM as a whole; they
      // identify no process inside it. Each is an idle route that moves to the
      // vsock worker. None means no file or clipboard access.
      Documents: CapRpc.Value option
      PastePort: Wire.Channel<unit> option
      // This VM's own route to its accelerated GPU worker: export requests out,
      // images back. Only hvVmmProcEx fills it in; every caller passes None.
      VirglImages: (SendEndpoint * RecvEndpoint) option
      // Wave M6 garcon Powerbox portal (HvPortal on vsock port 5001).
      GarconPortal: bool }

// ============================================================================
// Heap-isolated System Linux Port 5002 RPC Bridge (two kernel rings + KPtr
// bounce pages; zero shared GC heap pointers, zero module-level ref mutables).
// ============================================================================

let private ckBridgeMagic = 0x52434B42 // "RCKB"
let private ckBridgeReqTag = 0x52430000
let private ckBridgeRespTag = 0x52440000
let private ckBridgeReqPages = 2       // 8 KiB request bounce region
let private ckBridgeRespPages = 72     // 288 KiB reply bounce region (> 256 KiB stdout + JSON)
let private ckBridgeReqCap = ckBridgeReqPages * 4096
let private ckBridgeRespCap = ckBridgeRespPages * 4096

// Control page (1 page = 4 KiB) field offsets:
let private CKB_MAGIC = 0<bytes>       // int32 = ckBridgeMagic
let private CKB_CONNECTED = 4<bytes>   // int32: 1 when guest port-5002 stream is Connected
let private CKB_CLOSED = 8<bytes>      // int32: 1 when shutting down / destroyed
let private CKB_NEXT_SEQ = 12<bytes>   // int32: monotonic request sequence (1..0x0FFF)
let private CKB_REQ_RING = 16<bytes>   // int32: kernel ring handle (caller -> hvVsockProc)
let private CKB_RESP_RING = 20<bytes>  // int32: kernel ring handle (hvVsockProc -> caller)
let private CKB_REQ_SEQ = 24<bytes>    // int32: active request sequence
let private CKB_REQ_TYPE = 28<bytes>   // int32: RCT1 msg_type (RCT1_SYSTEM_LINUX_REQUEST)
let private CKB_REQ_LEN = 32<bytes>    // int32: byte length in ReqBounce
let private CKB_RESP_SEQ = 36<bytes>   // int32: reply sequence
let private CKB_RESP_TYPE = 40<bytes>  // int32: RCT1_RESP_OK / RCT1_RESP_ERR
let private CKB_RESP_LEN = 44<bytes>   // int32: byte length in RespBounce
let private CKB_IN_FLIGHT = 48<bytes>  // int32: 1 while a request awaits reply
let private CKB_STATUS = 52<bytes>     // int32: 0=idle, 1=queued, 2=forwarded, 3=replied, -1=err
let private CKB_GUEST_SID = 56<bytes>  // int32: active guest stream ID or -1
let private CKB_LOCK = 64<bytes>       // int64: spinlock word
let private CKB_REQ_PA = 72<bytes>     // int64: physical address of ReqBounce
let private CKB_RESP_PA = 80<bytes>    // int64: physical address of RespBounce
let private CKB_PROGRESS_RING = 88<bytes>
let private CKB_PROGRESS_LEN = 92<bytes>
let private CKB_WORKER = 96<bytes>
let private CKB_PROGRESS = 104<bytes>  // latest install frame, independent of the RPC reply

// Module-level scalar ONLY (physical address of kernel control page; zero GC pointer).
let mutable private ckBridgeActiveCtlPa = 0L
// AppManager is the single owner of lazy System Linux startup.
let mutable private ckConnectWaiter = 0
let private ckSignalConnected () =
    cpuMfence ()
    let pid = ckConnectWaiter
    if pid > 0 then rtSignalWaiter pid

let private ckBridgeLock (ctl: KPtr) =
    while kXchg64 ctl CKB_LOCK 1L <> 0L do ()

let private ckBridgeUnlock (ctl: KPtr) =
    kXchg64 ctl CKB_LOCK 0L |> ignore

let private ckBridgeCopyFromBytes (dst: KPtr) (src: byte[]) (len: int) =
    let mutable i = 0
    while i < len do
        kWr8 dst (i * 1<bytes>) (int src.[i])
        i <- i + 1

let private ckBridgeCopyToBytes (src: KPtr) (len: int) : byte[] =
    let out = Array.zeroCreate<byte> len
    let mutable i = 0
    while i < len do
        out.[i] <- byte (kRd8 src (i * 1<bytes>))
        i <- i + 1
    out

let private ckBridgeBytesToSafeAscii (buf: byte[]) : string =
    let n = buf.Length
    if n = 0 then ""
    else
        let chars = Array.zeroCreate<char> n
        let mutable i = 0
        while i < n do
            let b = int buf.[i] &&& 0xFF
            chars.[i] <-
                if b >= 0x20 && b < 0x7F then char b
                elif b = 9 || b = 10 || b = 13 then char b
                else '?'
            i <- i + 1
        System.String(chars)

let hvSystemLinuxBridgeCreate () : KPtr =
    let ctl = pageAllocK ()
    let reqB = pageAllocContiguousK ckBridgeReqPages
    let respB = pageAllocContiguousK ckBridgeRespPages
    let reqRing = ringCreate 4
    let respRing = ringCreate 4
    if kIsNull ctl || kIsNull reqB || kIsNull respB || reqRing = 0 || respRing = 0 then
        if reqRing <> 0 then ringFree reqRing
        if respRing <> 0 then ringFree respRing
        if not (kIsNull respB) then pageFreeContiguousK respB (ckBridgeRespPages * 1<pages>)
        if not (kIsNull reqB) then pageFreeContiguousK reqB (ckBridgeReqPages * 1<pages>)
        if not (kIsNull ctl) then pageFreeK ctl
        kptrNull
    else
        kZero ctl 4096<bytes>
        kWr32 ctl CKB_MAGIC ckBridgeMagic
        kWr32 ctl CKB_CONNECTED 0
        kWr32 ctl CKB_CLOSED 0
        kWr32 ctl CKB_NEXT_SEQ 1
        kWr32 ctl CKB_REQ_RING reqRing
        kWr32 ctl CKB_RESP_RING respRing
        kWr32 ctl CKB_IN_FLIGHT 0
        kWr32 ctl CKB_STATUS 0
        kWr32 ctl CKB_GUEST_SID (-1)
        kWr64 ctl CKB_LOCK 0L
        kWr64 ctl CKB_REQ_PA (int64 (paddrOfKva reqB))
        kWr64 ctl CKB_RESP_PA (int64 (paddrOfKva respB))
        cpuMfence ()
        ctl

let hvSystemLinuxBridgePublish (ctl: KPtr) : unit =
    if not (kIsNull ctl) && kRd32 ctl CKB_MAGIC = ckBridgeMagic then
        ckBridgeActiveCtlPa <- int64 (paddrOfKva ctl)
        ckSignalConnected ()

let hvSystemLinuxBridgeUnpublish (ctl: KPtr) : unit =
    if not (kIsNull ctl) then
        let pa = int64 (paddrOfKva ctl)
        if ckBridgeActiveCtlPa = pa then
            ckBridgeActiveCtlPa <- 0L

let hvSystemLinuxBridgeGetActive () : KPtr =
    let pa = ckBridgeActiveCtlPa
    if pa = 0L then kptrNull
    else
        let ctl = kvaOfPaddr (paddrOf pa)
        if kIsNull ctl || kRd32 ctl CKB_MAGIC <> ckBridgeMagic || kRd32 ctl CKB_CLOSED <> 0 then kptrNull
        else ctl

// The provider owns the notification ring. Arm before sending the start
// command: its reply and the first PTY update may share one vsock packet.
let hvSystemLinuxInstallSubscribe (ctl: KPtr) ring =
    if not (kIsNull ctl) then
        ckBridgeLock ctl
        if ring <> 0 then ringTryRead ring |> ignore
        kWr32 ctl CKB_PROGRESS_RING ring
        // Discard late frames from a previously closed installer until
        // this start has been acknowledged on the ordered guest stream.
        kWr32 ctl CKB_PROGRESS_LEN (-1)
        ckBridgeUnlock ctl

let private ckInstallDisconnected ctl =
    let ring = kRd32 ctl CKB_PROGRESS_RING
    if ring <> 0 then
        kWr32 ctl CKB_PROGRESS_RING 0
        kWr32 ctl CKB_PROGRESS_LEN 0
        ringTryWriteWake ring 1 |> ignore

let private ckInstallProgress ctl sid (payload: byte[]) =
    if not (kIsNull ctl) then
        ckBridgeLock ctl
        let ring = kRd32 ctl CKB_PROGRESS_RING
        if ring <> 0 && sid = kRd32 ctl CKB_GUEST_SID && kRd32 ctl CKB_PROGRESS_LEN >= 0 then
            let n = if payload.Length <= 4096 - int CKB_PROGRESS then payload.Length else 0
            ckBridgeCopyFromBytes (kAdd ctl CKB_PROGRESS) payload n
            kWr32 ctl CKB_PROGRESS_LEN n
            ringTryWriteWake ring 1 |> ignore
        ckBridgeUnlock ctl

let hvSystemLinuxInstallTake ring =
    let ctl = hvSystemLinuxBridgeGetActive ()
    if kIsNull ctl then
        ringTryRead ring |> ignore
        None
    else
        ckBridgeLock ctl
        // Consume the one-bit notification and snapshot under one lock.
        ringTryRead ring |> ignore
        let n = kRd32 ctl CKB_PROGRESS_LEN
        let frame =
            if n <= 0 || ring <> kRd32 ctl CKB_PROGRESS_RING then None
            else Some (ckBridgeCopyToBytes (kAdd ctl CKB_PROGRESS) n)
        ckBridgeUnlock ctl
        Option.map ckBridgeBytesToSafeAscii frame

// vmTeardown deliberately quarantines DMA and rings on worker timeout.
// Retain the worker's bridge pages too, but disconnect them from Home.
let private bridgeRetired ctl off =
    let worker = kRd64 ctl off * 1L<procidentity>
    worker = 0L<procidentity> || rtProcRetired worker

let hvSystemLinuxBridgeDestroy (ctl: KPtr) : unit =
    hvSystemLinuxBridgeUnpublish ctl
    if not (kIsNull ctl) && bridgeRetired ctl CKB_WORKER then
        ckBridgeLock ctl
        let valid = kRd32 ctl CKB_MAGIC = ckBridgeMagic
        let reqRing = if valid then kRd32 ctl CKB_REQ_RING else 0
        let respRing = if valid then kRd32 ctl CKB_RESP_RING else 0
        let reqPa = if valid then kRd64 ctl CKB_REQ_PA else 0L
        let respPa = if valid then kRd64 ctl CKB_RESP_PA else 0L
        if valid then ckInstallDisconnected ctl
        kWr32 ctl CKB_CLOSED 1
        kWr32 ctl CKB_CONNECTED 0
        kWr32 ctl CKB_MAGIC 0
        cpuMfence ()
        ckBridgeUnlock ctl
        if respRing <> 0 then ringTryWriteWake respRing ckBridgeRespTag |> ignore
        if reqRing <> 0 then ringFree reqRing
        if respRing <> 0 then ringFree respRing
        if respPa <> 0L then pageFreeContiguousK (kvaOfPaddr (paddrOf respPa)) (ckBridgeRespPages * 1<pages>)
        if reqPa <> 0L then pageFreeContiguousK (kvaOfPaddr (paddrOf reqPa)) (ckBridgeReqPages * 1<pages>)
        pageFreeK ctl

let hvSystemLinuxBridgeReqRing (ctl: KPtr) : int =
    if kIsNull ctl || kRd32 ctl CKB_MAGIC <> ckBridgeMagic then 0
    else kRd32 ctl CKB_REQ_RING

let hvSystemLinuxBridgeConnected (ctl: KPtr) : bool =
    not (kIsNull ctl)
    && kRd32 ctl CKB_MAGIC = ckBridgeMagic
    && kRd32 ctl CKB_CLOSED = 0
    && kRd32 ctl CKB_CONNECTED <> 0

let hvSystemLinuxWaitConnected (deadline: Deadline) : bool =
    ckConnectWaiter <- int (selfPid ())
    cpuMfence ()
    let ready = Proc.waitUntil (fun () -> hvSystemLinuxBridgeConnected (hvSystemLinuxBridgeGetActive ())) deadline
    ckConnectWaiter <- 0
    ready

let private hvSystemLinuxBridgeSetConnected (ctl: KPtr) (streamId: int) (connected: int) : unit =
    if not (kIsNull ctl) then
        ckBridgeLock ctl
        let changed = kRd32 ctl CKB_CONNECTED <> connected || kRd32 ctl CKB_GUEST_SID <> streamId
        if changed && kRd32 ctl CKB_MAGIC = ckBridgeMagic && kRd32 ctl CKB_CLOSED = 0 then
            if kRd32 ctl CKB_CONNECTED <> 0 then ckInstallDisconnected ctl
            kWr32 ctl CKB_GUEST_SID streamId
            kWr32 ctl CKB_CONNECTED connected
            cpuMfence ()
        ckBridgeUnlock ctl
        if changed && connected <> 0 then ckSignalConnected ()

let private hvSystemLinuxBridgeComplete (ctl: KPtr) (seq: int) (msgType: uint16) (payload: byte[]) : unit =
    if not (kIsNull ctl) && seq > 0 then
        let mutable respRing = 0
        ckBridgeLock ctl
        if kRd32 ctl CKB_MAGIC = ckBridgeMagic && kRd32 ctl CKB_CLOSED = 0 &&
           kRd32 ctl CKB_IN_FLIGHT <> 0 && kRd32 ctl CKB_REQ_SEQ = seq then
            let respPa = kRd64 ctl CKB_RESP_PA
            if respPa <> 0L then
                let respB = kvaOfPaddr (paddrOf respPa)
                if payload.Length <= ckBridgeRespCap then
                    ckBridgeCopyFromBytes respB payload payload.Length
                    kWr32 ctl CKB_RESP_TYPE (int msgType)
                    kWr32 ctl CKB_RESP_LEN payload.Length
                else
                    let errBytes = HvVsock.asciiToBytes "{\"ok\":false,\"error\":\"response_too_large\"}"
                    ckBridgeCopyFromBytes respB errBytes errBytes.Length
                    kWr32 ctl CKB_RESP_TYPE (int HvVsock.RCT1_RESP_ERR)
                    kWr32 ctl CKB_RESP_LEN errBytes.Length
                if kRd32 ctl CKB_PROGRESS_LEN = -1 then
                    if msgType <> HvVsock.RCT1_RESP_OK then kWr32 ctl CKB_PROGRESS_RING 0
                    kWr32 ctl CKB_PROGRESS_LEN 0
                kWr32 ctl CKB_RESP_SEQ seq
                kWr32 ctl CKB_STATUS 3
                cpuMfence ()
                respRing <- kRd32 ctl CKB_RESP_RING
        ckBridgeUnlock ctl
        if respRing <> 0 then
            ringTryWriteWake respRing (ckBridgeRespTag ||| (seq &&& 0x0FFF)) |> ignore

let hvSystemLinuxBridgeSubmit (ctl: KPtr) (msgType: uint16) (payload: byte[]) : int =
    if kIsNull ctl || kRd32 ctl CKB_MAGIC <> ckBridgeMagic then -1
    elif msgType <> HvVsock.RCT1_SYSTEM_LINUX_REQUEST || payload.Length = 0 || payload.Length > ckBridgeReqCap then -4
    else
        let mutable rc = -1
        let mutable reqRing = 0
        ckBridgeLock ctl
        if kRd32 ctl CKB_MAGIC <> ckBridgeMagic || kRd32 ctl CKB_CLOSED <> 0 then
            rc <- -1
        elif kRd32 ctl CKB_CONNECTED = 0 then
            rc <- -2
        elif kRd32 ctl CKB_IN_FLIGHT <> 0 then
            rc <- -3
        else
            let rawSeq = kRd32 ctl CKB_NEXT_SEQ
            let seq = if rawSeq <= 0 || rawSeq > 0x0FFF then 1 else rawSeq
            let nextSeq = if seq >= 0x0FFF then 1 else seq + 1
            let reqPa = kRd64 ctl CKB_REQ_PA
            let respRing = kRd32 ctl CKB_RESP_RING
            reqRing <- kRd32 ctl CKB_REQ_RING
            if reqPa = 0L || reqRing = 0 || respRing = 0 then
                rc <- -1
            else
                while ringTryRead respRing > 0 do ()
                let reqB = kvaOfPaddr (paddrOf reqPa)
                ckBridgeCopyFromBytes reqB payload payload.Length
                kWr32 ctl CKB_NEXT_SEQ nextSeq
                kWr32 ctl CKB_REQ_SEQ seq
                kWr32 ctl CKB_REQ_TYPE (int msgType)
                kWr32 ctl CKB_REQ_LEN payload.Length
                kWr32 ctl CKB_RESP_SEQ 0
                kWr32 ctl CKB_RESP_TYPE 0
                kWr32 ctl CKB_RESP_LEN 0
                kWr32 ctl CKB_IN_FLIGHT 1
                kWr32 ctl CKB_STATUS 1
                cpuMfence ()
                rc <- seq
        ckBridgeUnlock ctl
        if rc > 0 then
            if ringTryWriteWake reqRing (ckBridgeReqTag ||| (rc &&& 0x0FFF)) <> 1 then
                ckBridgeLock ctl
                if kRd32 ctl CKB_MAGIC = ckBridgeMagic && kRd32 ctl CKB_REQ_SEQ = rc then
                    kWr32 ctl CKB_IN_FLIGHT 0
                    kWr32 ctl CKB_STATUS (-1)
                ckBridgeUnlock ctl
                -5
            else rc
        else rc

let hvSystemLinuxBridgeTryTakeReply (ctl: KPtr) (seq: int) : (bool * byte[]) option =
    if kIsNull ctl || seq <= 0 then None
    else
        let mutable out : (bool * byte[]) option = None
        ckBridgeLock ctl
        if kRd32 ctl CKB_MAGIC <> ckBridgeMagic || kRd32 ctl CKB_CLOSED <> 0 then
            kWr32 ctl CKB_IN_FLIGHT 0
            out <- Some (false, HvVsock.asciiToBytes "{\"ok\":false,\"error\":\"bridge_closed\"}")
        elif kRd32 ctl CKB_STATUS = 3 && kRd32 ctl CKB_RESP_SEQ = seq then
            let rlen = kRd32 ctl CKB_RESP_LEN
            let rtype = uint16 (kRd32 ctl CKB_RESP_TYPE)
            let respPa = kRd64 ctl CKB_RESP_PA
            let bytes =
                if respPa <> 0L && rlen >= 0 && rlen <= ckBridgeRespCap then
                    ckBridgeCopyToBytes (kvaOfPaddr (paddrOf respPa)) rlen
                else Array.zeroCreate<byte> 0
            kWr32 ctl CKB_IN_FLIGHT 0
            kWr32 ctl CKB_STATUS 0
            kWr32 ctl CKB_RESP_SEQ 0
            kWr32 ctl CKB_RESP_LEN 0
            out <- Some ((rtype = HvVsock.RCT1_RESP_OK), bytes)
        ckBridgeUnlock ctl
        out

let hvSystemLinuxBridgeTransact (ctl: KPtr) (jsonPayload: string) (timeoutMs: int64) : Result<string, string> =
    let payload = HvVsock.asciiToBytes jsonPayload
    let seq = hvSystemLinuxBridgeSubmit ctl HvVsock.RCT1_SYSTEM_LINUX_REQUEST payload
    if seq = -2 then Error "{\"ok\":false,\"error\":\"guest_agent_disconnected\"}"
    elif seq = -3 then Error "{\"ok\":false,\"error\":\"bridge_busy\"}"
    elif seq = -4 then Error "{\"ok\":false,\"error\":\"invalid_request\"}"
    elif seq <= 0 then Error "{\"ok\":false,\"error\":\"bridge_unavailable\"}"
    else
        let respRing = kRd32 ctl CKB_RESP_RING
        let deadline = deadlineInMs (timeoutMs * 1L<ms>)
        let mutable doneResult : Result<string, string> option = None
        while Option.isNone doneResult do
            match hvSystemLinuxBridgeTryTakeReply ctl seq with
            | Some (ok, bytes) ->
                let text = ckBridgeBytesToSafeAscii bytes
                doneResult <- Some (if ok then Ok text else Error text)
            | None ->
                if deadlinePassed deadline then
                    ckBridgeLock ctl
                    if kRd32 ctl CKB_MAGIC = ckBridgeMagic && kRd32 ctl CKB_REQ_SEQ = seq then
                        kWr32 ctl CKB_IN_FLIGHT 0
                        kWr32 ctl CKB_STATUS 0
                    ckBridgeUnlock ctl
                    doneResult <- Some (Error "{\"ok\":false,\"error\":\"timeout\"}")
                else
                    syncUntil (Recv respRing) deadline |> ignore
        match doneResult with
        | Some r -> r
        | None -> Error "{\"ok\":false,\"error\":\"timeout\"}"

// ============================================================================
// Heap-isolated Wayland Port 5000 Display & Input Bridge ("RWLB")
// Connects hvVsockProc (HvWayland server) <-> DesktopHome / wayland-window
// (RawSurface client) using kernel KPtr pages + kernel rings only.
// Zero cross-heap managed pointers; single module-level scalar PA only.
// ============================================================================

let private wlBridgeMagic = 0x52574C42 // "RWLB"
let wlBridgeMaxW = 1280
let wlBridgeMaxH = 800
let private wlBridgePixelPages = 1000  // 1280 * 800 * 4 = 4,096,000 bytes
let private wlBridgeMaxTitle = 120

// One kernel page per VM: VM header, 64 input tickets, eight independent
// 256-byte mailboxes (matching the desktop's surface budget). Never put a
// pointer to guest-owned memory in a desktop wait or an input ticket.
let private WLB_MAGIC = 0<bytes>
let private WLB_NEXT = 8<bytes>
let private WLB_INPUT_RING = 16<bytes>
let private WLB_TICKET = 20<bytes>
let private WLB_SYSTEM = 24<bytes>
let private WLB_LABEL_LEN = 28<bytes>
let private WLB_ACCENT = 32<bytes>
let private WLB_LABEL = 40<bytes>
let private WLB_WORKER = 80<bytes>
// Only a dedicated launch has a stop ring. It carries one word to the VM
// owner, once, so closing the window never competes with queued input.
let private WLB_STOP_RING = 88<bytes>
let private WLB_PIN = 92<bytes>
let private WLB_PIN_STREAM = 96<bytes>
let private WLB_PIN_SURFACE = 100<bytes>
let private WLB_PIN_GENERATION = 104<bytes>
// Set by the trusted worker for a dedicated launch that holds its own graphics
// port. The desktop is never told of its window, and no app_id selects it.
let private WLB_SCOPED = 112<bytes>
// Set by the trusted worker of an accelerated appliance, which shows the pinned
// window itself. The mailboxes then carry its identity and input, never pixels.
let private WLB_IMAGES = 116<bytes>
let private wlUnpinned = 0
let private wlPinned = 1
let private wlStopped = 2 // final: nothing is shown or accepted again
let private wlStopWord = 1
let private wlInputTag = 0x52570000
let private wlTicket n = 128<bytes> + n * 16<bytes>
let private wlSlots = 8
let private wlSlot root i = kAdd root (2048<bytes> + i * 256<bytes>)
let private WLB_ID = 0<bytes>
let private WLB_STREAM = 8<bytes>
let private WLB_SURFACE = 12<bytes>
let private WLB_EPOCH = 16<bytes>
let private WLB_WIDTH = 24<bytes>
let private WLB_HEIGHT = 28<bytes>
let private WLB_GENERATION = 32<bytes> // Wayland mapping, local to WLB_STREAM
let private WLB_OPEN_PENDING = 44<bytes>
let private WLB_TITLE_LEN = 52<bytes>
let private WLB_SPARE = 64<bytes>
let private WLB_PIXELS_PA = 72<bytes>
let private WLB_TITLE_OFF = 128<bytes>

let private wlFrames = rtMaxPids + 2
let private wlWindows = rtMaxPids + 3
let private wlGate () = rtWatchSet (rtMaxPids + 4)
let mutable private wlRoots = kptrNull
let mutable private wlDesktopWake = 0

let private wlNotifyOpen () =
    if wlDesktopWake <> 0 then ringTryWriteWake wlDesktopWake 1 |> ignore

// Called with wlGate held. IDs are generations, not reusable slot indices.
let private wlLookup id pending systemOnly =
    let mutable root = wlRoots
    let mutable found = kptrNull
    while root <> kptrNull && found = kptrNull do
        if not systemOnly || kRd32 root WLB_SYSTEM <> 0 then
            let mutable i = 0
            while i < wlSlots && found = kptrNull do
                let ctl = wlSlot root i
                let key = kRd64 ctl WLB_ID
                if key <> 0L && (id = 0L || key = id) && (not pending || kRd32 ctl WLB_OPEN_PENDING <> 0) then
                    found <- ctl
                i <- i + 1
        if found = kptrNull then root <- kRdPtr root WLB_NEXT
    struct (root, found)

let hvWaylandBridgeWatch ring =
    spinLockK (wlGate ())
    wlDesktopWake <- ring
    let struct (_, pending) = wlLookup 0L true false
    if pending <> kptrNull then wlNotifyOpen ()
    spinUnlockK (wlGate ())

let private wlFree pa =
    if pa <> 0L then pageFreeContiguousK (kvaOfPaddr (paddrOf pa)) (wlBridgePixelPages * 1<pages>)

let private wlCreate dedicated : KPtr =
    let ctl = pageAllocK ()
    let input = ringCreate 64
    let stop = if dedicated then ringCreate 2 else 0
    if kIsNull ctl || input = 0 || (dedicated && stop = 0) then
        if stop <> 0 then ringFree stop
        if input <> 0 then ringFree input
        if not (kIsNull ctl) then pageFreeK ctl
        kptrNull
    else
        kZero ctl 4096<bytes>
        kWr32 ctl WLB_MAGIC wlBridgeMagic
        kWr32 ctl WLB_INPUT_RING input
        kWr32 ctl WLB_STOP_RING stop
        ctl

let hvWaylandBridgeCreate () : KPtr = wlCreate false

/// A bridge that shows exactly one guest toplevel. Once that window is gone,
/// the VM's owner is asked to stop the VM.
let hvWaylandBridgeCreateDedicated () : KPtr = wlCreate true

let hvWaylandBridgePublish ctl =
    spinLockK (wlGate ())
    kWrPtr ctl WLB_NEXT wlRoots
    wlRoots <- ctl
    spinUnlockK (wlGate ())

let private wlPublished root =
    spinLockK (wlGate ())
    let mutable cur = wlRoots
    while cur <> kptrNull && cur <> root do cur <- kRdPtr cur WLB_NEXT
    spinUnlockK (wlGate ())
    cur <> kptrNull

let private wlBind (spec: HvVsockSpec) =
    let root = spec.WaylandBridge
    if root <> kptrNull then
        let label = spec.Marking.Label
        let n = min 32 label.Length
        spinLockK (wlGate ())
        kWr32 root WLB_SYSTEM (if spec.SystemLinuxBridge <> kptrNull then 1 else 0)
        kWr32 root WLB_SCOPED (if gpuPortAvailable spec.ScopedWindow && spec.VirglImages.IsNone then 1 else 0)
        kWr32 root WLB_IMAGES (if spec.VirglImages.IsSome then 1 else 0)
        kWr32 root WLB_ACCENT (int spec.Marking.AccentRgb)
        kWr32 root WLB_LABEL_LEN n
        for i = 0 to n - 1 do kWr8 root (WLB_LABEL + i * 1<bytes>) (int label.[i])
        spinUnlockK (wlGate ())

// wlGate held. True for every mapping unless the launch is dedicated.
// Accelerated Waydroid multi-window (WLB_IMAGES <> 0) admits multiple rootless
// Android app toplevels simultaneously until wlEnd stops the launch.
let private wlAdmits root sid (surface: uint32) (generation: int64) =
    if kRd32 root WLB_STOP_RING = 0 then true
    elif kRd32 root WLB_IMAGES <> 0 then kRd32 root WLB_PIN <> wlStopped
    else
        let pin = kRd32 root WLB_PIN
        pin = wlUnpinned ||
        (pin = wlPinned && kRd32 root WLB_PIN_STREAM = sid && uint32 (kRd32 root WLB_PIN_SURFACE) = surface &&
         kRd64 root WLB_PIN_GENERATION = generation)

// wlGate held. Final, and asks the VM's owner only once.
let private wlStop root =
    let stop = kRd32 root WLB_STOP_RING
    if stop <> 0 && kRd32 root WLB_PIN <> wlStopped then
        kWr32 root WLB_PIN wlStopped
        ringTryWriteWake stop wlStopWord |> ignore

// wlGate held, ctl live. A dedicated root has no other live window than the
// pinned one, so losing it ends the launch.
let private wlReset root ctl =
    kWr64 ctl WLB_ID 0L
    kWr32 ctl WLB_OPEN_PENDING 0
    rtWatchChanged wlWindows
    if kRd32 root WLB_PIN = wlPinned then wlStop root

// wlGate held. End a dedicated launch, even one that has shown nothing yet.
let private wlEnd root =
    for i = 0 to wlSlots - 1 do
        let ctl = wlSlot root i
        if kRd64 ctl WLB_ID <> 0L then wlReset root ctl
    wlStop root

// The window that a scoped or accelerated root has pinned, looked up in that root
// alone: struct (id, width, height). ID 0 means none yet, -1 that the launch is over.
let private wlPinnedWindow root =
    let mutable id = -1L
    let mutable w = 0
    let mutable h = 0
    if root <> kptrNull then
        spinLockK (wlGate ())
        let pin = kRd32 root WLB_PIN
        let own = kRd32 root WLB_SCOPED <> 0 || kRd32 root WLB_IMAGES <> 0
        if own && pin = wlUnpinned then id <- 0L
        elif own && pin = wlPinned then
            for i = 0 to wlSlots - 1 do
                let ctl = wlSlot root i
                if kRd64 ctl WLB_ID <> 0L &&
                   wlAdmits root (kRd32 ctl WLB_STREAM) (uint32 (kRd32 ctl WLB_SURFACE)) (kRd64 ctl WLB_GENERATION) then
                    id <- kRd64 ctl WLB_ID
                    w <- kRd32 ctl WLB_WIDTH
                    h <- kRd32 ctl WLB_HEIGHT
        spinUnlockK (wlGate ())
    struct (id, w, h)

let hvWaylandBridgeDestroy (root: KPtr) =
    if root <> kptrNull then
        spinLockK (wlGate ())
        let mutable prev = kptrNull
        let mutable cur = wlRoots
        while cur <> kptrNull && cur <> root do
            prev <- cur
            cur <- kRdPtr cur WLB_NEXT
        if cur <> kptrNull then
            if prev = kptrNull then wlRoots <- kRdPtr root WLB_NEXT
            else kWrPtr prev WLB_NEXT (kRdPtr root WLB_NEXT)
            rtWatchChanged wlWindows
        spinUnlockK (wlGate ())
        if bridgeRetired root WLB_WORKER then
            ringFree (kRd32 root WLB_INPUT_RING)
            let stop = kRd32 root WLB_STOP_RING
            if stop <> 0 then ringFree stop
            for i = 0 to wlSlots - 1 do
                let ctl = wlSlot root i
                wlFree (kRd64 ctl WLB_PIXELS_PA)
                wlFree (kRd64 ctl WLB_SPARE)
            pageFreeK root

let hvWaylandBridgeInputRing (ctl: KPtr) =
    if kIsNull ctl || kRd32 ctl WLB_MAGIC <> wlBridgeMagic then 0 else kRd32 ctl WLB_INPUT_RING

/// Zero unless the bridge is dedicated.
let hvWaylandBridgeStopRing (ctl: KPtr) =
    if kIsNull ctl || kRd32 ctl WLB_MAGIC <> wlBridgeMagic then 0 else kRd32 ctl WLB_STOP_RING

/// VM owner only: consume the stop request of a dedicated launch.
let hvWaylandBridgeTakeStop (ctl: KPtr) =
    let stop = hvWaylandBridgeStopRing ctl
    stop <> 0 && ringTryRead stop = wlStopWord

/// The desktop could not show this window. A dedicated launch ends; any other
/// guest keeps running, as before.
let hvWaylandBridgeOpenFailed id =
    spinLockK (wlGate ())
    let struct (root, ctl) = wlLookup id false false
    if id <> 0L && ctl <> kptrNull && kRd32 root WLB_STOP_RING <> 0 then wlReset root ctl
    spinUnlockK (wlGate ())

let hvWaylandBridgeWindow () =
    spinLockK (wlGate ())
    let struct (_, ctl) = wlLookup 0L false true
    let id = if ctl = kptrNull then 0L else kRd64 ctl WLB_ID
    spinUnlockK (wlGate ())
    id

let hvWaylandBridgePushInput id scalar =
    spinLockK (wlGate ())
    let struct (root, ctl) = wlLookup id false false
    if id <> 0L && ctl <> kptrNull then
        if scalar >>> 24 = 0x06 && kRd32 root WLB_STOP_RING <> 0 && kRd32 root WLB_IMAGES = 0 then
            // Closing the window of a dedicated single-window launch ends it immediately.
            wlReset root ctl
        else
            let n = kRd32 root WLB_TICKET
            let off = wlTicket n
            if kRd64 root off = 0L then
                kWr64 root off id
                kWr32 root (off + 8<bytes>) scalar
                if ringTryWriteWake (kRd32 root WLB_INPUT_RING) (wlInputTag ||| n) = 1 then
                    kWr32 root WLB_TICKET ((n + 1) &&& 63)
                else kWr64 root off 0L
    spinUnlockK (wlGate ())

let private wlTakeInput root ticket =
    spinLockK (wlGate ())
    let off = wlTicket (ticket &&& 63)
    let id = kRd64 root off
    kWr64 root off 0L
    let struct (owner, ctl) = wlLookup id false false
    let result =
        if id = 0L || owner <> root then struct (-1, 0u, 0L, 0)
        else
            struct (kRd32 ctl WLB_STREAM, uint32 (kRd32 ctl WLB_SURFACE), kRd64 ctl WLB_GENERATION,
                    kRd32 root (off + 8<bytes>))
    spinUnlockK (wlGate ())
    result

let hvWaylandBridgeState id =
    spinLockK (wlGate ())
    let struct (_, ctl) = wlLookup id false false
    let epoch = if ctl = kptrNull then -1L else kRd64 ctl WLB_EPOCH
    let windows = rtWatchGeneration wlWindows
    let frames = rtWatchGeneration wlFrames
    spinUnlockK (wlGate ())
    struct (epoch, windows, frames)

let hvWaylandBridgeChanged windows frames =
    Choose (WatchChanged (rtWatchSet wlWindows, windows), WatchChanged (rtWatchSet wlFrames, frames))

let hvWaylandBridgeWaitClose id deadline =
    let mutable waiting = true
    while waiting do
        let struct (epoch, windows, _) = hvWaylandBridgeState id
        if epoch < 0L then waiting <- false
        elif syncUntil (WatchChanged (rtWatchSet wlWindows, windows)) deadline = NOT_READY then
            spinLockK (wlGate ())
            let struct (root, ctl) = wlLookup id false false
            if ctl <> kptrNull then wlReset root ctl
            spinUnlockK (wlGate ())
            waiting <- false

// Only the VM worker publishes frames. Select by connection, object ID and
// mapping: different Wayland clients routinely reuse the same object ID, and
// one client may recycle its own.
let private wlSelect root sid surface generation =
    let mutable free = kptrNull
    let mutable found = kptrNull
    if root <> kptrNull then
        spinLockK (wlGate ())
        if wlAdmits root sid surface generation then
            for i = 0 to wlSlots - 1 do
                let ctl = wlSlot root i
                if kRd64 ctl WLB_ID = 0L then free <- ctl
                elif kRd32 ctl WLB_STREAM = sid && uint32 (kRd32 ctl WLB_SURFACE) = surface &&
                     kRd64 ctl WLB_GENERATION = generation then found <- ctl
        if found = kptrNull && free <> kptrNull then
            kWr32 free WLB_STREAM sid
            kWr32 free WLB_SURFACE (int surface)
            kWr64 free WLB_GENERATION generation
            found <- free
        spinUnlockK (wlGate ())
    found

// Allocate or look up a bridge window ID for one rootless accelerated Wayland surface.
let private wlRegisterImageWindow root sid surface generation w h =
    let ctl = wlSelect root sid surface generation
    let mutable id = 0L
    if not (kIsNull ctl) then
        spinLockK (wlGate ())
        if kRd32 root WLB_IMAGES <> 0 && wlAdmits root sid surface generation then
            if kRd64 ctl WLB_ID = 0L then
                kWr32 ctl WLB_WIDTH w
                kWr32 ctl WLB_HEIGHT h
                rtWatchChanged wlWindows
                kWr64 ctl WLB_ID (rtWatchGeneration wlWindows)
            else
                kWr32 ctl WLB_WIDTH w
                kWr32 ctl WLB_HEIGHT h
            id <- kRd64 ctl WLB_ID
        spinUnlockK (wlGate ())
    id

// Pin the one mapping that an accelerated root shows, or find it again. Returns its
// window ID, or 0 for another mapping, another size, or a launch that has ended.
// The desktop is not told: only the vsock worker shows this window.
let private wlPinImage root sid surface generation w h =
    let ctl = wlSelect root sid surface generation
    let mutable id = 0L
    if not (kIsNull ctl) then
        spinLockK (wlGate ())
        if kRd32 root WLB_IMAGES <> 0 && wlAdmits root sid surface generation then
            if kRd32 root WLB_PIN = wlUnpinned then
                kWr32 ctl WLB_WIDTH w
                kWr32 ctl WLB_HEIGHT h
                kWr32 root WLB_PIN_STREAM sid
                kWr32 root WLB_PIN_SURFACE (int surface)
                kWr64 root WLB_PIN_GENERATION generation
                kWr32 root WLB_PIN wlPinned
                rtWatchChanged wlWindows
                kWr64 ctl WLB_ID (rtWatchGeneration wlWindows)
            if kRd32 ctl WLB_WIDTH = w && kRd32 ctl WLB_HEIGHT = h then id <- kRd64 ctl WLB_ID
        spinUnlockK (wlGate ())
    id

let private hvWaylandBridgePublishFrame root (presentation: string) sid (fr: Wayland.CommittedFrame) =
    let dedicated = hvWaylandBridgeStopRing root <> 0
    let scoped = dedicated && kRd32 root WLB_SCOPED <> 0
    // Other surfaces of a dedicated guest keep their protocol session. They
    // just get no window, no pixels and no wake. A scoped launch takes the first
    // toplevel, whatever it calls itself; wlRefuseOthers ends it on a second.
    // An accelerated launch never shows shared-memory pixels.
    let ctl =
        if dedicated && kRd32 root WLB_IMAGES <> 0 then kptrNull
        elif dedicated && not scoped && (fr.AppId.Length = 0 || fr.AppId <> presentation) then kptrNull
        else wlSelect root sid fr.SurfaceId fr.Generation
    let w = min fr.Width wlBridgeMaxW
    let h = min fr.Height wlBridgeMaxH
    if not (kIsNull ctl) && w > 0 && h > 0 && fr.Offset >= 0 && fr.Stride >= w * 4 &&
       int64 fr.Offset + int64 (h - 1) * int64 fr.Stride + int64 w * 4L <= int64 fr.Pixels.Length then
        spinLockK (wlGate ())
        let spare = kRd64 ctl WLB_SPARE
        kWr64 ctl WLB_SPARE 0L
        spinUnlockK (wlGate ())
        let dst = if spare <> 0L then kvaOfPaddr (paddrOf spare) else pageAllocContiguousK wlBridgePixelPages
        if not (kIsNull dst) then
            let rowBytes = w * 4
            let isArgb = fr.Format = WaylandWire.WL_SHM_FORMAT_ARGB8888
            for y = 0 to h - 1 do
                let row = fr.Offset + y * fr.Stride
                for x = 0 to w - 1 do
                    let sp = row + x * 4
                    let alpha = if isArgb then int fr.Pixels.[sp + 3] else 255
                    let bg = (236 * (255 - alpha) + 127) / 255
                    let b = min 255 (int fr.Pixels.[sp] + bg)
                    let g = min 255 (int fr.Pixels.[sp + 1] + bg)
                    let r = min 255 (int fr.Pixels.[sp + 2] + bg)
                    kWr32 dst ((y * rowBytes + x * 4) * 1<bytes>) (b ||| (g <<< 8) ||| (r <<< 16) ||| 0xFF000000)
            let title = if fr.Title.Length > 0 then fr.Title else "Linux App"
            let mutable release = 0L
            spinLockK (wlGate ())
            if not (wlAdmits root sid fr.SurfaceId fr.Generation) then
                // Closed during the copy. Publishing now would reopen it.
                release <- int64 (paddrOfKva dst)
            else
                let prev = kRd64 ctl WLB_PIXELS_PA
                if prev <> 0L then
                    release <- kRd64 ctl WLB_SPARE
                    kWr64 ctl WLB_SPARE prev
                kWr64 ctl WLB_PIXELS_PA (int64 (paddrOfKva dst))
                kWr32 ctl WLB_WIDTH w
                kWr32 ctl WLB_HEIGHT h
                if kRd64 ctl WLB_ID = 0L then
                    if not scoped then
                        let n = min title.Length wlBridgeMaxTitle
                        for i = 0 to n - 1 do
                            let ch = int title.[i]
                            kWr8 ctl (WLB_TITLE_OFF + i * 1<bytes>) (if ch >= 32 && ch < 127 then ch else 63)
                        kWr32 ctl WLB_TITLE_LEN n
                        kWr32 ctl WLB_OPEN_PENDING 1
                    if dedicated then
                        kWr32 root WLB_PIN_STREAM sid
                        kWr32 root WLB_PIN_SURFACE (int fr.SurfaceId)
                        kWr64 root WLB_PIN_GENERATION fr.Generation
                        kWr32 root WLB_PIN wlPinned
                    rtWatchChanged wlWindows
                    kWr64 ctl WLB_ID (rtWatchGeneration wlWindows)
                    if not scoped then wlNotifyOpen ()
                rtWatchChanged wlFrames
                kWr64 ctl WLB_EPOCH (rtWatchGeneration wlFrames)
            spinUnlockK (wlGate ())
            wlFree release

let hvWaylandBridgeTryPopOpen () =
    let chars = Array.zeroCreate<char> wlBridgeMaxTitle
    let label = Array.zeroCreate<char> 32
    spinLockK (wlGate ())
    let struct (root, ctl) = wlLookup 0L true false
    if kIsNull ctl then
        spinUnlockK (wlGate ())
        None
    else
        kWr32 ctl WLB_OPEN_PENDING 0
        let id = kRd64 ctl WLB_ID
        let accent = uint32 (kRd32 root WLB_ACCENT)
        let len = kRd32 root WLB_LABEL_LEN
        for i = 0 to len - 1 do label.[i] <- char (kRd8 root (WLB_LABEL + i * 1<bytes>))
        let struct (_, more) = wlLookup 0L true false
        if more <> kptrNull then wlNotifyOpen ()
        let w = kRd32 ctl WLB_WIDTH
        let h = kRd32 ctl WLB_HEIGHT
        let n = kRd32 ctl WLB_TITLE_LEN
        for i = 0 to n - 1 do chars.[i] <- char (kRd8 ctl (WLB_TITLE_OFF + i * 1<bytes>))
        spinUnlockK (wlGate ())
        Some (id, w, h, System.String(chars.[0 .. n - 1]), System.String(label.[0 .. len - 1]), accent)

let hvWaylandBridgeBlitToBuf id previous buf dstW dstH =
    spinLockK (wlGate ())
    let struct (_, ctl) = wlLookup id false false
    let epoch = if ctl = kptrNull then previous else kRd64 ctl WLB_EPOCH
    if epoch = previous then
        spinUnlockK (wlGate ())
        previous
    else
        let pa = kRd64 ctl WLB_PIXELS_PA
        let srcW = kRd32 ctl WLB_WIDTH
        let srcH = kRd32 ctl WLB_HEIGHT
        kWr64 ctl WLB_PIXELS_PA 0L
        spinUnlockK (wlGate ())
        let src = kvaOfPaddr (paddrOf pa)
        let mutable ok = pa <> 0L
        let mutable y = 0
        while ok && y < dstH do
            let mutable x = 0
            while ok && x < dstW do
                let off = (y * dstW + x) * 4
                let pixels = min (dstW - x) (bufSpan buf off / 4)
                let dst = bufAtPtr buf off (pixels * 4)
                ok <- pixels > 0 && not (kIsNull dst)
                if ok then
                    let n = if y >= srcH then 0 else max 0 (min pixels (srcW - x))
                    if n > 0 then kCopy dst (kAdd src ((y * srcW + x) * 4<bytes>)) (n * 4<bytes>)
                    if n < pixels then kFill32 (kAdd dst (n * 4<bytes>)) (pixels - n) 0xFFECECEC
                    x <- x + pixels
            y <- y + 1
        spinLockK (wlGate ())
        let mutable release = pa
        let struct (_, current) = wlLookup id false false
        if current <> kptrNull then
            if epoch = kRd64 current WLB_EPOCH then
                kWr64 current WLB_PIXELS_PA pa
                release <- 0L
            elif kRd64 current WLB_SPARE = 0L then
                kWr64 current WLB_SPARE pa
                release <- 0L
        spinUnlockK (wlGate ())
        wlFree release
        if ok then epoch else previous

type HvFsSpec =
    { Tag: string
      ReadOnly: bool
      Files: (string * byte[])[] }

let private hvVsockBounceOff = 512<bytes>
let private hvVsockBounceCap = 3584

// Shows one mapping of one guest window until either side ends it. It holds only
// its graphics port and that mapping's ID, never a bridge pointer or a service.
let private waylandWindowProc (gpuPort: GpuPort, id: int64, placed: bool, x: int, y: int, w: int, h: int) =
    bufCapStrict ()
    match (if placed then RawSurface.openClientAt gpuPort x y w h else RawSurface.openClient gpuPort w h) with
    | None ->
        putS "[WAYLAND-WIN] FAIL openClient\n"
        hvWaylandBridgeOpenFailed id
    | Some surface ->
        let mutable last = -1L
        let mutable running = true
        let mutable frames = 0
        putS "[WAYLAND-WIN] ready "; putd w; putS "x"; putd h; nl ()
        while running do
            let struct (epoch, windows, sequence) = hvWaylandBridgeState id
            let mutable pressure = Never
            if epoch < 0L then running <- false
            elif epoch <> last then
                let buffers = bufGeneration ()
                let messages = msgGeneration ()
                let mutable copied = last
                let submitted = RawSurface.presentWith surface (fun buf _ ->
                    copied <- hvWaylandBridgeBlitToBuf id last buf w h
                    copied <> last)
                if submitted then
                    last <- copied
                    frames <- frames + 1
                    if frames <= 2 then
                        putS "[WAYLAND-WIN] frame seq="; putd (int last); nl ()
                else pressure <- Choose (BuffersChanged buffers, MessagesChanged messages)
            if running then
                let wake = Choose (hvWaylandBridgeChanged windows sequence, pressure)
                syncUntil (Choose (RawSurface.inputReady surface, wake)) deadlineNever |> ignore
                let ev = RawSurface.tryPoll surface
                match ev.Scalar with
                | -1 | 0x06000000 ->
                    hvWaylandBridgePushInput id 0x06000000
                    running <- false
                | 0 -> ()
                | s -> hvWaylandBridgePushInput id s
        RawSurface.retire surface
        putS "[WAYLAND-WIN] closed\n"

/// Start the window worker for one mapping, or return zero; the caller then still
/// closes the port and reports the failure. A placed window opens at x, y. Any
/// other is placed by the compositor, and its port can never move again.
let hvWaylandWindowSpawn (placed: bool) (port: GpuPort) (id: int64) (x: int) (y: int) (w: int) (h: int) : ProcIdentity =
    spawnWithEndpointWiring "wayland-window" 0 (heapSize 8388608L<bytes>) 65536L<bytes>
        (fun child ->
            let moved = if placed then gpuMovePort port child else gpuBindPort port child
            if gpuPortAvailable moved then Some (moved, id, placed, x, y, w, h) else None)
        waylandWindowProc

type private HvVsockStreamOut =
    { mutable Buf: byte[]
      mutable Off: int
      mutable Len: int }

// The life of a scoped launch. It only ever moves down this list.
type private HvScopedWindow =
    | NotScoped
    | AwaitingWindow
    | Shown of int64 * ProcIdentity // the pinned window ID and its worker
    | Ended // no grant, listener or window comes back

// One VM's private route to its own GPU worker: requests out, images back. Both
// halves belong to the same process, pinned by its spawn serial. One request is
// outstanding at a time, and any violation closes the route for good.
type private HvExportLane =
    { ExportSend: SendEndpoint
      ExportReceive: RecvEndpoint
      ExportPeer: int
      mutable ExportLast: int // last transaction used
      mutable ExportRefusals: int
      mutable ExportTurn: int // round trips since the worker last served input and control
      mutable ExportOpen: bool }

// Lock-free cross-proc scalars for in-guest DemoV3 orchestration & perf telemetry (RC.md safe).
let mutable demoV3HomeReady = 0
let mutable demoV3AndroidFrames = 0
let mutable demoV3AndroidWinCount = 0
let mutable demoV3AndroidRevoke = 0
let mutable demoV3Win0X = 0
let mutable demoV3Win0Y = 0
let mutable demoV3Win0W = 0
let mutable demoV3Win0H = 0
let mutable demoV3Win1X = 0
let mutable demoV3Win1Y = 0
let mutable demoV3Win1W = 0
let mutable demoV3Win1H = 0
let mutable demoV3LastWinX = 0
let mutable demoV3LastWinY = 0
let mutable demoV3LastWinW = 0
let mutable demoV3LastWinH = 0
let mutable demoV3PresentUsSum = 0L
let mutable demoV3PresentCount = 0
let mutable demoV3MaxPresentUs = 0L
let mutable demoV3FirstFrameUs = 0L

[<Literal>]
let private hvImageMaxSlots = 6

type private HvImageSlot =
    { mutable InUse: bool
      mutable WlSid: int
      mutable WlSurf: uint32
      mutable WlGen: int64
      mutable AppId: string
      mutable CompSid: int
      mutable Serial: int
      mutable Configured: bool
      mutable WinX: int
      mutable WinY: int
      mutable Width: int
      mutable Height: int
      mutable Frames: int
      mutable WinId: int64
      mutable LastLeaseEpoch: uint32
      mutable LastLease: uint32
      mutable StaleSkips: int }

// Rootless multi-window presenter for an accelerated Waydroid appliance.
// Uses a WindowFactory GpuPort so each rootless `waydroid.<pkg>` top-level
// floats in its own native RBT-OS Spine window with zero-copy VirGL presentation!
type private HvImageView =
    { ImageLane: HvExportLane
      ImageRoot: KPtr
      ImageApp: string
      mutable ImagePort: GpuPort // gpuNoPort once spent
      mutable ImageGpu: GpuClient option
      mutable ImageEvents: Event
      ImageSlots: HvImageSlot[]
      mutable NextPlacement: int
      mutable TotalFrames: int
      mutable FirstFrameUs: int64
      mutable LastFpsLogUs: int64
      mutable LastFpsLogFrames: int
      mutable ImageBacklog: bool // Wayland input was left unread to serve the rest
      mutable ShmReported: bool
      mutable ImagesOver: bool } // final

type private HvVsockService =
    { Store: LinuxCompartments.Store
      WlMarking: HvVsock.Rwl1Marking
      ImageView: HvImageView option // Some only for an accelerated appliance
      mutable Scoped: HvScopedWindow
      mutable ScopedWindow: GpuPort // gpuNoPort once spent
      // A device reset spares the private grants. True at first for a VM that has
      // any, and false for good once a queue is set up: no guest packet can come
      // before that.
      mutable KeepGrants: bool
      Presentation: string
      Waylands: HvWayland.Session option[]
      WaylandBridge: KPtr
      Portals: LinuxPortal.Session
      GarconPortal: HvPortal.PortalService option
      SystemLinuxDec: HvVsock.Rct1Decoder
      SystemLinux: LinuxCompartments.SystemLinuxSession
      Bridge: KPtr
      OutBufs: HvVsockStreamOut[]
      mutable ActiveWlStream: int
      mutable ActiveWlSurf: uint32
      mutable ActiveWlGeneration: int64
      mutable WlKbdFocusedSurf: uint32
      mutable LastSystemLinuxStream: int
      mutable SystemLinuxStream: int
      mutable BridgeInFlightSeq: int
      mutable BridgeInFlightStream: int
      mutable WlPointerX: int
      mutable WlPointerY: int
      mutable WlEntered: bool
      mutable WlSerial: uint32
      mutable WlTimeMs: uint32 }

let private hvVsockQueueReply (svc: HvVsockService) (streamId: int) (data: byte[]) : unit =
    let st = svc.OutBufs.[streamId]
    let avail = st.Len - st.Off
    let need = avail + data.Length
    let next = Array.zeroCreate<byte> need
    let mutable i = 0
    while i < avail do
        next.[i] <- st.Buf.[st.Off + i]
        i <- i + 1
    let mutable j = 0
    while j < data.Length do
        next.[avail + j] <- data.[j]
        j <- j + 1
    st.Buf <- next
    st.Off <- 0
    st.Len <- need

let private hvVsockFlushStreamOut (mux: HvVsock.VsockMux) (svc: HvVsockService) (streamId: int) : unit =
    let st = svc.OutBufs.[streamId]
    // Each successful send consumes one of the bounded mux packet slots.
    let mutable sending = st.Off < st.Len
    while sending do
        let sent = HvVsock.hostSend mux streamId st.Buf st.Off (st.Len - st.Off)
        if sent <= 0 then sending <- false
        else
            st.Off <- st.Off + sent
            if st.Off >= st.Len then
                st.Buf <- Array.zeroCreate<byte> 0
                st.Off <- 0
                st.Len <- 0
                sending <- false

// Whether this VM has either private portal profile: a scoped window, or a virtual
// GPU with the portal. An accelerated appliance's window leads to no portal.
let private hvVsockHoldsGrants (spec: HvVsockSpec) : bool =
    spec.Documents.IsSome || spec.PastePort.IsSome ||
    (gpuPortAvailable spec.ScopedWindow && spec.VirglImages.IsNone)

// Request words: transaction, resource, width, height, fourcc, generation (0 asks for
// the current one), minEpoch, minRenderSeq. Reply words: transaction, resource, generation, status, epoch, renderSeq.
let private hvExportRequest = 32
let private hvExportReply = 24
let private hvExportRefused = 0
let private hvExportCurrent = 1
let private hvExportImage = 2 // the only reply with a buffer attached
let private hvExportStale = 3 // rendered earlier than minRenderSeq: skip without GPU present
let private hvExportWait = 4000L<ms>
// Well-formed refusals that a guest may cause before its route closes.
let private hvExportRefusalLimit = 4096
// Wayland bytes taken at a time from an accelerated guest. A commit costs a round
// trip to the GPU worker, and input and VM control must be served in between. One
// frame can still hold many commits, so a guest that exceeds this limit in one read
// loses its route.
let private hvImageReadBytes = 16384
let private hvExportTurnLimit = 64

let private hvPutU32 (value: uint32) =
    if value > 0x7FFFFFFFu then
        putd (int (value / 10u))
        putd (int (value % 10u))
    else putd (int value)

let private hvExportClose (lane: HvExportLane) : unit =
    if lane.ExportOpen then
        lane.ExportOpen <- false
        endpointCloseSend lane.ExportSend |> ignore
        // Also drops a late reply with its image.
        endpointCloseRecv lane.ExportReceive |> ignore

let private hvExportFail (lane: HvExportLane) : unit =
    if lane.ExportOpen then
        hvExportClose lane
        putS "[HV-WAYLAND] err=dmabuf\n"

let private hvExportPaired (lane: HvExportLane) : bool =
    lane.ExportOpen && endpointReceiverForSend lane.ExportSend = lane.ExportPeer &&
    endpointSenderForRecv lane.ExportReceive = lane.ExportPeer

// Ready while no request is outstanding only if the peer is gone or sent something
// unasked. Consumes nothing.
let private hvExportBroken (lane: HvExportLane) : Event =
    Choose (ReceiverClosed lane.ExportSend, EndpointReadable lane.ExportReceive)

// One round trip, as struct (generation, image, epoch, renderSeq, isStale). With wanted = 0 it asks
// for the resource's generation and returns no image. Otherwise the caller owns the image
// of exactly that generation and size, or isStale=true if rendered earlier than (minEpoch, minRenderSeq).
let private hvExportCall (lane: HvExportLane) (resource: uint32) (w: int) (h: int) (fourcc: uint32) (wanted: uint32)
                         (minEpoch: uint32) (minRenderSeq: uint32)
        : struct (uint32 * int * uint32 * uint32 * bool) =
    let mutable generation = 0u
    let mutable image = 0
    let mutable epoch = 0u
    let mutable renderSeq = 0u
    let mutable isStale = false
    if lane.ExportOpen then
        let mutable sound = false
        let message =
            if resource <> 0u && w > 0 && h > 0 && lane.ExportLast < 2147483647 &&
               lane.ExportTurn < hvExportTurnLimit && hvExportPaired lane then
                msgAllocScoped hvExportRequest
            else 0
        if message <> 0 then
            let p = msgPayloadK message
            let transaction = lane.ExportLast + 1
            lane.ExportLast <- transaction
            lane.ExportTurn <- lane.ExportTurn + 1
            kWr32 p 0<bytes> transaction
            kWr32 p 4<bytes> (int resource)
            kWr32 p 8<bytes> w
            kWr32 p 12<bytes> h
            kWr32 p 16<bytes> (int fourcc)
            kWr32 p 20<bytes> (int wanted)
            kWr32 p 24<bytes> (int minEpoch)
            kWr32 p 28<bytes> (int minRenderSeq)
            if endpointTrySendRecordTo lane.ExportSend lane.ExportPeer p (hvExportRequest * 1<bytes>) = 1 then
                let length = syncUntil (endpointRecvEvent lane.ExportReceive) (deadlineInMs hvExportWait)
                if length = hvExportReply && hvExportPaired lane then
                    let struct (status, grant) = endpointReadRecordBuf lane.ExportReceive p (hvExportReply * 1<bytes>)
                    let current = uint32 (kRd32 p 8<bytes>)
                    let answer = kRd32 p 12<bytes>
                    let repEpoch = uint32 (kRd32 p 16<bytes>)
                    let repRenderSeq = uint32 (kRd32 p 20<bytes>)
                    if status = 1 && kRd32 p 0<bytes> = transaction && uint32 (kRd32 p 4<bytes>) = resource then
                        if answer = hvExportRefused && current = 0u && grant = 0 then
                            lane.ExportRefusals <- lane.ExportRefusals + 1
                            sound <- lane.ExportRefusals < hvExportRefusalLimit
                        elif answer = hvExportCurrent && wanted = 0u && current <> 0u && grant = 0 then
                            generation <- current
                            sound <- true
                        elif answer = hvExportStale && wanted <> 0u && current = wanted && grant = 0 then
                            generation <- current
                            epoch <- repEpoch
                            renderSeq <- repRenderSeq
                            isStale <- true
                            sound <- true
                        elif answer = hvExportImage && wanted <> 0u && current = wanted && grant > 0 &&
                             vgpuImageFits grant w h then
                            generation <- current
                            image <- grant
                            epoch <- repEpoch
                            renderSeq <- repRenderSeq
                            sound <- true
                    if grant <> 0 && image = 0 then bufRelease grant
            msgRelease message
        if not sound then hvExportFail lane
    struct (generation, image, epoch, renderSeq, isStale)

let private hvImageMakeSlot () : HvImageSlot =
    { InUse = false; WlSid = -1; WlSurf = 0u; WlGen = 0L; AppId = ""
      CompSid = -1; Serial = -1; Configured = false
      WinX = 0; WinY = 0; Width = 0; Height = 0; Frames = 0; WinId = 0L
      LastLeaseEpoch = 0u; LastLease = 0u; StaleSkips = 0 }

let private isRootlessWaydroidApp (appId: string) : bool =
    appId.Length > 9 &&
    appId.[0] = 'w' && appId.[1] = 'a' && appId.[2] = 'y' && appId.[3] = 'd' &&
    appId.[4] = 'r' && appId.[5] = 'o' && appId.[6] = 'i' && appId.[7] = 'd' &&
    appId.[8] = '.'

let private hvImageTitleForApp (appId: string) : string =
    if appId = "waydroid.com.android.calculator2" then "Calculator"
    elif appId = "waydroid.com.android.settings" then "Settings"
    elif appId = "waydroid.net.minetest.minetest" then "Luanti 3D"
    elif appId = "waydroid.app.organicmaps" || appId = "waydroid.app.organicmaps.web" then "Organic Maps"
    elif appId = "waydroid.org.supertuxkart.stk" then "SuperTuxKart"
    elif appId = "waydroid.org.videolan.vlc" then "VLC Player"
    elif appId = "waydroid.org.schabi.newpipe" then "NewPipe"
    elif appId = "waydroid.com.aurora.store" then "Aurora Store"
    elif appId = "waydroid.org.rbt.gles3d" then "OpenGL ES 3D"
    elif appId = "waydroid.org.lineageos.jelly" then "Browser"
    elif appId.Length > 9 then
        let mutable lastDot = 8
        for i = 9 to appId.Length - 1 do
            if appId.[i] = '.' then lastDot <- i
        let start = lastDot + 1
        let len = min 28 (appId.Length - start)
        if len > 0 then appId.Substring(start, len) else "Android App"
    else "Android App"

let private hvImageSyncTelemetry (view: HvImageView) : unit =
    let mutable cnt = 0
    demoV3Win0W <- 0; demoV3Win0H <- 0
    demoV3Win1W <- 0; demoV3Win1H <- 0
    for i = 0 to view.ImageSlots.Length - 1 do
        let sl = view.ImageSlots.[i]
        if sl.InUse && sl.CompSid >= 0 then
            if cnt = 0 then
                demoV3Win0X <- sl.WinX; demoV3Win0Y <- sl.WinY; demoV3Win0W <- sl.Width; demoV3Win0H <- sl.Height
            elif cnt = 1 then
                demoV3Win1X <- sl.WinX; demoV3Win1Y <- sl.WinY; demoV3Win1W <- sl.Width; demoV3Win1H <- sl.Height
            cnt <- cnt + 1
    demoV3AndroidWinCount <- cnt

// None if the spec has no image route, or one whose halves do not belong to one live
// process. A refused route and its window port are closed here.
let private hvImageViewOpen (spec: HvVsockSpec) : HvImageView option =
    match spec.VirglImages with
    | None -> None
    | Some (exports, images) ->
        bufCapStrict ()
        let peer = endpointReceiverForSend exports
        let lane =
            { ExportSend = exports; ExportReceive = images; ExportPeer = peer
              ExportLast = 0; ExportRefusals = 0; ExportTurn = 0; ExportOpen = true }
        if peer > 0 && hvExportPaired lane && gpuPortAvailable spec.ScopedWindow then
            demoV3AndroidFrames <- 0
            demoV3AndroidWinCount <- 0
            demoV3AndroidRevoke <- 0
            demoV3PresentUsSum <- 0L
            demoV3PresentCount <- 0
            demoV3MaxPresentUs <- 0L
            demoV3FirstFrameUs <- 0L
            Some
                { ImageLane = lane; ImageRoot = spec.WaylandBridge; ImageApp = spec.Presentation
                  ImagePort = spec.ScopedWindow; ImageGpu = None; ImageEvents = Never
                  ImageSlots = Array.init hvImageMaxSlots (fun _ -> hvImageMakeSlot ())
                  NextPlacement = 0; TotalFrames = 0; FirstFrameUs = 0L
                  LastFpsLogUs = 0L; LastFpsLogFrames = 0
                  ImageBacklog = false; ShmReported = false; ImagesOver = false }
        else
            hvExportFail lane
            gpuClosePort spec.ScopedWindow
            None

let private hvImageClearSlot (view: HvImageView) (idx: int) : unit =
    let sl = view.ImageSlots.[idx]
    if sl.InUse then
        match view.ImageGpu with
        | Some gpu when sl.CompSid >= 0 && gpuClientAvailable gpu ->
            gpuDestroyWindow gpu sl.CompSid |> ignore
        | _ -> ()
        sl.InUse <- false
        sl.WlSid <- -1
        sl.WlSurf <- 0u
        sl.WlGen <- 0L
        sl.AppId <- ""
        sl.CompSid <- -1
        sl.Serial <- -1
        sl.Configured <- false
        sl.Width <- 0
        sl.Height <- 0
        sl.Frames <- 0
        sl.WinId <- 0L
        sl.LastLeaseEpoch <- 0u
        sl.LastLease <- 0u
        sl.StaleSkips <- 0
        hvImageSyncTelemetry view

// End the launch: ask for the VM to stop, then close the route and all rootless windows.
let private hvImageViewClose (view: HvImageView) : unit =
    if not view.ImagesOver then
        view.ImagesOver <- true
        view.ImageBacklog <- false
        spinLockK (wlGate ())
        wlEnd view.ImageRoot
        spinUnlockK (wlGate ())
        hvExportClose view.ImageLane
        let port = view.ImagePort
        view.ImagePort <- gpuNoPort
        gpuClosePort port
        for i = 0 to view.ImageSlots.Length - 1 do
            hvImageClearSlot view i
        match view.ImageGpu with
        | None -> ()
        | Some gpu ->
            view.ImageGpu <- None
            view.ImageEvents <- Never
            gpuClose gpu
            putS "[WAYLAND-WIN] closed\n"

let private hvImageEnsureGpu (view: HvImageView) : GpuClient option =
    match view.ImageGpu with
    | Some gpu when gpuClientAvailable gpu -> Some gpu
    | Some _ -> None
    | None ->
        if not (gpuPortAvailable view.ImagePort) then None
        else
            let port = view.ImagePort
            view.ImagePort <- gpuNoPort
            let gpu = gpuOpen port
            if gpuClientAvailable gpu then
                view.ImageGpu <- Some gpu
                view.ImageEvents <- gpuFrameEvents gpu
                Some gpu
            else
                putS "[WAYLAND-WIN] FAIL gpuOpen\n"
                None

let private hvImageFindSlotByWayland (view: HvImageView) (sid: int) (surface: uint32) (generation: int64) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < view.ImageSlots.Length do
        let sl = view.ImageSlots.[i]
        if sl.InUse && sl.WlSid = sid && sl.WlSurf = surface && sl.WlGen = generation then found <- i
        i <- i + 1
    found

let private hvImageFindSlotByCompSid (view: HvImageView) (compSid: int) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < view.ImageSlots.Length do
        let sl = view.ImageSlots.[i]
        if sl.InUse && sl.CompSid = compSid then found <- i
        i <- i + 1
    found

let private hvImageHandleOneEvent (view: HvImageView) (gpu: GpuClient) (length: int) : unit =
    let msg = gpuClientReadEvent gpu length
    if msg > 0 then
        let p = msgPayloadK msg
        if length >= 12 then
            let evSid = kRd32 p 8<bytes>
            let idx = hvImageFindSlotByCompSid view evSid
            if idx >= 0 then
                let sl = view.ImageSlots.[idx]
                if length = COMP_EV_CONFIGURE_SIZE && compMsgOk p COMP_EV_CONFIGURE_HDR = 1 then
                    let q = kStruct<CompEvConfigure> p
                    if q.Serial >= 0 && q.Serial >= sl.Serial then
                        sl.Serial <- q.Serial
                        sl.Configured <- (q.W = sl.Width && q.H = sl.Height)
                elif length = COMP_EV_CLOSE_SIZE && compMsgOk p COMP_EV_CLOSE_HDR = 1 then
                    if sl.WinId <> 0L then hvWaylandBridgePushInput sl.WinId 0x06000000
                    hvImageClearSlot view idx
                elif length = COMP_EV_FOCUS_SIZE && compMsgOk p COMP_EV_FOCUS_HDR = 1 then
                    let q = kStruct<CompEvFocus> p
                    if sl.WinId <> 0L && (q.In = 0 || q.In = 1) then
                        hvWaylandBridgePushInput sl.WinId (0x05000000 ||| q.In)
                elif length = COMP_EV_KEY_SIZE && compMsgOk p COMP_EV_KEY_HDR = 1 then
                    let q = kStruct<CompEvKey> p
                    if sl.WinId <> 0L && q.Code > 0 && q.Code <= 0xFFFF && q.Value >= 0 && q.Value <= 2 then
                        hvWaylandBridgePushInput sl.WinId (0x01000000 ||| (q.Value <<< 16) ||| q.Code)
                elif length = COMP_EV_POINTER_SIZE && compMsgOk p COMP_EV_POINTER_HDR = 1 then
                    let q = kStruct<CompEvPointer> p
                    if sl.WinId <> 0L then
                        let x = max 0 (min (sl.Width - 1) (q.X >>> 8))
                        let y = max 0 (min (sl.Height - 1) (q.Y >>> 8))
                        hvWaylandBridgePushInput sl.WinId (0x02000000 ||| (y <<< 12) ||| x)
                elif length = COMP_EV_BUTTON_SIZE && compMsgOk p COMP_EV_BUTTON_HDR = 1 then
                    let q = kStruct<CompEvButton> p
                    if sl.WinId <> 0L && q.Code >= 0x110 && q.Code <= 0x114 && (q.Value = 0 || q.Value = 1) then
                        hvWaylandBridgePushInput sl.WinId (0x03000000 ||| (q.Value <<< 16) ||| q.Code)
                elif length = COMP_EV_AXIS_SIZE && compMsgOk p COMP_EV_AXIS_HDR = 1 then
                    let q = kStruct<CompEvAxis> p
                    if sl.WinId <> 0L then
                        let dy = int (max (-2048L) (min 2047L (-(int64 q.Wheel)))) &&& 0xFFF
                        hvWaylandBridgePushInput sl.WinId (0x04000000 ||| dy)
        msgRelease msg

let private hvImagePickPlacement (view: HvImageView) (appId: string) (w: int) (h: int) : struct (int * int) =
    // Place rootless Android Spine windows cleanly with full clearance for:
    //   - Top Prism panel (~48px)
    //   - Spine detached vertical left titlebar tab (~34px + 6px gap)
    // Stagger Calculator and Settings so multiple floating Spine windows remain visible!
    let rawX, rawY =
        if appId = "waydroid.org.supertuxkart.stk" || appId = "waydroid.net.minetest.minetest" then
            72, 84
        elif appId = "waydroid.app.organicmaps.web" || appId = "waydroid.app.organicmaps" then
            max 72 (1248 - w), 136
        elif appId = "waydroid.org.videolan.vlc" || appId = "waydroid.org.schabi.newpipe" || appId = "waydroid.com.aurora.store" then
            max 72 ((1280 - w) / 2), 112
        else
            let n = view.NextPlacement
            view.NextPlacement <- (n + 1) &&& 3
            match n with
            | 0 -> 72, 84
            | 1 -> max 72 (1248 - w), 136
            | 2 -> max 72 ((1280 - w) / 2), 112
            | _ -> 120, 140
    let x = max 64 (min (1268 - w) rawX)
    let y = max 68 (min (788 - h) rawY)
    struct (x, y)

let private hvImageOpenSlot (view: HvImageView) (sid: int) (surface: uint32) (generation: int64) (appId: string) (w: int) (h: int) : int =
    match hvImageEnsureGpu view with
    | None -> -1
    | Some gpu ->
        // Reuse free slot (or reclaim same appId if it remapped)
        let mutable freeIdx = -1
        for i = 0 to view.ImageSlots.Length - 1 do
            let sl = view.ImageSlots.[i]
            if sl.InUse && sl.AppId = appId && (sl.WlSid <> sid || sl.WlSurf <> surface || sl.WlGen <> generation) then
                hvImageClearSlot view i
            if freeIdx < 0 && not view.ImageSlots.[i].InUse then freeIdx <- i
        if freeIdx < 0 then -1
        else
            let struct (x, y) = hvImagePickPlacement view appId w h
            let factory = windowFactory gpu
            let compSid = factory.Create(w, h, COMP_F_OPAQUE ||| COMP_F_DECORATED, x, y)
            if compSid < 0 then
                putS "[WAYLAND-WIN] FAIL factory.Create\n"
                -1
            else
                let sl = view.ImageSlots.[freeIdx]
                sl.InUse <- true
                sl.WlSid <- sid
                sl.WlSurf <- surface
                sl.WlGen <- generation
                sl.AppId <- appId
                sl.CompSid <- compSid
                sl.Serial <- -1
                sl.Configured <- false
                sl.WinX <- x
                sl.WinY <- y
                sl.Width <- w
                sl.LastLeaseEpoch <- 0u
                sl.LastLease <- 0u
                sl.StaleSkips <- 0
                sl.Height <- h
                sl.Frames <- 0
                sl.WinId <- wlRegisterImageWindow view.ImageRoot sid surface generation w h
                // Wait for COMP_EV_CONFIGURE on this CompSid
                let deadline = deadlineInMs 5000L<ms>
                let mutable steps = 0
                while not sl.Configured && steps < 128 && not (deadlinePassed deadline) && gpuClientAvailable gpu do
                    let n = syncUntil view.ImageEvents deadline
                    if n = NOT_READY || n = ENDPOINT_CLOSED then steps <- 128
                    else hvImageHandleOneEvent view gpu n
                    steps <- steps + 1
                if not sl.Configured then
                    hvImageClearSlot view freeIdx
                    putS "[WAYLAND-WIN] FAIL configure\n"
                    -1
                else
                    let title = hvImageTitleForApp appId
                    let tlen = min 32 title.Length
                    if tlen > 0 then
                        titleWindow gpu compSid tlen (fun i -> int title.[i] &&& 0xFF) |> ignore
                    demoV3LastWinX <- x; demoV3LastWinY <- y; demoV3LastWinW <- w; demoV3LastWinH <- h
                    hvImageSyncTelemetry view
                    putcLineAcquire ()
                    putS "[WAYLAND-WIN] rootless open app="; putS appId
                    putS " title="; putS title
                    putS " pos="; putd x; putS ","; putd y
                    putS " size="; putd w; putS "x"; putd h
                    nl ()
                    putcLineRelease ()
                    freeIdx

let mutable private hvSkipLogs = 0
let mutable private hvAppIdLogs = 0

// Show one committed image in a rootless Android Spine window.
// Ignores non-app surfaces (like calibration "Waydroid" or empty app_id).
let private hvImagePresent (view: HvImageView) (sid: int) (surface: uint32) (generation: int64) (appId: string)
                           (buffer: Wayland.DmaBuffer) : bool =
    if hvAppIdLogs < 16 then
        hvAppIdLogs <- hvAppIdLogs + 1
        putcLineAcquire ()
        putS "[WAYLAND-WIN] commit app_id="; putS (if appId.Length > 0 then appId else "<empty>")
        putS " res="; hvPutU32 buffer.Resource
        putS " size="; putd buffer.Width; putS "x"; putd buffer.Height
        nl ()
        putcLineRelease ()
    if not (isRootlessWaydroidApp appId) then true
    elif view.ImagesOver then false
    else
        let w = buffer.Width
        let h = buffer.Height
        let mutable accepted = false
        let mutable skipped = false
        let t0 = nowUs ()
        if w > 0 && w <= wlBridgeMaxW && h > 0 && h <= wlBridgeMaxH && buffer.Generation <> 0u then
            let preIdx = hvImageFindSlotByWayland view sid surface generation
            let minEpoch, minRenderSeq =
                if preIdx >= 0 && view.ImageSlots.[preIdx].Width = w && view.ImageSlots.[preIdx].Height = h then
                    view.ImageSlots.[preIdx].LastLeaseEpoch, view.ImageSlots.[preIdx].LastLease
                else 0u, 0u
            let struct (_, image, epoch, renderSeq, isStale) =
                hvExportCall view.ImageLane buffer.Resource w h buffer.Fourcc buffer.Generation minEpoch minRenderSeq
            if isStale then
                if preIdx >= 0 then view.ImageSlots.[preIdx].StaleSkips <- view.ImageSlots.[preIdx].StaleSkips + 1
                skipped <- hvExportPaired view.ImageLane
            elif image <= 0 then
                // Unrendered or detached transition buffer in multi-window mode: skip without killing VM.
                skipped <- hvExportPaired view.ImageLane
                if hvSkipLogs < 12 then
                    hvSkipLogs <- hvSkipLogs + 1
                    putcLineAcquire ()
                    putS "[WAYLAND-WIN] skip unrendered app="; putS appId
                    putS " res="; hvPutU32 buffer.Resource
                    putS " size="; putd w; putS "x"; putd h
                    nl ()
                    putcLineRelease ()
            else
                let mutable idx = hvImageFindSlotByWayland view sid surface generation
                if idx >= 0 && (view.ImageSlots.[idx].Width <> w || view.ImageSlots.[idx].Height <> h) then
                    hvImageClearSlot view idx
                    idx <- -1
                if idx < 0 then
                    idx <- hvImageOpenSlot view sid surface generation appId w h
                if idx >= 0 then
                    match view.ImageGpu with
                    | Some gpu when gpuClientAvailable gpu ->
                        let sl = view.ImageSlots.[idx]
                        if epoch <> 0u && renderSeq <> 0u && sl.LastLeaseEpoch = epoch && renderSeq < sl.LastLease then
                            // Stale swapchain buffer rendered earlier than the latest presented frame:
                            // keep the newer frame on screen instead of jumping backwards in time.
                            sl.StaleSkips <- sl.StaleSkips + 1
                            skipped <- true
                        elif sl.Configured && hvExportPaired view.ImageLane && vgpuImageFits image w h then
                            accepted <- (gpuPresentFrame gpu sl.CompSid sl.Serial image (w * 4) true = 1)
                            if accepted then
                                if epoch <> 0u && renderSeq <> 0u then
                                    sl.LastLeaseEpoch <- epoch
                                    sl.LastLease <- renderSeq
                                sl.Frames <- sl.Frames + 1
                                view.TotalFrames <- view.TotalFrames + 1
                                demoV3AndroidFrames <- view.TotalFrames
                                demoV3LastWinX <- sl.WinX; demoV3LastWinY <- sl.WinY
                                demoV3LastWinW <- sl.Width; demoV3LastWinH <- sl.Height
                                let now = int64 (nowUs ())
                                let dt = now - int64 t0
                                demoV3PresentUsSum <- demoV3PresentUsSum + dt
                                demoV3PresentCount <- demoV3PresentCount + 1
                                if dt > demoV3MaxPresentUs then demoV3MaxPresentUs <- dt
                                if view.FirstFrameUs = 0L then
                                    view.FirstFrameUs <- now
                                    view.LastFpsLogUs <- now
                                    demoV3FirstFrameUs <- now
                                if sl.Frames <= 2 || view.TotalFrames % 60 = 0 then
                                    let winDtUs = max 1L (now - view.LastFpsLogUs)
                                    let fps10 = if view.TotalFrames > view.LastFpsLogFrames then (int64 (view.TotalFrames - view.LastFpsLogFrames) * 10000000L) / winDtUs else 0L
                                    if view.TotalFrames % 60 = 0 then
                                        view.LastFpsLogUs <- now
                                        view.LastFpsLogFrames <- view.TotalFrames
                                    putcLineAcquire ()
                                    putS "[WAYLAND-WIN] rootless frame app="; putS appId
                                    putS " total="; putd view.TotalFrames
                                    putS " size="; putd w; putS "x"; putd h
                                    putS " present-us="; putd (int dt)
                                    if fps10 > 0L then
                                        putS " fps="; putd (int (fps10 / 10L)); putS "."; putd (int (fps10 % 10L))
                                    if sl.StaleSkips > 0 then
                                        putS " stale-skips="; putd sl.StaleSkips
                                    nl ()
                                    putcLineRelease ()
                    | _ -> ()
                bufRelease image
        if skipped then true
        elif not accepted then
            putS "[WAYLAND-WIN] FAIL export\n"
            hvExportClose view.ImageLane
            spinLockK (wlGate ())
            wlEnd view.ImageRoot
            spinUnlockK (wlGate ())
            false
        else true

let private hvImageRetireMissing (view: HvImageView) (sid: int) (srv: Wayland.WaylandServer option) : unit =
    for i = 0 to view.ImageSlots.Length - 1 do
        let sl = view.ImageSlots.[i]
        if sl.InUse && sl.WlSid = sid then
            let mutable live = false
            match srv with
            | None -> ()
            | Some server ->
                let mutable j = 0
                while j < server.Surfaces.Length && not live do
                    let s = server.Surfaces.[j]
                    live <- s.InUse && s.SurfaceId = sl.WlSurf && s.ToplevelId <> 0u &&
                            (match s.RawFrame with Some r -> r.Generation = sl.WlGen | None -> false)
                    j <- j + 1
            if not live then
                putcLineAcquire ()
                putS "[WAYLAND-WIN] rootless retired app="; putS sl.AppId; nl ()
                putcLineRelease ()
                hvImageClearSlot view i

let private hvImageBackend (view: HvImageView) (sid: int) : Wayland.DmaBackend =
    let query resource w h fourcc =
        let struct (generation, _, _, _, _) = hvExportCall view.ImageLane resource w h fourcc 0u 0u 0u
        generation
    { Query = query; Present = hvImagePresent view sid }

// Drain up to 16 compositor events per turn across all rootless Android Spine windows.
let private hvImagePoll (svc: HvVsockService) : unit =
    match svc.ImageView with
    | Some view when not view.ImagesOver ->
        match view.ImageGpu with
        | None -> ()
        | Some gpu ->
            let mutable count = 0
            let mutable more = true
            while more && count < 16 && gpuClientAvailable gpu do
                let n = trySync view.ImageEvents
                if n = NOT_READY || n = ENDPOINT_CLOSED then more <- false
                else
                    hvImageHandleOneEvent view gpu n
                    count <- count + 1
    | _ -> ()

let private hvImageBeginTurn (svc: HvVsockService) : unit =
    match svc.ImageView with
    | Some view -> view.ImageLane.ExportTurn <- 0
    | None -> ()

let private hvImageTurnUsed (svc: HvVsockService) : bool =
    match svc.ImageView with
    | Some view -> view.ImageLane.ExportTurn > 0
    | None -> false

let private hvImageSetBacklog (svc: HvVsockService) (left: bool) : unit =
    match svc.ImageView with
    | Some view -> view.ImageBacklog <- left && not view.ImagesOver
    | None -> ()

let private hvImageBacklogged (svc: HvVsockService) : bool =
    match svc.ImageView with
    | Some view -> view.ImageBacklog
    | None -> false

let private createGarconPortalService (spec: HvVsockSpec) : HvPortal.PortalService option =
    if not spec.GarconPortal then None
    else
        let label = if spec.Marking.Label.Length > 0 then spec.Marking.Label else "LINUX-VENUS"
        let badge = HvPortal.CoKernel label
        let memBacking = VfsScope.memStore ()
        let uiPort : HvPortal.PowerboxUiPort = {
            PromptOpenFile = fun _b prompt ->
                let leaf = if prompt.SuggestedName.Length > 0 then prompt.SuggestedName else "document.txt"
                let segs = [| leaf |]
                let sample = HvVsock.asciiToBytes ("RBT-OS Powerbox single-file VfsScope grant: " + leaf + "\n")
                memBacking.WriteFile segs sample |> ignore
                HvPortal.FileApproved (leaf, memBacking, segs, false)
            PromptSaveFile = fun _b prompt ->
                let leaf = if prompt.SuggestedName.Length > 0 then prompt.SuggestedName else "output.txt"
                let segs = [| leaf |]
                HvPortal.FileApproved (leaf, memBacking, segs, true)
            PromptOpenUrl = fun _b _url -> HvPortal.PortalApproved
            LaunchHostBrowser = fun b url ->
                putcLineAcquire ()
                putS "[HV-PORTAL] Powerbox OpenUrl approved badge="; putS (HvPortal.badgeTag b)
                putS " url="; putS url; nl ()
                putcLineRelease ()
                true
            OnDesktopAppRegistered = fun app ->
                putcLineAcquire ()
                putS "[HV-PORTAL] desktop app registered id="; putS app.AppId
                putS " badge="; putS app.BadgeTag; nl ()
                putcLineRelease ()
            OnDesktopAppRemoved = fun _ -> ()
            OnAppLaunched = fun _ _ _ -> true
        }
        let factory = HvPortal.createSingleFileGrantFactory ()
        match HvPortal.createPortalCap (int64 spec.GuestCid) badge HvPortal.defaultPortalRights uiPort factory None with
        | HvCaps.Err _ -> None
        | HvCaps.Ok rootCap ->
            match HvPortal.attenuatePortalCap rootCap HvPortal.defaultPortalRights with
            | HvCaps.Err _ ->
                HvPortal.revokePortalCap rootCap
                None
            | HvCaps.Ok attCap ->
                match HvPortal.createPortalService attCap with
                | HvCaps.Err _ ->
                    HvPortal.revokePortalCap rootCap
                    None
                | HvCaps.Ok svc ->
                    putS "[HV-PORTAL] garcon Powerbox portal ready (vsock:5001 badge="; putS label; putS ")\n"
                    Some svc

let private hvVsockCreateService (spec: HvVsockSpec) : HvVsockService option =
    wlBind spec
    let images = hvImageViewOpen spec
    let store = LinuxCompartments.createStore ()
    LinuxCompartments.seedDefaultCompartments store
    // Both conversions consume the moved grant. A refused one leaves no route.
    let documents =
        match spec.Documents with
        | None -> None
        | Some cap ->
            match PowerboxRpc.client cap with
            | VfsScope.Ok client -> Some client
            | VfsScope.Err _ -> None
    let paste =
        match spec.PastePort with
        | None -> None
        | Some port ->
            let client = PasteWire.connect port
            // One transaction per stream, over a client that lasts until reset.
            Some ((fun () -> LinuxPaste.openStream client), (fun () -> Paste.close client))
    let waylands = Array.create HvVsock.maxStreams (None: HvWayland.Session option)
    let outBufs = Array.zeroCreate<HvVsockStreamOut> HvVsock.maxStreams
    for i = 0 to HvVsock.maxStreams - 1 do
        outBufs.[i] <- { Buf = Array.zeroCreate<byte> 0; Off = 0; Len = 0 }
    let compId = if spec.CompartmentId.Length > 0 then spec.CompartmentId else LinuxCompartments.SystemLinuxId
    if spec.VirglImages.IsSome && images.IsNone then None
    else
      Some
        { Store = store
          WlMarking = spec.Marking
          ImageView = images
          Scoped = (if gpuPortAvailable spec.ScopedWindow && images.IsNone then AwaitingWindow else NotScoped)
          ScopedWindow = (if images.IsNone then spec.ScopedWindow else gpuNoPort)
          KeepGrants = (hvVsockHoldsGrants spec || images.IsSome)
          Presentation = spec.Presentation
          Waylands = waylands
          WaylandBridge = spec.WaylandBridge
          Portals = LinuxPortal.createSession documents paste
          GarconPortal = createGarconPortalService spec
          SystemLinuxDec = HvVsock.createRct1Decoder 327680
          SystemLinux = LinuxCompartments.createSystemLinuxSession store compId
          Bridge = spec.SystemLinuxBridge
          OutBufs = outBufs
          ActiveWlStream = -1
          ActiveWlSurf = 0u
          ActiveWlGeneration = 0L
          WlKbdFocusedSurf = 0u
          LastSystemLinuxStream = -1
          SystemLinuxStream = -1
          BridgeInFlightSeq = 0
          BridgeInFlightStream = -1
          WlPointerX = 0
          WlPointerY = 0
          WlEntered = false
          WlSerial = 1u
          WlTimeMs = 1u }

let private hvVsockFailBridgeInFlight (svc: HvVsockService) (reasonJson: string) : unit =
    if svc.BridgeInFlightSeq > 0 then
        hvSystemLinuxBridgeComplete svc.Bridge svc.BridgeInFlightSeq HvVsock.RCT1_RESP_ERR (HvVsock.asciiToBytes reasonJson)
        svc.BridgeInFlightSeq <- 0
        svc.BridgeInFlightStream <- -1

let private hvVsockEnsureWaylandStream (svc: HvVsockService) (sid: int) : HvWayland.Session =
    match svc.Waylands.[sid] with
    | Some srv -> srv
    | None ->
        let rwl1 =
            HvVsock.createRwl1Session svc.WlMarking HvVsock.RWL1_DEFAULT_MAX_POOLS
                (8UL * 1024UL * 1024UL) (24UL * 1024UL * 1024UL) true 262144
        rwl1.OnCommit <- fun ev ->
            if ev.CommitSeq <= 6 || ev.CommitSeq % 120 = 0 then
                putcLineAcquire ()
                putS "[HV-VSOCK] rwl1 commit seq="; putd ev.CommitSeq
                putS " label="; putS ev.Marking.Label
                putS " ssd="; putd (if ev.Marking.ForceSsd then 1 else 0)
                putS " pools="; putd ev.ActivePools
                putS " poolBytes="; putd (int ev.TotalPoolBytes)
                putS " commits="; putd ev.SurfaceCommits
                nl ()
                putcLineRelease ()
        let srv =
            match svc.ImageView with
            | Some view -> HvWayland.createDmaServer rwl1 (hvImageBackend view sid)
            | None -> HvWayland.createServer rwl1
        // No host resize has been requested yet. Let the client choose its
        // initial geometry instead of resizing every X11 window on map.
        srv.Protocol.DefaultWidth <- 0
        srv.Protocol.DefaultHeight <- 0
        svc.Waylands.[sid] <- Some srv
        srv

// True while this exact mapping of a toplevel is up. A surface remapped under
// the same object ID, even within one read, has another generation.
let private wlMapped (s: Wayland.SurfaceEntry) (surface: uint32) (generation: int64) =
    s.InUse && s.SurfaceId = surface && s.ToplevelId <> 0u &&
    (match s.RawFrame with
     | Some raw -> raw.Generation = generation
     | None -> false)

// Only the VM worker retires streams. A detached copy is returned by the
// desktop only if its generation still matches; otherwise it is freed.
let private wlRetireMissing root sid (srv: Wayland.WaylandServer option) =
    if root <> kptrNull then
        for i = 0 to wlSlots - 1 do
            let ctl = wlSlot root i
            let mutable pixels = 0L
            let mutable spare = 0L
            spinLockK (wlGate ())
            if kRd32 ctl WLB_STREAM = sid then
                let surface = uint32 (kRd32 ctl WLB_SURFACE)
                let generation = kRd64 ctl WLB_GENERATION
                let mutable live = false
                match srv with
                | None -> ()
                | Some server ->
                    let mutable j = 0
                    while j < server.Surfaces.Length && not live do
                        live <- wlMapped server.Surfaces.[j] surface generation
                        j <- j + 1
                if not live then
                    if kRd64 ctl WLB_ID <> 0L then wlReset root ctl
                    pixels <- kRd64 ctl WLB_PIXELS_PA
                    spare <- kRd64 ctl WLB_SPARE
                    kWr64 ctl WLB_PIXELS_PA 0L
                    kWr64 ctl WLB_SPARE 0L
            spinUnlockK (wlGate ())
            wlFree pixels
            wlFree spare

// A scoped launch has one window. A second mapped toplevel, on any stream, ends
// it. This reads the surfaces, since a guest can overflow the commit queue.
let private wlRefuseOthers root sid (srv: Wayland.WaylandServer) =
    if root <> kptrNull then
        spinLockK (wlGate ())
        if kRd32 root WLB_SCOPED <> 0 && kRd32 root WLB_PIN = wlPinned then
            let mutable others = false
            for i = 0 to srv.Surfaces.Length - 1 do
                let s = srv.Surfaces.[i]
                if s.InUse && s.ToplevelId <> 0u then
                    match s.RawFrame with
                    | Some raw -> if not (wlAdmits root sid s.SurfaceId raw.Generation) then others <- true
                    | None -> ()
            if others then wlEnd root
        spinUnlockK (wlGate ())

let private hvVsockResetWaylandStream (svc: HvVsockService) (sid: int) : unit =
    svc.Waylands.[sid] <- None
    wlRetireMissing svc.WaylandBridge sid None
    Option.iter (fun view -> hvImageRetireMissing view sid None) svc.ImageView
    if svc.ActiveWlStream = sid then
        svc.ActiveWlStream <- -1
        svc.ActiveWlSurf <- 0u
        svc.ActiveWlGeneration <- 0L
        svc.WlKbdFocusedSurf <- 0u
        svc.WlEntered <- false

let private hvVsockResetWayland (svc: HvVsockService) : unit =
    for i = 0 to HvVsock.maxStreams - 1 do
        hvVsockResetWaylandStream svc i
    svc.ActiveWlStream <- -1
    svc.ActiveWlSurf <- 0u
    svc.ActiveWlGeneration <- 0L
    svc.WlKbdFocusedSurf <- 0u
    svc.WlEntered <- false

let private hvVsockNextWlSerial (svc: HvVsockService) : uint32 =
    let s = svc.WlSerial
    svc.WlSerial <- if s = 0xFFFFFFFFu then 1u else s + 1u
    s

let private hvVsockFindWlObj (srv: Wayland.WaylandServer) (kind: Wayland.ObjKind) =
    let mutable found = 0u
    let mutable version = 0u
    let mutable i = 0
    while i < srv.Objects.Length && found = 0u do
        let o = srv.Objects.[i]
        if o.InUse && o.Kind = kind then
            found <- o.Id
            version <- o.Version
        i <- i + 1
    struct (found, version)

let private hvVsockIsWlToplevel (srv: Wayland.WaylandServer) (surfId: uint32) (generation: int64) : bool =
    let mutable found = false
    let mutable i = 0
    while i < srv.Surfaces.Length && not found do
        found <- wlMapped srv.Surfaces.[i] surfId generation
        i <- i + 1
    found

let private hvVsockFindWlToplevel (srv: Wayland.WaylandServer) (preferSurfId: uint32) (generation: int64) : struct (uint32 * uint32 * int * int) =
    let mutable sid = 0u
    let mutable tlid = 0u
    let mutable gx = 0
    let mutable gy = 0
    let mutable i = 0
    if preferSurfId <> 0u then
        while i < srv.Surfaces.Length && tlid = 0u do
            let s = srv.Surfaces.[i]
            if wlMapped s preferSurfId generation then
                sid <- s.SurfaceId
                tlid <- s.ToplevelId
                if s.GeoW > 0 && s.GeoH > 0 && s.GeoX >= 0 && s.GeoY >= 0 then
                    gx <- s.GeoX
                    gy <- s.GeoY
            i <- i + 1
    struct (sid, tlid, gx, gy)

let private hvVsockFlushWaylandOut (mux: HvVsock.VsockMux) (svc: HvVsockService) (srv: HvWayland.Session) (sid: int) : unit =
    let outFrames = HvWayland.drainOutFrames srv
    if outFrames.Length > 0 then
        for fi = 0 to outFrames.Length - 1 do
            hvVsockQueueReply svc sid outFrames.[fi]
        hvVsockFlushStreamOut mux svc sid
        if svc.WlTimeMs < 5u then
            putcLineAcquire ()
            putS "[HV-WAYLAND] tx frames="; putd outFrames.Length
            putS " sid="; putd sid
            nl ()
            putcLineRelease ()

// False once a protocol error has reset the stream.
let private hvVsockFeedWayland (mux: HvVsock.VsockMux) (svc: HvVsockService) (sid: int) (rxBuf: byte[]) (got: int) : bool =
    let session = hvVsockEnsureWaylandStream svc sid
    match HvWayland.feedRwl1Bytes session rxBuf 0 got with
    | Ok () ->
        hvVsockFlushWaylandOut mux svc session sid
        wlRetireMissing svc.WaylandBridge sid (Some session.Protocol)
        Option.iter (fun view -> hvImageRetireMissing view sid (Some session.Protocol)) svc.ImageView
        let commits = Wayland.drainCommittedFrames session.Protocol
        for ci = 0 to commits.Length - 1 do
            let cf = commits.[ci]
            // A commit from before a remap in this same read is already stale.
            match svc.ImageView with
            | Some view ->
                // Only shared memory is queued here. It is never shown instead of an image.
                if cf.AppId.Length > 0 && cf.AppId = view.ImageApp && not view.ShmReported then
                    view.ShmReported <- true
                    putS "[HV-WAYLAND] err=shm refused\n"
            | None when hvVsockIsWlToplevel session.Protocol cf.SurfaceId cf.Generation ->
                putcLineAcquire ()
                putS "[HV-WAYLAND] commit surf="; putd (int cf.SurfaceId)
                putS " sid="; putd sid
                putS " "; putd cf.Width; putS "x"; putd cf.Height
                putS " title="; putS cf.Title
                nl ()
                putcLineRelease ()
                hvWaylandBridgePublishFrame svc.WaylandBridge svc.Presentation sid cf
            | None -> ()
        wlRefuseOthers svc.WaylandBridge sid session.Protocol
        hvVsockFlushWaylandOut mux svc session sid
        true
    | Error err ->
        putcLineAcquire ()
        putS "[HV-WAYLAND] err="; putS err
        putS " sid="; putd sid
        putS " label="; putS svc.WlMarking.Label
        nl ()
        putcLineRelease ()
        HvVsock.hostReset mux sid |> ignore
        hvVsockResetWaylandStream svc sid
        false

let private hvVsockPumpWaylandInput (mux: HvVsock.VsockMux) (svc: HvVsockService) ticket : unit =
    let struct (sid, target, generation, scalar) = wlTakeInput svc.WaylandBridge ticket
    if sid >= 0 && HvVsock.streamState mux sid = HvVsock.Connected then
        match svc.Waylands.[sid] with
        | None -> ()
        | Some session ->
            let srv = session.Protocol
            let struct (ptrId, ptrVersion) = hvVsockFindWlObj srv Wayland.ObjPointer
            let struct (kbdId, _) = hvVsockFindWlObj srv Wayland.ObjKeyboard
            let struct (surfId, tlId, geoX, geoY) = hvVsockFindWlToplevel srv target generation
            if surfId <> 0u && (sid <> svc.ActiveWlStream || surfId <> svc.ActiveWlSurf ||
                                generation <> svc.ActiveWlGeneration) then
                let old = svc.ActiveWlStream
                if old >= 0 then
                    match svc.Waylands.[old] with
                    | Some previous when hvVsockIsWlToplevel previous.Protocol svc.ActiveWlSurf svc.ActiveWlGeneration ->
                        let prev = previous.Protocol
                        let struct (keyboard, _) = hvVsockFindWlObj prev Wayland.ObjKeyboard
                        let struct (pointer, _) = hvVsockFindWlObj prev Wayland.ObjPointer
                        if keyboard <> 0u && svc.WlKbdFocusedSurf <> 0u then
                            prev.TrySendEvent (WaylandWire.encodeKeyboardLeave keyboard (hvVsockNextWlSerial svc) svc.WlKbdFocusedSurf) |> ignore
                        if pointer <> 0u && svc.WlEntered then
                            prev.TrySendEvent (WaylandWire.encodePointerLeave pointer (hvVsockNextWlSerial svc) svc.ActiveWlSurf) |> ignore
                        hvVsockFlushWaylandOut mux svc previous old
                    | _ -> ()
                svc.ActiveWlStream <- sid
                svc.ActiveWlSurf <- surfId
                svc.ActiveWlGeneration <- generation
                svc.WlKbdFocusedSurf <- 0u
                svc.WlEntered <- false
            let nextSerial () = hvVsockNextWlSerial svc
            let t = svc.WlTimeMs
            svc.WlTimeMs <- t + 16u
            let tag = (scalar >>> 24) &&& 0xFF
            if tag = 0x02 && ptrId <> 0u && surfId <> 0u then
                let x = (scalar &&& 0xFFF) + geoX
                let y = ((scalar >>> 12) &&& 0xFFF) + geoY
                svc.WlPointerX <- x
                svc.WlPointerY <- y
                if not svc.WlEntered then
                    svc.WlEntered <- true
                    srv.TrySendEvent (WaylandWire.encodePointerEnter ptrId (nextSerial ()) surfId (x <<< 8) (y <<< 8)) |> ignore
                srv.TrySendEvent (WaylandWire.encodePointerMotion ptrId t (x <<< 8) (y <<< 8)) |> ignore
                if ptrVersion >= 5u then srv.TrySendEvent (WaylandWire.encodePointerFrame ptrId) |> ignore
                hvVsockFlushWaylandOut mux svc session sid
            elif tag = 0x03 && ptrId <> 0u && surfId <> 0u then
                let code = uint32 (scalar &&& 0xFFFF)
                let state = uint32 ((scalar >>> 16) &&& 3)
                if not svc.WlEntered then
                    svc.WlEntered <- true
                    srv.TrySendEvent (WaylandWire.encodePointerEnter ptrId (nextSerial ()) surfId (svc.WlPointerX <<< 8) (svc.WlPointerY <<< 8)) |> ignore
                srv.TrySendEvent (WaylandWire.encodePointerButton ptrId (nextSerial ()) t code state) |> ignore
                if ptrVersion >= 5u then srv.TrySendEvent (WaylandWire.encodePointerFrame ptrId) |> ignore
                hvVsockFlushWaylandOut mux svc session sid
            elif tag = 0x04 && ptrId <> 0u && surfId <> 0u then
                let dy = ((scalar &&& 0xFFF) <<< 20) >>> 20
                srv.TrySendEvent (WaylandWire.encodePointerAxis ptrId t 0u (dy <<< 8)) |> ignore
                if ptrVersion >= 5u then srv.TrySendEvent (WaylandWire.encodePointerFrame ptrId) |> ignore
                hvVsockFlushWaylandOut mux svc session sid
            elif tag = 0x01 && kbdId <> 0u && surfId <> 0u then
                if svc.WlKbdFocusedSurf <> surfId then
                    srv.TrySendEvent (WaylandWire.encodeKeyboardEnter kbdId (nextSerial ()) surfId [||]) |> ignore
                    svc.WlKbdFocusedSurf <- surfId
                let code = uint32 (scalar &&& 0xFFFF)
                let state = uint32 ((scalar >>> 16) &&& 3)
                srv.TrySendEvent (WaylandWire.encodeKeyboardKey kbdId (nextSerial ()) t code state) |> ignore
                hvVsockFlushWaylandOut mux svc session sid
            elif tag = 0x05 && surfId <> 0u then
                let focusIn = (scalar &&& 1) <> 0
                if kbdId <> 0u then
                    if focusIn then
                        srv.TrySendEvent (WaylandWire.encodeKeyboardEnter kbdId (nextSerial ()) surfId [||]) |> ignore
                        svc.WlKbdFocusedSurf <- surfId
                    elif svc.WlKbdFocusedSurf = surfId then
                        // A mapping that was never entered gets no leave.
                        srv.TrySendEvent (WaylandWire.encodeKeyboardLeave kbdId (nextSerial ()) surfId) |> ignore
                        svc.WlKbdFocusedSurf <- 0u
                    hvVsockFlushWaylandOut mux svc session sid
            elif tag = 0x06 && tlId <> 0u then
                srv.TrySendEvent (WaylandWire.encodeXdgToplevelClose tlId) |> ignore
                hvVsockFlushWaylandOut mux svc session sid

let private hvVsockResetService (svc: HvVsockService) : unit =
    hvVsockFailBridgeInFlight svc "{\"ok\":false,\"error\":\"guest_agent_disconnected\"}"
    hvSystemLinuxBridgeSetConnected svc.Bridge (-1) 0
    hvVsockResetWayland svc
    // Also drops grants no stream has used. A rebooted guest does not regain them.
    LinuxPortal.reset svc.Portals
    HvVsock.resetRct1Decoder svc.SystemLinuxDec
    for i = 0 to svc.OutBufs.Length - 1 do
        svc.OutBufs.[i].Buf <- Array.zeroCreate<byte> 0
        svc.OutBufs.[i].Off <- 0
        svc.OutBufs.[i].Len <- 0
    svc.LastSystemLinuxStream <- -1
    svc.SystemLinuxStream <- -1

// End a scoped launch for good: close the unspent port, take the window from its
// worker, ask for the VM to stop, and drop every grant, stream, queued reply and
// listener. Does nothing for any other launch.
let private hvVsockEndScoped (mux: HvVsock.VsockMux) (svc: HvVsockService) : unit =
    match svc.Scoped with
    | NotScoped | Ended -> ()
    | _ ->
        svc.Scoped <- Ended
        let port = svc.ScopedWindow
        svc.ScopedWindow <- gpuNoPort
        gpuClosePort port
        spinLockK (wlGate ())
        wlEnd svc.WaylandBridge
        spinUnlockK (wlGate ())
        hvVsockResetService svc
        HvVsock.resetAll mux

// The same for an accelerated appliance. Does nothing for any other launch.
let private hvVsockEndImages (mux: HvVsock.VsockMux) (svc: HvVsockService) : unit =
    match svc.ImageView with
    | Some view when not view.ImagesOver ->
        hvImageViewClose view
        hvVsockResetService svc
        HvVsock.resetAll mux
    | _ -> ()

// False once an accelerated launch is over; always true for any other.
let private hvVsockCheckImages (mux: HvVsock.VsockMux) (svc: HvVsockService) : bool =
    match svc.ImageView with
    | None -> true
    | Some view when view.ImagesOver -> false
    | Some view ->
        let gpuOk = match view.ImageGpu with None -> true | Some g -> gpuClientAvailable g
        let alive =
            demoV3AndroidRevoke = 0 &&
            gpuOk &&
            hvExportPaired view.ImageLane &&
            trySync (hvExportBroken view.ImageLane) = NOT_READY
        if alive then true
        else
            hvVsockEndImages mux svc
            false

// Wakes the vsock worker, with the word for a work batch, for input or a loss.
let private hvVsockImageWatch (mux: HvVsock.VsockMux) (svc: HvVsockService) : Event =
    let windows = rtWatchGeneration wlWindows
    if not (hvVsockCheckImages mux svc) then Never
    else
        match svc.ImageView with
        | None -> Never
        | Some view ->
            let input =
                match view.ImageGpu with
                | Some _ -> Readable view.ImageEvents
                | None -> Never
            let lost = Choose (hvExportBroken view.ImageLane, WatchChanged (rtWatchSet wlWindows, windows))
            Wrap (Choose (lost, input), fun _ -> 0)

// Bring a scoped launch up to date with its window. The first one spends the
// graphics port, and only then can the guest reach the portal. False once the
// launch is over; always true for any other launch.
let private hvVsockCheckScoped (mux: HvVsock.VsockMux) (svc: HvVsockService) : bool =
    match svc.Scoped with
    | NotScoped -> true
    | Ended -> false
    | Shown (id, worker) ->
        let struct (current, _, _) = wlPinnedWindow svc.WaylandBridge
        if current = id && not (rtProcRetired worker) then true
        else
            hvVsockEndScoped mux svc
            false
    | AwaitingWindow ->
        let struct (id, w, h) = wlPinnedWindow svc.WaylandBridge
        if id = 0L then true
        else
            svc.KeepGrants <- false
            let mutable shown = false
            if id > 0L then
                let port = svc.ScopedWindow
                svc.ScopedWindow <- gpuNoPort
                let worker = hvWaylandWindowSpawn false port id 0 0 (max 64 (min 996 w)) (max 64 (min 712 h))
                if worker = 0L<procidentity> then gpuClosePort port
                else
                    svc.Scoped <- Shown (id, worker)
                    shown <- HvVsock.listenPort mux HvVsock.VSOCK_PORT_PORTAL
            if not shown then hvVsockEndScoped mux svc
            shown

// Wakes the vsock worker, with the word for a work batch, when the window of a
// scoped launch may have gone. The epoch is read before the check, so a change
// after the check still wakes.
let private hvVsockScopedWatch (mux: HvVsock.VsockMux) (svc: HvVsockService) : Event =
    let windows = rtWatchGeneration wlWindows
    if not (hvVsockCheckScoped mux svc) then Never
    else
        match svc.Scoped with
        | Shown (_, worker) -> Wrap (Choose (Retired worker, WatchChanged (rtWatchSet wlWindows, windows)), fun _ -> 0)
        | _ -> Never

// Unsent replies one portal stream may hold. The largest legitimate reply is a
// 64 KiB paste in hex, which is just over 128 KiB with its framing.
let private hvPortalOutCap = 196608

let private hvVsockClosePortal (svc: HvVsockService) (sid: int) : unit =
    LinuxPortal.closeSlot svc.Portals sid
    let st = svc.OutBufs.[sid]
    st.Buf <- Array.zeroCreate<byte> 0
    st.Off <- 0
    st.Len <- 0

// End a portal slot whose connection is gone, so that a later connection in the
// same mux slot inherits no decoder state, authority or output.
let private hvVsockCheckPortal (mux: HvVsock.VsockMux) (svc: HvVsockService) (sid: int) : unit =
    if LinuxPortal.isOpen svc.Portals sid &&
       (HvVsock.streamState mux sid <> HvVsock.Connected ||
        HvVsock.streamHostPort mux sid <> HvVsock.VSOCK_PORT_PORTAL) then
        hvVsockClosePortal svc sid

// False once bad framing or too much unread output has reset the stream.
let private hvVsockFeedPortal (mux: HvVsock.VsockMux) (svc: HvVsockService) (sid: int) (rxBuf: byte[]) (got: int) : bool =
    let st = svc.OutBufs.[sid]
    let overflow = [| false |]
    let emit (reply: byte[]) : unit =
        if overflow.[0] || reply.Length > hvPortalOutCap - (st.Len - st.Off) then overflow.[0] <- true
        else hvVsockQueueReply svc sid reply
    let valid =
        match svc.GarconPortal with
        | Some garcon ->
            garcon.AttachedMux <- Some (mux, sid)
            HvPortal.feedPortalBytes garcon rxBuf 0 got emit
        | None ->
            LinuxPortal.feedSlot svc.Portals sid rxBuf 0 got emit
    if valid && not overflow.[0] then true
    else
        hvVsockClosePortal svc sid
        HvVsock.hostReset mux sid |> ignore
        false

let private hvVsockApplyListenPorts (mux: HvVsock.VsockMux) (ports: uint32[]) =
    for i = 0 to ports.Length - 1 do
        HvVsock.listenPort mux ports.[i] |> ignore

// A scoped guest finds only the Wayland port at first; hvVsockCheckScoped opens
// the portal behind its window. A launch that is over finds nothing.
let private hvVsockListen (mux: HvVsock.VsockMux) (svc: HvVsockService) (ports: uint32[]) =
    let over = match svc.ImageView with Some view -> view.ImagesOver | None -> false
    match svc.Scoped with
    | NotScoped -> if not over then hvVsockApplyListenPorts mux ports
    | AwaitingWindow -> hvVsockApplyListenPorts mux [| HvVsock.VSOCK_PORT_WAYLAND |]
    | Shown _ | Ended -> ()

// The guest reset its device. Linux does so several times while probing, before it
// sets up a queue, and that must not cost a VM its private grants. Any later reset
// drops them all: a scoped or accelerated launch ends, and any other guest gets its
// listeners back without them.
let private hvVsockResetDevice (mux: HvVsock.VsockMux) (svc: HvVsockService) (ports: uint32[]) =
    if not svc.KeepGrants then
        match svc.Scoped with
        | NotScoped when svc.ImageView.IsSome -> hvVsockEndImages mux svc
        | NotScoped -> hvVsockResetService svc
        | _ -> hvVsockEndScoped mux svc
    HvVsock.resetAll mux
    hvVsockListen mux svc ports

// Take one queue setup message, for the queue views at the start of page, and
// return its queue number. The first one makes every later device reset drop the
// private grants, even if its geometry is refused, the queue is disabled again or
// nothing is ever sent.
let private hvVsockSetupQueue (svc: HvVsockService) (page: KPtr) (m: int) : int =
    svc.KeepGrants <- false
    let q = msgReadI64 m 0
    if q >= 0 && q <= 2 then bqSetup (kAdd page ((q * BQ_SIZE) * 1<bytes>)) m
    msgRelease m
    q

// End a scoped or accelerated launch whose window's stream closed, even halfway.
// Other Wayland streams of the guest may come and go.
let private hvVsockCheckWayland (mux: HvVsock.VsockMux) (svc: HvVsockService) (sid: int) : unit =
    match svc.Scoped with
    | NotScoped when svc.ImageView.IsNone -> ()
    | Ended -> ()
    | _ ->
        if svc.Waylands.[sid].IsSome &&
           (HvVsock.streamState mux sid <> HvVsock.Connected ||
            HvVsock.streamHostPort mux sid <> HvVsock.VSOCK_PORT_WAYLAND) then
            hvVsockResetWaylandStream svc sid
            hvVsockCheckScoped mux svc |> ignore
            hvVsockCheckImages mux svc |> ignore

// Take one guest packet. A later packet of its batch may reconnect in the same mux
// slot, so end a lost stream now. A rejected packet does not say which stream it
// reset.
let private hvVsockGuestFrame (mux: HvVsock.VsockMux) (svc: HvVsockService) (frame: byte[]) (n: int) : unit =
    let sid = HvVsock.handleGuestFrame mux frame 0 n
    let first = if sid >= 0 then sid else 0
    let last = if sid >= 0 then sid else HvVsock.maxStreams - 1
    for i = first to last do
        hvVsockCheckPortal mux svc i
        hvVsockCheckWayland mux svc i

let private hvVsockDrainTx (txq: KPtr) (bounce: KPtr) (mux: HvVsock.VsockMux) (svc: HvVsockService) (scratch: byte[]) =
    let mutable used = false
    let mutable left = 64
    let maxFrame = HvVsock.hdrSize + HvVsock.maxPayloadBytes
    bqNoNotify txq 1
    while left > 0 do
        let head = bqPop txq
        if head < 0 then left <- 0
        else
            let n = vioReadChainBytes txq head bounce hvVsockBounceCap scratch maxFrame
            if n >= HvVsock.hdrSize then hvVsockGuestFrame mux svc scratch n
            used <- bqPush txq head 0 || used
            left <- left - 1
    bqNoNotify txq 0
    used

let private hvVsockRefreshSystemLinuxStream (mux: HvVsock.VsockMux) (svc: HvVsockService) : unit =
    if svc.SystemLinuxStream >= 0 &&
       (HvVsock.streamState mux svc.SystemLinuxStream <> HvVsock.Connected ||
        HvVsock.streamHostPort mux svc.SystemLinuxStream <> HvVsock.VSOCK_PORT_SYSTEM_LINUX) then
        svc.SystemLinuxStream <- -1
    if svc.SystemLinuxStream < 0 then
        let mutable sid = 0
        while sid < HvVsock.maxStreams && svc.SystemLinuxStream < 0 do
            if HvVsock.streamState mux sid = HvVsock.Connected &&
               HvVsock.streamHostPort mux sid = HvVsock.VSOCK_PORT_SYSTEM_LINUX then
                svc.SystemLinuxStream <- sid
            sid <- sid + 1
    hvSystemLinuxBridgeSetConnected svc.Bridge svc.SystemLinuxStream (if svc.SystemLinuxStream >= 0 then 1 else 0)

let private hvVsockPumpBridge (mux: HvVsock.VsockMux) (svc: HvVsockService) : unit =
    let ctl = svc.Bridge
    if not (kIsNull ctl) then
        hvVsockRefreshSystemLinuxStream mux svc
        let mutable seq = 0
        let mutable msgType = 0us
        let mutable reqBytes : byte[] = Array.zeroCreate<byte> 0
        let mutable haveReq = false
        ckBridgeLock ctl
        if kRd32 ctl CKB_MAGIC = ckBridgeMagic && kRd32 ctl CKB_CLOSED = 0 &&
           kRd32 ctl CKB_IN_FLIGHT <> 0 && kRd32 ctl CKB_STATUS = 1 then
            let rlen = kRd32 ctl CKB_REQ_LEN
            let reqPa = kRd64 ctl CKB_REQ_PA
            if reqPa <> 0L && rlen > 0 && rlen <= ckBridgeReqCap then
                seq <- kRd32 ctl CKB_REQ_SEQ
                msgType <- uint16 (kRd32 ctl CKB_REQ_TYPE)
                reqBytes <- ckBridgeCopyToBytes (kvaOfPaddr (paddrOf reqPa)) rlen
                kWr32 ctl CKB_STATUS 2
                cpuMfence ()
                haveReq <- true
        ckBridgeUnlock ctl
        if haveReq then
            let sid = svc.SystemLinuxStream
            if sid < 0 || HvVsock.streamState mux sid <> HvVsock.Connected then
                hvSystemLinuxBridgeComplete ctl seq HvVsock.RCT1_RESP_ERR
                    (HvVsock.asciiToBytes "{\"ok\":false,\"error\":\"guest_agent_disconnected\"}")
            else
                match HvVsock.rct1Encode msgType reqBytes with
                | None ->
                    hvSystemLinuxBridgeComplete ctl seq HvVsock.RCT1_RESP_ERR
                        (HvVsock.asciiToBytes "{\"ok\":false,\"error\":\"encode_failed\"}")
                | Some frame ->
                    svc.BridgeInFlightSeq <- seq
                    svc.BridgeInFlightStream <- sid
                    hvVsockQueueReply svc sid frame
                    hvVsockFlushStreamOut mux svc sid
                    putcLineAcquire ()
                    putS "[HV-VSOCK] system-linux bridge fwd seq="; putd seq
                    putS " sid="; putd sid
                    putS " bytes="; putd frame.Length
                    nl ()
                    putcLineRelease ()

let private hvVsockPumpServices (mux: HvVsock.VsockMux) (svc: HvVsockService) (rxBuf: byte[]) : unit =
    let scoped = match svc.Scoped with NotScoped -> svc.ImageView.IsSome | _ -> true
    hvImageSetBacklog svc false
    for sid = 0 to HvVsock.maxStreams - 1 do
        hvVsockCheckPortal mux svc sid
        match HvVsock.streamState mux sid with
        | HvVsock.Closed ->
            let st = svc.OutBufs.[sid]
            if st.Len > 0 then
                st.Buf <- Array.zeroCreate<byte> 0
                st.Off <- 0
                st.Len <- 0
            if svc.Waylands.[sid].IsSome then
                hvVsockResetWaylandStream svc sid
            if svc.LastSystemLinuxStream = sid then
                HvVsock.resetRct1Decoder svc.SystemLinuxDec
                svc.LastSystemLinuxStream <- -1
            if svc.BridgeInFlightStream = sid && svc.BridgeInFlightSeq > 0 then
                hvVsockFailBridgeInFlight svc "{\"ok\":false,\"error\":\"guest_agent_disconnected\"}"
        | _ ->
            let port = HvVsock.streamHostPort mux sid
            if port = HvVsock.VSOCK_PORT_SYSTEM_LINUX && HvVsock.streamState mux sid = HvVsock.Connected then
                if svc.SystemLinuxStream < 0 || HvVsock.streamState mux svc.SystemLinuxStream <> HvVsock.Connected then
                    svc.SystemLinuxStream <- sid
            hvVsockFlushStreamOut mux svc sid
            let mutable draining = true
            let most = if svc.ImageView.IsSome then min hvImageReadBytes rxBuf.Length else rxBuf.Length
            while draining do
                let got = HvVsock.hostRecv mux sid rxBuf 0 most
                if got <= 0 then
                    draining <- false
                elif port = HvVsock.VSOCK_PORT_WAYLAND then
                    // What a half-closed stream left behind may not open a scoped
                    // window. Ending the launch closes sid, so draining stops.
                    if not scoped || HvVsock.streamState mux sid = HvVsock.Connected then
                        hvImageBeginTurn svc
                        draining <- hvVsockFeedWayland mux svc sid rxBuf got
                        hvVsockCheckScoped mux svc |> ignore
                        if hvVsockCheckImages mux svc && hvImageTurnUsed svc then
                            // Serve input and VM control before the rest of this stream.
                            hvImageSetBacklog svc true
                            draining <- false
                elif port = HvVsock.VSOCK_PORT_PORTAL then
                    // Bytes left by a half-closed stream are discarded: feeding
                    // them would open its slot again.
                    if HvVsock.streamState mux sid = HvVsock.Connected && hvVsockCheckScoped mux svc then
                        draining <- hvVsockFeedPortal mux svc sid rxBuf got
                elif port = HvVsock.VSOCK_PORT_SYSTEM_LINUX then
                    if svc.LastSystemLinuxStream <> sid then
                        HvVsock.resetRct1Decoder svc.SystemLinuxDec
                        svc.LastSystemLinuxStream <- sid
                    match HvVsock.rct1Feed svc.SystemLinuxDec rxBuf 0 got with
                    | Ok frames ->
                        for k = 0 to frames.Length - 1 do
                            let fr = frames.[k]
                            if fr.MsgType = HvVsock.RCT1_RESP_OK || fr.MsgType = HvVsock.RCT1_RESP_ERR then
                                if svc.BridgeInFlightSeq > 0 && svc.BridgeInFlightStream = sid then
                                    let seq = svc.BridgeInFlightSeq
                                    let isOk = fr.MsgType = HvVsock.RCT1_RESP_OK
                                    hvSystemLinuxBridgeComplete svc.Bridge seq fr.MsgType fr.Payload
                                    svc.BridgeInFlightSeq <- 0
                                    svc.BridgeInFlightStream <- -1
                                    putcLineAcquire ()
                                    putS "[HV-VSOCK] system-linux bridge reply seq="; putd seq
                                    putS " ok="; putd (if isOk then 1 else 0)
                                    putS " bytes="; putd fr.Payload.Length
                                    nl ()
                                    putcLineRelease ()
                            elif fr.MsgType = HvVsock.RCT1_INSTALL_PROGRESS then
                                ckInstallProgress svc.Bridge sid fr.Payload
                            elif fr.MsgType = HvVsock.RCT1_SYSTEM_LINUX_REQUEST then
                                let replyOpt =
                                    match HvVsock.rct1ParseFlatStringJson fr.Payload false with
                                    | Error err -> HvVsock.rct1EncodeErr err
                                    | Ok kv ->
                                        let (ok, text) = LinuxCompartments.handleSystemLinuxRequest svc.SystemLinux fr.MsgType kv
                                        putcLineAcquire ()
                                        putS "[HV-VSOCK] system-linux verb="; putS svc.SystemLinux.LastVerb
                                        putS " ok="; putd (if ok then 1 else 0)
                                        putS " hb="; putd svc.SystemLinux.Heartbeats
                                        nl ()
                                        putcLineRelease ()
                                        if ok then HvVsock.rct1EncodeOk text
                                        else HvVsock.rct1EncodeErr text
                                match replyOpt with
                                | Some reply -> hvVsockQueueReply svc sid reply
                                | None -> ()
                            else
                                match HvVsock.rct1EncodeErr "unexpected_msg_type" with
                                | Some reply -> hvVsockQueueReply svc sid reply
                                | None -> ()
                    | Error err ->
                        if svc.BridgeInFlightStream = sid && svc.BridgeInFlightSeq > 0 then
                            hvVsockFailBridgeInFlight svc ("{\"ok\":false,\"error\":\"" + HvVsock.rct1JsonEscape err + "\"}")
                        else
                            match HvVsock.rct1EncodeErr err with
                            | Some reply -> hvVsockQueueReply svc sid reply
                            | None -> ()
                        hvVsockFlushStreamOut mux svc sid
                        HvVsock.hostReset mux sid |> ignore
                        HvVsock.resetRct1Decoder svc.SystemLinuxDec
                        svc.LastSystemLinuxStream <- -1
                        draining <- false
            hvVsockFlushStreamOut mux svc sid
    hvVsockRefreshSystemLinuxStream mux svc

let private hvVsockFlushRx (rxq: KPtr) (bounce: KPtr) (mux: HvVsock.VsockMux) (svc: HvVsockService) (scratch: byte[]) =
    // The window may have closed since a portal reply was queued.
    hvVsockCheckScoped mux svc |> ignore
    hvVsockCheckImages mux svc |> ignore
    let full = HvVsock.txQueueCount mux = HvVsock.maxTxQueue
    let mutable used = false
    let mutable go = true
    let mutable left = 64
    while go && left > 0 && HvVsock.txQueueCount mux > 0 do
        let head = bqPop rxq
        if head < 0 then go <- false
        else
            match HvVsock.nextTxPacket mux with
            | None -> go <- false
            | Some pkt ->
                let payloadLen = pkt.Payload.Length
                let totalLen = HvVsock.hdrSize + payloadLen
                if totalLen <= scratch.Length && HvVsock.encodeHdr pkt.Hdr scratch 0 then
                    for i = 0 to payloadLen - 1 do
                        scratch.[HvVsock.hdrSize + i] <- pkt.Payload.[i]
                    let written = vioWriteChainBytes rxq head bounce hvVsockBounceCap scratch totalLen
                    used <- bqPush rxq head written || used
                else
                    used <- bqPush rxq head 0 || used
            left <- left - 1
    if full && HvVsock.txQueueCount mux < HvVsock.maxTxQueue then
        HvVsock.pollCreditUpdate mux |> ignore
        for sid = 0 to HvVsock.maxStreams - 1 do hvVsockFlushStreamOut mux svc sid
    used

// A dedicated bridge serves either a scoped window or an appliance's filter. Only an
// accelerated appliance has both. Either one without that bridge, or the reverse, is
// a composition error.
let private hvVsockBridgeMatches (spec: HvVsockSpec) : bool =
    let dedicated = hvWaylandBridgeStopRing spec.WaylandBridge <> 0
    let scoped = gpuPortAvailable spec.ScopedWindow
    let appliance = spec.Presentation.Length <> 0
    if spec.VirglImages.IsSome then
        // An accelerated appliance has both, and nothing that leads to a portal.
        scoped && appliance && dedicated && wlPublished spec.WaylandBridge &&
        spec.SystemLinuxBridge = kptrNull && spec.Documents.IsNone && spec.PastePort.IsNone &&
        spec.ListenPorts.Length = 1 && spec.ListenPorts.[0] = HvVsock.VSOCK_PORT_WAYLAND
    else not (scoped && appliance) && dedicated = (scoped || appliance)

let private hvVsockProc (ring: int) (vmmRing: int) (slot: int) (spec: HvVsockSpec) =
    if spec.GuestCid <= HvVsock.VSOCK_CID_HOST || not (hvVsockBridgeMatches spec) then
        match spec.VirglImages with
        | None -> ()
        | Some (exports, images) ->
            endpointCloseSend exports |> ignore
            endpointCloseRecv images |> ignore
            gpuClosePort spec.ScopedWindow
        vioBackendSend vmmRing slot VIO_CODE_FAILED
    else
        match hvVsockCreateService spec with
        | None ->
            vioBackendSend vmmRing slot VIO_CODE_FAILED
        | Some svc ->
            let page = pageAllocK ()
            if kIsNull page then
                LinuxPortal.reset svc.Portals
                Option.iter hvImageViewClose svc.ImageView
                vioBackendSend vmmRing slot VIO_CODE_FAILED
            else
                kZero page 4096<bytes>
                let rxq = page
                let txq = kAdd page (BQ_SIZE * 1<bytes>)
                let evq = kAdd page ((BQ_SIZE * 2) * 1<bytes>)
                let bounce = kAdd page hvVsockBounceOff
                let mux = HvVsock.createMux spec.GuestCid
                hvVsockListen mux svc spec.ListenPorts
                let scratch = Array.zeroCreate<byte> (HvVsock.hdrSize + HvVsock.maxPayloadBytes)
                let svcBuf = Array.zeroCreate<byte> 16384
                let bridgeReqRing = hvSystemLinuxBridgeReqRing spec.SystemLinuxBridge
                let wlInputRing = hvWaylandBridgeInputRing spec.WaylandBridge
                let cmdOnly = Recv ring
                let command0 = if bridgeReqRing <> 0 then Choose (cmdOnly, Recv bridgeReqRing) else cmdOnly
                let command = if wlInputRing <> 0 then Choose (command0, Recv wlInputRing) else command0
                let work = Choose (command, Always 0)
                let mutable rxPending = false
                let mutable txPending = false
                let mutable paused = 0
                let mutable running = true
                vioBackendSend vmmRing slot VIO_CODE_READY
                while running do
                    // Also while paused: a lost window ends the launch at once.
                    // The window's input is polled on every turn, however busy.
                    hvImagePoll svc
                    let images = svc.ImageView.IsSome
                    let watch = if images then hvVsockImageWatch mux svc else hvVsockScopedWatch mux svc
                    let busy =
                        paused = 0 &&
                        (txPending || hvImageBacklogged svc || (rxPending && HvVsock.txQueueCount mux > 0))
                    let ready = if paused <> 0 then cmdOnly elif busy then work else command
                    let waitEvt =
                        match svc.Scoped with
                        | NotScoped when not images -> ready
                        | _ -> Choose (ready, watch)
                    let x = syncUntil waitEvt deadlineNever
                    let m = hvRingUnpack x
                    if m <> 0 then
                        let q = hvVsockSetupQueue svc page m
                        if q = 0 then rxPending <- true
                        elif q = 1 then txPending <- true
                    elif x >= 0 && (x &&& 0xFFFF0000) = ckBridgeReqTag then
                        if paused = 0 then
                            hvVsockPumpBridge mux svc
                            HvVsock.pollCreditUpdate mux |> ignore
                            let mutable used = 0
                            if HvVsock.txQueueCount mux > 0 && bqReady rxq = 1 then
                                if hvVsockFlushRx rxq bounce mux svc scratch then used <- used ||| 1
                                rxPending <- bqHasWork rxq = 1 && HvVsock.txQueueCount mux > 0
                            else
                                rxPending <- HvVsock.txQueueCount mux > 0
                            if used <> 0 then vioBackendQueuesUsed vmmRing slot used
                    elif paused = 0 && wlInputRing <> 0 && (x &&& 0xFFFF0000) = wlInputTag then
                        hvVsockPumpWaylandInput mux svc x
                        HvVsock.pollCreditUpdate mux |> ignore
                        let mutable used = 0
                        if HvVsock.txQueueCount mux > 0 && bqReady rxq = 1 then
                            if hvVsockFlushRx rxq bounce mux svc scratch then used <- used ||| 1
                            rxPending <- bqHasWork rxq = 1 && HvVsock.txQueueCount mux > 0
                        else
                            rxPending <- HvVsock.txQueueCount mux > 0
                        if used <> 0 then vioBackendQueuesUsed vmmRing slot used
                    elif vioIsPauseControl x then
                        paused <- vioBackendPause vmmRing slot paused x
                    elif x &&& 0xF000 = VIO_CODE_RESET then
                        rxPending <- false
                        txPending <- false
                        hvVsockResetDevice mux svc spec.ListenPorts
                        kZero page 4096<bytes>
                        paused <- paused &&& ~~~VIO_PAUSE_VM
                        vioBackendSend vmmRing slot VIO_CODE_RESET_DONE
                    elif x &&& 0xF000 = VIO_CODE_DISABLE then
                        let q = x &&& 0xFF
                        if q = 0 then
                            kZero rxq (BQ_SIZE * 1<bytes>)
                            rxPending <- false
                        elif q = 1 then
                            kZero txq (BQ_SIZE * 1<bytes>)
                            txPending <- false
                        elif q = 2 then
                            kZero evq (BQ_SIZE * 1<bytes>)
                        vioBackendSend vmmRing slot (VIO_CODE_DISABLED ||| (q <<< 4))
                    elif x = RING_CLOSED || x &&& 0xF000 = VIO_CODE_EXIT then
                        running <- false
                    elif x = VIO_CODE_NOTIFY then
                        rxPending <- true
                    elif x = (VIO_CODE_NOTIFY ||| 1) then
                        txPending <- true
                    elif x = 0 && paused = 0 then
                        let mutable used = 0
                        if txPending then
                            if hvVsockDrainTx txq bounce mux svc scratch then used <- used ||| 2
                            txPending <- bqHasWork txq = 1
                        hvVsockPumpServices mux svc svcBuf
                        hvVsockPumpBridge mux svc
                        HvVsock.pollCreditUpdate mux |> ignore
                        if HvVsock.txQueueCount mux > 0 && bqReady rxq = 1 then
                            if hvVsockFlushRx rxq bounce mux svc scratch then used <- used ||| 1
                            rxPending <- bqHasWork rxq = 1 && HvVsock.txQueueCount mux > 0
                        else
                            rxPending <- false
                        vioBackendQueuesUsed vmmRing slot used
                        yield_ ()
                match svc.GarconPortal with
                | Some garcon ->
                    putS "[HV-PORTAL] telemetry: grants_minted="; putd (int garcon.Telemetry.FileGrantsMinted)
                    putS " grants_revoked="; putd (int garcon.Telemetry.FileGrantsRevoked)
                    putS " urls_approved="; putd (int garcon.Telemetry.UrlsApproved)
                    putS " urls_blocked="; putd (int garcon.Telemetry.UrlsBlocked)
                    putS " apps_registered="; putd (int garcon.Telemetry.AppsRegistered)
                    nl ()
                    HvPortal.shutdownPortalService garcon
                    HvPortal.revokePortalCap garcon.Cap
                | None -> ()
                hvVsockEndScoped mux svc
                hvVsockEndImages mux svc
                hvVsockResetService svc
                HvVsock.resetAll mux
                pageFreeK page
                vioBackendSend vmmRing slot VIO_CODE_GONE

let private hvFsMakeMount (spec: HvFsSpec) : HvFs.Mount option =
    if spec.ReadOnly then
        spec.Files
        |> Array.map (fun (path, data) -> HvFs.closureEntryBytes path data)
        |> HvFs.tryCreateClosureRoMount
    else
        let provider = VfsScope.createMemProvider ()
        match VfsScope.issueRootGrant provider 1L "" VfsScope.ReadWrite (1024L * 1024L) 256 with
        | VfsScope.Ok grant -> Some (HvFs.createVfsScopeMount grant)
        | VfsScope.Err _ -> None

let private hvFsDrainQueue (q: KPtr) (bounce: KPtr) (mount: HvFs.Mount) (reqBuf: byte[]) (maxBatch: int) : bool =
    let mutable used = false
    let mutable left = maxBatch
    bqNoNotify q 1
    while left > 0 do
        let head = bqPop q
        if head < 0 then left <- 0
        else
            let struct (ok, reqLen, writeStart, writeWalked) =
                vioReadChainPrefix q head bounce hvVsockBounceCap reqBuf HvFs.maxRequestBytes
            if not ok || reqLen < HvFs.FUSE_IN_HEADER_SIZE then
                used <- bqPush q head 0 || used
            else
                // Copy exact slice length so HvFs sees the true chain size (no stale tail).
                let reqSlice = Array.sub reqBuf 0 reqLen
                match HvFs.dispatch mount reqSlice with
                | None ->
                    used <- bqPush q head 0 || used
                | Some reply ->
                    let written =
                        if writeStart < 0 then 0
                        else vioWriteChainFrom q writeStart writeWalked bounce hvVsockBounceCap reply reply.Length
                    used <- bqPush q head written || used
            left <- left - 1
    bqNoNotify q 0
    used

let private hvFsProc (ring: int) (vmmRing: int) (slot: int) (spec: HvFsSpec) =
    match hvFsMakeMount spec with
    | None ->
        vioBackendSend vmmRing slot VIO_CODE_FAILED
    | Some initialMount ->
        let page = pageAllocK ()
        if kIsNull page then
            vioBackendSend vmmRing slot VIO_CODE_FAILED
        else
            kZero page 4096<bytes>
            let hpq = page
            let reqQ = kAdd page (BQ_SIZE * 1<bytes>)
            let bounce = kAdd page hvVsockBounceOff
            let reqBuf = Array.zeroCreate<byte> HvFs.maxRequestBytes
            let mutable mount = initialMount
            let command = Recv ring
            let work = Choose (command, Always 0)
            let mutable hpPending = false
            let mutable reqPending = false
            let mutable paused = 0
            let mutable running = true
            vioBackendSend vmmRing slot VIO_CODE_READY
            while running do
                let busy = paused = 0 && (hpPending || reqPending)
                let x = syncUntil (if busy then work else command) deadlineNever
                let m = hvRingUnpack x
                if m <> 0 then
                    let q = msgReadI64 m 0
                    if q = 0 then
                        bqSetup hpq m
                        hpPending <- true
                    elif q = 1 then
                        bqSetup reqQ m
                        reqPending <- true
                    msgRelease m
                elif vioIsPauseControl x then
                    paused <- vioBackendPause vmmRing slot paused x
                elif x &&& 0xF000 = VIO_CODE_RESET then
                    hpPending <- false
                    reqPending <- false
                    match hvFsMakeMount spec with
                    | Some fresh -> mount <- fresh
                    | None -> ()
                    kZero page 4096<bytes>
                    paused <- paused &&& ~~~VIO_PAUSE_VM
                    vioBackendSend vmmRing slot VIO_CODE_RESET_DONE
                elif x &&& 0xF000 = VIO_CODE_DISABLE then
                    let q = x &&& 0xFF
                    if q = 0 then
                        kZero hpq (BQ_SIZE * 1<bytes>)
                        hpPending <- false
                    elif q = 1 then
                        kZero reqQ (BQ_SIZE * 1<bytes>)
                        reqPending <- false
                    vioBackendSend vmmRing slot (VIO_CODE_DISABLED ||| (q <<< 4))
                elif x = RING_CLOSED || x &&& 0xF000 = VIO_CODE_EXIT then
                    running <- false
                elif x = VIO_CODE_NOTIFY then
                    hpPending <- true
                elif x = (VIO_CODE_NOTIFY ||| 1) then
                    reqPending <- true
                elif x = 0 && paused = 0 then
                    let mutable used = 0
                    // Always drain hiprio queue (e.g. FUSE_FORGET) before request queue.
                    if hpPending then
                        if hvFsDrainQueue hpq bounce mount reqBuf 32 then used <- used ||| 1
                        hpPending <- bqHasWork hpq = 1
                    if reqPending then
                        if hvFsDrainQueue reqQ bounce mount reqBuf 32 then used <- used ||| 2
                        reqPending <- bqHasWork reqQ = 1
                    vioBackendQueuesUsed vmmRing slot used
                    yield_ ()
            pageFreeK page
            vioBackendSend vmmRing slot VIO_CODE_GONE

// Move the window and portal grants to the reserved vsock worker. After None the
// failed spawn destroys whatever had already moved.
let private hvVsockMoveGrants (worker: ProcIdentity) (spec: HvVsockSpec) : HvVsockSpec option =
    let mutable ok = true
    let window =
        if not (gpuPortAvailable spec.ScopedWindow) then gpuNoPort
        else
            // An accelerated Android window ends here: the vsock worker drives it
            // directly with RawSurface. The exchange case stays transferable, since
            // the worker passes the window onward.
            let moved =
                if spec.VirglImages.IsSome then gpuBindPort spec.ScopedWindow worker
                else gpuMovePort spec.ScopedWindow worker
            if not (gpuPortAvailable moved) then ok <- false
            moved
    let documents =
        match spec.Documents with
        | None -> None
        | Some _ when not ok -> None
        | Some route ->
            let bound = CapRpc.bindRoot route worker
            if bound.IsNone then ok <- false
            bound
    let paste =
        match spec.PastePort with
        | Some port when ok ->
            let struct (tx, rx) = WireIpc.endpoints port
            let movedTx = endpointMoveSend tx worker false
            let movedRx = endpointMoveRecv rx worker false
            if movedTx = 0L<sendendpoint> || movedRx = 0L<recvendpoint> then
                ok <- false
                None
            else Some (WireIpc.pair<unit> movedTx movedRx)
        | _ -> None
    let virgl =
        match spec.VirglImages with
        | Some (exports, images) when ok ->
            let movedTx = endpointMoveSend exports worker false
            let movedRx = endpointMoveRecv images worker false
            if movedTx = 0L<sendendpoint> || movedRx = 0L<recvendpoint> then
                ok <- false
                None
            else Some (movedTx, movedRx)
        | _ -> None
    if ok then Some { spec with ScopedWindow = window; Documents = documents; PastePort = paste; VirglImages = virgl }
    else None

// Grants never reach System Linux, and come only in three exact shapes. An Android
// appliance may have just the accelerated one: its window and image route, with no
// portal. hvVsockBootAllowed checks the launch that carries them.
let private hvVsockGrantsAllowed (spec: HvVsockSpec) : bool =
    let ports = spec.ListenPorts
    let scoped = gpuPortAvailable spec.ScopedWindow
    let dedicated = hvWaylandBridgeStopRing spec.WaylandBridge <> 0
    if spec.VirglImages.IsSome then
        scoped && dedicated && spec.SystemLinuxBridge = kptrNull && spec.Presentation.Length <> 0 &&
        spec.Documents.IsNone && spec.PastePort.IsNone &&
        ports.Length = 1 && ports.[0] = HvVsock.VSOCK_PORT_WAYLAND
    elif not (hvVsockHoldsGrants spec) then true
    elif spec.SystemLinuxBridge <> kptrNull || spec.Presentation.Length <> 0 ||
         kIsNull spec.WaylandBridge || spec.Documents.IsNone then false
    elif scoped then
        dedicated && spec.PastePort.IsSome && ports.Length = 2 &&
        ports.[0] = HvVsock.VSOCK_PORT_WAYLAND && ports.[1] = HvVsock.VSOCK_PORT_PORTAL
    else
        // A guest with a virtual GPU gets only the portal. There is no paste lane
        // here if its clipboard agent has the supervisor's instead.
        not dedicated && ports.Length = 1 && ports.[0] = HvVsock.VSOCK_PORT_PORTAL

// Private grants go to a single boot of one opted-in, isolated component, whose
// supervisor can stop it. Keep this in line with LinuxExchange.route: the display is
// either the scoped window or a virtual GPU, and only a guest with a GPU may run the
// clipboard agent, along with X11 and instead of the portal's paste lane.
// An accelerated appliance is separate: it and its image route require each other.
let private hvVsockBootAllowed (boot: HvBootInput) controlled (spec: HvVsockSpec) : bool =
    let scoped = gpuPortAvailable spec.ScopedWindow
    if boot.Virgl || spec.VirglImages.IsSome then
        controlled && boot.Virgl && boot.VirglWorker.IsSome && spec.VirglImages.IsSome && scoped &&
        boot.HomeAppliance && not boot.ComponentExchange && boot.LinuxKind = ComponentLinux &&
        boot.ComponentId.Length <> 0 && spec.CompartmentId = boot.ComponentId &&
        boot.PresentationId.Length <> 0 && spec.Presentation = boot.PresentationId &&
        spec.Documents.IsNone && spec.PastePort.IsNone && boot.Managed = 0 &&
        boot.LinuxSession && hvLinuxTransport boot && boot.MaxBoots = 1 && boot.Repeats = 1 &&
        not boot.LinuxX11 && not boot.Agent && boot.GpuMode = 0 && boot.FbMode = 0 && boot.Sound = 0
    else
        not (hvVsockHoldsGrants spec) ||
        (controlled && boot.ComponentExchange && boot.LinuxKind = ComponentLinux &&
         boot.ComponentId.Length <> 0 && spec.CompartmentId = boot.ComponentId &&
         not boot.HomeAppliance && boot.PresentationId.Length = 0 && boot.Managed = 0 &&
         boot.LinuxSession && hvLinuxTransport boot && boot.MaxBoots = 1 && boot.Repeats = 1 &&
         boot.LinuxX11 = boot.Agent && boot.Agent = spec.PastePort.IsNone &&
         (if scoped then boot.GpuMode = 0 && not boot.Agent else boot.GpuMode > 0))

let private vmAddVsock (vm: KPtr) (spec: HvVsockSpec) =
    let wire (worker: ProcIdentity) : HvVsockSpec option =
        match hvVsockMoveGrants worker spec with
        | None -> None
        | Some moved ->
            if spec.SystemLinuxBridge <> kptrNull then kWr64 spec.SystemLinuxBridge CKB_WORKER (int64 worker)
            if spec.WaylandBridge <> kptrNull then kWr64 spec.WaylandBridge WLB_WORKER (int64 worker)
            Some moved
    if spec.GuestCid <= HvVsock.VSOCK_CID_HOST then
        putS "[HV] virtio-vsock: invalid guest CID\n"
        false
    elif not (hvVsockGrantsAllowed spec) then
        putS "[HV] virtio-vsock: portal grants refused\n"
        false
    elif not (vmStartBackendSized vm hvVsockSlot hvVsockId hvVsockIrq 3 0L "hv-vsock" 67108864L<bytes> wire
                (fun (r, up, s) -> hvVsockProc r up hvVsockSlot s)) then false
    else
        let s = vioSlot vm hvVsockSlot
        let ring = int (kRd64 s (VIO_RING * 1<bytes>))
        let up = int (kRd64 s (VIO_UPRING * 1<bytes>))
        vioAddVsock vm hvVsockSlot hvVsockIrq spec.GuestCid ring up
        putS "[HV] virtio-vsock slot=8 cid="; putd (int spec.GuestCid); nl ()
        true

let private vmAddFs (vm: KPtr) (spec: HvFsSpec) =
    match HvFs.tryEncodeFsConfig spec.Tag 1u with
    | None ->
        putS "[HV] virtio-fs: invalid tag\n"
        false
    | Some _ ->
        match hvFsMakeMount spec with
        | None ->
            putS "[HV] virtio-fs: invalid backing allowlist\n"
            false
        | Some _ ->
            if not (vmStartBackendSized vm hvFsSlot hvFsId hvFsIrq 2 0L "hv-fs" 8388608L<bytes> (fun _ -> Some spec)
                        (fun (r, up, s) -> hvFsProc r up hvFsSlot s)) then false
            else
                let s = vioSlot vm hvFsSlot
                let ring = int (kRd64 s (VIO_RING * 1<bytes>))
                let up = int (kRd64 s (VIO_UPRING * 1<bytes>))
                if vioAddFs vm hvFsSlot hvFsIrq spec.Tag ring up then
                    putS "[HV] virtio-fs slot=9 tag="; putS spec.Tag; nl ()
                    true
                else false

// Composition runs after the backend slots are installed, before guest entry.
let vmInitPci (vm: KPtr) (bridgeXhci: bool) =
    pciReset vm
    let mutable slot = 0
    while slot < PCI_SLOTS do
        if vmVirtioPciPresent vm slot then vPciVirtioInit vm slot
        slot <- slot + 1
    HvXhci.xhciInit vm
    if bridgeXhci then pciPlaceBehindBridge vm 6

// All vCPUs are parked. Fence every backend before reusing guest RAM.
let vmResetPlatform (vm: KPtr) =
    let mutable i = 0
    let mutable ok = true
    while i < VIRTIO_SLOTS && ok do
        if vmVirtioPciPresent vm i then
            ok <- if pciEnabled vm then vPciVirtioDeviceReset vm i else vioReset vm i
        i <- i + 1
    if ok then
        if pciEnabled vm then
            HvXhci.xhciReset vm
            pciResetBus vm
        vIoapicReset vm
        hvAcpiReset (vmAcpi vm)
        kWr32 vm vmProbeOffset 0
        vPitReset vm
        vUartReset vm
        kWr64 vm (VM_PICMASK * 1<bytes>) 0xFFFFL
        kWr64 vm (VM_LINELEN * 1<bytes>) 0L
        kWr64 vm (VM_FLAGS * 1<bytes>) (kRd64 vm (VM_FLAGS * 1<bytes>) &&& ~~~(VM_PROMPT ||| VM_SYNC_ACK))
        kWr64 vm (VM_STATE * 1<bytes>) 0L
    ok

let private vmLoadTestPayload (vm: KPtr) media =
    let len = hvBootFileSize media HvBootFile.TestPayload
    if vmBootCopy vm media HvBootFile.TestPayload 0<bytes> len (int64 HV_TEST_GPA) then
        vmBuildBootTables vm
        1
    else
        putS "[HV] invalid test payload\n"
        0

let vmLoad (vm: KPtr) (boot: HvBootInput) : int =
    if not (vmEnsureRamMapped vm) then 0
    elif boot.Mode = 1 then
        if hvHasTestPayload boot.Media then vmLoadTestPayload vm boot.Media
        else
            vmLoadTestGuest vm
            1
    else vmLoadLinux vm boot

// ============================================================================
// vCPU proc
// ============================================================================

let vmDump (vm: KPtr) (v: KPtr) (why: string) =
    putS "[HV] stop: "
    putS why
    putS " vcpu="
    putd (int (kRd64 v (VC_ID * 1<bytes>)))
    putS " exit="
    putd (int (kRd64 v (VC_EXIT * 1<bytes>)))
    putS " raw="
    putxL (kRd64 v (VC_RAW * 1<bytes>))
    putS " q1="
    putxL (kRd64 v (VC_Q1 * 1<bytes>))
    putS " q2="
    putxL (kRd64 v (VC_Q2 * 1<bytes>))
    putS " rip="
    putxL (hvRip v)
    putS " cr0="
    putxL (hvCr0 v)
    putS " cr3="
    putxL (hvCr3 v)
    putS " efer="
    putxL (hvEfer v)
    putS " exits="
    putxL (kRd64 v (VC_EXITS * 1<bytes>))
    nl ()

// Only the marker followed by HLT with interrupts off is a success. Host-side
// exits may fall in between. MMIO decides for itself (hvNativeMmio); any other
// exit, such as a panic's serial output, cancels the marker.
let private hvNativeTrack (vm: KPtr) (v: KPtr) (code: int) =
    if kRd32 v VX_NATIVE &&& HV_NATIVE_MARKED <> 0 && code <> HX_NPF &&
       code <> HX_INTR && code <> HX_PREEMPT && code <> HX_NMI && code <> HX_IRQWIN then
        kWr32 v VX_NATIVE HV_NATIVE_XAPIC
        if code = HX_HLT && hvIf v = 0 then
            // Ahead of the POWER message that ends the run, on the same ring.
            hvUartTxFlush vm v
            hvVcpuSend vm v HVM_NATIVE_DONE

// Handle one exit. Returns 0 to continue, 1 to stop the VM.
let vmHandleExit (vm: KPtr) (v: KPtr) (code: int) : int =
    hvNativeTrack vm v code
    if code = HX_IO then
        hvHandleIo vm v
        0
    elif code = HX_HLT then
        hvUartTxFlush vm v
        hvSkip v
        kWr64 v (VX_HALTED * 1<bytes>) 1L
        0
    elif code = HX_PAUSE then
        // Retire the intercepted PAUSE before yielding to the peer it waits for.
        hvSkip v
        kWr64 v (VX_YIELD * 1<bytes>) 1L
        0
    elif code = HX_INTR || code = HX_PREEMPT || code = HX_NMI then 0
    elif code = HX_IRQWIN then
        hvIrqWindow v 0
        0
    elif code = HX_RDMSR then
        if hvRdmsr vm v (kRd32 v (VC_Q1 * 1<bytes>)) = 1 then hvSkip v else hvInjectGp v
        0
    elif code = HX_WRMSR then
        if hvWrmsr vm v (kRd32 v (VC_Q1 * 1<bytes>)) = 1 then hvSkip v else hvInjectGp v
        0
    elif code = HX_CPUID then
        hvCpuidEmulate vm v
        hvSkip v
        0
    elif code = HX_NPF then
        let gpa = kRd64 v (VC_Q1 * 1<bytes>)
        if hvIsNative v then
            if hvNativeMmio vm v gpa = 1 then 0
            else
                vmDump vm v "native mmio"
                1
        elif kRd64 v (VC_Q2 * 1<bytes>) &&& 1L <> 0L && hvFbContains vm gpa then
            // Fence permission expansion through the owner, unloading this
            // vCPU to invalidate any stale translation. Retry the actual
            // instruction (including string and vector stores) unchanged.
            hvVcpuRequest vm v HVR_MMIO gpa 1 HV_WRITE_FENCED 0L |> ignore
            0
        elif hvRamRange (kRd64 vm (VM_RAMSIZE * 1<bytes>)) gpa 1L<bytes> then
            // Demand-zero a reclaimed guest RAM page (e.g. after FREE_PAGE_REPORTING)
            // through the VMM owner and retry the guest instruction seamlessly.
            hvVcpuRequest vm v HVR_MMIO gpa 1 HV_WRITE_FENCED 0L |> ignore
            0
        elif hvHandleNpf vm v = 1 then 0
        else
            vmDump vm v "mmio"
            1
    elif code = HX_XSETBV then
        let x = (hvGpr v GR_RAX &&& 0xFFFFFFFFL) ||| ((hvGpr v GR_RDX &&& 0xFFFFFFFFL) <<< 32)
        let sup = kRd64 v (VC_HXCR0 * 1<bytes>)
        if hvGpr v GR_RCX &&& 0xFFFFFFFFL <> 0L || x &&& 1L = 0L || x &&& ~~~sup <> 0L || (x &&& 4L <> 0L && x &&& 2L = 0L) then hvInjectGp v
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
    kWr64 v (VX_HALTED * 1<bytes>) (int64 0)
    kWr64 v (VX_KVMCLK * 1<bytes>) 0L
    kWr64 v (VX_SIPI * 1<bytes>) (int64 0)
    kWr64 v (VX_YIELD * 1<bytes>) 0L
    kWr32 v (VX_UART_TX * 1<bytes>) 0
    kWr32 v VX_NATIVE 0
    kWr64 v (VX_POWER * 1<bytes>) (int64 (-1))
    kWr64 v (VX_RUNSTATE * 1<bytes>) (int64 (if i = 0 then 0 else 1))
    vLapicReset (vmLapic vs i) i (if i = 0 then 1 else 0)

// Off = waiting for SIPI, stopped, or halted with interrupts disabled.
// Reported to the VMM on every change (it powers the guest off when all are).
let vcPower (vs: KPtr) (v: KPtr) (i: int) =
    let rs = (int (kRd64 v (VX_RUNSTATE * 1<bytes>)))
    let off =
        if rs <> 0 then 1
        elif (int (kRd64 v (VX_HALTED * 1<bytes>))) = 1 && hvRflags v &&& 0x200L = 0L then 1
        else 0
    if off <> (int (kRd64 v (VX_POWER * 1<bytes>))) then
        kWr64 v (VX_POWER * 1<bytes>) (int64 off)
        hvVcpuSend vs v (HVM_POWER ||| (off <<< 8) ||| (i <<< 12))

// Pending SIPI and halt wake-up (loaded)
let vcPoll (vs: KPtr) (v: KPtr) (la: KPtr) =
    let sipi = (int (kRd64 v (VX_SIPI * 1<bytes>)))
    if sipi <> 0 then
        hvVcpuResetState v
        hvSetupRealMode v ((sipi - 1) <<< 8) 0
        kWr64 v (VX_SIPI * 1<bytes>) (int64 0)
        kWr64 v (VX_RUNSTATE * 1<bytes>) (int64 0)
        kWr64 v (VX_HALTED * 1<bytes>) (int64 0)
    if (int (kRd64 v (VX_RUNSTATE * 1<bytes>))) = 0 && (int (kRd64 v (VX_HALTED * 1<bytes>))) = 1 then
        if vLapicPending la >= 0 && hvRflags v &&& 0x200L <> 0L then kWr64 v (VX_HALTED * 1<bytes>) (int64 0)

// Translate the guest device deadline, not the scheduler's host deadline.
let vcEnter (vs: KPtr) (v: KPtr) (la: KPtr) (sliceEnd: int64<tsc>) =
    let dl = kRd64 la (LA_DEADLINE * 1<bytes>)
    let offset = vmClockOffset vs
    let lim = if dl = 0L then sliceEnd else min sliceEnd ((dl - offset) * 1L<tsc>)
    if lim > cycles () then
        hvVcpuSetTscOffset v offset
        vmInjectPending vs v
        let code = hvVcpuRun v lim
        let stop =
            if code = HX_FAIL then
                vmDump vs v "VM entry failed"
                1
            else vmHandleExit vs v code
        if stop = 1 then
            kWr64 v (VX_RUNSTATE * 1<bytes>) 2L
            if kRd64 vs (VM_STOPPING * 1<bytes>) = 0L then kWr64 vs (VM_STOPPING * 1<bytes>) 1L
            hvVcpuSend vs v (HVM_CRASH ||| ((int (kRd64 v (VC_ID * 1<bytes>))) <<< 12))

let private hvTimerDeadline (dl: int64) (now: int64) =
    if dl = 0L then deadlineNever
    elif dl <= now then deadlineInUs 0L<us>
    else deadlineInUs (((dl - now - 1L) / int64 tscPerUs + 1L) * 1L<us>)

// Sleep until a message or this vCPU's LAPIC deadline (unloaded meanwhile)
let private vcSleep (vs: KPtr) (v: KPtr) (la: KPtr) (command: Event) =
    hvVcpuPut v
    let deadline = hvTimerDeadline (kRd64 la (LA_DEADLINE * 1<bytes>)) (vmClockNow vs)
    if not (deadlinePassed deadline) then
        let r = syncUntil command deadline
        if r = RING_CLOSED then kWr64 vs (VM_STOPPING * 1<bytes>) 2L
        elif r <> NOT_READY then hvVcpuOnMsg vs v r
    hvVcpuReload v

// Snapshots precede freeze and park acknowledgements on this worker's ring.
let hvVcpuStats (vs: KPtr) (v: KPtr) =
    let mutable reason = 1
    while reason < HX_REASON_COUNT do
        let mutable count = hvVcpuExitReason v reason
        let mutable part = 0
        while count <> 0L do
            hvVcpuSend vs v (HVM_EXIT_STATS ||| (reason <<< 20) ||| (part <<< 18) ||| (int count &&& HV_STAT_FRAGMENT))
            count <- int64 (uint64 count >>> 18)
            part <- part + 1
        reason <- reason + 1

// The offset message can also arrive while parked, when a paused guest
// was reset rather than resumed. In either case it precedes guest entry.
let private vcAcceptThaw (vs: KPtr) (m: int) =
    let thaw = msgSize m = HV_THAW_BYTES
    if thaw then vmClockSetOffset vs (kRd64 (msgPayloadK m) 0<bytes>)
    msgRelease m
    if thaw then
        let up = int (kRd64 vs (VM_RING * 1<bytes>))
        if not (hvSendBound up HVM_THAWED) then kWr64 vs (VM_STOPPING * 1<bytes>) 2L
    thaw

let private vcFreeze (vs: KPtr) (v: KPtr) (command: Event) =
    // Finish the current exit (including any synchronous I/O), publish
    // pending output and relinquish the hardware before acknowledging.
    hvUartTxFlush vs v
    hvVcpuPut v
    hvVcpuStats vs v
    let up = int (kRd64 vs (VM_RING * 1<bytes>))
    if not (hvSendBound up HVM_FROZEN) then kWr64 vs (VM_STOPPING * 1<bytes>) 2L
    let mutable frozen = true
    while frozen && kRd64 vs (VM_STOPPING * 1<bytes>) = 0L do
        let x = syncUntil command deadlineNever
        let m = hvRingUnpack x
        if m <> 0 then frozen <- not (vcAcceptThaw vs m)
        elif x = HVM_FB_RESUME then
            frozen <- false
            if not (hvSendBound up HVM_THAWED) then kWr64 vs (VM_STOPPING * 1<bytes>) 2L
        else hvVcpuOnMsg vs v x
    kWr32 v VX_FREEZE_REQ 0
    if kRd64 vs (VM_STOPPING * 1<bytes>) = 0L then hvVcpuReload v

// Run until the VMM parks this vCPU (or tells it to exit)
let private vcLoop (vs: KPtr) (v: KPtr) shared (command: Event) =
    let i = (int (kRd64 v (VC_ID * 1<bytes>)))
    let hz = vmHz vs
    // A co-scheduled vCPU may be spinning on the guest lock held by a
    // synchronous I/O issuer. Bound a full rotation of up to eight such
    // vCPUs to 2 ms, rather than charging 2 ms per peer per port access.
    let quantum = (hz / (if shared then 4000L else 500L)) * 1L<tsc>
    let la = vmLapic vs i
    let down = (int (kRd64 v (VX_RING * 1<bytes>)))
    let mutable sliceEnd = cycles () + quantum
    // scheduling health: the longest gap between two passes of this loop
    let mutable prevTop = int64 (cycles ())
    let mutable maxGap = 0L
    while (int (kRd64 vs (VM_STOPPING * 1<bytes>))) = 0 do
        let top = int64 (cycles ())
        if top - prevTop > maxGap then maxGap <- top - prevTop
        if top - prevTop > hz then
            putS "[HV] vcpu "
            putd i
            putS " was not run for "
            putd (int ((top - prevTop) / (hz / 1000L)))
            putS " ms\n"
        prevTop <- top
        // Bounded sampling prevents a refilling peer from starving guest entry.
        let mutable remaining = 32
        while remaining > 0 && cycles () < sliceEnd do
            let x = ringTryRead down
            if x = NOT_READY then remaining <- 0
            else
                hvVcpuOnMsg vs v x
                remaining <- if x = RING_CLOSED then 0 else remaining - 1
        if kRd64 vs (VM_STOPPING * 1<bytes>) = 0L then
            if kRd32 v VX_FREEZE_REQ <> 0 then
                vcFreeze vs v command
                prevTop <- int64 (cycles ())
                sliceEnd <- cycles () + quantum
            else
                vcPoll vs v la
                let _ = vLapicTimerTick la (vmClockNow vs)
                vcPoll vs v la
                vcPower vs v i
                if kRd64 vs (VM_STOPPING * 1<bytes>) = 0L && kRd32 v VX_FREEZE_REQ = 0 then
                    if (int (kRd64 v (VX_RUNSTATE * 1<bytes>))) = 0 && (int (kRd64 v (VX_HALTED * 1<bytes>))) = 0 then
                        vcEnter vs v la sliceEnd
                        if kRd64 vs (VM_STOPPING * 1<bytes>) = 0L &&
                           (kRd64 v (VX_YIELD * 1<bytes>) = 1L || cycles () >= sliceEnd) then
                            kWr64 v (VX_YIELD * 1<bytes>) 0L
                            hvUartTxFlush vs v
                            hvVcpuPut v
                            yield_ ()
                            hvVcpuReload v
                            sliceEnd <- cycles () + quantum
                    else
                        vcSleep vs v la command
                        prevTop <- int64 (cycles ())
                        sliceEnd <- cycles () + quantum
    hvUartTxFlush vs v
    hvVcpuPut v
    if maxGap > hz / 10L then
        putS "[HV] vcpu "
        putd i
        putS " longest gap between runs="
        putd (int (maxGap / (hz / 1000L)))
        putS " ms\n"

type private VcpuBoot =
    { Index: int; Vendor: int64; RamBytes: int64; HostCpu: int; Access: GuestDmaView; Count: int; Hz: int64; Boot: int64
      Up: int; Down: int; VmId: int64; Flags: int64; Shared: bool; FbMode: int }

let private hvVcpuInitVs (vs: KPtr) (pm: VcpuBoot) =
    kZero vs (VM_PAGES * pageBytes)
    kWr64 vs (VM_VENDOR * 1<bytes>) pm.Vendor
    kWr64 vs (VM_RAMSIZE * 1<bytes>) pm.RamBytes
    hvGuestMemSetCpuView vs pm.Access
    hvFbSetMode vs pm.FbMode
    kWr64 vs (VM_NVCPU * 1<bytes>) (int64 pm.Count)
    kWr64 vs (VM_TSCHZ * 1<bytes>) pm.Hz
    kWr64 vs (VM_BOOTTSC * 1<bytes>) pm.Boot
    kWr64 vs (VM_RING * 1<bytes>) (int64 pm.Up)
    kWr64 vs (VM_ID * 1<bytes>) pm.VmId
    kWr64 vs (VM_FLAGS * 1<bytes>) pm.Flags


let private hvVcpuProc (pm: VcpuBoot) =
    let i = pm.Index
    if cpuIndex () <> pm.HostCpu then kernelPanic "VMM: wrong vCPU affinity"
    let up = pm.Up
    let down = pm.Down
    // The down ring survives HLT, freeze and guest reset. Only syncUntil's
    // waiter registration is transient, not the receive event itself.
    let command = Recv down
    let vs = pageAllocContiguousK VM_PAGES
    let mutable v = kptrNull
    if not (kIsNull vs) then
        hvVcpuInitVs vs pm
        v <- hvGuestMemVcpuAlloc vs i
    let mutable ok = 0
    if not (kIsNull v) then
        kWr64 v (VX_RING * 1<bytes>) (int64 down)
        kWr64 v (VX_RUNSTATE * 1<bytes>) (int64 2)
        if hvVcpuLoad v = 0 then putS "[HV] cannot enable virtualization on this CPU\n"
        else
            hvVcpuPut v
            ok <- 1
    else putS "[HV] vCPU alloc failed\n"
    let started = hvSendBound up (if ok = 1 then HVM_PARKED else HVM_CRASH)
    let mutable alive = if started then ok else 0
    while alive = 1 do
        let st = int (kRd64 vs (VM_STOPPING * 1<bytes>))
        if st = 2 then alive <- 0
        elif st >= 0x100 then
            kWr64 vs (VM_STOPPING * 1<bytes>) (int64 0)
            hvVcpuReload v
            vmResetVcpu vs v i
            hvVcpuResetExitStats v
            if i = 0 then vmEntryRegs v (st &&& 0xFF)
            vcLoop vs v pm.Shared command
            kWr32 v VX_FREEZE_REQ 0
            hvVcpuStats vs v
            kWr64 v (VX_RUNSTATE * 1<bytes>) (int64 2)
            if (int (kRd64 vs (VM_STOPPING * 1<bytes>))) = 1 then kWr64 vs (VM_STOPPING * 1<bytes>) (int64 0)
            hvVcpuSend vs v HVM_PARKED
        else
            let r = syncUntil command deadlineNever
            let m = hvRingUnpack r
            if m <> 0 then vcAcceptThaw vs m |> ignore
            elif r <> NOT_READY then hvVcpuOnMsg vs v r
    if not (kIsNull v) then hvVcpuFree v
    if not (kIsNull vs) then
        let mutable p = 0
        while p < VM_PAGES do
            pageFreeK (kAdd vs ((p * 4096) * 1<bytes>))
            p <- p + 1
    hvSendBound up HVM_GONE |> ignore

// ============================================================================
// VMM proc
// ============================================================================

// VMM: serve one request from a vCPU proc.
let private vmServe (vm: KPtr) (source: int) (m: int) =
    let payload = msgPayloadK m
    let kind = msgReadI64 m 0
    let addr = kRd64 payload 8<bytes>
    let size = msgReadI64 m 16
    let value = kRd64 payload 24<bytes>
    let isW = msgReadI64 m 32
    let rip = kRd64 payload 48<bytes>
    let mutable r = hvSizeMask size
    if kind = HVR_PIO then
        if isW <> 0 then
            if kRd64 vm (VM_STATE * 1<bytes>) = 0L then hvIoWrite vm (int addr) size (int value)
        else r <- hvIoRead vm (int addr) size
    elif kind = HVR_MMIO then
        if isW = 0 then r <- hvMmioRead vm addr size rip
        elif kRd64 vm (VM_STATE * 1<bytes>) = 0L then hvMmioWrite vm addr size value rip
    elif kind = HVR_UARTACK then
        kWr64 vm ((VM_UART + 56) * 1<bytes>) 0L
        vUartUpdateIrq vm
    elif kind = HVR_UART_CONFIG then vUartWrite vm (int addr) (int value)
    if isW = 1 then msgRelease m
    else
        kWr64 payload 56<bytes> r
        let reply = kRd32 (vmWorker vm source) 8<bytes>
        // A failed retirement must park the writer before it can resume
        // the guest with old backend work still outstanding.
        let parked =
            isW <> HV_WRITE_FENCED || kRd64 vm (VM_STATE * 1<bytes>) = 0L ||
            hvSendBound reply HVM_PARK
        if not parked || not (hvSendBound reply (hvRingPack m)) then
            msgRelease m
            kWr64 vm (VM_STATE * 1<bytes>) 3L

// One message from an up ring (vCPU or backend)
// A vCPU's posted writes must reach the devices before another vCPU's read
// that the guest ordered after them (e.g. under the 8250 port lock). Defer
// reads for a snapshot pass across the up rings. Each deferred entry retains
// both the message and its authenticated worker index.
let VM_RDQ = 0x2F00
let VM_RDQMAX = 16

// VMM-owner state. Acknowledgement bits identify worker up rings, not PIDs,
// timer samples, or guest-provided identifiers.
let private VP_PHASE = 0xE000<bytes>
let private VP_ACK = 0xE004<bytes>
let private VP_THAW_MSG = 0xE008<bytes>  // one unsent message handle per vCPU
let private vpIdle = 0
let private vpRunning = 1
let private vpFreezing = 2
let private vpFrozen = 3
let private vpThawing = 4

let private vmPauseAck (vm: KPtr) (source: int) (x: int) =
    let phase = kRd32 vm VP_PHASE
    if phase = vpFreezing || phase = vpThawing then
        let freezing = phase = vpFreezing
        let expected =
            if source < int (kRd64 vm (VM_NVCPU * 1<bytes>)) then
                x = (if freezing then HVM_FROZEN else HVM_THAWED)
            else
                let code = if freezing then VIO_CODE_FROZEN else VIO_CODE_THAWED
                x &&& 0xFF00 = (code ||| VIO_PAUSE_VM)
        if expected then kWr32 vm VP_ACK (kRd32 vm VP_ACK ||| (1 <<< source))

// A vCPU fault is recoverable only once PARK has completed. Keep it
// distinct from a broken worker ring, failed barrier or backend fault.
let private vmGuestFaulted = 4L

// A native guest reported success. The VM block starts zeroed, and a native VM
// runs only once.
let private VM_NATIVE_DONE = 0xE418<bytes>

/// VMM proc, after vmRunCore and before teardown: the guest wrote its
/// completion marker, halted with interrupts off and thereby ended the run.
/// False after a halt without the marker, a fault, or a stop from outside.
let vmNativeCompleted (vm: KPtr) : bool =
    kRd64 vm VM_NATIVE_DONE = 1L && kRd64 vm (VM_STATE * 1<bytes>) = 1L

let vmOnUp (vm: KPtr) (source: int) (x: int) =
    let slot = kRd32 (vmWorker vm source) 12<bytes>
    let bit = 1 <<< source
    let m = hvRingUnpack x
    if x = RING_CLOSED then
        kWr32 vm VM_UP_CLOSED (kRd32 vm VM_UP_CLOSED ||| bit)
        kWr64 vm (VM_STATE * 1<bytes>) 3L
    elif m <> 0 then
        if slot >= 0 || msgSize m <> 64 then msgRelease m
        else
            let n = int (kRd64 vm (VM_RDQ * 1<bytes>))
            if msgReadI64 m 32 <> 0 || n >= VM_RDQMAX then vmServe vm source m
            else
                let entry = kAdd vm ((VM_RDQ + 8 + n * 8) * 1<bytes>)
                kWr32 entry 0<bytes> m
                kWr32 entry 4<bytes> source
                kWr64 vm (VM_RDQ * 1<bytes>) (int64 (n + 1))
    elif slot >= 0 then
        let kind = x &&& 0xF000
        if x &&& 15 = slot && (kind = VIO_CODE_FROZEN || kind = VIO_CODE_THAWED) then vmPauseAck vm source x
        elif kRd64 vm (VM_STATE * 1<bytes>) = 0L then
            if slot = 3 && x = (HVM_ACPI_POWER ||| slot) then hvAcpiPowerButton vm |> ignore
            elif x &&& 15 = slot && (kind = VIO_CODE_IRQ || kind = VIO_CODE_CFG) then vPciVirtioBackendEvent vm x
    elif x = HVM_FROZEN || x = HVM_THAWED then vmPauseAck vm source x
    elif x = HVM_NATIVE_DONE then
        if kRd64 vm (VM_STATE * 1<bytes>) = 0L then kWr64 vm VM_NATIVE_DONE 1L
    elif x &&& HVM_EXIT_STATS <> 0 then
        let reason = (x >>> 20) &&& 31
        if int64 source < kRd64 vm (VM_NVCPU * 1<bytes>) && reason > 0 && reason < HX_REASON_COUNT then
            let shift = ((x >>> 18) &&& 3) * 18
            let p = vmExitStats vm
            let off = vmExitStatOff source reason
            let mask = int64 HV_STAT_FRAGMENT <<< shift
            let bits = int64 (x &&& HV_STAT_FRAGMENT) <<< shift
            kWr64 p off ((kRd64 p off &&& ~~~mask) ||| bits)
    elif x &&& HVM_UART_TX <> 0 then vUartTx vm x
    else
        let k = x &&& 0xF0000
        if k = HVM_EOI then vIoapicEoi vm (x &&& 0xFF)
        elif k = HVM_UART_WRITE then vUartWrite vm ((x >>> 8) &&& 7) (x &&& 0xFF)
        elif k = HVM_POWER then
            let old = kRd64 vm (VM_POWEROFF * 1<bytes>)
            kWr64 vm (VM_POWEROFF * 1<bytes>) (if (x >>> 8) &&& 1 = 1 then old ||| int64 bit else old &&& ~~~(int64 bit))
        elif k = HVM_IPI then
            let tgt = (x >>> 12) &&& 15
            let mode = (x >>> 8) &&& 7
            let vec = x &&& 0xFF
            if int64 tgt < kRd64 vm (VM_NVCPU * 1<bytes>) then
                if mode = 0 || mode = 1 then vmDown vm tgt (HVM_IRQ ||| vec)
                elif mode = 5 then vmDown vm tgt HVM_INIT
                elif mode = 6 then vmDown vm tgt (HVM_SIPI ||| vec)
        elif k = HVM_CRASH then
            let state = kRd64 vm (VM_STATE * 1<bytes>)
            let fault = if state = 0L || state = vmGuestFaulted then vmGuestFaulted else 3L
            kWr64 vm (VM_STATE * 1<bytes>) fault
            kWr64 vm (VM_POWEROFF * 1<bytes>) (kRd64 vm (VM_POWEROFF * 1<bytes>) ||| int64 bit)
        elif k = HVM_PARKED then kWr64 vm (VM_PARKED * 1<bytes>) (kRd64 vm (VM_PARKED * 1<bytes>) ||| int64 bit)

// A continuously refilled serial ring must not starve other devices or
// the VMM's CPU. In the read fence only drain writes already published
// when each ring is sampled, never wait for a producer to become idle.
let vmDrainRound (vm: KPtr) (fence: bool) =
    let n = int (kRd64 vm (VM_NUP * 1<bytes>))
    let mutable c = 0
    let mutable k = 0
    while k < n do
        let r = vmUp vm k
        let mutable left =
            if kRd32 vm VM_UP_CLOSED &&& (1 <<< k) <> 0 then 0
            elif fence then ringUsed r
            else 32
        while left > 0 do
            let x = ringTryRead r
            if x = NOT_READY then left <- 0
            else
                vmOnUp vm k x
                c <- c + 1
                left <- if x = RING_CLOSED then 0 else left - 1
                if c % 32 = 0 then yield_ ()
        k <- k + 1
    c

let vmDrainUp (vm: KPtr) : int =
    let c = vmDrainRound vm false
    let q = int (kRd64 vm (VM_RDQ * 1<bytes>))
    if q = 0 then c
    else
        let fenced = vmDrainRound vm true
        let mutable j = 0
        while j < q do
            let entry = kAdd vm ((VM_RDQ + 8 + j * 8) * 1<bytes>)
            vmServe vm (kRd32 entry 4<bytes>) (kRd32 entry 0<bytes>)
            j <- j + 1
        // Reads received during this fence need a fence of their own.
        let tail = int (kRd64 vm (VM_RDQ * 1<bytes>)) - q
        j <- 0
        while j < tail do
            kWr64 vm ((VM_RDQ + 8 + j * 8) * 1<bytes>) (kRd64 vm ((VM_RDQ + 8 + (q + j) * 8) * 1<bytes>))
            j <- j + 1
        kWr64 vm (VM_RDQ * 1<bytes>) (int64 tail)
        c + fenced + q

// Workers are fixed within each startup, pause or run loop. Keep the event
// tree in the owner's heap across sleeps, rebuilding only on ring closure
// (a closed ring is permanently ready and would starve the remaining ones).
let private vmMakeWaitUp (vm: KPtr) (control: Event) =
    let n = int (kRd64 vm (VM_NUP * 1<bytes>))
    let mutable closed = -1
    let mutable events = Never
    fun blocked extra deadline ->
        let mask = kRd32 vm VM_UP_CLOSED
        if mask <> closed then
            closed <- mask
            events <- control
            for k = 0 to n - 1 do
                if mask &&& (1 <<< k) = 0 then events <- Choose(RingReadable (vmUp vm k), events)
        let mutable wait = match extra with Never -> events | _ -> Choose(events, extra)
        if blocked <> 0 then
            for k = 0 to n - 1 do
                if blocked &&& (1 <<< k) <> 0 then
                    wait <- Choose(wait, RingWritable (kRd32 (vmWorker vm k) 8<bytes>))
        syncUntil wait deadline |> ignore

let private vmWaitVcpus (vm: KPtr) (all: int64) =
    let waitUp = vmMakeWaitUp vm Never
    let deadline = deadlineInMs 5000L<ms>
    while kRd64 vm (VM_PARKED * 1<bytes>) <> all && kRd64 vm (VM_STATE * 1<bytes>) = 0L &&
          not (deadlinePassed deadline) do
        if vmDrainUp vm = 0 then waitUp 0 Never deadline
    kRd64 vm (VM_PARKED * 1<bytes>) = all && kRd64 vm (VM_STATE * 1<bytes>) = 0L

let private vpMessageOffset i = VP_THAW_MSG + i * 4<bytes>

// Keep serving outstanding vCPU requests and backend completions while
// waiting. In particular a vCPU may need its MMIO response before it can
// leave the exit handler and acknowledge FREEZE.
let private vmPauseBarrier (vm: KPtr) (targets: int) (thaw: bool) (deadline: Deadline) =
    let n = int (kRd64 vm (VM_NVCPU * 1<bytes>))
    let workers = int (kRd64 vm (VM_NUP * 1<bytes>))
    let mutable unsent = targets
    let waitUp = vmMakeWaitUp vm Never
    while kRd32 vm VP_ACK &&& targets <> targets && kRd64 vm (VM_STATE * 1<bytes>) = 0L &&
          not (deadlinePassed deadline) do
        let mutable i = n
        let mutable count = 0
        while count < workers && unsent <> 0 do
            if i = workers then i <- 0
            let bit = 1 <<< i
            if unsent &&& bit <> 0 then
                let cmd =
                    if i >= n then (if thaw then VIO_CODE_THAW else VIO_CODE_FREEZE) ||| VIO_PAUSE_VM
                    elif thaw then
                        let offset = kRd32 vm (vpMessageOffset i)
                        if offset = 0 then HVM_FB_RESUME else hvRingPack offset
                    else HVM_FREEZE
                let down = kRd32 (vmWorker vm i) 8<bytes>
                let sent = ringTryWriteWake down cmd
                if sent = RING_CLOSED then kWr64 vm (VM_STATE * 1<bytes>) 3L
                elif sent = 1 then
                    unsent <- unsent &&& ~~~bit
                    if i < n && thaw then kWr32 vm (vpMessageOffset i) 0
            i <- i + 1
            count <- count + 1
        if vmDrainUp vm = 0 && kRd32 vm VP_ACK &&& targets <> targets && kRd64 vm (VM_STATE * 1<bytes>) = 0L then
            waitUp unsent Never deadline
    kRd32 vm VP_ACK &&& targets = targets && kRd64 vm (VM_STATE * 1<bytes>) = 0L

let private vmPauseFailed (vm: KPtr) (why: string) =
    putS "[HV] worker "
    putS why
    putS " barrier failed\n"
    kWr64 vm (VM_STATE * 1<bytes>) 3L
    kWr32 vm VP_PHASE vpIdle
    false

// Local to the VM owner, not a capability that may be sent to a manager.
// A successful return fences all guest entry and guest-memory backend work.
let vmFreeze (vm: KPtr) : bool =
    let phase = kRd32 vm VP_PHASE
    if kRd64 vm (VM_STATE * 1<bytes>) <> 0L then false
    elif phase = vpFrozen then true
    elif phase <> vpRunning then false
    else
        let cpus = (1 <<< int (kRd64 vm (VM_NVCPU * 1<bytes>))) - 1
        let workers = (1 <<< int (kRd64 vm (VM_NUP * 1<bytes>))) - 1
        let deadline = deadlineInMs 5000L<ms>
        kWr32 vm VP_PHASE vpFreezing
        kWr32 vm VP_ACK 0
        // Stop producers first. Device kicks already queued can complete;
        // unsent transport work is retained for thaw.
        if vmPauseBarrier vm cpus false deadline &&
           vmPauseBarrier vm (workers &&& ~~~cpus) false deadline then
            vmClockFreeze vm (int64 (cycles ()))
            kWr32 vm VP_PHASE vpFrozen
            true
        else vmPauseFailed vm "freeze"

let private vmResumeWorkers (vm: KPtr) (targets: int) =
    let n = int (kRd64 vm (VM_NVCPU * 1<bytes>))
    let mutable allocated = 0
    let mutable space = true
    while allocated < n && space do
        let m = msgAllocScoped HV_THAW_BYTES
        if m = 0 then space <- false
        else
            kWr32 vm (vpMessageOffset allocated) m
            allocated <- allocated + 1
    // Do not alter the paused clock or release a subset on allocation failure.
    let mutable resumed = false
    if space then
        let offset = vmClockThaw vm (int64 (cycles ()))
        let mutable i = 0
        while i < n do
            kWr64 (msgPayloadK (kRd32 vm (vpMessageOffset i))) 0<bytes> offset
            i <- i + 1
        kWr32 vm VP_PHASE vpThawing
        kWr32 vm VP_ACK 0
        // A resumed vCPU can immediately issue a PCI bus-master fence. Finish
        // backend thaw first so that fence cannot consume a THAWED event.
        let cpuMask = (1 <<< n) - 1
        let deadline = deadlineInMs 5000L<ms>
        resumed <- vmPauseBarrier vm (targets &&& ~~~cpuMask) true deadline &&
                   vmPauseBarrier vm (targets &&& cpuMask) true deadline
        if not resumed then vmPauseFailed vm "thaw" |> ignore
    let mutable i = 0
    while i < allocated do
        let at = vpMessageOffset i
        let m = kRd32 vm at
        if m <> 0 then
            msgRelease m
            kWr32 vm at 0
        i <- i + 1
    resumed

let vmThaw (vm: KPtr) : bool =
    let phase = kRd32 vm VP_PHASE
    if kRd64 vm (VM_STATE * 1<bytes>) <> 0L then false
    elif phase = vpRunning then true
    elif phase <> vpFrozen then false
    elif vmResumeWorkers vm ((1 <<< int (kRd64 vm (VM_NUP * 1<bytes>))) - 1) then
        kWr32 vm VP_PHASE vpRunning
        true
    else false

// Freeze only CPUs. Every participant calls hvVcpuPut before its ACK
// (INVEPT on VMX, flush on the next SVM entry). Backends cannot DMA to
// this aperture and the virtual clock keeps running throughout scanout.
let private vmFbSnapshot vm cpus display =
    kWr32 vm VP_PHASE vpFreezing
    kWr32 vm VP_ACK 0
    if vmPauseBarrier vm cpus false (deadlineInMs 5000L<ms>) then
        hvFbRefresh vm display
        kWr32 vm VP_PHASE vpThawing
        kWr32 vm VP_ACK 0
        if vmPauseBarrier vm cpus true (deadlineInMs 5000L<ms>) then kWr32 vm VP_PHASE vpRunning
        else vmPauseFailed vm "framebuffer resume" |> ignore
    elif kRd64 vm (VM_STATE * 1<bytes>) = 0L then vmPauseFailed vm "framebuffer freeze" |> ignore

// Keep management live even while frozen: a stop can PARK without thawing.
let private vmRunCore (vm: KPtr) (boot: HvBootInput) (display: HvFbDisplay option) control (step: KPtr -> Deadline) =
    let mode = boot.Mode
    let n = int (kRd64 vm (VM_NVCPU * 1<bytes>))
    let all = int64 ((1 <<< n) - 1)
    kWr64 vm (VM_POWEROFF * 1<bytes>) 0L
    vmResetExitStats vm
    // A reset may leave the clock frozen and vCPUs parked. RESET already
    // retired the old queues. Install the same offset on CPUs before START.
    if not (vmClockFrozen vm) || vmResumeWorkers vm (int all) then
        kWr64 vm (VM_PARKED * 1<bytes>) 0L
        kWr32 vm VP_PHASE vpRunning
        vmDownAll vm (HVM_START ||| mode)
        let waitUp = vmMakeWaitUp vm control
        let waitPark = vmMakeWaitUp vm Never
        let mutable stopping = false
        let mutable parkDeadline = deadlineNever
        let mutable parkPending = int all
        let mutable finished = false
        while not finished do
            let served = vmDrainUp vm
            let mutable deadline = if kRd64 vm (VM_STATE * 1<bytes>) = 0L then step vm else deadlineNever
            let running = kRd32 vm VP_PHASE = vpRunning && kRd64 vm (VM_STATE * 1<bytes>) = 0L
            let mutable retryVirtio = if running then vioFlush vm else Never
            let mutable blocked = 0
            if running then
                vmTick vm boot.Media
                if pciEnabled vm then
                    let flags = kRd64 vm (VM_FLAGS * 1<bytes>)
                    if flags &&& VM_XHCI_TEST_READY <> 0L then
                        kWr64 vm (VM_FLAGS * 1<bytes>) (flags &&& ~~~(VM_XHCI_TEST_ARM ||| VM_XHCI_TEST_READY))
                        HvXhci.xhciKey vm 30 1
                        HvXhci.xhciKey vm 30 0
                    let idle = HvXhci.xhciService vm
                    deadline <- deadlineEarliest deadline (hvTimerDeadline idle (int64 (cycles ())))
                    blocked <- hvMsiRetry vm
                blocked <- blocked ||| vIoapicRetry vm
                if kRd64 vm (VM_POWEROFF * 1<bytes>) = all then
                    hvConsoleLineFlush vm
                    putS "[HV] guest halted with interrupts off (power off)\n"
                    kWr64 vm (VM_STATE * 1<bytes>) 1L
            if kRd64 vm (VM_STATE * 1<bytes>) <> 0L then
                if not stopping then
                    stopping <- true
                    parkDeadline <- deadlineInMs 5000L<ms>
                let mutable i = 0
                while i < n && parkPending <> 0 do
                    let bit = 1 <<< i
                    if parkPending &&& bit <> 0 then
                        let rc = ringTryWriteWake (vmVcpu vm i) HVM_PARK
                        if rc <> 0 then parkPending <- parkPending &&& ~~~bit
                        if rc = RING_CLOSED then kWr64 vm (VM_STATE * 1<bytes>) 3L
                    i <- i + 1
                if kRd64 vm (VM_PARKED * 1<bytes>) = all then finished <- true
                elif deadlinePassed parkDeadline then
                    // Reboot cannot reuse RAM without every vCPU parked.
                    vmPauseFailed vm "park" |> ignore
                    finished <- true
            if not finished then
                let mutable snapshot = false
                if running && not stopping then
                    match display with
                    | Some d ->
                        let struct (due, ready) = hvFbSchedule vm d
                        if deadlinePassed due then
                            vmFbSnapshot vm (int all) d
                            snapshot <- true
                        else
                            deadline <- deadlineEarliest deadline due
                            match ready with
                            | Never -> ()
                            | _ -> retryVirtio <- Choose(retryVirtio, ready)
                    | None -> ()
                    deadline <- deadlineEarliest deadline (hvTimerDeadline (vmNextDeadline vm) (vmClockNow vm))
                if served <> 0 || snapshot then yield_ ()
                elif stopping then waitPark parkPending Never parkDeadline
                elif deadlinePassed deadline then yield_ ()
                else waitUp blocked retryVirtio deadline
    else
        kWr64 vm (VM_STATE * 1<bytes>) 3L
    kWr32 vm VP_PHASE vpIdle
    // Exit reports precede PARKED on each up ring.
    hvConsoleLineFlush vm

let vmRun (vm: KPtr) (boot: HvBootInput) (display: HvFbDisplay option) =
    vmRunCore vm boot display Never (fun _ -> deadlineNever)

// Standalone Linux claim: pause with the real console/block/net drivers
// configured, check the clock while held, then let their I/O checks run.
let vmRunPauseTest (vm: KPtr) (boot: HvBootInput) (display: HvFbDisplay option) =
    let mutable stage = 0
    let mutable until = deadlineNever
    let mutable pausedAt = 0L
    let driverReady vm slot = kRd64 (vioSlot vm slot) (VIO_STATUS * 1<bytes>) &&& 4L <> 0L
    vmRunCore vm boot display Never (fun owner ->
        if stage = 0 && driverReady owner 0 && driverReady owner 1 && driverReady owner 2 then
            if vmFreeze owner then
                pausedAt <- vmClockNow owner
                until <- deadlineInMs 250L<ms>
                putS "[HV] pause-test frozen\n"
                stage <- 1
            else kWr64 owner (VM_STATE * 1<bytes>) 3L
        elif stage = 1 && deadlinePassed until then
            if vmClockNow owner = pausedAt then
                putS "[HV] pause-test releasing\n"
                if vmThaw owner then
                    putS "[HV] pause-test thawed\n"
                    stage <- 2
                else kWr64 owner (VM_STATE * 1<bytes>) 3L
            else kWr64 owner (VM_STATE * 1<bytes>) 3L
        if stage = 1 then until else deadlineNever)

// Guest execution has stopped. Consume a snapshot without issuing new I/O.
let private vmDiscardWorkerMessages (r: int) =
    let mutable left = ringUsed r
    while left > 0 do
        let m = hvRingUnpack (ringTryRead r)
        if m <> 0 then msgRelease m
        left <- left - 1

// A GONE/FAILED message may be visible while its producer still accesses the
// ring's waiter word. Only the scheduler can confirm that the exact worker
// cannot touch the ring again. Drain up rings while trying to send EXIT; a
// worker might be blocked publishing its final message, or have exited already.
let private vmRetireWorkers (vm: KPtr) (count: int) =
    let vcpus = int (kRd64 vm (VM_NVCPU * 1<bytes>))
    let deadline = deadlineInMs 5000L<ms>
    let mutable pending = (1 <<< count) - 1
    let mutable sent = 0
    let mutable timeLeft = true
    while pending <> 0 && timeLeft do
        // Take a final retirement sample after the last sleep, even if the
        // deadline passed. Do not send any further commands after it.
        timeLeft <- not (deadlinePassed deadline)
        let mutable events = Never
        let mutable i = 0
        while i < count do
            let bit = 1 <<< i
            if pending &&& bit <> 0 then
                let w = vmWorker vm i
                let identity = kRd64 w 0<bytes> * 1L<procidentity>
                if rtProcRetired identity then pending <- pending &&& ~~~bit
                elif timeLeft then
                    let up = vmUp vm i
                    vmDiscardWorkerMessages up
                    events <- Choose(events, Retired identity)
                    let x = ringTryRead up
                    if x <> RING_CLOSED then
                        let m = hvRingUnpack x
                        if m <> 0 then msgRelease m
                        events <- Choose(events, RingReadable up)
                        if sent &&& bit = 0 then
                            let down = kRd32 w 8<bytes>
                            let cmd = if i < vcpus then HVM_EXIT else VIO_CODE_EXIT
                            let rc = ringTryWriteWake down cmd
                            if rc = 1 then sent <- sent ||| bit
                            elif rc = 0 then events <- Choose(events, RingWritable down)
            i <- i + 1
        if pending <> 0 && timeLeft then syncUntil events deadline |> ignore
    if pending <> 0 then
        putS "[HV] teardown: procs not gone (worker mask "
        putxL (int64 pending)
        putS ")\n"
    pending = 0

// A timeout is not permission to free memory that a worker may still use.
// releaseMappings frees what the caller mapped into the nested root. It runs
// only after every worker retired, while the nested tables still exist.
let private vmTeardownWith (vm: KPtr) (releaseMappings: unit -> unit) =
    let count = int (kRd64 vm (VM_NUP * 1<bytes>))
    hvGuestMemStopDma vm
    let deferred = int (kRd64 vm (VM_RDQ * 1<bytes>))
    for i in 0 .. deferred - 1 do
        msgRelease (kRd32 vm ((VM_RDQ + 8 + i * 8) * 1<bytes>))
    kWr64 vm (VM_RDQ * 1<bytes>) 0L
    let retired = vmRetireWorkers vm count && hvGuestMemRetire vm
    if retired then
        let mutable i = 0
        while i < count do
            ringFree (kRd32 (vmWorker vm i) 8<bytes>)
            ringFree (vmUp vm i)
            i <- i + 1
        let root = kvaOfPaddr (paddrOf (kRd64 vm (VM_NPTROOT * 1<bytes>)))
        hvMsiClear vm
        viommuFree vm
        releaseMappings ()
        vmFreeRam root (kRd64 vm (VM_RAMSIZE * 1<bytes>) * 1L<bytes>)
        hvNptFree root
        hvFbFree vm
        hvDetachEdu vm
        pageFreeK (vmExitStats vm)
        vmFreePages vm VM_PAGES
    retired

let vmTeardown (vm: KPtr) = vmTeardownWith vm ignore

let private dmaProbeIova = 0x1000000L<guestiova>
let private dmaProbeCrossPage = 0x1800000L<guestiova>

let private vmProbeDma (down: RecvEndpoint, up: SendEndpoint, kind: int) =
    let until = deadlineInMs 5000L<ms>
    let receive () = syncUntil (endpointRecvEvent down) until
    let serial = receive ()
    let pid = receive ()
    let page = pageAllocK ()
    let mutable passed = false
    if serial > 0 && pid > 0 && not (kIsNull page) then
        kZero page pageBytes
        let view = hvGuestDmaView 0
        let peer = int64 (procIdentityOf (pid * 1<pid>) serial) * 1L<guestdmaview>
        let rd = GuestDmaDirection.GuestDmaRead
        let wr = GuestDmaDirection.GuestDmaWrite
        let addr =
            if kind = 0 then 0x1000L<guestiova>
            elif kind = 1 then dmaProbeIova
            else dmaProbeIova + 8192L<guestiova>
        let struct (absent, _) = bqRead page addr 8
        hvGuestDmaWriteView page 40<bytes> peer
        let struct (foreign, _) = bqRead page addr 8
        let denied = not absent && not foreign && hvGuestDmaView 1 = noGuestDmaView &&
                     not (bqWrite page addr 8 0x12345678L)
        hvGuestDmaWriteView page 40<bytes> view
        let struct (read, marker) = bqRead page addr 8
        if kind = 1 then
            passed <- denied && read && marker = 0x2222L &&
                      not (bqRange page wr addr 8L<bytes>) && not (bqWrite page addr 8 0x3333L)
        elif kind = 2 then
            let src = kAdd page 128<bytes>
            let cross = dmaProbeCrossPage + 4092L<guestiova>
            let struct (unmapped, _) = bqRead page dmaProbeIova 1
            kWr64 src 0<bytes> -1L
            let wrote = bqWrite page cross 4 0x76543210L
            let deniedCross = not (bqCopy page cross src 8<bytes> wr) && not (bqWrite page cross 8 -1L)
            let struct (crossOk, after) = bqRead page cross 8
            passed <- denied && read && marker = 0x2222L && not unmapped &&
                      wrote && deniedCross && crossOk && after = 0x76543210L
        else
            let setup = msgAlloc VIO_SETUP_SIZE
            if setup <> 0 then
                let m = msgPayloadK setup
                kWr64 m 0<bytes> 0L
                kWr64 m 8<bytes> 4L
                kWr64 m 16<bytes> 0x1FFFF0L
                kWr64 m 24<bytes> 0x3FFFFCL
                kWr64 m 32<bytes> 0x5FFFFCL
                hvGuestDmaWriteView m 40<bytes> peer
                kWr64 m 48<bytes> 0L // no negotiated features
                bqSetup page setup
                let foreignSetup = bqReady page <> 0
                hvGuestDmaWriteView m 40<bytes> view
                bqSetup page setup
                msgRelease setup

                let src = kAdd page 128<bytes>
                let dst = kAdd page 256<bytes>
                let mutable i = 0
                while i < 64 do
                    kWr8 src (i * 1<bytes>) (i + 1)
                    i <- i + 1
                let data = 0x1FFFF0L<guestiova>
                let mmio = guestIOVA HV_RAM_LOW_LIMIT
                let offEnd = 0x7FFFFFL<guestiova>
                let copied = bqCopy page data src 64<bytes> wr && bqCopy page data dst 64<bytes> rd
                let deniedBounds =
                    not (bqCopy page offEnd src 2<bytes> wr) &&
                    not (bqRange page rd (0x7FFFFFFFFFFFFFFFL * 1L<guestiova>) 2L<bytes>) &&
                    not (bqRange page rd (guestIOVA -1L) 1L<bytes>) &&
                    not (bqRange page rd mmio 0L<bytes>) &&
                    not (bqWrite page mmio 1 0x44L) &&
                    not (bqRange page rd (guestIOVA HV_RAM_HIGH_BASE) 1L<bytes>)
                let struct (lastOk, last) = bqRead page offEnd 1
                let struct (descOk, desc, _, _, _) = bqDesc page 1
                let avail = bqWrite page 0x3FFFFEL<guestiova> 2 1L && bqWrite page 0x400000L<guestiova> 2 2L
                let completed = bqPop page = 2 && bqPush page 2 37
                let struct (idxOk, usedIdx) = bqRead page 0x5FFFFEL<guestiova> 2
                let struct (entryOk, entry) = bqRead page 0x600000L<guestiova> 8
                passed <- denied && read && marker = 0x1111L && not foreignSetup && copied &&
                          deniedBounds && lastOk && last = 0L && descOk && int64 desc = 0x1817161514131211L &&
                          avail && completed && idxOk && usedIdx = 1L && entryOk && entry = (37L <<< 32) + 2L
                i <- 0
                while passed && i < 64 do
                    passed <- kRd8 src (i * 1<bytes>) = kRd8 dst (i * 1<bytes>)
                    i <- i + 1
    if endpointTrySend up (if passed then 1 else 0) = 1 && kind <> 2 && receive () = 1 then
        let address = if kind = 0 then 0x1000L<guestiova> else dmaProbeIova
        let struct (stillAllowed, marker) = if kIsNull page then struct (false, 0L) else bqRead page address 8
        let settled = passed &&
                      (if kind = 0 then not stillAllowed && not (bqWrite page address 8 0x5555L)
                       else stillAllowed && marker = 0x2222L)
        endpointTrySend up (if settled then 1 else 0) |> ignore
    if not (kIsNull page) then pageFreeK page

let private vmStartDmaProbe (vm: KPtr) (kind: int) =
    let struct (cmd, tx, rx) = endpointCreate 4
    let struct (result, fromWorker, toOwner) = endpointCreate 4
    let direction = if kind = 1 then GuestDmaDirection.GuestDmaRead else GuestDmaDirection.GuestDmaReadWrite
    let cpu = (kind + 1) % rtOnlineCpus
    let child =
        if cmd = 0L<endpointctl> || result = 0L<endpointctl> then 0L<procidentity>
        else
            spawnWithEndpointWiring "hv-dma-probe" cpu (heapSize 262144L<bytes>) 0L<bytes> (fun worker ->
                let childRx = endpointMoveRecv rx worker false
                let childTx = endpointMoveSend fromWorker worker false
                if childRx = 0L<recvendpoint> || childTx = 0L<sendendpoint> ||
                   not (hvGuestMemBindDma vm worker 0 direction) then None
                else Some (childRx, childTx, kind)) vmProbeDma
    struct (child, cmd, result, tx, toOwner)

let private vmProbeTicket (tx: SendEndpoint) (worker: ProcIdentity) (pid: Pid) =
    endpointTrySend tx (int (int64 worker >>> 32)) = 1 && endpointTrySend tx (int pid) = 1

let private vmProbeAck (rx: RecvEndpoint) = syncUntil (endpointRecvEvent rx) (deadlineInMs 5000L<ms>) = 1

let private vmProbeRetire (worker: ProcIdentity) (cmd: EndpointCtl) (result: EndpointCtl) =
    endpointRevoke cmd |> ignore
    endpointRevoke result |> ignore
    if worker = 0L<procidentity> then false
    else
        Proc.waitRetired worker (deadlineInMs 5000L<ms>)

// Two live independent VM roots exercise the same GPA concurrently. Retire
// one while its worker is still live, then replace the other worker and try a
// ticket carrying the retired serial and the new worker's own PID.
let vmCheckRamCross (vm: KPtr) =
    let vendor = int (kRd64 vm (VM_VENDOR * 1<bytes>))
    let a = vmCreate vendor 0x800000L<bytes> 0
    let b = vmCreate vendor 0x200000L<bytes> 1
    let tested =
        if kIsNull a || kIsNull b then false
        else
            let root = kvaOfPaddr (paddrOf (kRd64 a (VM_NPTROOT * 1<bytes>)))
            let first = paddrOfKva (vmHost a 0L)
            let second = paddrOfKva (vmHost a 0x200000L)
            if int64 second = int64 first + 0x200000L then
                hvNptMap2M vendor root 0L second |> ignore
                hvNptMap2M vendor root 0x200000L first |> ignore
            let backing = vmHost a 0L
            let mapped = hvNptMapMmio vendor root HV_RAM_LOW_LIMIT (paddrOfKva backing) = 1
            if not mapped || not (viommuInit b 1 && hvGuestMemEnableIommu b) then false
            else
                let iommu = viommuCompartment b
                let original = int64 dmaProbeIova
                let cross = int64 dmaProbeCrossPage
                let map first gpa rights = viommuMap iommu 1 first (first + 4095L) gpa rights = viommuOk
                let remapped = viommuAttach iommu 1 8 0 = viommuOk &&
                               map original 0x1000L 1 && map (original + 8192L) 0x1000L 1 &&
                               map cross 0x3000L 3 && map (cross + 4096L) 0x4000L 1
                if not remapped then false
                else
                    kWr64 (vmHost a 0x1000L) 0<bytes> 0x1111L
                    kWr64 (vmHost b 0x1000L) 0<bytes> 0x2222L
                    let struct (aid, ac, ar, atx, arx) = vmStartDmaProbe a 0
                    let struct (bid, bc, br, btx, brx) = vmStartDmaProbe b 1
                    let aSent = aid <> 0L<procidentity> && bid <> 0L<procidentity> && vmProbeTicket atx bid (procIdentityPid bid)
                    let bSent = aSent && vmProbeTicket btx aid (procIdentityPid aid)
                    let initial = bSent && vmProbeAck arx && vmProbeAck brx
                    let refusedWhileLive = initial && not (hvGuestMemRetire a)
                    let aEnd = refusedWhileLive && endpointTrySend atx 1 = 1
                    let bEnd = refusedWhileLive && endpointTrySend btx 1 = 1
                    let settled = aEnd && bEnd && vmProbeAck arx && vmProbeAck brx
                    let aGone = vmProbeRetire aid ac ar
                    let bGone = vmProbeRetire bid bc br
                    let staleDenied =
                        if not (bGone && hvGuestMemReleaseDma b 0) ||
                           viommuUnmap iommu 1 original (original + 4095L) <> viommuOk then false
                        else
                            let struct (cid, cc, cr, ctx, crx) = vmStartDmaProbe b 2
                            let denied = cid <> 0L<procidentity> && vmProbeTicket ctx bid (procIdentityPid cid) && vmProbeAck crx
                            vmProbeRetire cid cc cr && denied
                    hvNptHost root HV_RAM_LOW_LIMIT = backing &&
                    kIsNull (hvNptHostRange root (HV_RAM_LOW_LIMIT + 4095L) 2L<bytes>) &&
                    kRd8 backing 0<bytes> = 0 && settled && aGone && staleDenied && viommuHasFault iommu &&
                    kRd64 (vmHost a 0x1000L) 0<bytes> = 0x1111L && kRd64 (vmHost b 0x1000L) 0<bytes> = 0x2222L
    let aFreed = not (kIsNull a) && vmTeardown a
    let bFreed = not (kIsNull b) && vmTeardown b
    procReapDead ()
    let ok = tested && aFreed && bFreed
    putS (if ok then "[HV] GuestMem OK\n[HV] RAM-cross OK\n" else "[HV] GuestMem FAIL\n[HV] RAM-cross FAIL\n")
    ok

// Spawn vCPU proc i (rings first; the proc copies its parameters)
let private vmSpawnVcpu (vm: KPtr) (i: int) (cpu: int) shared : int =
    let count = int (kRd64 vm (VM_NVCPU * 1<bytes>))
    let mutable down = 0
    let mutable up = 0
    let identity =
        spawnWithEndpointWiring "hv-vcpu" cpu (heapSize 262144L<bytes>) 0L<bytes> (fun worker ->
            let struct (d, u) = vmWorkerChannels worker
            down <- d
            up <- u
            if up = 0 || not (hvGuestMemBindCpu vm worker i) then None
            else
                Some { Index = i; Vendor = kRd64 vm (VM_VENDOR * 1<bytes>)
                       RamBytes = kRd64 vm (VM_RAMSIZE * 1<bytes>)
                       HostCpu = cpu; Access = int64 worker * 1L<guestdmaview>; Count = count; Hz = kRd64 vm (VM_TSCHZ * 1<bytes>)
                       Boot = kRd64 vm (VM_BOOTTSC * 1<bytes>); Up = up; Down = down; Shared = shared
                       FbMode = hvFbMode vm
                       VmId = kRd64 vm (VM_ID * 1<bytes>); Flags = kRd64 vm (VM_FLAGS * 1<bytes>) }) hvVcpuProc
    if identity <> 0L<procidentity> then
        kWr64 vm ((VM_VCPUS + i * 8) * 1<bytes>) (int64 down)
        vmAddWorker vm identity up down -1
    int (procIdentityPid identity)

let private vmRingProbeTarget (gate, down, up) =
    let limit = deadlineInMs 5000L<ms>
    if (syncUntil (Recv gate) limit) = 1 then
        let m = hvRingUnpack (syncUntil (Recv down) limit)
        if m <> 0 then
            let valid = msgReadI32 m 0 = 613 && ringTryRead down = 7 && ringTryRead down = 8
            msgWriteI32 m 0 (if valid then 614 else 0)
            if ringTryWriteWake up (hvRingPack m) <> 1 then msgRelease m
        if (syncUntil (Recv gate) limit) = 2 then
            // Exit with one checked-out message and another still queued.
            // The scheduler discards both before publishing retirement.
            ringTryRead down |> ignore

let private vmRingProbeForeign (foreignDown, foreignUp, foreignMsg, closing, verdict) =
    ringFree foreignDown
    ringFree foreignUp
    ringSetReader foreignDown
    ringSetWaiterWord foreignDown (int (selfPid ()))
    let rejected =
        ringTryWriteWake foreignDown 9 = RING_CLOSED &&
        ringTryWriteWake (foreignDown &&& ~~~0x8000) 9 = 0 &&
        ringTryRead foreignUp = RING_CLOSED &&
        trySync (Recv foreignDown) = RING_CLOSED &&
        ringReaderSerial foreignDown = -1 &&
        kIsNull (msgAtK foreignMsg 0 4)
    msgRelease foreignMsg
    let queued = msgAllocScoped 4
    let pending = msgAllocScoped 4
    if rejected && queued <> 0 && pending <> 0 && ringTryWriteWake closing (hvRingPack queued) = 1 then
        msgWriteI32 pending 0 721
        if ringTryWriteWake verdict 1 = 1 then
            let result = syncUntil (Send (closing, hvRingPack pending)) (deadlineInMs 5000L<ms>)
            let ok = result = RING_CLOSED && msgValid queued = 0 && msgReadI32 pending 0 = 721
            if msgValid pending = 1 then msgRelease pending
            ringTryWriteWake verdict (if ok then 2 else 0) |> ignore
    else ringTryWriteWake verdict 0 |> ignore

let private vmRingProbe () =
    let owner = currentProcIdentity ()
    let cpu = if rtOnlineCpus > 1 then 1 else 0
    let mutable gate = 0
    let mutable down = 0
    let mutable up = 0
    let target =
        spawnWithEndpointWiring "ring-target" cpu (heapSize 262144L<bytes>) 0L<bytes> (fun child ->
            gate <- ringCreateBound 2 owner child
            down <- ringCreateBoundMessages 4 owner child
            up <- ringCreateBoundMessages 2 child owner
            if gate = 0 || down = 0 || up = 0 then None else Some (gate, down, up)) vmRingProbeTarget
    let m = msgAllocScoped 4
    let pending = msgAllocScoped 4
    let tail = msgAllocScoped 4
    let deadline = deadlineInMs 5000L<ms>
    let mutable closing = 0
    let mutable verdict = 0
    let mutable peer = 0L<procidentity>
    let mutable carried = false
    if target <> 0L<procidentity> && m <> 0 && pending <> 0 && tail <> 0 then
        msgWriteI32 m 0 613
        msgWriteI32 pending 0 722
        if ringTryWriteWake down (hvRingPack m) = 1 &&
           ringTryWriteWake down 7 = 1 && ringTryWriteWake down 8 = 1 &&
           ringTryWriteWake down (hvRingPack pending) = 0 && msgReadI32 pending 0 = 722 &&
           msgValid m = 0 && ringTryRead down = RING_CLOSED && ringTryWriteWake up 9 = RING_CLOSED then
            peer <-
                spawnWithEndpointWiring "ring-foreign" cpu (heapSize 262144L<bytes>) 0L<bytes> (fun child ->
                    closing <- ringCreateBoundMessages 2 child owner
                    verdict <- ringCreateBound 4 child owner
                    if closing = 0 || verdict = 0 then None else Some (down, up, m, closing, verdict)) vmRingProbeForeign
            if peer <> 0L<procidentity> && (syncUntil (Recv verdict) deadline) = 1 then
                ringFree closing
                if (syncUntil (Recv verdict) deadline) = 2 && ringTryWriteWake gate 1 = 1 then
                    let returned = hvRingUnpack (syncUntil (Recv up) deadline)
                    carried <- returned = m && msgReadI32 m 0 = 614 &&
                               ringTryWriteWake down (hvRingPack pending) = 1 &&
                               ringTryWriteWake down (hvRingPack tail) = 1 &&
                               ringTryWriteWake gate 2 = 1
    if msgValid m = 1 then msgRelease m
    if msgValid pending = 1 then msgRelease pending
    if msgValid tail = 1 then msgRelease tail
    // Closing the gate cancels early failures. On success the target exits
    // with work pending, and its exact old identity may no longer be wired.
    if not carried then ringFree gate
    let targetGone = target <> 0L<procidentity> && Proc.waitRetired target deadline
    let peerGone = peer <> 0L<procidentity> && Proc.waitRetired peer deadline
    let stale =
        if carried && targetGone then
            ringTryWriteWake down 11 = RING_CLOSED && ringTryRead up = RING_CLOSED &&
            ringCreateBound 2 owner target = 0 && ringUsed down = 0
        else false
    ringFree gate
    ringFree down
    ringFree up
    ringFree closing
    ringFree verdict
    procReapDead ()
    let ok = stale && peerGone
    putS (if ok then "[HV] ring authority OK\n" else "[HV] ring authority FAIL\n")
    ok

let vmReport (vm: KPtr) =
    putS "[HV] VM stopped state="
    let state = kRd64 vm (VM_STATE * 1<bytes>)
    putd (if state = vmGuestFaulted then 3 else int state)
    putS " exits=0x"
    putxL (vmVcpuExitCount vm -1)
    putS " free pages="
    putd (pageFreeCount ())
    nl ()
    let n = int (kRd64 vm (VM_NVCPU * 1<bytes>))
    let mutable cpu = 0
    while cpu < n do
        putS "[HV] exit reasons vm="
        putd (int (kRd64 vm (VM_ID * 1<bytes>)))
        putS " vcpu="
        putd cpu
        let mutable reason = 1
        while reason < HX_REASON_COUNT do
            let count = vmExitReasonCount vm cpu reason
            if count <> 0L then
                putS " "
                putd reason
                putS "="
                putxL count
            reason <- reason + 1
        nl ()
        cpu <- cpu + 1

// ============================================================================
// Native guest: one vCPU, RAM, COM1, a virtual xAPIC and an HvLink aperture.
// No PCI, virtio, ACPI, MP table, fw_cfg or Linux boot protocol.
// ============================================================================

let private vmNativeLanes = 16

// VM_STATE value for a stop requested by the link, the step callback or the
// launch root. Distinct from every guest-initiated state.
let private vmNativeStopped = 5L

// Host pages one instance uses besides guest RAM, the link with its own nested
// tables, and the vCPU proc's heap and stack:
//    18  VM block (16), nested root, exit statistics
//     4  nested tables: PDPT, three RAM PDs
//    27  vCPU: its private VM block (16) and hardware state (11)
//     4  its two bound rings
//     5  HSAVE/VMXON page, CPU table (2), stack guard page-table splits (2)
let private vmNativeFixedPages = 58

// A production VMM proc. The bulk link alone needs a 32 KiB frame array.
let private vmNativeOwnerHeap () = heapSize 2097152L<bytes>

let private vmNativeLinkPages (window: bool) =
    if window then HvLink.bulkPages vmNativeLanes else HvLink.pages vmNativeLanes

// Most host pages one instance can hold besides guest RAM. The runner's own
// heap and stack count only if they exist just for this VM (owned): then also
// its control and status rings (2) and stack guard splits (2). The link's count
// includes all its nested tables. The heap size is vmSpawnVcpu's.
let private vmNativeOverheadPages (window: bool) (owned: bool) =
    vmNativeLinkPages window + vmNativeFixedPages
    + rtSpawnPageCost (heapSize 262144L<bytes>) 0L<bytes>
    + (if owned then rtSpawnPageCost (vmNativeOwnerHeap ()) 0L<bytes> + 4 else 0)

let private vmNativePages (boot: HvBootInput) window owned = boot.RamMiB * 256 + vmNativeOverheadPages window owned

let private vmNativeFail (why: string) =
    putS "[RBT-NATIVE] "
    putS why
    nl ()
    false

// Slot 1 of the link carries Environment.Bootstrap. The host may publish only
// on even slots and never reuses one, so a guest gets at most 8 channels.
let private vmNativeBootSlot = 1

// The Window contract (WindowProvider.role). Its presence at bootstrap selects
// the bulk aperture.
let private vmNativeIsWindow (role: Environment.Role) =
    role.Id = 20 && role.Version = 1 && role.Rights = 1

type private VmNativeGrant = { Contract: Environment.Role; Endpoints: Wire.Channel<unit> }

// Launch's send callback for one root, which stays on the root after bootstrap.
// It collects the initial grants before any VM exists, because they decide how
// much to reserve. Later frames go to Forward, or are refused when it is None:
// before the guest is connected, and again once it has ended.
type private VmNativeRelay =
    { mutable Initial: VmNativeGrant list
      mutable Collected: bool
      mutable Bulk: bool
      mutable Forward: (Wire.Frame -> bool) option }

let private vmNativeCollect (relay: VmNativeRelay) (frame: Wire.Frame) : bool =
    match Environment.BootstrapCodec.tryDecode frame with
    | Some (Environment.Bootstrap.Grant (role, port)) ->
        // The relay holds the pair now; the frame must not close it.
        Wire.detach frame |> ignore
        let grant : VmNativeGrant = { Contract = role; Endpoints = port }
        relay.Initial <- relay.Initial @ [ grant ]
        if vmNativeIsWindow role then relay.Bulk <- true
        true
    | Some Environment.Bootstrap.Ready ->
        relay.Collected <- true
        true
    | _ -> false

// The aperture is fixed before the vCPU starts, so a first Window grant that
// comes later has no bulk memory and is refused. The caller keeps the port.
let private vmNativeForward (relay: VmNativeRelay) (frame: Wire.Frame) : bool =
    match relay.Forward with
    | None -> false
    | Some forward ->
        match Environment.BootstrapCodec.tryDecode frame with
        | Some (Environment.Bootstrap.Grant (role, _)) when vmNativeIsWindow role && not relay.Bulk -> false
        | Some _ -> forward frame
        | None -> false

// None if Launch refused the bootstrap, which then also revoked the root.
let private vmNativeBootstrap (root: Launch.Root) : VmNativeRelay option =
    let relay : VmNativeRelay = { Initial = []; Collected = false; Bulk = false; Forward = None }
    let send (frame: Wire.Frame) =
        if relay.Collected then vmNativeForward relay frame else vmNativeCollect relay frame
    if Launch.bootstrap root send then Some relay
    else
        vmNativeFail "refused: bootstrap" |> ignore
        None

// "" if this image can run here on that CPU.
let private vmNativeRefusal (boot: HvBootInput) (cpu: int) : string =
    let mib = boot.RamMiB
    if boot.Mode <> HV_MODE_NATIVE || boot.CpuCount <> 1 then "refused: expected mode 3 with one vCPU"
    // Low RAM only: the link aperture starts at 3 GiB.
    elif mib < 512 || mib > 3072 || mib % 2 <> 0 then "refused: RAM must be an even size, 512..3072 MiB"
    elif cpu < 0 || cpu >= rtOnlineCpus then "refused: host CPU is not online"
    elif hvHwVendor () = HV_NONE then "refused: no hardware virtualization"
    else ""

// Charge everything the instance can hold to the root before allocating it.
let private vmNativeReserve (root: Launch.Root) (boot: HvBootInput) window owned : (unit -> unit) option =
    let pages = vmNativePages boot window owned
    let reserved =
        if vmNativeOverheadPages window owned > 16384 then None else Launch.reservePages root pages
    if reserved.IsNone then
        putS "[RBT-NATIVE] refused: page budget "
        putd (Launch.budget root).Pages
        putS ", needed "
        putd pages
        nl ()
    reserved

// The vCPU is parked, so nothing consumes these before START.
let private vmNativeDeliver (link: HvLink.Link) (grants: VmNativeGrant list) : bool =
    let mutable ok = true
    for grant in grants do
        if ok then
            let message = Environment.Bootstrap.Grant (grant.Contract, grant.Endpoints)
            ok <- HvLink.trySend link vmNativeBootSlot (Environment.BootstrapCodec.encode message)
    ok && HvLink.trySend link vmNativeBootSlot (Environment.BootstrapCodec.encode Environment.Bootstrap.Ready)

// The guest closes the link just before its completion marker and HLT, so a
// closed link is not yet a failure. The power-off must follow within this time.
let private vmNativeDrainLimit = 1000L<ms>

type private VmNativeEnding =
    { mutable LinkClosed: bool
      mutable DrainUntil: Deadline
      mutable StopReason: string } // "" unless the VMM stopped the guest

// One turn of the run loop: "" to go on, or why to stop the guest. step also
// runs after the link has closed, because the last replies may still be unread.
// The turn that sees the power-off runs this first, so step gets them then too.
let private vmNativeTurn (vm: KPtr) (ending: VmNativeEnding) (alive: unit -> bool)
                         (step: HvLink.Link -> bool) (link: HvLink.Link) : string =
    if not (alive ()) then "cancelled"
    else
        if not (HvLink.pump link) && not ending.LinkClosed then
            ending.LinkClosed <- true
            ending.DrainUntil <- deadlineInMs vmNativeDrainLimit
        if not (step link) then "stopped by the VMM's step"
        // A power-off that is already here wins over a late wakeup.
        elif ending.LinkClosed && deadlinePassed ending.DrainUntil && kRd64 vm (VM_POWEROFF * 1<bytes>) = 0L then
            "link closed without a power-off"
        else ""

// connect receives the link while the guest runs, then None before teardown.
// True only if the guest reported completion and nobody stopped it.
let private vmNativeGuest (vm: KPtr) (boot: HvBootInput) cpu (grants: VmNativeGrant list)
                          (connect: HvLink.Link option -> unit) (alive: unit -> bool)
                          (step: HvLink.Link -> bool) (link: HvLink.Link) =
    // Before the load, so that the loader may extend the identity map.
    vmBuildBootTables vm
    // A vCPU on the VMM's own CPU gets short slices to keep the link moving.
    let shared = cpu = cpuIndex ()
    if not (alive ()) then vmNativeFail "cancelled before load"
    elif not (HvNative.load boot (vmHost vm) (vmHz vm)) then vmNativeFail "image load failed"
    elif vmSpawnVcpu vm 0 cpu shared = 0 then vmNativeFail "vCPU spawn failed"
    elif not (vmWaitVcpus vm 1L) then vmNativeFail "vCPU failed to start"
    elif not (alive ()) then vmNativeFail "cancelled before start"
    elif not (vmNativeDeliver link grants) then vmNativeFail "bootstrap failed"
    else
        connect (Some link)
        kWr64 vm (VM_BOOTS * 1<bytes>) 1L
        let ending : VmNativeEnding = { LinkClosed = false; DrainUntil = deadlineNever; StopReason = "" }
        // The power-off arrives on a ring that wakes the loop, so the drain adds
        // no wait after it.
        vmRunCore vm boot None Never (fun owner ->
            let why = vmNativeTurn owner ending alive step link
            if why = "" then deadlineInMs 1L<ms>
            else
                ending.StopReason <- why
                kWr64 owner (VM_STATE * 1<bytes>) vmNativeStopped
                deadlineNever)
        connect None
        vmReport vm
        let state = kRd64 vm (VM_STATE * 1<bytes>)
        if ending.StopReason <> "" then vmNativeFail ending.StopReason
        elif vmNativeCompleted vm then alive () || vmNativeFail "cancelled"
        // A panic also halts the vCPU, but without the completion marker.
        elif state = 1L then vmNativeFail "halted without the completion marker"
        elif state = vmGuestFaulted then vmNativeFail "guest fault"
        else vmNativeFail "VMM fault"

// Run one guest on the calling proc, from creation to teardown. The first
// result is vmNativeGuest's. The second is false if a worker did not retire:
// then the VM, its RAM and the link stay allocated for good. The third is the
// released link, only after a complete teardown. Its aperture is gone, but local
// receivers may still hold buffers imported from the guest, which this proc
// paid for. Pass it to vmNativeDrained, on this proc, and to nothing else.
let private vmNativeRun (boot: HvBootInput) cpu window (grants: VmNativeGrant list)
                        (connect: HvLink.Link option -> unit) (alive: unit -> bool)
                        (step: HvLink.Link -> bool) : struct (bool * bool * HvLink.Link option) =
    let vendor = hvHwVendor ()
    let vm = vmCreate vendor (int64 boot.RamMiB * 1048576L<bytes>) (getMyPid ())
    if kIsNull vm then struct (vmNativeFail "VM create failed", true, None)
    else
        kWr64 vm (VM_NVCPU * 1<bytes>) 1L
        let nptRoot = kvaOfPaddr (paddrOf (kRd64 vm (VM_NPTROOT * 1<bytes>)))
        let link =
            if window then HvLink.createBulk vendor nptRoot (vmNativeLinkPages true) vmNativeLanes
            else HvLink.create vendor nptRoot (vmNativeLinkPages false) vmNativeLanes
        let clean =
            match link with
            | Some live -> vmNativeGuest vm boot cpu grants connect alive step live
            | None -> vmNativeFail "link create failed"
        let retired =
            vmTeardownWith vm (fun () ->
                match link with
                | Some live -> HvLink.release live
                | None -> ())
        if retired then
            // Return the worker's stack and heap now, not at a later spawn.
            procReapDead ()
            putS "[RBT-NATIVE] retired\n"
        else putS "[RBT-NATIVE] quarantined: vCPU worker did not retire\n"
        // Never ask a quarantined link whether it drained: it was not released.
        struct (clean, retired, (if retired then link else None))

// Only for the third result of vmNativeRun. Does not block.
let private vmNativeDrained (released: HvLink.Link option) : bool =
    match released with
    | Some link -> HvLink.drained link
    | None -> true

// Sleep between polls, 1 ms at first and then up to 10 ms, because a receiver
// that drops a buffer wakes nobody. False once limit has passed.
let private vmNativeAwait (finished: unit -> bool) (limit: Deadline) : bool =
    let mutable ok = finished ()
    let mutable pause = 1L<ms>
    while not ok && not (deadlinePassed limit) do
        syncUntil Never (deadlineEarliest limit (deadlineInMs pause)) |> ignore
        pause <- min 10L<ms> (pause * 2L)
        ok <- finished ()
    ok

// How long the synchronous runner waits for receivers of imported buffers. One
// on the calling proc cannot let go before vmRunNative returns.
let private vmNativeSyncDrainLimit = 250L<ms>

// TornDown: no page of the VM or its link is in use, and Released may be polled.
type private VmNativeSlot =
    { mutable StopAsked: bool
      mutable TornDown: bool
      mutable Released: HvLink.Link option
      mutable Ended: bool }

/// Synchronous diagnostic: run one native guest on the calling proc, which
/// becomes the VM's owner, and return after teardown. Call it once, inside the
/// Start of a Launch.launch on this root. step returning false, or revoking the
/// root, stops the guest; so does a closed link that no power-off follows within
/// a second. step still runs after the link has closed, to read the last
/// replies. There is no reboot and no fallback.
///
/// It reserves pages and one thread of the root. Both come back after teardown,
/// once every receiver has let go of the buffers imported from the guest, or
/// never if the vCPU did not retire. The root stays open; later grants and
/// withdrawals on it are refused. True means that the guest reported completion,
/// was not stopped, and has retired completely, with the budget refunded.
///
/// The wait for receivers is short. If it runs out, the result is false and the
/// budget stays charged. Polling the root or its parent on this same proc, for
/// example with Launch.available, refunds it once the last receiver is done.
let vmRunNative (boot: HvBootInput) (cpu: int) (root: Launch.Root) (step: HvLink.Link -> bool) : bool =
    let refusal = vmNativeRefusal boot cpu
    if refusal <> "" then vmNativeFail refusal
    else
        match vmNativeBootstrap root with
        | None -> false
        | Some relay ->
            match vmNativeReserve root boot relay.Bulk false with
            | None -> false
            | Some release ->
                let slot : VmNativeSlot =
                    { StopAsked = false; TornDown = false; Released = None; Ended = false }
                // Launch keeps polling this after vmRunNative has returned.
                let retire () =
                    if not slot.Ended && slot.TornDown && vmNativeDrained slot.Released then
                        slot.Ended <- true
                        slot.Released <- None
                        release ()
                    slot.Ended
                let instance : Launch.Instance =
                    { Cancel = (fun () -> slot.StopAsked <- true)
                      Retired = retire }
                match Launch.schedule root (fun () -> Some instance) with
                | None ->
                    slot.Ended <- true
                    release ()
                    vmNativeFail "refused: no thread budget"
                | Some (scheduled: Launch.Instance) ->
                    let connect (target: HvLink.Link option) =
                        relay.Forward <-
                            match target with
                            | Some link -> Some (fun frame -> HvLink.trySend link vmNativeBootSlot frame)
                            | None -> None
                    let alive () = not slot.StopAsked && Launch.active root
                    let struct (clean, retired, released) =
                        vmNativeRun boot cpu relay.Bulk relay.Initial connect alive step
                    if not retired then false // quarantined: TornDown stays false for good
                    else
                        slot.Released <- released
                        slot.TornDown <- true
                        let refunded = vmNativeAwait scheduled.Retired (deadlineInMs vmNativeSyncDrainLimit)
                        if not refunded then
                            vmNativeFail "retirement deferred: imported buffers still in use" |> ignore
                        clean && refunded

// ---- production launcher ------------------------------------------------------
// The launching proc keeps the root and every closure on it. The VMM proc gets
// the record below: plain data, a budget, and endpoints moved to its identity.

type private VmNativeWork =
    { Input: HvBootInput
      HostCpu: int
      Allowance: Launch.Budget
      BulkLink: bool
      Granted: VmNativeGrant list
      Orders: RecvEndpoint    // later Bootstrap frames; gone once cancelled
      Outcome: SendEndpoint } // vmNativeReleased, or nothing

// Sent only once no page of the VM is in use, nor any buffer imported from its
// guest. A VMM proc that ends without it has leaked or quarantined its VM.
let private vmNativeReleased = 1

type private VmNativeFeed = { Source: RecvEndpoint; mutable Waiting: Wire.Frame option }

// Forward at most one Bootstrap frame. If the guest's lane is full it waits
// here, the order lane fills behind it, and Launch.grant returns false.
let private vmNativeFeedStep (feed: VmNativeFeed) (link: HvLink.Link) : bool =
    let mutable ok = true
    if feed.Waiting.IsNone then
        let length = endpointTryRecv feed.Source
        if length >= 0 then
            feed.Waiting <- WireIpc.receive feed.Source length
            // A lost grant or withdrawal would leave the guest out of step.
            ok <- feed.Waiting.IsSome
        elif length = ENDPOINT_CLOSED then ok <- false
    match feed.Waiting with
    | Some frame when HvLink.trySend link vmNativeBootSlot frame -> feed.Waiting <- None
    | _ -> ()
    // The guest may acknowledge Ready. It cannot grant anything to this host,
    // so a channel it offers is closed.
    match HvLink.tryRecv link vmNativeBootSlot with
    | Some frame -> WireIpc.discard frame
    | None -> ()
    ok

// The last two results of vmNativeRun.
let private vmNativeWorkRun (work: VmNativeWork) : struct (bool * HvLink.Link option) =
    if vmNativePages work.Input work.BulkLink true > work.Allowance.Pages || work.Allowance.Threads < 1 then
        vmNativeFail "refused: VMM budget" |> ignore
        struct (true, None)
    else
        let feed : VmNativeFeed = { Source = work.Orders; Waiting = None }
        // Cancel, or the launching proc's own end, destroys the order lane.
        let alive () = endpointRecvChannel work.Orders <> 0L
        let struct (clean, retired, released) =
            vmNativeRun work.Input work.HostCpu work.BulkLink work.Granted ignore alive (vmNativeFeedStep feed)
        match feed.Waiting with
        | Some frame -> WireIpc.discard frame
        | None -> ()
        putS (if clean && retired then "[RBT-NATIVE] guest completed\n" else "[RBT-NATIVE] guest did not complete\n")
        struct (retired, released)

// Without a time limit: this proc paid for the imported buffers, so it stays,
// and its pages and thread stay charged, for as long as a receiver holds one.
let private vmNativeOwner (work: VmNativeWork) =
    let struct (retired, released) =
        if not (hvTakeBootMedia work.Input.Media) then
            vmNativeFail "boot media unavailable" |> ignore
            struct (true, None)
        else
            let struct (retired, released) = vmNativeWorkRun work
            hvReleaseBootMedia work.Input.Media
            struct (retired, released)
    if retired then
        // The guest is gone. An open lane would still accept grants that nobody
        // reads while this proc waits.
        endpointCloseRecv work.Orders |> ignore
        if not (vmNativeDrained released) then
            putS "[RBT-NATIVE] draining: imported buffers still in use\n"
            vmNativeAwait (fun () -> vmNativeDrained released) deadlineNever |> ignore
        endpointTrySend work.Outcome vmNativeReleased |> ignore

// Move idle client pairs to the reserved VMM proc. After None the failed spawn
// destroys the ones already moved, and Launch withdraws them all.
let private vmNativeMoveGrants (child: ProcIdentity) (grants: VmNativeGrant list) : VmNativeGrant list option =
    let mutable moved : VmNativeGrant list = []
    let mutable ok = true
    for grant in grants do
        if ok then
            let struct (tx, rx) = WireIpc.endpoints grant.Endpoints
            let input = endpointMoveRecv rx child false
            let output = endpointMoveSend tx child false
            if input = 0L<recvendpoint> || output = 0L<sendendpoint> then ok <- false
            else
                let next : VmNativeGrant = { Contract = grant.Contract; Endpoints = WireIpc.pair<unit> output input }
                moved <- moved @ [ next ]
    if ok then Some moved else None

type private VmNativeOwned =
    { Vmm: ProcIdentity
      OrderCtl: EndpointCtl
      OutcomeCtl: EndpointCtl
      Result: RecvEndpoint
      Refund: unit -> unit
      mutable Settled: bool
      mutable Lost: bool }

// The exact VMM proc must be gone and must have reported a complete teardown.
// Otherwise the pages and the thread stay charged to the root for good.
let private vmNativeRetired (relay: VmNativeRelay) (owned: VmNativeOwned) : bool =
    if not owned.Settled && not owned.Lost && rtProcRetired owned.Vmm then
        relay.Forward <- None
        // A word sent before the proc ended is still readable.
        let released = endpointTryRecv owned.Result = vmNativeReleased
        endpointRevoke owned.OrderCtl |> ignore
        endpointRevoke owned.OutcomeCtl |> ignore
        // Free the VMM proc's own stack and heap before refunding them.
        procReapDead ()
        if released then
            owned.Settled <- true
            owned.Refund ()
        else
            owned.Lost <- true
            putS "[RBT-NATIVE] quarantined: VMM ended without a complete teardown\n"
    owned.Settled

// None means that nothing was left running or allocated.
let private vmNativeSpawn (boot: HvBootInput) cpu (relay: VmNativeRelay) (refund: unit -> unit) : Launch.Instance option =
    let struct (orderCtl, orderTx, orderRx) = endpointCreate 64
    let struct (outcomeCtl, outcomeTx, outcomeRx) = endpointCreate 4
    let created = orderCtl <> 0L<endpointctl> && outcomeCtl <> 0L<endpointctl>
    let lent = [| 0L<procidentity> |]
    let wire (child: ProcIdentity) : VmNativeWork option =
        let orders = endpointMoveRecv orderRx child false
        let outcome = endpointMoveSend outcomeTx child false
        if orders = 0L<recvendpoint> || outcome = 0L<sendendpoint> then None
        else
            match vmNativeMoveGrants child relay.Initial with
            | Some grants when hvShareBootMedia boot.Media child ->
                lent.[0] <- child
                let allowance : Launch.Budget =
                    { Pages = vmNativePages boot relay.Bulk true; Threads = 1; Children = 0 }
                Some { Input = boot; HostCpu = cpu; Allowance = allowance; BulkLink = relay.Bulk
                       Granted = grants; Orders = orders; Outcome = outcome }
            | _ -> None
    let vmm =
        if not created then 0L<procidentity>
        else spawnWithEndpointWiring "hv-native" 0 (vmNativeOwnerHeap ()) 0L<bytes> wire vmNativeOwner
    if vmm = 0L<procidentity> then
        if lent.[0] <> 0L<procidentity> then hvReclaimBootMedia boot.Media lent.[0]
        if orderCtl <> 0L<endpointctl> then endpointRevoke orderCtl |> ignore
        if outcomeCtl <> 0L<endpointctl> then endpointRevoke outcomeCtl |> ignore
        vmNativeFail "VMM spawn failed" |> ignore
        None
    else
        // Never waits. A channel needs an empty lane, and a server other than
        // this proc (endpointIntroduce); otherwise the caller keeps the port.
        relay.Forward <-
            Some (fun frame -> WireIpc.trySend orderTx (endpointReceiverForSend orderTx) frame)
        let owned : VmNativeOwned =
            { Vmm = vmm; OrderCtl = orderCtl; OutcomeCtl = outcomeCtl; Result = outcomeRx
              Refund = refund; Settled = false; Lost = false }
        let instance : Launch.Instance =
            { Cancel = (fun () ->
                relay.Forward <- None
                endpointRevoke orderCtl |> ignore)
              Retired = (fun () -> vmNativeRetired relay owned) }
        Some instance

let private vmNativeStart (cpu: int) (boot: HvBootInput) (root: Launch.Root) : Launch.Instance option =
    let refusal =
        // Peers are pinned by spawn serial, which the kernel's own context lacks.
        if currentProcIdentity () = 0L<procidentity> then "refused: launcher is not a proc"
        else vmNativeRefusal boot cpu
    if refusal <> "" then
        vmNativeFail refusal |> ignore
        None
    else
        match vmNativeBootstrap root with
        | None -> None
        | Some relay ->
            match vmNativeReserve root boot relay.Bulk true with
            | None -> None
            | Some release ->
                let running = [| false |]
                let scheduled =
                    Launch.schedule root (fun () ->
                        let instance = vmNativeSpawn boot cpu relay release
                        running.[0] <- instance.IsSome
                        instance)
                // None after a spawn means that the root was revoked meanwhile.
                // Launch then still tracks the VM, whose retirement refunds it.
                if not running.[0] then release ()
                scheduled

/// Launch native guests on host CPU cpu, each owned by its own VMM proc on CPU
/// 0. Start does not wait for the guest, so an image that fails to load shows as
/// an instance that retires by itself.
///
/// The input must hold an authenticated image: HvBootInput does not prove it,
/// so that is up to whoever made it. The caller keeps its reference to the
/// media and may release it once launch returns. The guest gets RAM and the
/// program's grants, and no other device.
///
/// The VMM proc becomes the client of every granted port, so a provider must
/// not have pinned the launching proc as its peer. The launching proc owns the
/// VM's lifetime: if it ends, the guest is stopped.
///
/// Cancel only asks for the stop. Retired is true once the VMM proc is gone and
/// has confirmed the teardown, which includes waiting until every receiver has
/// let go of the buffers imported from the guest. Until then, and for good after
/// a failed teardown, the pages and the thread stay charged to the root.
let nativeLauncher (cpu: int) : Launch.Launcher<HvBootInput> =
    { Isolation = 2; Start = fun boot root -> vmNativeStart cpu boot root }

// Lifecycle requests are serviced by this VM's owner. The manager never
// receives a VM pointer or touches the exit or I/O rings.
type VmControl =
    { Id: int; Port: VmServer; mutable State: int; mutable Starting: bool
      MaxBoots: int; mutable Abandoned: bool; mutable Retired: bool
      mutable Await: int<vmop>; mutable Target: int }

let private vmServiceControl (control: VmControl) lifeInput (vm: KPtr) =
    let answer value =
        if not (vmReply control.Port value) then control.Abandoned <- true
    if control.Starting then
        control.State <- vmRunning
        control.Starting <- false
        answer vmRunning
    let sample op = kRd32 vm (if op = vmAwaitBeat then vmBeatOffset else vmProbeOffset)
    if control.Await <> 0<vmop> then
        if control.State = vmCrashed then
            answer (if control.Await = vmAwaitChange then vmCrashed else vmBadState)
            control.Await <- 0<vmop>
        elif control.Await = vmAwaitBeat || control.Await = vmAwaitNetwork then
            let value = sample control.Await
            if value >= control.Target then
                control.Await <- 0<vmop>
                answer value
    let cmd = endpointTryRecv control.Port.Commands
    if cmd = ENDPOINT_CLOSED then control.Abandoned <- true
    elif cmd >= 0 then
        let op = (cmd &&& 255) * 1<vmop>
        if op = vmQuery then answer control.State
        elif (op = vmAwaitBeat || op = vmAwaitNetwork) && control.State = vmRunning then
            control.Target <- sample op + (cmd >>> 8)
            control.Await <- op
        elif op = vmAwaitChange then
            if control.State = vmRunning then control.Await <- op else answer control.State
        elif op = vmAwaitStopped && control.State = vmStopping then control.Await <- op
        elif op = vmProgress then answer (kRd32 vm vmBeatOffset)
        elif op = vmNetworkReady then answer (kRd32 vm vmProbeOffset)
        elif op = vmPause && control.State = vmRunning then
            if vmFreeze vm then
                control.State <- vmSuspended
                answer vmSuspended
            else answer vmFailed
        elif op = vmResume && control.State = vmSuspended then
            if vmThaw vm then
                control.State <- vmRunning
                answer vmRunning
            else answer vmFailed
        elif op = vmLifecycleInput && lifeInput && control.State = vmRunning &&
             kRd64 vm (VM_BOOTS * 1<bytes>) = 1L then
            // The serial console masks IER during printk. That gates IRQ
            // delivery, not receipt; vUartRx still rejects a full register.
            answer (if vUartRx vm 10 = 1 then vmRunning else vmBadState)
        elif op = vmReset && (control.State = vmRunning || control.State = vmSuspended || control.State = vmCrashed) &&
             kRd64 vm (VM_BOOTS * 1<bytes>) < int64 control.MaxBoots then
            // The acknowledgement belongs to the next successful START.
            control.Starting <- true
            kWr64 vm (VM_STATE * 1<bytes>) 2L
        elif op = vmDestroy then
            kWr64 vm (VM_STATE * 1<bytes>) 1L
        elif op = vmShutdown && control.State = vmRunning && hvAcpiPowerButton vm then
            control.State <- vmStopping
            answer vmStopping
        else answer vmBadState
    if control.Abandoned then kWr64 vm (VM_STATE * 1<bytes>) 1L
    deadlineNever

// mode: 1 = test guest, 2 = Linux. virgl is the GPU grant of an accelerated
// launch, which hvVmmProcEx has already admitted.
let private vmRunGuest (boot: HvBootInput) (placement: int array) (disk: HvDiskPort option) (record: int)
                (network: NdPort) (graphics: GpuPort) (display: HvFbDisplay option) (edu: EduGrant option)
                (sound: HvSoundPort option) (control: VmControl option) (agent: (HvAgentGrant * VmServer option) option)
                (vsock: HvVsockSpec option) (fs: HvFsSpec option) (virgl: HvGpu.WorkerPort option) : bool =
    let mode = boot.Mode
    let ncpu = boot.CpuCount
    let maxBoots = boot.MaxBoots
    let gpuMode = boot.GpuMode
    let fbMode = boot.FbMode
    let vendor = hvHwVendor ()
    let desktop = gpuMode > 0
    let width = gpuMode &&& 0xFFFF
    let height = gpuMode >>> 16
    let standalone = match control with None -> true | Some _ -> false
    // When running alongside the desktop compositor, wait until the GPU process
    // finishes binding its display and initial framebuffer/wallpaper allocations
    // so `free0` measures VM memory alone cleanly.
    if standalone && (desktop || boot.VenusGpu) && gpuPortAvailable graphics then
        let waitDue = deadlineInMs 5000L<ms>
        while (gpuReady = 0 || gpuYieldOff <> 0) && not (deadlinePassed waitDue) do
            yield_ ()
        let settleDue = deadlineInMs 400L<ms>
        while not (deadlinePassed settleDue) do
            yield_ ()
    // Packet grants and the disk staging buffer also leave reusable runs
    // in the allocator. Compare like-for-like free pages at both boundaries.
    let drainBuffers = desktop || boot.VenusGpu || Option.isSome sound || ndPortValid network || Option.isSome disk
    if standalone && drainBuffers then bufPoolDrain ()
    let free0 = (pageFreeCount ())
    let guard0 = pageGuardTablePages
    let cpu0 = hvResidentCpuPages ()
    let high0 = pageGuestHighFree ()
    putS "[HV] VMM proc pid="
    putd (getMyPid ())
    putS (if vendor = HV_SVM then " AMD SVM" elif vendor = HV_VMX then " Intel VMX" elif vendor = HV_ARM64_EL2 then " ARM64 EL2" else " none")
    putS " vcpus="
    putd ncpu
    nl ()
    if vendor = HV_ARM64_EL2 then
        let media = boot.Media
        let kSize = int (hvBootFileSize media HvBootFile.Kernel)
        let iSize = int (hvBootFileSize media HvBootFile.Initrd)
        let cSize = int (hvBootFileSize media HvBootFile.Cmdline)
        ArchHv.runArm64Vm
            mode boot.RamMiB ncpu kSize iSize cSize
            (fun off dst n -> hvBootCopy media HvBootFile.Kernel (off * 1<bytes>) dst (n * 1<bytes>))
            (fun off dst n -> hvBootCopy media HvBootFile.Initrd (off * 1<bytes>) dst (n * 1<bytes>))
            (fun off dst n -> hvBootCopy media HvBootFile.Cmdline (off * 1<bytes>) dst (n * 1<bytes>))
    elif vendor <> HV_NONE then
        let mib = boot.RamMiB
        let ram = int64 mib * 1048576L<bytes>
        let id = match control with Some c -> c.Id | None -> 0
        let vm = vmCreate vendor ram id
        if kIsNull vm then
            putS "[HV] VM create failed\n"
            false
        else
            match control with
            | Some c -> c.Retired <- false
            | None -> ()
            putS "[HV] RAM high host chunks="
            putd (high0 - pageGuestHighFree ())
            nl ()
            kWr64 vm (VM_NVCPU * 1<bytes>) (int64 ncpu)
            if boot.PciProfile then vmSetPciProfile vm
            if boot.XhciTest then kWr64 vm (VM_FLAGS * 1<bytes>) (kRd64 vm (VM_FLAGS * 1<bytes>) ||| VM_XHCI_TEST_ARM)
            if not standalone then kWr32 vm vmBeatEnabled 1
            if desktop then kWr64 vm (VM_RECORD * 1<bytes>) (int64 record)
            let mutable i = 0
            let fbOk = hvFbMap vm fbMode
            if not fbOk then putS "[HV-FB] guest aperture mapping failed\n"
            let mutable spawnOk = fbOk && (not standalone || ((not boot.RingProbe || vmRingProbe ()) && vmCheckRamCross vm)) &&
                                  (not boot.Viommu || vmInitViommu vm desktop (ndPortValid network))
            // A running sibling must not charge a full slice per emulated
            // register access while the other guest boots or recovers.
            let shared = hvConcurrentVcpus boot > rtOnlineCpus
            while i < ncpu && spawnOk do
                let cpu = placement.[i]
                let pid = vmSpawnVcpu vm i cpu shared
                putS "[HV] vcpu "
                putd i
                putS " pid="
                putd pid
                putS " host-cpu="
                putd cpu
                nl ()
                if pid = 0 then spawnOk <- false
                else i <- i + 1
            if not spawnOk then kWr64 vm (VM_NVCPU * 1<bytes>) (int64 i)
            let all = (1L <<< ncpu) - 1L
            let ready = spawnOk && vmWaitVcpus vm all
            let testDevices = mode = 1 && hvHasTestPayload boot.Media
            let effectiveVsock =
                match vsock with
                | Some spec when boot.VenusGpu ->
                    let hasPortal =
                        let mutable found = false
                        for p in spec.ListenPorts do
                            if p = HvVsock.VSOCK_PORT_PORTAL then found <- true
                        found
                    let ports =
                        if hasPortal then spec.ListenPorts
                        else Array.append spec.ListenPorts [| HvVsock.VSOCK_PORT_PORTAL |]
                    Some { spec with ListenPorts = ports; GarconPortal = true }
                | Some spec -> Some spec
                | None when boot.VenusGpu ->
                    let label =
                        match boot.LinuxKind with
                        | SystemLinux -> "System Linux"
                        | ComponentLinux -> "Linux Venus"
                        | EphemeralLinux -> "Ephemeral Linux"
                    Some {
                        GuestCid = 3UL
                        ListenPorts = [| HvVsock.VSOCK_PORT_PORTAL |]
                        CompartmentId = boot.ComponentId
                        Marking = { Label = label; AccentRgb = 0x2563EBu; ForceSsd = true }
                        SystemLinuxBridge = kptrNull
                        WaylandBridge = kptrNull
                        Presentation = ""
                        ScopedWindow = gpuNoPort
                        Documents = None
                        PastePort = None
                        VirglImages = None
                        GarconPortal = true
                    }
                | None -> None
            let venusBadge =
                match effectiveVsock with
                | Some s when s.Marking.Label.Length > 0 -> s.Marking.Label
                | _ -> "LINUX-VENUS"
            let pmemCleanup : (unit -> unit) array = [| ignore |]
            if not ready then putS "[HV] vCPU procs failed to start\n"
            elif (mode = 1 && (not testDevices || vmAddDevices vm disk network true None)) ||
                 (mode = 2 &&
                  (match virgl with
                   // The render test has no disk, and then no other device either.
                   | Some grant -> vmAddVirglGpu vm grant && (Option.isNone disk || vmAddDevices vm disk network false None)
                   | None -> vmAddDevices vm disk network (not boot.HomeAppliance) agent) &&
                  (if boot.VenusGpu then vmAddVenusGpu vm graphics boot.AllowVirglCompat venusBadge
                   else not desktop || vmAddDesktop vm graphics width height boot.PciProfile) &&
                  (not boot.Viommu || vmAddViommu vm) &&
                  (match sound with Some port -> vmAddSound vm port | None -> true) &&
                  (not boot.PciProfile || boot.Viommu || Option.isSome sound || vmAddRng vm) &&
                  (not boot.PciProfile || (desktop && not boot.VenusGpu) || boot.Viommu || vmAddBalloon vm) &&
                  (not boot.PciProfile || (desktop && not boot.VenusGpu) || boot.Viommu ||
                   match vmAddPmem vm with
                   | Some releaseFn ->
                       pmemCleanup.[0] <- releaseFn
                       true
                   | None -> false) &&
                  ((boot.PciProfile && not boot.VenusGpu) ||
                   (match effectiveVsock with
                    | Some spec -> (boot.VenusGpu || hvVsockBootAllowed boot (not standalone) spec) && vmAddVsock vm spec
                    | None -> true)) &&
                  ((boot.PciProfile && not boot.VenusGpu) || (match fs with Some spec -> vmAddFs vm spec | None -> true)) &&
                  hvAttachEdu vm edu boot.EduProbe) then
                if boot.PciProfile then
                    vmInitPci vm boot.BridgeXhci
                    hvAcpiInit vm true boot.Viommu
                // a stub page of our own for CPUID (the vCPUs have theirs)
                let s = kAdd vm 0xF000<bytes>
                hvStubInstall s
                hvCpuidRaw s 1 0
                vmBuildMpTable vm (int (hvCpuidA s)) (int (hvCpuidD s))
                let mutable again = 1
                while again = 1 do
                    again <- 0
                    kWr64 vm (VM_BOOTS * 1<bytes>) (kRd64 vm (VM_BOOTS * 1<bytes>) + 1L)
                    if vmLoad vm boot = 1 then
                        putS "[HV] guest start, RAM "
                        putd mib
                        putS " MiB scatter"
                        putS " boot "
                        putd (int (kRd64 vm (VM_BOOTS * 1<bytes>)))
                        putS " free pages="
                        putd (pageFreeCount ())
                        nl ()
                        if mode = 2 then hvGrantEdu vm edu
                        match control with
                        | Some c ->
                            if endpointRecvChannel c.Port.Commands = 0L || endpointSendChannel c.Port.Responses = 0L then
                                c.Abandoned <- true
                                kWr64 vm (VM_STATE * 1<bytes>) 1L
                            else
                                let lifeInput = boot.ManagedLifecycle && id = 0
                                let commands = EndpointReadable c.Port.Commands
                                let service = vmServiceControl c lifeInput
                                let bridge = match vsock with Some spec -> spec.WaylandBridge | None -> kptrNull
                                let stop = hvWaylandBridgeStopRing bridge
                                if stop = 0 then vmRunCore vm boot display commands service
                                else
                                    vmRunCore vm boot display (Choose(commands, RingReadable stop)) (fun owner ->
                                        let due = service owner
                                        if hvWaylandBridgeTakeStop bridge then
                                            // The same park and teardown as vmDestroy. It overrides
                                            // a reset accepted just now, but never hides a fault.
                                            let state = kRd64 owner (VM_STATE * 1<bytes>)
                                            if state = 0L || state = 2L then
                                                c.Starting <- false
                                                kWr64 owner (VM_STATE * 1<bytes>) 1L
                                        due)
                        | None ->
                            if boot.PauseTest then vmRunPauseTest vm boot display
                            else vmRun vm boot display
                        if mode = 2 then hvRevokeEdu vm edu
                        vmReport vm
                        match control with
                        | Some c when boot.Managed <> 0 && kRd64 vm (VM_STATE * 1<bytes>) = vmGuestFaulted && not c.Starting ->
                            // Core only leaves this fault intact after all
                            // vCPUs park. Backends may finish issued work, but
                            // only a successful platform reset permits START.
                            c.State <- vmCrashed
                            let waitUp = vmMakeWaitUp vm (EndpointReadable c.Port.Commands)
                            while kRd64 vm (VM_STATE * 1<bytes>) = vmGuestFaulted do
                                let served = vmDrainUp vm
                                if kRd64 vm (VM_STATE * 1<bytes>) = vmGuestFaulted then
                                    vmServiceControl c false vm |> ignore
                                    if served = 0 && kRd64 vm (VM_STATE * 1<bytes>) = vmGuestFaulted then
                                        waitUp 0 Never deadlineNever
                        | _ -> ()
                        // reboot: reset the platform and boot again (bounded)
                        if kRd64 vm (VM_STATE * 1<bytes>) = 2L && mode = 2 && kRd64 vm (VM_BOOTS * 1<bytes>) < int64 maxBoots then
                            if vmResetPlatform vm then
                                hvFbReset vm
                                putS "[HV] guest reboot\n"
                                again <- 1
            let stopped = kRd64 vm (VM_STATE * 1<bytes>) = 1L
            let gone = vmTeardownWith vm (fun () -> pmemCleanup.[0] ())
            // The scheduler has already retired each worker on success.
            if standalone then
                procReapDead ()
                if drainBuffers then bufPoolDrain ()
            let highAfter = pageGuestHighFree ()
            // Guard splits remain installed after their stacks are reclaimed.
            let guardPages = pageGuardTablePages - guard0
            let freeAfter = (pageFreeCount ())
            putS "[HV] teardown: high chunks before="
            putd high0
            putS " after="
            putd highAfter
            nl ()
            putS "[HV] teardown: free pages before="
            putd free0
            putS " after="
            putd freeAfter
            putS " guard-tables="
            putd guardPages
            let resident = hvResidentCpuPages () - cpu0
            putS " host-cpu-pages="
            putd resident
            match control with
            | Some c ->
                // Global free counts include the sibling's live allocations.
                // The graph owner checks them after *both* VMMs retire.
                putS (if gone then " RETIRED\n" else " LEAK\n")
                c.Retired <- gone
                ready && stopped && gone && not c.Starting && not c.Abandoned
            | None ->
                let reclaimed = gone && freeAfter + guardPages + resident >= free0 && highAfter = high0
                putS (if reclaimed then " OK\n" else " LEAK\n")
                ready && reclaimed
    else false

// The grants that may accompany an accelerated boot. hvVirglAdmits checks the boot
// itself. Without a disk it is a render test, which shows nothing. With one it is an
// appliance, whose one window arrives as a graphics-only port.
let private vmVirglGrantsAllowed (boot: HvBootInput) (disk: HvDiskPort option) (network: NdPort) (graphics: GpuPort)
                (display: HvFbDisplay option) (edu: EduGrant option) (sound: HvSoundPort option)
                (control: VmControl option) (agent: (HvAgentGrant * VmServer option) option)
                (vsock: HvVsockSpec option) (fs: HvFsSpec option) : bool =
    Option.isSome control && (not (ndPortValid network) || fwcfgFind "opt/fsc/hv/egress-any" <> 0) && not (gpuPortAvailable graphics) &&
    Option.isNone display && Option.isNone edu && Option.isNone sound && Option.isNone agent && Option.isNone fs &&
    (match vsock with
     | None -> Option.isNone disk && boot.PresentationId.Length = 0
     | Some spec ->
        let struct (_, paste) = gpuSplitPaste spec.ScopedWindow
        Option.isSome disk && gpuPortAvailable spec.ScopedWindow && Option.isNone paste && spec.VirglImages.IsNone)

let private vmVirglRefused () : bool =
    putS "[HV] accelerated launch refused\n"
    false

/// Non-special VmSpec builder: constructs an explicit MemBudgetCap + PciDeviceFactory
/// description from HvBootInput without ambient host lookups.
let hvBuildVmSpec (boot: HvBootInput) (vmId: int) (budget: MemRegionCap.MemBudgetCap) (devices: HvCaps.PciDeviceFactory list) : HvCaps.VmSpec =
    { VmId = vmId
      VcpuCount = boot.CpuCount
      Budget = budget
      UseVirtioPci = boot.PciProfile
      Devices = devices }

/// Run one guest until it stops, and tear it down. An accelerated boot consumes its
/// worker port and its window, whether or not the guest starts.
let hvVmmProcEx (boot: HvBootInput) (placement: int array) (disk: HvDiskPort option) (record: int)
                (network: NdPort) (graphics: GpuPort) (display: HvFbDisplay option) (edu: EduGrant option)
                (sound: HvSoundPort option) (control: VmControl option) (agent: (HvAgentGrant * VmServer option) option)
                (vsock: HvVsockSpec option) (fs: HvFsSpec option) =
    let run (bridge: HvVsockSpec option) (virgl: HvGpu.WorkerPort option) : bool =
        vmRunGuest boot placement disk record network graphics display edu sound control agent bridge fs virgl
    if not boot.Virgl && Option.isNone boot.VirglWorker then run vsock None
    else
        let allowed =
            hvVirglAdmits boot &&
            vmVirglGrantsAllowed boot disk network graphics display edu sound control agent vsock fs
        let ok =
            match boot.VirglWorker, vsock with
            | Some worker, None when allowed ->
                let grant: HvGpu.WorkerPort =
                    { Worker = worker; Exports = 0L<recvendpoint>; Images = 0L<sendendpoint> }
                run None (Some grant)
            | Some worker, Some spec when allowed ->
                // One private pair per VM, held by nothing but its GPU and vsock workers.
                let struct (exportCtl, exportTx, exportRx) = endpointCreate 16
                let struct (imageCtl, imageTx, imageRx) = endpointCreate 16
                let linked = { spec with VirglImages = Some (exportTx, imageRx) }
                let result =
                    if int64 exportCtl = 0L || int64 imageCtl = 0L ||
                       not (hvVsockGrantsAllowed linked && hvVsockBootAllowed boot true linked) then vmVirglRefused ()
                    else
                        let grant: HvGpu.WorkerPort = { Worker = worker; Exports = exportRx; Images = imageTx }
                        run (Some linked) (Some grant)
                // Teardown is over. This also ends a pair that only one worker received.
                if int64 exportCtl <> 0L then endpointRevoke exportCtl |> ignore
                if int64 imageCtl <> 0L then endpointRevoke imageCtl |> ignore
                result
            | _ -> vmVirglRefused ()
        // Neither does anything to a port that has moved to a device worker.
        hvCloseVirgl boot
        match vsock with
        | Some spec -> gpuClosePort spec.ScopedWindow
        | None -> ()
        ok


