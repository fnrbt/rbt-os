module UsbEnum

// ============================================================================
// USB Enumeration & Dynamic Disposable Class-Worker Supervisor (`usb-enum`)
// ============================================================================
// Replaces unconditional per-xHCI boot spawns (6 forever-alive 2 MiB procs =
// 10.6 MiB/controller) with:
//   - Boot-time idle footprint: ONLY `xhci-hw` (128 KiB + 32 KiB) +
//     `usb-enum` (128 KiB + 32 KiB) = 320 KiB per idle controller (-97% RAM!).
//   - Hosts separately compiled `UsbDescActor` (#16, 32 KiB semispace, zero
//     kernel prelude) to parse & bounds-check untrusted USB config / HID /
//     Touch / Gamepad / CDC-NCM / UAC / UVC / BT descriptors outside xhci-hw.
//   - Dynamically spawns one disposable tiny-heap (64-192 KiB) class worker on
//     plug and tears it down in O(1) on unplug (letting heap cleaners release
//     every OwnedBuf automatically, zero manual bufRelease!).
// ============================================================================

let usbEnumHeapBytes : int64<bytes> = 131072L<bytes>
let usbEnumStackBytes : int64<bytes> = 32768L<bytes>
let usbDescActorSemispaceBytes = 32768
let usbIdleControllerRamBytes : int64<bytes> =
    xhciHwHeapBytes + xhciHwStackBytes + usbEnumHeapBytes + usbEnumStackBytes

type UsbWorkerKind =
    | HidKeyboardWorker
    | HidMouseWorker
    | HidTabletWorker
    | HidTouchWorker
    | GamepadWorker
    | AudioUacWorker
    | VideoUvcWorker
    | NetCdcNcmWorker
    | NetR8152Worker
    | MassStorageWorker
    | BluetoothHciWorker
    | HubWorker
    | UnknownWorker

type UsbEpSpec = {
    Address: int
    Attributes: int
    MaxPacket: int
    Interval: int
    Dci: int
}

type UsbFunctionPlan = {
    Kind: UsbWorkerKind
    InterfaceNum: int
    AltSetting: int
    Class: int
    SubClass: int
    Protocol: int
    Endpoints: UsbEpSpec[]
}

type UsbConfigPlan = {
    ConfigValue: int
    Functions: UsbFunctionPlan[]
}

type UsbEnumError =
    | ActorUnavailable
    | MalformedDescriptor
    | InvalidBuffer
    | SpawnFailed of string

type UsbWorkerBudget = {
    HeapBytes: int64<bytes>
    StackBytes: int64<bytes>
    Name: string
}

let workerBudget (kind: UsbWorkerKind) : UsbWorkerBudget =
    match kind with
    | HidKeyboardWorker | HidMouseWorker | HidTabletWorker | HidTouchWorker ->
        { HeapBytes = 65536L<bytes>; StackBytes = 16384L<bytes>; Name = "usb-hid" }
    | GamepadWorker ->
        { HeapBytes = 65536L<bytes>; StackBytes = 16384L<bytes>; Name = "usb-gamepad" }
    | HubWorker ->
        { HeapBytes = 65536L<bytes>; StackBytes = 16384L<bytes>; Name = "usb-hub" }
    | AudioUacWorker ->
        { HeapBytes = Uac.uacHeapBytes; StackBytes = Uac.uacStackBytes; Name = "uac" }
    | VideoUvcWorker ->
        { HeapBytes = Uvc.uvcHeapBytes; StackBytes = Uvc.uvcStackBytes; Name = "uvc" }
    | NetCdcNcmWorker ->
        { HeapBytes = UsbCdcNcm.ncmWorkerHeapBytes; StackBytes = UsbCdcNcm.ncmWorkerStackBytes; Name = "usb-cdc-ncm" }
    | NetR8152Worker ->
        { HeapBytes = UsbR8152.r8152WorkerHeapBytes; StackBytes = UsbR8152.r8152WorkerStackBytes; Name = "usb-r8152" }
    | MassStorageWorker ->
        { HeapBytes = 131072L<bytes>; StackBytes = 24576L<bytes>; Name = "usb-msc" }
    | BluetoothHciWorker ->
        { HeapBytes = 131072L<bytes>; StackBytes = 24576L<bytes>; Name = "bt-hci-usb" }
    | UnknownWorker ->
        { HeapBytes = 65536L<bytes>; StackBytes = 16384L<bytes>; Name = "usb-unknown" }

