/// The same continuation drives scanout, a nested surface and a packaged
/// desktop. Only sample again across an effect that can change the decision.
module EventLoop

open LoopWire

let private prepend action tail = (tail <<< 8) ||| int64 action
let private has flags bit = flags &&& bit <> 0

let create (frame: Composit.Desktop.Server.Frame) output =
    let mutable clients = 0
    let mutable capture = 0
    let mutable hosted = false
    let mutable first = true
    let mutable clock = false
    let mutable tickAt = 0
    let mutable refresh = false
    let mutable captured = false

    // Keep a stable deadline across unrelated traffic. The loop samples at
    // least once per second when a desktop clock is visible.
    let remaining now =
        1000000L - ((int64 now - int64 tickAt) &&& 0xFFFFFFFFL)

    let wait now facts controls =
        if first then tickAt <- now
        let mutable interests = controls
        let mutable delay = -1L
        if hosted then
            if has facts Blocked then interests <- interests ||| ParentWait
            let poll = FrameFlow.dispatch output FrameWire.Poll now (facts &&& Dirty)
            if poll <> FrameWire.Sleep then delay <- max 0L poll
        else
            interests <- interests ||| DisplayWait
            if has facts Console then interests <- interests ||| ConsoleWait
        if frame.Pending || (first && not hosted) then delay <- 0L
        elif clock then
            let left = max 0L (remaining now)
            if delay < 0L || left < delay then delay <- left
        (int64 interests <<< 32) ||| (delay &&& 0xFFFFFFFFL)

    let wake msg flags =
        let source = (flags &&& SourceMask) + Timer
        let closed = has flags Closed
        let display = source = capture + 1
        let mutable actions = int64 PlanWork
        if not hosted then actions <- prepend DrainConsole actions
        if clock then actions <- prepend Tick actions
        if source = ParentSource && hosted then actions <- prepend ParentWritable actions
        elif source <= ControlBase && source > ParentSource then
            actions <- prepend (if closed then ResetControl else RetryControl) actions
        elif source >= 0 then
            if source < clients then
                if closed || msg < 0 || msg > 64 || msg &&& 3 <> 0 then
                    refresh <- true
                    actions <- prepend Reap actions
                else actions <- prepend Serve actions
            elif source < capture then
                // Consume the selected record and at most 128 additional
                // motion records, stopping on a barrier or an empty source.
                if closed && not hosted then
                    refresh <- true
                    actions <- prepend Retire actions
                else actions <- prepend Drain (prepend 128 actions)
            elif source = capture && not hosted then actions <- prepend CaptureRequest actions
            elif display && not hosted && closed then
                refresh <- true
                actions <- prepend ReplaceDisplay actions
            elif source = capture + 2 && hosted then actions <- prepend ParentReply actions
            elif source >= capture + 3 then
                if closed then
                    refresh <- true
                    actions <- prepend Retire actions
                if source = capture + 3 then
                    if not hosted then actions <- prepend Audio actions
                elif not closed then actions <- prepend Callback actions
        if source = FenceSource || has flags FenceDue then actions <- prepend Promote actions
        if not hosted then
            if first || display then actions <- prepend Hotplug actions
            actions <- prepend ServiceDisplay actions
        first <- false
        actions

    let checkpoint () =
        let actions = prepend Checkpoint (int64 PlanWait)
        if refresh then
            refresh <- false
            prepend Refresh actions
        else actions

    let work now facts =
        if clock && remaining now <= 0L then tickAt <- now
        if has facts Closing then int64 Stop
        else
            let dirty = facts &&& Dirty
            let poll = if hosted then FrameFlow.dispatch output FrameWire.Poll now dirty else FrameWire.Sleep
            if poll = FrameWire.TimedOut then prepend Timeout (int64 Stop)
            else
                let retire = has facts InputEnded && not hosted
                if retire then refresh <- true
                let mutable actions = if has facts Lifecycle then int64 PlanFinish else checkpoint ()
                if frame.Pending || (if hosted then poll = 0L else dirty <> 0) then
                    actions <- prepend Flush actions
                if retire then actions <- prepend Retire actions
                actions

    let finish vacant facts =
        // Drawing may have re-invalidated the scene. A capture can itself
        // detach its stream, so observe that result before changing the set.
        if not captured && has facts Capturing && not frame.Pending then
            captured <- true
            prepend Capture (int64 PlanFinish)
        else
            let launch = has facts LaunchPending
            let attach = has facts AttachPending
            if has facts Detached || ((launch || attach) && vacant <> 0) then refresh <- true
            // The launcher may fail; allocate the incoming port against
            // the resulting set, not against a speculative reservation.
            let mutable actions =
                if launch && attach && vacant <> 0 then int64 PlanFinish
                else
                    captured <- false
                    checkpoint ()
            if launch || attach then
                if vacant = 0 then
                    if attach then actions <- prepend RejectAttach actions
                    if launch then actions <- prepend SkipLaunch actions
                else
                    let mutable slot = 0
                    while vacant &&& (1 <<< slot) = 0 do slot <- slot + 1
                    actions <- prepend ((if launch then LaunchBase else AttachBase) + slot) actions
            if has facts Detached then actions <- prepend RetireCapture actions
            actions

    fun op arg extra controls ->
        match op with
        | Bind ->
            clients <- arg
            capture <- clients + (extra &&& SourceMask)
            hosted <- has extra Hosted
            clock <- has extra Clock
            first <- true
            refresh <- false
            captured <- false
            if has extra Failed then int64 Stop else int64 PlanWait
        | Wait -> wait arg extra controls
        | Wake -> wake arg extra
        | Work -> work arg extra
        | Finish -> finish (arg &&& 255) extra
        | _ -> -1L
