module PciSlots

// One owner per empty root port. The child gets two ECAM function pages and
// the root port's reserved, non-prefetchable memory window, not a PCI bus.
// Only the no-DMA station-address driver below can bind a function here.
type private RootSlot =
    { Port: Bdf
      Root: PciConfigPage
      Endpoint: PciConfigPage
      EndpointBdf: Bdf
      Express: int<regoff>
      Aer: int<regoff>
      MemoryStart: PAddr
      MemoryEnd: PAddr }

type private Station = { Generation: int; Registers: MmioBase; Low: int; High: int }

type private SlotState =
    | Empty
    | Training of Deadline
    | Bound of Station
    | Unbound
    | Ejecting

let private log slot =
    putS "[PCIE SLOT] port="
    putd (bdfDev slot.Port)
    if bdfFn slot.Port <> 0 then
        putc 46
        putd (bdfFn slot.Port)

let private pause ms = syncUntil Never (deadlineInMs ms) |> ignore
let private slotControl slot = slot.Express + 0x18<regoff>
let private slotStatus slot = slot.Express + 0x1A<regoff>
let private endpointPresent slot = configRead16 slot.Endpoint 0<regoff> <> 0xFFFF

// Take the bridge window as a capability, and accept only 32-bit memory BARs
// of the specific supported device, all contained within that window.
let private assignBar slot (off: int<regoff>) (first: PAddr) =
    let cfg = slot.Endpoint
    let old = configRead32 cfg off
    if old &&& 7 <> 0 then None
    else
        configWrite32 cfg off -1
        let mask = configRead32 cfg off &&& ~~~15
        configWrite32 cfg off old
        let bytes = -(int64 mask) * 1L<bytes>
        if mask = 0 || bytes < 16L<bytes> || int64 bytes &&& (int64 bytes - 1L) <> 0L then None
        else
            let start = (int64 first + int64 bytes - 1L) &&& ~~~(int64 bytes - 1L)
            let finish = start + int64 bytes
            if finish > int64 slot.MemoryEnd then None
            else
                configWrite32 cfg off (sx32 start)
                Some (struct (paddrOf start, paddrOf finish, bytes))

let private disableStation slot =
    if endpointPresent slot then
        let cfg = slot.Endpoint
        configWrite16 cfg 4<regoff> ((configRead16 cfg 4<regoff> ||| 0x400) &&& ~~~7)
        configRead16 cfg 4<regoff> |> ignore

let private readStation (r: MmioBase) =
    let lo = regRd32 r 0x5400<regoff>
    let hi = regRd32 r 0x5404<regoff>
    if hi = -1 || hi >= 0 || lo &&& 1 <> 0 || (lo = 0 && hi &&& 0xFFFF = 0) then None
    else Some (struct (lo, hi &&& 0xFFFF))

let private startStation slot generation =
    let cfg = slot.Endpoint
    if configRead32 cfg 0<regoff> <> 0x10D38086 || configRead8 cfg 0x0E<regoff> <> 0 then None
    else
        disableStation slot
        match assignBar slot 0x10<regoff> slot.MemoryStart with
        | Some (struct (first, next, bytes)) when bytes >= 0x5408L<bytes> ->
            match assignBar slot 0x14<regoff> next with
            | Some (struct (_, last, _)) ->
                match assignBar slot 0x1C<regoff> last with
                | Some _ ->
                    configWrite16 slot.Root 4<regoff> (configRead16 slot.Root 4<regoff> ||| 2)
                    configWrite16 cfg 4<regoff> (configRead16 cfg 4<regoff> ||| 2)
                    let r = mmioOf (int64 (kvaOfPaddr first))
                    match readStation r with
                    | Some (struct (lo, hi)) -> Some { Generation = generation; Registers = r; Low = lo; High = hi }
                    | None ->
                        disableStation slot
                        None
                | None -> None
            | None -> None
        | _ -> None

