module HvXhci

// One xHCI 1.0 USB2 root port, a full-speed boot keyboard, slot 1, and one
// interrupter. All controller state belongs to the VMM driving these calls.
let private pciSlot = 6
let private stateOff = 0xa000<bytes>
let private stateBytes = 0x2000<bytes>
let private state vm = kAdd vm stateOff

// BAR offsets (not VMM layout offsets).
let private cmd = 0x40<bytes>
let private sts = 0x44<bytes>
let private dnctrl = 0x54<bytes>
let private crcr = 0x58<bytes>
let private dcbaap = 0x70<bytes>
let private config = 0x78<bytes>
let private portsc = 0x440<bytes>
let private iman = 0x1020<bytes>
let private imod = 0x1024<bytes>
let private erstsz = 0x1028<bytes>
let private erstba = 0x1030<bytes>
let private erdp = 0x1038<bytes>

let private commandDeq = 0x100<bytes>
let private commandRunning = 0x108<bytes>
let private work = 0x10c<bytes>
let private eventBase = 0x110<bytes>
let private eventCount = 0x118<bytes>
let private eventNext = 0x11c<bytes>
let private eventCycle = 0x120<bytes>
let private portPending = 0x124<bytes>
let private outContext = 0x128<bytes>
let private slotState = 0x130<bytes> // -1 disabled; 0 enabled; 1 default; 2 addressed; 3 configured
let private ep0 = 0x138<bytes>
let private ep1 = 0x148<bytes>
let private endpointState = 8<bytes>
let private hidConfig = 0x158<bytes>
let private hidProtocol = 0x159<bytes>
let private hidIdle = 0x15a<bytes>
let private hidLeds = 0x15b<bytes>
let private frameStart = 0x160<bytes>
let private hidDeadline = 0x168<bytes>
let private irqDeadline = 0x170<bytes>
let private reportLast = 0x178<bytes>
let private reportHead = 0x180<bytes>
let private reportCount = 0x184<bytes>
let private keys = 0x188<bytes>
let private commandStop = 0x1a8<bytes>
let private keyboardNak = 0x1ac<bytes>
let private reports = 0x200<bytes>
let private reportCapacity = 64
let private scratch = 0x500<bytes>
let private trbBudget = 64

// The MMIO register file is stored compactly, then translated here.
let private reg off =
    if off >= iman then 0x50<bytes> + off - iman
    elif off = portsc then 0x40<bytes>
    else off - cmd
let private rd s off = kRd32 s (reg off)
let private wr s off x = kWr32 s (reg off) x
let private rd64 s off = kRd64 s (reg off)
let private wr64 s off x = kWr64 s (reg off) x
let private host vm addr len = hvVmRamHost vm (guestPA addr) len
let private dmaRange vm addr len = hvVmRamRange vm (guestPA addr) len
let private running s = rd s sts &&& 1 = 0
let private hostError s = wr s sts (rd s sts ||| 0x1000)
let private workOn s mask = kWr32 s work (kRd32 s work ||| mask)
let private workOff s mask = kWr32 s work (kRd32 s work &&& ~~~mask)

let private resetHid s =
    kWr8 s hidConfig 0
    kWr8 s hidProtocol 1
    kWr8 s hidIdle 0
    kWr8 s hidLeds 0
    kWr64 s hidDeadline 0L
    kWr64 s reportLast 0L
    kWr32 s reportHead 0
    kWr32 s reportCount 0
    kWr32 s keyboardNak 0

let xhciReset vm =
    let s = state vm
    kZero s stateBytes
    wr s sts 1
    wr s portsc 0x206e1 // CSC, full-speed, power, Polling, connected
    kWr32 s portPending 1
    kWr32 s slotState -1
    kWr32 s eventCycle 1
    resetHid s

let xhciInit vm =
    pciRegister vm pciSlot 0x1b36 0x0014 0x0c0330 4
    pciCfgPut vm pciSlot 0x3c 2 0L
    pciAttachMsi vm pciSlot
    xhciReset vm

let private eventSpace s =
    let count = kRd32 s eventCount
    let baseAddr = kRd64 s eventBase
    let deq = rd64 s erdp &&& ~~~0xfL
    if count = 0 || deq < baseAddr || deq - baseAddr >= int64 count * 16L then 0
    else
        let consumer = int ((deq - baseAddr) >>> 4)
        (consumer - kRd32 s eventNext + count - 1) % count

let private loadEventRing vm s =
    let e = host vm (rd64 s erstba) 16L<bytes>
    if rd s erstsz <> 1 || kIsNull e then hostError s
    else
        let addr = kRd64 e 0<bytes>
        let count = kRd32 e 8<bytes> &&& 0xffff
        let len = count * 16
        if addr <= 0L || addr &&& 63L <> 0L || count < 16 || count > 4096 ||
           int (addr &&& 0xffffL) + len > 0x10000 || not (dmaRange vm addr (int64 len * 1L<bytes>)) then
            hostError s
        else
            kWr64 s eventBase addr
            kWr32 s eventCount count
            kWr32 s eventCycle 1
            kWr32 s eventNext 0

let private raiseInterrupt vm s =
    let pending = rd s iman
    if pending &&& 3 = 3 && rd s cmd &&& 4 <> 0 && rd64 s erdp &&& 8L = 0L &&
       int64 (cycles ()) >= kRd64 s irqDeadline && hvMsiCfgRead vm pciSlot 2 2 &&& 1L <> 0L then
        wr64 s erdp (rd64 s erdp ||| 8L)
        wr s sts (rd s sts ||| 8)
        // Message-signaled delivery clears IP; USBSTS.EINT is W1C.
        wr s iman (pending &&& ~~~1)
        let interval = int64 (rd s imod &&& 0xffff) * 250L
        kWr64 s irqDeadline (int64 (cycles ()) + hvNsToTsc vm interval)
        hvMsiRaise vm pciSlot 0

