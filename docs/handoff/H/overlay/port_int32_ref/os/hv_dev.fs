[<AutoOpen>]
module HvDev

// ============================================================================
// VMM platform devices (track H): emulated inside the VMM proc that owns the
// VM, like an in-kernel irqchip: x2APIC LAPIC per vCPU, IOAPIC, 8254 PIT,
// 8259 PIC (masks only), 16550 UART (COM1), CMOS RTC, plus the guest page
// walker and the MMIO instruction decoder. All state lives in the VM block
// (raw pages owned by the VMM proc); nothing here is global.
//
// int32 port: the VM block, LAPIC pages etc. are KPtr; 64-bit slots hold
// either small ints (hvRdI/hvWrI) or int64 quantities (TSC values, RTEs,
// guest-physical addresses, register images). Guest-physical and
// guest-linear addresses are int64 (they are not host PAddrs).
// ============================================================================

// --- VM block layout (VM_PAGES pages) ---
let VM_PAGES = 16
let VM_VENDOR = 0x000
let VM_RAMHPA = 0x008
let VM_RAMSIZE = 0x010
let VM_NPTROOT = 0x018
let VM_NVCPU = 0x020
let VM_VCPUS = 0x028       // VMM block: 8 x vCPU ring; vCPU copy: the peers' rings
let VM_STATE = 0x070       // 0 run, 1 power off, 2 reboot, 3 crashed
let VM_TSCHZ = 0x078
let VM_BOOTTSC = 0x080
let VM_RING = 0x088        // inbound ring of the VMM proc (backend -> VMM)
let VM_ID = 0x090
let VM_MMIOLOG = 0x098     // count of logged unhandled MMIO accesses
let VM_IOLOG = 0x0A0
let VM_MSRLOG = 0x0A8
let VM_INPUT = 0x0B0       // scripted serial input: host address
let VM_INPUTLEN = 0x0B8
let VM_INPUTPOS = 0x0C0
let VM_INPUTNEXT = 0x0C8   // TSC when the next input byte may be offered
let VM_FLAGS = 0x0D0       // bit 0: verbose exits, bit 1: prompt seen (feed input)
let VM_PICMASK = 0x0D8     // 2 bytes: master, slave IMR
let VM_CMOSIDX = 0x0E0
let VM_KBDCMD = 0x0E8
let VM_LINELEN = 0x0F0
let VM_GUESTHZ = 0x0F8
let VM_UART = 0x100        // 16550 (0x80 bytes)
let VM_PIT = 0x180         // 3 channels x 0x40 = 0xC0, + 0x61 at +0xC0
let VM_IOAPIC = 0x280      // id, sel, then 24 RTEs at +0x20, pin levels at +0x10
let VM_LAPIC = 0x400       // 8 x 0x200
let VM_VIRTIO = 0x1400     // 8 x 0x200 (hv_vmm.fs)
let VM_LINE = 0x2800       // console line buffer (256)
let VM_MARK = 0x2900       // marker matching state
let VM_IMM = 0x2A00        // decoded MMIO immediate
let VM_BOOTS = 0x2B00      // guest boots so far (reboot count + 1)
let VM_ROLE = 0x2B10       // 0: the VMM proc's VM block; 1: a vCPU proc's private copy
let VM_STOPPING = 0x2B18

// Ring messages between the VMM proc and its vCPU procs. Each vCPU proc has
// a down ring (VMM -> vCPU) and an up ring (vCPU -> VMM); every ring has one
// writer and one reader. A value >= 0x100000 is a msgAlloc handle (a device
// access request going up, the same handle coming back down as its reply).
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

let LAPIC_SIZE = 0x200
let IOAPIC_PINS = 24
let UART_IRQ = 4
let PIT_HZ = 1193182

let vmVcpu (vm: KPtr) (i: int) : int = hvRdI vm (VM_VCPUS + i * 8)
let vmLapic (vm: KPtr) (i: int) : KPtr = kAdd vm (VM_LAPIC + i * LAPIC_SIZE)
let vmHz (vm: KPtr) : int64 = kRd64 vm VM_TSCHZ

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
    kWr64 b o (kRd64 b o ||| (1L <<< (v &&& 63)))
let bm256Clr (b: KPtr) (v: int) =
    let o = (v >>> 6) * 8
    kWr64 b o (kRd64 b o &&& ~~~(1L <<< (v &&& 63)))
