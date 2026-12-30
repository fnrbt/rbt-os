module VulkanCommands

// Command pools, primary command buffers, fences and queue submission.
//
// Submission is synchronous: vkQueueSubmit runs every retained action before it
// returns. Other guest threads may still enter while an action is inside a native
// call, so in-flight objects carry an explicit pending state.
//
// Host allocation callbacks are unsupported: creation with them fails, and
// destruction with them is refused.

open EnvironmentRuntime
open VulkanCore

let tableSlots: int = 32
let maxActions: int = 256

// Command buffer states.
let stateInitial: int = 0
let stateRecording: int = 1
let stateExecutable: int = 2
let statePending: int = 3
let stateInvalid: int = 4

// Fence states.
let fenceUnsignaled: int = 0
let fenceSignaled: int = 1
let fencePending: int = 2

// VkCommandPoolCreateFlagBits
let poolTransient: int = 1
let poolResetBuffer: int = 2

// VkCommandBufferUsageFlagBits
let usageOneTime: int = 1
let usagePassContinue: int = 2
let usageSimultaneous: int = 4

let submitInfoBytes: int64 = 72L

// Concurrent blocking waits, each owning one clock slot after the futex word.
let waitSlots: int = 32
let waitClockOffset: int64 = 64L
/// Upper bound on one futex sleep. Loss raised outside a submission does not
/// wake waiters, so they must look again within this period.
let maxSleepNs: int64 = 50000000L

type CommandPool =
    { PoolId: int64
      PoolFlags: int }

type Fence =
    { FenceId: int64
      mutable FenceState: int
      // Ticket of the submission that signaled the fence. Zero while unsignaled,
      // and for a fence created signaled, which proves no submission complete.
      mutable FenceTicket: int64 }

type Recording =
    { RecorderId: int64
      OwnerPool: CommandPool
      Actions: (unit -> bool) option array
      mutable ActionCount: int
      mutable State: int
      mutable BeginFlags: int
      // First error recorded since begin; 0L while the recording is sound.
      mutable Error: int64
      mutable InPass: bool
      mutable Frame: VulkanPass.Frame option
      mutable Pass: VulkanPass.Pass option
      mutable Bound: VulkanPipeline.Pipeline option
      mutable Descriptor: VulkanDescriptors.Descriptor option
      mutable Vertex: VulkanMemory.Buffer option
      mutable Offset: int64
      mutable Index: VulkanMemory.Buffer option
      mutable IndexOffset: int64
      mutable IndexBytes: int
      // Dynamic viewport and scissor extents; 0 until set. They persist across
      // render passes for the whole recording.
      mutable DynamicWidth: int
      mutable DynamicHeight: int
      mutable ScissorWidth: int
      mutable ScissorHeight: int }

let emptyPools () : CommandPool option array =
    let table: CommandPool option array = Array.zeroCreate tableSlots
    for i in 0 .. tableSlots - 1 do
        table.[i] <- None
    table

let emptyRecorders () : Recording option array =
    let table: Recording option array = Array.zeroCreate tableSlots
    for i in 0 .. tableSlots - 1 do
        table.[i] <- None
    table

let emptyFences () : Fence option array =
    let table: Fence option array = Array.zeroCreate tableSlots
    for i in 0 .. tableSlots - 1 do
        table.[i] <- None
    table

let emptyActions () : (unit -> bool) option array =
    let table: (unit -> bool) option array = Array.zeroCreate maxActions
    for i in 0 .. maxActions - 1 do
        table.[i] <- None
    table

let pools: CommandPool option array = emptyPools ()
let recorders: Recording option array = emptyRecorders ()
let fences: Fence option array = emptyFences ()
let waiting: bool array = Array.zeroCreate waitSlots

// ---------------------------------------------------------------------------
// Lookup
// ---------------------------------------------------------------------------

let poolSlot (id: int64) : int =
    let mutable found: int = -1
    for i in 0 .. tableSlots - 1 do
        match pools.[i] with
        | Some pool -> if pool.PoolId = id then found <- i
        | None -> ()
    found