let private logStation slot action station =
    log slot; putS action; putS " generation="; putd station.Generation; putS " mac="
    putx8 station.Low; putc 58; putx8 (station.Low >>> 8); putc 58
    putx8 (station.Low >>> 16); putc 58; putx8 (station.Low >>> 24); putc 58
    putx8 station.High; putc 58; putx8 (station.High >>> 8); nl ()

let private setPower slot on =
    let ctrl = configRead16 slot.Root (slotControl slot) &&& ~~~0x700
    // Power controller bit plus the power indicator. Both start/complete
    // transitions work with native slot control, not ACPI eject methods.
    configWrite16 slot.Root (slotControl slot) (ctrl ||| (if on then 0x100 else 0x700))

let private clearErrors cfg aer =
    if aer >= 0x100<regoff> && aer <= 0xFE0<regoff> then
        let unc = configRead32 cfg (aer + 4<regoff>)
        let cor = configRead32 cfg (aer + 0x10<regoff>)
        if unc <> 0 then configWrite32 cfg (aer + 4<regoff>) unc
        if cor <> 0 then configWrite32 cfg (aer + 0x10<regoff>) cor

let private reset slot station =
    // No buffers, asynchronous I/O, interrupts or DMA were delegated to this
    // driver. Revoke register use first, then reset only this secondary bus.
    disableStation slot
    let ctl = configRead16 slot.Root 0x3E<regoff>
    configWrite16 slot.Root 0x3E<regoff> (ctl ||| 0x40)
    pause 2L<ms>
    configWrite16 slot.Root 0x3E<regoff> ctl
    pause 120L<ms>
    match startStation slot station.Generation with
    | Some recovered when recovered.Low = station.Low && recovered.High = station.High ->
        logStation slot " AER recovered" recovered
        Bound recovered
    | Some _ ->
        disableStation slot
        logStation slot " detach" station
        Unbound
    | None ->
        logStation slot " detach" station
        Unbound

let private serviceErrors slot state =
    if slot.Aer = 0<regoff> then state
    else
        let cfg = slot.Root
        let statusOff = slot.Aer + 0x30<regoff>
        let uncOff = slot.Aer + 4<regoff>
        let corOff = slot.Aer + 0x10<regoff>
        let status = configRead32 cfg statusOff &&& 0x7F
        let unc = configRead32 cfg uncOff
        let cor = configRead32 cfg corOff
        // The originating port latches its own AER status even when Q35
        // does not report a Root Error event with IRQ delivery disabled.
        if status = 0 && unc = 0 && cor = 0 then state
        else
            let source = if status <> 0 then configRead32 cfg (slot.Aer + 0x34<regoff>) else 0
            let owns b = b = int slot.Port || b = int slot.EndpointBdf
            let uncorrectable = unc &&& ~~~(configRead32 cfg (uncOff + 4<regoff>)) <> 0 ||
                                (status &&& 4 <> 0 && owns ((source >>> 16) &&& 0xFFFF))
            let corrected = cor &&& ~~~(configRead32 cfg (corOff + 4<regoff>)) <> 0 ||
                            (status &&& 1 <> 0 && owns (source &&& 0xFFFF))
            if unc <> 0 then configWrite32 cfg uncOff unc
            if cor <> 0 then configWrite32 cfg corOff cor
            match state with
            | Bound _ when
                (status &&& 4 <> 0 && ((source >>> 16) &&& 0xFFFF) = int slot.EndpointBdf ||
                 status &&& 1 <> 0 && (source &&& 0xFFFF) = int slot.EndpointBdf) && endpointPresent slot ->
                clearErrors slot.Endpoint (configFindExtendedCapability slot.Endpoint 1)
            | _ -> ()
            if status <> 0 then configWrite32 cfg statusOff status
            match state with
            | Bound station when uncorrectable ->
                log slot; putS " AER uncorrectable\n"
                reset slot station
            | Bound station when corrected ->
                match readStation station.Registers with
                | Some (struct (lo, hi)) when lo = station.Low && hi = station.High ->
                    logStation slot " AER corrected" station
                    state
                | _ -> reset slot station
            | _ -> state

