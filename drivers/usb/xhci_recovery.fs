[<AutoOpen>]
module XhciRecovery

let private require ok message =
    if not ok then kernelPanic message

// The block count uses both CDB length bytes and the data crosses at least
// two 64 KiB DMA boundaries. Test an explicit nonzero offset in the grant.
let private testSectorSize = 512<bytes/blk>
let private testOff = 512<bytes>
let private testBlocks = 259L<blk>
let private testBytes = bytesI32 (blkToBytes testBlocks testSectorSize)

let private checkDisk (msc: UsbMscPort) generation buf stage =
    let sector = (1L + int64 stage) * testBlocks
    let seed = "Q35 USB recovery\n"
    require (usbMscRead10 msc generation 64L<blk> buf 0<bytes> 512<bytes> = 0) "USB recovery source read"
    for i = 0 to seed.Length - 1 do require (bufRd8 buf i = int seed.[i]) "USB recovery source data"
    let data = bufAtK (bufH buf) (int testOff) (int testBytes)
    require (not (kIsNull data)) "USB recovery contiguous buffer"
    let words = int testBytes / 4
    let expected phase index = 0x397251B0 ^^^ index ^^^ (phase <<< 24)
    if stage > 0 then
        require (usbMscRead10 msc generation (sector - testBlocks) buf testOff testBytes = 0) "USB recovery continuity read"
        for i = 0 to words - 1 do
            require (kRd32 data (i * 4<bytes>) = expected (stage - 1) i) "USB recovery continuity data"
    for i = 0 to words - 1 do kWr32 data (i * 4<bytes>) (expected stage i)
    require (usbMscWrite10 msc generation sector buf testOff testBytes = 0) "USB recovery destination write"
    require (usbMscSyncCache msc generation = 0) "USB recovery flush"
    kZero data testBytes
    bufWr32 buf (int testOff - 4) 0x31415926
    bufWr32 buf (int (testOff + testBytes)) 0x27182818
    require (usbMscRead10 msc generation sector buf testOff testBytes = 0) "USB recovery destination read"
    for i = 0 to words - 1 do
        require (kRd32 data (i * 4<bytes>) = expected stage i) "USB recovery destination data"
    require (bufRd32 buf (int testOff - 4) = 0x31415926 &&
             bufRd32 buf (int (testOff + testBytes)) = 0x27182818) "USB recovery DMA outside requested range"
    putS "[USB RECOVERY] disk phase="; putd stage; putS " generation="; putd generation
    putS " blocks="; putd (int testBlocks); nl ()

let private keyboardEvent (ev: InputEvent) usage value =
    ev.Header = ((INPUT_KEY <<< 24) ||| (3 <<< 16) ||| usage) && ev.Value = value

let private pointerEvent (ev: InputEvent) kind code value =
    ev.Header = ((kind <<< 24) ||| (4 <<< 16) ||| code) && ev.Value = value

let private expectGesture input usage delta =
    let ev: InputEvent = { Header = 0; Value = 0; Timestamp = 0L<tsc> }
    let deadline = deadlineInMs 7000L<ms>
    let mutable key = false
    let mutable axes = 0
    let mutable button = false
    let mutable wheel = false
    while not key || (axes &&& 3 <> 3 && axes &&& 12 <> 12) || not button || not wheel do
        require ((inputRead input ev deadline) = 1) "USB recovery HID input timeout"
        key <- key || keyboardEvent ev usage 1
        if pointerEvent ev INPUT_REL 0 delta then axes <- axes ||| 1
        if pointerEvent ev INPUT_REL 1 (-delta) then axes <- axes ||| 2
        if pointerEvent ev INPUT_ABS ABS_X (701 * delta) then axes <- axes ||| 4
        if pointerEvent ev INPUT_ABS ABS_Y (32767 - 601 * delta) then axes <- axes ||| 8
        button <- button || pointerEvent ev INPUT_BTN 0 1
        wheel <- wheel || pointerEvent ev INPUT_REL 8 1

let private expectRelease input usage =
    let ev: InputEvent = { Header = 0; Value = 0; Timestamp = 0L<tsc> }
    let deadline = deadlineInMs 3000L<ms>
    let mutable key = false
    let mutable button = false
    while not key || not button do
        require ((inputRead input ev deadline) = 1) "USB recovery held input was not retired"
        key <- key || keyboardEvent ev usage 0
        button <- button || pointerEvent ev INPUT_BTN 0 0

