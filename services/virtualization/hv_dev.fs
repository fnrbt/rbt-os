[<AutoOpen>]
module HvDev

// ============================================================================
// VMM platform devices (track H): emulated inside the VMM proc that owns the
// VM, like an in-kernel irqchip: x2APIC LAPIC per vCPU, IOAPIC, 8254 PIT,
// 8259 PIC (masks only), 16550 UART (COM1), CMOS RTC, plus the guest page
// walker and the MMIO instruction decoder. Device state lives in the VM block
// (raw pages owned by the VMM proc).
// ============================================================================

// --- VM block layout (VM_PAGES pages) ---
// Pages 0..15: VM header, LAPIC/IOAPIC, 10 VirtIO slots, PCI config (10 slots + host/bridge),
//              VP_VMM_STATE, VIOMMU, ACPI, beat, clock/exit stats, CPUID stub.
// Pages 16..19 (0x10000..0x13FFF): HvMsi per-slot MSI/MSI-X tables (10 slots x 0x380).
let VM_PAGES = 20
let VM_VENDOR = 0x000
let private VM_RAM_AUTH = 0x008<bytes> // negative owner serial (VMM), positive CPU ticket (vCPU)
let VM_RAMSIZE = 0x010      // total RAM bytes, excluding the MMIO hole (VMM only)
let VM_NPTROOT = 0x018      // VMM owner only; never sent to workers
let VM_NVCPU = 0x020
let VM_VCPUS = 0x028       // VMM block: 8 x vCPU down rings
let VM_STATE = 0x070       // 0 run, 1 power off, 2 reboot, 3 crashed
let VM_TSCHZ = 0x078
let VM_BOOTTSC = 0x080
let VM_RING = 0x088        // inbound ring of the VMM proc (backend -> VMM)
let VM_ID = 0x090
let VM_MMIOLOG = 0x098     // count of logged unhandled MMIO accesses
let VM_IOLOG = 0x0A0
let VM_MSRLOG = 0x0A8
let VM_INPUTLEN = 0x0B8    // scripted input length; bytes live in the boot grant
let VM_INPUTPOS = 0x0C0
let VM_INPUTNEXT = 0x0C8   // TSC when the next input byte may be offered
let VM_FLAGS = 0x0D0
let VM_XHCI_TEST_ARM = 32L
let VM_XHCI_TEST_READY = 64L
let VM_PROMPT = 2L         // shell prompt seen (send one scripted input line)
let VM_SYNC_CONSOLE = 4L   // firmware opted in to the console drain protocol
let VM_SYNC_ACK = 8L       // empty reply line due after a drain record
let VM_PICMASK = 0x0D8     // 2 bytes: master, slave IMR
let VM_CMOSIDX = 0x0E0
let VM_KBDCMD = 0x0E8
let VM_LINELEN = 0x0F0
let VM_GUESTHZ = 0x0F8
let VM_UART = 0x100        // 16550 (0x80 bytes)
let VM_PIT = 0x180         // 3 channels x 0x40 = 0xC0, + 0x61 at +0xC0
let VM_IOAPIC = 0x280      // id, sel, pin levels +0x10, pending +0x18, 24 RTEs +0x20
let VM_LAPIC = 0x400       // 8 x 0x200
let VM_VIRTIO = 0x1400     // 10 x 0x200 (hv_vmm.fs)
let VM_LINE = 0x2800       // console line buffer (256)
let VM_RECORD = 0x2900     // opt-in host recorder start ring, consumed once
let VM_IMM = 0x2A00        // decoded MMIO immediate
let VM_BOOTS = 0x2B00      // guest boots so far (reboot count + 1)
let VM_STOPPING = 0x2B18

// Hypervisor rings carry ordinary nonnegative control codes or complemented
// positive msgAlloc handles. Bit 31 distinguishes the two in a 32-bit slot;
// Empty and closed are reserved statuses, not encoded handles.
let hvRingPack (m: int) = ~~~m
let hvRingUnpack (x: int) =
    if x < RING_CLOSED then ~~~x else 0

// A closed peer or prolonged backpressure is terminal, not a successful post.
let hvSendBound r x =
    let sent = ringTryWriteWake r x
    sent = 1 || (sent = 0 && syncUntil (Send (r, x)) (deadlineInMs 5000L<ms>) = x)

// Each vCPU has a down ring (VMM -> vCPU) and an up ring (vCPU -> VMM).
// Device requests go up and the same handle comes back down as the reply.
// Codes: kind in bits 16..19, arguments below; up codes carry the sender's
// vCPU index in bits 12..15 (src) where the VMM needs it.
let HVM_IRQ = 0x10000      // down: | vector | level << 8 (IOAPIC pin or a peer's IPI)
let HVM_INIT = 0x20000     // down: INIT (APs wait for SIPI)
let HVM_SIPI = 0x30000     // down: | vector
let HVM_PARK = 0x40000     // down: leave the guest, reset, report PARKED, wait for START
let HVM_START = 0x50000    // down: | mode (vCPU 0 enters the loaded image, APs wait for SIPI)
let HVM_EXIT = 0x60000     // down: free the vCPU, report GONE, exit the proc
let HVM_EOI = 0x70000      // up: | vector (EOI of a level-triggered vector)
let HVM_POWER = 0x80000    // up: | off << 8 | src (off = waiting for SIPI, or halted with IF=0)
let HVM_IPI = 0x90000      // up: | vector | mode << 8 | target << 12 (to another vCPU)
let HVM_CRASH = 0xA0000    // up: | src; triple fault, unhandled exit or failed entry (parks itself)
let HVM_PARKED = 0xB0000   // up: | src; parked
let HVM_GONE = 0xC0000     // up: | src; freed; the last message on the up ring
let HVM_UART = 0xD0000     // down: | dr; the 16550 receive-data-ready bit changed (vCPUs answer LSR locally)
let HVM_UART_WRITE = 0xE0000 // up: | register << 8 | byte; posted COM1 control write
let HVM_ACPI_POWER = 0xF0000 // up from desktop backend: fixed power-button press
let HVM_UART_TX = 0x40000000 // up: | count << 24 | up to three COM1 data bytes

let LAPIC_SIZE = 0x200
let IOAPIC_PINS = 24
let UART_IRQ = 4
let PIT_HZ = 1193182

let vmVcpu (vm: KPtr) (i: int) : int = int (kRd64 vm (((VM_VCPUS + i * 8)) * 1<bytes>))
let vmLapic (vm: KPtr) (i: int) : KPtr = kAdd vm (((VM_LAPIC + i * LAPIC_SIZE)) * 1<bytes>)
let vmHz (vm: KPtr) : int64 = kRd64 vm ((VM_TSCHZ) * 1<bytes>)

// Each participant owns its local offset. The VMM samples host TSC only at
// the quiescent freeze/thaw boundary and sends the absolute offset on thaw.
let private VM_CLOCK_OFFSET = 0xE400<bytes>
let private VM_CLOCK_FROZEN_AT = 0xE408<bytes>

let vmClockOffset (vm: KPtr) = kRd64 vm VM_CLOCK_OFFSET
let vmClockSetOffset (vm: KPtr) (offset: int64) = kWr64 vm VM_CLOCK_OFFSET offset
let vmClockFrozen (vm: KPtr) = kRd64 vm VM_CLOCK_FROZEN_AT <> 0L

let vmClockNow (vm: KPtr) =
    let frozen = kRd64 vm VM_CLOCK_FROZEN_AT
    let hostNow = if frozen = 0L then int64 (cycles ()) else frozen
    hostNow + vmClockOffset vm

let vmClockFreeze (vm: KPtr) (hostNow: int64) =
    kWr64 vm VM_CLOCK_FROZEN_AT hostNow

let vmClockThaw (vm: KPtr) (hostNow: int64) =
    let offset = vmClockOffset vm - (hostNow - kRd64 vm VM_CLOCK_FROZEN_AT)
    vmClockSetOffset vm offset
    kWr64 vm VM_CLOCK_FROZEN_AT 0L
    offset

// TSC ticks -> ns and back (VM_TSCHZ = TSC frequency)
let hvTscToNs (vm: KPtr) (d: int64) : int64 =
    let hz = vmHz vm
    (d / hz) * 1000000000L + ((d % hz) * 1000000000L) / hz
let hvNsToTsc (vm: KPtr) (ns: int64) : int64 =
    let hz = vmHz vm
    (ns / 1000000000L) * hz + ((ns % 1000000000L) * hz) / 1000000000L