// Program the parent port, never the newly attached endpoint. PCIe and
// AER may select different MSI-X entries; a single owner drains both.
let private route slot =
    let b = slot.Port
    let cfg = slot.Root
    let ctrl = configRead16 cfg (slotControl slot)
    configWrite16 cfg (slotControl slot) (ctrl &&& ~~~0x103F)
    if slot.Aer <> 0<regoff> then configWrite32 cfg (slot.Aer + 0x2C<regoff>) 0
    configWrite16 cfg 4<regoff> (configRead16 cfg 4<regoff> ||| 0x402)
    let w = irqWaitAlloc ()
    let vector = irqWaitVector w
    let dest = rtLapicId ()
    let count = msixCount b
    let hp = (configRead16 cfg (slot.Express + 2<regoff>) >>> 9) &&& 31
    let err = if slot.Aer = 0<regoff> then hp else (configRead32 cfg (slot.Aer + 0x30<regoff>) >>> 27) &&& 31
    if hp < count && err < count && msixOn b then
        msixSetVector b hp vector dest
        if err <> hp then msixSetVector b err vector dest
        w
    elif msiProgram b vector dest then w
    else
        irqWaitFree w true |> ignore
        0<irqwait>

let private run (slot, irq) =
    let wake = WaitIrq irq
    let ctrl = configRead16 slot.Root (slotControl slot)
    if slot.Aer <> 0<regoff> then
        configWrite32 slot.Root (slot.Aer + 0x2C<regoff>) 0
        clearErrors slot.Root slot.Aer
        let statusOff = slot.Aer + 0x30<regoff>
        configWrite32 slot.Root statusOff (configRead32 slot.Root statusOff &&& 0x7F)
        configWrite16 slot.Root (slot.Express + 8<regoff>) (configRead16 slot.Root (slot.Express + 8<regoff>) ||| 0xF)
        configWrite32 slot.Root (slot.Aer + 0x2C<regoff>) 7
    configWrite16 slot.Root (slotControl slot) (ctrl ||| 0x1029)
    log slot; putS " ready bus="; putd (bdfBus slot.EndpointBdf); nl ()
    let mutable state = Empty
    let mutable generation = 0
    while true do
        let status = configRead16 slot.Root (slotStatus slot)
        let present = status &&& 0x40 <> 0
        let attention = status &&& 1 <> 0
        if status &&& 0x11F <> 0 then configWrite16 slot.Root (slotStatus slot) (status &&& 0x11F)
        if not present then
            match state with
            | Bound station -> logStation slot " detach" station
            | _ -> ()
            state <- Empty
        else
            match state with
            | Empty ->
                // Q35 can send both Presence Detect Changed and Attention
                // Button Press for insertion. Only an established slot can eject.
                setPower slot true
                state <- Training (deadlineInMs 1000L<ms>)
            | Bound station when attention ->
                disableStation slot
                setPower slot false
                state <- if configRead16 slot.Root (slotStatus slot) &&& 0x40 = 0 then Empty else Ejecting
                logStation slot " detach" station
            | Training _
            | Unbound when attention ->
                setPower slot false
                state <- if configRead16 slot.Root (slotStatus slot) &&& 0x40 = 0 then Empty else Ejecting
            | Training _ when endpointPresent slot ->
                match startStation slot (generation + 1) with
                | Some station ->
                    generation <- station.Generation
                    state <- Bound station
                    logStation slot " attach" station
                | None ->
                    state <- Unbound
                    log slot; putS " not bound\n"
            | Training limit when deadlinePassed limit ->
                state <- Unbound
                log slot; putS " link unavailable\n"
            | Bound station when not (endpointPresent slot) ->
                state <- Unbound
                logStation slot " detach" station
            | _ -> ()
        state <- serviceErrors slot state
        let until =
            match state with
            | Training limit -> limit
            | _ -> deadlineNever
        syncUntil wake until |> ignore

