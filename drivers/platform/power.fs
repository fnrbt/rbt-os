module PowerS3

// Fixed RTC wake on the early BSP, before the ACPI service owns the SCI.
let private rtcSeconds = 0<regoff>
let private rtcAlarmSec = 1<regoff>
let private rtcAlarmMin = 3<regoff>
let private rtcAlarmHour = 5<regoff>
let private rtcA = 0xA<regoff>
let private rtcB = 0xB<regoff>
let private rtcC = 0xC<regoff>
let private alarmEnable = 0x20
let private alarmIrqFlags = 0xA0 // IRQF | AF in register C (read-to-clear)
let private rtcEvent = 1 <<< 10  // RTC_EN / write-one-to-clear RTC_STS
let private masked = 1 <<< 16

// The BSP is the only CMOS user here. Leave NMIs enabled.
let private cmosRead (cmos: IoPort) (reg: int<regoff>) =
    ioWr8 cmos 0<regoff> (int reg)
    ioRd8 cmos 1<regoff>

let private cmosWrite (cmos: IoPort) (reg: int<regoff>) (value: int) =
    ioWr8 cmos 0<regoff> (int reg)
    ioWr8 cmos 1<regoff> value

let private readSeconds (cmos: IoPort) (control: int) =
    let until = deadlineInMs 20L<ms>
    let mutable seconds = -1
    while seconds < 0 && not (deadlinePassed until) do
        if cmosRead cmos rtcA &&& 0x80 = 0 then
            let first = cmosRead cmos rtcSeconds
            if cmosRead cmos rtcA &&& 0x80 = 0 && first = cmosRead cmos rtcSeconds then
                let s = if control &&& 4 <> 0 then first else (first >>> 4) * 10 + (first &&& 15)
                if s < 60 && (control &&& 4 <> 0 || first &&& 15 < 10) then seconds <- s
        if seconds < 0 then cpuRelax ()
    seconds

[<Struct>]
type private RtcAlarm = {
    Control: int
    Enable: int
    Seconds: int
    OldSec: int
    OldMin: int
    OldHour: int
}

let private saveAlarm (cmos: IoPort) (pm: IoPort) (enOff: int<regoff>) =
    let control = cmosRead cmos rtcB
    { Control = control; Enable = ioRd16 pm enOff; Seconds = readSeconds cmos control
      OldSec = cmosRead cmos rtcAlarmSec; OldMin = cmosRead cmos rtcAlarmMin; OldHour = cmosRead cmos rtcAlarmHour }

let private alarmAvailable (saved: RtcAlarm) =
    saved.Enable &&& rtcEvent = 0 && saved.Control &&& (0x80 ||| alarmEnable) = 0 && saved.Seconds >= 0

let private armAlarm (cmos: IoPort) (pm: IoPort) (enOff: int<regoff>) (saved: RtcAlarm) (enable: int) (seconds: int) =
    let sec = (saved.Seconds + seconds) % 60
    let alarm = if saved.Control &&& 4 <> 0 then sec else ((sec / 10) <<< 4) ||| (sec % 10)
    cmosWrite cmos rtcAlarmSec alarm
    // Wildcard minutes and hours, including at a minute/hour rollover.
    cmosWrite cmos rtcAlarmMin 0xC0
    cmosWrite cmos rtcAlarmHour 0xC0
    cmosRead cmos rtcC |> ignore
    ioWr16 pm 0<regoff> rtcEvent
    cmosWrite cmos rtcB (saved.Control ||| alarmEnable)
    ioWr16 pm enOff (enable ||| rtcEvent)

let private restoreAlarm (cmos: IoPort) (pm: IoPort) (enOff: int<regoff>) (saved: RtcAlarm) =
    ioWr16 pm enOff saved.Enable
    cmosWrite cmos rtcB saved.Control
    cmosWrite cmos rtcAlarmSec saved.OldSec
    cmosWrite cmos rtcAlarmMin saved.OldMin
    cmosWrite cmos rtcAlarmHour saved.OldHour
    ioWr16 pm 0<regoff> rtcEvent
    ioRd16 pm 0<regoff> &&& rtcEvent = 0 && ioRd16 pm enOff = saved.Enable &&
    cmosRead cmos rtcB = saved.Control && cmosRead cmos rtcAlarmSec = saved.OldSec &&
    cmosRead cmos rtcAlarmMin = saved.OldMin && cmosRead cmos rtcAlarmHour = saved.OldHour

// S0/C1 leg: the SCI, not IRQ8 or a polled deadline, must bring the halted
// CPU back. No ACPI sleep-state write.
let private logCycle (cycle: int) =
    putS "[PWR] rtc cycle="
    putd cycle

// Early boot has no scheduler yet. STI/HLT/CLI makes the final check
// atomic with sleeping, and returns with the caller's IRQ lock held.
let private bootHalt () = stubInstall "power-idle" [| 0xFBuy; 0xF4uy; 0xFAuy; 0xC3uy |] []

