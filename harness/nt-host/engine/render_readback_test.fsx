
// ---- render_readback_test.sh: the tests, after the production code -----------
let present, readWrite, readOnly = 1L, 7L, 5L
let supervisorPage = 3L
let token, delegation, ticket, hwnd = 7, 4242L, 99L, 0x10020L
let child = page ()
let engine = page ()
let state = page ()  // the stopped application's registers
let request = page () // the executive's own
let commandVa = 0x8001500000L + 4096L - 64L // crosses a page
let outputVa = 0x8100000000L + 4096L - 20L  // sparse range, and unaligned pages
let serviceVa = 0x80017ff000L
for i in 0L .. 1L do mapPage child (0x8001500000L + i * 4096L) readOnly |> ignore
for i in 0L .. 66L do mapPage child (0x8100000000L + i * 4096L) readWrite |> ignore
for i in -1L .. 1L do mapPage child (serviceVa + i * 4096L) readWrite |> ignore
let hostPage = mapPage child 0x8000100000L readWrite // executive's range

let byteAt va = int (int64 (kRd64 (umLeafSlot child (va * 1L<userva>)) 0<bytes>) &&& umPageAddressMask) + int (va &&& 4095L)
let peek va n = Array.init n (fun i -> memory.[byteAt (va + int64 i)])
let poke va (data: byte[]) = data |> Array.iteri (fun i b -> memory.[byteAt (va + int64 i)] <- b)
let outputPages () = peek 0x8100000000L (67 * 4096)

let words (values: int list) = values |> List.toArray |> Array.collect System.BitConverter.GetBytes
/// A canonical Render/1 frame: header, payload, then zero padding.
let envelope payload total =
    Array.concat [ words [0x31444e52; payload; 0; 0]; Array.create payload 0xA5uy; Array.zeroCreate (total - 16 - payload) ]
let pattern n = Array.init n (fun i -> byte (i * 7 + i / 251 + 1))
let result (data: byte[]) w h =
    let r = bufAllocTry data.Length
    data |> Array.iteri (fun i b -> memory.[int (buf r).Pages.[i / 4096] + i % 4096] <- b)
    (buf r).Meta.[0] <- w
    (buf r).Meta.[1] <- h
    r
let answering kind (data: byte[]) w h (_: byte[]) =
    Some (struct (kind, (if data.Length = 0 then 0 else result data w h)))

let execution : UserProcess.DelegatedThread = { State = state; Ticket = ticket; Served = false }
let childProcess : UserProcess.DelegatedChild = { Live = true; Serial = delegation }
let thread : EngineThread =
    { Execution = execution; ThreadSlot = 0; ThreadFrame = 0L; ThreadRecord = kptrNull; ThreadGs = 0L<userva> }
let app : EngineApp =
    { AppProcess = childProcess; AppChild = child; AppSource = kptrNull; AppRoot = kptrNull; AppDirectory = kptrNull
      AppEnd = 0; EngineEnd = 0; AppThreads = [| Some thread |]; AppMode = AppDesktop; AppOverlay = kptrNull
      AppTurn = 0L; AppExtended = 0L }
let apps : EngineApps = { AppSupervisor = Some 1; AppTable = [| Some app |] }
let mutable lane = Lane()

let reset () =
    lane <- Lane()
    lane.Answer <- answering Render.readback (pattern 64) 0 0
    spaces.[1] <- Some { Token = token; Tables = child; Delegation = delegation }
    renders.[1] <- Some (Render.create lane lane)
    exited.[1] <- 0
    active <- token
    UmSection.root <- child
    surface <- struct (token, 77, 32, 16)
    app.AppMode <- AppDesktop
    childProcess.Live <- true
    lostChunk <- -1
    submitted <- 0
    shown <- 0
    copies <- 0
    for i in 0L .. 66L do
        protect child (0x8100000000L + i * 4096L) readWrite
        System.Array.Fill(memory, 0xCCuy, byteAt (0x8100000000L + i * 4096L), 4096)
    for i in 0L .. 1L do protect child (0x8001500000L + i * 4096L) readOnly
    poke commandVa (envelope 110 128)
    execution.Ticket <- ticket
    execution.Served <- false
    // What the executive resolved: ticket, surface, extent and window.
    kWr64 request 40<bytes> ticket
    kWr64 request 32<bytes> 77L
    kWr64 request 24<bytes> 32L
    kWr64 request 64<bytes> 16L
    kWr64 request 72<bytes> hwnd