let private discover ecam port =
    match pciEcamFunction ecam port with
    | Some root when configRead8 root 0xE<regoff> &&& 0x7F = 1 ->
        let express = configFindCapability root 0x10
        let flags = configRead16 root (express + 2<regoff>)
        let slotCap = configRead32 root (express + 0x14<regoff>)
        let buses = configRead32 root 0x18<regoff>
        let secondary = (buses >>> 8) &&& 255
        let primary = buses &&& 255
        let subordinate = (buses >>> 16) &&& 255
        if express = 0<regoff> || express > 0xE4<regoff> || flags &&& 0x1F0 <> 0x140 || slotCap &&& 0x42 <> 0x42 ||
           primary <> bdfBus port || secondary <= primary || subordinate <> secondary ||
           configRead16 root (express + 0x1A<regoff>) &&& 0x40 <> 0 then None
        else
            let endpointBdf = bdfOf secondary 0 0
            match pciEcamFunction ecam endpointBdf with
            | Some endpoint when configRead16 endpoint 0<regoff> = 0xFFFF ->
                let window = configRead32 root 0x20<regoff>
                let first = int64 (window &&& 0xFFF0) <<< 16
                let finish = (int64 ((window >>> 16) &&& 0xFFF0) <<< 16) + 0x100000L
                if first = 0L || finish <= first || finish - first > 0x7FFFFFFFL then None
                else
                    let aer = configFindExtendedCapability root 1
                    Some
                        { Port = port
                          Root = root
                          Endpoint = endpoint
                          EndpointBdf = endpointBdf
                          Express = express
                          Aer = if aer <= 0xFC8<regoff> then aer else 0<regoff>
                          MemoryStart = paddrOf first
                          MemoryEnd = paddrOf finish }
            | _ -> None
    | _ -> None

// Native slot control requires platform ownership. This composer accepts it
// only when explicitly delegated by the boot platform: one count byte then
// that many bus-0 PCI devfn bytes. No _OSC/native claim is assumed otherwise.
let boot ecam selector =
    match ecam with
    | Some window when selector <> 0 ->
        fwcfgSel selector
        let count = fwcfgByte ()
        if count > 0 && count <= 32 then
            let ports = Array.zeroCreate count
            for i in 0 .. count - 1 do ports.[i] <- fwcfgByte ()
            let grants : RootSlot option[] = Array.zeroCreate count
            for i in 0 .. count - 1 do
                let port = bdfOf 0 (ports.[i] >>> 3) (ports.[i] &&& 7)
                match discover window port with
                | Some slot ->
                    let mutable conflict = false
                    let mutable j = 0
                    while j < i && not conflict do
                        match grants.[j] with
                        | Some other ->
                            conflict <- slot.EndpointBdf = other.EndpointBdf ||
                                (slot.MemoryStart < other.MemoryEnd && other.MemoryStart < slot.MemoryEnd)
                        | None -> ()
                        j <- j + 1
                    if conflict then
                        log slot; putS " overlapping grant denied\n"
                    elif paddrMapRange slot.MemoryStart (int (slot.MemoryEnd - slot.MemoryStart)) = 0 then
                        log slot; putS " window mapping failed\n"
                    else
                        let irq = route slot
                        if irq = 0<irqwait> then
                            log slot; putS " no port interrupt route\n"
                        elif spawnWith "pcie-slot" 0 (heapSize 0L<bytes>) 0L<bytes> (slot, irq) run = 0<pid> then
                            log slot; putS " spawn failed\n"
                        else
                            grants.[i] <- Some slot
                | None ->
                    putS "[PCIE SLOT] root port grant unavailable devfn="; putx8 ports.[i]; nl ()
    | _ -> ()