let freePoolSlot () : int =
    let mutable found: int = -1
    for i in 0 .. tableSlots - 1 do
        match pools.[i] with
        | Some _ -> ()
        | None -> if found < 0 then found <- i
    found

let getPool (id: int64) : CommandPool option =
    let slot: int = poolSlot id
    if slot < 0 then None else pools.[slot]

let recorderSlot (id: int64) : int =
    let mutable found: int = -1
    for i in 0 .. tableSlots - 1 do
        match recorders.[i] with
        | Some recorder -> if recorder.RecorderId = id then found <- i
        | None -> ()
    found

let freeRecorderSlot () : int =
    let mutable found: int = -1
    for i in 0 .. tableSlots - 1 do
        match recorders.[i] with
        | Some _ -> ()
        | None -> if found < 0 then found <- i
    found

let freeRecorderCount () : int =
    let mutable count: int = 0
    for i in 0 .. tableSlots - 1 do
        match recorders.[i] with
        | Some _ -> ()
        | None -> count <- count + 1
    count

let getRecorder (id: int64) : Recording option =
    let slot: int = recorderSlot id
    if slot < 0 then None else recorders.[slot]

let fenceSlot (id: int64) : int =
    let mutable found: int = -1
    for i in 0 .. tableSlots - 1 do
        match fences.[i] with
        | Some fence -> if fence.FenceId = id then found <- i
        | None -> ()
    found

let freeFenceSlot () : int =
    let mutable found: int = -1
    for i in 0 .. tableSlots - 1 do
        match fences.[i] with
        | Some _ -> ()
        | None -> if found < 0 then found <- i
    found

let getFence (id: int64) : Fence option =
    let slot: int = fenceSlot id
    if slot < 0 then None else fences.[slot]

// ---------------------------------------------------------------------------
// Recording state
// ---------------------------------------------------------------------------

let clearBindings (recorder: Recording) : unit =
    recorder.InPass <- false
    recorder.Frame <- None
    recorder.Pass <- None
    recorder.Bound <- None
    recorder.Descriptor <- None
    recorder.Vertex <- None
    recorder.Offset <- 0L
    recorder.Index <- None
    recorder.IndexOffset <- 0L
    recorder.IndexBytes <- 0

/// Drops every retained closure, binding and dynamic extent, then enters the
/// given state.
let clearRecorder (recorder: Recording) (state: int) : unit =
    for i in 0 .. recorder.ActionCount - 1 do
        recorder.Actions.[i] <- None
    recorder.ActionCount <- 0
    recorder.BeginFlags <- 0
    recorder.Error <- 0L
    clearBindings recorder
    recorder.DynamicWidth <- 0
    recorder.DynamicHeight <- 0
    recorder.ScissorWidth <- 0
    recorder.ScissorHeight <- 0
    recorder.State <- state

let failRecording (recorder: Recording) (error: int64) : unit =
    if recorder.Error = 0L then recorder.Error <- error

/// Marks the recording as failed; vkEndCommandBuffer reports the first failure.
let poison (recorder: Recording) : unit =
    failRecording recorder (-8L)

/// The recorder for a command buffer that can accept a command now.
/// A command arriving during a submission cannot be recorded. vkCmd* has no
/// result, so the recording is failed instead of silently losing the command.
let recording (cb: int64) : Recording option =
    match getRecorder cb with
    | Some recorder ->
        if recorder.State <> stateRecording || recorder.Error <> 0L then
            None
        elif busy then
            failRecording recorder (-1L)
            None
        else
            Some recorder
    | None -> None

let append (recorder: Recording) (action: unit -> bool) : unit =
    if recorder.State = stateRecording && recorder.Error = 0L then
        if recorder.ActionCount >= maxActions then
            failRecording recorder (-1L)
        else
            recorder.Actions.[recorder.ActionCount] <- Some action
            recorder.ActionCount <- recorder.ActionCount + 1