let bm256Test (b: KPtr) (v: int) : int = int ((kRd64 b ((v >>> 6) * 8) >>> (v &&& 63)) &&& 1L)

// Highest set bit index, -1 if none
let bm256High (b: KPtr) : int =
    let mutable r = -1
    let mutable w = 3
    while w >= 0 && r < 0 do
        let x = kRd64 b (w * 8)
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

let vLapicLvt (la: KPtr) (i: int) : KPtr = kAdd la (LA_LVT + i * 8)
let vLapicLvtGet (la: KPtr) (i: int) : int = hvRdI la (LA_LVT + i * 8)

// The VMM's APIC timer runs at 1 GHz / divider in TSC ticks: TSC Hz / 1e9
// per bus tick is not integral, so convert through ns.
let vLapicDivider (la: KPtr) : int =
    let d = hvRdI la LA_TDCR
    let code = (d &&& 3) ||| ((d >>> 1) &&& 4)
    if code = 7 then 1 else 2 <<< code

let vLapicReset (la: KPtr) (id: int) (bsp: int) =
    hvZero la LAPIC_SIZE
    hvWrI la LA_ID id
    hvWrI la LA_SVR 0xFF
    hvWrI la LA_LDR (((id >>> 4) <<< 16) ||| (1 <<< (id &&& 15)))
    let mutable i = 0
    while i < 7 do
        hvWrI la (LA_LVT + i * 8) 0x10000
        i <- i + 1
    // x2APIC already enabled (as firmware may leave it), bse 0xFEE00000
    let b = (0xFEEL <<< 20) ||| (1L <<< 11) ||| (1L <<< 10)
    kWr64 la LA_BASE (if bsp = 1 then b ||| (1L <<< 8) else b)

let vLapicEnabled (la: KPtr) = (hvRdI la LA_SVR >>> 8) &&& 1

let vLapicPpr (la: KPtr) =
    let tpr = hvRdI la LA_TPR &&& 0xFF
    let isrv = bm256High (kAdd la LA_ISR)
    let isrc = if isrv < 0 then 0 else isrv &&& 0xF0
    if (tpr &&& 0xF0) >= isrc then tpr else isrc

// Vector to deliver now, or -1
let vLapicPending (la: KPtr) : int =
    let irr = bm256High (kAdd la LA_IRR)
    if irr < 16 then -1
    elif (irr &&& 0xF0) > (vLapicPpr la &&& 0xF0) then irr
    else -1

// Raise a fixed interrupt (level = 1: remember it in TMR for EOI)
let vLapicAccept (la: KPtr) (vector: int) (level: int) =
    if vector >= 16 then
        bm256Set (kAdd la LA_IRR) vector
        if level = 1 then bm256Set (kAdd la LA_TMR) vector
        else bm256Clr (kAdd la LA_TMR) vector

// The CPU took the interrupt: IRR -> ISR
let vLapicAck (la: KPtr) (vector: int) =
    bm256Clr (kAdd la LA_IRR) vector
    bm256Set (kAdd la LA_ISR) vector

// --- Timer ---
let vLapicTimerMode (la: KPtr) = (vLapicLvtGet la LVT_TIMER >>> 17) &&& 3

let vLapicTimerArmCount (vm: KPtr) (la: KPtr) =
    let cnt = kRd64 la LA_TMICT &&& hvM32
    let now = hvTsc ()
    kWr64 la LA_START now
    if cnt = 0L then
        kWr64 la LA_DEADLINE 0L
        kWr64 la LA_PERIOD 0L
    else
        let per = hvNsToTsc vm (cnt * int64 (vLapicDivider la))
        let per2 = if per < 1000L then 1000L else per
        kWr64 la LA_PERIOD per2
        kWr64 la LA_DEADLINE (now + per2)

let vLapicCurrentCount (vm: KPtr) (la: KPtr) : int64 =
    let dl = kRd64 la LA_DEADLINE
    if dl = 0L || vLapicTimerMode la = 2 then 0L
    else
        let now = hvTsc ()
        if now >= dl then 0L
        else
            let ns = hvTscToNs vm (dl - now)
            ns / int64 (vLapicDivider la)

let vLapicSetTscDeadline (la: KPtr) (dl: int64) =
    kWr64 la LA_TSCDL dl
    if vLapicTimerMode la = 2 then kWr64 la LA_DEADLINE dl