let private wakeCycle (halt: CodePtr) (wait: IrqWait) (pin: int<regoff>) (redir: int)
                      (cmos: IoPort) (pm: IoPort) (enOff: int<regoff>) (cycle: int) (delay: int64<ms>) =
    let saved = saveAlarm cmos pm enOff
    if not (alarmAvailable saved) then
        logCycle cycle; putS " failed: RTC unavailable or busy\n"
        false
    else
        let irqBefore = irqWaitCount wait
        let watchdog = kRd64 procTimerCounter 0<bytes>
        let lvt = regRd32 lapicMmio 0x320<regoff>
        let start = nowUs ()
        let limit = delay + 2500L<ms>
        let deadline = deadlineInMs limit
        procTimerArm (int64 (msToUs limit) * int64 tscPerUs * 1L<tsc>)
        armAlarm cmos pm enOff saved saved.Enable (int (delay / 1000L<ms>))
        ioapicWriteReg pin redir
        logCycle cycle; putS " armed delay_ms="; putd (int delay); nl ()
        logCycle cycle; putS " idle S0/C1\n"
        // IF is still clear. STI's interrupt shadow makes HLT atomic with
        // enabling interrupts; CLI after wake keeps teardown atomic too.
        callCode0 halt |> ignore
        while irqWaitCount wait = irqBefore && kRd64 procTimerCounter 0<bytes> = watchdog &&
              not (deadlinePassed deadline) do
            callCode0 halt |> ignore
        let elapsed = usToMsFloor (nowUs () - start)
        let irqs = irqWaitCount wait - irqBefore
        let watchdogFired = kRd64 procTimerCounter 0<bytes> <> watchdog
        let pmAlarm = ioRd16 pm 0<regoff> &&& rtcEvent <> 0
        let cmosAlarm = cmosRead cmos rtcC &&& alarmIrqFlags = alarmIrqFlags

        ioapicWriteReg pin (redir ||| masked)
        procTimerStop ()
        regWr32 lapicMmio 0x320<regoff> lvt
        let cleared = restoreAlarm cmos pm enOff saved

        let woke = irqs = 1 && not watchdogFired && pmAlarm && cmosAlarm
        if woke && cleared then AcpiSvc.recordRtcWake false
        logCycle cycle; putS (if woke then " wake" else " failed wake")
        putS " sci="; putd irqs
        putS " pm1_rtc="; putd (if pmAlarm then 1 else 0)
        putS " cmos_alarm="; putd (if cmosAlarm then 1 else 0)
        putS " elapsed_ms="; putd (int elapsed); nl ()
        logCycle cycle; putS (if cleared then " disarmed\n" else " failed: alarm still enabled or pending\n")
        woke && cleared

let private runWake (cmos: IoPort) (pm: IoPort) (enOff: int<regoff>) (sci: int) =
    let gsi = if sci < 16 then acpiIsoGsi.[sci] else sci
    let iso = if sci < 16 then acpiIsoFlags.[sci] else 0
    let idx = gsi - acpiIoapicGsiBase
    let io = ioapicBaseM ()
    if io = mmioOf 0L || idx < 0 || idx > ioapicMaxRedir then
        putS "[PWR] rtc unsupported: SCI is not on the IOAPIC\n"
    else
        acpiEnterAcpiMode ()
        if ioRd16 (ioPortOf acpiPm1aCnt) 0<regoff> &&& 1 = 0 then
            putS "[PWR] rtc unsupported: ACPI mode unavailable\n"
        else
            let wait = irqWaitAlloc ()
            let halt = bootHalt ()
            let pin = 0x10<regoff> + idx * 2<regoff>
            // ACPI SCI uses active-low, level unless the MADT says otherwise.
            let polarity = if iso &&& 3 = 1 then 0 else 1 <<< 13
            let trigger = if (iso >>> 2) &&& 3 = 1 then 0 else 1 <<< 15
            let redir = int (irqWaitVector wait) ||| polarity ||| trigger
            irqWaitMaskIoapic wait io (ioapicLock ()) pin (redir ||| masked)
            let enableIrqs = irqSaveDisable ()
            let before = ioapicReadReg pin
            let dest = ioapicReadReg (pin + 1<regoff>)
            ioapicWriteReg pin (redir ||| masked)
            ioapicWriteReg (pin + 1<regoff>) (rtLapicId () <<< 24)
            if wakeCycle halt wait pin redir cmos pm enOff 1 2000L<ms> then
                wakeCycle halt wait pin redir cmos pm enOff 2 2000L<ms> |> ignore
            ioapicWriteReg (pin + 1<regoff>) dest
            ioapicWriteReg pin before
            irqRestore enableIrqs
            irqWaitFree wait true |> ignore
            stubFree halt

let private fixedRtcPm1 (fadt: PAddr) (pm1a: int) (bootArch: int) =
    if fadt = acpiNone || pm1a = 0 then None
    else
        let f = kvaOfPaddr fadt
        let length = kRd32 f 4<bytes> * 1<bytes>
        let flags = if length >= 116<bytes> then kRd32 f 112<bytes> else 0
        // FIX_RTC and HW_REDUCED_ACPI exclude the PM1 fixed RTC path;
        // IAPC_BOOT_ARCH may additionally mark CMOS itself absent.
        if length < 116<bytes> || flags &&& ((1 <<< 6) ||| (1 <<< 20)) <> 0 ||
           (bootArch >= 0 && bootArch &&& (1 <<< 5) <> 0) then None
        else
            let pm = AcpiSvc.fadtIoAddr f 56<bytes> 148<bytes>
            if pm = ioPortOf 0 || int pm > 0xFFFC || kRd8 f 88<bytes> <> 4 then None
            else Some (pm, kRd16 f 46<bytes>)