let poolPending (poolId: int64) : bool =
    let mutable pending: bool = false
    for i in 0 .. tableSlots - 1 do
        match recorders.[i] with
        | Some recorder ->
            if recorder.OwnerPool.PoolId = poolId && recorder.State = statePending then
                pending <- true
        | None -> ()
    pending

let freeRecorder (slot: int) : unit =
    match recorders.[slot] with
    | Some recorder ->
        clearRecorder recorder stateInvalid
        recorders.[slot] <- None
        drop ()
    | None -> ()

// ---------------------------------------------------------------------------
// Command pools
// ---------------------------------------------------------------------------

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCreateCommandPool")>]
let vkCreateCommandPool (device: int64) (info: int64) (allocator: int64) (output: int64) : int64 =
    if not (validDevice device) || info = 0L || output = 0L then
        -3L
    elif not (header info 39) then
        -3L
    elif allocator <> 0L then
        -8L
    else
        let flags: int = r info 16
        let family: int = r info 20
        if (flags &&& ~~~(poolTransient ||| poolResetBuffer)) <> 0 then
            -8L
        elif family <> 0 then
            -3L
        else
            let slot: int = freePoolSlot ()
            if slot < 0 then
                -1L
            else
                let id: int64 = fresh ()
                let pool: CommandPool = { PoolId = id; PoolFlags = flags }
                pools.[slot] <- Some pool
                own ()
                wp output 0 id
                0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkDestroyCommandPool")>]
let vkDestroyCommandPool (device: int64) (poolId: int64) (allocator: int64) : int64 =
    if validDevice device && allocator = 0L then
        let slot: int = poolSlot poolId
        if slot >= 0 && not (poolPending poolId) then
            for i in 0 .. tableSlots - 1 do
                match recorders.[i] with
                | Some recorder -> if recorder.OwnerPool.PoolId = poolId then freeRecorder i
                | None -> ()
            pools.[slot] <- None
            drop ()
    0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkResetCommandPool")>]
let vkResetCommandPool (device: int64) (poolId: int64) (flagsArg: int64) : int64 =
    let flags: int = int flagsArg
    if not (validDevice device) || poolSlot poolId < 0 then
        -3L
    elif (flags &&& ~~~1) <> 0 then
        -8L
    elif poolPending poolId then
        -1L
    else
        for i in 0 .. tableSlots - 1 do
            match recorders.[i] with
            | Some recorder ->
                if recorder.OwnerPool.PoolId = poolId then clearRecorder recorder stateInitial
            | None -> ()
        0L

// ---------------------------------------------------------------------------
// Command buffers
// ---------------------------------------------------------------------------

let createRecorder (pool: CommandPool) : Recording =
    let recorder: Recording =
        { RecorderId = fresh ()
          OwnerPool = pool
          Actions = emptyActions ()
          ActionCount = 0
          State = stateInitial
          BeginFlags = 0
          Error = 0L
          InPass = false
          Frame = None
          Pass = None
          Bound = None
          Descriptor = None
          Vertex = None
          Offset = 0L
          Index = None
          IndexOffset = 0L
          IndexBytes = 0
          DynamicWidth = 0
          DynamicHeight = 0
          ScissorWidth = 0
          ScissorHeight = 0 }
    recorder

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkAllocateCommandBuffers")>]
let vkAllocateCommandBuffers (device: int64) (info: int64) (output: int64) : int64 =
    if not (validDevice device) || info = 0L || output = 0L then
        -3L
    elif not (header info 40) then
        -3L
    else
        let level: int = r info 24
        let count: int = r info 28
        // Vulkan requires every output entry to be NULL when allocation fails.
        for i in 0 .. count - 1 do
            wp (output + int64 i * 8L) 0 0L
        match getPool (p info 16) with
        | None -> -3L
        | Some pool ->
            if level <> 0 then
                -8L
            elif count = 0 then
                -3L
            elif count < 0 || count > freeRecorderCount () then
                -1L
            else
                for i in 0 .. count - 1 do
                    let slot: int = freeRecorderSlot ()
                    let recorder: Recording = createRecorder pool
                    recorders.[slot] <- Some recorder
                    own ()
                    wp (output + int64 i * 8L) 0 recorder.RecorderId
                0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkFreeCommandBuffers")>]