// ============================================================================
// Bitmaps (256 bits = 4 words)
// ============================================================================

let bm256Set (b: KPtr) (v: int) =
    let o = (v >>> 6) * 8
    kWr64 b ((o) * 1<bytes>) (kRd64 b ((o) * 1<bytes>) ||| (1L <<< (v &&& 63)))
let bm256Clr (b: KPtr) (v: int) =
    let o = (v >>> 6) * 8
    kWr64 b ((o) * 1<bytes>) (kRd64 b ((o) * 1<bytes>) &&& ~~~(1L <<< (v &&& 63)))
let bm256Test (b: KPtr) (v: int) : int = int ((kRd64 b ((((v >>> 6) * 8)) * 1<bytes>) >>> (v &&& 63)) &&& 1L)

// Highest set bit index, -1 if none
let bm256High (b: KPtr) : int =
    let mutable r = -1
    let mutable w = 3
    while w >= 0 && r < 0 do
        let x = kRd64 b (((w * 8)) * 1<bytes>)
        if x <> 0L then
            let mutable i = 63
            while i >= 0 && r < 0 do
                if (x >>> i) &&& 1L <> 0L then r <- w * 64 + i
                i <- i - 1
        w <- w - 1
    r

// ============================================================================
// Local APIC (x2APIC register file; xAPIC MMIO maps onto the same regs)
// ============================================================================

let LA_ID = 0x00
let LA_TPR = 0x08
let LA_SVR = 0x10
let LA_LDR = 0x18
let LA_ESR = 0x20
let LA_ICR = 0x28          // 64 bits
let LA_LVT = 0x30          // 7 LVTs: timer, thermal, perf, lint0, lint1, error, cmci
let LA_TMICT = 0x68        // 32-bit unsigned (read as int64)
let LA_TDCR = 0x70
let LA_DEADLINE = 0x78     // host TSC of the next timer expiry (0 = none)
let LA_START = 0x80        // TSC when TMICT was written
let LA_TSCDL = 0x88        // IA32_TSC_DEADLINE
let LA_BASE = 0x90         // IA32_APIC_BASE
let LA_PERIOD = 0x98       // periodic mode: period in TSC ticks
let LA_IRR = 0x100
let LA_ISR = 0x120
let LA_TMR = 0x140

let LVT_TIMER = 0
let LVT_LINT0 = 3
let LVT_LINT1 = 4
let LVT_ERROR = 5

let vLapicLvt (la: KPtr) (i: int) : KPtr = kAdd la (((LA_LVT + i * 8)) * 1<bytes>)
let vLapicLvtGet (la: KPtr) (i: int) : int = int (kRd64 la (((LA_LVT + i * 8)) * 1<bytes>))

// The VMM's APIC timer runs at 1 GHz / divider in TSC ticks: TSC Hz / 1e9
// per bus tick is not integral, so convert through ns.
let vLapicDivider (la: KPtr) : int =
    let d = int (kRd64 la ((LA_TDCR) * 1<bytes>))
    let code = (d &&& 3) ||| ((d >>> 1) &&& 4)
    if code = 7 then 1 else 2 <<< code

let vLapicReset (la: KPtr) (id: int) (bsp: int) =
    kZero la ((LAPIC_SIZE) * 1<bytes>)
    kWr64 la ((LA_ID) * 1<bytes>) (int64 id)
    kWr64 la ((LA_SVR) * 1<bytes>) (int64 0xFF)
    kWr64 la ((LA_LDR) * 1<bytes>) (int64 (((id >>> 4) <<< 16) ||| (1 <<< (id &&& 15))))
    let mutable i = 0
    while i < 7 do
        kWr64 la (((LA_LVT + i * 8)) * 1<bytes>) (int64 0x10000)
        i <- i + 1
    // x2APIC already enabled (as firmware may leave it), bse 0xFEE00000
    let b = (0xFEEL <<< 20) ||| (1L <<< 11) ||| (1L <<< 10)
    kWr64 la ((LA_BASE) * 1<bytes>) (if bsp = 1 then b ||| (1L <<< 8) else b)

let vLapicEnabled (la: KPtr) = (int (kRd64 la ((LA_SVR) * 1<bytes>)) >>> 8) &&& 1

let vLapicPpr (la: KPtr) =
    let tpr = int (kRd64 la ((LA_TPR) * 1<bytes>)) &&& 0xFF
    let isrv = bm256High (kAdd la ((LA_ISR) * 1<bytes>))
    let isrc = if isrv < 0 then 0 else isrv &&& 0xF0
    if (tpr &&& 0xF0) >= isrc then tpr else isrc

// Vector to deliver now, or -1
let vLapicPending (la: KPtr) : int =
    let irr = bm256High (kAdd la ((LA_IRR) * 1<bytes>))
    if irr < 16 then -1
    elif (irr &&& 0xF0) > (vLapicPpr la &&& 0xF0) then irr
    else -1

// Raise a fixed interrupt (level = 1: remember it in TMR for EOI)
let vLapicAccept (la: KPtr) (vector: int) (level: int) =
    if vector >= 16 then
        bm256Set (kAdd la ((LA_IRR) * 1<bytes>)) vector
        if level = 1 then bm256Set (kAdd la ((LA_TMR) * 1<bytes>)) vector
        else bm256Clr (kAdd la ((LA_TMR) * 1<bytes>)) vector

// The CPU took the interrupt: IRR -> ISR
let vLapicAck (la: KPtr) (vector: int) =
    bm256Clr (kAdd la ((LA_IRR) * 1<bytes>)) vector
    bm256Set (kAdd la ((LA_ISR) * 1<bytes>)) vector

// --- Timer ---
let vLapicTimerMode (la: KPtr) = (vLapicLvtGet la LVT_TIMER >>> 17) &&& 3

let vLapicTimerArmCount (vm: KPtr) (la: KPtr) =
    let cnt = kRd64 la ((LA_TMICT) * 1<bytes>) &&& 0xFFFFFFFFL
    let now = vmClockNow vm
    kWr64 la ((LA_START) * 1<bytes>) now
    if cnt = 0L then
        kWr64 la ((LA_DEADLINE) * 1<bytes>) 0L
        kWr64 la ((LA_PERIOD) * 1<bytes>) 0L
    else
        let per = hvNsToTsc vm (cnt * int64 (vLapicDivider la))
        let per2 = if per < 1000L then 1000L else per
        kWr64 la ((LA_PERIOD) * 1<bytes>) per2
        kWr64 la ((LA_DEADLINE) * 1<bytes>) (now + per2)

let vLapicCurrentCount (vm: KPtr) (la: KPtr) : int64 =
    let dl = kRd64 la ((LA_DEADLINE) * 1<bytes>)
    if dl = 0L || vLapicTimerMode la = 2 then 0L
    else
        let now = vmClockNow vm
        if now >= dl then 0L
        else
            let ns = hvTscToNs vm (dl - now)
            ns / int64 (vLapicDivider la)

let vLapicSetTscDeadline (la: KPtr) (dl: int64) =
    kWr64 la ((LA_TSCDL) * 1<bytes>) dl
    if vLapicTimerMode la = 2 then kWr64 la ((LA_DEADLINE) * 1<bytes>) dl

// Fire the timer if due. Returns 1 if an interrupt was raised.
let vLapicTimerTick (la: KPtr) (now: int64) : int =
    let dl = kRd64 la ((LA_DEADLINE) * 1<bytes>)
    if dl = 0L || now < dl then 0
    else
        let lvt = vLapicLvtGet la LVT_TIMER
        let mode = (lvt >>> 17) &&& 3
        if mode = 1 then
            let per = kRd64 la ((LA_PERIOD) * 1<bytes>)
            // Coalesce missed ticks without shifting the periodic phase.
            kWr64 la ((LA_DEADLINE) * 1<bytes>) (now + per - (now - dl) % per)
        else
            kWr64 la ((LA_DEADLINE) * 1<bytes>) 0L
            if mode = 2 then kWr64 la ((LA_TSCDL) * 1<bytes>) 0L
        if lvt &&& 0x10000 = 0 && vLapicEnabled la = 1 then
            vLapicAccept la (lvt &&& 0xFF) 0
            1
        else 0

// ============================================================================
// IOAPIC (one, 24 pins, MMIO at 0xFEC00000). RTEs are 64-bit (int64).
// ============================================================================