let bootWakeTest (cmos: IoPort) =
    if fwcfgFind "opt/fsc/rtc-wake" <> 0 then
        match fixedRtcPm1 acpiFadt acpiPm1aCnt acpiBootArch with
        | Some (pm, sci) -> runWake cmos pm 2<regoff> sci
        | None -> putS "[PWR] rtc unsupported: no fixed RTC/PM1 I/O block\n"

let private s3WakeStatus = 1 <<< 15
let private s3SleepEnable = 1 <<< 13
let private pm1SleepMask = 0x3C00
let private pm1EnableOff = 2<regoff>

let private wakingFacs (fadt: PAddr) =
    let f = kvaOfPaddr fadt
    let ext = if kRd32 f 4<bytes> >= 140 then kRd64 f 132<bytes> else 0L
    let phys = paddrOf (if ext <> 0L then ext else u32ToI64 (kRd32 f 36<bytes>))
    if phys = acpiNone then kptrNull
    else
        let facs = kvaOfPaddr phys
        if kRd32 facs 0<bytes> = 0x53434146 && kRd32 facs 4<bytes> >= 64 then facs
        else kptrNull

// RDI = context, RSI = PM1a control port, RDX = command. A normal OUT
// return yields zero; only the FACS entry can yield one.
let private s3Enter =
    cpuSleepCode [| 0x0Fuy; 0x09uy                                 // wbinvd
                    0x89uy; 0xD0uy; 0x89uy; 0xF2uy; 0x66uy; 0xEFuy // mov eax,edx; mov edx,esi; out dx,ax
                    0x31uy; 0xC0uy |]                              // xor eax,eax

// QEMU resets PCI BARs and command on S3 wake. These Q35 lanes only
// have root-bus type-0 functions. Restore assignments before drivers
// access their registers; the quiesced AHCI owner's bus master stays off.
let private pciSaveStride = 40<bytes>

let private s3SavePci (devices: Bdf[]) (state: KPtr) =
    for i in 0 .. devices.Length - 1 do
        let b = devices.[i]
        let slot = kAdd state (i * pciSaveStride)
        kWr32 slot 0<bytes> (pciRd16 b 4<regoff>)
        for bar in 0 .. 5 do
            kWr32 slot (4<bytes> + bar * 4<bytes>) (pciRd32 b (0x10<regoff> + bar * 4<regoff>))
        kWr32 slot 28<bytes> (pciRd32 b 0x30<regoff>)
        kWr32 slot 32<bytes> (pciRd8 b 0x3C<regoff>)
        kWr32 slot 36<bytes> (pciRd32 b 0<regoff>)

let private s3RestorePci (devices: Bdf[]) (state: KPtr) =
    for i in 0 .. devices.Length - 1 do
        let b = devices.[i]
        let slot = kAdd state (i * pciSaveStride)
        if pciRd32 b 0<regoff> <> kRd32 slot 36<bytes> then kernelPanic "S3 PCI function identity changed"
        let command = kRd32 slot 0<bytes>
        let mutable decodeDisabled = false
        // Restore high halves of 64-bit BARs first. Never move a live BAR
        // with address decoding or bus mastering still enabled.
        for bar in 6 .. -1 .. 0 do
            let off = if bar = 6 then 0x30<regoff> else 0x10<regoff> + bar * 4<regoff>
            let value = kRd32 slot (4<bytes> + bar * 4<bytes>)
            if pciRd32 b off <> value then
                if not decodeDisabled then
                    pciWr32 b 4<regoff> 0
                    decodeDisabled <- true
                pciWr32 b off value
                if pciRd32 b off <> value then kernelPanic "S3 PCI BAR restore failed"
        // Zero in the status half avoids acknowledging PCI W1C status.
        if pciRd16 b 4<regoff> <> command then pciWr32 b 4<regoff> command
        let line = kRd32 slot 32<bytes>
        let irq = pciRd32 b 0x3C<regoff>
        if irq &&& 255 <> line then pciWr32 b 0x3C<regoff> ((irq &&& ~~~255) ||| line)

// This session owns the fixed-register blocks exclusively. RTC is its
// only wake source: like ACPICA's legacy sleep path, mask runtime GPEs
// before clearing pending events, then restore their enables before _WAK.
type private S3GpeBank = { Port: IoPort; Enables: int[] }

let private s3GpeBank f legacy gas length =
    let bytes = kRd8 f length
    let port = AcpiSvc.fadtIoAddr f legacy gas
    if bytes <> 0 && (bytes % 2 <> 0 || port = ioPortOf 0 || int port + bytes > 65536) then
        kernelPanic "S3 requires complete I/O GPE banks"
    { Port = port; Enables = Array.zeroCreate (bytes / 2) }