let stop (nr: int64) window commands lengths output =
    kWr64 state 0<bytes> nr
    kWr64 state 80<bytes> window
    kWr64 state 24<bytes> commands
    kWr64 state 64<bytes> lengths
    kWr64 state 72<bytes> output
    execution.Served <- false
let lengths (commands: int) (output: int) = (int64 output <<< 32) ||| int64 commands
let readback commands output = stop 0x71000006L hwnd commandVa (lengths commands output) outputVa

pager <- submitRender
let call () = renderCall () apps child renderPage request

let expectAt status sent name =
    let before = outputPages ()
    let held = liveBuffers ()
    let got = call ()
    check (got = status) (sprintf "%s: status %d, not %d" name got status)
    check (submitted = sent) (sprintf "%s: %d submissions, not %d" name submitted sent)
    check (outputPages () = before) (name + ": wrote output")
    check (liveBuffers () = held) (name + ": leaked a buffer")
    check (shown = 0) (name + ": presented")
let badArgument, failedCall, noStop = -22L, -5L, -1L

/// Set up a good readback, spoil one thing, and expect a refusal without any output.
let refuse status sent name spoil =
    reset ()
    readback 128 64
    spoil ()
    expectAt status sent name

let succeed bytes output name =
    reset ()
    let data = pattern bytes
    let mutable seen = [||]
    lane.Answer <- fun commands ->
        seen <- commands
        answering Render.readback data 0 0 commands
    stop 0x71000006L hwnd commandVa (lengths 128 bytes) output
    let before = outputPages ()
    let start = int (output - 0x8100000000L)
    let held = liveBuffers ()
    check (call () = 0L) (name + ": refused")
    let expected = Array.copy before
    Array.blit data 0 expected start bytes
    check (outputPages () = expected) (name + ": wrong bytes, or bytes outside the output")
    check (seen = envelope 110 128) (name + ": wrong commands")
    check (shown = 0 && submitted = 1 && liveBuffers () = held) (name + ": presented, resubmitted or leaked")

succeed 4 0x8100000000L "smallest"
succeed 64 outputVa "across a page"
succeed 64 0x8100000001L "unaligned"
succeed 4096 0x8100001000L "one page"
succeed 262144 outputVa "largest"
succeed 262144 0x8100000000L "largest, aligned"
// The copy goes straight from the result to the guest: one piece per span.
succeed 8192 0x8100000000L "direct"
check (copies = 2 + 2) "an extra copy of the result"

// A window without a surface submits with all zeros.
reset ()
for off in [32<bytes>; 24<bytes>; 64<bytes>] do kWr64 request off 0L
readback 128 64
check (call () = 0L && peek outputVa 64 = pattern 64 && shown = 0) "readback without a surface"

// One stop is one submission.
expectAt noStop 1 "a spent stop"

// Lengths. Each is refused before anything is staged or sent.
for commands, output in [24, 64; 0, 64; 126, 64; 1028, 64; 4194304, 64; -4, 64
                         128, 0; 128, 2; 128, 66; 128, 262148; 128, -4; 128, 0x40000000] do
    refuse badArgument 0 (sprintf "lengths %d %d" commands output) (fun () ->
        stop 0x71000006L hwnd commandVa ((int64 output <<< 32) ||| (int64 commands &&& 0xffffffffL)) outputVa)
reset ()
poke commandVa (envelope 1008 1024)
readback 1024 64
check (call () = 0L) "largest commands"