let IOAPIC_GPA = 0xFECL <<< 20

let vIoapicRte (vm: KPtr) (pin: int) : KPtr = kAdd vm (((VM_IOAPIC + 0x20 + pin * 8)) * 1<bytes>)
let vIoapicLevels (vm: KPtr) : int = int (kRd64 vm (((VM_IOAPIC + 0x10)) * 1<bytes>))
let vIoapicSetLevels (vm: KPtr) (x: int) = kWr64 vm (((VM_IOAPIC + 0x10)) * 1<bytes>) (int64 x)

let vIoapicReset (vm: KPtr) =
    kZero (kAdd vm ((VM_IOAPIC) * 1<bytes>)) ((0x180) * 1<bytes>)
    let mutable i = 0
    while i < IOAPIC_PINS do
        kWr64 (vIoapicRte vm i) ((0) * 1<bytes>) 0x10000L
        i <- i + 1

// Destination vCPU of an RTE: physical mode = APIC ID; logical (x2APIC
// cluster) = first vCPU whose LDR matches.
let vIoapicDest (vm: KPtr) (rte: int64) : int =
    let dest = int ((rte >>> 56) &&& 0xFFL)
    let n = int (kRd64 vm ((VM_NVCPU) * 1<bytes>))
    if (rte >>> 11) &&& 1L = 0L then
        if dest < n then dest else 0
    else
        // logical: x2APIC cluster model; LDR follows from the APIC ID
        let mutable r = -1
        let mutable i = 0
        while i < n && r < 0 do
            let ldr = ((i >>> 4) <<< 16) ||| (1 <<< (i &&& 15))
            if dest &&& ldr &&& 0xFF <> 0 then r <- i
            i <- i + 1
        if r < 0 then 0 else r

let vIoapicPending (vm: KPtr) = kRd32 vm ((VM_IOAPIC + 0x18) * 1<bytes>)

let private vIoapicSetPending (vm: KPtr) (mask: int) =
    kWr32 vm ((VM_IOAPIC + 0x18) * 1<bytes>) mask

let vIoapicDeliver (vm: KPtr) (pin: int) =
    let a = vIoapicRte vm pin
    let rte = kRd64 a 0<bytes>
    let level = int ((rte >>> 15) &&& 1L)
    let bit = 1 <<< pin
    let pending = vIoapicPending vm
    let r = vmVcpu vm (vIoapicDest vm rte)
    if r <> 0 && ringTryWriteWake r (HVM_IRQ ||| int (rte &&& 0xFFL) ||| (level <<< 8)) = 1 then
        if level = 1 then kWr64 a 0<bytes> (rte ||| (1L <<< 14))   // remote IRR only after delivery
        if pending &&& bit <> 0 then vIoapicSetPending vm (pending &&& ~~~bit)
    elif r <> 0 && pending &&& bit = 0 then
        vIoapicSetPending vm (pending ||| bit)

// Full down rings do not block the VMM's other devices. Retry a latched
// edge, or a level that is still asserted, after draining up messages.
let vIoapicRetry (vm: KPtr) =
    let mutable blocked = 0
    let pending = vIoapicPending vm
    if pending <> 0 then
        let mutable pin = 0
        while pin < IOAPIC_PINS do
            let bit = 1 <<< pin
            if pending &&& bit <> 0 then
                let rte = kRd64 (vIoapicRte vm pin) 0<bytes>
                if rte &&& 0x10000L <> 0L || (rte &&& 0x8000L <> 0L && vIoapicLevels vm &&& bit = 0) then
                    vIoapicSetPending vm (vIoapicPending vm &&& ~~~bit)
                else
                    vIoapicDeliver vm pin
                    if vIoapicPending vm &&& bit <> 0 then blocked <- blocked ||| (1 <<< vIoapicDest vm rte)
            pin <- pin + 1
    blocked

// Set a pin's input level. Edge pins fire on 0 -> 1.
let vIoapicSetIrq (vm: KPtr) (pin: int) (lvl: int) =
    let lw = vIoapicLevels vm
    let old = (lw >>> pin) &&& 1
    if lvl = 1 then vIoapicSetLevels vm (lw ||| (1 <<< pin))
    else vIoapicSetLevels vm (lw &&& ~~~(1 <<< pin))
    let rte = kRd64 (vIoapicRte vm pin) ((0) * 1<bytes>)
    if rte &&& 0x10000L = 0L && lvl = 1 then
        if (rte >>> 15) &&& 1L = 1L then
            if rte &&& (1L <<< 14) = 0L then vIoapicDeliver vm pin
        elif old = 0 then vIoapicDeliver vm pin

let vIoapicPulse (vm: KPtr) (pin: int) =
    vIoapicSetIrq vm pin 1
    vIoapicSetIrq vm pin 0

// EOI of a level vector: clear remote IRR, re-deliver if still asserted.
let vIoapicEoi (vm: KPtr) (vector: int) =
    let mutable i = 0
    while i < IOAPIC_PINS do
        let a = vIoapicRte vm i
        let rte = kRd64 a ((0) * 1<bytes>)
        if int (rte &&& 0xFFL) = vector && rte &&& (1L <<< 14) <> 0L then
            kWr64 a ((0) * 1<bytes>) (rte &&& ~~~(1L <<< 14))
            if (vIoapicLevels vm >>> i) &&& 1 = 1 && rte &&& 0x10000L = 0L then
                vIoapicDeliver vm i
        i <- i + 1

// Return the vector only if the IOAPIC needs a level-triggered EOI.
let vLapicEoi (la: KPtr) =
    let v = bm256High (kAdd la (LA_ISR * 1<bytes>))
    if v < 0 then -1
    else
        bm256Clr (kAdd la (LA_ISR * 1<bytes>)) v
        let tmr = kAdd la (LA_TMR * 1<bytes>)
        if bm256Test tmr v = 0 then -1
        else
            bm256Clr tmr v
            v

// MMIO register window: 32-bit values (int64, zero-extended)
let vIoapicRead (vm: KPtr) (off: int) : int64 =
    let b = kAdd vm ((VM_IOAPIC) * 1<bytes>)
    if off = 0 then kRd64 b ((8) * 1<bytes>)
    elif off = 0x10 then
        let sel = int (kRd64 b ((8) * 1<bytes>)) &&& 0xFF
        if sel = 0 then kRd64 b ((0) * 1<bytes>)
        elif sel = 1 then 0x00170011L
        elif sel = 2 then 0L
        elif sel >= 0x10 && sel < 0x10 + IOAPIC_PINS * 2 then
            let rte = kRd64 (vIoapicRte vm ((sel - 0x10) / 2)) ((0) * 1<bytes>)
            if sel &&& 1 = 0 then rte &&& 0xFFFFFFFFL else (rte >>> 32) &&& 0xFFFFFFFFL
        else 0L
    else 0L

let vIoapicWrite (vm: KPtr) (off: int) (value: int64) =
    let b = kAdd vm ((VM_IOAPIC) * 1<bytes>)
    if off = 0 then kWr64 b ((8) * 1<bytes>) (value &&& 0xFFL)
    elif off = 0x10 then
        let sel = int (kRd64 b ((8) * 1<bytes>)) &&& 0xFF
        if sel = 0 then kWr64 b ((0) * 1<bytes>) (value &&& (15L <<< 24))
        elif sel >= 0x10 && sel < 0x10 + IOAPIC_PINS * 2 then
            let pin = (sel - 0x10) / 2
            let a = vIoapicRte vm pin
            let rte = kRd64 a ((0) * 1<bytes>)
            let v32 = value &&& 0xFFFFFFFFL
            let ro = (1L <<< 14) ||| (1L <<< 12)
            let nr =
                if sel &&& 1 = 0 then
                    // delivery status / remote IRR are read-only
                    (rte &&& ((0xFFFFFFFFL <<< 32) ||| ro)) ||| (v32 &&& ~~~ro)
                else (rte &&& 0xFFFFFFFFL) ||| (v32 <<< 32)
            kWr64 a ((0) * 1<bytes>) nr
            // unmasking an asserted level pin delivers it
            if nr &&& 0x10000L = 0L && (nr >>> 15) &&& 1L = 1L && nr &&& (1L <<< 14) = 0L then
                if (vIoapicLevels vm >>> pin) &&& 1 = 1 then vIoapicDeliver vm pin
    elif off = 0x40 then vIoapicEoi vm (int (value &&& 0xFFL))
    else ()

