// AArch64 EL0 scheduling (os/arch/arm64/interrupt.fs): arm_irq_tick's preemption, arm_user_sync's isolation
// probes, blocking endpoint calls, page grants and exits, and their rejection of anything else, with the real
// endpoint and grant code (os/arch/arm64/endpoint.fs, grant.fs) on the host layer's simulated memory (HostMem).
//   dotnet fsi scripts/test_arm64_interrupt.fsx
// The script plays the assembly's and the user program's parts: it builds the first frames, edits the
// running task's saved frame as the program would, commits the grant mapping the kernel asks for, and runs
// whichever frame the kernel returns. The restart trace also runs gicInit against a simulated GICv3.
// Page tables, TLBI and the assembly itself are not covered.
// Everything before "Managed code" runs without it, as only this fixture does: the noalloc F# makes progress and
// the original code makes the calls.
#load "../tools/hostbuild/layer/HostPrelude.fs" "../os/rc_attrs.fs" "../os/units.fs" "../tools/hostbuild/layer/HostMem.fs" "../tools/hostbuild/layer/VirtualClock.fs" "../tools/hostbuild/layer/HostIrq.fs" "../tools/hostbuild/layer/Raw.fs" "../os/addr.fs" "../os/arch/arm64/abi.fs" "../os/arch/arm64/platform.fs" "../os/arch/arm64/FdtRanges.fs" "../os/arch/arm64/hal.fs" "../os/arch/arm64/hw.fs" "../os/mem.fs" "../os/arch/arm64/simple_fb.fs" "../os/arch/arm64/apple_soc.fs" "../os/ipc_scalar.fs" "../os/arch/arm64/endpoint.fs" "../os/arch/arm64/grant.fs" "../os/arch/arm64/user_layout.fs" "../os/arch/arm64/interrupt.fs"

open System
open HostLayer

// Layout shared with interrupt.S and the kernel, restated so that a changed offset fails here.
let bootUart, bootTtbr0, userTtbr0, userPrivate, bootState = 0x8UL, 0x100UL, 0x180UL, 0x190UL, 0x200UL
let ticks, progress, switches, timerId, quantum = 0UL, 8UL, 24UL, 32UL, 40UL
let current, frames, bootSp, result = 48UL, 56UL, 72UL, 80UL
let calls, enosysCalls, stages, evidence, labels = 0x58UL, 0x68UL, 0x78UL, 0x88UL, 0xD8UL
// Lifecycle and IPC fields have fixed offsets from the boot page; here, like the rest, from the state.
let bootEndpoint = 0x1B8UL
let epoch, previousA, previousGrant, reportedDenials = 0xB00UL, 0xB08UL, 0xB18UL, 0xB28UL
let issuedA, issuedGrant, reapedEpoch, observedDenials = 0xBC0UL, 0xBD0UL, 0xBE0UL, 0xBE8UL
let fromBoot (offset: uint64) = offset - bootState
let preemptions, exitStatuses, runStates = fromBoot 0x400UL, fromBoot 0x410UL, fromBoot 0x420UL
let sends, receives, sendBlocks, receiveBlocks = fromBoot 0x430UL, fromBoot 0x438UL, fromBoot 0x440UL, fromBoot 0x448UL
let wakes, closes, denials, eofs = fromBoot 0x450UL, fromBoot 0x458UL, fromBoot 0x460UL, fromBoot 0x468UL
let digits, syncSwitches, accumulated = fromBoot 0x470UL, fromBoot 0x478UL, fromBoot 0x480UL
let deniedSend, deniedReceive, deniedClose, deniedOutput = fromBoot 0x488UL, fromBoot 0x490UL, fromBoot 0x498UL, fromBoot 0x4A0UL
/// Bit per lane: a word was received after the client closed the lane and before it exited.
let closedReceives = fromBoot 0x4A8UL
let runnable, sending, receiving, exited = 0UL, 1UL, 2UL, 3UL
let schedulingEnd, stateEnd = fromBoot 0x2E0UL, fromBoot 0x4B0UL
// Private page: tag, progress, then the tickets initIpc hands out.
let laneA, laneB, outputTicket, foreignA = 16UL, 24UL, 32UL, 40UL
let privateWords = 6
let frameBytes, x0, x1, x2, x8, x19, x20, x21, x22 = 816UL, 0UL, 8UL, 16UL, 64UL, 152UL, 160UL, 168UL, 176UL
let x30, elr, spsr, spEl0, q31, tpidr, ttbr0 = 240UL, 248UL, 256UL, 280UL, 784UL, 800UL, 808UL
let frameWords = int frameBytes / 8
let timer, allStages = 30UL, 7

let userText, userGuard, stackLow, stackTop = 0x4000000000UL, 0x4000012000UL, 0x4000013000UL, 0x4000017000UL
let userSpsr = 0x340UL
// The first HostMem window lands at MmioBase; giving it that physical address too makes it identity mapped.
let kernelStart, uart = 0x40200000UL, uint64 HostMem.MmioBase
// Where the user program happens to be linked: no spacing may be assumed. The code ends inside its page;
// the rest of the page is padding.
let textStart, textBytes = 0x40345000UL, 0x94UL
let trapOffsets = [| 0x10UL; 0x1CUL; 0x28UL; 0x30UL; 0x44UL; 0x50UL; 0x64UL |]
/// The compiled F# is [loopOffset, loopEnd); system calls return to callReturn, outside it.
let callReturn, loopOffset, loopEnd = 0x74UL, 0x80UL, 0x90UL
/// The four instructions that probe the granted page, by fault bit.
let grantOffsets = [| 0x38UL; 0x58UL; 0x6CUL; 0x78UL |]
/// With managed code the range is the shim [shimStart, shimEnd) instead: the only svc for managed calls, which
/// also returns to callReturn, and every grant probe but the first.
let shimStart, ipcOffset, shimEnd = 0x6CUL, 0x70UL, 0x90UL
let managedGrantOffsets = [| 0x38UL; 0x78UL; 0x80UL; 0x88UL |]

let svc0, enosys = 0x56000000UL, uint64 -38L
let ebadf, einval, eof, edeadlk = uint64 -9L, uint64 -22L, uint64 -32L, uint64 -35L

let get (address: uint64) = uint64 (HostMem.read (int64 address) 8)
let set (address: uint64) (value: uint64) = HostMem.write (int64 address) 8 (int64 value)

let mutable checks = 0
let failures = ResizeArray<string>()
let expect name (wanted: 'a) (actual: 'a) =
    checks <- checks + 1
    if actual <> wanted then failures.Add(sprintf "%s: expected %A, got %A" name wanted actual)

let guarded name (call: unit -> uint64) =
    try call ()
    with error ->
        failures.Add(sprintf "%s: threw %s" name error.Message)
        UInt64.MaxValue

/// A PL011 whose FIFOs are always empty: the flag register reads, the data register records.
let pl011 (written: ResizeArray<uint64>) =
    { new IIoWindow with
        member _.Read(off, _) =
            if off = 0x18L then 0x90L else raise (HostFault(sprintf "PL011: read of register 0x%X" off))
        member _.Write(off, _, value) =
            if off = 0L then written.Add(uint64 value &&& 0xFFUL)
            else raise (HostFault(sprintf "PL011: write to register 0x%X" off)) }

/// Frame holds each task's fixed frame address, 816 bytes below its kernel stack top. Written is what the
/// UART was sent. All addresses are kernel virtual; the boot page holds the endpoint page's physical one.
type Machine =
    { Boot: uint64; State: uint64; Table: uint64; Frame: uint64[]; Private: uint64[]; Endpoint: uint64; Written: ResizeArray<uint64> }
let perTask (offset: uint64) (task: int) = offset + 8UL * uint64 task
let tagOf (task: int) = uint64 task + 1UL
let spaceOf (m: Machine) task = get (m.Boot + perTask userTtbr0 task)

let machine () =
    HostMem.reset ()
    let page () = uint64 (HostMem.physToKva (HostMem.allocPhys 4096L))
    let info = page ()
    let table = page ()
    let m =
        { Boot = info
          State = info + bootState
          Table = table
          Frame = Array.init 2 (fun _ -> page () + 4096UL - frameBytes)
          Private = Array.init 2 (fun _ -> page ())
          Endpoint = page ()
          Written = ResizeArray() }
    HostMem.addWindowAt (int64 uart) 4096L (pl011 m.Written) |> ignore
    set (info + bootUart) uart
    set (info + bootEndpoint) (uint64 (HostMem.kvaToPhys (int64 m.Endpoint)))
    set (info + bootTtbr0) 0x40010000UL
    set (info + epoch) 1UL
    Array.concat
        [ [| textStart; textStart + textBytes |]; Array.map ((+) textStart) trapOffsets
          [| kernelStart; textStart + loopOffset; textStart + loopEnd |]
          Array.map ((+) textStart) grantOffsets ]
    |> Array.iteri (fun i address -> set (table + 8UL * uint64 i) address)
    for task in 0 .. 1 do
        set (info + perTask userTtbr0 task) (((uint64 task + 1UL) <<< 48) ||| (0x40020000UL + 0x4000UL * uint64 task))
        set (info + perTask userPrivate task) m.Private.[task]
        set m.Private.[task] (tagOf task)
    m

/// The assembly installs these only after successful GIC initialization.
let installFrames (m: Machine) =
    set (m.State + labels) m.Table
    set (m.State + bootSp) (m.Table + 4096UL)
    for task in 0 .. 1 do
        let frame = m.Frame.[task]
        for offset in 0UL .. 8UL .. frameBytes - 8UL do set (frame + offset) 0UL
        set (m.State + perTask frames task) frame
        set (frame + elr) userText
        set (frame + spsr) userSpsr
        set (frame + spEl0) stackTop
        set (frame + q31) (tagOf task)
        set (frame + ttbr0) (spaceOf m task)

let bootWith (beforeIpc: Machine -> unit) =
    let m = machine ()
    beforeIpc m
    expect "initIpc" 1UL (guarded "initIpc" (fun () -> ArmInterrupt.initIpc m.State))
    set (m.State + timerId) timer
    set (m.State + quantum) 250000UL
    installFrames m
    m
let boot () = bootWith ignore

let snapshot address words = Array.init words (fun i -> get (address + 8UL * uint64 i))
let patched (words: uint64[]) (changes: (uint64 * uint64) list) =
    let copy = Array.copy words
    for offset, value in changes do copy.[int offset / 8] <- value
    copy
/// State (the gap between its two specified parts reads as 0), both frames, both private pages' live words,
/// the endpoint page and the UART output.
let memory (m: Machine) =
    let state =
        [| for offset in 0UL .. 8UL .. stateEnd - 8UL ->
               if offset >= schedulingEnd && offset < preemptions then 0UL else get (m.State + offset) |]
    [| state
       snapshot m.Frame.[0] frameWords
       snapshot m.Frame.[1] frameWords
       snapshot m.Private.[0] privateWords
       snapshot m.Private.[1] privateWords
       snapshot m.Endpoint 512
       m.Written.ToArray() |]

// Managed layout. Offsets from the boot page:
let managedWindows, managedTextBytes, managedCodeBytes = 0x918UL, 0xC00UL, 0xC08UL
let imageBounds (m: Machine) task text code =
    let slot = m.Boot + 24UL * uint64 task
    set (slot + managedTextBytes) text
    set (slot + managedCodeBytes) code
let recordOf (task: int) = 0x948UL + 0x80UL * uint64 task
let callsOf (task: int) = 0xA48UL + 0x30UL * uint64 task
let managedEnd = 0xAA8UL
// Offsets in a record; the first five are pairs, before and after the collection.
let samples, beats, elrs, sps, x22s = 0UL, 0x10UL, 0x20UL, 0x30UL, 0x68UL
let copiedReport, recordWords = 0x40UL, 15
// Offsets in a call record.
let callCount, callX30, callSp, callX22, callHash, callElr = 0UL, 8UL, 16UL, 24UL, 32UL, 40UL
let callWords = 6
// Offsets in the launch area.
let ack, heartbeat, reported, phaseAt, rendezvous, finalHash = 16UL, 24UL, 32UL, 72UL, 80UL, 96UL
let launchEpoch, priorA, priorGrant, denialMask = 104UL, 112UL, 120UL, 128UL
let launchWords = 20
let launchOf (m: Machine) task = m.Private.[task] + 0x800UL

let managedText, managedPc = 0x4000020000UL, 0x4000020010UL
let window, context, heapStart = 0x4000400000UL, 0x40004009D0UL, 0x4000401000UL
let runtimeLow, runtimeTop = 0x4000500000UL, 0x4000600000UL
let textSize, codeSize = 0x2000UL, 0x1000UL

let managedMode (m: Machine) = get (m.Boot + managedTextBytes) <> 0UL

/// The kernel's managed words, from the windows to the last call record, then both launch areas.
let managedMemory (m: Machine) =
    [| snapshot (m.Boot + managedWindows) (int (managedEnd - managedWindows) / 8)
       snapshot (launchOf m 0) launchWords
       snapshot (launchOf m 1) launchWords |]

/// SysQuery, the only accepted call that is not counted.
let sysQuery = 7UL

/// The managed words after the call in `task`'s frame is accepted: nothing changes without managed code. Every
/// call updates the saved registers, and every one but a query the count. An exit also copies the task's report
/// and final hash.
let withCall (m: Machine) task exiting =
    let before = managedMemory m
    if managedMode m then
        let frame, launch = m.Frame.[task], launchOf m task
        let field offset = callsOf task + offset - managedWindows
        before.[0] <-
            patched before.[0]
                [ if get (frame + x8) <> sysQuery then
                      yield field callCount, get (m.Boot + callsOf task + callCount) + 1UL
                  yield field callX30, get (frame + x30)
                  yield field callSp, get (frame + spEl0)
                  yield field callX22, heapStart
                  yield field callElr, userText + callReturn
                  if exiting then
                      yield field callHash, get (launch + finalHash)
                      for offset in 0UL .. 8UL .. 32UL do
                          yield recordOf task + copiedReport + offset - managedWindows, get (launch + reported + offset) ]
    before

let increment (before: uint64[][]) (counter: uint64) = counter, before.[0].[int counter / 8] + 1UL
/// `before` with changes to the state and to one task's frame.
let changed (before: uint64[][]) stateChanges task frameChanges =
    let after = Array.copy before
    after.[0] <- patched before.[0] stateChanges
    after.[1 + task] <- patched before.[1 + task] frameChanges
    after

let tick name (m: Machine) frame intid = guarded name (fun () -> ArmInterrupt.irqTick m.State frame intid)
let sync name (m: Machine) frame esr far = guarded name (fun () -> ArmInterrupt.userSync m.State frame esr far)

// ---- The user program ----

let trapAddress stage = userText + trapOffsets.[stage]
let stageOf (m: Machine) task = int (get (m.State + perTask stages task))