let private event vm s typ slot endpoint flags ptr cc residual =
    let i = kRd32 s eventNext
    let p = host vm (kRd64 s eventBase + int64 i * 16L) 16L<bytes>
    if kIsNull p then hostError s
    else
        let cycle = kRd32 s eventCycle
        kWr64 p 0<bytes> ptr
        kWr32 p 8<bytes> ((cc <<< 24) ||| (residual &&& 0xffffff))
        // x86 stores publish payload before the ownership bit in control.
        kWr32 p 12<bytes> ((slot <<< 24) ||| (endpoint <<< 16) ||| (typ <<< 10) ||| flags ||| cycle)
        if i + 1 = kRd32 s eventCount then
            kWr32 s eventNext 0
            kWr32 s eventCycle (cycle ^^^ 1)
        else kWr32 s eventNext (i + 1)
        wr s sts (rd s sts ||| 8)
        wr s iman (rd s iman ||| 1)

let private portChange s bits =
    if rd s portsc &&& bits <> bits then
        wr s portsc (rd s portsc ||| bits)
        wr s sts (rd s sts ||| 0x10)
        kWr32 s portPending 1

[<Struct>]
type private Trb =
    { Address: int64
      Parameter: int64
      Status: int
      Control: int
      Next: int64 }

let private trbType t = (t.Control >>> 10) &&& 63
let private trbLength t = t.Status &&& 0x1ffff

// The ring cursor carries its cycle bit. A missing TRB returns Address=0;
// an invalid link, inaccessible address, or link-only loop returns -1.
let private fetch vm cursor =
    let mutable next = cursor
    let mutable result = { Address = -1L; Parameter = 0L; Status = 0; Control = 0; Next = cursor }
    let mutable budget = 32
    while budget > 0 do
        let addr = next &&& ~~~0xfL
        let p = if addr > 0L then host vm addr 16L<bytes> else kptrNull
        if kIsNull p then budget <- 0
        else
            let control = kRd32 p 12<bytes>
            if control &&& 1 <> int (next &&& 1L) then
                result <- { Address = 0L; Parameter = 0L; Status = 0; Control = 0; Next = next }
                budget <- 0
            else
                let parameter = kRd64 p 0<bytes>
                if (control >>> 10) &&& 63 = 6 then
                    next <- (parameter &&& ~~~0xfL) ||| ((next ^^^ int64 (control >>> 1)) &&& 1L)
                    budget <- budget - 1
                else
                    result <- { Address = addr; Parameter = parameter; Status = kRd32 p 8<bytes>; Control = control; Next = next + 16L }
                    budget <- 0
    result

let private ctxOutput vm s =
    let addr = kRd64 s outContext
    if addr <= 0L then kptrNull else host vm addr 128L<bytes>

let private epOffset ep = if ep = 1 then ep0 else ep1
let private setEp s out ep status cursor =
    let p = epOffset ep
    let off = ep * 32<bytes>
    kWr64 s p cursor
    kWr32 s (p + endpointState) status
    kWr32 out off ((kRd32 out off &&& ~~~7) ||| status)
    kWr64 out (off + 8<bytes>) cursor
    if ep = 3 then kWr32 s keyboardNak 0
    workOff s (1 <<< ep)

let private epContext dst dstOff src srcOff =
    kWr32 dst dstOff (kRd32 src srcOff &&& ~~~7)
    kWr32 dst (dstOff + 4<bytes>) (kRd32 src (srcOff + 4<bytes>))
    kWr32 dst (dstOff + 16<bytes>) (kRd32 src (srcOff + 16<bytes>))
    kWr32 dst (dstOff + 20<bytes>) 0
    kWr64 dst (dstOff + 24<bytes>) 0L

let private setSlotState s out status address =
    kWr32 s slotState status
    kWr32 out 12<bytes> ((status <<< 27) ||| address)

let private contextInput vm ptr len =
    if ptr <= 0L || ptr &&& 63L <> 0L then kptrNull else host vm ptr len

let private addressDevice vm s t =
    let status = kRd32 s slotState
    let bsr = t.Control &&& 0x200 <> 0
    if status > 1 || (status = 1 && bsr) then 19
    elif rd s portsc &&& 3 <> 3 then 4
    else
        let input = contextInput vm t.Parameter 96L<bytes>
        let dcba = rd64 s dcbaap
        let entry = if dcba = 0L then kptrNull else host vm (dcba + 8L) 8L<bytes>
        if kIsNull input || kIsNull entry then 5
        else
            let addr = kRd64 entry 0<bytes>
            let out = contextInput vm addr 128L<bytes>
            let a = kRd32 input 32<bytes>
            let b = kRd32 input 36<bytes>
            let cursor = kRd64 input 72<bytes> &&& ~~~0xeL
            if kIsNull out || kRd32 input 0<bytes> <> 0 || kRd32 input 4<bytes> <> 3 ||
               a &&& 0xfffff <> 0 || (a >>> 20) &&& 15 <> 1 || (a >>> 27) &&& 31 <> 1 ||
               (b >>> 16) &&& 255 <> 1 || (kRd32 input 68<bytes> >>> 3) &&& 7 <> 4 || cursor <= 1L then 5
            else
                kWr64 s outContext addr
                kWr32 out 0<bytes> a
                kWr32 out 4<bytes> b
                kWr32 out 8<bytes> (kRd32 input 40<bytes>)
                kZero (kAdd out 16<bytes>) 16<bytes>
                epContext out 32<bytes> input 64<bytes>
                setEp s out 1 1 cursor
                if bsr then setSlotState s out 1 0
                else setSlotState s out 2 1
                1

