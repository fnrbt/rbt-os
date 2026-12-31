[<AutoOpen>]
module Ps2Host

type private Ps2Irq = { Redir: int<regoff>; Vector: int<vector>; Mode: int }

[<Struct>]
type Ps2Wiring =
    private { Data: IoPort; Command: IoPort; Ioapic: MmioBase
              Keyboard: Ps2Irq; Mouse: Ps2Irq; Dest: int; Translate: bool; MaxMouseId: int }

type Ps2State =
    private { Wiring: Ps2Wiring; Present: bool; Ring: KPtr; MouseRing: KPtr; MouseId: int
              Driver: ActorInstance option; mutable RingTail: int
              mutable MouseTail: int; mutable MouseButtons: int }

// Emergency kernel panic takeover, never used by the input owners.
let mutable ps2Present = 0
let mutable ps2Xlat = 0
let mutable ps2Irq = 0

let private ps2WaitIn (w: Ps2Wiring) =
    let deadline = deadlineInMs 200L<ms>
    while (ioRd8 w.Command 0<regoff> &&& 2) <> 0 && not (deadlinePassed deadline) do
        ioWait ()

// Device self-tests after an acknowledged reset can take hundreds of ms.
let private ps2ReadWithin (w: Ps2Wiring) duration =
    let deadline = deadlineInMs duration
    while (ioRd8 w.Command 0<regoff> &&& 1) = 0 && not (deadlinePassed deadline) do
        ioWait ()
    if (ioRd8 w.Command 0<regoff> &&& 1) = 0 then -1 else ioRd8 w.Data 0<regoff>

let private ps2ReadTimeout w = ps2ReadWithin w 50L<ms>

let private ps2Cmd (w: Ps2Wiring) (c: int) =
    ps2WaitIn w
    ioWr8 w.Command 0<regoff> c

let private ps2CmdData (w: Ps2Wiring) (c: int) (d: int) =
    ps2Cmd w c
    ps2WaitIn w
    ioWr8 w.Data 0<regoff> d

let private ps2Flush (w: Ps2Wiring) =
    let mutable g = 0
    while (ioRd8 w.Command 0<regoff> &&& 1) <> 0 && g < 64 do
        let _ = ioRd8 w.Data 0<regoff>
        g <- g + 1

// keyboard command; returns the first reply byte (0xFA = ACK), -1 = none
let private ps2KbdCmd (w: Ps2Wiring) (c: int) =
    ps2WaitIn w
    ioWr8 w.Data 0<regoff> c
    ps2ReadTimeout w

// Both IRQ lines read the same data port; each has its own ISR byte ring.
// Publish the byte before waking the owner. The IRQ count covers bytes
// arriving between the owner's last drain and arming its wait.
let private ps2Wait (pin: Ps2Irq) = int pin.Vector * 1<irqwait>

let private ps2InstallIsr (w: Ps2Wiring) (pin: Ps2Irq) (ring: KPtr) =
    let code = [| 0x50uy; 0x51uy; 0x52uy; 0xE4uy; byte (int w.Data); 0x48uy; 0xB9uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy
                  0x8Buy; 0x11uy; 0x81uy; 0xE2uy; 0xFFuy; 0x00uy; 0x00uy; 0x00uy; 0x88uy; 0x44uy; 0x11uy; 0x10uy
                  0xFFuy; 0x01uy; 0x5Auy; 0x59uy; 0x58uy |]
    kZero ring 272<bytes>
    let entry = isrWakePrefixed code (rtIrqCounter (ps2Wait pin))
    stubPatch64 entry 7<bytes> (int64 ring)
    idtSetEntry pin.Vector entry