let private s3MaskGpes (bank: S3GpeBank) =
    let n = bank.Enables.Length
    for i = 0 to n - 1 do
        let offset = (n + i) * 1<regoff>
        bank.Enables.[i] <- ioRd8 bank.Port offset
        ioWr8 bank.Port offset 0
    for i = 0 to n - 1 do ioWr8 bank.Port (i * 1<regoff>) 0xFF

let private s3RestoreGpes (bank: S3GpeBank) =
    let n = bank.Enables.Length
    for i = 0 to n - 1 do
        let offset = (n + i) * 1<regoff>
        ioWr8 bank.Port offset bank.Enables.[i]
        if ioRd8 bank.Port offset <> bank.Enables.[i] then kernelPanic "S3 GPE enable restore failed"

[<Struct>]
type private S3Method = { Name: string; Node: int }

let private s3Method (name: string) =
    { Name = name; Node = resolveStrPath (abOfString name) 0 }

let private runSleepMethod (method: S3Method) (state: int64) =
    if method.Node >= 0 then
        evalNode method.Node [| OInt state |] |> ignore
        if aErr <> 0 then kernelPanic method.Name

type S3Session = private {
    Enter: CodePtr
    Context: KPtr
    Trampoline: PAddr
    Facs: KPtr
    Cmos: IoPort
    Serial: IoPort
    Event: IoPort
    Control: IoPort
    SleepType: int
    WorkingType: int
    Gpe0: S3GpeBank
    Gpe1: S3GpeBank
    Devices: Bdf[]
    PciState: KPtr
    PciPages: int
    SavedRegMask: int
    Transition: S3Method
    Prepare: S3Method
    Wake: S3Method
}

let prepareS3Session (session: S3Session) = runSleepMethod session.Transition 3L

let suspendS3Session (session: S3Session) (aps: ApSleepGroup option) =
    runSleepMethod session.Prepare 3L
    AcpiSvc.enteringSleep ()
    // ACPICA hwxfsleep.c/hwsleep.c: _SST is advisory; failures must
    // not abort a transition after driver owners have quiesced.
    AcpiSvc.evalPathInt "\\_SI_._SST" 3 |> ignore
    s3SavePci session.Devices session.PciState
    cpuSleepVector session.Trampoline session.Context
    match aps with
    | Some group -> apSleepPark group
    | None -> ()
    let facs, pm, cnt, cmos = session.Facs, session.Event, session.Control, session.Cmos
    let wakeVector = kRd32 facs 12<bytes>
    let wakeVector64 = kRd64 facs 24<bytes>
    let ospmFlags = kRd32 facs 36<bytes>
    let enabled = irqSaveDisable ()
    let saved = cpuSleepSave ()
    let control = ioRd16 cnt 0<regoff> &&& ~~~s3SleepEnable
    let cmd = (control &&& ~~~pm1SleepMask) ||| (session.SleepType <<< 10)
    let alarm = saveAlarm cmos pm pm1EnableOff
    if not (alarmAvailable alarm) then kernelPanic "S3 RTC unavailable or busy"
    kWr64 facs 24<bytes> 0L
    kWr32 facs 36<bytes> (ospmFlags &&& ~~~1)
    kWr32 facs 12<bytes> (int session.Trampoline)
    ioWr16 pm 0<regoff> s3WakeStatus
    s3MaskGpes session.Gpe0
    s3MaskGpes session.Gpe1
    armAlarm cmos pm pm1EnableOff alarm 0 3
    ioWr16 cnt 0<regoff> cmd
    let tsc = hwReadMsr 0x10
    let resumed = callCode3 session.Enter (int64 session.Context) (int64 cnt) (int64 (cmd ||| s3SleepEnable)) = 1L
    if resumed then
        cpuSleepRestore saved tsc
        uartInitOn session.Serial
        picDisable ()
    let wake = ioRd16 pm 0<regoff> &&& (s3WakeStatus ||| rtcEvent)
    cmosRead cmos rtcC |> ignore
    let cleared = restoreAlarm cmos pm pm1EnableOff alarm
    // Some BIOSes require the S0 sleep type before _WAK. Restore the
    // previous control word when the optional _S0 package is absent.
    let working =
        if session.WorkingType < 0 then control
        else (control &&& ~~~pm1SleepMask) ||| (session.WorkingType <<< 10)
    ioWr16 cnt 0<regoff> working
    kWr32 facs 12<bytes> wakeVector
    kWr64 facs 24<bytes> wakeVector64
    kWr32 facs 36<bytes> ospmFlags
    if not resumed then kernelPanic "S3 entry returned without executing the FACS wake vector"
    if wake <> (s3WakeStatus ||| rtcEvent) || not cleared then kernelPanic "S3 RTC wake status or cleanup failed"
    s3RestorePci session.Devices session.PciState
    match aps with
    | Some group -> apSleepRestart group
    | None -> ()
    irqRestore enabled
    AcpiSvc.evalPathInt "\\_SI_._SST" 2 |> ignore
    s3RestoreGpes session.Gpe0
    s3RestoreGpes session.Gpe1
    runSleepMethod session.Wake 3L
    ioWr16 pm 0<regoff> s3WakeStatus
    AcpiSvc.evalPathInt "\\_SI_._SST" 1 |> ignore
    runSleepMethod session.Transition 0L
    AcpiSvc.recordRtcWake true