let private configureEndpoint vm s t =
    let out = ctxOutput vm s
    if kIsNull out then 5
    elif kRd32 s slotState < 2 then 19
    elif t.Control &&& 0x200 <> 0 then
        kZero (kAdd out 96<bytes>) 32<bytes>
        setEp s out 3 0 0L
        kWr32 out 0<bytes> ((kRd32 out 0<bytes> &&& 0x07ffffff) ||| (1 <<< 27))
        setSlotState s out 2 1
        1
    else
        let head = contextInput vm t.Parameter 64L<bytes>
        if kIsNull head then 5
        else
            let drop = kRd32 head 0<bytes>
            let add = kRd32 head 4<bytes>
            let entries = (kRd32 head 32<bytes> >>> 27) &&& 31
            let installing = add &&& 8 <> 0
            if drop &&& ~~~8 <> 0 || add &&& ~~~9 <> 0 || add &&& 1 = 0 ||
               entries <> (if installing || (drop = 0 && kRd32 s (ep1 + endpointState) <> 0) then 3 else 1) then 5
            else
                let input = if installing then contextInput vm t.Parameter 160L<bytes> else kptrNull
                let cursor = if kIsNull input then 0L else kRd64 input 136<bytes> &&& ~~~0xeL
                if installing && (cursor <= 1L || (kRd32 input 132<bytes> >>> 3) &&& 7 <> 7 ||
                                  (kRd32 input 132<bytes> >>> 16) &&& 0xffff <> 8 ||
                                  kRd32 input 128<bytes> &&& 0x7c00 <> 0) then 5
                else
                    if installing then
                        epContext out 96<bytes> input 128<bytes>
                        setEp s out 3 1 cursor
                    elif drop <> 0 then
                        kZero (kAdd out 96<bytes>) 32<bytes>
                        setEp s out 3 0 0L
                    kWr32 out 0<bytes> ((kRd32 out 0<bytes> &&& 0x07ffffff) ||| (entries <<< 27))
                    setSlotState s out 3 1
                    1

let private evaluateContext vm s t =
    let out = ctxOutput vm s
    let input = contextInput vm t.Parameter 96L<bytes>
    if kRd32 s slotState < 1 then 19
    elif kIsNull out || kIsNull input || kRd32 input 0<bytes> <> 0 || kRd32 input 4<bytes> &&& ~~~3 <> 0 then 5
    else
        let add = kRd32 input 4<bytes>
        if add &&& 1 <> 0 then
            kWr32 out 4<bytes> ((kRd32 out 4<bytes> &&& ~~~0xffff) ||| (kRd32 input 36<bytes> &&& 0xffff))
            kWr32 out 8<bytes> ((kRd32 out 8<bytes> &&& 0x003fffff) ||| (kRd32 input 40<bytes> &&& ~~~0x003fffff))
        if add &&& 2 <> 0 then
            kWr32 out 36<bytes> ((kRd32 out 36<bytes> &&& 0xffff) ||| (kRd32 input 68<bytes> &&& ~~~0xffff))
        1

let private endpointCommand vm s t typ =
    let ep = (t.Control >>> 16) &&& 31
    if ep <> 1 && ep <> 3 then 12
    else
        let p = epOffset ep
        let status = kRd32 s (p + endpointState)
        if status = 0 then 12
        else
            let out = ctxOutput vm s
            if kIsNull out then 5
            elif typ = 14 && status = 2 then // Reset Endpoint
                setEp s out ep 3 (kRd64 s p)
                1
            elif typ = 15 && status = 1 then // Stop Endpoint
                setEp s out ep 3 (kRd64 s p)
                1
            elif typ = 16 && (status = 3 || status = 4) then // Set TR Dequeue Pointer
                let cursor = t.Parameter &&& ~~~0xeL
                if cursor <= 1L || t.Parameter &&& 0xeL <> 0L || t.Status >>> 16 <> 0 then 5
                else
                    setEp s out ep 3 cursor
                    1
            else 19

let private command vm s t =
    let typ = trbType t
    let slot = (t.Control >>> 24) &&& 255
    let status = kRd32 s slotState
    if typ = 23 then struct (1, 0) // No-op Command
    elif typ = 9 then // Enable Slot
        if status >= 0 || rd s config &&& 255 = 0 then struct (9, 0)
        else
            kWr32 s slotState 0
            struct (1, 1)
    elif slot <> 1 || status < 0 then struct (11, slot)
    else
        let cc =
            match typ with
            | 10 -> // Disable Slot
                kWr32 s slotState -1
                kWr64 s outContext 0L
                kZero (kAdd s ep0) 32<bytes>
                workOff s 10
                resetHid s
                1
            | 11 -> addressDevice vm s t
            | 12 -> configureEndpoint vm s t
            | 13 -> evaluateContext vm s t
            | 14 | 15 | 16 -> endpointCommand vm s t typ
            | 17 -> // Reset Device
                let out = ctxOutput vm s
                if status < 1 then 19
                elif kIsNull out then 5
                else
                    kZero (kAdd out 96<bytes>) 32<bytes>
                    setEp s out 3 0 0L
                    kWr32 out 0<bytes> ((kRd32 out 0<bytes> &&& 0x07ffffff) ||| (1 <<< 27))
                    setEp s out 1 1 (kRd64 s ep0)
                    setSlotState s out 1 0
                    resetHid s
                    1
            | _ -> 5
        struct (cc, slot)