// ============================================================================
// 8254 PIT: channel c at VM_PIT + c * 0x40
//   +0 mode, +8 access (1 lo, 2 hi, 3 lo/hi), +16 reload, +24 start TSC,
//   +32 write phase / read phase, +40 latched value (-1 none), +48 next IRQ TSC
// ============================================================================

let vPitCh (vm: KPtr) (c: int) : KPtr = kAdd vm (((VM_PIT + c * 0x40)) * 1<bytes>)
let vPitPort61 (vm: KPtr) : KPtr = kAdd vm (((VM_PIT + 0xC0)) * 1<bytes>)

let vPitReset (vm: KPtr) =
    kZero (kAdd vm ((VM_PIT) * 1<bytes>)) ((0x100) * 1<bytes>)
    let now = vmClockNow vm
    let mutable c = 0
    while c < 3 do
        let ch = vPitCh vm c
        kWr64 ch 40<bytes> (-1L)
        kWr64 ch 16<bytes> 0x10000L
        kWr64 ch 24<bytes> now
        c <- c + 1

let vPitReload (ch: KPtr) : int =
    let r = int (kRd64 ch ((16) * 1<bytes>))
    if r = 0 then 0x10000 else r

// PIT ticks elapsed since the channel was (re)loaded
let vPitElapsed (vm: KPtr) (ch: KPtr) : int64 =
    let d = vmClockNow vm - kRd64 ch ((24) * 1<bytes>)
    let hz = vmHz vm
    let pit = int64 PIT_HZ
    (d / hz) * pit + ((d % hz) * pit) / hz

let vPitCount (vm: KPtr) (ch: KPtr) : int =
    let r = int64 (vPitReload ch)
    let e = vPitElapsed vm ch
    let mode = int (kRd64 ch ((0) * 1<bytes>))
    if mode = 0 || mode = 1 || mode = 4 || mode = 5 then
        int (if e >= r then (0x10000L - ((e - r) % 0x10000L)) &&& 0xFFFFL else r - e)
    else int (r - (e % r))

let vPitOut (vm: KPtr) (ch: KPtr) : int =
    let mode = int (kRd64 ch ((0) * 1<bytes>))
    let r = int64 (vPitReload ch)
    let e = vPitElapsed vm ch
    if mode = 0 then (if e >= r then 1 else 0)
    elif mode = 3 then (if (e % r) < (r / 2L) then 1 else 0)
    else 1

let vPitTscOf (vm: KPtr) (ticks: int) : int64 =
    let hz = vmHz vm
    let t = int64 ticks
    let pit = int64 PIT_HZ
    (t / pit) * hz + ((t % pit) * hz) / pit

let vPitStart (vm: KPtr) (c: int) =
    let ch = vPitCh vm c
    let now = vmClockNow vm
    kWr64 ch ((24) * 1<bytes>) now
    if c = 0 then kWr64 ch ((48) * 1<bytes>) (now + vPitTscOf vm (vPitReload ch))

// Channel 0 -> IRQ 0 (IOAPIC pin 2, the ISA override). Returns 1 if fired.
let vPitTick (vm: KPtr) (now: int64) : int =
    let ch = vPitCh vm 0
    let nx = kRd64 ch ((48) * 1<bytes>)
    if nx = 0L || now < nx then 0
    else
        let mode = int (kRd64 ch ((0) * 1<bytes>))
        if mode = 2 || mode = 3 then
            let per = vPitTscOf vm (vPitReload ch)
            kWr64 ch ((48) * 1<bytes>) (now + per - (now - nx) % per)
        else kWr64 ch ((48) * 1<bytes>) 0L
        vIoapicPulse vm 2
        1

let vPitRead (vm: KPtr) (port: int) : int =
    if port = 0x61 then
        let p = int (kRd64 (vPitPort61 vm) ((0) * 1<bytes>)) &&& 0x0F
        let out2 = vPitOut vm (vPitCh vm 2)
        p ||| (out2 <<< 5)
    elif port >= 0x40 && port <= 0x42 then
        let ch = vPitCh vm (port - 0x40)
        let latched = int (kRd64 ch ((40) * 1<bytes>))
        let v = if latched >= 0 then latched else vPitCount vm ch
        let acc = int (kRd64 ch ((8) * 1<bytes>))
        let ph = (int (kRd64 ch ((32) * 1<bytes>)) >>> 8) &&& 1
        if acc = 1 then
            kWr64 ch ((40) * 1<bytes>) (int64 (-1))
            v &&& 0xFF
        elif acc = 2 then
            kWr64 ch ((40) * 1<bytes>) (int64 (-1))
            (v >>> 8) &&& 0xFF
        else
            if ph = 0 then
                kWr64 ch ((32) * 1<bytes>) (int64 (int (kRd64 ch ((32) * 1<bytes>)) ||| 256))
                v &&& 0xFF
            else
                kWr64 ch ((32) * 1<bytes>) (int64 (int (kRd64 ch ((32) * 1<bytes>)) &&& 0xFF))
                kWr64 ch ((40) * 1<bytes>) (int64 (-1))
                (v >>> 8) &&& 0xFF
    else 0xFF

let vPitWrite (vm: KPtr) (port: int) (value: int) =
    let v = value &&& 0xFF
    if port = 0x61 then kWr64 (vPitPort61 vm) ((0) * 1<bytes>) (int64 (v &&& 0x0F))
    elif port = 0x43 then
        let c = (v >>> 6) &&& 3
        if c < 3 then
            let ch = vPitCh vm c
            let acc = (v >>> 4) &&& 3
            if acc = 0 then kWr64 ch ((40) * 1<bytes>) (int64 (vPitCount vm ch))
            else
                let m = (v >>> 1) &&& 7
                kWr64 ch ((0) * 1<bytes>) (int64 (if m >= 6 then m - 4 else m))
                kWr64 ch ((8) * 1<bytes>) (int64 acc)
                kWr64 ch ((32) * 1<bytes>) (int64 0)
                kWr64 ch ((40) * 1<bytes>) (int64 (-1))
                if c = 0 then kWr64 ch ((48) * 1<bytes>) 0L
    elif port >= 0x40 && port <= 0x42 then
        let c = port - 0x40
        let ch = vPitCh vm c
        let acc = int (kRd64 ch ((8) * 1<bytes>))
        if acc = 1 then
            kWr64 ch ((16) * 1<bytes>) (int64 v)
            vPitStart vm c
        elif acc = 2 then
            kWr64 ch ((16) * 1<bytes>) (int64 (v <<< 8))
            vPitStart vm c
        else
            let ph = int (kRd64 ch ((32) * 1<bytes>)) &&& 1
            if ph = 0 then
                kWr64 ch ((16) * 1<bytes>) (int64 v)
                kWr64 ch ((32) * 1<bytes>) (int64 (int (kRd64 ch ((32) * 1<bytes>)) ||| 1))
            else
                kWr64 ch ((16) * 1<bytes>) (int64 ((int (kRd64 ch ((16) * 1<bytes>)) &&& 0xFF) ||| (v <<< 8)))
                kWr64 ch ((32) * 1<bytes>) (int64 (int (kRd64 ch ((32) * 1<bytes>)) &&& ~~~1))
                vPitStart vm c

// ============================================================================
// 16550A UART (COM1, IRQ 4): +0 IER +8 LCR +16 MCR +24 SCR +32 DLL +40 DLM
//   +48 FCR +56 THRE pending +64 RX byte (-1 none) +72 IRQ line +80 published DR
// ============================================================================

let vUartReset (vm: KPtr) =
    let u = kAdd vm ((VM_UART) * 1<bytes>)
    kZero u ((0x80) * 1<bytes>)
    kWr64 u ((64) * 1<bytes>) (int64 (-1))
    kWr64 u ((32) * 1<bytes>) (int64 12)

let vUartIir (vm: KPtr) : int =
    let u = kAdd vm ((VM_UART) * 1<bytes>)
    let ier = int (kRd64 u ((0) * 1<bytes>))
    let fifo = if int (kRd64 u ((48) * 1<bytes>)) &&& 1 <> 0 then 0xC0 else 0
    if ier &&& 1 <> 0 && int (kRd64 u ((64) * 1<bytes>)) >= 0 then 0x04 ||| fifo
    elif ier &&& 2 <> 0 && int (kRd64 u ((56) * 1<bytes>)) = 1 then 0x02 ||| fifo
    else 0x01 ||| fifo

