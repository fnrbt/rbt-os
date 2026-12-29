// dotnet fsi scripts/test_composit_loop.fsx
#load "compositor_fixture.fsx"

open LoopWire

let check name expected actual =
    if actual <> expected then failwithf "%s: expected %A, got %A" name expected actual

let tape name expected word =
    let rec decode bits =
        if bits = 0L then [] else (int bits &&& 255) :: decode ((bits >>> 8) &&& 0x00FFFFFFFFFFFFFFL)
    check name expected (decode word)

let send server op arg extra = server (CompositWire.request op arg extra)
let beginLoop flags =
    let server = Actor.create ()
    send server CompositWire.BeginFrame 0 0 |> ignore
    tape "start" [PlanWait] (send server Bind 8 (flags ||| 1))
    server
let wait server now facts =
    let plan = send server Wait now facts
    int plan, int (plan >>> 32)
let work server now facts = send server Work now facts
let finish server slots facts = send server Finish slots facts

let root = beginLoop 0
let child = beginLoop (Hosted ||| Clock)
let nested = beginLoop Hosted
check "first scanout probes connectors" (0, DisplayWait ||| ConsoleWait) (wait root 0 Console)
check "hosted cannot wait on console" (1000000, 0) (wait child -300 Console)
check "idle nested" (-1, 0) (wait nested 0 0)
tape "bounded initial burst before work" [ServiceDisplay;Hotplug;Promote;Drain;128;DrainConsole;PlanWork]
    (root (wake 8 1 false true))
tape "end during burst removes only source" [Retire;Flush;Refresh;Checkpoint;PlanWait] (work root 1 (Dirty ||| InputEnded))
check "physical idles after probe" (-1, DisplayWait) (wait root 1 0)
tape "service and detach renderer" [ServiceDisplay;Hotplug;ReplaceDisplay;DrainConsole;PlanWork] (root (wake 10 -2 true false))
tape "refresh renderer once" [Refresh;Checkpoint;PlanWait] (work root 2 0)
tape "closed audio is serviced before removal" [ServiceDisplay;Audio;Retire;DrainConsole;PlanWork] (root (wake 12 -2 true false))
tape "audio removed" [Refresh;Checkpoint;PlanWait] (work root 3 0)
tape "bad record retires client" [ServiceDisplay;Reap;DrainConsole;PlanWork] (root (wake 1 67 false false))
tape "compose before capture" [Flush;PlanFinish] (work root 4 (Lifecycle ||| Dirty))
tape "acquire after flush" [Capture;PlanFinish] (finish root 0 Capturing)
tape "revoke and refresh together" [RetireCapture;Refresh;Checkpoint;PlanWait] (finish root 0 Detached)

let delivery op arg = child (DeliveryWire.request op 7 false arg) |> ignore
delivery DeliveryWire.FocusIn 0
delivery DeliveryWire.Configure 15
delivery DeliveryWire.Ack DeliveryWire.FocusIn
tape "retry writable control" [RetryControl;Tick;PlanWork] (child (wake (ControlBase-7) 1 false false))
tape "traffic still yields" [Checkpoint;PlanWait] (work child 250000 0)
check "partial ack keeps writable interest and clock across wrap" (749700, 128) (wait child 250000 0)
tape "closed control" [ResetControl;Tick;PlanWork] (child (wake (ControlBase-7) -2 true false))
delivery DeliveryWire.Reset 0
check "reset removes interest" (749700, 0) (wait child 250000 0)
delivery DeliveryWire.Close 0
send child CompositWire.Remove 7 0 |> ignore
check "removal cancels wait" (749700, 0) (wait child 250000 0)
tape "timer" [Tick;PlanWork] (child (wake Timer -1 false false))
tape "clock rearmed" [Checkpoint;PlanWait] (work child 999700 0)
check "next tick" (1000000, 0) (wait child 999700 0)
tape "normal request" [Serve;Tick;PlanWork] (child (wake 1 64 false false))
tape "launch callback" [PlanFinish] (work child 999701 Lifecycle)
tape "launch takes priority" [LaunchBase+2;PlanFinish] (finish child 12 (LaunchPending ||| AttachPending))
tape "failed launch leaves slot to incoming" [AttachBase+2;Refresh;Checkpoint;PlanWait] (finish child 12 AttachPending)
tape "full set rejects instead of overwriting" [SkipLaunch;RejectAttach;Checkpoint;PlanWait] (finish child 0 (LaunchPending ||| AttachPending))

let notify event now = send nested FrameWire.Notify now event |> ignore
notify FrameWire.Blocked 5
check "blocked damage sleeps" (-1, ParentWait) (wait nested 6 (Blocked ||| Dirty))
tape "parent credit" [ParentWritable;PlanWork] (nested (wake ParentSource 1 false false))
notify FrameWire.Writable 6
tape "retry retained damage" [Flush;Checkpoint;PlanWait] (work nested 6 Dirty)
notify FrameWire.Submitted 7
check "parent watchdog" (11999999, 0) (wait nested 8 Dirty)
tape "parent reply" [ParentReply;PlanWork] (nested (wake 11 3 false false))
notify FrameWire.Rejected 10
check "redamage backs off" (15999, 0) (wait nested 11 Dirty)
notify FrameWire.Submitted 16010
tape "timeout retires output" [Timeout;Stop] (work nested 12016010 Dirty)
tape "close does not launch or present" [Stop] (work child 1000000 (Closing ||| Lifecycle ||| Dirty))
printfn "compositor loop: scanout, nested deadlines, controls, bounded drains and retirement passed"