// Fire the timer if due. Returns 1 if an interrupt was raised.
let vLapicTimerTick (la: KPtr) (now: int64) : int =
    let dl = kRd64 la LA_DEADLINE
    if dl = 0L || now < dl then 0
    else
        let lvt = vLapicLvtGet la LVT_TIMER
        let mode = (lvt >>> 17) &&& 3
        if mode = 1 then
            let per = kRd64 la LA_PERIOD
            let mutable nd = dl + per
            if nd <= now then nd <- now + per
            kWr64 la LA_DEADLINE nd
        else
            kWr64 la LA_DEADLINE 0L
            if mode = 2 then kWr64 la LA_TSCDL 0L
        if lvt &&& 0x10000 = 0 && vLapicEnabled la = 1 then
            vLapicAccept la (lvt &&& 0xFF) 0
            1
        else 0

// ============================================================================
// IOAPIC (one, 24 pins, MMIO at 0xFEC00000). RTEs are 64-bit (int64).
// ============================================================================

let IOAPIC_GPA = 0xFECL <<< 20

let vIoapicRte (vm: KPtr) (pin: int) : KPtr = kAdd vm (VM_IOAPIC + 0x20 + pin * 8)
let vIoapicLevels (vm: KPtr) : int = hvRdI vm (VM_IOAPIC + 0x10)
let vIoapicSetLevels (vm: KPtr) (x: int) = hvWrI vm (VM_IOAPIC + 0x10) x

let vIoapicReset (vm: KPtr) =
    hvZero (kAdd vm VM_IOAPIC) 0x180
    let mutable i = 0
    while i < IOAPIC_PINS do
        kWr64 (vIoapicRte vm i) 0 0x10000L
        i <- i + 1

// Destination vCPU of an RTE: physical mode = APIC ID; logical (x2APIC
// cluster) = first vCPU whose LDR matches.
let vIoapicDest (vm: KPtr) (rte: int64) : int =
    let dest = int ((rte >>> 56) &&& 0xFFL)
    let n = hvRdI vm VM_NVCPU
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

let vIoapicDeliver (vm: KPtr) (pin: int) =
    let a = vIoapicRte vm pin
    let rte = kRd64 a 0
    let level = int ((rte >>> 15) &&& 1L)
    // the LAPICs live in the vCPU procs: a message to the destination's ring
    let r = vmVcpu vm (vIoapicDest vm rte)
    if r <> 0 then
        let _ = ringTryWriteWake r (HVM_IRQ ||| int (rte &&& 0xFFL) ||| (level <<< 8))
        ()
    if level = 1 then kWr64 a 0 (rte ||| (1L <<< 14))   // remote IRR

// Set a pin's input level. Edge pins fire on 0 -> 1.
let vIoapicSetIrq (vm: KPtr) (pin: int) (lvl: int) =
    let lw = vIoapicLevels vm
    let old = (lw >>> pin) &&& 1
    if lvl = 1 then vIoapicSetLevels vm (lw ||| (1 <<< pin))
    else vIoapicSetLevels vm (lw &&& ~~~(1 <<< pin))
    let rte = kRd64 (vIoapicRte vm pin) 0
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
        let rte = kRd64 a 0
        if int (rte &&& 0xFFL) = vector && rte &&& (1L <<< 14) <> 0L then
            kWr64 a 0 (rte &&& ~~~(1L <<< 14))
            if (vIoapicLevels vm >>> i) &&& 1 = 1 && rte &&& 0x10000L = 0L then
                vIoapicDeliver vm i
        i <- i + 1

let vLapicEoi (vm: KPtr) (la: KPtr) =
    let v = bm256High (kAdd la LA_ISR)
    if v >= 0 then
        bm256Clr (kAdd la LA_ISR) v
        if bm256Test (kAdd la LA_TMR) v = 1 then
            bm256Clr (kAdd la LA_TMR) v
            if hvRdI vm VM_ROLE = 1 then
                let _ = ringTryWriteWake (hvRdI vm VM_RING) (HVM_EOI ||| v)
                ()
            else vIoapicEoi vm v