// Publish DR before the IRQ so the destination can read its local LSR
// as soon as the handler enters, even when the vCPUs run on other CPUs.
let vUartUpdateIrq (vm: KPtr) =
    let u = kAdd vm (VM_UART * 1<bytes>)
    let dr = if kRd64 u 64<bytes> >= 0L then 1 else 0
    if int64 dr <> kRd64 u 80<bytes> then
        kWr64 u 80<bytes> (int64 dr)
        let n = int (kRd64 vm (VM_NVCPU * 1<bytes>))
        let mutable i = 0
        while i < n do
            let r = vmVcpu vm i
            if r <> 0 && not (hvSendBound r (HVM_UART ||| dr)) then
                kWr64 vm (VM_STATE * 1<bytes>) 3L
            i <- i + 1
    let lvl = if vUartIir vm &&& 1 = 0 && int (kRd64 u ((16) * 1<bytes>)) &&& 8 <> 0 then 1 else 0
    if lvl <> int (kRd64 u ((72) * 1<bytes>)) then
        kWr64 u ((72) * 1<bytes>) (int64 lvl)
        vIoapicSetIrq vm UART_IRQ lvl

// Offer one received byte. Returns 0 if the holding register is full.
let vUartRx (vm: KPtr) (b: int) : int =
    let u = kAdd vm ((VM_UART) * 1<bytes>)
    if int (kRd64 u ((64) * 1<bytes>)) >= 0 then 0
    else
        kWr64 u ((64) * 1<bytes>) (int64 (b &&& 0xFF))
        vUartUpdateIrq vm
        1

// Lock-free Android guest phase signal observed from guest console (V3PHASE=N).
let mutable hvDemoV3Phase = 0

// Guest console output: whole lines go to our log as "[G<id>] ...".
let hvConsoleLineFlush (vm: KPtr) =
    let n = int (kRd64 vm ((VM_LINELEN) * 1<bytes>))
    if n > 0 then
        // Scan for "V3PHASE=<digit>" (8 bytes: V 3 P H A S E =)
        let mutable scan = 0
        while scan + 8 < n do
            if kRd8 vm ((VM_LINE + scan) * 1<bytes>) = 86 &&
               kRd8 vm ((VM_LINE + scan + 1) * 1<bytes>) = 51 &&
               kRd8 vm ((VM_LINE + scan + 2) * 1<bytes>) = 80 &&
               kRd8 vm ((VM_LINE + scan + 3) * 1<bytes>) = 72 &&
               kRd8 vm ((VM_LINE + scan + 4) * 1<bytes>) = 65 &&
               kRd8 vm ((VM_LINE + scan + 5) * 1<bytes>) = 83 &&
               kRd8 vm ((VM_LINE + scan + 6) * 1<bytes>) = 69 &&
               kRd8 vm ((VM_LINE + scan + 7) * 1<bytes>) = 61 then
                let d = kRd8 vm ((VM_LINE + scan + 8) * 1<bytes>) - 48
                if d >= 0 && d <= 9 then hvDemoV3Phase <- d
            scan <- scan + 1
        // putc already publishes a complete host line under the console lock.
        putc 91
        putc 71
        putd (int (kRd64 vm ((VM_ID) * 1<bytes>)))
        putc 93
        putc 32
        let mutable i = 0
        while i < n do
            let c = kRd8 vm (((VM_LINE + i)) * 1<bytes>)
            if c >= 32 && c < 127 then putc c else putc 46
            i <- i + 1
        putc 13
        putc 10
        kWr64 vm ((VM_LINELEN) * 1<bytes>) (int64 0)

let private consoleRecord (vm: KPtr) (suffix: string) (exact: bool) =
    let len = int (strByteLen suffix)
    let start = int (kRd64 vm (VM_LINELEN * 1<bytes>)) - len
    let mutable i = 0
    if start = 0 || (start > 0 && not exact) then
        while i < len && kRd8 vm ((VM_LINE + start + i) * 1<bytes>) = strByteAt suffix i do
            i <- i + 1
    i = len

let private guestHeartbeat (vm: KPtr) =
    let n = int (kRd64 vm (VM_LINELEN * 1<bytes>))
    let mutable i = n
    let mutable digits = true
    while i > 0 && digits do
        let c = kRd8 vm ((VM_LINE + i - 1) * 1<bytes>)
        if c >= 48 && c <= 57 then i <- i - 1 else digits <- false
    let marker = "HV-HEARTBEAT "
    let start = i - int (strByteLen marker)
    let mutable j = start
    while j >= 0 && j < i && kRd8 vm ((VM_LINE + j) * 1<bytes>) = strByteAt marker (j - start) do
        j <- j + 1
    i < n && j = i

let hvConsoleOut (vm: KPtr) (c: int) =
    let b = c &&& 0xFF
    if b = 10 then
        let flags = kRd64 vm (VM_FLAGS * 1<bytes>)
        let sync = flags &&& VM_SYNC_CONSOLE <> 0L && consoleRecord vm " [hv-sync]" false
        if kRd32 vm vmBeatEnabled <> 0 then
            if guestHeartbeat vm then
                kWr32 vm vmBeatOffset ((kRd32 vm vmBeatOffset + 1) &&& 0x3FFFFFFF)
            elif consoleRecord vm "HV-NET-ISOLATED id=0" false || consoleRecord vm "HV-NET-ISOLATED id=1" false then
                kWr32 vm vmProbeOffset ((kRd32 vm vmProbeOffset + 1) &&& 0x3FFFFFFF)
        let trigger = int (kRd64 vm (VM_RECORD * 1<bytes>))
        if trigger <> 0 && consoleRecord vm "HV-DESKTOP-RECORD" true then
            if ringTryWriteWake trigger 1 = 1 then kWr64 vm (VM_RECORD * 1<bytes>) 0L
        let ready = flags &&& VM_XHCI_TEST_ARM <> 0L && consoleRecord vm "HV-XHCI-READY" false
        hvConsoleLineFlush vm
        if sync then kWr64 vm (VM_FLAGS * 1<bytes>) (flags ||| VM_SYNC_ACK)
        elif ready then
            kWr64 vm (VM_FLAGS * 1<bytes>) (flags ||| VM_XHCI_TEST_READY)
    elif b = 13 then ()
    else
        let n = int (kRd64 vm ((VM_LINELEN) * 1<bytes>))
        // A shell prompt ("# " / "$ ") opens the scripted-input gate.
        if b = 32 && n > 0 then
            let p = kRd8 vm (((VM_LINE + n - 1)) * 1<bytes>)
            if p = 35 || p = 36 then kWr64 vm (VM_FLAGS * 1<bytes>) (kRd64 vm (VM_FLAGS * 1<bytes>) ||| VM_PROMPT)
        if n < 240 then
            kWr8 vm (((VM_LINE + n)) * 1<bytes>) b
            kWr64 vm ((VM_LINELEN) * 1<bytes>) (int64 (n + 1))
        else
            hvConsoleLineFlush vm
            kWr8 vm ((VM_LINE) * 1<bytes>) b
            kWr64 vm ((VM_LINELEN) * 1<bytes>) (int64 1)

let vUartRead (vm: KPtr) (off: int) : int =
    let u = kAdd vm ((VM_UART) * 1<bytes>)
    let dlab = (int (kRd64 u ((8) * 1<bytes>)) >>> 7) &&& 1
    if off = 0 then
        if dlab = 1 then int (kRd64 u ((32) * 1<bytes>))
        else
            let r = int (kRd64 u ((64) * 1<bytes>))
            kWr64 u ((64) * 1<bytes>) (int64 (-1))
            vUartUpdateIrq vm
            if r < 0 then 0 else r
    elif off = 1 then (if dlab = 1 then int (kRd64 u ((40) * 1<bytes>)) else int (kRd64 u ((0) * 1<bytes>)))
    elif off = 2 then
        let iir = vUartIir vm
        if iir &&& 0x0F = 0x02 then
            kWr64 u ((56) * 1<bytes>) (int64 0)
            vUartUpdateIrq vm
        iir
    elif off = 3 then int (kRd64 u ((8) * 1<bytes>))
    elif off = 4 then int (kRd64 u ((16) * 1<bytes>))
    elif off = 5 then
        let dr = if int (kRd64 u ((64) * 1<bytes>)) >= 0 then 1 else 0
        0x60 ||| dr
    elif off = 6 then
        let mcr = int (kRd64 u ((16) * 1<bytes>))
        if mcr &&& 0x10 <> 0 then
            // loopback: DTR->DSR, RTS->CTS, OUT1->RI, OUT2->DCD
            ((mcr &&& 1) <<< 5) ||| ((mcr &&& 2) <<< 3) ||| ((mcr &&& 4) <<< 4) ||| ((mcr &&& 8) <<< 4)
        else 0xB0                                     // DCD, DSR, CTS
    else int (kRd64 u ((24) * 1<bytes>))