let workerKindOfCode (code: int) : UsbWorkerKind =
    if code = UsbDescWire.fnHidKeyboard then HidKeyboardWorker
    elif code = UsbDescWire.fnHidMouse then HidMouseWorker
    elif code = UsbDescWire.fnHidTablet then HidTabletWorker
    elif code = UsbDescWire.fnHidTouch then HidTouchWorker
    elif code = UsbDescWire.fnGamepad then GamepadWorker
    elif code = UsbDescWire.fnAudioUac then AudioUacWorker
    elif code = UsbDescWire.fnVideoUvc then VideoUvcWorker
    elif code = UsbDescWire.fnNetCdcNcm then NetCdcNcmWorker
    elif code = UsbDescWire.fnNetR8152 then NetR8152Worker
    elif code = UsbDescWire.fnMassStorage then MassStorageWorker
    elif code = UsbDescWire.fnBluetoothHci then BluetoothHciWorker
    elif code = UsbDescWire.fnHub then HubWorker
    else UnknownWorker

/// Stream an untrusted USB configuration descriptor in an `OwnedBuf` through
/// the separately compiled `UsbDescActor` (#16, 32 KiB semispace, no prelude).
let parseConfigWithActor (call: int64 -> int64 option) (vid: int) (pid: int) (desc: OwnedBuf.OwnedBuf) (len: int) : Result<UsbConfigPlan, UsbEnumError> =
    if not (OwnedBuf.isAlive desc) || len < 9 || len > int (OwnedBuf.length desc) then
        Error InvalidBuffer
    else
        match call (UsbDescWire.packReset len vid pid) with
        | Some r when r = UsbDescWire.statusOk ->
            let mutable pos = 0
            let mutable pushOk = true
            while pushOk && pos < len do
                let chunk = min 6 (len - pos)
                let b0 = OwnedBuf.rd8 desc (pos * 1<bytes>)
                let b1 = if chunk > 1 then OwnedBuf.rd8 desc ((pos + 1) * 1<bytes>) else 0
                let b2 = if chunk > 2 then OwnedBuf.rd8 desc ((pos + 2) * 1<bytes>) else 0
                let b3 = if chunk > 3 then OwnedBuf.rd8 desc ((pos + 3) * 1<bytes>) else 0
                let b4 = if chunk > 4 then OwnedBuf.rd8 desc ((pos + 4) * 1<bytes>) else 0
                let b5 = if chunk > 5 then OwnedBuf.rd8 desc ((pos + 5) * 1<bytes>) else 0
                match call (UsbDescWire.packPush6 chunk b0 b1 b2 b3 b4 b5) with
                | Some s when s = UsbDescWire.statusOk -> pos <- pos + chunk
                | _ -> pushOk <- false
            if not pushOk then Error MalformedDescriptor
            else
                match call UsbDescWire.opFinish with
                | Some fin when UsbDescWire.finishStatus fin = int UsbDescWire.statusOk ->
                    let cfgVal = UsbDescWire.finishConfigValue fin
                    let fnCount = UsbDescWire.finishFuncCount fin
                    let funcs = Array.init fnCount (fun fi ->
                        let fw = match call (UsbDescWire.packGetFunc fi) with | Some w -> w | None -> 0L
                        let epCount = UsbDescWire.funcEpCount fw
                        let eps = Array.init epCount (fun ei ->
                            let ew = match call (UsbDescWire.packGetEp fi ei) with | Some w -> w | None -> 0L
                            { Address = UsbDescWire.epAddr ew
                              Attributes = UsbDescWire.epAttr ew
                              MaxPacket = UsbDescWire.epMaxPacket ew
                              Interval = UsbDescWire.epInterval ew
                              Dci = UsbDescWire.epDci ew })
                        { Kind = workerKindOfCode (UsbDescWire.funcKind fw)
                          InterfaceNum = UsbDescWire.funcIface fw
                          AltSetting = UsbDescWire.funcAlt fw
                          Class = UsbDescWire.funcClass fw
                          SubClass = UsbDescWire.funcSubClass fw
                          Protocol = UsbDescWire.funcProto fw
                          Endpoints = eps })
                    Ok { ConfigValue = cfgVal; Functions = funcs }
                | _ -> Error MalformedDescriptor
        | _ -> Error MalformedDescriptor