// The adapter owns the ports. The driver chooses the next transaction.
let private ps2TestController (w: Ps2Wiring) =
    if ioRd8 w.Command 0<regoff> = 0xFF then 0 // nothing decodes the ports
    else
        ps2Cmd w 0xAD                          // disable keyboard port
        ps2Cmd w 0xA7                          // disable mouse port
        ps2Flush w
        ps2Cmd w 0x20
        let cfg0 = ps2ReadTimeout w
        let cfg = if cfg0 < 0 then 0 else cfg0
        ps2CmdData w 0x60 (cfg &&& ~~~0x43)      // IRQs and translation off for the tests
        ps2Cmd w 0xAA
        let st = ps2ReadTimeout w
        ps2CmdData w 0x60 (cfg &&& ~~~0x43)      // some controllers reset the config
        ps2Cmd w 0xAB
        let port1 = ps2ReadTimeout w
        putS "[PS2] self-test="
        putx16 st
        putS " port1-test="
        putx16 port1
        putS " cfg="
        putx16 cfg
        nl ()
        if st = 0x55 && port1 = 0 then 1 else 0

let private ps2ResetKeyboard (w: Ps2Wiring) =
    ps2Cmd w 0xAE                      // enable keyboard port
    let ack = ps2KbdCmd w 0xFF         // reset keyboard
    let bat = if ack = 0xFA then ps2ReadWithin w 1000L<ms> else -1
    ps2Flush w
    putS "[PS2] kbd reset ack="
    putx16 ack
    putS " bat="
    putx16 bat
    nl ()
    if ack = 0xFA then 1 else 0

let private ps2MouseCmd (w: Ps2Wiring) (cmd: int) =
    ps2CmdData w 0xD4 cmd
    ps2ReadTimeout w

let private ps2MouseRate (w: Ps2Wiring) (rate: int) =
    ps2MouseCmd w 0xF3 = 0xFA && ps2MouseCmd w rate = 0xFA

let private ps2MouseRates w a b c =
    ps2MouseRate w a && ps2MouseRate w b && ps2MouseRate w c

// The sample-rate sequences can change framing. Never guess the packet
// size after a failed command or an unrecognized GETID response.
let private ps2MouseIdentify w middle =
    if ps2MouseRates w 200 middle 80 && ps2MouseCmd w 0xF2 = 0xFA then ps2ReadTimeout w
    else -1

let private ps2PacketBytes id =
    if id < 0 then 0 elif id = 0 then 3 else 4

// QEMU test knob opt/fsc/ps2: 'r' = keep the controller in raw set 2
// (software translation). For KVM switches
// with limited mouse protocols, 'b' caps at bare PS/2, 'i' at IntelliMouse.
let ps2TestKnob () =
    let key = fwcfgFind "opt/fsc/ps2"
    if key = 0 then 0
    else
        fwcfgSel key
        fwcfgByte ()

// Leave IRQs masked until their rings, IDT entries and routes are ready.
let private ps2Configure (w: Ps2Wiring) (translate: bool) =
    ps2Cmd w 0x20
    let c = ps2ReadTimeout w
    let cfg = if c < 0 then 0 else c
    let xl = if translate then 0x40 else 0
    let mode = (cfg &&& ~~~0x53) ||| xl
    ps2CmdData w 0x60 mode
    ps2Cmd w 0x20
    let applied = ps2ReadTimeout w
    let ack = ps2KbdCmd w 0xF4
    if ack = 0xFA && applied >= 0 && applied &&& 0x43 = xl then mode else -1

// Resolve firmware and ISA interrupt bindings at composition, before giving
// the owner the ports and the two lines on this controller only.
let ps2BootWiring pointer =
    let knob = ps2TestKnob ()
    ioapicInit ()
    let baseM = ioapicBaseM ()
    let bind irq enabled =
        let idx = acpiIsoGsi.[irq] - acpiIoapicGsiBase
        let flags = acpiIsoFlags.[irq]
        let pol = if flags &&& 3 = 3 then 1 <<< 13 else 0
        let trig = if (flags >>> 2) &&& 3 = 3 then 1 <<< 15 else 0
        let reg =
            if enabled && baseM <> mmioOf 0L && idx >= 0 && idx <= ioapicMaxRedir then
                0x10<regoff> + idx * 2<regoff>
            else 0<regoff>
        let vector = if reg = 0<regoff> then 0<vector> else vectorAlloc ()
        { Redir = reg; Vector = vector; Mode = int vector ||| pol ||| trig }
    { Data = ioPortOf 0x60; Command = ioPortOf 0x64
      Ioapic = baseM; Keyboard = bind 1 true; Mouse = bind 12 pointer
      Dest = bspLapicId; Translate = knob <> 0x72
      MaxMouseId = if not pointer then -1 elif knob = 0x62 then 0 elif knob = 0x69 then 3 else 4 }