let vUartWrite (vm: KPtr) (off: int) (value: int) =
    let u = kAdd vm ((VM_UART) * 1<bytes>)
    let v = value &&& 0xFF
    let dlab = (int (kRd64 u ((8) * 1<bytes>)) >>> 7) &&& 1
    if off = 0 then
        if dlab = 1 then kWr64 u ((32) * 1<bytes>) (int64 v)
        else
            if int (kRd64 u ((16) * 1<bytes>)) &&& 0x10 <> 0 then
                if int (kRd64 u ((64) * 1<bytes>)) < 0 then kWr64 u ((64) * 1<bytes>) (int64 v)
            else hvConsoleOut vm v
            kWr64 u ((56) * 1<bytes>) (int64 1)
            vUartUpdateIrq vm
    elif off = 1 then
        if dlab = 1 then kWr64 u ((40) * 1<bytes>) (int64 v)
        else
            let old = int (kRd64 u ((0) * 1<bytes>))
            kWr64 u ((0) * 1<bytes>) (int64 (v &&& 0x0F))
            // enabling THRE interrupts with an empty THR raises it
            if v &&& 2 <> 0 && old &&& 2 = 0 then kWr64 u ((56) * 1<bytes>) (int64 1)
            vUartUpdateIrq vm
    elif off = 2 then kWr64 u ((48) * 1<bytes>) (int64 v)
    elif off = 3 then kWr64 u ((8) * 1<bytes>) (int64 v)
    elif off = 4 then
        kWr64 u ((16) * 1<bytes>) (int64 (v &&& 0x1F))
        vUartUpdateIrq vm
    elif off = 7 then kWr64 u ((24) * 1<bytes>) (int64 v)
    else ()

let vUartTx (vm: KPtr) (packet: int) =
    let u = kAdd vm (VM_UART * 1<bytes>)
    let count = (packet >>> 24) &&& 3
    let mutable i = 0
    if kRd64 u 8<bytes> &&& 0x80L = 0L && kRd64 u 16<bytes> &&& 0x10L = 0L then
        // In transmit mode a burst has one final THRE/IRQ update, not one
        // device notification per character. Divisor and loopback I/O still
        // have their individual register side effects.
        while i < count do
            hvConsoleOut vm (packet >>> (8 * i))
            i <- i + 1
        kWr64 u 56<bytes> 1L
        vUartUpdateIrq vm
    else
        while i < count do
            vUartWrite vm 0 (packet >>> (8 * i))
            i <- i + 1

// ============================================================================
// CMOS RTC (index 0x70, data 0x71): a fixed wall clock + elapsed time
// ============================================================================

let hvBcd (x: int) = ((x / 10) <<< 4) ||| (x % 10)

// 2026-12-14 00:00:00 UTC + guest uptime
let HV_EPOCH = 1797206400L

let vCmosRead (vm: KPtr) : int =
    let idx = int (kRd64 vm ((VM_CMOSIDX) * 1<bytes>)) &&& 0x7F
    let up = hvTscToNs vm (vmClockNow vm - kRd64 vm ((VM_BOOTTSC) * 1<bytes>)) / 1000000000L
    let secs = int (up % 60L)
    let mins = int ((up / 60L) % 60L)
    let hours = int ((up / 3600L) % 24L)
    let days = int (up / 86400L)
    if idx = 0 then hvBcd secs
    elif idx = 2 then hvBcd mins
    elif idx = 4 then hvBcd hours
    elif idx = 6 then ((3 + days) % 7) + 1
    elif idx = 7 then hvBcd (14 + (days % 17))
    elif idx = 8 then 0x12
    elif idx = 9 then 0x26
    elif idx = 0x32 then 0x20
    elif idx = 0x0A then 0x26
    elif idx = 0x0B then 0x02
    elif idx = 0x0C then 0
    elif idx = 0x0D then 0x80
    else 0

// ============================================================================
// Guest memory: GPA -> host address, guest page walk
// ============================================================================

// RAM fills [0, low end), then resumes above the framebuffer/virtio/APIC MMIO hole.
let HV_RAM_LOW_LIMIT = 0xC0000000L
let HV_RAM_HIGH_BASE = 0x100000000L

let hvLowRamEnd (size: int64) = min size HV_RAM_LOW_LIMIT

let hvRamRange (size: int64) (gpa: int64) (len: int64<bytes>) =
    let low = hvLowRamEnd size
    let n = int64 len
    if gpa < 0L || n < 0L then false
    elif gpa < low then n <= low - gpa
    else
        let offset = gpa - HV_RAM_HIGH_BASE
        let high = size - low
        offset >= 0L && offset < high && n <= high - offset

[<Measure>] type guestpa
[<Measure>] type guestiova
type GuestPA = int64<guestpa>
type GuestIOVA = int64<guestiova>

let guestPA (address: int64) : GuestPA = address * 1L<guestpa>
let guestIOVA (address: int64) : GuestIOVA = address * 1L<guestiova>

type GuestDmaDirection =
    | GuestDmaRead = 1        // device reads guest RAM
    | GuestDmaWrite = 2       // device writes guest RAM
    | GuestDmaReadWrite = 3

[<Measure>] type guestdmaview
type GuestDmaView = int64<guestdmaview>

let noGuestDmaView = 0L<guestdmaview>
let hvGuestDmaReadView (p: KPtr) (offset: int<bytes>) : GuestDmaView =
    kRd64 p offset * 1L<guestdmaview>
let hvGuestDmaWriteView (p: KPtr) (offset: int<bytes>) (view: GuestDmaView) =
    kWr64 p offset (int64 view)

// The VMM owns its RAM root and the retirement ledger for its own workers.
// The kernel's per-proc block has one nontransferable worker binding,
// cleared by the scheduler before the PID is reused. Neither a VM pointer
// nor an NPT root goes in a startup or queue message.
let private vmCpuGrants = 0x3280<bytes>  // 8 exact spawn identities
let private vmDmaSlotCount = 10
let private vmDmaGrants = 0x32C0<bytes>  // 10 exact spawn identities (0..9)
let private vmDmaStop = 0x3310<bytes>
let private vmDmaIommu = 0x3318<bytes>
let private iommuCompartment = 0x9000<bytes>
let private guestBindingOff = 0x700<bytes> // in the 4 KiB scheduler proc block
let private bindingTicket = 0<bytes>
let private bindingVm = 8<bytes>
let private bindingLane = 16<bytes>      // CPU: -1 - index; DMA: device slot
let private bindingRights = 24<bytes>
let private bindingActive = 32<bytes>

let private vmRamOwner (vm: KPtr) =
    let serial = bufMe ()
    serial > 0 && kRd64 vm VM_RAM_AUTH = -(int64 serial)

let private vmRamRoot (vm: KPtr) =
    kvaOfPaddr (paddrOf (kRd64 vm (VM_NPTROOT * 1<bytes>)))

let private vmRamSize (vm: KPtr) = kRd64 vm (VM_RAMSIZE * 1<bytes>)

let hvGuestMemPublish (vm: KPtr) =
    let serial = bufMe ()
    if serial <= 0 || kRd64 vm VM_RAM_AUTH <> 0L then false
    else
        kWr64 vm VM_RAM_AUTH (-(int64 serial))
        true

let hvGuestMemEnableIommu (vm: KPtr) =
    if not (vmRamOwner vm) || kRd64 vm vmDmaStop <> 0L then false
    else
        let mutable i = 0
        while i < vmDmaSlotCount && kRd64 vm (vmDmaGrants + i * 8<bytes>) = 0L do i <- i + 1
        if i <> vmDmaSlotCount then false
        else
            kWr64 vm vmDmaIommu 1L
            true

let private guestBinding (view: GuestDmaView) =
    if view = noGuestDmaView then kptrNull
    else
        let self = ipcSelf ()
        let binding = kAdd self guestBindingOff
        let ticket = int64 view
        if kRd64 binding bindingTicket = ticket && ipcProcOk self &&
           (overlay<IpcProc> self).Serial = (ticket >>> 32) then binding
        else kptrNull

