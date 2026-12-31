[<AutoOpen>]
module Touchpad

// ============================================================================
// The touchpad driver proc: ACPI discovery + LPSS bring-up (i2c_hid.fs
// tpdInit), then the protocol the device speaks: HID over I2C (i2c_hid.fs)
// or ELAN's native protocol (elan_i2c.fs). Desktop boots send pointer
// gestures to the compositor; diagnostic boots log raw MT frames as [INPUT].
// A HID over I2C touchscreen runs here too, but sends its contacts as direct
// touch (INPUT_TOUCH), logged as [TOUCH] on diagnostic boots.
// ============================================================================

// A level source retriggers after rearm if more reports are queued. Edge
// sources need explicit draining, but never an unbounded burst.
let private tpdRun (d: TouchpadDevice) (outputs: InputOutputs) (running: unit -> bool) (readReport: unit -> int) (status: unit -> unit) =
    let level = d.Config.IrqLevel = 1 && (d.Route &&& (1 <<< 15)) <> 0
    let mutable quiet = deadlineInMs 3000L<ms>
    let mutable retry = 0L<ms>
    let mutable backlog = false
    while running () do
        // The one-shot quiet deadline prints counters, never reads the bus.
        let mutable ready = backlog
        if backlog then
            backlog <- false
            yield_ ()
        else
            ready <- tpdWaitUntil d quiet <> 0
            if ready && not level then tpdIrqDone d
        let slice = deadlineInMs 3L<ms>
        let mutable count = 0
        let mutable more = ready
        while more do
            // Only the raw diagnostic monitor needs space for an entire MT
            // frame. Desktop delivery already reserves room for button ups.
            if outputs.Monitor <> inputNoSend then inputBackoff outputs
            let result = readReport ()
            count <- count + 1
            if result = 1 then quiet <- deadlineInMs 3000L<ms>
            if result < 0 then
                d.InputErrors <- d.InputErrors + 1
                // Pace a level line stuck asserted on a failing bus before
                // unmasking it, without delaying normal interrupt delivery.
                retry <- if retry = 0L<ms> then 8L<ms> else min 128L<ms> (retry * 2L)
                syncUntil Never (deadlineInMs retry) |> ignore
            else
                retry <- 0L<ms>
                if count = 1 && level && result = 0 then
                    // An asserted line with no report must not spin on rearm.
                    syncUntil Never (deadlineInMs 1L<ms>) |> ignore
            more <- result = 1 && not level && running ()
            // A failed transaction may have left an edge source asserted.
            if result < 0 && not level && retry < 128L<ms> then backlog <- true
            if more && (count >= 4 || deadlinePassed slice) then
                d.BurstLimits <- d.BurstLimits + 1
                backlog <- true
                more <- false
        if ready && level && running () then tpdIrqDone d
        if deadlinePassed quiet then
            status ()
            quiet <- deadlineNever
    tpdClose d

let private tpdRunPad d (policy: TouchpadHost.Device) readReport status =
    tpdRun d policy.Outputs (fun () -> TouchpadHost.running policy) readReport status
    putS "[TPD] input actor stopped; touchpad disabled\n"

let private tpdProc (outputs, acpi) =
    let init = tpdInitWithAcpi acpi
    acpiCloseClient acpi
    match init with
    | Some d when d.Config.DiscoveryKind = 3 ->
        match elanInit d outputs with
        | Some s ->
            tpdRunPad d s.Policy (fun () -> elanReadReport s) (fun () -> elanStatus s)
        | None ->
            tpdClose d
            putS "[ELAN] init failed; driver not started\n"
    | Some d ->
        match tpdInitHid d outputs with
        | Some (HidTouchpad s) ->
            tpdRunPad d s.Policy (fun () -> tpdReadInput s) (fun () -> tpdStatus s)
        | Some (HidTouchscreen s) ->
            tpdRun d s.ScreenOutputs (fun () -> tpdScreenRunning s) (fun () -> tpdReadScreen s) (fun () -> tpdScreenStatus s)
            putS "[TPD] input receiver closed; touchscreen stopped\n"
        | None ->
            tpdClose d
            putS "[TPD] touchpad driver not started\n"
    | None -> putS "[TPD] touchpad driver not started\n"

let private tpdMonitor () =
    let struct (monitor, rx) = inputOpen ()
    let witness owner = Some (inputMoveRecv rx owner)
    if spawnWithEndpointWiring "inputmon" 0 (heapSize 1048576L<bytes>) 0L<bytes> witness inputMonProc = 0L<procidentity> then
        kernelPanic "touchpad input monitor spawn"
    monitor

let tpdStartWithAcpi desktop (acpi: AcpiClient option) =
    let monitor = if desktop = inputNoSend then tpdMonitor () else inputNoSend
    let wire owner =
        match acpiBindClient acpi owner with
        | Some client -> Some (inputMoveOutputs { Monitor = monitor; Desktop = desktop } owner, client)
        | None -> None
    let owner = spawnWithEndpointWiring "touchpad" 0 (heapSize 1048576L<bytes>) 0L<bytes> wire tpdProc
    if owner = 0L<procidentity> then kernelPanic "touchpad input owner spawn"
    putS "[TPD] driver pid="; putd (int (procIdentityPid owner)); nl ()

let tpdStart desktop = tpdStartWithAcpi desktop None
