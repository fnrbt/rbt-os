[<AutoOpen>]
module Touchpad

// ============================================================================
// The touchpad driver proc: ACPI discovery + LPSS bring-up (i2c_hid.fs
// tpdInit), then the protocol the device speaks: HID over I2C (i2c_hid.fs)
// or ELAN's native protocol (elan_i2c.fs).  Both post evdev-style
// multitouch events through input.fs; a monitor proc logs them as [INPUT].
// ============================================================================

let tpdRun (elan: int) =
    let mutable idle = 0
    while idle < 300 do
        let w = tpdWaitIrq 10
        if w > 0 then
            if elan = 1 then elanDrain () else tpdDrain ()
            idle <- 0
        else idle <- idle + 1
    if elan = 1 then elanStatus () else tpdStatus ()

let tpdProc () =
    let k = tpdInit ()
    if k = 1 then tpdRun 0
    elif k = 2 then
        if elanInit () = 1 then tpdRun 1
        else putS "[ELAN] init failed; driver not started\n"
    else putS "[TPD] touchpad driver not started\n"

// Input procs are latency-critical: minimum GC heap (spawnWith 0 = gcMinHeapBytes)
// and a 50 us pause budget.  No closures live in globals (the ISR is a raw stub
// on its own page; report state is in module-level int arrays), so no gcPin.
let tpdHeapBytes = 0
let tpdPauseUs = 50

let tpdStart () =
    let p = spawnWith tpdHeapBytes 0 tpdPauseUs (fun () -> tpdProc ())
    // subscribe before the driver can post; the ring is the monitor's argument
    let ring = inputSubscribe ((1 <<< INPUT_ABS) ||| (1 <<< INPUT_BTN) ||| (1 <<< INPUT_SYN))
    let m = spawnWith tpdHeapBytes 0 tpdPauseUs (fun () -> inputMonProc ring)
    putS "[TPD] driver pid="
    putd p
    putS " input monitor pid="
    putd m
    nl ()
