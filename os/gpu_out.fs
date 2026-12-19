[<AutoOpen>]
module GpuOut

// ============================================================================
// Display outputs (connectors) as the compositor sees them (J2 + J).
//
// Output id o = connector slot of the display backend (Intel: 0 = eDP /
// port A, then the external ports in port order).  All of this state is
// owned by the GPU proc: after boot only it reads or writes display
// registers and these arrays.  Clients (the compositor's clients, the power
// service) learn about outputs only through ring messages from the GPU proc.
// ============================================================================

let gpuOutMax = 8

let gpuOutState : int[] = Array.zeroCreate 8     // 0 disconnected, 1 connected (dark), 2 lit
let gpuOutW : int[] = Array.zeroCreate 8
let gpuOutH : int[] = Array.zeroCreate 8
let gpuOutHz : int[] = Array.zeroCreate 8        // refresh, mHz
let gpuOutX : int[] = Array.zeroCreate 8         // position in the desktop
let gpuOutY : int[] = Array.zeroCreate 8
let gpuOutConn : int[] = Array.zeroCreate 8      // 1 DP, 2 HDMI, 3 DVI, 4 eDP
let gpuOutName : int[] = Array.zeroCreate 8      // port letter ('A'..)
let gpuOutPipe : int[] = [| -1; -1; -1; -1; -1; -1; -1; -1 |]
let gpuOutMode : int[] = [| -1; -1; -1; -1; -1; -1; -1; -1 |]

// Mode list of an output (the sink's EDID modes the backend can drive).
// Fields of gpuOutModeAt o m f:
let gpuOutModeW = 0
let gpuOutModeH = 1
let gpuOutModeHz = 2         // mHz
let gpuOutModeClk = 3        // pixel clock, kHz
let gpuOutModePref = 4       // 1 = the sink's preferred mode
let mutable gpuOutModeCountHook : int -> int = fun _ -> 0
let mutable gpuOutModeAtHook : int -> int -> int -> int = fun _ _ _ -> 0
let gpuOutModeCount (o: int) = gpuOutModeCountHook o
let gpuOutModeAt (o: int) (m: int) (f: int) = gpuOutModeAtHook o m f

// Events, kind << 8 | o.
let gpuOutEvConnect = 1
let gpuOutEvDisconnect = 2
let gpuOutEvModeChanged = 3
let gpuOutEvRetrain = 4

let gpuOutEvRing : int[] = Array.zeroCreate 64
let mutable gpuOutEvHead = 0
let mutable gpuOutEvTail = 0
let mutable gpuOutEvDropped = 0

// Set by the GPU proc once its event loop consumes output events; until then
// the hotplug service also does the modeset itself (pre-compositor boots).
let mutable gpuOutConsumer = 0

// ---------------------------------------------------------------------------
// The display backend runs entirely inside the GPU proc (ARCHITECTURE RULE:
// procs only talk by ring messages).  These are the GPU proc's own dispatch
// entries into its display backend, set at bind and called ONLY from the GPU
// proc's loop; no other proc calls them.
// ---------------------------------------------------------------------------
// (The hotplug service and the per-output enable/disable/retrain are the
// gpuDoOut* entries in gpu_drv.fs, called by the GPU proc loop.)
// Orderly display shutdown (all outputs, PLLs, Type-C PHYs off): the GPU
// proc runs it when the power service sends it QUIESCE, then acks.
let mutable gpuOutQuiesce : unit -> unit = fun () -> ()

// In-proc queue: producer = the hotplug service (gpuDoOutService), consumer = the GPU proc loop.
let gpuOutEventPush (kind: int) (o: int) =
    let next = (gpuOutEvTail + 1) % 64
    if next = gpuOutEvHead then gpuOutEvDropped <- gpuOutEvDropped + 1
    else
        gpuOutEvRing.[gpuOutEvTail] <- (kind <<< 8) ||| o
        gpuOutEvTail <- next

// -1 = empty.
let gpuOutEventPop () =
    if gpuOutEvHead = gpuOutEvTail then -1
    else
        let e = gpuOutEvRing.[gpuOutEvHead]
        gpuOutEvHead <- (gpuOutEvHead + 1) % 64
        e

let gpuOutEventKind (e: int) = e >>> 8
let gpuOutEventOut (e: int) = e &&& 0xFF