let private ps2Route (w: Ps2Wiring) (pin: Ps2Irq) enable =
    let l = ioapicLock ()
    let enabled = irqSaveDisable ()
    spinLockK l
    regWr32 w.Ioapic 0<regoff> (int pin.Redir)
    regWr32 w.Ioapic 0x10<regoff> (pin.Mode ||| (1 <<< 16))
    if enable then
        regWr32 w.Ioapic 0<regoff> (int pin.Redir + 1)
        regWr32 w.Ioapic 0x10<regoff> ((w.Dest &&& 0xFF) <<< 24)
        regWr32 w.Ioapic 0<regoff> (int pin.Redir)
        regWr32 w.Ioapic 0x10<regoff> pin.Mode
    spinUnlockK l
    irqRestore enabled

// Only the auxiliary capability may issue rate sequences. Keep the keyboard
// inhibited for the entire exchange so no scan code can become a reply.
let private ps2Run instance (w: Ps2Wiring) limit request =
    let mutable next = request
    let mutable mode = -1
    let mutable mouseId = -1
    let mutable doneInit = false
    let mutable remaining = 12
    while not doneInit && remaining > 0 do
        remaining <- remaining - 1
        match rtActorCall instance next with
        | None -> remaining <- 0
        | Some action ->
            let mutable reply = 0
            if action = Ps2Wire.testController then reply <- ps2TestController w
            elif action = Ps2Wire.resetKeyboard then reply <- ps2ResetKeyboard w
            elif action = Ps2Wire.configure then
                mode <- ps2Configure w w.Translate
                if mode >= 0 then reply <- 1
            elif action = Ps2Wire.ready -1 then doneInit <- mode >= 0
            elif limit < 0 || mode < 0 then remaining <- 0
            elif action = Ps2Wire.resetMouse then
                ps2Cmd w 0xAD
                ps2Cmd w 0xA9
                if ps2ReadTimeout w = 0 then
                    ps2Cmd w 0xA8
                    if ps2MouseCmd w 0xFF = 0xFA && ps2ReadWithin w 1000L<ms> = 0xAA && ps2ReadTimeout w = 0 then reply <- 1
            elif action = Ps2Wire.identifyWheel && limit >= 3 then reply <- ps2MouseIdentify w 100
            elif action = Ps2Wire.identifyExplorer && limit = 4 then reply <- ps2MouseIdentify w 200
            elif action = Ps2Wire.enableTilt && limit = 4 then
                if ps2MouseRates w 200 80 40 then reply <- 1
            elif action = Ps2Wire.restoreRate then
                if ps2MouseRate w 100 then reply <- 1
            elif action = Ps2Wire.enableMouse then
                if ps2MouseCmd w 0xF4 = 0xFA then
                    ps2Cmd w 0xAE
                    reply <- 1
            elif action = Ps2Wire.disableMouse then
                ps2Cmd w 0xA7
                ps2Flush w
                ps2Cmd w 0xAE
            elif action = Ps2Wire.ready 0 || (action = Ps2Wire.ready 3 && limit >= 3) || (action = Ps2Wire.ready 4 && limit = 4) then
                mouseId <- int action - 17
                doneInit <- true
            else remaining <- 0
            next <- Ps2Wire.result reply
    if doneInit then struct (mode, mouseId) else struct (-1, -1)