// MMIO register window: 32-bit values (int64, zero-extended)
let vIoapicRead (vm: KPtr) (off: int) : int64 =
    let b = kAdd vm VM_IOAPIC
    if off = 0 then kRd64 b 8
    elif off = 0x10 then
        let sel = hvRdI b 8 &&& 0xFF
        if sel = 0 then kRd64 b 0
        elif sel = 1 then 0x00170011L
        elif sel = 2 then 0L
        elif sel >= 0x10 && sel < 0x10 + IOAPIC_PINS * 2 then
            let rte = kRd64 (vIoapicRte vm ((sel - 0x10) / 2)) 0
            if sel &&& 1 = 0 then rte &&& hvM32 else (rte >>> 32) &&& hvM32
        else 0L
    else 0L

let vIoapicWrite (vm: KPtr) (off: int) (value: int64) =
    let b = kAdd vm VM_IOAPIC
    if off = 0 then kWr64 b 8 (value &&& 0xFFL)
    elif off = 0x10 then
        let sel = hvRdI b 8 &&& 0xFF
        if sel = 0 then kWr64 b 0 (value &&& (15L <<< 24))
        elif sel >= 0x10 && sel < 0x10 + IOAPIC_PINS * 2 then
            let pin = (sel - 0x10) / 2
            let a = vIoapicRte vm pin
            let rte = kRd64 a 0
            let v32 = value &&& hvM32
            let ro = (1L <<< 14) ||| (1L <<< 12)
            let nr =
                if sel &&& 1 = 0 then
                    // delivery status / remote IRR are read-only
                    (rte &&& ((hvM32 <<< 32) ||| ro)) ||| (v32 &&& ~~~ro)
                else (rte &&& hvM32) ||| (v32 <<< 32)
            kWr64 a 0 nr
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

let vPitCh (vm: KPtr) (c: int) : KPtr = kAdd vm (VM_PIT + c * 0x40)
let vPitPort61 (vm: KPtr) : KPtr = kAdd vm (VM_PIT + 0xC0)

let vPitReset (vm: KPtr) =
    hvZero (kAdd vm VM_PIT) 0x100
    let mutable c = 0
    while c < 3 do
        hvWrI (vPitCh vm c) 40 (-1)
        hvWrI (vPitCh vm c) 16 0x10000
        c <- c + 1

let vPitReload (ch: KPtr) : int =
    let r = hvRdI ch 16
    if r = 0 then 0x10000 else r

// PIT ticks elapsed since the channel was (re)loaded
let vPitElapsed (vm: KPtr) (ch: KPtr) : int64 =
    let d = hvTsc () - kRd64 ch 24
    let hz = vmHz vm
    let pit = int64 PIT_HZ
    (d / hz) * pit + ((d % hz) * pit) / hz

let vPitCount (vm: KPtr) (ch: KPtr) : int =
    let r = int64 (vPitReload ch)
    let e = vPitElapsed vm ch
    let mode = hvRdI ch 0
    if mode = 0 || mode = 1 || mode = 4 || mode = 5 then
        int (if e >= r then (0x10000L - ((e - r) % 0x10000L)) &&& 0xFFFFL else r - e)
    else int (r - (e % r))

let vPitOut (vm: KPtr) (ch: KPtr) : int =
    let mode = hvRdI ch 0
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
    let now = hvTsc ()
    kWr64 ch 24 now
    if c = 0 then kWr64 ch 48 (now + vPitTscOf vm (vPitReload ch))

// Channel 0 -> IRQ 0 (IOAPIC pin 2, the ISA override). Returns 1 if fired.
let vPitTick (vm: KPtr) (now: int64) : int =
    let ch = vPitCh vm 0
    let nx = kRd64 ch 48
    if nx = 0L || now < nx then 0
    else
        let mode = hvRdI ch 0
        if mode = 2 || mode = 3 then
            let per = vPitTscOf vm (vPitReload ch)
            let mutable n2 = nx + per
            if n2 <= now then n2 <- now + per
            kWr64 ch 48 n2
        else kWr64 ch 48 0L
        vIoapicPulse vm 2
        1