let private openPartition notice =
    let disk = bdevPartition (notice - 1)
    require (Option.isSome disk) "USB recovery missing block partition"
    Option.get disk

let private diskNotice notices =
    syncUntil (endpointRecvEvent notices) (deadlineInMs 9000L<ms>)

let private testSwap msc generation input buf =
    let req = ringCreate 16
    let reply = ringCreate 16
    let struct (ctl, tx, notices) = endpointCreate 4
    require (req <> 0 && reply <> 0 && ctl <> 0L<endpointctl>) "USB recovery block channels"
    let owner =
        spawnWithEndpointWiring "usb-blk" 0 (heapSize 1048576L<bytes>) 65536L<bytes>
            (fun id ->
                let observer = endpointMoveSend tx id false
                if observer = 0L<sendendpoint> then None
                else Some (req, observer, usbMoveMsc msc id, generation))
            usbBlkObserve
    require (procIdentityPid owner <> 0<pid>) "USB recovery block spawn"
    require (endpointTryRecv msc.Changes = ENDPOINT_CLOSED) "USB recovery retained moved storage authority"
    let oldNotice = diskNotice notices
    let oldDisk = openPartition oldNotice
    let read disk =
        bdevPartitionIo disk reply BDEV_READ (int64 testBlocks) (int testBlocks) buf testOff
    let data = bufAtK (bufH buf) (int testOff) (int testBytes)
    let words = int testBytes / 4
    let guards () =
        bufRd32 buf (int testOff - 4) = 0x31415926 &&
        bufRd32 buf (int (testOff + testBytes)) = 0x27182818
    require (bdevPartitionBlocks oldDisk = 69632L &&
             bdevPartitionBlockBytes oldDisk = 512<bytes>) "USB recovery first block capacity"
    kZero data testBytes
    require (read oldDisk = 0) "USB recovery first block read"
    for i = 0 to words - 1 do
        require (kRd32 data (i * 4<bytes>) = (0x397251B0 ^^^ i)) "USB recovery first block data"
    let stale () =
        for i = 0 to words - 1 do kWr32 data (i * 4<bytes>) (0x576419ED ^^^ i)
        require (read oldDisk = blkEio) "USB recovery stale partition read succeeded"
        for i = 0 to words - 1 do
            require (kRd32 data (i * 4<bytes>) = (0x576419ED ^^^ i)) "USB recovery stale read changed buffer"
        require (guards ()) "USB recovery stale read changed guards"
    putS "[USB RECOVERY] unplug ready\n"
    require (diskNotice notices = 0) "USB recovery did not withdraw the first partition"
    stale ()
    putS "[USB RECOVERY] stale read rejected absent\n"
    putS "[USB RECOVERY] absent release\n"
    expectRelease input 0x41
    putS "[USB RECOVERY] absent input\n"
    expectGesture input 0x42 43
    putS "[USB RECOVERY] replug ready\n"
    let newNotice = diskNotice notices
    require (newNotice > 0 && newNotice <> oldNotice) "USB recovery reused the first partition"
    let newDisk = openPartition newNotice
    require (bdevPartitionBlocks newDisk = 71680L &&
             bdevPartitionBlockBytes newDisk = 512<bytes>) "USB recovery second block capacity"
    stale ()
    putS "[USB RECOVERY] stale read rejected reattached\n"
    require (read newDisk = 0) "USB recovery replacement block read"
    for i = 0 to words - 1 do
        require (kRd32 data (i * 4<bytes>) = (0x6CB785D3 ^^^ i)) "USB recovery replacement block data"
    require (guards ()) "USB recovery replacement read changed guards"
    putS "[USB RECOVERY] replacement disk blocks=259 capacity=71680\n"
    putS "[USB RECOVERY] reattached release\n"
    expectRelease input 0x42
    putS "[USB RECOVERY] reattached input\n"
    expectGesture input 0x43 45
    endpointCloseRecv notices |> ignore
    ringFree reply