// The caller: its ticket, window, mode, root and surface.
refuse noStop 0 "wrong ticket" (fun () -> kWr64 request 40<bytes> (ticket + 1L))
refuse noStop 0 "no ticket" (fun () -> kWr64 request 40<bytes> 0L)
refuse noStop 0 "another syscall" (fun () -> kWr64 state 0<bytes> 0x71000005L)
refuse noStop 0 "a legacy application" (fun () -> app.AppMode <- AppLegacy)
refuse noStop 0 "a revoked child" (fun () -> childProcess.Live <- false)
refuse badArgument 0 "a window that was not checked" (fun () -> kWr64 state 80<bytes> (hwnd + 0x10000L))
refuse badArgument 0 "no window" (fun () ->
    kWr64 state 80<bytes> 0L
    kWr64 request 72<bytes> 0L)
refuse badArgument 0 "half a surface" (fun () -> kWr64 request 24<bytes> 0L)
refuse failedCall 0 "another surface" (fun () -> kWr64 request 32<bytes> 78L)
refuse failedCall 0 "a surface of another root" (fun () -> surface <- struct (token + 1, 77, 32, 16))
refuse failedCall 0 "another root is active" (fun () -> UmSection.root <- engine)
refuse failedCall 0 "another child is active" (fun () -> active <- token + 1)
refuse failedCall 0 "another delegation" (fun () ->
    spaces.[1] <- Some { Token = token; Tables = child; Delegation = delegation + 1L })
refuse failedCall 0 "no lane" (fun () -> renders.[1] <- None)

// Destination and source ranges.
let output name va bytes spoil =
    refuse failedCall 0 ("output " + name) (fun () ->
        stop 0x71000006L hwnd commandVa (lengths 128 bytes) va
        lane.Answer <- answering Render.readback (pattern bytes) 0 0
        spoil ())
output "null" 0L 64 ignore
output "negative" -4096L 64 ignore
output "wraps" 0x7fffffffffffffe0L 64 ignore
output "in the executive" 0x8000100000L 64 ignore
output "on the service page" serviceVa 64 ignore
output "ends on the service page" (serviceVa - 32L) 64 ignore
output "spans the service page" (serviceVa - 64L) 8192 ignore
output "runs off its mapping" (0x8100000000L + 66L * 4096L) 8192 ignore
for hole in [0L; 1L; 33L; 64L] do
    let va = 0x8100000000L + hole * 4096L
    output (sprintf "read-only page %d" hole) outputVa 262144 (fun () -> protect child va readOnly)
    output (sprintf "absent page %d" hole) outputVa 262144 (fun () -> protect child va 0L)
    output (sprintf "supervisor page %d" hole) outputVa 262144 (fun () -> protect child va supervisorPage)
let source name va spoil =
    refuse failedCall 0 ("commands " + name) (fun () ->
        stop 0x71000006L hwnd va (lengths 128 64) outputVa
        spoil ())
source "null" 0L ignore
source "in the executive" 0x8000100000L ignore
source "absent second page" commandVa (fun () -> protect child 0x8001501000L 0L)
poke (serviceVa - 64L) (envelope 112 128)
source "reach the service page" (serviceVa - 64L) ignore

// The envelope: no grants, nothing presented, and commands that fill it.
for name, header in [ "magic", [0x31444e53; 112; 0; 0]; "a grant", [0x31444e52; 112; 1; 0]
                      "a presented texture", [0x31444e52; 112; 0; 5]; "short commands", [0x31444e52; 108; 0; 0]
                      "long commands", [0x31444e52; 113; 0; 0]; "negative commands", [0x31444e52; -1; 0; 0]
                      "wrapping commands", [0x31444e52; 0x7fffffff; 0; 0] ] do
    refuse failedCall 0 ("envelope with " + name) (fun () -> poke commandVa (words header))