let vPitRead (vm: KPtr) (port: int) : int =
    if port = 0x61 then
        let p = hvRdI (vPitPort61 vm) 0 &&& 0x0F
        let out2 = vPitOut vm (vPitCh vm 2)
        p ||| (out2 <<< 5)
    elif port >= 0x40 && port <= 0x42 then
        let ch = vPitCh vm (port - 0x40)
        let latched = hvRdI ch 40
        let v = if latched >= 0 then latched else vPitCount vm ch
        let acc = hvRdI ch 8
        let ph = (hvRdI ch 32 >>> 8) &&& 1
        if acc = 1 then
            hvWrI ch 40 (-1)
            v &&& 0xFF
        elif acc = 2 then
            hvWrI ch 40 (-1)
            (v >>> 8) &&& 0xFF
        else
            if ph = 0 then
                hvWrI ch 32 (hvRdI ch 32 ||| 256)
                v &&& 0xFF
            else
                hvWrI ch 32 (hvRdI ch 32 &&& 0xFF)
                hvWrI ch 40 (-1)
                (v >>> 8) &&& 0xFF
    else 0xFF

let vPitWrite (vm: KPtr) (port: int) (value: int) =
    let v = value &&& 0xFF
    if port = 0x61 then hvWrI (vPitPort61 vm) 0 (v &&& 0x0F)
    elif port = 0x43 then
        let c = (v >>> 6) &&& 3
        if c < 3 then
            let ch = vPitCh vm c
            let acc = (v >>> 4) &&& 3
            if acc = 0 then hvWrI ch 40 (vPitCount vm ch)
            else
                let m = (v >>> 1) &&& 7
                hvWrI ch 0 (if m >= 6 then m - 4 else m)
                hvWrI ch 8 acc
                hvWrI ch 32 0
                hvWrI ch 40 (-1)
                if c = 0 then kWr64 ch 48 0L
    elif port >= 0x40 && port <= 0x42 then
        let c = port - 0x40
        let ch = vPitCh vm c
        let acc = hvRdI ch 8
        if acc = 1 then
            hvWrI ch 16 v
            vPitStart vm c
        elif acc = 2 then
            hvWrI ch 16 (v <<< 8)
            vPitStart vm c
        else
            let ph = hvRdI ch 32 &&& 1
            if ph = 0 then
                hvWrI ch 16 v
                hvWrI ch 32 (hvRdI ch 32 ||| 1)
            else
                hvWrI ch 16 ((hvRdI ch 16 &&& 0xFF) ||| (v <<< 8))
                hvWrI ch 32 (hvRdI ch 32 &&& ~~~1)
                vPitStart vm c

// ============================================================================
// 16550A UART (COM1, IRQ 4): +0 IER +8 LCR +16 MCR +24 SCR +32 DLL +40 DLM
//   +48 FCR +56 THRE pending +64 RX byte (-1 none) +72 IRQ line level
// ============================================================================

let vUartReset (vm: KPtr) =
    let u = kAdd vm VM_UART
    hvZero u 0x80
    hvWrI u 64 (-1)
    hvWrI u 32 12

let vUartIir (vm: KPtr) : int =
    let u = kAdd vm VM_UART
    let ier = hvRdI u 0
    let fifo = if hvRdI u 48 &&& 1 <> 0 then 0xC0 else 0
    if ier &&& 1 <> 0 && hvRdI u 64 >= 0 then 0x04 ||| fifo
    elif ier &&& 2 <> 0 && hvRdI u 56 = 1 then 0x02 ||| fifo
    else 0x01 ||| fifo

// Recompute the IRQ line (gated by OUT2) and edge it into the IOAPIC.
let vUartUpdateIrq (vm: KPtr) =
    let u = kAdd vm VM_UART
    let lvl = if vUartIir vm &&& 1 = 0 && hvRdI u 16 &&& 8 <> 0 then 1 else 0
    if lvl <> hvRdI u 72 then
        hvWrI u 72 lvl
        vIoapicSetIrq vm UART_IRQ lvl

// Offer one received byte. Returns 0 if the holding register is full.
let vUartRx (vm: KPtr) (b: int) : int =
    let u = kAdd vm VM_UART
    if hvRdI u 64 >= 0 then 0
    else
        hvWrI u 64 (b &&& 0xFF)
        vUartUpdateIrq vm
        1

// Guest console output: whole lines go to our log as "[G<id>] ...".
let hvConsoleLineFlush (vm: KPtr) =
    let n = hvRdI vm VM_LINELEN
    if n > 0 then
        putcLineAcquire ()
        putc 91
        putc 71
        putd (hvRdI vm VM_ID)
        putc 93
        putc 32
        let mutable i = 0
        while i < n do
            let c = kRd8 vm (VM_LINE + i)
            if c >= 32 && c < 127 then putc c else putc 46
            i <- i + 1
        putc 13
        putc 10
        putcLineRelease ()
        hvWrI vm VM_LINELEN 0