/// Classify an untrusted HID report descriptor via `UsbDescActor` (#16).
let parseHidReportWithActor (call: int64 -> int64 option) (desc: OwnedBuf.OwnedBuf) (len: int) : Result<UsbWorkerKind, UsbEnumError> =
    if not (OwnedBuf.isAlive desc) || len < 2 || len > int (OwnedBuf.length desc) then
        Error InvalidBuffer
    else
        match call UsbDescWire.opResetHid with
        | Some r when r = UsbDescWire.statusOk ->
            let mutable pos = 0
            let mutable pushOk = true
            while pushOk && pos < len do
                let chunk = min 6 (len - pos)
                let b0 = OwnedBuf.rd8 desc (pos * 1<bytes>)
                let b1 = if chunk > 1 then OwnedBuf.rd8 desc ((pos + 1) * 1<bytes>) else 0
                let b2 = if chunk > 2 then OwnedBuf.rd8 desc ((pos + 2) * 1<bytes>) else 0
                let b3 = if chunk > 3 then OwnedBuf.rd8 desc ((pos + 3) * 1<bytes>) else 0
                let b4 = if chunk > 4 then OwnedBuf.rd8 desc ((pos + 4) * 1<bytes>) else 0
                let b5 = if chunk > 5 then OwnedBuf.rd8 desc ((pos + 5) * 1<bytes>) else 0
                match call (UsbDescWire.packPushHid6 chunk b0 b1 b2 b3 b4 b5) with
                | Some s when s = UsbDescWire.statusOk -> pos <- pos + chunk
                | _ -> pushOk <- false
            if not pushOk then Error MalformedDescriptor
            else
                match call UsbDescWire.opFinishHid with
                | Some fin when UsbDescWire.finishStatus fin = int UsbDescWire.statusOk ->
                    Ok (workerKindOfCode (UsbDescWire.hidKind fin))
                | _ -> Error MalformedDescriptor
        | _ -> Error MalformedDescriptor

type private ActiveDevice = {
    Slot: int
    Kind: UsbWorkerKind
    Worker: ProcIdentity
    Lifetime: EndpointCtl
    ForwardTx: SendEndpoint
    ForwardCtl: EndpointCtl
}

type UsbEnumWiring = {
    Notices: RecvEndpoint
    ControllerIndex: int
    OnPlugClass: UsbWorkerKind -> RecvEndpoint -> ProcIdentity
}

// Forward an ATTACH/DETACH notice OwnedBuf to a freshly spawned disposable class worker.
let private forwardNotice (tx: SendEndpoint) (notice: UsbClassNotice) : bool =
    let receiver = endpointReceiverForSend tx
    if receiver <= 0 || endpointSendRoom tx <= 0 then false
    else
        match notice.Owner with
        | Some buf ->
            match OwnedBuf.share receiver buf with
            | Ok raw -> endpointTrySendTo tx receiver raw = 1
            | Error _ -> false
        | None ->
            match OwnedBuf.allocZeroed 32<bytes> with
            | Error _ -> false
            | Ok buf ->
                let p = OwnedBuf.ptr buf
                kWr32 p 0<bytes> notice.Kind
                kWr32 p 4<bytes> notice.Unit
                kWr32 p 8<bytes> notice.Speed
                kWr32 p 12<bytes> notice.Request
                kWr32 p 16<bytes> notice.Root
                kWr32 p 20<bytes> notice.Interface
                kWr32 p 24<bytes> notice.ClassKey
                bufSetLen (OwnedBuf.handle buf) 32
                match OwnedBuf.transfer receiver buf with
                | Ok raw -> endpointTrySendTo tx receiver raw = 1
                | Error _ -> false

let private retireDevice (dev: ActiveDevice) =
    endpointRevoke dev.Lifetime |> ignore
    endpointRevoke dev.ForwardCtl |> ignore