// Padding: any nonzero byte is refused before it can cost the lane. The payload's
// own last byte, always nonzero here, is not padding.
for payload, total in [109, 128; 110, 128; 111, 128; 112, 128; 1005, 1024; 1008, 1024; 9, 28] do
    let name = sprintf "%d command bytes in %d" payload total
    let frame = envelope payload total
    reset ()
    poke commandVa frame
    readback total 64
    check (call () = 0L && peek outputVa 64 = pattern 64) (name + ": refused")
    for at in 16 + payload .. total - 1 do
        for value in [1uy; 0x80uy; 0xA5uy] do
            let name = sprintf "%s, byte %d = %d" name at value
            refuse failedCall 0 name (fun () ->
                poke commandVa (Array.updateAt at value frame)
                readback total 64)
            // The lane still serves a good frame.
            poke commandVa frame
            readback total 64
            check (lane.Open && call () = 0L && submitted = 1) (name + ": cost the lane")

// The result: its kind, exact length and lack of an extent.
let answer name reply = refuse failedCall 1 ("result " + name) (fun () -> lane.Answer <- reply)
answer "failed" (answering Render.failed [||] 0 0)
answer "without output" (answering Render.completed [||] 0 0)
answer "an image" (answering Render.image (pattern 64) 0 0)
answer "short" (answering Render.readback (pattern 60) 0 0)
answer "long" (answering Render.readback (pattern 68) 0 0)
answer "framed pixels" (answering Render.readback (pattern 64) 4 4)
answer "half an extent" (answering Render.readback (pattern 64) 0 4)
answer "never" (fun _ -> None)
check (not lane.Open) "a silent worker kept its lane"

// What changes while the worker runs is seen before the first byte is written.
let during name change =
    refuse failedCall 1 ("during the batch, " + name) (fun () ->
        stop 0x71000006L hwnd commandVa (lengths 128 262144) outputVa
        lane.Answer <- fun commands ->
            change ()
            answering Render.readback (pattern 262144) 0 0 commands)
during "the last page became read-only" (fun () -> protect child (0x8100000000L + 64L * 4096L) readOnly)
during "the child exited" (fun () -> exited.[1] <- token)
during "another root became active" (fun () -> UmSection.root <- engine)
during "the delegation changed" (fun () ->
    spaces.[1] <- Some { Token = token; Tables = child; Delegation = delegation + 1L })
during "the last chunk was lost" (fun () -> lostChunk <- 63)

// Plain submissions, straight after a readback, with that readback's R9.
let plain name reply frames =
    reset ()
    readback 128 64
    check (call () = 0L) (name + ": readback before it")
    check (kRd64 renderPage 48<bytes> = outputVa && kRd64 renderPage 64<bytes> = 64L) (name + ": nothing was staged")
    let before = outputPages ()
    let held = liveBuffers ()
    lane.Answer <- reply
    // Grants and a presented texture are its own business.
    poke commandVa (words [0x31444e52; 100; 1; 5])
    stop 0x71000002L hwnd commandVa 128L outputVa
    check (call () = 0L) (name + ": refused")
    check (kRd64 renderPage 48<bytes> = 0L && kRd64 renderPage 64<bytes> = 0L) (name + ": stale output staged")
    check (outputPages () = before && shown = frames && liveBuffers () = held) (name + ": wrong effect")
plain "plain frame" (answering Render.readback (pattern (32 * 16 * 4)) 32 16) 1
plain "plain image" (answering Render.image (pattern 4) 0 0) 1
plain "plain submission without a frame" (answering Render.completed [||] 0 0) 0
// A generic readback is still no frame, and lengths in R8's high half no output.
refuse failedCall 1 "generic result of a plain submission" (fun () -> stop 0x71000002L hwnd commandVa 128L outputVa)
refuse badArgument 0 "output length in a plain submission" (fun () -> stop 0x71000002L hwnd commandVa (lengths 128 64) outputVa)
printfn "PASS: readback publishes exact bytes or none; ownership, ranges, envelopes, results and stale registers"