// Both S3 qualification modes own COM1 exclusively. The boot probe runs
// before dispatch, the live probe on the coordinator process. Reinstall the
// ISA route after each resume because firmware can reset the IOAPIC.
let private s3UartNonce (serial: IoPort) (irq: IrqWait) (halt: CodePtr) =
    let idx = acpiIsoGsi.[4] - acpiIoapicGsiBase
    if ioapicBaseM () = mmioOf 0L || idx < 0 || idx > ioapicMaxRedir then
        kernelPanic "S3 requires a COM1 IRQ route"
    let pin = 0x10<regoff> + idx * 2<regoff>
    let before = ioapicReadReg pin
    let dest = ioapicReadReg (pin + 1<regoff>)
    let early = halt <> codeOf 0L
    let enabled = early && irqSaveDisable ()
    let lvt = if early then regRd32 lapicMmio 0x320<regoff> else 0
    if ioapicRouteIsa 4 (int (irqWaitVector irq)) (rtLapicId ()) <> 1 then
        kernelPanic "S3 COM1 IRQ routing failed"
    let modem = ioRd8 serial uartMcr
    ioWr8 serial uartMcr (modem ||| 8)
    ioWr8 serial uartIer 1
    let receive = WaitIrq irq
    let limit = deadlineInMs 5000L<ms>
    let mutable value = 0
    let mutable digits = 0
    let mutable doneLine = false
    while not doneLine && not (deadlinePassed limit) do
        if ioRd8 serial uartLsr &&& 1 <> 0 then
            let c = ioRd8 serial uartThr
            if c = 10 then doneLine <- true
            elif c < 48 || c > 57 || digits = 8 then kernelPanic "S3 invalid UART challenge"
            else
                value <- value * 10 + c - 48
                digits <- digits + 1
        elif early then
            while not (irqConsume irq) && not (deadlinePassed limit) do
                procTimerArm (int64 (remainingUs limit) * int64 tscPerUs * 1L<tsc>)
                callCode0 halt |> ignore
        else syncUntil receive limit |> ignore
    ioWr8 serial uartIer 0
    ioWr8 serial uartMcr modem
    ioapicWriteReg pin masked
    ioapicWriteReg (pin + 1<regoff>) dest
    ioapicWriteReg pin before
    if early then
        procTimerStop ()
        regWr32 lapicMmio 0x320<regoff> lvt
        irqRestore enabled
    if not doneLine || digits <> 8 || value < 10000000 then kernelPanic "S3 UART challenge missing"
    value

let private s3Cycle (cycle: int) =
    putS "[S3] cycle="
    putd cycle

let private s3Channel (capacity: int) =
    let struct (ctl, tx, rx) = endpointCreate capacity
    if ctl = 0L<endpointctl> then kernelPanic "S3 endpoint allocation failed"
    struct (tx, rx)

let private s3Reply (port: SendEndpoint) (value: int) =
    if endpointTrySend port value <> 1 then kernelPanic "S3 endpoint send failed"

let private s3Expect (port: RecvEndpoint) (value: int) =
    if syncUntil (endpointRecvEvent port) (deadlineInMs 5000L<ms>) <> value then
        kernelPanic "S3 owner reply missing or out of order"

let private s3KeyboardOwner (wiring: Ps2Wiring, control: RecvEndpoint, reply: SendEndpoint, events: SendEndpoint) =
    let keyboard = ps2Init wiring
    if not (ps2Ready keyboard) then
        kernelPanic "S3 requires an IRQ-driven PS/2 keyboard"
    let mutable active = endpointTrySend reply 1 = 1
    if not active then ps2PowerQuiesce keyboard
    let wake = Choose (endpointRecvEvent control, Wrap (ps2Interrupts keyboard, fun _ -> 0))
    while active do
        ps2Service keyboard events
        let cmd = syncUntil wake deadlineNever
        if cmd = 1 then
            ps2PowerQuiesce keyboard
            if endpointTrySend reply 1 <> 1 then active <- false
            else
                let resume = sync (endpointRecvEvent control) 0
                if resume = ENDPOINT_CLOSED then active <- false
                elif resume = 2 then
                    ps2PowerRestore keyboard
                    active <- endpointTrySend reply 2 = 1
                    if not active then ps2PowerQuiesce keyboard
                else kernelPanic "S3 keyboard expected resume"
        elif cmd = ENDPOINT_CLOSED then
            ps2PowerQuiesce keyboard
            active <- false
        elif cmd <> 0 then kernelPanic "S3 keyboard expected quiesce"

let private s3ReadKey (events: RecvEndpoint) (until: Deadline) =
    let event = endpointRecvEvent events
    let mutable usage = 0
    let mutable pressed = -1
    while pressed < 0 do
        let header = syncUntil event until
        if header < 0 then kernelPanic "S3 PS/2 event missing"
        let struct (frame, value, _, _) = endpointTryRead3 events
        if frame <> 1 then kernelPanic "S3 PS/2 incomplete event"
        if inputKind header = INPUT_KEY then
            usage <- inputCode header
            pressed <- value
    struct (usage, pressed)