let private enumLoop
    (notices: RecvEndpoint,
     ctrlIdx: int,
     msc: UsbMscPort,
     usbFw: SendEndpoint,
     onPlug: UsbWorkerKind -> RecvEndpoint -> ProcIdentity,
     onMscPlug: UsbMscPort -> SendEndpoint -> int -> unit) =
    bufCapStrict ()
    // Open separately compiled UsbDescActor (#16) with a tiny 32 KiB semispace.
    let descActor = rtActorOpenSized 16 usbDescActorSemispaceBytes
    let active : ActiveDevice option[] = Array.create 128 None
    let mutable mscHandedOff = (int64 msc.Changes = 0L)
    putS "[USB-ENUM] ready ctrl="
    putd ctrlIdx
    putS " idle-ram-kib="
    putd (int (usbIdleControllerRamBytes / 1024L<bytes>))
    putS " actor="
    putS (if Option.isSome descActor then "isolated-32k" else "fallback")
    nl ()
    let noticeEvt = endpointRecvEvent notices
    let mutable live = true
    while live do
        let mutable mscFired = false
        let waitEvt =
            if mscHandedOff then noticeEvt
            else Choose (noticeEvt, Wrap (endpointRecvEvent msc.Changes, fun w -> mscFired <- true; w))
        let word = syncUntil waitEvt deadlineNever
        if mscFired then
            if word = ENDPOINT_CLOSED then
                mscHandedOff <- true
            elif word > 0 then
                mscHandedOff <- true
                putS "[USB-ENUM] plug msc gen="; putd word; nl ()
                onMscPlug msc usbFw word
        elif word = ENDPOINT_CLOSED then
            live <- false
        elif word > 0 then
            match usbClassNotice notices word with
            | None -> ()
            | Some notice ->
                let slot = (notice.Unit >>> 8) &&& 127
                if slot > 0 && slot < active.Length then
                    if notice.Kind = 2 then
                        // Unplug: O(1) teardown by revoking Lifetime + notice channel!
                        match active.[slot] with
                        | Some dev ->
                            putS "[USB-ENUM] unplug slot="; putd slot; nl ()
                            retireDevice dev
                            active.[slot] <- None
                        | None -> ()
                    elif notice.Kind = 1 then
                        // Parse untrusted config descriptor in isolated UsbDescActor (#16)
                        let kind =
                            match descActor, notice.Owner with
                            | Some actor, Some ownedBuf ->
                                match parseConfigWithActor (fun w -> rtActorCall actor w) 0 0 ownedBuf notice.Length with
                                | Ok plan when plan.Functions.Length > 0 -> plan.Functions.[0].Kind
                                | _ -> UnknownWorker
                            | _ ->
                                let cls = notice.ClassKey &&& 0xFF
                                let sub = (notice.ClassKey >>> 8) &&& 0xFF
                                let proto = (notice.ClassKey >>> 16) &&& 0xFF
                                if cls = 0xE0 && sub = 1 && proto = 1 then BluetoothHciWorker
                                elif cls = 0x0E && sub = 1 then VideoUvcWorker
                                elif cls = 0x01 && sub = 1 then AudioUacWorker
                                elif cls = 0x02 && sub = 0x0D then NetCdcNcmWorker
                                else UnknownWorker
                        match active.[slot] with
                        | Some old ->
                            retireDevice old
                            active.[slot] <- None
                        | None -> ()
                        if kind <> UnknownWorker then
                            let struct (fwdCtl, fwdTx, fwdRx) = endpointCreate 32
                            let struct (lifeCtl, _, _) = endpointCreate 2
                            if fwdCtl <> 0L<endpointctl> && lifeCtl <> 0L<endpointctl> then
                                let worker = onPlug kind fwdRx
                                if worker <> 0L<procidentity> then
                                    forwardNotice fwdTx notice |> ignore
                                    let b = workerBudget kind
                                    putS "[USB-ENUM] plug slot="; putd slot
                                    putS " worker="; putS b.Name
                                    putS " heap-kib="; putd (int (b.HeapBytes / 1024L<bytes>))
                                    nl ()
                                    active.[slot] <- Some {
                                        Slot = slot; Kind = kind; Worker = worker
                                        Lifetime = lifeCtl; ForwardTx = fwdTx; ForwardCtl = fwdCtl
                                    }
                                else
                                    endpointRevoke fwdCtl |> ignore
                                    endpointRevoke lifeCtl |> ignore
                OwnedBuf.markBoundary ()
    for i = 1 to active.Length - 1 do
        match active.[i] with
        | Some dev -> retireDevice dev; active.[i] <- None
        | None -> ()
    match descActor with
    | Some a -> rtActorClose a
    | None -> ()

/// Boot the tiny-heap `usb-enum` process (128 KiB heap / 32 KiB stack) for one
/// xHCI controller. Zero idle class/storage workers are spawned until a device plugs in.
let boot
    (ctrlIdx: int)
    (notices: RecvEndpoint)
    (msc: UsbMscPort)
    (usbFw: SendEndpoint)
    (onPlug: UsbWorkerKind -> RecvEndpoint -> ProcIdentity)
    (onMscPlug: UsbMscPort -> SendEndpoint -> int -> unit)
    : ProcIdentity =
    let wire child =
        let rx = endpointMoveRecv notices child false
        if rx = 0L<recvendpoint> then None
        else
            let movedMsc =
                if int64 msc.Changes = 0L then msc
                else usbMoveMscKeep msc child
            let movedFw =
                if usbFw = 0L<sendendpoint> then 0L<sendendpoint>
                else endpointMoveSend usbFw child true
            Some (rx, ctrlIdx, movedMsc, movedFw, onPlug, onMscPlug)
    spawnWithEndpointWiring "usb-enum" 0 (heapSize usbEnumHeapBytes) usbEnumStackBytes wire enumLoop