let private recoveryClient (firmware, pci, trampoline, msc: UsbMscPort, control: UsbControlPort, input) =
    let session = PowerS3.openS3Session firmware pci trampoline
    let generation = syncUntil (endpointRecvEvent msc.Changes) (deadlineInMs 9000L<ms>)
    require (generation > 0) "USB recovery needs a boot mass-storage device"
    let ownedBuf =
        match OwnedBuf.allocZeroed ((int (testOff + testBytes) + 4) * 1<bytes>) with
        | Ok b -> b
        | Error _ ->
            require false "USB recovery buffer allocation"
            failwith "unreachable"
    let buf = OwnedBuf.handle ownedBuf
    require (usbMscReadCapacity msc generation buf = 0) "USB recovery capacity read"
    let cap = bufAtK (bufH buf) 0 8
    let capLast = be32 cap 0<bytes>
    let capBytes = be32 cap 4<bytes>
    require (not (isOnes32 capLast) && not (isOnes32 capBytes)) "USB recovery capacity disconnected"
    let last = u32ToI64 capLast * 1L<blk>
    require (capBytes = int testSectorSize) "USB recovery sector size"
    bufWr32 buf (int testOff) 0x57524F4E
    require (usbMscRead10 msc (generation + 1) 64L<blk> buf testOff testBytes <> 0 &&
             usbMscRead10 msc generation last buf testOff testBytes <> 0 &&
             usbMscRead10 msc generation 64L<blk> buf testOff (testBytes - 1<bytes>) <> 0 &&
             bufRd32 buf (int testOff) = 0x57524F4E) "USB recovery accepted an invalid media range"
    require (not (usbControllerCall control 99)) "USB recovery unsupported command was accepted"
    checkDisk msc generation buf 0
    putS "[USB RECOVERY] boot input\n"
    expectGesture input 0x3F 19
    require (usbControllerCall control USB_CONTROLLER_RESET) "USB live controller reset"
    expectRelease input 0x3F
    checkDisk msc generation buf 1
    putS "[USB RECOVERY] reset input\n"
    expectGesture input 0x40 29
    require (usbMscSyncCache msc generation = 0) "USB recovery pre-S3 flush"
    PowerS3.prepareS3Session session
    require (usbControllerCall control USB_CONTROLLER_SUSPEND) "USB controller halt before S3"
    bufWr32 buf (int testOff) 0x53555350
    require (usbMscRead10 msc generation 64L<blk> buf testOff testBytes <> 0 &&
             bufRd32 buf (int testOff) = 0x53555350) "USB recovery suspended request changed the buffer"
    putS "[USB RECOVERY] enter S3\n"
    PowerS3.suspendS3Session session None
    require (usbControllerCall control USB_CONTROLLER_RESUME) "USB controller resume after S3"
    expectRelease input 0x40
    checkDisk msc generation buf 2
    require (endpointTryRecv msc.Changes = NOT_READY) "USB recovery changed the media connection"
    putS "[USB RECOVERY] resume input\n"
    expectGesture input 0x41 39
    testSwap msc generation input buf
    OwnedBuf.markBoundary ()
    PowerS3.closeS3Session session
    putS "[USB RECOVERY] pass\n"

let startXhciRecovery firmware devices trampoline bdf bar =
    let struct (input, inputRx) = inputOpen ()
    let struct (msc, control) = xhciStart bdf bar [||] input 3 4 true (pciIntxRoute None bdf)
    let client = spawnWithEndpointWiring "xhci-recovery" 0 (heapSize AcpiSvc.acpiHeapBytes) 65536L<bytes>
                    (fun id ->
                        // Recovery owns the transport until it hands it to the block driver.
                        let commands = endpointMoveSend msc.Commands id true
                        let results = endpointMoveRecv msc.Results id true
                        let changes = endpointMoveRecv msc.Changes id true
                        if commands = 0L<sendendpoint> || results = 0L<recvendpoint> || changes = 0L<recvendpoint> then None
                        else Some (firmware, devices, trampoline, { Commands = commands; Results = results; Changes = changes },
                                   usbMoveControl control id, inputMoveRecv inputRx id))
                    recoveryClient
    require (procIdentityPid client <> 0<pid>) "USB recovery client spawn"
    require (endpointTrySend control.Commands USB_CONTROLLER_RESET = ENDPOINT_CLOSED)
            "USB recovery composer retained moved controller authority"