let vkFreeCommandBuffers (device: int64) (poolId: int64) (countArg: int64) (buffers: int64) : int64 =
    let count: int = int countArg
    if validDevice device && poolSlot poolId >= 0 && buffers <> 0L then
        for i in 0 .. count - 1 do
            let slot: int = recorderSlot (p (buffers + int64 i * 8L) 0)
            if slot >= 0 then
                match recorders.[slot] with
                | Some recorder ->
                    if recorder.OwnerPool.PoolId = poolId && recorder.State <> statePending then
                        freeRecorder slot
                | None -> ()
    0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkResetCommandBuffer")>]
let vkResetCommandBuffer (cb: int64) (flagsArg: int64) : int64 =
    let flags: int = int flagsArg
    match getRecorder cb with
    | None -> -3L
    | Some recorder ->
        if (flags &&& ~~~1) <> 0 then
            -8L
        elif (recorder.OwnerPool.PoolFlags &&& poolResetBuffer) = 0 then
            -3L
        elif recorder.State = statePending then
            -1L
        else
            clearRecorder recorder stateInitial
            0L

/// Beginning a finished buffer resets it, which its pool must permit.
let canBegin (recorder: Recording) : bool =
    if recorder.State = stateInitial then
        true
    elif recorder.State = stateExecutable || recorder.State = stateInvalid then
        (recorder.OwnerPool.PoolFlags &&& poolResetBuffer) <> 0
    else
        false

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkBeginCommandBuffer")>]
let vkBeginCommandBuffer (cb: int64) (info: int64) : int64 =
    match getRecorder cb with
    | None -> -3L
    | Some recorder ->
        if info = 0L then
            -3L
        elif not (header info 42) then
            -3L
        else
            // Primary buffers ignore RENDER_PASS_CONTINUE and pInheritanceInfo.
            let flags: int = r info 16
            let exclusive: int = usageOneTime ||| usageSimultaneous
            if (flags &&& ~~~(exclusive ||| usagePassContinue)) <> 0 then
                -8L
            elif (flags &&& exclusive) = exclusive then
                -3L
            elif not (canBegin recorder) then
                -3L
            else
                clearRecorder recorder stateRecording
                recorder.BeginFlags <- flags
                0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkEndCommandBuffer")>]
let vkEndCommandBuffer (cb: int64) : int64 =
    match getRecorder cb with
    | None -> -3L
    | Some recorder ->
        if recorder.State <> stateRecording then
            -3L
        else
            if recorder.InPass then failRecording recorder (-3L)
            let error: int64 = recorder.Error
            if error <> 0L then
                clearRecorder recorder stateInvalid
                error
            else
                // Actions captured what they need; bindings end with recording.
                clearBindings recorder
                recorder.State <- stateExecutable
                0L

// ---------------------------------------------------------------------------
// Submission
// ---------------------------------------------------------------------------

/// Moves a buffer to pending. A buffer repeated within one submission is only
/// accepted with SIMULTANEOUS_USE, which excludes ONE_TIME_SUBMIT.
let queueRecorder (cb: int64) : bool =
    match getRecorder cb with
    | None -> false
    | Some recorder ->
        if recorder.State = stateExecutable then
            recorder.State <- statePending
            true
        elif recorder.State = statePending then
            (recorder.BeginFlags &&& usageSimultaneous) <> 0
        else
            false

/// Undoes queueRecorder when a submission is rejected before it runs.
let unqueueRecorders () : unit =
    for i in 0 .. tableSlots - 1 do
        match recorders.[i] with
        | Some recorder ->
            if recorder.State = statePending then recorder.State <- stateExecutable
        | None -> ()