// A bounded batch that ran to exhaustion needs another turn, unlike a
// partial TD or a NAK, which must wait for a doorbell or report.
let private runCommands vm s =
    let mutable budget = trbBudget
    while budget > 0 && eventSpace s > 0 && rd s sts &&& 0x1000 = 0 do
        let t = fetch vm (kRd64 s commandDeq)
        if t.Address <= 0L then
            if t.Address < 0L then hostError s
            kWr64 s commandDeq t.Next
            workOff s 1
            budget <- 0
        else
            let struct (cc, slot) = command vm s t
            kWr64 s commandDeq t.Next
            event vm s 33 slot 0 0 t.Address cc 0
            budget <- budget - 1
    budget = 0 && kRd32 s work &&& 1 <> 0

// HID boot report: modifiers, reserved byte, six usages. Keep independent
// desired state so a full queue cannot lose a key release permanently.
let private keyboardReport s =
    let mutable report = int64 (kRd8 s (keys + 28<bytes>))
    let mutable n = 0
    let mutable offset = 0
    while offset < 28 && n <= 6 do
        let mutable bits = kRd8 s (keys + offset * 1<bytes>)
        let mutable bit = 0
        while bits <> 0 && n <= 6 do
            if bits &&& 1 <> 0 then
                if n < 6 then report <- report ||| (int64 (offset * 8 + bit) <<< (16 + n * 8))
                n <- n + 1
            bits <- bits >>> 1
            bit <- bit + 1
        offset <- offset + 1
    if n > 6 then (report &&& 0xffL) ||| 0x0101010101010000L else report

let private addReport s report =
    let n = kRd32 s reportCount
    if n < reportCapacity then
        let tail = (kRd32 s reportHead + n) % reportCapacity
        kWr64 s (reports + tail * 8<bytes>) report
        kWr64 s reportLast report
        kWr32 s reportCount (n + 1)

let private updateReport s =
    if kRd8 s hidConfig <> 0 && kRd32 s reportCount < reportCapacity then
        let report = keyboardReport s
        if report <> kRd64 s reportLast then addReport s report

let private advanceIdle vm s now =
    let idle = kRd8 s hidIdle
    kWr64 s hidDeadline (if idle = 0 then 0L else now + hvNsToTsc vm (4000000L * int64 idle))

let private hidReport =
    "\u0005\u0001\u0009\u0006\u00a1\u0001\u0005\u0007\u0019\u00e0\u0029\u00e7\u0015\u0000\u0025\u0001\u0075\u0001\u0095\u0008\u0081\u0002\u0095\u0001\u0075\u0008\u0081\u0001\u0095\u0005\u0075\u0001\u0005\u0008\u0019\u0001\u0029\u0005\u0091\u0002\u0095\u0001\u0075\u0003\u0091\u0001\u0095\u0006\u0075\u0008\u0015\u0000\u0026\u00df\u0000\u0005\u0007\u0019\u0000\u002a\u00df\u0000\u0081\u0000\u00c0"
let private hidDescriptor = "\u0009\u0021\u0011\u0001\u0000\u0001\u0022\u0041\u0000"
let private deviceDescriptor = "\u0012\u0001\u0000\u0002\u0000\u0000\u0000\u0008\u0036\u001b\u0001\u0000\u0000\u0001\u0001\u0002\u0000\u0001"
let private configDescriptor =
    "\u0009\u0002\u0022\u0000\u0001\u0001\u0000\u0080\u0032\u0009\u0004\u0000\u0000\u0001\u0003\u0001\u0001\u0000\u0009\u0021\u0011\u0001\u0000\u0001\u0022\u0041\u0000\u0007\u0005\u0081\u0003\u0008\u0000\u000a"
let private languageDescriptor = "\u0004\u0003\u0009\u0004"
let private vendorDescriptor = "\u0008\u0003F\u0000S\u0000C\u0000"
let private productDescriptor = "\u0022\u0003F\u0000S\u0000C\u0000 \u0000U\u0000S\u0000B\u0000 \u0000K\u0000e\u0000y\u0000b\u0000o\u0000a\u0000r\u0000d\u0000"