/// Put `task` at the instruction that traps at `stage`. Returns the ESR and FAR the CPU would report.
let arrange (m: Machine) task stage =
    let frame = m.Frame.[task]
    set (frame + elr) (trapAddress stage + (if stage < 2 then 4UL else 0UL))
    set (frame + x0) 0xAAAAUL
    set (frame + x8) (if stage = 0 then 1UL else 255UL)
    match stage with
    | 0 | 1 -> svc0, 0xDEAD0000UL    // FAR is stale after an svc
    | 2 -> 0x9200004FUL, userText
    | 3 -> 0x92000047UL, userGuard
    | 4 -> 0x9200000FUL, kernelStart
    | 5 -> 0x9200000FUL, uart
    | _ -> 0x9200000FUL, m.Private.[1 - task]

/// What one expected trap changes: (state changes, frame changes).
let effects before task stage esr far =
    let state: uint64[] = Array.head before
    let completed = perTask stages task, uint64 stage + 1UL
    if stage < 2 then
        let counter = perTask (if stage = 0 then calls else enosysCalls) task
        [ completed; counter, state.[int counter / 8] + 1UL ], [ x0, (if stage = 0 then tagOf task else enosys) ]
    else
        let slot = evidence + 16UL * uint64 (stage - 2)
        // Once task 1 has finished its traps, the evidence stays its own.
        let recorded = task = 1 || state.[int (perTask stages 1) / 8] <> uint64 allStages
        (completed :: (if recorded then [ slot, esr; slot + 8UL, far ] else [])), [ elr, trapAddress stage + 4UL ]

/// Deliver a trap that must be accepted as `stage`, and check every word it may and may not change.
let accept name (m: Machine) task stage esr far =
    let before = memory m
    expect (name + " handled") 1UL (sync name m m.Frame.[task] esr far)
    let stateChanges, frameChanges = effects before task stage esr far
    expect (name + " memory") (changed before stateChanges task frameChanges) (memory m)

let trap name (m: Machine) task =
    let stage = stageOf m task
    let esr, far = arrange m task stage
    accept (sprintf "%s, task %d stage %d" name task stage) m task stage esr far

/// The loop after the traps: progress goes up by the tag; registers, flags and SP are the program's own.
let compute (m: Machine) task =
    let count = m.Private.[task] + 8UL
    let frame = m.Frame.[task]
    set count (get count + tagOf task)
    set (frame + elr) (userText + loopOffset + 4UL * (get count % 4UL))
    set (frame + spsr) (userSpsr ||| ((get count &&& 15UL) <<< 28))
    set (frame + spEl0) (stackTop - 16UL * (get count % 8UL))
    set (frame + tpidr) (get count * 0x1111UL)
    for register in [ x19; x20; x21 ] do set (frame + register) (register - get count)

/// One quantum: up to `traps` of the remaining traps, then the loop.
let quantumOf name (m: Machine) task traps =
    for _ in 1 .. min traps (allStages - stageOf m task) do trap name m task
    compute m task

let running (m: Machine) = int (get (m.State + current))

/// Deliver one good tick to the running task: the peer runs next if it can. `sampled` says whether the
/// tick must count as a preemption of the F# loop.
let ticked name (m: Machine) sampled =
    let task = running m
    let peer = 1 - task
    let switching = get (m.State + perTask runStates peer) = runnable
    let before = memory m
    let next = tick name m m.Frame.[task] timer
    expect (name + " frame") m.Frame.[if switching then peer else task] next
    let changes =
        [ yield increment before ticks
          if switching then
              yield increment before switches
              yield current, uint64 peer
          if sampled then
              yield perTask progress task, get (m.Private.[task] + 8UL)
              yield increment before (perTask preemptions task) ]
    expect (name + " memory") (changed before changes task []) (memory m)

/// `count` quanta, each ended by a tick inside the loop.
let advance name (m: Machine) traps count =
    for n in 1 .. count do
        let label = sprintf "%s, tick %d" name n
        quantumOf label m (running m) traps
        ticked label m true

/// `task` is running and has completed `stage` traps.
let atStage name task stage =
    let m = boot ()
    advance name m allStages task
    for _ in 1 .. stage do trap name m task
    m

// ---- Full traces ----

// All traps in the first quantum, and traps spread over preemptions. No number of ticks ends the run.
for traps in [ allStages; 3; 2 ] do
    let name = sprintf "%d traps per quantum" traps
    let m = boot ()
    advance name m traps 20
    for task in 0 .. 1 do
        expect (sprintf "%s, task %d proof" name task) [ 1UL; 1UL; 7UL ]
            [ for at in [ calls; enosysCalls; stages ] -> get (m.State + perTask at task) ]
        expect (sprintf "%s, task %d progress" name task) (10UL * tagOf task) (get (m.State + perTask progress task))
        expect (sprintf "%s, task %d preemptions" name task) 10UL (get (m.State + perTask preemptions task))
    expect (name + ", still running") 0UL (get (m.State + result))
    expect (name + ", evidence")
        [| 0x9200004FUL; userText; 0x92000047UL; userGuard; 0x9200000FUL; kernelStart
           0x9200000FUL; uart; 0x9200000FUL; m.Private.[0] |]
        (snapshot (m.State + evidence) 10)

// Task 1 finishes its traps before task 0 starts: task 0's are accepted but leave the evidence alone.
let () =
    let name = "task 1 traps first"
    let m = boot ()
    advance name m 0 1
    advance name m allStages 2
    expect (name + ", last evidence") m.Private.[0] (get (m.State + evidence + 72UL))

// Only new progress seen at a PC inside the F# range is a sample; any other tick just schedules.
for name, offset, counted, sampled in
    [ "startup", 0UL, 2UL, false
      "before the F# range", loopOffset - 4UL, 2UL, false
      "first F# instruction", loopOffset, 2UL, true
      "last F# instruction", loopEnd - 4UL, 2UL, true
      "after the F# range", loopEnd, 2UL, false
      "no new progress", loopOffset, 0UL, false ] do
    let m = boot ()
    for task in 0 .. 1 do
        set (m.Frame.[task] + elr) (userText + offset)
        set (m.Private.[task] + 8UL) counted
        ticked (sprintf "%s, task %d" name task) m sampled

// ---- Rejected contexts ----

let inFrame offset (value: Machine -> int -> uint64) =
    fun (m: Machine) task -> set (m.Frame.[task] + offset) (value m task)
let inState offset (value: Machine -> int -> uint64) =
    fun (m: Machine) task -> set (m.State + offset) (value m task)
let constant (value: uint64) = fun (_: Machine) (_: int) -> value

/// Damage to a task's saved context; the task is either the interrupted one or the next one.
let contexts: (string * (Machine -> int -> unit)) list =
    [ "SP below the stack", inFrame spEl0 (constant (stackLow - 16UL))
      "SP above the stack", inFrame spEl0 (constant (stackTop + 16UL))
      "SP misaligned", inFrame spEl0 (constant (stackTop - 8UL))
      "SP in the kernel", inFrame spEl0 (fun m task -> m.Frame.[task])
      "IRQs masked", inFrame spsr (constant 0x3C0UL)
      "debug unmasked", inFrame spsr (constant 0x140UL)
      "EL1h", inFrame spsr (constant 0x345UL)
      "EL1t", inFrame spsr (constant 0x344UL)
      "AArch32", inFrame spsr (constant 0x350UL)
      "illegal state", inFrame spsr (constant 0x100340UL)
      "single step", inFrame spsr (constant 0x200340UL)
      "PC misaligned", inFrame elr (constant (userText + 0x82UL))
      "PC below the text", inFrame elr (constant (userText - 4UL))
      "PC at the code end", inFrame elr (constant (userText + textBytes))
      "PC in the page padding", inFrame elr (constant (userText + 0xFFCUL))
      "PC in the kernel", inFrame elr (constant kernelStart)
      "PC at the text's physical address", inFrame elr (constant textStart)
      "other task's q31", inFrame q31 (fun _ task -> tagOf (1 - task))
      "cleared q31", inFrame q31 (constant 0UL)
      "other task's TTBR0", inFrame ttbr0 (fun m task -> spaceOf m (1 - task))
      "bootstrap TTBR0", inFrame ttbr0 (fun m _ -> get (m.Boot + bootTtbr0))
      "TTBR0 with the wrong ASID", inFrame ttbr0 (fun m task -> spaceOf m task ^^^ (1UL <<< 48))
      "other task's whole context", (fun m task ->
          for offset in 0UL .. 8UL .. frameBytes - 8UL do
              set (m.Frame.[task] + offset) (get (m.Frame.[1 - task] + offset))) ]

/// Damage to the schedule, whatever the exception.
let schedules: (string * (Machine -> int -> unit)) list =
    [ "wrong current task", inState current (fun _ task -> uint64 (1 - task))
      "current task out of range", inState current (constant 2UL)
      "stale success", inState result (constant 8UL)
      "no labels", inState labels (constant 0UL)
      "frame slot moved", (fun m task -> set (m.State + perTask frames task) (m.Frame.[task] - 16UL)) ]

// ---- Rejected ticks ----

// Each fault gets the machine and the task that just ran, and returns the frame and INTID to deliver.
// All are tried on the ticks after each count in `goodTicks`: both tasks, early and late.
let goodTicks = [ 0; 1; 2; 9 ]
let corrupt (change: Machine -> int -> unit) = fun (m: Machine) task ->
    change m task
    m.Frame.[task], timer
let nextFrame value = corrupt (fun m task ->
    set (m.State + perTask frames (1 - task)) (value m.Frame.[task]))

let deliveries: (string * (Machine -> int -> uint64 * uint64)) list =
    [ "another PPI",(fun m task -> m.Frame.[task], timer - 3UL)
      "spurious INTID", (fun m task -> m.Frame.[task], 1023UL)
      "other task's private tag", corrupt (fun m task -> set m.Private.[task] (tagOf (1 - task)))
      "cleared private tag", corrupt (fun m task -> set m.Private.[task] 0UL)
      "other task's private page", corrupt (fun m task ->
          set (m.Private.[1 - task] + 8UL) 1000UL
          set (m.Boot + perTask userPrivate task) m.Private.[1 - task])
      "no private page", corrupt (fun m task -> set (m.Boot + perTask userPrivate task) 0UL)
      "other task's frame", (fun m task ->
          compute m (1 - task)
          m.Frame.[1 - task], timer)
      "null frame", (fun _ _ -> 0UL, timer)
      "misaligned frame", (fun m task -> m.Frame.[task] + 8UL, timer)
      "next frame aliases this one", nextFrame id
      "next frame overlaps this one", nextFrame (fun frame -> frame - 16UL)
      "next frame null", nextFrame (fun _ -> 0UL) ]

let tickFaults =
    List.map (fun (name, change) -> name, corrupt change) (contexts @ schedules)
    @ List.map (fun (name, change) -> "next task: " + name, corrupt (fun m task -> change m (1 - task))) contexts
    @ deliveries

let rejectTick label (m: Machine) frame intid =
    let before, managed = memory m, managedMemory m
    expect (label + " frame") 0UL (tick label m frame intid)
    expect (label + " memory") (changed before [ result, 0UL ] 0 []) (memory m)
    expect (label + " managed words") managed (managedMemory m)

for name, fault in tickFaults do
    for good in goodTicks do
        let label = sprintf "%s at tick %d" name (good + 1)
        let m = boot ()
        let task = good % 2
        advance label m allStages good
        quantumOf label m task allStages
        let frame, intid = fault m task
        rejectTick label m frame intid

// Task 1 counts in twos: an odd count is rejected on each of its ticks, although it went up. Task 0's odd
// counts are accepted in the traces above.
for good in [ 1; 3; 9 ] do
    for step in [ 1UL; 3UL ] do
        let label = sprintf "odd progress, up %d at tick %d" step (good + 1)
        let m = boot ()
        advance label m allStages good
        quantumOf label m 1 allStages
        set (m.Private.[1] + 8UL) (get (m.State + perTask progress 1) + step)
        rejectTick label m m.Frame.[1] timer

// ---- Boundary contexts ----

for name, offset, value in
    [ "lowest SP", spEl0, stackLow
      "highest SP", spEl0, stackTop
      "first instruction", elr, userText
      "last instruction", elr, userText + textBytes - 4UL
      "all flags", spsr, userSpsr ||| 0xF0000000UL ] do
    let m = boot ()
    quantumOf name m 0 allStages
    set (m.Frame.[0] + offset) value
    expect name m.Frame.[1] (tick name m m.Frame.[0] timer)

for name, state in [ "null state", 0UL; "misaligned state", 0x40000204UL ] do
    expect (name + " tick") 0UL (guarded name (fun () -> ArmInterrupt.irqTick state 0x40001000UL timer))
    expect (name + " sync") 0UL (guarded name (fun () -> ArmInterrupt.userSync state 0x40001000UL svc0 0UL))

// ---- System calls ----

/// A call that is answered but proves nothing: only x0 may change.
let answered name (m: Machine) task wanted =
    let before = memory m
    expect (name + " handled") 1UL (sync name m m.Frame.[task] svc0 0UL)
    expect (name + " memory") (changed before [] task [ x0, wanted ]) (memory m)

for task in 0 .. 1 do
    for number in [ 0UL; 11UL; 255UL; 0x100000001UL; 0x100000002UL; UInt64.MaxValue ] do
        let name = sprintf "task %d, call %d" task number
        let m = atStage name task 1
        let esr, far = arrange m task 1
        set (m.Frame.[task] + x8) number
        accept name m task 1 esr far
        // At the first call's instruction any unsupported number is still only answered.
        let early = atStage name task 0
        arrange early task 0 |> ignore
        set (early.Frame.[task] + x8) number
        answered (name + " too early") early task enosys
    for stage in 0 .. allStages do
        let name = sprintf "task %d after %d traps" task stage
        let m = atStage name task stage
        for call in 0 .. 1 do
            if call <> stage then
                arrange m task call |> ignore
                answered (sprintf "%s, call %d out of order" name call) m task (if call = 0 then tagOf task else enosys)
        // The right number from the wrong instruction.
        for number, wanted in [ 1UL, tagOf task; 255UL, enosys ] do
            set (m.Frame.[task] + x8) number
            set (m.Frame.[task] + elr) (userText + loopOffset)
            answered (sprintf "%s, call %d elsewhere" name number) m task wanted

// ---- Rejected synchronous exceptions ----

let rejectSync label (m: Machine) frame esr far =
    let before = memory m, managedMemory m
    expect (label + " result") 0UL (sync label m frame esr far)
    expect (label + " memory") before (memory m, managedMemory m)

/// ESR bits that must each make an expected probe fatal.
let syndromeBits =
    [ "WnR", 0x40UL; "S1PTW", 0x80UL; "CM", 0x100UL; "EA", 0x200UL; "FnV", 0x400UL
      "SET", 0x800UL; "LST", 0x1000UL; "VNCR", 0x2000UL; "IL", 0x2000000UL
      "same EL", 0x4000000UL; "instruction abort", 0x10000000UL; "ISS2", 0x100000000UL ]
/// Valid access syndromes: str/ldr xzr, and one naming x7 as a 32-bit access.
let accessSyndromes = [ 0UL; 0x1DF8000UL; 0x1870000UL ]