/// Retires pending buffers after execution. One-time buffers, and all buffers
/// of a failed submission, become invalid and release their closures.
let retireRecorders (completed: bool) : unit =
    for i in 0 .. tableSlots - 1 do
        match recorders.[i] with
        | Some recorder ->
            if recorder.State = statePending then
                if completed && (recorder.BeginFlags &&& usageOneTime) = 0 then
                    recorder.State <- stateExecutable
                else
                    clearRecorder recorder stateInvalid
        | None -> ()

/// Validates one VkSubmitInfo and queues its buffers. Returns a VkResult.
let queueSubmission (info: int64) : int64 =
    if not (header info 4) then
        -3L
    elif r info 16 <> 0 || r info 56 <> 0 then
        // Semaphores are not supported.
        -8L
    else
        let count: int = r info 40
        let buffers: int64 = p info 48
        if count < 0 || (count > 0 && buffers = 0L) then
            -3L
        else
            let mutable result: int64 = 0L
            let mutable i: int = 0
            while result = 0L && i < count do
                if not (queueRecorder (p (buffers + int64 i * 8L) 0)) then result <- -3L
                i <- i + 1
            result

let runRecorder (recorder: Recording) : bool =
    let mutable ok: bool = not lost
    let mutable i: int = 0
    while ok && i < recorder.ActionCount do
        match recorder.Actions.[i] with
        | Some action ->
            ok <- action ()
            if lost then ok <- false
        | None -> ok <- false
        i <- i + 1
    ok

let runSubmission (info: int64) : bool =
    let count: int = r info 40
    let buffers: int64 = p info 48
    let mutable ok: bool = true
    let mutable i: int = 0
    while ok && i < count do
        match getRecorder (p (buffers + int64 i * 8L) 0) with
        | Some recorder ->
            // Only buffers accepted by queueSubmission are pending.
            if recorder.State = statePending then
                ok <- runRecorder recorder
            else
                ok <- false
        | None -> ok <- false
        i <- i + 1
    ok

let queueSubmissions (count: int) (submits: int64) : int64 =
    let mutable result: int64 = 0L
    let mutable i: int = 0
    while result = 0L && i < count do
        result <- queueSubmission (submits + int64 i * submitInfoBytes)
        i <- i + 1
    if result <> 0L then unqueueRecorders ()
    result

/// Runs queued submissions in order. A failure can leave earlier work applied,
/// which Vulkan only permits to be reported as device loss. Color writes made
/// meanwhile are attributed to the ticket.
let runSubmissions (count: int) (submits: int64) (ticket: int64) : bool =
    busy <- true
    currentSubmission <- ticket
    let mutable ok: bool = true
    let mutable i: int = 0
    while ok && i < count do
        ok <- runSubmission (submits + int64 i * submitInfoBytes)
        i <- i + 1
    if not ok then lost <- true
    retireRecorders ok
    currentSubmission <- 0L
    busy <- false
    ok

let fenceSubmittable (fenceId: int64) : bool =
    if fenceId = 0L then
        true
    else
        match getFence fenceId with
        | Some fence -> fence.FenceState = fenceUnsignaled
        | None -> false

/// Only a signaled fence carries a ticket; other states take zero.
let setFenceState (fenceId: int64) (state: int) (ticket: int64) : unit =
    match getFence fenceId with
    | Some fence ->
        fence.FenceState <- state
        fence.FenceTicket <- ticket
    | None -> ()

let hasWaiters () : bool =
    let mutable found: bool = false
    for i in 0 .. waitSlots - 1 do
        if waiting.[i] then found <- true
    found