// USB control replies: descriptor bytes or packed scalar bytes, length,
// and a deferred side effect (no device state change until a valid TD).
let private usbRequest s setup =
    let typ = int setup &&& 255
    let req = int (setup >>> 8) &&& 255
    let value = int (setup >>> 16) &&& 0xffff
    let index = int (setup >>> 32) &&& 0xffff
    let len = int (setup >>> 48) &&& 0xffff
    if req = 6 && (typ = 0x80 || typ = 0x81) then
        let text =
            match typ, value, index with
            | 0x80, 0x0100, 0 -> deviceDescriptor
            | 0x80, 0x0200, 0 -> configDescriptor
            | 0x80, 0x0300, 0 -> languageDescriptor
            | 0x80, 0x0301, 0x0409 -> vendorDescriptor
            | 0x80, 0x0302, 0x0409 -> productDescriptor
            | 0x81, 0x2100, 0 -> hidDescriptor
            | 0x81, 0x2200, 0 -> hidReport
            | _ -> ""
        struct (text, 0L, (if text = "" then -1 else text.Length), 0)
    elif typ = 0x80 && req = 8 && value = 0 && index = 0 then struct ("", int64 (kRd8 s hidConfig), 1, 0)
    elif typ = 0x00 && req = 9 && value <= 1 && index = 0 && len = 0 then struct ("", 0L, 0, 1)
    elif req = 0 && value = 0 && ((typ = 0x80 && index = 0) || (typ = 0x81 && index = 0) ||
                                  (typ = 0x82 && (index = 0 || index = 0x81))) then struct ("", 0L, 2, 0)
    elif typ = 0x81 && req = 10 && value = 0 && index = 0 then struct ("", 0L, 1, 0)
    elif typ = 0x01 && req = 11 && value = 0 && index = 0 && len = 0 then struct ("", 0L, 0, 0)
    elif typ = 0x02 && req = 1 && value = 0 && index = 0x81 && len = 0 then struct ("", 0L, 0, 0)
    elif typ = 0xa1 && index = 0 then
        match req, value with
        | 1, 0x0100 -> struct ("", keyboardReport s, 8, 0)
        | 1, 0x0200 -> struct ("", int64 (kRd8 s hidLeds), 1, 0)
        | 2, 0 -> struct ("", int64 (kRd8 s hidIdle), 1, 0)
        | 3, 0 -> struct ("", int64 (kRd8 s hidProtocol), 1, 0)
        | _ -> struct ("", 0L, -1, 0)
    elif typ = 0x21 && index = 0 then
        if req = 9 && value = 0x0200 && len = 1 then struct ("", 0L, 1, 2)
        elif req = 10 && value &&& 255 = 0 && len = 0 then struct ("", 0L, 0, 3)
        elif req = 11 && value <= 1 && len = 0 then struct ("", 0L, 0, 4)
        else struct ("", 0L, -1, 0)
    else struct ("", 0L, -1, 0)

// Stage visitation snapshots guest descriptors once; data spans are checked
// in full before the device changes state or publishes any completion.
let private saveFragment vm s i t input =
    let len = trbLength t
    let immediate = t.Control &&& 64 <> 0
    if immediate && (input || len > 8) then false
    elif not immediate && len > 0 && not (dmaRange vm t.Parameter (int64 len * 1L<bytes>)) then false
    else
        let at = scratch + i * 24<bytes>
        kWr64 s at t.Parameter
        kWr32 s (at + 8<bytes>) (if immediate then ~~~len else len)
        kWr32 s (at + 12<bytes>) t.Control
        kWr64 s (at + 16<bytes>) t.Address
        true

let private copyReply vm s fragments (text: string) value total =
    let packed = text.Length = 0
    let mutable actual = 0
    let mutable i = 0
    let mutable okay = true
    while i < fragments && actual < total && okay do
        let at = scratch + i * 24<bytes>
        let take = min (total - actual) (kRd32 s (at + 8<bytes>))
        let mutable addr = kRd64 s at
        let mutable done_ = 0
        while done_ < take && okay do
            let chunk = min (take - done_) (0x200000 - int (addr &&& 0x1fffffL))
            let p = host vm addr (int64 chunk * 1L<bytes>)
            if kIsNull p then okay <- false
            else
                let mutable j = 0
                while j < chunk do
                    let b = if packed then int (value >>> (8 * actual)) &&& 255 else strCharUnchecked text actual
                    kWr8 p (j * 1<bytes>) b
                    actual <- actual + 1
                    j <- j + 1
                addr <- addr + int64 chunk
                done_ <- done_ + chunk
        i <- i + 1
    okay && actual = total

let private shortFragment s count actual =
    let mutable i = 0
    let mutable used = actual
    let mutable addr = 0L
    while i < count && addr = 0L do
        let at = scratch + i * 24<bytes>
        let len = kRd32 s (at + 8<bytes>)
        if used < len && kRd32 s (at + 12<bytes>) &&& 4 <> 0 then addr <- kRd64 s (at + 16<bytes>)
        else used <- max 0 (used - len)
        i <- i + 1
    addr

let private transferError vm s ep t cc residual =
    let out = ctxOutput vm s
    if kIsNull out then
        hostError s
        workOff s (1 <<< ep)
    else setEp s out ep (if cc = 5 then 4 else 2) (t.Address ||| (t.Next &&& 1L))
    event vm s 32 1 ep 0 t.Address cc residual

let private applyRequest vm s setup action fragments =
    let value = int (setup >>> 16) &&& 0xffff
    if action = 1 then
        kWr8 s hidConfig value
        kWr64 s reportLast 0L
        kWr32 s reportHead 0
        kWr32 s reportCount 0
        updateReport s
    elif action = 2 && fragments > 0 then
        let addr = kRd64 s scratch
        let led =
            if kRd32 s (scratch + 8<bytes>) < 0 then int addr
            else
                let p = host vm addr 1L<bytes>
                if kIsNull p then 0 else kRd8 p 0<bytes>
        kWr8 s hidLeds (led &&& 31)
    elif action = 3 then
        kWr8 s hidIdle (value >>> 8)
        advanceIdle vm s (int64 (cycles ()))
    elif action = 4 then kWr8 s hidProtocol value

