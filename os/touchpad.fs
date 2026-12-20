[<AutoOpen>]
module Touchpad

// ============================================================================
// The touchpad driver proc: ACPI discovery + LPSS bring-up (i2c_hid.fs
// tpdInit), then the protocol the device speaks: HID over I2C (i2c_hid.fs)
// or ELAN's native protocol (elan_i2c.fs). Desktop boots send pointer
// gestures to the compositor; diagnostic boots log raw MT frames as [INPUT].
// ============================================================================

// Silence is normal for a touchpad. Report stable diagnostic counters after
// a quiet interval, then sleep on the IRQ until the next interaction.
let private tpdRun (d: TouchpadDevice) (drain: unit -> bool) (status: unit -> unit) =
    let mutable quiet = deadlineInMs 3000L<ms>
    while true do
        let until = if d.Irq = 0<irqwait> then deadlineInMs 10L<ms> else quiet
        if tpdWaitUntil d until > 0 && drain () then quiet <- deadlineInMs 3000L<ms>
        elif deadlinePassed quiet then
            status ()
            quiet <- deadlineNever

let private tpdProc outputs =
    match tpdInit () with
    | Some d when d.Config.DiscoveryKind = 3 ->
        match elanInit d outputs with
        | Some s ->
            tpdRun d (fun () -> elanDrain s) (fun () -> elanStatus s)
        | None -> putS "[ELAN] init failed; driver not started\n"
    | Some d ->
        match tpdInitHid d outputs with
        | Some s ->
            tpdRun d (fun () -> tpdDrain s) (fun () -> tpdStatus s)
        | None -> putS "[TPD] touchpad driver not started\n"
    | None -> putS "[TPD] touchpad driver not started\n"

let private tpdMonitor () =
    let struct (monitor, rx) = inputOpen ()
    let witness owner = Some (inputMoveRecv rx owner)
    if spawnWithEndpointWiring "inputmon" 0 (heapSize 1048576L<bytes>) 0L<bytes> witness inputMonProc = 0L<procidentity> then
        kernelPanic "touchpad input monitor spawn"
    monitor

let tpdStart desktop =
    let monitor = if desktop = inputNoSend then tpdMonitor () else inputNoSend
    let wire owner = Some (inputMoveOutputs { Monitor = monitor; Desktop = desktop } owner)
    let owner = spawnWithEndpointWiring "touchpad" 0 (heapSize 1048576L<bytes>) 0L<bytes> wire tpdProc
    if owner = 0L<procidentity> then kernelPanic "touchpad input owner spawn"
    putS "[TPD] driver pid="; putd (int (procIdentityPid owner)); nl ()