let private guestSelfView () =
    hvGuestDmaReadView (kAdd (ipcSelf ()) guestBindingOff) bindingTicket

// Called by the owner while wiring the exact spawn, before it can enter its
// worker body. Every successful installation is also recorded in the VM.
let private guestBind (vm: KPtr) (worker: ProcIdentity) (off: int<bytes>) (lane: int) (rights: int) =
    let pid = procIdentityPid worker
    let ticket = int64 worker
    if not (vmRamOwner vm) || ticket <= 0L || int pid <= 0 || int pid >= rtMaxPids ||
       ipcSerialOfPid (int pid) <> int (ticket >>> 32) || kRd64 vm off <> 0L then false
    else
        let binding = kAdd (procBlockOf pid) guestBindingOff
        if kRd64 binding bindingTicket <> 0L then false
        else
            kWrPtr binding bindingVm vm
            kWr64 binding bindingLane (int64 lane)
            kWr64 binding bindingRights (int64 rights)
            kWr64 vm off ticket
            kWr64 binding bindingTicket ticket
            true

let hvGuestMemBindCpu (vm: KPtr) (worker: ProcIdentity) (index: int) =
    index >= 0 && index < 8 && guestBind vm worker (vmCpuGrants + index * 8<bytes>) (-1 - index) 0

let hvGuestMemBindDma (vm: KPtr) (worker: ProcIdentity) (slot: int) (direction: GuestDmaDirection) =
    let rights = int direction
    slot >= 0 && slot < vmDmaSlotCount && slot <> 6 && rights > 0 && rights <= 3 &&
    kRd64 vm vmDmaStop = 0L && guestBind vm worker (vmDmaGrants + slot * 8<bytes>) slot rights

// A replacement may reuse a lane only after the scheduler retired its old
// identity. The new process gets a different ticket even if it reuses the PID.
let hvGuestMemReleaseDma (vm: KPtr) (slot: int) =
    if slot < 0 || slot >= vmDmaSlotCount || not (vmRamOwner vm) then false
    else
        let off = vmDmaGrants + slot * 8<bytes>
        let ticket = kRd64 vm off
        if ticket <= 0L || not (rtProcRetired (ticket * 1L<procidentity>)) then false
        else
            kWr64 vm off 0L
            true

let hvGuestDmaForSlot (vm: KPtr) (slot: int) =
    if slot < 0 || slot >= vmDmaSlotCount || not (vmRamOwner vm) || kRd64 vm vmDmaStop <> 0L then noGuestDmaView
    else hvGuestDmaReadView vm (vmDmaGrants + slot * 8<bytes>)

let hvGuestDmaView (slot: int) =
    let view = guestSelfView ()
    let binding = guestBinding view
    if kIsNull binding || slot < 0 || kRd64 binding bindingLane <> int64 slot then noGuestDmaView
    else view

let hvGuestMemStopDma (vm: KPtr) =
    if vmRamOwner vm then kWr64 vm vmDmaStop 1L

// Stop accepts no new DMA. Work already inside a checked access may finish;
// retire cannot release RAM until the scheduler has left every worker stack.
let hvGuestMemRetire (vm: KPtr) =
    if not (vmRamOwner vm) then false
    else
        hvGuestMemStopDma vm
        let mutable i = 0
        let mutable retired = true
        while retired && i < 8 + vmDmaSlotCount do
            let ticket = kRd64 vm (vmCpuGrants + i * 8<bytes>)
            retired <- ticket = 0L || rtProcRetired (ticket * 1L<procidentity>)
            i <- i + 1
        if retired then kWr64 vm VM_RAM_AUTH (-0x7FFFFFFFFFFFFFFFL - 1L)
        retired

// VMM boot code and the in-process platform may address RAM, never MMIO.
let hvVmRamRange (vm: KPtr) (gpa: GuestPA) (len: int64<bytes>) =
    vmRamOwner vm && hvRamRange (vmRamSize vm) (int64 gpa) len

let private ramHost (vm: KPtr) (gpa: GuestPA) (len: int64<bytes>) =
    let at = int64 gpa
    if len <= 0L<bytes> || int64 len > 0x200000L - (at &&& 0x1FFFFFL) ||
       not (hvRamRange (vmRamSize vm) at len) then kptrNull
    else hvNptHostRange (vmRamRoot vm) at len

let hvVmRamHost (vm: KPtr) (gpa: GuestPA) (len: int64<bytes>) =
    if vmRamOwner vm then ramHost vm gpa len else kptrNull

let hvGuestDmaBegin (view: GuestDmaView) (direction: GuestDmaDirection) =
    let binding = guestBinding view
    let rights = int64 (int direction)
    if kIsNull binding || rights <= 0L || rights > 3L || kRd64 binding bindingRights &&& rights <> rights ||
       kRd64 binding bindingActive <> 0L || kRd64 (kRdPtr binding bindingVm) vmDmaStop <> 0L then false
    else
        kWr64 binding bindingActive rights
        true

let hvGuestDmaEnd (view: GuestDmaView) =
    let binding = guestBinding view
    if not (kIsNull binding) then kWr64 binding bindingActive 0L

let private guestActiveDma (view: GuestDmaView) (direction: GuestDmaDirection) =
    let binding = guestBinding view
    let rights = int64 (int direction)
    if kIsNull binding || rights <= 0L || rights > 3L || kRd64 binding bindingActive &&& rights <> rights then kptrNull
    else binding

let hvGuestDmaRange (view: GuestDmaView) (direction: GuestDmaDirection) (gpa: GuestPA) (len: int64<bytes>) =
    let binding = guestActiveDma view direction
    not (kIsNull binding) && hvRamRange (vmRamSize (kRdPtr binding bindingVm)) (int64 gpa) len

let hvGuestDmaHost (view: GuestDmaView) (direction: GuestDmaDirection) (gpa: GuestPA) (len: int64<bytes>) =
    let binding = guestActiveDma view direction
    if kIsNull binding then kptrNull else ramHost (kRdPtr binding bindingVm) gpa len

let hvGuestDmaBdf (view: GuestDmaView) =
    let binding = guestBinding view
    if kIsNull binding || kRd64 binding bindingRights = 0L then 0
    else (int (kRd64 binding bindingLane) + 1) * 8

let hvGuestDmaIommu (view: GuestDmaView) (direction: GuestDmaDirection) =
    let binding = guestActiveDma view direction
    if kIsNull binding || kRd64 binding bindingLane >= 6L then kptrNull
    else
        let vm = kRdPtr binding bindingVm
        if kRd64 vm vmDmaIommu = 0L then kptrNull else kAdd vm iommuCompartment

let hvGuestIommuControl (view: GuestDmaView) =
    let binding = guestBinding view
    if kIsNull binding || kRd64 binding bindingLane <> 7L ||
       kRd64 binding bindingRights <> 3L then kptrNull
    else
        let vm = kRdPtr binding bindingVm
        if kRd64 vm vmDmaIommu = 0L || kRd64 vm vmDmaStop <> 0L then kptrNull
        else kAdd vm iommuCompartment

let hvGuestMemSetCpuView (vs: KPtr) (view: GuestDmaView) = hvGuestDmaWriteView vs VM_RAM_AUTH view

let private guestCpuVm (vs: KPtr) =
    let binding = guestBinding (hvGuestDmaReadView vs VM_RAM_AUTH)
    if kIsNull binding || kRd64 binding bindingLane >= 0L then kptrNull
    else kRdPtr binding bindingVm

// Only a CPU binding can instantiate hardware state. Its startup index
// and vendor cannot select another VM's NPT or another CPU in this VM.
let hvGuestMemVcpuAlloc (vs: KPtr) (id: int) =
    if id < 0 || id >= 8 then kptrNull
    else
        let binding = guestBinding (hvGuestDmaReadView vs VM_RAM_AUTH)
        if kIsNull binding || kRd64 binding bindingLane <> -1L - int64 id then kptrNull
        else
            let vm = kRdPtr binding bindingVm
            hvVcpuAlloc (int (kRd64 vm (VM_VENDOR * 1<bytes>))) vs id (vmRamRoot vm)

let private cpuRamVm (vm: KPtr) =
    if kRd64 vm VM_RAM_AUTH > 0L then guestCpuVm vm
    elif vmRamOwner vm then vm
    else kptrNull