for task in 0 .. 1 do
    for stage in 0 .. allStages - 1 do
        let name = sprintf "task %d stage %d" task stage
        let m = atStage name task stage
        let esr, far = arrange m task stage
        let frame = m.Frame.[task]
        let reject what = rejectSync (sprintf "%s, %s" name what) m frame

        for wrong, badFrame in [ "null frame", 0UL; "misaligned frame", frame + 8UL; "other frame", m.Frame.[1 - task] ] do
            rejectSync (sprintf "%s, %s" name wrong) m badFrame esr far
        for wrong in [ 0UL; 0x02000000UL; 0x1E000000UL; 0x5A000000UL; 0x82000007UL; 0xBE000000UL; 0xF2000000UL ] do
            reject (sprintf "unrelated ESR %x" wrong) wrong far

        if stage < 2 then
            for what, wrong in
                [ "svc #1", svc0 + 1UL; "svc #0xffff", svc0 + 0xFFFFUL; "16-bit svc", 0x54000000UL
                  "AArch32 svc", 0x46000000UL; "svc with ISS2", svc0 ||| 0x100000000UL ] do
                reject what wrong far
        else
            for what, bit in syndromeBits do reject what (esr ^^^ bit) far
            let allowed = if stage = 2 then [ 15UL ] elif stage = 3 then [ 7UL ] else [ 14UL; 15UL ]
            for dfsc in 0UL .. 63UL do
                if not (List.contains dfsc allowed) then
                    reject (sprintf "DFSC %d" dfsc) ((esr &&& ~~~63UL) ||| dfsc) far
            for wrong in [ 0UL; far + 8UL; far - 8UL; far ^^^ (1UL <<< 56); m.Private.[task] ] do
                reject (sprintf "FAR %x" wrong) esr wrong
            for wrong in [ trapAddress stage - 4UL; trapAddress stage + 4UL; userText + loopOffset ] do
                set (frame + elr) wrong
                reject (sprintf "PC %x" wrong) esr far
        // Every other probe, complete with its own PC, ESR and FAR: repeated, skipped ahead or early.
        for other in 2 .. allStages - 1 do
            if other <> stage then
                let otherEsr, otherFar = arrange m task other
                reject (sprintf "probe %d" other) otherEsr otherFar

        // None of that disturbed the machine: the expected trap is still accepted.
        arrange m task stage |> ignore
        accept (name + " after rejections") m task stage esr far
        if stage >= 2 then
            set (frame + elr) (trapAddress stage)
            reject "duplicate" esr far

        for what, change in contexts @ schedules do
            let label = sprintf "%s, %s" name what
            let broken = atStage label task stage
            let esr, far = arrange broken task stage
            change broken task
            rejectSync label broken broken.Frame.[task] esr far

        if stage >= 2 then
            for syndrome in accessSyndromes do
                for dfsc in (if stage < 4 then [ esr &&& 63UL ] else [ 14UL; 15UL ]) do
                    let label = sprintf "%s, access syndrome %x, DFSC %d" name syndrome dfsc
                    let variant = atStage label task stage
                    let _, far = arrange variant task stage
                    accept label variant task stage ((esr &&& ~~~63UL) ||| dfsc ||| syndrome) far

    // No probe is due once all are done.
    let name = sprintf "task %d, all traps done" task
    let m = atStage name task allStages
    for probe in 2 .. allStages - 1 do
        let esr, far = arrange m task probe
        rejectSync (sprintf "%s, probe %d" name probe) m m.Frame.[task] esr far

// ---- Endpoint calls ----
// Task 0 is the client, which sends on lanes A and B; task 1 is the service, which receives and prints.

let client, service = 0, 1
/// What a call leaves in the argument registers it does not use; in x2 it is also a forged sender.
let junk = 0xBADUL
let send ticket word = 2UL, ticket, word
let receive ticket = 3UL, ticket, junk
let close ticket = 4UL, ticket, junk
let exit' status = 5UL, status, junk
let print ticket (character: uint64) = 6UL, ticket, character
let query = sysQuery, junk, junk

let ticket (m: Machine) task slot = get (m.Private.[task] + slot)
let count (m: Machine) counter = get (m.State + counter)

/// Managed F# has called the shim: the runtime stack, the pinned heap base and a return address in that F#,
/// the stack and address depending on the call site. Without managed code the original code needs nothing.
let enterShim (m: Machine) task (site: uint64) =
    if managedMode m then
        for offset, value in
            [ spEl0, runtimeTop - 16UL * (site + 1UL); x22, heapStart; x30, managedPc + 4UL * (site + 1UL) ] do
            set (m.Frame.[task] + offset) value

let prepare (m: Machine) task (number, first, second) =
    enterShim m task number
    for offset, value in [ elr, userText + callReturn; x0, first; x1, second; x2, junk; x8, number ] do
        set (m.Frame.[task] + offset) value

/// Make a call and check every word outside the endpoint page: `counters` go up by one, `fields` and
/// `registers` (task, offset, value) get new values. The UART gets a character only if `digits` goes up.
let issue name (m: Machine) task call wanted counters fields registers =
    prepare m task call
    let before, managed = memory m, withCall m task false
    expect (name + " result") wanted (sync name m m.Frame.[task] svc0 0UL)
    expect (name + " managed words") managed (managedMemory m)
    let after = memory m
    let expected = changed before (List.map (increment before) counters @ fields) task []
    for owner, offset, value in registers do
        expected.[1 + owner] <- patched expected.[1 + owner] [ offset, value ]
    expected.[5] <- after.[5]
    if List.contains digits counters then
        let _, _, character = call
        expected.[6] <- Array.append before.[6] [| character |]
    expect (name + " memory") expected after

/// A call that is answered at once and does not involve the peer.
let returns name m task call status counters = issue name m task call 1UL counters [] [ task, x0, status ]
let denied name m task call counter = returns name m task call ebadf [ denials; counter ]
let received task word = [ task, x0, 0UL; task, x1, word; task, x2, tagOf client ]
let gets name m lane word =
    issue name m service (receive (ticket m service lane)) 1UL [ receives ] [] (received service word)
/// The same on a lane the living client has closed, which leaves `mask` in closedReceives.
let getsClosed name m lane word mask =
    issue name m service (receive (ticket m service lane)) 1UL [ receives ] [ closedReceives, mask ] (received service word)
/// The caller parks with its frame as it was, and the peer runs.
let blocks name (m: Machine) task call state counter =
    issue name m task call m.Frame.[1 - task] [ counter; syncSwitches ]
        [ perTask runStates task, state; current, uint64 (1 - task) ] []
let wakesPeer name m task call counters registers =
    issue name m task call 1UL (wakes :: counters) [ perTask runStates (1 - task), runnable ] ((task, x0, 0UL) :: registers)

/// Fill a lane, then park the client on a fourth word.
let fill name m lane =
    for word in 1UL .. 3UL do
        returns (sprintf "%s, word %d" name word) m client (send (ticket m client lane) word) 0UL [ sends ]
let parkClient name m lane word =
    fill name m lane
    blocks (name + ", full lane") m client (send (ticket m client lane) word) sending sendBlocks
let parkService name m lane =
    blocks (name + ", empty lane") m service (receive (ticket m service lane)) receiving receiveBlocks

/// Both tasks have passed every probe and been preempted twice in the loop; the client runs next.
let ready name =
    let m = boot ()
    advance name m allStages 4
    m
/// The same, with `task` running.
let readyFor name task =
    let m = ready name
    if task = service then ticked (name + ", to the service") m false
    m