/// Advances the wait generation and wakes every waiter. The wake is a native
/// call that lets other threads in, so callers publish all state (fence, lost,
/// busy) first and touch none of it afterwards.
let wakeWaiters () : unit =
    if hasWaiters () then
        ptrWrite32 waitBase (ptrRead32 waitBase + 1)
        // A failed wake only delays waiters until their bounded sleep ends.
        let _woken: int64 = futexWake waitBase waitSlots
        ()

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkQueueSubmit")>]
let vkQueueSubmit (queue: int64) (countArg: int64) (submits: int64) (fenceId: int64) : int64 =
    let count: int = int countArg
    if not (validQueue queue) then
        -3L
    elif lost then
        -4L
    elif busy then
        -1L
    elif count < 0 || (count > 0 && submits = 0L) then
        -3L
    elif not (fenceSubmittable fenceId) then
        -3L
    else
        let queued: int64 = queueSubmissions count submits
        if queued <> 0L then
            queued
        else
            let ticket: int64 = fresh ()
            setFenceState fenceId fencePending 0L
            if runSubmissions count submits ticket then
                setFenceState fenceId fenceSignaled ticket
                if fenceId <> 0L then wakeWaiters ()
                0L
            else
                setFenceState fenceId fenceUnsignaled 0L
                wakeWaiters ()
                -4L

/// Submissions finish before vkQueueSubmit returns, so the queue is idle unless
/// another thread is inside one. That cannot be waited for here, so it is an
/// error rather than a false report of idleness.
let idleResult () : int64 =
    if lost then -4L
    elif busy then -1L
    else 0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkQueueWaitIdle")>]
let vkQueueWaitIdle (queue: int64) : int64 =
    if validQueue queue then idleResult () else -3L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkDeviceWaitIdle")>]
let vkDeviceWaitIdle (device: int64) : int64 =
    if validDevice device then idleResult () else -3L

// ---------------------------------------------------------------------------
// Fences
// ---------------------------------------------------------------------------

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCreateFence")>]
let vkCreateFence (device: int64) (info: int64) (allocator: int64) (output: int64) : int64 =
    if not (validDevice device) || info = 0L || output = 0L then
        -3L
    elif not (header info 8) then
        -3L
    elif allocator <> 0L then
        -8L
    else
        let flags: int = r info 16
        if (flags &&& ~~~1) <> 0 then
            -8L
        else
            let slot: int = freeFenceSlot ()
            if slot < 0 then
                -1L
            else
                let id: int64 = fresh ()
                let state: int = if flags = 1 then fenceSignaled else fenceUnsignaled
                let fence: Fence = { FenceId = id; FenceState = state; FenceTicket = 0L }
                fences.[slot] <- Some fence
                own ()
                wp output 0 id
                0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkDestroyFence")>]
let vkDestroyFence (device: int64) (fenceId: int64) (allocator: int64) : int64 =
    if validDevice device && allocator = 0L then
        let slot: int = fenceSlot fenceId
        if slot >= 0 then
            match fences.[slot] with
            | Some fence ->
                if fence.FenceState <> fencePending then
                    fences.[slot] <- None
                    drop ()
            | None -> ()
    0L

let fenceResettable (fenceId: int64) : bool =
    match getFence fenceId with
    | Some fence -> fence.FenceState <> fencePending
    | None -> false

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkResetFences")>]
let vkResetFences (device: int64) (countArg: int64) (handles: int64) : int64 =
    let count: int = int countArg
    if not (validDevice device) || count <= 0 || handles = 0L then
        -3L
    else
        // Check every fence first so a rejected call changes nothing.
        let mutable ok: bool = true
        let mutable i: int = 0
        while ok && i < count do
            ok <- fenceResettable (p (handles + int64 i * 8L) 0)
            i <- i + 1
        if not ok then
            -3L
        else
            for j in 0 .. count - 1 do
                setFenceState (p (handles + int64 j * 8L) 0) fenceUnsignaled 0L
            0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkGetFenceStatus")>]
let vkGetFenceStatus (device: int64) (fenceId: int64) : int64 =
    if not (validDevice device) then
        -3L
    else
        match getFence fenceId with
        | None -> -3L
        | Some fence ->
            if lost then -4L
            elif fence.FenceState = fenceSignaled then 0L
            else 1L

