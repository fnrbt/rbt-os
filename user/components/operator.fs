// Freestanding test client. This is not a user ABI or a VM control API.
module Operator

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("call_raw1")>]
let private invoke (binding: int64) (argument: int64) : int64 = 0L

// The local bridge takes one nonnegative scalar. The supervisor grants
// lifecycle operations and, separately, opt-in app operations for VM 0.
let private request (command: int<vmop>) machine =
    let word = (machine <<< 8) ||| int command
    int (invoke 0x8000020000L (int64 word))

let private checkApp () =
    let before = request vmAppStatus 0
    if before = vmDenied then 0 // application grant is not installed
    elif before >= vmDenied || before &&& vmAppStateMask <> vmAppExited then 12
    elif request vmAppStart 1 <> vmDenied then 13
    elif request vmAppStatus 1 <> vmDenied then 14
    elif request vmAppStop 1 <> vmDenied then 15
    elif request vmAppStart 0 <> vmAppRunning then 16
    else
        let running = request vmAppStatus 0
        if running >= vmDenied || running &&& vmAppStateMask <> vmAppRunning then 17
        else
            let stopped = request vmAppStop 0
            if stopped >= vmDenied || stopped &&& (vmAppStateMask ||| vmAppReaped) <> (vmAppExited ||| vmAppReaped) then 18
            elif request vmAppStatus 0 <> stopped then 19
            else 0

let main () : int =
    if request vmQuery 0 <> vmRunning then 1
    elif request vmPause 1 <> vmDenied then 2
    elif request vmDestroy 0 <> vmDenied then 3
    elif request vmEnumerate 0 <> vmDenied then 4
    elif request vmPause 0 <> vmSuspended then 5
    elif request vmPause 0 <> vmBadState then 6
    elif request vmQuery 0 <> vmSuspended then 7
    else
        let frozen = request vmProgress 0
        if frozen <= 0 || frozen >= vmDenied then 8
        elif request vmProgress 0 <> frozen then 9
        elif request vmResume 0 <> vmRunning then 10
        elif request vmQuery 0 <> vmRunning then 11
        else checkApp ()