let private controlTd vm s first =
    let setup = first.Parameter
    let requested = int (setup >>> 48) &&& 0xffff
    let input = setup &&& 128L <> 0L
    let trt = (first.Control >>> 16) &&& 3
    if trbType first = 8 then // No-op Transfer TRB
        kWr64 s ep0 first.Next
        if first.Control &&& 32 <> 0 then event vm s 32 1 1 0 first.Address 1 0
        true
    elif trbType first <> 2 || trbLength first <> 8 || first.Control &&& 64 = 0 ||
         trt <> (if requested = 0 then 0 elif input then 3 else 2) then
        transferError vm s 1 first 5 0
        false
    else
        let mutable t = fetch vm first.Next
        let mutable count = 0
        let mutable bytes = 0
        let mutable valid = true
        while t.Address > 0L && trbType t <> 4 && valid && count < trbBudget do
            let typ = trbType t
            valid <- (if count = 0 then typ = 3 && (t.Control &&& 0x10000 <> 0) = input else typ = 1) &&
                     saveFragment vm s count t input
            if valid then
                bytes <- bytes + trbLength t
                count <- count + 1
                t <- fetch vm t.Next
        if t.Address = 0L then false
        elif t.Address < 0L || not valid || trbType t <> 4 || bytes <> requested ||
             trbLength t <> 0 || (t.Control &&& 0x10000 <> 0) = (input && requested <> 0) then
            if t.Address < 0L then transferError vm s 1 first 5 requested
            else transferError vm s 1 t 5 requested
            false
        else
            let struct (text, value, len, action) = usbRequest s setup
            let actual = min len requested
            let short = if actual >= 0 && actual < requested then shortFragment s count actual else 0L
            if short <> 0L && t.Control &&& 32 <> 0 && eventSpace s < 2 then false
            elif len < 0 then
                transferError vm s 1 first 6 requested
                false
            elif input && not (copyReply vm s count text value actual) then
                transferError vm s 1 first 2 requested
                false
            else
                applyRequest vm s setup action count
                kWr64 s ep0 t.Next
                if short <> 0L then event vm s 32 1 1 0 short 13 (requested - actual)
                if t.Control &&& 32 <> 0 then event vm s 32 1 1 0 t.Address 1 0
                true

let private interruptTd vm s first =
    let mutable t = first
    let mutable count = 0
    let mutable bytes = 0
    let mutable valid = true
    let mutable done_ = false
    while t.Address > 0L && valid && not done_ && count < trbBudget do
        match trbType t with
        | 1 ->
            valid <- saveFragment vm s count t true
            bytes <- bytes + trbLength t
            count <- count + 1
        | 7 | 8 -> () // Event Data and No-op Transfer
        | _ -> valid <- false
        done_ <- t.Control &&& 16 = 0
        if valid && not done_ then t <- fetch vm t.Next
    if t.Address = 0L then false
    elif t.Address < 0L || not done_ || not valid then
        transferError vm s 3 (if t.Address < 0L then first else t) 5 bytes
        false
    elif count = 0 then
        kWr64 s ep1 t.Next
        if t.Control &&& 32 <> 0 then
            if trbType t = 7 then event vm s 32 1 3 4 t.Parameter 1 0
            else event vm s 32 1 3 0 t.Address 1 0
        true
    elif kRd32 s reportCount = 0 then
        kWr32 s keyboardNak 1 // NAK without advancing the TD.
        false
    else
        kWr32 s keyboardNak 0
        let head = kRd32 s reportHead
        let report = kRd64 s (reports + head * 8<bytes>)
        let actual = min bytes 8
        let short = if actual < bytes then shortFragment s count actual else 0L
        if not (copyReply vm s count "" report actual) then
            transferError vm s 3 first 2 bytes
            false
        else
            kWr64 s ep1 t.Next
            kWr32 s reportHead ((head + 1) % reportCapacity)
            kWr32 s reportCount (kRd32 s reportCount - 1)
            updateReport s
            advanceIdle vm s (int64 (cycles ()))
            let cc = if actual < bytes then 13 else 1
            if t.Control &&& 32 <> 0 && trbType t = 7 then event vm s 32 1 3 4 t.Parameter cc actual
            elif short <> 0L then event vm s 32 1 3 0 short 13 (bytes - actual)
            elif t.Control &&& 32 <> 0 then event vm s 32 1 3 0 t.Address cc (bytes - actual)
            true

let private runEndpoint vm s ep =
    let p = epOffset ep
    let mutable budget = trbBudget
    while budget > 0 && eventSpace s > 0 && rd s sts &&& 0x1000 = 0 do
        let t = fetch vm (kRd64 s p)
        if t.Address < 0L then
            hostError s
            workOff s (1 <<< ep)
            budget <- 0
        elif t.Address = 0L then
            kWr64 s p t.Next
            workOff s (1 <<< ep)
            budget <- 0
        elif (if ep = 1 then controlTd vm s t else interruptTd vm s t) then budget <- budget - 1
        else budget <- -1
    budget = 0 && kRd32 s work &&& (1 <<< ep) <> 0