let ps2Init (w: Ps2Wiring) =
    let wired = w.Keyboard.Redir <> 0<regoff>
    if not wired then putS "[PS2] No keyboard IRQ route; i8042 disabled\n"
    let buffers = if wired then pageAllocK () else kptrNull
    if wired && kIsNull buffers then putS "[PS2] No ISR buffer; i8042 disabled\n"
    let driver = if kIsNull buffers then None else rtActorOpen 5
    let limit =
        if w.MaxMouseId >= 0 && (w.Mouse.Redir = 0<regoff> || w.Mouse.Redir = w.Keyboard.Redir) then
            putS "[PS2] No separate mouse IRQ route; auxiliary port disabled\n"
            -1
        else w.MaxMouseId
    let struct (mode, mouseId) =
        match driver with
        | Some instance -> ps2Run instance w limit (Ps2Wire.start w.Translate limit)
        | None -> struct (-1, -1)
    let present = mode >= 0
    if not present && not (kIsNull buffers) then
        if ioRd8 w.Command 0<regoff> <> 0xFF then ps2Cmd w 0xAD
        pageFreeK buffers
        putS "[PS2] Keyboard probe or configuration failed\n"
    let ring = if present then buffers else kptrNull
    if not present then
        match driver with
        | Some instance -> rtActorClose instance
        | None -> ()
    let mouseBytes = ps2PacketBytes mouseId
    let mouseRing = if mouseBytes <> 0 then kAdd ring 512<bytes> else kptrNull
    if not present && w.Keyboard.Vector <> 0<vector> then vectorFree w.Keyboard.Vector true |> ignore
    if mouseId < 0 && w.Mouse.Vector <> 0<vector> then vectorFree w.Mouse.Vector true |> ignore
    if present then
        ps2InstallIsr w w.Keyboard ring
        ps2Route w w.Keyboard true
        if mouseBytes <> 0 then
            ps2InstallIsr w w.Mouse mouseRing
            ps2Route w w.Mouse true
        // The auxiliary port was still inhibited when we read mode.
        ps2CmdData w 0x60 (if mouseBytes = 0 then mode ||| 1 else (mode &&& ~~~0x20) ||| 3)
    let xlat = mode >= 0 && w.Translate
    ps2Present <- if present then 1 else 0
    ps2Xlat <- if xlat then 1 else 0
    ps2Irq <- ps2Present
    if present then
        putS "[PS2] keyboard ready xlat="; putd ps2Xlat
        putS " irq="; putd ps2Irq
        putS " ioapic="; putxL (int64 w.Ioapic); nl ()
        if mouseBytes <> 0 then
            putS "[PS2] mouse ready packet-bytes="; putd mouseBytes; putS " id="; putd mouseId; nl ()
    else putS "[PS2] no i8042 keyboard\n"
    { Wiring = w; Present = present; Ring = ring; MouseRing = mouseRing; MouseId = mouseId
      Driver = if present then driver else None
      RingTail = 0; MouseTail = 0; MouseButtons = 0 }

let ps2Ready (s: Ps2State) = s.Present
let ps2MouseReady (s: Ps2State) = s.Present && s.MouseId >= 0

let ps2Interrupts (s: Ps2State) =
    if not (ps2Ready s) then Never
    else
        let key = WaitIrq (ps2Wait s.Wiring.Keyboard)
        if s.MouseId < 0 then key else Choose (key, WaitIrq (ps2Wait s.Wiring.Mouse))

let ps2PowerQuiesce (s: Ps2State) =
    let action =
        match s.Driver with
        | Some instance -> rtActorCall instance Ps2Wire.suspend
        | None -> None
    match action with
    | Some value when value = Ps2Wire.quiesce -> ()
    | _ -> kernelPanic "PS/2 S3 cannot quiesce driver"
    let w = s.Wiring
    ps2Route w w.Keyboard false
    if ps2KbdCmd w 0xF5 <> 0xFA then kernelPanic "PS/2 S3 cannot disable scanning"
    ps2Cmd w 0xAD
    ps2Cmd w 0x20
    let cfg = ps2ReadTimeout w
    if cfg < 0 then kernelPanic "PS/2 S3 cannot read controller configuration"
    ps2CmdData w 0x60 (cfg &&& ~~~1)
    ps2Flush w
    s.RingTail <- kRd32 s.Ring 0<bytes>