let private s3CheckKeyboard (cycle: int) (before: bool) (events: RecvEndpoint) =
    s3Cycle cycle; putS (if before then " pre input ready\n" else " post input ready\n")
    let limit = deadlineInMs 5000L<ms>
    let mutable digits = 0
    let mutable entered = 0
    while digits < 3 do
        let struct (usage, down) = s3ReadKey events limit
        if down <> 1 || usage < 0x1E || usage > 0x27 then
            kernelPanic "S3 PS/2 digit press missing"
        let struct (released, up) = s3ReadKey events limit
        if released <> usage || up <> 0 then
            kernelPanic "S3 PS/2 digit press/release missing"
        let digit = if usage = 0x27 then 0 else usage - 0x1D
        entered <- entered * 10 + digit
        digits <- digits + 1
    s3Cycle cycle; putS (if before then " pre input=" else " post input=")
    putd entered; nl ()

let private s3DiskRequest (tx: SendEndpoint) (reply: RecvEndpoint) op lba buf give =
    let ser = endpointReceiverForSend tx
    if give && (ser <= 0 || bufShareTo buf ser <> 1) then kernelPanic "S3 disk buffer grant failed"
    if endpointTrySend4 tx op lba buf 0 <> 1 then
        if give then
            bufReclaim buf ser
            bufRelease buf
        kernelPanic "S3 disk request endpoint closed or full"
    let status = syncUntil (endpointRecvEvent reply) (deadlineInMs 5000L<ms>)
    if status < 0 then kernelPanic "S3 disk status missing"
    status - AHCI_STATUS_BIAS

let private s3DiskIo (tx: SendEndpoint) (buf: int) (reply: RecvEndpoint) (cycle: int) (before: bool) (identity: int) =
    let stage = (cycle - 1) * 2 + (if before then 0 else 1)
    let request op lba target =
        if s3DiskRequest tx reply op lba target (target <> 0) <> 0 then kernelPanic "S3 AHCI request failed"
    let expectPattern lba =
        for offset in 0 .. 4 .. 508 do bufWr32 buf offset 0
        request BDEV_READ lba buf
        for offset in 0 .. 4 .. 508 do
            if bufRd32 buf offset <> (identity ^^^ (lba <<< 24) ^^^ offset) then
                kernelPanic "S3 AHCI wrong write readback"

    // Every phase reads a different host-seeded sector by submitting a
    // real command, not a filesystem cache lookup. Check the dedicated
    // fixture signature before issuing any writes to the scratch disk.
    request BDEV_READ stage buf
    let signature = "FSC-S3 sector "
    for i in 0 .. signature.Length - 1 do
        if bufRd8 buf i <> int signature.[i] then kernelPanic "S3 wrong SATA test disk"
    if bufRd8 buf signature.Length <> 48 + stage || bufRd8 buf (signature.Length + 1) <> 10 then
        kernelPanic "S3 AHCI wrong seed sector"
    if not before then expectPattern (7 + stage)
    let target = 8 + stage
    for offset in 0 .. 4 .. 508 do
        bufWr32 buf offset (identity ^^^ (target <<< 24) ^^^ offset)
    request BDEV_WRITE target buf
    // For pre-sleep writes the owner's quiesce flush is the durability
    // boundary. Exercise the public flush path after the controller resumes.
    if not before then request BDEV_FLUSH 0 0
    expectPattern target

[<Struct>]
type private S3Live = {
    Disk: SendEndpoint
    DiskBuf: int
    DiskReply: RecvEndpoint
    KeyControl: SendEndpoint
    KeyReply: RecvEndpoint
    KeyEvents: RecvEndpoint
}

let private s3LiveStart (driverCpu: int) (disk: AhciPowerPort) (keyboard: Ps2Wiring) =
    bufCapStrict ()
    let struct (diskTx, diskRx) = s3Channel 8
    let struct (diskReplyTx, diskReplyRx) = s3Channel 4
    let struct (keyTx, keyRx) = s3Channel 4
    let struct (keyReplyTx, keyReplyRx) = s3Channel 4
    let struct (keyEventsTx, keyEventsRx) = s3Channel 64
    let heap = heapSize 1048576L<bytes>
    let diskOwner = spawnWithEndpointWiring "s3-ahci" driverCpu heap 0L<bytes> (fun id ->
        let rx = endpointMoveRecv diskRx id false
        let tx = endpointMoveSend diskReplyTx id false
        if rx = 0L<recvendpoint> || tx = 0L<sendendpoint> then None else Some (disk, rx, tx)) ahciPowerStart
    let keyOwner = spawnWithEndpointWiring "s3-ps2" 0 heap 0L<bytes> (fun id ->
        let rx = endpointMoveRecv keyRx id false
        let reply = endpointMoveSend keyReplyTx id false
        let events = endpointMoveSend keyEventsTx id false
        if rx = 0L<recvendpoint> || reply = 0L<sendendpoint> || events = 0L<sendendpoint> then None
        else Some (keyboard, rx, reply, events)) s3KeyboardOwner
    if procIdentityPid diskOwner = 0<pid> || procIdentityPid keyOwner = 0<pid> then
        kernelPanic "S3 driver wiring failed"
    if endpointTryRecv diskRx <> ENDPOINT_CLOSED || endpointTrySend diskReplyTx 0 <> ENDPOINT_CLOSED then
        kernelPanic "S3 driver retained a moved endpoint"
    s3Expect diskReplyRx AHCI_STATUS_BIAS
    s3Expect keyReplyRx 1
    let buf = bdevBufAlloc 512
    if buf = 0 then kernelPanic "S3 disk buffer allocation failed"
    bufWr32 buf 0 0x5A5AA5A5
    if s3DiskRequest diskTx diskReplyRx BDEV_READ 0 buf false <> BDEV_EINVAL ||
       s3DiskRequest diskTx diskReplyRx BDEV_READ disk.GrantedSectors buf true <> BDEV_EBOUNDS ||
       bufRd32 buf 0 <> 0x5A5AA5A5 then kernelPanic "S3 disk access denial changed the buffer"
    { Disk = diskTx; DiskBuf = buf; DiskReply = diskReplyRx
      KeyControl = keyTx; KeyReply = keyReplyRx; KeyEvents = keyEventsRx }