let xhciService vm =
    let s = state vm
    let mutable more = false
    let mutable due = 0L
    if running s && rd s sts &&& 0x1000 = 0 && pciBusMaster vm pciSlot then
        if kRd32 s eventCount = 0 && rd64 s erstba <> 0L then loadEventRing vm s
        if kRd32 s portPending <> 0 && eventSpace s > 0 then
            kWr32 s portPending 0
            wr s sts (rd s sts ||| 0x10)
            event vm s 34 0 0 0 (1L <<< 24) 1 0
        let stopped = kRd32 s commandStop
        if stopped <> 0 && eventSpace s > 0 then
            kWr32 s commandStop 0
            event vm s 33 0 0 0 (kRd64 s commandDeq &&& ~~~0xfL) stopped 0
        if kRd32 s work &&& 1 <> 0 then more <- runCommands vm s
        if rd s portsc &&& 0x1e3 = 3 then
            let idle = kRd64 s hidDeadline
            if kRd8 s hidConfig <> 0 && idle <> 0L && kRd32 s reportCount = 0 && int64 (cycles ()) >= idle then
                addReport s (kRd64 s reportLast)
            if kRd32 s work &&& 2 <> 0 then more <- runEndpoint vm s 1 || more
            if kRd8 s hidConfig <> 0 && kRd32 s work &&& 8 <> 0 &&
               (kRd32 s keyboardNak = 0 || kRd32 s reportCount > 0) then more <- runEndpoint vm s 3 || more
            if kRd8 s hidConfig <> 0 && kRd32 s reportCount = 0 then due <- kRd64 s hidDeadline
        raiseInterrupt vm s
    if more && eventSpace s > 0 && rd s sts &&& 0x1000 = 0 then int64 (cycles ()) else due

let private xhciPoll vm = xhciService vm |> ignore

let private usage code =
    if code >= 2 && code <= 11 then code + 28
    elif code >= 16 && code <= 25 then int "QWERTYUIOP".[code - 16] - 61
    elif code >= 30 && code <= 38 then int "ASDFGHJKL".[code - 30] - 61
    elif code >= 44 && code <= 50 then int "ZXCVBNM".[code - 44] - 61
    elif code >= 59 && code <= 68 then code - 1
    elif code >= 183 && code <= 194 then code - 79
    else
        match code with
        | 1 -> 41 | 12 -> 45 | 13 -> 46 | 14 -> 42 | 15 -> 43
        | 26 -> 47 | 27 -> 48 | 28 -> 40 | 29 -> 224
        | 39 -> 51 | 40 -> 52 | 41 -> 53 | 42 -> 225 | 43 -> 49
        | 51 -> 54 | 52 -> 55 | 53 -> 56 | 54 -> 229 | 55 -> 85 | 56 -> 226 | 57 -> 44 | 58 -> 57
        | 69 -> 83 | 70 -> 71 | 71 -> 95 | 72 -> 96 | 73 -> 97 | 74 -> 86
        | 75 -> 92 | 76 -> 93 | 77 -> 94 | 78 -> 87 | 79 -> 89 | 80 -> 90 | 81 -> 91 | 82 -> 98 | 83 -> 99
        | 86 -> 100 | 87 -> 68 | 88 -> 69 | 96 -> 88 | 97 -> 228 | 98 -> 84 | 99 -> 70 | 100 -> 230
        | 102 -> 74 | 103 -> 82 | 104 -> 75 | 105 -> 80 | 106 -> 79 | 107 -> 77 | 108 -> 81 | 109 -> 78
        | 110 -> 73 | 111 -> 76 | 117 -> 103 | 119 -> 72 | 121 -> 133 | 125 -> 227 | 126 -> 231 | 127 -> 101
        | _ -> 0

let xhciKey vm evdev value =
    let u = usage evdev
    if u <> 0 && (value = 0 || value = 1) then
        let s = state vm
        let at = keys + (u >>> 3) * 1<bytes>
        let bit = 1 <<< (u &&& 7)
        let old = kRd8 s at
        let next = if value = 1 then old ||| bit else old &&& ~~~bit
        if next <> old then
            kWr8 s at next
            updateReport s
            xhciPoll vm

let xhciReleaseKeys vm =
    let s = state vm
    kZero (kAdd s keys) 29<bytes>
    updateReport s
    xhciPoll vm

let private writePort s x mask =
    let old = rd s portsc
    let rw = 0x0e00c200 &&& mask // power, indicators and wake enables
    let mutable next = ((old &&& ~~~rw) ||| (x &&& rw)) &&& ~~~(x &&& 0x00fe0002)
    let mutable change = 0
    if next &&& 0x200 = 0 then
        if old &&& 0x200 <> 0 then resetHid s
        next <- next &&& ~~~0x1de3
    elif old &&& 0x200 = 0 then
        next <- next ||| 0x4e1
        change <- 0x20000
    if x &&& 0x10 <> 0 && next &&& 0x201 = 0x201 then
        resetHid s
        next <- (next &&& ~~~0x1f0) ||| 2
        change <- change ||| 0x200000
    elif x &&& 0x10000 <> 0 && next &&& 2 <> 0 then
        let link = x &&& 0x1e0
        let was = old &&& 0x1e0
        if link = 0 || link = 0x60 || link = 0x1e0 then
            next <- (next &&& ~~~0x1e0) ||| link
            if link = 0 && was <> 0 then change <- change ||| 0x400000
    wr s portsc next
    if change <> 0 then portChange s change

let private readReg vm s off =
    match off with
    | 0x00 -> 0x01000040 // HCIVERSION 1.0, CAPLENGTH 0x40
    | 0x04 -> 0x01000101 // one port, one interrupter, one slot
    | 0x08 -> 0 // no scratchpads, one event ring segment
    | 0x10 -> 0x00080009 // XECP=0x20, port power control, AC64, 32-byte contexts
    | 0x14 -> 0x2000 // doorbells
    | 0x18 -> 0x1000 // runtime
    | 0x20 -> 0x02000002 // Supported Protocol, USB 2.0, end of list
    | 0x24 -> 0x20425355 // "USB "
    | 0x28 -> 0x00000101 // protocol covers port 1; standard speed IDs
    | 0x40 | 0x44 | 0x54 | 0x70 | 0x74 | 0x78 | 0x440 | 0x1020 | 0x1024 | 0x1028
    | 0x1030 | 0x1034 | 0x1038 | 0x103c -> rd s (off * 1<bytes>)
    | 0x48 -> 1 // 4 KiB pages
    | 0x58 -> kRd32 s commandRunning <<< 3 // CRCR pointer is write-only
    | 0x1000 ->
        if not (running s) then 0
        else int (hvTscToNs vm (int64 (cycles ()) - kRd64 s frameStart) / 125000L) &&& 0x3fff
    | _ -> 0