let hvCpuRamRange (vm: KPtr) (gpa: GuestPA) (len: int64<bytes>) =
    let owner = cpuRamVm vm
    not (kIsNull owner) && hvRamRange (vmRamSize owner) (int64 gpa) len

let private cpuRamHost (vm: KPtr) (gpa: GuestPA) (len: int64<bytes>) =
    let owner = cpuRamVm vm
    if kIsNull owner then kptrNull else ramHost owner gpa len

let hvGpaHost (vm: KPtr) (gpa: int64) : KPtr = cpuRamHost vm (guestPA gpa) 1L<bytes>

// Guest linear -> guest physical via the guest's page tables (4-level,
// 2 MiB and 1 GiB leaves). -1 if not mapped or paging tables are not RAM.
let hvGvaToGpa (vm: KPtr) (v: KPtr) (gva: int64) : int64 =
    if hvCr0 v &&& (1L <<< 31) = 0L then gva &&& 0xFFFFFFFFL
    elif hvEfer v &&& (1L <<< 10) = 0L then
        // 32-bit paging (PAE or not) is only used by real-mode/AP trampolines
        // that run identity mapped here
        gva &&& 0xFFFFFFFFL
    else
        let mutable table = hvCr3 v &&& ~~~0xFFFL &&& ((1L <<< 52) - 1L)
        let mutable level = 3
        let mutable result = -2L
        while result = -2L do
            let idx = (gva >>> (12 + 9 * level)) &&& 511L
            let h = cpuRamHost vm (guestPA (table + idx * 8L)) 8L<bytes>
            if kIsNull h then result <- -1L
            else
                let e = kRd64 h 0<bytes>
                let pa = e &&& ~~~0xFFFL &&& ((1L <<< 52) - 1L)
                if e &&& 1L = 0L then result <- -1L
                elif level = 0 then result <- pa ||| (gva &&& 0xFFFL)
                elif (level = 1 || level = 2) && e &&& 128L <> 0L then
                    let span = 1L <<< (12 + 9 * level)
                    result <- (pa &&& ~~~(span - 1L)) ||| (gva &&& (span - 1L))
                else
                    table <- pa
                    level <- level - 1
        result

// Byte of guest code at linear address (-1 if unmapped)
let hvGuestByte (vm: KPtr) (v: KPtr) (gva: int64) : int =
    let gpa = hvGvaToGpa vm v gva
    if gpa < 0L then -1
    else
        let h = hvGpaHost vm gpa
        if kIsNull h then -1 else kRd8 h 0<bytes>

// ============================================================================
// MMIO instruction decoder: the few forms Linux readX/writeX compile to.
// Returns packed: reg | size << 8 | isWrite << 12 | len << 16 | kind << 24
// (kind 0 = reg move, 1 = imm store (value in imm field via hvMmioImm),
//  2 = movzx load, 3 = byte high-reg (AH..BH)), or -1.
// ============================================================================

let hvPack (r: int) (sz: int) (w: int) (len: int) (kind: int) =
    r ||| (sz <<< 8) ||| (w <<< 12) ||| (len <<< 16) ||| (kind <<< 24)

let hvDecodeMmio (vm: KPtr) (v: KPtr) : int =
    let rip = hvRip v + (if hvCsL v = 1 then 0L else hvCsBase v)
    let mutable pos = 0
    let mutable rex = 0
    let mutable opSize = 4
    let mutable scanning = 1
    let mutable fail = 0
    while scanning = 1 do
        let b = hvGuestByte vm v (rip + int64 pos)
        if b < 0 then
            fail <- 1
            scanning <- 0
        elif b = 0x66 then
            opSize <- 2
            pos <- pos + 1
        elif b = 0x67 || b = 0xF2 || b = 0xF3 || b = 0xF0 || b = 0x2E || b = 0x3E || b = 0x26 || b = 0x36 || b = 0x64 || b = 0x65 then
            pos <- pos + 1
        elif b >= 0x40 && b <= 0x4F then
            rex <- b
            pos <- pos + 1
            if b &&& 8 <> 0 then opSize <- 8
        else scanning <- 0
    if fail = 1 then -1
    else
    let op0 = hvGuestByte vm v (rip + int64 pos)
    pos <- pos + 1
    let twoByte = if op0 = 0x0F then 1 else 0
    let op = if twoByte = 1 then hvGuestByte vm v (rip + int64 pos) else op0
    if twoByte = 1 then pos <- pos + 1
    let modrm = hvGuestByte vm v (rip + int64 pos)
    pos <- pos + 1
    let md = (modrm >>> 6) &&& 3
    let rm = modrm &&& 7
    let reg = ((modrm >>> 3) &&& 7) ||| (if rex &&& 4 <> 0 then 8 else 0)
    if md <> 3 && rm = 4 then
        let sib = hvGuestByte vm v (rip + int64 pos)
        pos <- pos + 1
        if md = 0 && sib &&& 7 = 5 then pos <- pos + 4
    if md = 1 then pos <- pos + 1
    elif md = 2 then pos <- pos + 4
    elif md = 0 && rm = 5 then pos <- pos + 4
    let hiByte = if rex = 0 && reg >= 4 && reg <= 7 then 1 else 0
    if md = 3 then -1
    elif twoByte = 0 && op = 0x89 then hvPack reg opSize 1 pos 0
    elif twoByte = 0 && op = 0x8B then hvPack reg opSize 0 pos 0
    elif twoByte = 0 && op = 0x88 then hvPack (if hiByte = 1 then reg - 4 else reg) 1 1 pos (if hiByte = 1 then 3 else 0)
    elif twoByte = 0 && op = 0x8A then hvPack (if hiByte = 1 then reg - 4 else reg) 1 0 pos (if hiByte = 1 then 3 else 0)
    elif twoByte = 0 && op = 0xC7 then
        let mutable imm = 0L
        let isz = if opSize = 2 then 2 else 4
        let mutable k = 0
        while k < isz do
            imm <- imm ||| (int64 (hvGuestByte vm v (rip + int64 (pos + k)) &&& 0xFF) <<< (8 * k))
            k <- k + 1
        if opSize = 8 && imm &&& (1L <<< 31) <> 0L then imm <- imm ||| (0xFFFFFFFFL <<< 32)
        kWr64 vm (VM_IMM * 1<bytes>) imm
        pos <- pos + isz
        hvPack 0 opSize 1 pos 1
    elif twoByte = 0 && op = 0xC6 then
        kWr64 vm (VM_IMM * 1<bytes>) (int64 (hvGuestByte vm v (rip + int64 pos) &&& 0xFF))
        pos <- pos + 1
        hvPack 0 1 1 pos 1
    elif twoByte = 1 && op = 0xB6 then hvPack reg 1 0 pos (2 ||| (opSize <<< 4))
    elif twoByte = 1 && op = 0xB7 then hvPack reg 2 0 pos (2 ||| (opSize <<< 4))
    else -1

let hvSizeMask (sz: int) : int64 =
    if sz = 1 then 0xFFL elif sz = 2 then 0xFFFFL elif sz = 4 then 0xFFFFFFFFL else -1L

// Value a decoded MMIO write stores
let hvMmioWriteValue (vm: KPtr) (v: KPtr) (d: int) : int64 =
    let kind = (d >>> 24) &&& 15
    let sz = (d >>> 8) &&& 15
    let reg = d &&& 15
    if kind = 1 then kRd64 vm (VM_IMM * 1<bytes>) &&& hvSizeMask sz
    elif kind = 3 then (hvGpr v reg >>> 8) &&& 0xFFL
    else hvGpr v reg &&& hvSizeMask sz

// Put a loaded MMIO value into the destination register (x86 merge rules)
let hvMmioReadComplete (v: KPtr) (d: int) (value: int64) =
    let kind = (d >>> 24) &&& 15
    let sz = (d >>> 8) &&& 15
    let reg = d &&& 15
    let opsz = (d >>> 28) &&& 15
    let old = hvGpr v reg
    let x = value &&& hvSizeMask sz
    let nv =
        if kind = 2 then (if opsz = 2 then (old &&& ~~~0xFFFFL) ||| x else x)
        elif kind = 3 then (old &&& ~~~0xFF00L) ||| (x <<< 8)
        elif sz = 4 || sz = 8 then x
        else (old &&& ~~~(hvSizeMask sz)) ||| x
    hvSetGpr v reg nv