let private s3DriverTransition (live: S3Live) (command: int) =
    s3Reply live.KeyControl command
    let diskCommand = if command = 1 then AHCI_QUIESCE else AHCI_RESUME
    if s3DiskRequest live.Disk live.DiskReply diskCommand 0 0 false <> 0 then
        kernelPanic "S3 AHCI power transition failed"
    s3Expect live.KeyReply command

let private s3LiveIo (live: S3Live) (cycle: int) (before: bool) (identity: int) =
    s3DiskIo live.Disk live.DiskBuf live.DiskReply cycle before identity
    s3Cycle cycle; putS (if before then " pre disk=ok\n" else " post disk=ok\n")
    s3CheckKeyboard cycle before live.KeyEvents

type S3Firmware = {
    Fadt: PAddr
    Dsdt: PAddr
    Rsdp: PAddr
    Pm1a: int
    Pm1b: int
    SmiCommand: int
    EnableValue: int
    BootArch: int
    Cmos: IoPort
    Serial: IoPort
}

let openS3Session (firmware: S3Firmware) (devices: Bdf[]) (phys: PAddr) =
    match fixedRtcPm1 firmware.Fadt firmware.Pm1a firmware.BootArch with
    | Some (pm, _) when firmware.Pm1b = 0 ->
        let facs = wakingFacs firmware.Fadt
        if facs = kptrNull || phys = paddrOf 0L then kernelPanic "S3 missing FACS or low trampoline"
        if hwReadCr3 () >= 0x100000000L || hwReadCr4 () &&& ((1L <<< 17) ||| (1L <<< 23)) <> 0L then
            kernelPanic "S3 unsupported BSP paging configuration"
        for b in devices do
            if bdfBus b <> 0 || pciRd8 b 0xE<regoff> &&& 0x7F <> 0 then
                kernelPanic "S3 requires root-bus PCI endpoints"
        let cnt = ioPortOf firmware.Pm1a
        acpiEnterMode { Pm1a = cnt; Smi = ioPortOf firmware.SmiCommand; Enable = firmware.EnableValue }
        if ioRd16 cnt 0<regoff> &&& 1 = 0 then kernelPanic "S3 no ACPI mode"
        acpiAmlCollectFrom firmware.Rsdp firmware.Dsdt firmware.Fadt
        let savedMask = regMask
        let ports =
            if firmware.SmiCommand = 0 then [| (pm, 4<bytes>); (cnt, 2<bytes>) |]
            else [| (pm, 4<bytes>); (cnt, 2<bytes>); (ioPortOf firmware.SmiCommand, 1<bytes>) |]
        acpiAmlBindRegisters ports devices
        regMask <- 0x07
        acpiBringUp ()
        match AcpiSvc.sleepTypes "\\_S3_" with
        | Some (typ, _) when typ <= 7 ->
            let working =
                match AcpiSvc.sleepTypes "\\_S0_" with
                | Some (value, _) when value <= 7 -> value
                | _ -> -1
            let f = kvaOfPaddr firmware.Fadt
            let gpe0 = s3GpeBank f 80<bytes> 220<bytes> 92<bytes>
            let gpe1 = s3GpeBank f 84<bytes> 232<bytes> 93<bytes>
            let ctx = pageAllocK ()
            let pages = int (bytesToPagesCeil (bytesI64 (devices.Length * pciSaveStride)))
            let pci = pageAllocContiguousK pages
            if ctx = kptrNull || pci = kptrNull then kernelPanic "S3 snapshot allocation failed"
            { Enter = stubInstall "s3-enter" s3Enter []; Context = ctx; Trampoline = phys
              Facs = facs; Cmos = firmware.Cmos; Serial = firmware.Serial
              Event = pm; Control = cnt; SleepType = typ; WorkingType = working
              Gpe0 = gpe0; Gpe1 = gpe1
              Devices = devices; PciState = pci; PciPages = pages; SavedRegMask = savedMask
              Transition = s3Method "\\_TTS"; Prepare = s3Method "\\_PTS"; Wake = s3Method "\\_WAK" }
        | _ -> failwith "S3 unavailable in the AML namespace"
    | _ -> failwith "S3 requires fixed RTC and PM1a control"