let hvConsoleOut (vm: KPtr) (c: int) =
    let b = c &&& 0xFF
    if b = 10 then hvConsoleLineFlush vm
    elif b = 13 then ()
    else
        let n = hvRdI vm VM_LINELEN
        // a shell prompt ("# " / "$ ") opens the scripted-input gate (VM_FLAGS bit 1)
        if b = 32 && n > 0 then
            let p = kRd8 vm (VM_LINE + n - 1)
            if p = 35 || p = 36 then hvWrI vm VM_FLAGS (hvRdI vm VM_FLAGS ||| 2)
        if n < 240 then
            kWr8 vm (VM_LINE + n) b
            hvWrI vm VM_LINELEN (n + 1)
        else
            hvConsoleLineFlush vm
            kWr8 vm VM_LINE b
            hvWrI vm VM_LINELEN 1

let vUartRead (vm: KPtr) (off: int) : int =
    let u = kAdd vm VM_UART
    let dlab = (hvRdI u 8 >>> 7) &&& 1
    if off = 0 then
        if dlab = 1 then hvRdI u 32
        else
            let r = hvRdI u 64
            hvWrI u 64 (-1)
            vUartUpdateIrq vm
            if r < 0 then 0 else r
    elif off = 1 then (if dlab = 1 then hvRdI u 40 else hvRdI u 0)
    elif off = 2 then
        let iir = vUartIir vm
        if iir &&& 0x0F = 0x02 then
            hvWrI u 56 0
            vUartUpdateIrq vm
        iir
    elif off = 3 then hvRdI u 8
    elif off = 4 then hvRdI u 16
    elif off = 5 then
        let dr = if hvRdI u 64 >= 0 then 1 else 0
        0x60 ||| dr
    elif off = 6 then
        let mcr = hvRdI u 16
        if mcr &&& 0x10 <> 0 then
            // loopback: DTR->DSR, RTS->CTS, OUT1->RI, OUT2->DCD
            ((mcr &&& 1) <<< 5) ||| ((mcr &&& 2) <<< 3) ||| ((mcr &&& 4) <<< 4) ||| ((mcr &&& 8) <<< 4)
        else 0xB0                                     // DCD, DSR, CTS
    else hvRdI u 24

let vUartWrite (vm: KPtr) (off: int) (value: int) =
    let u = kAdd vm VM_UART
    let v = value &&& 0xFF
    let dlab = (hvRdI u 8 >>> 7) &&& 1
    if off = 0 then
        if dlab = 1 then hvWrI u 32 v
        else
            if hvRdI u 16 &&& 0x10 <> 0 then
                if hvRdI u 64 < 0 then hvWrI u 64 v
            else hvConsoleOut vm v
            hvWrI u 56 1
            vUartUpdateIrq vm
    elif off = 1 then
        if dlab = 1 then hvWrI u 40 v
        else
            let old = hvRdI u 0
            hvWrI u 0 (v &&& 0x0F)
            // enabling THRE interrupts with an empty THR raises it
            if v &&& 2 <> 0 && old &&& 2 = 0 then hvWrI u 56 1
            vUartUpdateIrq vm
    elif off = 2 then hvWrI u 48 v
    elif off = 3 then hvWrI u 8 v
    elif off = 4 then
        hvWrI u 16 (v &&& 0x1F)
        vUartUpdateIrq vm
    elif off = 7 then hvWrI u 24 v
    else ()

// ============================================================================
// CMOS RTC (index 0x70, data 0x71): a fixed wall clock + elapsed time
// ============================================================================

let hvBcd (x: int) = ((x / 10) <<< 4) ||| (x % 10)

// 2026-12-14 00:00:00 UTC + guest uptime
let HV_EPOCH = 1797206400L

let vCmosRead (vm: KPtr) : int =
    let idx = hvRdI vm VM_CMOSIDX &&& 0x7F
    let up = hvTscToNs vm (hvTsc () - kRd64 vm VM_BOOTTSC) / 1000000000L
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

// Guest RAM: host physical base (PAddr, identity-mapped) and size in bytes
let vmRamSize (vm: KPtr) : int64 = kRd64 vm VM_RAMSIZE
let vmRamHost (vm: KPtr) : KPtr = kvaOfPaddr (paddrOf (kRd64 vm VM_RAMHPA))

