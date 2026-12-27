// dotnet fsi --define:HOST_TEST user/browser/BrowserLoopTests.fsx
#load "../../os/user_process.fs"
#load "VmProbe.fs"
#load "../../../browser/platform/src/RjsAbi.fs"
#load "../../../browser/platform/src/RjsInstaller.fs"
#load "../../../browser/platform/src/VmDocumentSession.fs"
#load "BrowserVmSlots.fs"

open BrowserVmSlots

let check label actual expected =
    if actual <> expected then failwithf "%s: got %A, expected %A" label actual expected

let mutable now = 10000500L
let state = VmProbe.createRunState [||] (fun () -> now / 1000L) ignore
let hints = createTimerHintState ()
let fetch _ _ =
    now <- now + 250000L
    Ok (204, "text/plain", [||])
attachFull state None None None None hints (Some fetch)
let call = state.CustomSlot.Value
let delay more frame = nextWakeDelayUs hints more frame now
let timer at = call "browser_host_timer_publish_hints" (if at < 0L then 0L else 1L) at -1L |> ignore
check "idle blocks" (delay false -1L) -1L
check "unfinished VM batch yields without sleeping" (delay true -1L) 0L
timer 10021L
let frame = now + 16000L
// Frequent wakes must not restart either clock.
for i in 1 .. 16 do
    now <- now + 1000L
    check "frame wins under continuous input" (delay false frame) (int64 (16-i) * 1000L)
check "timer wins over next frame" (delay false (now + 16000L)) 4500L
let request = VmProbe.bufferAlloc state.Buffers (System.Text.Encoding.ASCII.GetBytes "BRHTTP1\n3\nGET1\n/0\n-1\n")
check "accepted fetch" (call "browser_fetch_message_chain" 1L (int64 request) 0L) (Some 1L)
check "fetch wakes before future timer" (delay false -1L) 0L
check "fetch gets a turn even without dirty paint" (turnReady state hints false) true
check "fetch delivered" (call "browser_vm_next_event" 0L 0L 0L) (Some (int64 fetchResponseEventType))
call "browser_vm_finish_event" 0L 0L 0L |> ignore
check "blocking fetch paused VM time" (delay false -1L) 4500L
check "completion consumed" (turnReady state hints false) false
now <- now + 4500L
check "exact deadline is runnable" (turnReady state hints false) true
check "expired timer doesn't sleep" (delay false -1L) 0L
timer -1L
check "disarmed page blocks again" (delay false -1L) -1L
timer System.Int64.MaxValue
check "untrusted long timer cannot overflow into a busy loop" (delay false -1L > 0L) true
printfn "Browser scheduling tests passed"