let closeS3Session (session: S3Session) =
    for page in 0 .. session.PciPages - 1 do pageFreeK (kAdd session.PciState (page * pageBytes))
    pageFreeK session.Context
    stubFree session.Enter
    acpiAmlUnbindRegisters ()
    regMask <- session.SavedRegMask

let private s3ApWorker (cpu: int, control: RecvEndpoint, reply: SendEndpoint) =
    let request = endpointRecvEvent control
    let mutable completed = 0
    let mutable active = true
    while active do
        let identity = sync request 0
        if identity = ENDPOINT_CLOSED then active <- false
        else
            if cpuIndex () <> cpu || identity < 10000000 then kernelPanic "S3 AP workload on wrong CPU"
            active <- endpointTrySend reply (identity ^^^ cpu ^^^ completed) = 1
            if active then
                // Keep the matching pre-sleep input on this worker's private stack.
                let cmd = sync request 0
                if cmd = ENDPOINT_CLOSED then active <- false
                else
                    if cmd <> 1 || cpuIndex () <> cpu then kernelPanic "S3 AP workload lost its CPU"
                    completed <- completed + 1
                    active <- endpointTrySend reply (identity ^^^ cpu ^^^ completed) = 1

let private s3ApStart (cpus: int[]) =
    Array.map (fun cpu ->
        let struct (control, rx) = s3Channel 4
        let struct (tx, reply) = s3Channel 4
        let p = spawnWithEndpointWiring "s3-ap-work" cpu (heapSize 1048576L<bytes>) 0L<bytes> (fun id ->
            let r = endpointMoveRecv rx id false
            let t = endpointMoveSend tx id false
            if r = 0L<recvendpoint> || t = 0L<sendendpoint> then None else Some (cpu, r, t)) s3ApWorker
        if procIdentityPid p = 0<pid> then kernelPanic "S3 AP workload wiring failed"
        (cpu, control, reply)) cpus

let private s3ApWork (workers: (int * SendEndpoint * RecvEndpoint)[]) (cycle: int) (before: bool) (identity: int) =
    for (_, control, _) in workers do s3Reply control (if before then identity else 1)
    for (cpu, _, reply) in workers do s3Expect reply (identity ^^^ cpu ^^^ (if before then cycle - 1 else cycle))
    s3Cycle cycle; putS (if before then " pre ap=" else " post ap="); putd workers.Length; nl ()

type S3Boot = {
    Firmware: S3Firmware
    Devices: Bdf[]
    Trampoline: PAddr
}

let private runS3 (boot: S3Boot) (workload: (int[] * AhciPowerPort * Ps2Wiring) option) =
    let session = openS3Session boot.Firmware boot.Devices boot.Trampoline
    let aps, live =
        match workload with
        | None -> None, None
        | Some (apIds, disk, keyboard) ->
            let group = apSleepStart boot.Trampoline apIds
            let cpus = apSleepCpus group
            Some group, Some (s3LiveStart cpus.[0] disk keyboard, s3ApStart cpus)
    let uart = irqWaitAlloc ()
    let halt = if Option.isNone workload then bootHalt () else codeOf 0L
    for cycle in 1 .. 2 do
        s3Cycle cycle; putS " ready\n"
        let identity = s3UartNonce boot.Firmware.Serial uart halt
        match live with
        | Some (drivers, workers) ->
            s3LiveIo drivers cycle true identity
            s3ApWork workers cycle true identity
        | None -> ()
        prepareS3Session session
        match live with
        | Some (drivers, _) -> s3DriverTransition drivers 1
        | None -> ()
        s3Cycle cycle; putS " enter\n"
        suspendS3Session session aps
        match live with
        | Some (drivers, workers) ->
            s3DriverTransition drivers 2
            s3LiveIo drivers cycle false identity
            s3ApWork workers cycle false identity
        | None -> ()
        s3Cycle cycle; putS " resume identity="; putd identity; nl ()
        let challenge = s3UartNonce boot.Firmware.Serial uart halt
        s3Cycle cycle; putS " uart="; putd challenge; nl ()
    if halt <> codeOf 0L then stubFree halt
    irqWaitFree uart true |> ignore
    closeS3Session session
    match live with
    | Some (drivers, _) ->
        bdevBufFree drivers.DiskBuf
        putS "[S3] pass\n"
        let event = endpointRecvEvent drivers.KeyEvents
        while sync event 0 <> ENDPOINT_CLOSED do endpointTryRead3 drivers.KeyEvents |> ignore
    | None -> putS "[S3] pass\n"

let bootSuspendTest (boot: S3Boot) = runS3 boot None

/// Opt-in headless Q35 qualification with only the wired driver owners and
/// AP workload active (no ring-3 workloads or translated DMA).
let startLiveSuspendTest (boot: S3Boot) (apIds: int[]) (disk: AhciPowerPort) (keyboard: Ps2Wiring) =
    if apIds.Length = 0 then kernelPanic "S3 live qualification requires APs"
    if Rt.spawnWith "s3" 0 (heapSize AcpiSvc.acpiHeapBytes) 65536L<bytes> (boot, apIds, disk, keyboard)
          (fun (wiring, ids, grant, ps2) -> runS3 wiring (Some (ids, grant, ps2))) = 0<pid> then
        kernelPanic "S3 coordinator spawn failed"
