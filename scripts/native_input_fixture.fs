/// The few kernel, actor and compositor primitives that InputSession and
/// NativeInput use, for test_input_sessions.fsx. The production files load unchanged.
[<AutoOpen>]
module NativeInputFixture

open System

[<Measure>] type bytes

type RawOverlayAttribute() =
    inherit Attribute()

// ---- memory: one record --------------------------------------------------------

type KPtr = int64

let record : KPtr = 4096L
let private memory : byte[] = Array.zeroCreate 64
let private at (p: KPtr) (offset: int<bytes>) = int (p - record) + int offset

let kIsNull (p: KPtr) = p = 0L
let kRd32 (p: KPtr) (offset: int<bytes>) : int = BitConverter.ToInt32 (memory, at p offset)
let kRd64 (p: KPtr) (offset: int<bytes>) : int64 = BitConverter.ToInt64 (memory, at p offset)
let kWr32 (p: KPtr) (offset: int<bytes>) (v: int) : unit = (BitConverter.GetBytes v).CopyTo (memory, at p offset)
let kWr64 (p: KPtr) (offset: int<bytes>) (v: int64) : unit = (BitConverter.GetBytes v).CopyTo (memory, at p offset)

let putS (_: string) = ()
let putd (_: int) = ()
let nl () = ()

// ---- input method: letters compose, Enter commits ------------------------------

type ActorInstance =
    { mutable Source: int
      mutable Open: bool
      mutable Reading: string
      Output: Collections.Generic.Queue<int64> }

/// Every engine ever opened, the latest last.
let engines = ResizeArray<ActorInstance>()

let rtActorOpen (id: int) : ActorInstance option =
    if id <> 14 then None
    else
        let engine = { Source = -1; Open = true; Reading = ""; Output = Collections.Generic.Queue<int64>() }
        engines.Add engine
        Some engine

let rtActorClose (engine: ActorInstance) : unit = engine.Open <- false

let rtActorCall (engine: ActorInstance) (word: int64) : int64 option =
    let emit field (text: string) =
        for c in text do engine.Output.Enqueue (ImeWire.scalar field (int c))
    if not engine.Open then None
    elif word = ImeWire.next then Some (if engine.Output.Count = 0 then 0L else engine.Output.Dequeue ())
    elif word = ImeWire.reset then
        engine.Reading <- ""
        engine.Output.Clear ()
        Some 0L
    elif word < 0L then
        engine.Source <- int (ImeWire.select 0 - word)
        Some 0L
    elif WindowWire.tag word = ImeWire.panelTag then Some (WindowWire.rect WindowWire.damageTag 0 0 40 20)
    elif word >= int64 'a' && word <= int64 'z' then
        engine.Reading <- engine.Reading + string (char word)
        emit 1 engine.Reading
        Some 1L
    elif word = 13L && engine.Reading <> "" then
        emit 3 engine.Reading
        engine.Reading <- ""
        Some 0L
    else Some ImeWire.ignored

// ---- compositor end of one window's control lane -------------------------------

type GpuClient =
    { Authorize: int64 -> bool
      mutable Shown: bool }

/// Buffers allocated and not yet released.
let mutable buffers = 0
let bufAllocTry (_: int) : int =
    buffers <- buffers + 1
    buffers
let bufRelease (_: int) : unit = buffers <- buffers - 1

let gpuFramePending (_: GpuClient) = false
let gpuSetCandidate (client: GpuClient) (_sid: int) (_serial: int) (lease: int64) (_caret: int64)
                    (_width: int) (_height: int) (buffer: int) : int =
    if buffer = 0 then
        client.Shown <- false
        1
    elif client.Authorize lease then
        client.Shown <- true
        1
    else 0