let private readLane vm s offset size =
    let shift = (offset &&& 3) * 8
    let word = int64 (readReg vm s (offset &&& ~~~3)) &&& 0xffffffffL
    (word >>> shift) &&& ((1L <<< (size * 8)) - 1L)

let xhciRead vm offset size =
    let s = state vm
    if size = 8 && offset &&& 7 = 0 then readLane vm s offset 4 ||| (readLane vm s (offset + 4) 4 <<< 32)
    elif (size = 1 || size = 2 || size = 4) && offset &&& (size - 1) = 0 then readLane vm s offset size
    else -1L

let private writeReg vm s off value mask =
    let offset = off * 1<bytes>
    match off with
    | 0x40 ->
        let old = rd s cmd
        let next = (old &&& ~~~mask) ||| value
        if value &&& 2 <> 0 then xhciReset vm
        else
            if next &&& 1 <> 0 then
                if old &&& 1 = 0 then kWr64 s frameStart (int64 (cycles ()))
                wr s sts (rd s sts &&& ~~~1)
            else
                wr s sts (rd s sts ||| 1)
                kWr32 s commandRunning 0
                workOff s 1
            if value &&& 0x200 <> 0 then wr s sts (rd s sts ||| 0x400)
            wr s cmd (next &&& 0xc0d)
    | 0x44 -> wr s sts (rd s sts &&& ~~~(value &&& 0x41c))
    | 0x54 -> wr s dnctrl (((rd s dnctrl &&& ~~~mask) ||| value) &&& 0xffff)
    | 0x58 | 0x5c ->
        if kRd32 s commandRunning <> 0 && value &&& 6 <> 0 && off = 0x58 then
            workOff s 1
            kWr32 s commandRunning 0
            kWr32 s commandStop (if value &&& 4 <> 0 then 25 else 24)
        elif kRd32 s commandRunning = 0 then
            let x = (rd s offset &&& ~~~mask) ||| value
            wr s offset (if off = 0x58 then x &&& ~~~62 else x)
            if off = 0x5c then kWr64 s commandDeq (rd64 s crcr)
    | 0x70 | 0x74 ->
        let x = (rd s offset &&& ~~~mask) ||| value
        wr s offset (if off = 0x70 then x &&& ~~~63 else x)
    | 0x78 -> wr s config (min 1 (((rd s config &&& ~~~mask) ||| value) &&& 255))
    | 0x440 -> writePort s value mask
    | 0x1020 ->
        let old = rd s iman
        wr s iman ((((old &&& ~~~mask) ||| value) &&& 2) ||| ((old &&& ~~~value) &&& 1))
    | 0x1024 -> wr s imod ((rd s imod &&& ~~~mask) ||| value)
    | 0x1028 ->
        wr s erstsz (((rd s erstsz &&& ~~~mask) ||| value) &&& 0xffff)
        kWr32 s eventCount 0
    | 0x1030 | 0x1034 ->
        let x = (rd s offset &&& ~~~mask) ||| value
        wr s offset (if off = 0x1030 then x &&& ~~~63 else x)
        if off = 0x1034 then kWr32 s eventCount 0
    | 0x1038 ->
        let old = rd s erdp
        wr s erdp (((old &&& ~~~mask) ||| value) &&& ~~~15 ||| (old &&& ~~~value &&& 8))
        // An event may have arrived while EHB was set and after the driver's
        // last cycle-bit check. Rearm if the consumer did not retire it.
        if value &&& 8 <> 0 && kRd32 s eventCount <> 0 && eventSpace s < kRd32 s eventCount - 1 then
            wr s iman (rd s iman ||| 1)
    | 0x103c -> wr s offset ((rd s offset &&& ~~~mask) ||| value)
    | 0x2000 ->
        if running s && value &&& 0xff = 0 && kRd64 s commandDeq > 1L && kRd32 s commandStop = 0 then
            kWr32 s commandRunning 1
            workOn s 1
    | 0x2004 ->
        let ep = value &&& 255
        if running s && (ep = 1 || ep = 3) && value >>> 16 = 0 then
            let at = epOffset ep
            let status = kRd32 s (at + endpointState)
            if status = 1 then workOn s (1 <<< ep)
            elif status = 3 && pciBusMaster vm pciSlot then
                let out = ctxOutput vm s
                if not (kIsNull out) then
                    setEp s out ep 1 (kRd64 s at)
                    workOn s (1 <<< ep)
    | _ -> ()

let private writeLane vm s offset size (value: int64) =
    let shift = (offset &&& 3) * 8
    let mask = int (((1L <<< (size * 8)) - 1L) <<< shift)
    writeReg vm s (offset &&& ~~~3) ((int value <<< shift) &&& mask) mask

let xhciWrite vm offset size (value: int64) =
    let s = state vm
    if size = 8 && offset &&& 7 = 0 then
        writeLane vm s offset 4 value
        writeLane vm s (offset + 4) 4 (value >>> 32)
    elif (size = 1 || size = 2 || size = 4) && offset &&& (size - 1) = 0 then
        writeLane vm s offset size value
    xhciPoll vm