let exits name (m: Machine) task status =
    let peer = 1 - task
    let last = count m (perTask runStates peer) = exited
    let switched = count m syncSwitches
    prepare m task (exit' status)
    let managed = withCall m task true
    expect (name + " exit") (if last then 2UL else m.Frame.[peer]) (sync name m m.Frame.[task] svc0 0UL)
    expect (name + " exit managed words") managed (managedMemory m)
    expect (name + " exit state") exited (count m (perTask runStates task))
    expect (name + " exit status") status (count m (perTask exitStatuses task))
    expect (name + " exit switches") (if last then switched else switched + 1UL) (count m syncSwitches)
    if not last then
        expect (name + " peer runnable") runnable (count m (perTask runStates peer))
        expect (name + " peer current") peer (running m)
        expect (name + " no result yet") 0UL (count m result)

/// Both tasks have exited: the result is final and nothing can be scheduled again.
let finished name (m: Machine) succeeds =
    expect (name + " result") (if succeeds then count m ticks else 0UL) (count m result)
    for task in 0 .. 1 do rejectSync (sprintf "%s, call by exited task %d" name task) m m.Frame.[task] svc0 0UL
    for task in 0 .. 1 do rejectTick (sprintf "%s, tick for exited task %d" name task) m m.Frame.[task] timer
let finish name m (statuses: uint64[]) succeeds =
    for _ in 0 .. 1 do
        let task = running m
        exits (sprintf "%s, task %d" name task) m task statuses.[task]
    finished name m succeeds

let () =
    let m = boot ()
    for task in 0 .. 1 do
        expect "foreign ticket" (ticket m (1 - task) laneA) (ticket m task foreignA)
    expect "output ticket known to both" (ticket m service outputTicket) (ticket m client outputTicket)

// Only the client gets the boot challenge, zero-extended; stale words in reused private pages do not survive.
let () =
    let bootChallenge, privateSeed = 0x1C0UL, 0xE0UL
    for challenge in [ 0UL; 0x89ABCDEFUL ] do
        let m = bootWith (fun m ->
            set (m.Boot + bootChallenge) challenge
            for page in m.Private do set (page + privateSeed) 0xA5A5A5A5A5A5A5A5UL)
        expect (sprintf "challenge %x, client and service seeds" challenge) [ challenge; 0UL ]
            [ for task in [ client; service ] -> get (m.Private.[task] + privateSeed) ]

// Blocking on a full lane, then on an empty one, with every completion made by the peer's call.
let () =
    let name = "blocking"
    let m = ready name
    parkClient name m laneA 0x7FFFFFFFUL
    compute m service
    ticked (name + ", service tick, client parked") m true
    returns (name + ", both would block, service last") m service (receive (ticket m service laneB)) edeadlk []
    wakesPeer (name + ", room for the client") m service (receive (ticket m service laneA)) [ receives; sends ]
        ((client, x0, 0UL) :: received service 1UL)
    for word in [ 2UL; 3UL; 0x7FFFFFFFUL ] do gets (sprintf "%s, word %x" name word) m laneA word
    parkService name m laneA
    compute m client
    ticked (name + ", client tick, service parked") m true
    fill (name + ", wrong lane") m laneB
    returns (name + ", both would block, client last") m client (send (ticket m client laneB) 4UL) edeadlk []
    wakesPeer (name + ", word for the service") m client (send (ticket m client laneA) 0UL) [ sends; receives ]
        (received service 0UL)
    returns (name + ", next word") m client (send (ticket m client laneA) 5UL) 0UL [ sends ]
    ticked (name + ", back to the service") m false
    gets (name + ", next word") m laneA 5UL
    for word in 1UL .. 3UL do gets (sprintf "%s, lane B word %d" name word) m laneB word
    expect (name + ", all words received") (count m sends) (count m receives)
    finish name m [| 0UL; 0UL |] true

// A closed lane still delivers what was sent, then EOF once; the other lane is unaffected.
let () =
    let name = "close with a word pending"
    let m = ready name
    let a, b = ticket m client laneA, ticket m client laneB
    returns (name + ", last A word") m client (send a 0x11UL) 0UL [ sends ]
    returns (name + ", close A") m client (close a) 0UL [ closes ]
    returns (name + ", first B word") m client (send b 0x22UL) 0UL [ sends ]
    denied (name + ", stale send") m client (send a 0x12UL) deniedSend
    denied (name + ", stale close") m client (close a) deniedClose
    ticked (name + ", to the service") m false
    gets (name + ", B first") m laneB 0x22UL
    getsClosed (name + ", then A") m laneA 0x11UL 1UL
    returns (name + ", end of A") m service (receive (ticket m service laneA)) eof [ eofs ]
    denied (name + ", past the end of A") m service (receive (ticket m service laneA)) deniedReceive
    parkService name m laneB
    wakesPeer (name + ", second B word") m client (send b 0x33UL) [ sends; receives ] (received service 0x33UL)
    returns (name + ", word before exit") m client (send b 0x44UL) 0UL [ sends ]
    exits (name + ", client") m client 0UL
    compute m service
    ticked (name + ", tick after the client's exit") m true
    gets (name + ", word from the exited client") m laneB 0x44UL
    returns (name + ", end of B") m service (receive (ticket m service laneB)) eof [ eofs ]
    // The client's exit closed B, so B's last word does not count as received after an explicit close.
    expect (name + ", closed receives") 1UL (count m closedReceives)
    exits (name + ", service") m service 0UL
    finished name m true

// Each lane has its own bit in closedReceives.
let () =
    let name = "both lanes closed with a word pending"
    let m = ready name
    for lane in [ laneA; laneB ] do
        returns (name + ", send") m client (send (ticket m client lane) lane) 0UL [ sends ]
        returns (name + ", close") m client (close (ticket m client lane)) 0UL [ closes ]
    ticked (name + ", to the service") m false
    getsClosed (name + ", B") m laneB laneB 2UL
    getsClosed (name + ", A") m laneA laneA 3UL
    finish name m [| 0UL; 0UL |] true

// A parked reader gets EOF when its own lane closes, by either route.
let () =
    let name = "reader parked, lane closed"
    let m = readyFor name service
    parkService name m laneA
    returns (name + ", other lane") m client (close (ticket m client laneB)) 0UL [ closes ]
    wakesPeer (name + ", its lane") m client (close (ticket m client laneA)) [ closes; eofs ] [ service, x0, eof ]
    finish name m [| 0UL; 0UL |] true
let () =
    let name = "reader parked, client exits"
    let m = readyFor name service
    parkService name m laneB
    let before = memory m
    exits name m client 0UL
    expect (name + ", reader's frame") (patched before.[2] [ x0, eof ]) (snapshot m.Frame.[service] frameWords)
    for counter in [ wakes; eofs ] do expect (name + ", counters") (increment before counter) (counter, count m counter)
    expect (name + ", explicit closes") 0UL (count m closes)
    exits name m service 0UL
    finished name m true

// A parked writer whose service exits is refused: a denied send, not an end of stream.
let () =
    let name = "writer parked, service exits"
    let m = ready name
    parkClient name m laneA 4UL
    denied (name + ", service cannot close the lane") m service (close (ticket m service laneA)) deniedClose
    let before = memory m
    exits name m service 0UL
    expect (name + ", writer's frame") (patched before.[1] [ x0, ebadf ]) (snapshot m.Frame.[client] frameWords)
    for counter in [ wakes; denials; deniedSend ] do
        expect (name + ", counters") (increment before counter) (counter, count m counter)
    expect (name + ", no end of stream") 0UL (count m eofs)
    expect (name + ", word not sent") 3UL (count m sends)
    // With nobody left to receive, no number of sends may park the client.
    for word in 1UL .. 4UL do
        denied (name + ", send to nobody") m client (send (ticket m client laneB) word) deniedSend
    exits name m client 0UL
    finished name m true

// Knowing a ticket's number is not holding it, and holding it for one operation does not allow another.
for task in 0 .. 1 do
    let name = sprintf "task %d's rights" task
    let m = readyFor name task
    let bad = [ 0UL; UInt64.MaxValue; ticket m task foreignA; ticket m (1 - task) laneB ]
    let own = [ ticket m task laneA; ticket m task laneB ]
    let printer = ticket m task outputTicket
    for wrong in printer :: bad @ (if task = service then own else []) do
        denied (sprintf "%s, send %x" name wrong) m task (send wrong 1UL) deniedSend
    for wrong in printer :: bad @ (if task = client then own else []) do
        denied (sprintf "%s, receive %x" name wrong) m task (receive wrong) deniedReceive
    for wrong in bad @ own @ (if task = client then [ printer ] else []) do
        denied (sprintf "%s, output %x" name wrong) m task (print wrong 0x37UL) deniedOutput
    // Only the client's send tickets can be closed.
    for wrong in printer :: bad @ (if task = service then own else []) do
        denied (sprintf "%s, close %x" name wrong) m task (close wrong) deniedClose
    returns (name + ", query") m task query (count m (perTask preemptions task)) []
    expect (name + ", nothing printed") 0 m.Written.Count
    finish name m [| 0UL; 0UL |] true

let () =
    let name = "values"
    let m = ready name
    for word in [ 0x80000000UL; 0x100000000UL; UInt64.MaxValue ] do
        returns (sprintf "%s, word %x" name word) m client (send (ticket m client laneA) word) einval []
    ticked (name + ", to the service") m false
    let printer = ticket m service outputTicket
    // The output right cannot be closed: it still prints after the attempt, until the service exits.
    denied (name + ", close output") m service (close printer) deniedClose
    for character, digit in [ '0', 0UL; '9', 9UL; 'a', 10UL; 'f', 15UL ] do
        issue (sprintf "%s, print %c" name character) m service (print printer (uint64 character)) 1UL [ digits ]
            [ accumulated, (count m accumulated <<< 4) ||| digit ] [ service, x0, 0UL ]
    for character in [ 0UL; 0x0AUL; 0x2FUL; 0x3AUL; 0x41UL; 0x46UL; 0x60UL; 0x67UL; 0x130UL; 0x100000030UL ] do
        returns (sprintf "%s, print %x" name character) m service (print printer character) einval []
    expect (name + ", accumulated") 0x9AFUL (count m accumulated)
    expect (name + ", printed") "09af" (String [| for character in m.Written -> char character |])
    let output () = guarded name (fun () -> ArmEndpoint.ticket (get (m.Boot + bootEndpoint)) 2UL 2UL)
    expect (name + ", output right before exit") printer (output ())
    exits (name + ", service") m service 0UL
    expect (name + ", output right after exit") 0UL (output ())
    exits (name + ", client") m client 0UL
    finished name m true

// Every call from a damaged context or schedule is fatal and changes nothing.
for number in 2UL .. 7UL do
    for what, change in contexts @ schedules do
        let label = sprintf "call %d, %s" number what
        let m = ready label
        prepare m client (number, ticket m client laneA, 1UL)
        change m client
        rejectSync label m m.Frame.[client] svc0 0UL

// ---- Page grants ----
// The client publishes one page, the service acquires it read-only and releases it. The kernel only asks for
// a mapping; `commit` plays the machine code that installs it.

// Offsets from the boot page.
let desiredOwner, committedOwner, grantPolicy = 0x518UL, 0x520UL, 0x580UL
let publishes, acquires, releases = 0x600UL, 0x608UL, 0x610UL
let deniedPublish, deniedAcquire, deniedRelease = 0x618UL, 0x620UL, 0x628UL
let grantBlocks, grantWakes, faultMask, faultEvidence = 0x630UL, 0x638UL, 0x640UL, 0x648UL
let digestCount, digest, retired = 0x688UL, 0x690UL, 0x698UL
let grantFields = Array.append [| desiredOwner; committedOwner |] [| 0x600UL .. 8UL .. 0x698UL |]
// Offsets in a private page: the task's own token, then the other task's.
let ownToken, peerToken = 120UL, 128UL
let nobody, clientOwns, serviceOwns, queued = 0UL, 1UL, 2UL, 3UL
let acquiring, x3 = 4UL, 24UL
let grantPage = 0x4000019000UL

let inBoot (m: Machine) offset = get (m.Boot + offset)
let token (m: Machine) task = get (m.Private.[task] + ownToken)
let publishCall ticket length = 8UL, ticket, length
let acquireCall ticket = 9UL, ticket, junk
let releaseCall ticket = 10UL, ticket, junk

/// The grant's mapping and evidence words, then both tasks' tokens.
let grantMemory (m: Machine) =
    [| Array.map (inBoot m) grantFields
       snapshot (m.Private.[0] + ownToken) 2
       snapshot (m.Private.[1] + ownToken) 2 |]
let grantChanged (before: uint64[][]) (counters: uint64 list) (sets: (uint64 * uint64) list) =
    let words = Array.copy before.[0]
    let index (field: uint64) = Array.findIndex ((=) field) grantFields
    for counter in counters do words.[index counter] <- words.[index counter] + 1UL
    for field, value in sets do words.[index field] <- value
    [| words; before.[1]; before.[2] |]

/// `issue` for calls that involve the grant. `registers` is read after the call, for tickets it mints. A
/// grant call may not touch the endpoint page; the UART gets a character only if `digestCount` goes up.
let grantIssue name (m: Machine) task (call: uint64 * uint64 * uint64) wanted counters fields
               (registers: unit -> (int * uint64 * uint64) list) grantCounters grantSets =
    let number, _, second = call
    prepare m task call
    let before, grants, managed = memory m, grantMemory m, withCall m task false
    expect (name + " result") wanted (sync name m m.Frame.[task] svc0 0UL)
    expect (name + " managed words") managed (managedMemory m)
    let after = memory m
    let expected = changed before (List.map (increment before) counters @ fields) task []
    for owner, offset, value in registers () do
        expected.[1 + owner] <- patched expected.[1 + owner] [ offset, value ]
    if number < 8UL then expected.[5] <- after.[5]
    if List.contains digestCount grantCounters then expected.[6] <- Array.append before.[6] [| second |]
    expect (name + " memory") expected after
    expect (name + " grant words") (grantChanged grants grantCounters grantSets) (grantMemory m)

let answers name m task call status grantCounters grantSets =
    grantIssue name m task call 1UL [] [] (fun () -> [ task, x0, status ]) grantCounters grantSets
let refused name m task call counter = answers name m task call ebadf [ counter ] []

/// What a completed acquire leaves in the service's frame. The ticket is the kernel's choice; the sender
/// must replace the forged one that `prepare` left in x2.
let acquired (m: Machine) length () =
    [ service, x0, 0UL; service, x1, get (m.Frame.[service] + x1); service, x2, tagOf client; service, x3, length ]
let newTicket name (m: Machine) =
    let minted = get (m.Frame.[service] + x1)
    expect (name + " mints a new ticket") false (List.contains minted [ 0UL; junk; token m client; token m service ])
    minted

let publish name m length =
    answers (name + ", publish") m client (publishCall (token m client) length) 0UL [ publishes ] [ desiredOwner, queued ]
let acquire name m length =
    grantIssue (name + ", acquire") m service (acquireCall (token m service)) 1UL [] [] (acquired m length)
        [ acquires ] [ desiredOwner, serviceOwns ]
    newTicket name m
let release name m minted =
    answers (name + ", release") m service (releaseCall minted) 0UL [ releases ] [ desiredOwner, nobody; retired, 1UL ]
let parkAcquire name (m: Machine) =
    grantIssue (name + ", nothing published") m service (acquireCall (token m service)) m.Frame.[client] [ syncSwitches ]
        [ perTask runStates service, acquiring; current, uint64 client ] (fun () -> []) [ grantBlocks ] []
let printGranted name m (character: char) digit =
    grantIssue (sprintf "%s, print %c" name character) m service (print (ticket m service outputTicket) (uint64 character))
        1UL [] [] (fun () -> [ service, x0, 0UL ]) [ digestCount ] [ digest, (inBoot m digest <<< 4) ||| digit ]

/// The machine's step after the kernel's: install the mapping it asked for.
let commit name (m: Machine) owner =
    expect (name + ", wanted mapping") owner (inBoot m desiredOwner)
    set (m.Boot + committedOwner) owner
let grantReady name task =
    let m = readyFor name task
    commit name m clientOwns
    m

let rejectGrant label (m: Machine) task esr far =
    let words () = grantMemory m, snapshot (m.Boot + grantPolicy) 16
    let before = words ()
    rejectSync label m m.Frame.[task] esr far
    expect (label + " grant words") before (words ())

/// By fault bit: who faults, the syndrome, and committed mappings under which the probe is not due.
let grantProbes =
    [| service, 0x92000007UL, [ nobody; serviceOwns; queued ]     // load before the publish
       client, 0x92000047UL, [ clientOwns ]                       // store after the publish
       service, 0x9200004FUL, [ nobody; clientOwns; queued ]      // store to the read-only mapping
       service, 0x92000007UL, [ clientOwns; serviceOwns; queued ] // load after the release
    |]
let grantProbeAt m bit = userText + (if managedMode m then managedGrantOffsets else grantOffsets).[bit]
/// Put `task` at a grant probe. All but the first are in the shim.
let atGrantProbe (m: Machine) task bit =
    if bit > 0 then enterShim m task (uint64 bit)
    set (m.Frame.[task] + elr) (grantProbeAt m bit)

/// `task` runs a probe that must be fatal, though its PC, ESR and FAR are right.
let rejectProbe label (m: Machine) task bit =
    let _, esr, _ = grantProbes.[bit]
    atGrantProbe m task bit
    rejectGrant (sprintf "%s, grant probe %d" label bit) m task esr grantPage

/// Run a probe that is due, and check every word it may and may not change.
let acceptProbe label (m: Machine) bit =
    let task, esr, _ = grantProbes.[bit]
    atGrantProbe m task bit
    let before, grants, managed = memory m, grantMemory m, managedMemory m
    expect (label + " handled") 1UL (sync label m m.Frame.[task] esr grantPage)
    expect (label + " memory") (changed before [] task [ elr, grantProbeAt m bit + 4UL ]) (memory m)
    expect (label + " managed words") managed (managedMemory m)
    let slot = faultEvidence + 16UL * uint64 bit
    let recorded = [ faultMask, grants.[0].[Array.findIndex ((=) faultMask) grantFields] ||| (1UL <<< bit); slot, esr; slot + 8UL, grantPage ]
    expect (label + " grant words") (grantChanged grants [] recorded) (grantMemory m)

/// A due probe: near misses are fatal, then the real one is accepted, once.
let grantFault name (m: Machine) bit =
    let task, esr, wrongMappings = grantProbes.[bit]
    let label = sprintf "%s, grant probe %d" name bit
    let frame = m.Frame.[task]
    let pc = grantProbeAt m bit
    atGrantProbe m task bit
    for far in [ 0UL; grantPage + 8UL; grantPage - 8UL; grantPage ^^^ (1UL <<< 56); userGuard ] do
        rejectGrant (sprintf "%s, FAR %x" label far) m task esr far
    for what, flipped in syndromeBits do
        rejectGrant (sprintf "%s, %s" label what) m task (esr ^^^ flipped) grantPage
    for dfsc in 0UL .. 63UL do
        if dfsc <> (esr &&& 63UL) then
            rejectGrant (sprintf "%s, DFSC %d" label dfsc) m task ((esr &&& ~~~63UL) ||| dfsc) grantPage
    let otherProbes = [ for other in 0 .. 3 do if other <> bit then yield grantProbeAt m other ]
    for wrong in pc - 4UL :: pc + 4UL :: userText + callReturn :: otherProbes do
        set (frame + elr) wrong
        rejectGrant (sprintf "%s, PC %x" label wrong) m task esr grantPage
    let mapping = inBoot m committedOwner
    for wrong in wrongMappings do
        set (m.Boot + committedOwner) wrong
        rejectProbe (sprintf "%s, mapping %d" label wrong) m task bit
    set (m.Boot + committedOwner) mapping

    acceptProbe label m bit
    rejectProbe (label + ", duplicate") m task bit

/// The service has made its first probe; the client has just published, and nothing is committed yet.
let published name length =
    let m = grantReady name service
    grantFault name m 0
    ticked (name + ", to the client") m false
    publish name m length
    m

let () =
    let name = "grant tokens"
    let m = grantReady name client
    for task in 0 .. 1 do
        expect (sprintf "%s, task %d knows the other's" name task) (token m (1 - task)) (get (m.Private.[task] + peerToken))
        expect (sprintf "%s, task %d has one" name task) false (token m task = 0UL)
    expect (name + " differ") false (token m client = token m service)

// The whole transfer. The client is preempted between its publish and its probe, so the service already
// has the page when the client's store faults.
let () =
    let name = "transfer"
    let m = published name 5UL
    rejectProbe (name + ", unmap not committed") m client 1
    commit name m queued
    refused (name + ", stale publish") m client (publishCall (token m client) 5UL) deniedPublish
    compute m client
    ticked (name + ", client preempted before its probe") m true

    let minted = acquire name m 5UL
    rejectProbe (name + ", read-only mapping not committed") m service 2
    commit name m serviceOwns
    grantFault name m 2
    refused (name + ", release with the acquire token") m service (releaseCall (token m service)) deniedRelease
    for character, digit in [ 'c', 12UL; '0', 0UL; 'd', 13UL ] do printGranted name m character digit
    answers (name + ", print newline") m service (print (ticket m service outputTicket) 0x0AUL) einval [] []
    compute m service
    ticked (name + ", service preempted") m true

    grantFault name m 1
    refused (name + ", client releases") m client (releaseCall minted) deniedRelease
    compute m client
    ticked (name + ", back to the service") m true

    for character, digit in [ 'e', 14UL; '5', 5UL ] do printGranted name m character digit
    release name m minted
    rejectProbe (name + ", revocation not committed") m service 3
    commit name m nobody
    grantFault name m 3
    refused (name + ", stale release") m service (releaseCall minted) deniedRelease
    refused (name + ", stale acquire") m service (acquireCall (token m service)) deniedAcquire
    ticked (name + ", to the client again") m false
    refused (name + ", publish after retirement") m client (publishCall (token m client) 5UL) deniedPublish

    expect (name + ", evidence")
        [| 15UL; 0x92000007UL; grantPage; 0x92000047UL; grantPage; 0x9200004FUL; grantPage; 0x92000007UL; grantPage
           5UL; 0xC0DE5UL; 1UL |]
        (snapshot (m.Boot + faultMask) 12)
    expect (name + ", printed") "c0de5" (String [| for character in m.Written -> char character |])
    // Without the page, output counts as ordinary output again.
    ticked (name + ", to the service again") m false
    let grants = grantMemory m
    issue (name + ", ordinary output") m service (print (ticket m service outputTicket) (uint64 '7')) 1UL [ digits ]
        [ accumulated, 7UL ] [ service, x0, 0UL ]
    expect (name + ", ordinary output, grant words") grants (grantMemory m)
    finish name m [| 0UL; 0UL |] true

// The client's exit leaves a published page for the service.
let () =
    let name = "publisher exits first"
    let m = published name 1UL
    commit name m queued
    grantFault name m 1
    let grants = grantMemory m
    exits name m client 0UL
    expect (name + ", offer kept") grants (grantMemory m)
    let minted = acquire name m 1UL
    commit name m serviceOwns
    grantFault name m 2
    printGranted name m 'a' 10UL
    release name m minted
    commit name m nobody
    grantFault name m 3
    exits name m service 0UL
    finished name m true

// Only a publish completes a parked acquire, and it does so once.
let () =
    let name = "acquire first"
    let m = grantReady name service
    parkAcquire name m
    let parked = grantMemory m
    returns (name + ", unrelated send") m client (send (ticket m client laneA) 1UL) 0UL [ sends ]
    returns (name + ", unrelated close") m client (close (ticket m client laneB)) 0UL [ closes ]
    ticked (name + ", tick while parked") m false
    expect (name + ", still parked") parked (grantMemory m)
    answers (name + ", empty publish") m client (publishCall (token m client) 0UL) einval [] []
    refused (name + ", foreign publish") m client (publishCall (token m service) 1UL) deniedPublish

    grantIssue (name + ", publish") m client (publishCall (token m client) 4096UL) 1UL []
        [ perTask runStates service, runnable ] (fun () -> (client, x0, 0UL) :: acquired m 4096UL ())
        [ publishes; acquires; grantWakes ] [ desiredOwner, serviceOwns ]
    let minted = newTicket name m
    commit name m serviceOwns
    refused (name + ", second publish") m client (publishCall (token m client) 1UL) deniedPublish
    ticked (name + ", to the service") m false
    release name m minted

let () =
    let name = "acquire, then the client exits"
    let m = grantReady name service
    parkAcquire name m
    let before = memory m
    let counters () = List.map (inBoot m) [ publishes; acquires; grantBlocks; grantWakes ]
    exits name m client 0UL
    expect (name + ", service's frame") (patched before.[2] [ x0, eof ]) (snapshot m.Frame.[service] frameWords)
    expect (name + ", grant counters") [ 0UL; 0UL; 1UL; 1UL ] (counters ())
    expect (name + ", scalar counters") [ 0UL; 0UL ] [ count m wakes; count m eofs ]

// Both tokens are known to both tasks; each is good only for its owner's own operation.
let () =
    let name = "grant rights"
    let m = grantReady name client
    let bad = [ 0UL; UInt64.MaxValue ]
    let both = [ token m client; token m service ]
    for length in [ 0UL; 4097UL; 0x100000001UL; UInt64.MaxValue ] do
        answers (sprintf "%s, length %x" name length) m client (publishCall (token m client) length) einval [] []
    for wrong in token m service :: bad do
        refused (sprintf "%s, client publishes %x" name wrong) m client (publishCall wrong 1UL) deniedPublish
    for wrong in both @ bad do
        refused (sprintf "%s, client acquires %x" name wrong) m client (acquireCall wrong) deniedAcquire
        refused (sprintf "%s, client releases %x" name wrong) m client (releaseCall wrong) deniedRelease
    rejectProbe (name + ", client in the service's place") m client 0
    ticked (name + ", to the service") m false
    for wrong in both @ bad do
        refused (sprintf "%s, service publishes %x" name wrong) m service (publishCall wrong 1UL) deniedPublish
        refused (sprintf "%s, service releases %x" name wrong) m service (releaseCall wrong) deniedRelease
    for wrong in token m client :: bad do
        refused (sprintf "%s, service acquires %x" name wrong) m service (acquireCall wrong) deniedAcquire

// Grant probes wait for the task's own seven traps, for their own task and for the service's earlier ones.
let () =
    let name = "early grant probe"
    let m = atStage name service (allStages - 1)
    commit name m clientOwns
    rejectProbe name m service 0
let () =
    let name = "grant probe order"
    let m = grantReady name client
    publish name m 1UL
    commit name m queued
    ticked (name + ", to the service") m false
    rejectProbe (name + ", service in the client's place") m service 1
    acquire name m 1UL |> ignore
    commit name m serviceOwns
    rejectProbe (name + ", first probe skipped") m service 2

// A damaged context is fatal and changes nothing: the caller's own, and the peer's when the call would run
// it or write its frame.
let () =
    let publishing name =
        let m = grantReady name client
        m, client, publishCall (token m client) 1UL
    let blocking name =
        let m = grantReady name service
        m, service, acquireCall (token m service)
    let waking name =
        let m = grantReady name service
        parkAcquire name m
        m, client, publishCall (token m client) 1UL
    let releasing name =
        let m = grantReady name client
        publish name m 1UL
        commit name m queued
        ticked (name + ", to the service") m false
        let minted = acquire name m 1UL
        commit name m serviceOwns
        m, service, releaseCall minted
    let reject label setup (damage: Machine -> int -> unit) =
        let (m: Machine), task, call = setup label
        prepare m task call
        damage m task
        rejectGrant label m task svc0 0UL
    for call, setup in [ "publish", publishing; "blocking acquire", blocking; "waking publish", waking; "release", releasing ] do
        for what, change in contexts @ schedules do
            reject (sprintf "%s, %s" call what) setup change
    for call, setup in [ "blocking acquire", blocking; "waking publish", waking ] do
        for what, change in contexts do
            reject (sprintf "%s, peer: %s" call what) setup (fun m task -> change m (1 - task))

// ---- Completion ----

let failed = uint64 -1L
for statuses in [ [| failed; 0UL |]; [| 0UL; failed |]; [| 1UL; 0UL |]; [| failed; failed |] ] do
    let name = sprintf "statuses %A" statuses
    finish name (ready name) statuses false

// Clean exits are not enough without both tasks' complete evidence.
for task in 0 .. 1 do
    for what, offset, value in
        [ "a missing probe", stages, 6UL
          "no call", calls, 0UL
          "two calls", calls, 2UL
          "no unsupported call", enosysCalls, 0UL
          "one preemption", preemptions, 1UL ] do
        let name = sprintf "exit, task %d with %s" task what
        let m = ready name
        set (m.State + perTask offset task) value
        finish name m [| 0UL; 0UL |] false
for name, traps, count in
    [ "exit with one trap per quantum", 1, 8
      "exit before any probe", 0, 4
      "exit after one service preemption", allStages, 3
      "exit after one preemption each", allStages, 2 ] do
    let m = boot ()
    advance name m traps count
    finish name m [| 0UL; 0UL |] false

// ---- Managed code ----
// After its startup traps each task runs compiled F# with a runtime, in its own window: before a collection
// (phase 1), after it (phase 2), and, once the kernel has seen both tasks in phase 2, a workload (phase 3)
// whose system calls go through the shim. There is no collector here: the script writes the runtime's
// collection count and the program's reports itself.

// Offsets from the boot page.
let ramBytes, clientArg, scalarSeed = 24UL, 0x1B0UL, 0x1C0UL
let challenge, ram, stale = 0x89ABCDEFUL, 0x30000000UL, 0xA5A5A5A5A5A5A5A5UL

/// The window's physical address is the kernel's; the runtime's collection count is at a fixed place in it.
let setCollections (m: Machine) task (value: uint64) =
    let physical = get (m.Boot + perTask managedWindows task)
    set (uint64 (HostMem.physToKva (int64 physical)) + 0x9D0UL - 24UL) value

/// Stale words in and right after everything that initIpc must clear.
let dirtyManaged (m: Machine) =
    for task in 0 .. 1 do
        for word in 0 .. recordWords do set (m.Boot + recordOf task + 8UL * uint64 word) stale
        for word in 0 .. launchWords do set (launchOf m task + 8UL * uint64 word) stale
        set (launchOf m task - 8UL) stale
    for offset in callsOf 0 .. 8UL .. managedEnd do set (m.Boot + offset) stale

let prepareManaged (m: Machine) =
    dirtyManaged m
    set (m.Boot + ramBytes) ram
    set (m.Boot + clientArg) (0xDEADBEEF00000000UL ||| challenge)
    set (m.Boot + scalarSeed) 0x1234UL
    // Only the context page of each window is ever read.
    for task in 0 .. 1 do set (m.Boot + perTask managedWindows task) (uint64 (HostMem.allocPhys 4096L))
    for task in 0 .. 1 do imageBounds m task textSize codeSize
    Array.concat [ [| shimStart; shimEnd |]; managedGrantOffsets; [| ipcOffset |] ]
    |> Array.iteri (fun i offset -> set (m.Table + 80UL + 8UL * uint64 i) (textStart + offset))

let bootManagedWith (change: Machine -> unit) =
    bootWith (fun m ->
        prepareManaged m
        change m)

let () =
    let name = "managed launch"
    let m = bootManagedWith ignore
    for task, seed in [ client, challenge; service, ram ] do
        let label = sprintf "%s, task %d" name task
        let wanted = Array.zeroCreate<uint64> launchWords
        wanted.[0] <- tagOf task
        wanted.[1] <- seed
        wanted.[int launchEpoch / 8] <- 1UL
        wanted.[18] <- window
        wanted.[19] <- 0x200000UL
        expect (label + " area") wanted (snapshot (launchOf m task) launchWords)
        expect (label + " record") (Array.zeroCreate<uint64> recordWords) (snapshot (m.Boot + recordOf task) recordWords)
        expect (label + " call record") (Array.zeroCreate<uint64> callWords) (snapshot (m.Boot + callsOf task) callWords)
        expect (label + " neighbours") [ stale; stale; stale ]
            [ get (launchOf m task - 8UL); get (launchOf m task + 8UL * uint64 launchWords)
              get (m.Boot + recordOf task + 8UL * uint64 recordWords) ]
        expect (label + " foreign ticket") (ticket m (1 - task) laneA) (ticket m task foreignA)
        expect (label + " foreign grant token") (token m (1 - task)) (get (m.Private.[task] + peerToken))
    expect (name + ", after the call records") stale (get (m.Boot + managedEnd))
    expect (name + ", scalar seeds") [ 0x1234UL; 0UL ] [ for task in 0 .. 1 -> get (m.Private.[task] + 0xE0UL) ]

// Without managed code nothing of it is touched, its addresses are invalid and the old proof is enough.
let () =
    let name = "managed code disabled"
    let m = bootWith dirtyManaged
    let before = managedMemory m
    advance name m allStages 4
    finish name m [| 0UL; 0UL |] true
    expect (name + ", untouched") before (managedMemory m)
    for what, pc, sp in
        [ "managed PC", managedPc, stackTop; "managed PC and SP", managedPc, runtimeTop
          "runtime SP", userText + loopOffset, runtimeTop ] do
        let label = sprintf "%s, %s" name what
        let m = ready label
        set (m.Frame.[client] + elr) pc
        set (m.Frame.[client] + spEl0) sp
        rejectTick label m m.Frame.[client] timer

for task in 0 .. 1 do
    for text, code in [ 0x18UL, 4UL; 0x8000UL, 0x7FECUL ] do
        bootManagedWith (fun m -> imageBounds m task text code) |> ignore
    for text, code in [ 0UL, 0UL; 0x8000UL, 0x7FF0UL; 0x8004UL, codeSize; textSize, 0UL ] do
        let m = machine ()
        prepareManaged m
        imageBounds m task text code
        let name = sprintf "reject invalid role %d text %x code %x" task text code
        expect name 0UL (guarded name (fun () -> ArmInterrupt.initIpc m.State))

let () =
    let sizes text code = fun (m: Machine) ->
        set (m.Boot + managedTextBytes) text
        set (m.Boot + managedCodeBytes) code
    let windowOf task (value: Machine -> uint64) = fun (m: Machine) ->
        set (m.Boot + perTask managedWindows task) (value m)
    for what, damage in
        [ "windows without sizes", sizes 0UL 0UL
          "client window only", (fun (m: Machine) ->
              sizes 0UL 0UL m
              windowOf service (fun _ -> 0UL) m)
          "service window only", (fun (m: Machine) ->
              sizes 0UL 0UL m
              windowOf client (fun _ -> 0UL) m)
          "sizes without windows", (fun (m: Machine) -> for task in 0 .. 1 do windowOf task (fun _ -> 0UL) m)
          "code without text", sizes 0UL 4UL
          "text without code", sizes textSize 0UL
          "text inside the launch addresses", sizes 8UL 4UL
          "only launch addresses", sizes 16UL 4UL
          "misaligned text", sizes (textSize + 2UL) codeSize
          "misaligned code", sizes textSize (codeSize + 2UL)
          "text too large", sizes 0x8004UL codeSize
          "code past the text", sizes textSize (textSize - 12UL)
          "huge code", sizes textSize (UInt64.MaxValue - 3UL)
          "no client window", windowOf client (fun _ -> 0UL)
          "no service window", windowOf service (fun _ -> 0UL)
          "misaligned window", windowOf service (fun m -> get (m.Boot + perTask managedWindows service) + 8UL)
          "shared window", windowOf service (fun m -> get (m.Boot + perTask managedWindows client)) ] do
        let label = "managed activation, " + what
        let m = machine ()
        prepareManaged m
        damage m
        let before = memory m, managedMemory m
        expect label 0UL (guarded label (fun () -> ArmInterrupt.initIpc m.State))
        expect (label + " memory") before (memory m, managedMemory m)

/// `task` runs compiled F# on its runtime stack, in `phase`, and its heartbeat has reached `beat`. Every
/// other register gets its own value, so that a changed frame shows: only x22, the heap base, is pinned, and
/// x21 is scratch that changes with the beat. The word above the heartbeat is junk.
let enter (m: Machine) task (phase: uint64) (beat: uint64) =
    let frame, launch = m.Frame.[task], launchOf m task
    for offset in [ 0UL .. 8UL .. 240UL ] @ [ 264UL; 272UL ] @ [ 288UL .. 8UL .. 776UL ] @ [ 792UL; tpidr ] do
        set (frame + offset) (0x5A00000000000000UL ||| (beat <<< 16) ||| (offset <<< 4) ||| tagOf task)
    set (frame + x22) heapStart
    set (frame + elr) (managedPc + 4UL * (beat % 64UL))
    set (frame + spEl0) (runtimeTop - 16UL * (1UL + beat % 8UL))
    set (launch + reported) context
    set (launch + phaseAt) phase
    set (launch + heartbeat) (0xDEAD000000000000UL ||| beat)
    setCollections m task (if phase >= 2UL then 1UL else 0UL)

/// The workload in compiled F#: progress goes up by the tag. The heartbeat is no longer of interest.
let work (m: Machine) task =
    let count = get (m.Private.[task] + 8UL) + tagOf task
    enter m task 3UL count
    set (launchOf m task + heartbeat) 1UL
    set (m.Private.[task] + 8UL) count
/// A quantum of it, ended by a tick that must count, in the progress counters only and even without a switch.
let workTick name (m: Machine) =
    work m (running m)
    let before = managedMemory m
    ticked name m true
    expect (name + " managed words") before (managedMemory m)

/// A good tick outside the workload. If `counted`, it adds one managed sample in the reported phase.
let managedTick name (m: Machine) counted =
    let task = running m
    let frame, launch = m.Frame.[task], launchOf m task
    let before = managedMemory m
    ticked name m false
    let expected = Array.copy before
    if counted then
        let after = 8UL * (get (launch + phaseAt) - 1UL)
        let field owner offset = recordOf owner + offset - managedWindows
        let word (words: uint64[]) owner offset = words.[int (field owner offset) / 8]
        let words =
            patched before.[0]
                [ field task (samples + after), word before.[0] task (samples + after) + 1UL
                  field task (beats + after), get (launch + heartbeat) &&& 0xFFFFFFFFUL
                  field task (elrs + after), get (frame + elr)
                  field task (sps + after), get (frame + spEl0)
                  field task (x22s + after), heapStart ]
        expected.[0] <- words
        expected.[1 + task] <- patched before.[1 + task] [ ack, word words task samples + word words task (samples + 8UL) ]
        if word words 0 (samples + 8UL) <> 0UL && word words 1 (samples + 8UL) <> 0UL then
            for owner in 0 .. 1 do expected.[1 + owner] <- patched expected.[1 + owner] [ rendezvous, 1UL ]
    expect (name + " managed words") expected (managedMemory m)

/// Both tasks have finished their startup traps, and the service its first grant probe, in the original code
/// on the original stack; `task` runs next.
let startupManaged name (m: Machine) task =
    for owner in 0 .. 1 do
        for _ in 1 .. allStages do trap name m owner
        if owner = service then
            commit name m clientOwns
            acceptProbe (name + ", grant probe 0") m 0
        managedTick (sprintf "%s, startup of task %d" name owner) m false
    if task = service then managedTick (name + ", to the service") m false
    m
let managedReady name task = startupManaged name (bootManagedWith ignore) task
let sampledIn name m phase beat =
    enter m (running m) phase beat
    managedTick (sprintf "%s, phase %d beat %x" name phase beat) m true

let graphBefore, graphAfter = heapStart + 0x100UL, runtimeLow - 0x100UL
let reports (task: int) = [| context; graphBefore; graphAfter; 1UL; 0xFFFFFFFEUL + uint64 task |]
let report (m: Machine) task =
    reports task |> Array.iteri (fun i value -> set (launchOf m task + reported + 8UL * uint64 i) value)

/// Several samples of each task on both sides of its collection, then the reports. The heartbeat is
/// unsigned. The client runs next and both tasks are at the start of their workloads, still in managed F#.
let collectManaged name machine =
    let m = startupManaged name machine client
    for phase, beat in [ 1UL, 5UL; 1UL, 3UL; 1UL, 0x80000001UL; 1UL, 4UL; 2UL, 0x80000002UL ] do
        sampledIn name m phase beat
    expect (name + ", client waits for the service") [ 0UL; 0UL ] [ for task in 0 .. 1 -> get (launchOf m task + rendezvous) ]
    for phase, beat in [ 1UL, 6UL; 2UL, 0xFFFFFFFFUL; 2UL, 7UL ] do sampledIn name m phase beat
    managedTick (name + ", client at its last heartbeat") m false
    sampledIn name m 2UL 8UL
    expect (name + ", both may go on") [ 1UL; 1UL ] [ for task in 0 .. 1 -> get (launchOf m task + rendezvous) ]
    expect (name + ", acknowledgements") [ 4UL; 5UL ] [ for task in 0 .. 1 -> get (launchOf m task + ack) ]
    // None of the ticks so far count as progress, which is what the exits and the query depend on.
    expect (name + ", no progress yet") [ 0UL; 0UL ] [ for task in 0 .. 1 -> count m (perTask preemptions task) ]
    for task in 0 .. 1 do
        enter m task 3UL 9UL
        report m task
    m

let managedDone name = collectManaged name (bootManagedWith ignore)

/// Both tasks have also been preempted twice in their workloads, and their graphs still have the same hash.
/// `task` runs next.
let runManaged name machine task =
    let m = collectManaged name machine
    for turn in 1 .. 4 do workTick (sprintf "%s, work tick %d" name turn) m
    for owner in 0 .. 1 do set (launchOf m owner + finalHash) (reports owner).[4]
    if task = service then managedTick (name + ", to the working service") m false
    m

let managedWorking name task = runManaged name (bootManagedWith ignore) task

/// Accepted calls of each task, without its queries.
let callCounts (m: Machine) = [ for task in 0 .. 1 -> inBoot m (callsOf task + callCount) ]

let () =
    let name = "managed run"
    let m = managedWorking name client
    let copied task =
        Array.append (snapshot (m.Boot + recordOf task + copiedReport) 5) [| inBoot m (callsOf task + callHash) |]
    let wanted task = Array.append (reports task) [| (reports task).[4] |]
    exits (name + ", client") m client 0UL
    expect (name + ", client's report") (wanted client) (copied client)
    expect (name + ", no service report yet") (Array.zeroCreate<uint64> 6) (copied service)
    workTick (name + ", service works after the client's exit") m
    returns (name + ", end of lane A") m service (receive (ticket m service laneA)) eof [ eofs ]
    exits (name + ", service") m service 0UL
    expect (name + ", service's report") (wanted service) (copied service)
    expect (name + ", client's report kept") (wanted client) (copied client)
    expect (name + ", calls") [ 1UL; 2UL ] (callCounts m)
    finished name m true

// Blocking in both directions from managed F#. `issue` compares whole frames, so everything a parked or
// running task has in registers, x22, x30, SP and SIMD included, survives except its results.
let () =
    let name = "managed blocking"
    let m = managedWorking name client
    returns (name + ", client query") m client query 2UL []
    denied (name + ", foreign ticket") m client (send (ticket m client foreignA) 1UL) deniedSend
    parkClient name m laneA 0x7FFFFFFFUL
    // The service sees its progress go up although no tick can switch, so it need not wait forever.
    returns (name + ", service query") m service query 2UL []
    workTick (name + ", service works, client parked") m
    returns (name + ", service query again") m service query 3UL []
    returns (name + ", both would block, service last") m service (receive (ticket m service laneB)) edeadlk []
    wakesPeer (name + ", room for the client") m service (receive (ticket m service laneA)) [ receives; sends ]
        ((client, x0, 0UL) :: received service 1UL)
    for word in [ 2UL; 3UL; 0x7FFFFFFFUL ] do gets (sprintf "%s, word %x" name word) m laneA word
    parkService name m laneA
    workTick (name + ", client works, service parked") m
    returns (name + ", client query again") m client query 3UL []
    wakesPeer (name + ", word for the service") m client (send (ticket m client laneA) 0UL) [ sends; receives ]
        (received service 0UL)
    returns (name + ", next word") m client (send (ticket m client laneA) 5UL) 0UL [ sends ]
    managedTick (name + ", client preempted in the shim") m false
    gets (name + ", next word") m laneA 5UL
    expect (name + ", all words received") (count m sends) (count m receives)
    // Each blocking call counts once, not again when it completes. The two queries of each task do not count.
    expect (name + ", calls") [ 7UL; 7UL ] (callCounts m)
    finish name m [| 0UL; 0UL |] true
    expect (name + ", calls with the exits") [ 8UL; 8UL ] (callCounts m)

// Queries are checked, answered and recorded like any other call, but never counted.
for task in 0 .. 1 do
    let name = sprintf "managed queries, task %d" task
    let m = managedWorking name task
    let record = m.Boot + callsOf task
    let counted (own: uint64) = [ for owner in 0 .. 1 -> if owner = task then own else 0UL ]
    let queries what own =
        for n in 1 .. 3 do
            let label = sprintf "%s, %s, query %d" name what n
            // Stale evidence, so that each query must write all of it.
            for offset in [ callX30; callSp; callX22; callElr ] do set (record + offset) stale
            prepare m task query
            set (m.Frame.[task] + x22) context
            rejectSync (label + " with a wrong x22") m m.Frame.[task] svc0 0UL
            returns label m task query 2UL []
            expect (label + ", evidence")
                [ managedPc + 4UL * (sysQuery + 1UL); runtimeTop - 16UL * (sysQuery + 1UL); heapStart; userText + callReturn ]
                [ for offset in [ callX30; callSp; callX22; callElr ] -> get (record + offset) ]
            expect (label + ", calls") (counted own) (callCounts m)
    queries "no other call" 0UL
    denied (name + ", denied output") m task (print junk 0x37UL) deniedOutput
    expect (name + ", denied output counts") (counted 1UL) (callCounts m)
    queries "after a counted call" 1UL
    finish name m [| 0UL; 0UL |] true
    expect (name + ", calls with the exits") [ for own in counted 1UL -> own + 1UL ] (callCounts m)

// The page transfer: the calls and the last three probes run in the shim on the runtime stack.
let () =
    let name = "managed transfer"
    let m = managedWorking name client
    publish name m 5UL
    rejectProbe (name + ", unmap not committed") m client 1
    commit name m queued
    workTick (name + ", client preempted before its probe") m
    let minted = acquire name m 5UL
    rejectProbe (name + ", read-only mapping not committed") m service 2
    commit name m serviceOwns
    grantFault name m 2
    printGranted name m 'c' 12UL
    workTick (name + ", service preempted") m
    // Due, with the right PC, ESR and FAR, but not on the runtime stack.
    atGrantProbe m client 1
    set (m.Frame.[client] + spEl0) stackTop
    rejectGrant (name + ", probe on the original stack") m client 0x92000047UL grantPage
    grantFault name m 1
    workTick (name + ", back to the service") m
    release name m minted
    commit name m nobody
    grantFault name m 3
    finish name m [| 0UL; 0UL |] true

// The first grant probe is still due on the original stack only.
let () =
    let name = "managed grant probe 0"
    let m = bootManagedWith ignore
    managedTick (name + ", to the service") m false
    for _ in 1 .. allStages do trap name m service
    commit name m clientOwns
    enterShim m service 0UL
    rejectProbe (name + " on the runtime stack") m service 0
    set (m.Frame.[service] + spEl0) stackTop
    acceptProbe name m 0

let () =
    let name = "managed acquire first"
    let m = managedWorking name service
    parkAcquire name m
    workTick (name + ", client works, service parked") m
    grantIssue (name + ", publish") m client (publishCall (token m client) 4096UL) 1UL []
        [ perTask runStates service, runnable ] (fun () -> (client, x0, 0UL) :: acquired m 4096UL ())
        [ publishes; acquires; grantWakes ] [ desiredOwner, serviceOwns ]
    expect (name + ", calls") [ 1UL; 1UL ] (callCounts m)

// ---- Managed samples ----

let inLaunch offset value = fun (m: Machine) task -> set (launchOf m task + offset) value
let collectionsAre value = fun (m: Machine) task -> setCollections m task value
let both first second = fun (m: Machine) (task: int) ->
    first m task
    second m task
let nothing (_: Machine) (_: int) = ()
let freshProgress = fun (m: Machine) (task: int) -> set (m.Private.[task] + 8UL) 1000UL
let noSample who = fun (m: Machine) (task: int) -> set (m.Boot + recordOf (who task) + samples + 8UL) 0UL

// Earlier samples (phase, beat), then the tick under test: its phase and beat, what is unusual, and whether
// it counts. All of them switch tasks.
for what, history, phase, beat, change, counted in
    [ "first F# instruction", [], 1UL, 5UL, inFrame elr (constant managedPc), true
      "last F# instruction", [], 1UL, 5UL, inFrame elr (constant (managedPc + codeSize - 4UL)), true
      "first runtime instruction", [], 1UL, 5UL, inFrame elr (constant (managedPc + codeSize)), false
      "last runtime instruction", [], 1UL, 5UL, inFrame elr (constant (managedText + textSize - 4UL)), false
      "lowest runtime SP", [], 1UL, 5UL, inFrame spEl0 (constant runtimeLow), true
      "highest runtime SP", [], 1UL, 5UL, inFrame spEl0 (constant runtimeTop), true
      "original SP", [], 1UL, 5UL, inFrame spEl0 (constant stackTop), false
      "lowest original SP", [], 1UL, 5UL, inFrame spEl0 (constant stackLow), false
      // `managedTick` also checks that this is not progress of the workload.
      "fresh progress before the collection", [], 1UL, 5UL, freshProgress, true
      "fresh progress after the collection", [ 1UL, 5UL ], 2UL, 6UL, freshProgress, true
      "no heartbeat", [], 1UL, 0UL, nothing, false
      "same heartbeat", [ 1UL, 5UL ], 1UL, 5UL, nothing, false
      "older heartbeat", [ 1UL, 5UL ], 1UL, 4UL, nothing, false
      "heartbeat from before the collection", [ 1UL, 5UL ], 2UL, 5UL, nothing, false
      "older heartbeat after the collection", [ 1UL, 5UL; 2UL, 7UL ], 2UL, 6UL, nothing, false
      "no reported context", [], 1UL, 5UL, inLaunch reported 0UL, false
      "wrong reported context", [], 1UL, 5UL, inLaunch reported (context + 16UL), false
      "wrong x22", [], 1UL, 5UL, inFrame x22 (constant (heapStart + 16UL)), false
      "wrong x22, context in x21", [], 1UL, 5UL,
          both (inFrame x21 (constant context)) (inFrame x22 (constant (heapStart + 16UL))), false
      "context in x22", [], 1UL, 5UL, inFrame x22 (constant context), false
      "consistent x22 and context of another heap", [], 1UL, 5UL,
          both (inLaunch reported (context + 0x200000UL)) (inFrame x22 (constant (heapStart + 0x200000UL))), false
      "spoofed acknowledgement", [ 1UL, 5UL ], 1UL, 6UL, inLaunch ack 1000UL, true
      "spoofed acknowledgement, no progress", [ 1UL, 5UL ], 1UL, 5UL, inLaunch ack 1000UL, false
      "spoofed rendezvous", [ 1UL, 5UL ], 2UL, 6UL, inLaunch rendezvous 1UL, true
      "no phase", [], 0UL, 5UL, nothing, false
      "unknown phase", [ 1UL, 5UL ], 3UL, 6UL, collectionsAre 1UL, false
      "huge phase", [ 1UL, 5UL ], UInt64.MaxValue, 6UL, collectionsAre 1UL, false
      "after the collection first", [], 2UL, 5UL, nothing, false
      "back before the collection", [ 1UL, 5UL; 2UL, 6UL ], 1UL, 7UL, nothing, false
      "collected, phase not updated", [ 1UL, 5UL ], 1UL, 6UL, collectionsAre 1UL, false
      "phase updated, not collected", [ 1UL, 5UL ], 2UL, 6UL, collectionsAre 0UL, false
      "two collections", [ 1UL, 5UL ], 2UL, 6UL, collectionsAre 2UL, false
      // Only this task's own window counts, whatever the other runtime did.
      "other task collected", [], 1UL, 5UL, (fun m task -> setCollections m (1 - task) 1UL), true
      "only the other task collected", [ 1UL, 5UL ], 2UL, 6UL,
          both (collectionsAre 0UL) (fun m task -> setCollections m (1 - task) 1UL), false ] do
    for task in 0 .. 1 do
        let name = sprintf "managed sample, task %d, %s" task what
        let m = managedReady name task
        for earlierPhase, earlierBeat in history do
            sampledIn name m earlierPhase earlierBeat
            managedTick (name + ", peer's turn") m false
        enter m task phase beat
        change m task
        managedTick name m counted

// Compiled code uses x21 as scratch: whatever it holds, a sample with the pinned x22 counts.
for task in 0 .. 1 do
    let name = sprintf "managed sample, task %d, scratch x21" task
    let m = managedReady name task
    for phase, beat, scratch in
        [ 1UL, 5UL, 0UL; 1UL, 6UL, context; 2UL, 7UL, 7UL; 2UL, 8UL, UInt64.MaxValue ] do
        enter m task phase beat
        set (m.Frame.[task] + x21) scratch
        managedTick (sprintf "%s %x" name scratch) m true
        managedTick (name + ", peer's turn") m false
    expect (name + ", samples") [| 2UL; 2UL |] (snapshot (m.Boot + recordOf task + samples) 2)
    expect (name + ", heap bases") [| heapStart; heapStart |] (snapshot (m.Boot + recordOf task + x22s) 2)

// Without a switch there is no sample, whatever the peer waits for. No call can lead here this early, so the
// peer's state is simply set.
for state in [ sending; receiving; exited; acquiring ] do
    let name = sprintf "managed, peer in state %d" state
    let m = managedReady name client
    set (m.State + perTask runStates service) state
    enter m client 1UL 5UL
    managedTick name m false

// ---- Managed progress ----

// One more quantum of the workload, what is unusual at its end, and whether the tick counts as progress. It
// never adds a managed sample.
for what, change, counted in
    [ "first F# instruction", inFrame elr (constant managedPc), true
      "last F# instruction", inFrame elr (constant (managedPc + codeSize - 4UL)), true
      "first runtime instruction", inFrame elr (constant (managedPc + codeSize)), false
      "last runtime instruction", inFrame elr (constant (managedText + textSize - 4UL)), false
      "lowest runtime SP", inFrame spEl0 (constant runtimeLow), true
      "highest runtime SP", inFrame spEl0 (constant runtimeTop), true
      "original SP", inFrame spEl0 (constant stackTop), false
      "wrong x22", inFrame x22 (constant (heapStart + 16UL)), false
      "wrong reported context", inLaunch reported (context + 16UL), false
      "no phase", inLaunch phaseAt 0UL, false
      "phase 1", inLaunch phaseAt 1UL, false
      "phase 2", inLaunch phaseAt 2UL, false
      "unknown phase", inLaunch phaseAt 4UL, false
      "no collection", collectionsAre 0UL, false
      "two collections", collectionsAre 2UL, false
      "no rendezvous", inLaunch rendezvous 0UL, false
      "odd rendezvous", inLaunch rendezvous 2UL, false
      "spoofed rendezvous, no sample", noSample id, false
      "spoofed rendezvous, no peer sample", noSample (fun task -> 1 - task), false
      "no new progress", (fun m task -> set (m.Private.[task] + 8UL) (get (m.State + perTask progress task))), false
      "original code", both (inFrame elr (constant userText)) (inFrame spEl0 (constant stackTop)), false
      "just before the shim", both (inFrame elr (constant (userText + shimStart - 4UL))) (inFrame spEl0 (constant stackTop)), false
      "just after the shim", both (inFrame elr (constant (userText + shimEnd))) (inFrame spEl0 (constant stackTop)), false
      "first shim instruction", both (inFrame elr (constant (userText + shimStart))) (inFrame x30 (constant managedPc)), false
      "last shim instruction",
          both (inFrame elr (constant (userText + shimEnd - 4UL))) (inFrame x30 (constant (managedPc + codeSize - 4UL))), false ] do
    for task in 0 .. 1 do
        let name = sprintf "managed progress, task %d, %s" task what
        let m = managedWorking name task
        work m task
        change m task
        let before = managedMemory m
        ticked name m counted
        expect (name + " managed words") before (managedMemory m)

// ---- Managed contexts ----

// A PC may be valid F# only for one image. A PC in that role's runtime remains resumable,
// but cannot count towards progress or be a saved return into the managed caller.
for short in 0 .. 1 do
    let long = 1 - short
    let name = sprintf "different image ranges: shorter task %d" short
    let machine () = bootManagedWith (fun m -> imageBounds m short 0x900UL 0x500UL)
    let m = runManaged name (machine ()) short
    let f = m.Frame.[short]
    work m short
    set (f + elr) (managedText + 0x900UL)
    rejectTick (name + ", other role's text") m f timer
    prepare m short query
    set (f + x30) (managedPc + 0x500UL)
    rejectSync (name + ", other role's caller") m f svc0 0UL
    work m short
    set (f + elr) (managedPc + 0x500UL)
    ticked (name + ", runtime in short role") m false
    work m long
    set (m.Frame.[long] + elr) (managedPc + 0x500UL)
    ticked (name + ", F# in long role") m true
    let m = startupManaged name (machine ()) short
    enter m short 1UL 7UL
    set (m.Frame.[short] + elr) (managedPc + 0x500UL)
    managedTick (name + ", runtime is not a GC sample") m false
    enter m long 1UL 7UL
    set (m.Frame.[long] + elr) (managedPc + 0x500UL)
    managedTick (name + ", other role can sample here") m true

/// Damage to a managed context, besides everything that is wrong with any context.
let managedContexts: (string * (Machine -> int -> unit)) list =
    contexts
    @ [ "first launch address", inFrame elr (constant managedText)
        "second launch address", inFrame elr (constant (managedText + 8UL))
        "last launch word", inFrame elr (constant (managedText + 12UL))
        "PC below the managed text", inFrame elr (constant (managedText - 4UL))
        "PC at the managed text end", inFrame elr (constant (managedText + textSize))
        "PC in the managed padding", inFrame elr (constant (managedText + 0x7FFCUL))
        "managed PC misaligned", inFrame elr (constant (managedPc + 2UL))
        "PC in the managed heap", inFrame elr (constant heapStart)
        "original PC on the runtime stack", inFrame elr (constant userText)
        "PC before the shim on the runtime stack", inFrame elr (constant (userText + shimStart - 4UL))
        "PC after the shim on the runtime stack", inFrame elr (constant (userText + shimEnd))
        "shim without a return address", (fun m task ->
            enterShim m task 1UL
            set (m.Frame.[task] + elr) (userText + callReturn)
            set (m.Frame.[task] + x30) 0UL)
        "SP below the runtime stack", inFrame spEl0 (constant (runtimeLow - 16UL))
        "SP above the runtime stack", inFrame spEl0 (constant (runtimeTop + 16UL))
        "runtime SP misaligned", inFrame spEl0 (constant (runtimeTop - 8UL))
        "SP between the stacks", inFrame spEl0 (constant window) ]

/// Damage to the context of a task that is in the shim.
let shimContexts: (string * (Machine -> int -> unit)) list =
    contexts
    @ [ "original stack", inFrame spEl0 (constant stackTop)
        "lowest original SP", inFrame spEl0 (constant stackLow)
        "SP below the runtime stack", inFrame spEl0 (constant (runtimeLow - 16UL))
        "SP above the runtime stack", inFrame spEl0 (constant (runtimeTop + 16UL))
        "runtime SP misaligned", inFrame spEl0 (constant (runtimeTop - 8UL))
        "wrong x22", inFrame x22 (constant (heapStart + 16UL))
        "context in x22", inFrame x22 (constant context)
        "no x30", inFrame x30 (constant 0UL)
        "x30 in the shim", inFrame x30 (constant (userText + callReturn))
        "x30 at a launch address", inFrame x30 (constant (managedPc - 4UL))
        "x30 misaligned", inFrame x30 (constant (managedPc + 2UL))
        "x30 at the runtime's start", inFrame x30 (constant (managedPc + codeSize))
        "x30 at the runtime's end", inFrame x30 (constant (managedText + textSize - 4UL))
        "x30 in the managed padding", inFrame x30 (constant (managedText + textSize))
        "x30 in the heap", inFrame x30 (constant heapStart)
        "PC before the shim", inFrame elr (constant (userText + shimStart - 4UL))
        "PC after the shim", inFrame elr (constant (userText + shimEnd)) ]

// Rejections change nothing, so one machine serves for all damage once the frames are restored. That it still
// accepts the undamaged frames at the end shows that the damage was the reason.
for place, damages, pose in
    [ "F#", managedContexts, nothing
      "the shim", shimContexts, (fun m task -> prepare m task query) ] do
    for task in 0 .. 1 do
        let name = sprintf "managed contexts in %s, task %d running" place task
        let m = managedWorking name task
        let peer = 1 - task
        for owner in 0 .. 1 do pose m owner
        let restoring (attempt: unit -> unit) =
            let saved = [ for frame in m.Frame -> frame, snapshot frame frameWords ]
            attempt ()
            for frame, words in saved do words |> Array.iteri (fun i word -> set (frame + 8UL * uint64 i) word)
        for what, damage in damages do
            for victim in 0 .. 1 do
                restoring (fun () ->
                    damage m victim
                    rejectTick (sprintf "%s, tick, task %d: %s" name victim what) m m.Frame.[task] timer)
            // A call from a damaged context, then a good call that could run a damaged peer.
            restoring (fun () ->
                prepare m task query
                damage m task
                rejectSync (sprintf "%s, call: %s" name what) m m.Frame.[task] svc0 0UL)
            restoring (fun () ->
                prepare m task (exit' 0UL)
                damage m peer
                rejectSync (sprintf "%s, exit, peer: %s" name what) m m.Frame.[task] svc0 0UL)
        managedTick (name + ", undamaged") m false
        exits (name + ", undamaged") m peer 0UL

// A parked peer whose frame a send would complete.
let () =
    let name = "managed, parked peer"
    let m = managedWorking name service
    parkService name m laneA
    let parked = snapshot m.Frame.[service] frameWords
    for what, damage in shimContexts do
        prepare m client (send (ticket m client laneA) 1UL)
        damage m service
        rejectSync (sprintf "%s: %s" name what) m m.Frame.[client] svc0 0UL
        parked |> Array.iteri (fun i word -> set (m.Frame.[service] + 8UL * uint64 i) word)
    wakesPeer (name + ", undamaged") m client (send (ticket m client laneA) 1UL) [ sends; receives ] (received service 1UL)

// ---- Managed calls that are not due ----

/// A call number at a trap's instruction in the original code, on the original stack.
let startupCall stage number =
    both (inFrame elr (constant (trapAddress stage + 4UL)))
        (both (inFrame spEl0 (constant stackTop)) (inFrame x8 (constant number)))

for what, change in
    [ "ELR at the svc", inFrame elr (constant (userText + ipcOffset))
      "ELR past the return", inFrame elr (constant (userText + callReturn + 4UL))
      "ELR after a grant probe", inFrame elr (constant (userText + managedGrantOffsets.[1] + 4UL))
      "svc in managed F#", inFrame elr (constant managedPc)
      "svc in the runtime", inFrame elr (constant (managedPc + codeSize))
      "svc in the original code", both (inFrame elr (constant (userText + 4UL))) (inFrame spEl0 (constant stackTop))
      "tag call again", startupCall 0 1UL
      "unknown call again", startupCall 1 255UL
      "svc outside the shim", (fun m task ->
          set (get (m.State + labels) + 88UL) (textStart + callReturn)
          set (m.Frame.[task] + spEl0) stackTop)
      "missing startup probe", (fun m task -> set (m.State + perTask stages task) 6UL)
      "no phase", inLaunch phaseAt 0UL
      "phase 1", inLaunch phaseAt 1UL
      "phase 2", inLaunch phaseAt 2UL
      "unknown phase", inLaunch phaseAt 4UL
      "no collection", collectionsAre 0UL
      "two collections", collectionsAre 2UL
      "no rendezvous", inLaunch rendezvous 0UL
      "odd rendezvous", inLaunch rendezvous 2UL
      "spoofed rendezvous, no sample", noSample id
      "spoofed rendezvous, no peer sample", noSample (fun task -> 1 - task)
      "no reported context", inLaunch reported 0UL
      "wrong reported context", inLaunch reported (context + 16UL) ] do
    for task in 0 .. 1 do
        for call in [ query; send 0UL 1UL; exit' 0UL ] do
            let number, _, _ = call
            let label = sprintf "managed call %d by task %d, %s" number task what
            let m = managedWorking label task
            prepare m task call
            change m task
            rejectSync label m m.Frame.[task] svc0 0UL

// No task can call, or exit, before its workload, even if it writes everything it can as if it were there.
for task in 0 .. 1 do
    let name = sprintf "premature managed call, task %d" task
    let m = managedReady name task
    let reject what =
        for call in [ query; exit' 0UL ] do
            let number, _, _ = call
            prepare m task call
            rejectSync (sprintf "%s, %s, call %d" name what number) m m.Frame.[task] svc0 0UL
    reject "after startup"
    for phase, beat in [ 1UL, 5UL; 2UL, 6UL ] do
        sampledIn name m phase beat
        managedTick (name + ", peer's turn") m false
        reject (sprintf "after a sample in phase %d" phase)
    enter m task 3UL 7UL
    report m task
    set (launchOf m task + rendezvous) 1UL
    set (launchOf m task + finalHash) (reports task).[4]
    reject "everything spoofed"

// With managed code the two startup calls are accepted only once, in order and with their own numbers.
for task in 0 .. 1 do
    for stage in [ 0; 1; 2; allStages ] do
        let name = sprintf "managed startup, task %d stage %d" task stage
        let m = bootManagedWith ignore
        if task = service then managedTick (name + ", to the service") m false
        for _ in 1 .. stage do trap name m task
        let number at = if at = 0 then 1UL else 255UL
        for at in 0 .. 2 do
            for wrong in [ 0UL; 1UL; 2UL; 5UL; 7UL; 255UL; 0x100000001UL ] do
                if not (stage < 2 && at = stage && wrong = number at) then
                    startupCall at wrong m task
                    rejectSync (sprintf "%s, call %x at trap %d" name wrong at) m m.Frame.[task] svc0 0UL
        if stage < 2 then
            startupCall stage (number stage) m task
            set (m.Frame.[task] + spEl0) runtimeTop
            rejectSync (name + ", on the runtime stack") m m.Frame.[task] svc0 0UL
            set (m.Frame.[task] + spEl0) stackTop
            trap (name + ", still due") m task

// ---- Managed completion ----

// Neither task has made progress in its workload.
let () =
    let name = "managed exit without progress"
    let m = managedDone name
    for task in 0 .. 1 do set (launchOf m task + finalHash) (reports task).[4]
    finish name m [| 0UL; 0UL |] false

for statuses in [ [| failed; 0UL |]; [| 0UL; failed |] ] do
    let name = sprintf "managed statuses %A" statuses
    finish name (managedWorking name client) statuses false

let () =
    let name = "managed exit, no calls recorded"
    let m = managedWorking name client
    exits name m client 0UL
    set (m.Boot + callsOf client + callCount) 0UL
    exits name m service 0UL
    finished name m false

for task in 0 .. 1 do
    let inRecord offset value = fun (m: Machine) -> set (m.Boot + recordOf task + offset) value
    let inReport index value = fun (m: Machine) -> set (launchOf m task + reported + 8UL * uint64 (index: int)) value
    let hash value = fun (m: Machine) -> set (launchOf m task + finalHash) value
    // Missing samples after the collection and a changed context already make the exit itself fatal, above.
    for what, damage in
        [ "no sample before the collection", inRecord samples 0UL
          "claims a previous launch", (fun m -> set (launchOf m task + denialMask) 3UL)
          "graph did not move", inReport 1 graphAfter
          "graph below the heap", inReport 1 (heapStart - 8UL)
          "graph on the runtime stack", inReport 2 runtimeLow
          "no graph", inReport 2 0UL
          "no collection", inReport 3 0UL
          "two collections", inReport 3 2UL
          "no result", (fun m ->
              inReport 4 0UL m
              hash 0UL m)
          "result over 32 bits", (fun m ->
              inReport 4 0x100000000UL m
              hash 0x100000000UL m)
          "no final hash", hash 0UL
          "final hash changed", hash ((reports task).[4] ^^^ 1UL)
          "other task's final hash", hash (reports (1 - task)).[4]
          "one preemption", (fun (m: Machine) -> set (m.State + perTask preemptions task) 1UL) ] do
        let name = sprintf "managed exit, task %d, %s" task what
        let m = managedWorking name client
        damage m
        finish name m [| 0UL; 0UL |] false

// ---- Reap and restart on the same boot page, stacks, endpoint authority and GIC ----

/// Minimal v17 tree: one GICv3 redistributor and the nonsecure physical timer at PPI 30.
let timerTree (dist: uint64) =
    let bytes (s: string) = Text.Encoding.ASCII.GetBytes(s + "\000")
    let words values =
        [| for v: uint32 in values do
               for shift in [ 24; 16; 8; 0 ] -> byte (v >>> shift) |]
    let body, strings = ResizeArray<byte>(), ResizeArray<byte>()
    let emit data =
        body.AddRange data
        while body.Count % 4 <> 0 do body.Add 0uy
    let node name = emit (words [ 1u ]); emit (bytes name)
    let prop name (value: byte[]) =
        emit (words [ 3u; uint32 value.Length; uint32 strings.Count ])
        strings.AddRange(bytes name)
        emit value
    let region (address: uint64) size = [ uint32 (address >>> 32); uint32 address; size ]
    node ""
    prop "#address-cells" (words [ 2u ])
    prop "#size-cells" (words [ 1u ])
    prop "interrupt-parent" (words [ 1u ])
    node "gic"
    prop "compatible" (bytes "arm,gic-v3")
    prop "#interrupt-cells" (words [ 3u ])
    prop "interrupt-controller" [||]
    prop "phandle" (words [ 1u ])
    prop "reg" (words (region dist 0x10000u @ region (dist + 0x10000UL) 0x20000u))
    emit (words [ 2u ])
    node "timer"
    prop "compatible" (bytes "arm,armv8-timer")
    prop "interrupts" (words [ 1u; 13u; 4u; 1u; 14u; 4u; 1u; 11u; 4u; 1u; 10u; 4u ])
    emit (words [ 2u; 2u; 9u ])
    let names = 56u + uint32 body.Count
    let header =
        words [ 0xD00DFEEDu; names + uint32 strings.Count; 56u; names; 40u; 17u; 16u; 0u
                uint32 strings.Count; uint32 body.Count; 0u; 0u; 0u; 0u ]
    let dtb = HostMem.physToKva (HostMem.allocPhys 4096L)
    Seq.concat [ header :> seq<byte>; body; strings ]
    |> Seq.iteri (fun i value -> HostMem.write (dtb + int64 i) 1 (int64 value))
    uint64 dtb

/// Keep the controller programmed across restarts, with another PPI already enabled and pending.
let timerController (m: Machine) =
    let bit, other = 1L <<< int timer, 1L <<< 27
    let mutable enabled, pending = other, other
    let regs = System.Collections.Generic.Dictionary<int64, int64>()
    for offset, value in
        [ 0xFFE8L, 0x30L; 0x1FFE8L, 0x30L; 0L, 0x40L; 0x10000L, 0L; 0x10008L, 0x10L
          0x1000CL, 0L; 0x10014L, 2L; 0x20080L, other; 0x2041CL, 0x11223344L; 0x20C04L, 0x22222222L ] do
        regs.Add(offset, value)
    let gic =
        { new IIoWindow with
            member _.Read(off, width) =
                if width <> 4 then failwith "non-word GIC read"
                if off = 0x20100L then enabled else regs.[off]
            member _.Write(off, width, value) =
                if width <> 4 then failwith "non-word GIC write"
                match off with
                | 0x20180L -> enabled <- enabled &&& ~~~value
                | 0x20280L -> pending <- pending &&& ~~~value
                | 0x20100L -> enabled <- enabled ||| value
                | 0x20C04L when enabled &&& bit <> 0L -> failwith "reconfiguring a live timer"
                | _ -> regs.[off] <- value }
    let basePa = HostMem.addWindow 0x30000L gic
    let dtb = timerTree (uint64 (HostMem.mmioMap basePa 0x30000L))
    fun name frequency ->
        pending <- pending ||| bit
        expect (name + " gicInit") 1UL (guarded name (fun () -> ArmInterrupt.gicInit dtb m.State 0UL frequency))
        expect (name + " timer only, pending cleared before reuse")
            [ other ||| bit; other; other ||| bit; 0x11803344L; 0x02222222L; 0x52L ]
            [ enabled; pending; regs.[0x20080L]; regs.[0x2041CL]; regs.[0x20C04L]; regs.[0L] ]
        let empty = Array.zeroCreate<uint64> (int schedulingEnd / 8)
        expect (name + " no saved continuation") (patched empty [ timerId, timer; quantum, frequency / 250UL ])
            (snapshot m.State empty.Length)
        for task in 0 .. 1 do
            rejectTick (name + " tick before frames") m m.Frame.[task] timer
            rejectSync (name + " call before frames") m m.Frame.[task] svc0 0UL
        installFrames m

let rejectLifecycle name (m: Machine) operation =
    let all () = snapshot m.Boot 512, memory m, managedMemory m, grantMemory m
    let before = all ()
    expect name 0UL (guarded name operation)
    expect (name + " unchanged") before (all ())
let rejectReap name m = rejectLifecycle name m (fun () -> ArmInterrupt.reap m.Boot)
let rejectStart name m = rejectLifecycle name m (fun () -> ArmInterrupt.initIpc m.State)

for blocked in [ sending; receiving; acquiring ] do
    let name = sprintf "reap while parked %d" blocked
    let m = managedWorking name (if blocked = sending then client else service)
    rejectReap (name + ", live") m
    if blocked = sending then parkClient name m laneA 19UL
    elif blocked = receiving then parkService name m laneA
    else parkAcquire name m
    rejectStart (name + ", duplicate init") m
    rejectReap name m
    workTick (name + ", still scheduled") m

// An apparent pair of exits and a retired mapping must not stand in for the real revocations.
for outstanding in [ "endpoint"; "grant"; "grant EOF" ] do
    let name = "unretired " + outstanding
    let m = ready name
    for task in 0 .. 1 do set (m.State + perTask runStates task) exited
    set (m.Boot + desiredOwner) nobody
    set (m.Boot + retired) 1UL
    if outstanding = "endpoint" then expect name 0UL (ArmGrant.terminate m.Boot 2UL)
    else
        expect name 0UL (ArmEndpoint.terminate (inBoot m bootEndpoint) 2UL)
        if outstanding = "grant EOF" then expect name 0UL (ArmGrant.terminate m.Boot 1UL)
    rejectReap name m

let reapOnce name (m: Machine) =
    let generation, authority = inBoot m epoch, inBoot m bootEndpoint
    let issued = snapshot (m.Boot + issuedA) 4
    expect (name + " reap") 1UL (guarded name (fun () -> ArmInterrupt.reap m.Boot))
    expect (name + " stopped") [ generation; authority; exited; exited ]
        [ inBoot m reapedEpoch; inBoot m bootEndpoint; count m runStates; count m (perTask runStates service) ]
    expect (name + " committed tickets") issued (snapshot (m.Boot + previousA) 4)
    let words = int schedulingEnd / 8
    expect (name + " timer, SP, frames and schedule retired") (Array.zeroCreate<uint64> words) (snapshot m.State words)
    rejectReap (name + " repeated reap") m
    rejectStart (name + " replayed epoch") m
    for frame in m.Frame do
        rejectTick (name + " retired tick") m frame timer
        rejectSync (name + " retired call") m frame svc0 0UL

// Advance the two persistent counters on an already drained pair to the penultimate
// generation. The last launch must still issue real rights, then refuse reuse without wrap.
let () =
    let name = "generation exhaustion"
    let m = ready name
    let endpoint = inBoot m bootEndpoint
    exits name m client 0UL
    exits name m service 0UL
    reapOnce name m
    for address in [ m.Endpoint + 52UL; m.Boot + 0x5A0UL ] do HostMem.write (int64 address) 4 0x7FFEL
    set (m.Boot + reapedEpoch) 0x7FFEUL
    expect (name + " last reservation") true (ArmInterrupt.canLaunch m.Boot endpoint 0x7FFFUL)
    set (m.Boot + epoch) 0x7FFFUL
    expect (name + " last init") 1UL (ArmInterrupt.initIpc m.State)
    expect (name + " authority generations") [ 0x7FFFUL; 0x7FFFUL ]
        [ ArmEndpoint.generation endpoint; ArmGrant.generation m.Boot ]
    installFrames m
    exits name m client 0UL
    exits name m service 0UL
    reapOnce name m
    for next in [ 0UL; 1UL; 0x8000UL; UInt64.MaxValue ] do
        expect (name + " refused reservation") false (ArmInterrupt.canLaunch m.Boot endpoint next)
        set (m.Boot + epoch) next
        rejectStart (sprintf "%s %x" name next) m

for scenario in [ "restart"; "peer tickets"; "forged report"; "missing report" ] do
    let m = machine ()
    prepareManaged m
    let start = timerController m
    start scenario 62500000UL
    runManaged scenario m service |> ignore
    let oldA = Array.init 2 (fun task -> ticket m task laneA)
    let oldGrant = Array.init 2 (token m)
    // EL0 can corrupt its own copies but cannot choose the previous tickets sent to its successor.
    for task in 0 .. 1 do
        set (m.Private.[task] + laneA) stale
        set (m.Private.[task] + ownToken) stale
    exits scenario m service 0UL
    commit scenario m nobody
    rejectReap (scenario + " client still runnable") m
    exits scenario m client 0UL
    expect (scenario + " first run") (count m ticks) (count m result)
    for field, value in [ committedOwner, clientOwns; desiredOwner, queued; retired, 0UL ] do
        let saved = inBoot m field
        set (m.Boot + field) value
        rejectReap (sprintf "%s uncommitted %x" scenario field) m
        set (m.Boot + field) saved
    set (m.Boot + epoch) 2UL
    rejectStart (scenario + " bypass reap") m
    rejectReap (scenario + " wrong generation") m
    set (m.Boot + epoch) 1UL
    reapOnce scenario m

    // Play the release and fresh preparation of the same physical storage. The kernel stacks
    // still contain both old frames until the assembly can safely build the next pair.
    for task in 0 .. 1 do
        let page = m.Private.[task]
        for offset in 8UL .. 8UL .. 4088UL do set (page + offset) 0UL
        setCollections m task 0UL
        for field in [ reportedDenials; observedDenials ] do set (m.Boot + perTask field task) stale
    set (m.Boot + epoch) 2UL
    let authority = inBoot m bootEndpoint
    set (m.Boot + bootEndpoint) (uint64 (HostMem.allocPhys 4096L))
    rejectStart (scenario + " reset authority") m
    set (m.Boot + bootEndpoint) authority
    start scenario 50000000UL
    expect (scenario + " second generation") [ 2UL; 2UL ] [ ArmEndpoint.generation authority; ArmGrant.generation m.Boot ]
    for task in 0 .. 1 do
        expect (scenario + " old rights from EL1, not EL0") [| 2UL; oldA.[task]; oldGrant.[task]; 0UL |]
            (snapshot (launchOf m task + launchEpoch) 4)
        expect (scenario + " clean evidence") [ 0UL; 0UL; 0UL; 0UL; 0UL ]
            [ inBoot m (perTask reportedDenials task); inBoot m (perTask observedDenials task)
              inBoot m (callsOf task); inBoot m (recordOf task); count m (perTask preemptions task) ]
        expect (scenario + " fresh tickets") true
            (ticket m task laneA <> oldA.[task] && token m task <> oldGrant.[task])
        expect (scenario + " issued tickets") [ ticket m task laneA; token m task ]
            [ inBoot m (perTask issuedA task); inBoot m (perTask issuedGrant task) ]
    runManaged scenario m client |> ignore
    for task in 0 .. 1 do
        let isClient = task = client
        let launch = launchOf m task
        let owner = if scenario = "peer tickets" then 1 - task else task
        set (launch + priorA) oldA.[owner]
        set (launch + priorGrant) oldGrant.[owner]
        let lane = get (launch + priorA)
        let grant = get (launch + priorGrant)
        denied scenario m task (if isClient then send lane 0UL else receive lane)
            (if isClient then deniedSend else deniedReceive)
        if scenario <> "forged report" then
            refused scenario m task (if isClient then publishCall grant 4096UL else acquireCall grant)
                (if isClient then deniedPublish else deniedAcquire)
        let observed = if scenario = "peer tickets" then 0UL elif scenario = "forged report" then 1UL else 3UL
        expect (scenario + " observed") observed (inBoot m (perTask observedDenials task))
        let claimed = if scenario = "missing report" && isClient then 0UL else 3UL
        set (launch + denialMask) claimed
        exits scenario m task 0UL
        expect (scenario + " copied on exit") claimed (inBoot m (perTask reportedDenials task))
    expect (scenario + " verified result") (if scenario = "restart" then count m ticks else 0UL) (count m result)
    rejectReap (scenario + " grant still mapped") m
    commit scenario m nobody
    reapOnce (scenario + " second") m
    if scenario = "restart" then
        let name = "third generation"
        set (m.Boot + epoch) 3UL
        for task in 0 .. 1 do
            set (m.Private.[task] + 8UL) 0UL
            setCollections m task 0UL
        start name 62500000UL
        runManaged name m client |> ignore
        for task in 0 .. 1 do
            let launch = launchOf m task
            let a, grant = get (launch + priorA), get (launch + priorGrant)
            expect (name + " immediately preceding rights") [ 2UL; 2UL ]
                [ (a >>> 16) &&& 0xFFFFUL; (grant >>> 16) &&& 0xFFFFUL ]
            if task = client then
                denied name m task (send a 0UL) deniedSend
                refused name m task (publishCall grant 4096UL) deniedPublish
            else
                denied name m task (receive a) deniedReceive
                refused name m task (acquireCall grant) deniedAcquire
            set (launch + denialMask) 3UL
            exits name m task 0UL
        expect (name + " verified result") (count m ticks) (count m result)
        commit name m nobody
        reapOnce name m

// ---- Result ----

if failures.Count > 0 then
    for failure in Seq.truncate 40 failures do eprintfn "FAIL: %s" failure
    eprintfn "%d failures in %d checks" failures.Count checks
    exit 1
printfn "arm64 interrupt: %d checks passed" checks