/// Evaluates a wait against current state: 0L satisfied, 1L (VK_NOT_READY) not
/// yet satisfied, negative on error. A satisfied wait is always reported to the
/// application, so it also records the newest submission its signaled fences
/// prove complete. Makes no native calls.
let fencesResult (device: int64) (count: int) (handles: int64) (waitAll: bool) : int64 =
    if not (validDevice device) then
        -3L
    elif lost then
        -4L
    else
        let mutable valid: bool = true
        let mutable signaled: int = 0
        let mutable newest: int64 = 0L
        let mutable i: int = 0
        while valid && i < count do
            match getFence (p (handles + int64 i * 8L) 0) with
            | Some fence ->
                if fence.FenceState = fenceSignaled then
                    signaled <- signaled + 1
                    if fence.FenceTicket > newest then newest <- fence.FenceTicket
            | None -> valid <- false
            i <- i + 1
        if not valid then -3L
        elif signaled = count || (not waitAll && signaled > 0) then
            if newest > observedSubmission then observedSubmission <- newest
            0L
        else 1L

let leaseWaitSlot () : int =
    let mutable found: int = -1
    for i in 0 .. waitSlots - 1 do
        if found < 0 && not waiting.[i] then found <- i
    if found >= 0 then waiting.[found] <- true
    found

/// Monotonic time read through the caller's own clock slot; -1L on failure.
let waitClock (slot: int) : int64 =
    let address: int64 = waitBase + waitClockOffset + int64 slot * 8L
    if clockNowNs address <> 0 then -1L else ptrRead64 address

/// Sleeps while the generation is unchanged. False on an unexpected error.
let waitSleep (generation: int) (sleepNs: int64) : bool =
    if futexWait waitBase generation sleepNs = 0 then
        true
    else
        let error: int = ptrRead32 (errnoAddress ())
        // EINTR, EAGAIN (generation already advanced), ETIMEDOUT
        error = 4 || error = 11 || error = 110

/// Blocks until the wait is satisfied, fails or times out. A negative timeout is
/// an unsigned value of at least 292 years, UINT64_MAX included: no deadline.
let blockOnFences (slot: int) (device: int64) (count: int) (handles: int64) (waitAll: bool) (timeout: int64) : int64 =
    let finite: bool = timeout >= 0L
    let start: int64 = if finite then waitClock slot else 0L
    let mutable result: int64 = if start < 0L then -1L else 1L
    while result = 1L do
        // Read before evaluating: a completion during any later native call
        // changes the word, so the futex refuses to sleep.
        let generation: int = ptrRead32 waitBase
        result <- fencesResult device count handles waitAll
        if result = 1L then
            let mutable sleepNs: int64 = maxSleepNs
            if finite then
                let now: int64 = waitClock slot
                if now < 0L then
                    result <- -1L
                else
                    let remaining: int64 = timeout - (now - start)
                    if remaining <= 0L then
                        // The clock call may have let a completion in.
                        let last: int64 = fencesResult device count handles waitAll
                        result <- (if last = 1L then 2L else last)
                    elif remaining < sleepNs then
                        sleepNs <- remaining
            if result = 1L && not (waitSleep generation sleepNs) then
                result <- -1L
    result

/// Leaves `busy` alone so another thread can submit while this one sleeps.
/// Clock or futex failure, and more than 32 blocked waits, report -1L.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkWaitForFences")>]
let vkWaitForFences (device: int64) (countArg: int64) (handles: int64) (waitAllArg: int64) (timeout: int64) : int64 =
    let count: int = int countArg
    let waitAll: bool = int waitAllArg <> 0
    if not (validDevice device) || count <= 0 || handles = 0L then
        -3L
    else
        let current: int64 = fencesResult device count handles waitAll
        if current <> 1L then
            current
        elif timeout = 0L then
            2L
        elif waitBase = 0L then
            -3L
        else
            let slot: int = leaseWaitSlot ()
            if slot < 0 then
                -1L
            else
                let result: int64 = blockOnFences slot device count handles waitAll timeout
                waiting.[slot] <- false
                result