let ps2PowerRestore (s: Ps2State) =
    let w = s.Wiring
    ps2Route w w.Keyboard false
    let struct (mode, _) =
        match s.Driver with
        | Some instance -> ps2Run instance w -1 Ps2Wire.resume
        | None -> struct (-1, -1)
    if mode < 0 then kernelPanic "PS/2 S3 controller restore failed"
    ps2Route w w.Keyboard true
    ps2CmdData w 0x60 (mode ||| 1)

let private ps2Publish (s: Ps2State) tx p =
    let dx = Ps2Wire.axis p 0
    let dy = Ps2Wire.axis p 10
    let wheel = Ps2Wire.axis p 20
    let axis = if p &&& (1L <<< 30) <> 0L then Input.ScrollAxis.Horizontal else Input.ScrollAxis.Vertical
    let buttons = int (p >>> 31) &&& 31
    let changed = buttons ^^^ s.MouseButtons
    if dx <> 0 || dy <> 0 then inputSendEvent tx 2 (Input.Event.PointerRel (dx, dy))
    if wheel <> 0 then inputSendEvent tx 2 (Input.Event.Scroll (axis, wheel))
    let mutable i = 0
    while (changed >>> i) <> 0 do
        if (changed >>> i) &&& 1 <> 0 then
            let action =
                if ((buttons >>> i) &&& 1) <> 0 then Input.ButtonAction.Pressed
                else Input.ButtonAction.Released
            inputSendEvent tx 2 (Input.Event.Button (inputButtonOfIndex i, action))
        i <- i + 1
    if dx <> 0 || dy <> 0 || wheel <> 0 || changed <> 0 then inputSendEvent tx 2 (Input.Event.Sync 0L)
    s.MouseButtons <- buttons

// Bound each drain to the producer snapshot. Later bytes carry a counted wake.
let ps2Service (s: Ps2State) (tx: SendEndpoint) =
    match s.Driver with
    | None -> ()
    | Some instance ->
        let head = kRd32 s.Ring 0<bytes>
        if sx32 (int64 head - int64 s.RingTail) > 256 then
            s.RingTail <- head
            rtActorCall instance Ps2Wire.keyLost |> ignore
        while s.RingTail <> head do
            let b = (kRd8 s.Ring ((16 + (s.RingTail &&& 255)) * 1<bytes>))
            match rtActorCall instance (Ps2Wire.keyByte b) with
            | Some key when key >= 0x10000L && key < 0x20000L ->
                let action = if (int (key >>> 15) &&& 1) <> 0 then Input.KeyAction.Down else Input.KeyAction.Up
                inputSendEvent tx 1 (Input.Event.Key (int key &&& 32767, action))
                inputSendEvent tx 1 (Input.Event.Sync 0L)
            | _ -> ()
            s.RingTail <- sx32 (int64 s.RingTail + 1L)
        if s.MouseId >= 0 then
            let next = kRd32 s.MouseRing 0<bytes>
            if sx32 (int64 next - int64 s.MouseTail) > 256 then
                s.MouseTail <- next
                rtActorCall instance Ps2Wire.mouseLost |> ignore
            while s.MouseTail <> next do
                let b = (kRd8 s.MouseRing ((16 + (s.MouseTail &&& 255)) * 1<bytes>))
                match rtActorCall instance (Ps2Wire.mouseByte b) with
                | Some p when p >>> 36 = 16L -> ps2Publish s tx p
                | _ -> ()
                s.MouseTail <- sx32 (int64 s.MouseTail + 1L)