// Host address of guest-physical gpa, or kptrNull when not RAM.
let hvGpaHost (vm: KPtr) (gpa: int64) : KPtr =
    if gpa >= 0L && gpa < vmRamSize vm then kAddL (vmRamHost vm) gpa else kptrNull

let hvGpaMask = (1L <<< 52) - 4096L

// Guest linear -> guest physical via the guest's page tables (4-level,
// 2 MiB and 1 GiB leaves). -1 if not mapped or paging tables are not RAM.
let hvGvaToGpa (vm: KPtr) (v: KPtr) (gva: int64) : int64 =
    if hvCr0 v &&& (1L <<< 31) = 0L then gva &&& hvM32
    elif hvEfer v &&& (1L <<< 10) = 0L then
        // 32-bit paging (PAE or not) is only used by real-mode/AP trampolines
        // that run identity mapped here
        gva &&& hvM32
    else
        let mutable table = hvCr3 v &&& hvGpaMask
        let mutable level = 3
        let mutable result = -2L
        while result = -2L do
            let idx = int ((gva >>> (12 + 9 * level)) &&& 511L)
            let h = hvGpaHost vm (table + int64 (idx * 8))
            if hvNull h then result <- -1L
            else
                let e = kRd64 h 0
                let pa = e &&& hvGpaMask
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
        if hvNull h then -1 else kRd8 h 0

// ============================================================================
// MMIO instruction decoder: the few forms Linux readX/writeX compile to.
// Returns packed: reg | size << 8 | isWrite << 12 | len << 16 | opsize << 20
// | kind << 24 (kind 0 = reg move, 1 = imm store (value in VM_IMM),
//  2 = movzx load, 3 = byte high-reg (AH..BH)), or -1. Fits in 28 bits, so
// a decoded form is never negative.
// ============================================================================

let hvPack (r: int) (sz: int) (w: int) (len: int) (kind: int) =
    r ||| (sz <<< 8) ||| (w <<< 12) ||| (len <<< 16) ||| (kind <<< 24)
let hvPackZx (r: int) (sz: int) (len: int) (opSize: int) =
    hvPack r sz 0 len 2 ||| (opSize <<< 20)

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
        if opSize = 8 && imm &&& (1L <<< 31) <> 0L then imm <- imm ||| (hvM32 <<< 32)
        kWr64 vm VM_IMM imm
        pos <- pos + isz
        hvPack 0 opSize 1 pos 1
    elif twoByte = 0 && op = 0xC6 then
        kWr64 vm VM_IMM (int64 (hvGuestByte vm v (rip + int64 pos) &&& 0xFF))
        pos <- pos + 1
        hvPack 0 1 1 pos 1
    elif twoByte = 1 && op = 0xB6 then hvPackZx reg 1 pos opSize
    elif twoByte = 1 && op = 0xB7 then hvPackZx reg 2 pos opSize
    else -1

let hvSizeMask (sz: int) : int64 =
    if sz = 1 then 0xFFL elif sz = 2 then 0xFFFFL elif sz = 4 then hvM32 else -1L

// Value a decoded MMIO write stores
let hvMmioWriteValue (vm: KPtr) (v: KPtr) (d: int) : int64 =
    let kind = (d >>> 24) &&& 15
    let sz = (d >>> 8) &&& 15
    let reg = d &&& 15
    if kind = 1 then kRd64 vm VM_IMM &&& hvSizeMask sz
    elif kind = 3 then (hvGpr v reg >>> 8) &&& 0xFFL
    else hvGpr v reg &&& hvSizeMask sz

// Put a loaded MMIO value into the destination register (x86 merge rules)
let hvMmioReadComplete (v: KPtr) (d: int) (value: int64) =
    let kind = (d >>> 24) &&& 15
    let sz = (d >>> 8) &&& 15
    let reg = d &&& 15
    let opsz = (d >>> 20) &&& 15
    let old = hvGpr v reg
    let x = value &&& hvSizeMask sz
    let nv =
        if kind = 2 then (if opsz = 2 then (old &&& ~~~0xFFFFL) ||| x else x)
        elif kind = 3 then (old &&& ~~~0xFF00L) ||| (x <<< 8)
        elif sz = 4 || sz = 8 then x
        else (old &&& ~~~(hvSizeMask sz)) ||| x
    hvSetGpr v reg nv
