[<AutoOpen>]
module Touchpad

// ============================================================================
// The touchpad driver proc: ACPI discovery + LPSS bring-up (i2c_hid.fs
// tpdInit), then the protocol the device speaks: HID over I2C (i2c_hid.fs)
// or ELAN's native protocol (elan_i2c.fs).  Both post evdev-style
// multitouch events through input.fs; a monitor proc logs them as [INPUT].
// ============================================================================

let private tpdRun (d: TouchpadDevice) (drain: unit -> unit) =
    let mutable idle = 0
    while idle < 300 do
        if tpdWaitIrq d 10L<ms> > 0 then
            drain ()
            idle <- 0
        else idle <- idle + 1

let private tpdProc outputs =
    match tpdInit () with
    | Some d when d.Config.DiscoveryKind = 3 ->
        match elanInit d outputs with
        | Some s ->
            tpdRun d (fun () -> elanDrain s)
            elanStatus s
        | None -> putS "[ELAN] init failed; driver not started\n"
    | Some d ->
        match tpdInitHid d outputs with
        | Some s ->
            tpdRun d (fun () -> tpdDrain s)
            tpdStatus s
        | None -> putS "[TPD] touchpad driver not started\n"
    | None -> putS "[TPD] touchpad driver not started\n"

let tpdStart desktop =
    let struct (monitor, rx) = inputOpen ()
    let witness owner = Some (inputMoveRecv rx owner)
    if spawnWithEndpointWiring "inputmon" 0 (heapSize 1048576L<bytes>) 0L<bytes> witness inputMonProc = 0L<procidentity> then
        kernelPanic "touchpad input monitor spawn"
    let wire owner = Some (inputMoveOutputs { Monitor = monitor; Desktop = desktop } owner)
    let owner = spawnWithEndpointWiring "touchpad" 0 (heapSize 1048576L<bytes>) 0L<bytes> wire tpdProc
    if owner = 0L<procidentity> then kernelPanic "touchpad input owner spawn"
    putS "[TPD] driver pid="; putd (int (procIdentityPid owner)); nl ()
