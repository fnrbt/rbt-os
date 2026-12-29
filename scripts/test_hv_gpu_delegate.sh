#!/usr/bin/env bash
# Replay captured guest windows through the real virgl delegate and queue DMA code to one
# real renderer in a separate process, without a VM. The arguments after GPU_ROOT go to
# the worker's dotnet fsi only.
set -euo pipefail
if [ $# -lt 1 ] || [ ! -f "$1/tests/VirglWorkerHost.fsx" ]; then
    echo "usage: VIRGL_REQUIRE_RENDERER=<accelerator> bash $0 <GPU_ROOT> [worker FSI arguments]" >&2
    echo "GPU_ROOT must hold tests/VirglWorkerHost.fsx" >&2
    exit 2
fi
case "${VIRGL_REQUIRE_RENDERER:-}" in
    *[![:space:]]*) ;;
    *) echo "VIRGL_REQUIRE_RENDERER must name the accelerator" >&2; exit 2 ;;
esac
case "${VIRGL_REQUIRE_RENDERER,,}" in
    *llvmpipe*|*softpipe*|*swrast*|*swiftshader*|*lavapipe*|*software*)
        echo "VIRGL_REQUIRE_RENDERER names a software renderer: $VIRGL_REQUIRE_RENDERER" >&2; exit 2 ;;
esac
export VIRGL_REQUIRE_RENDERER
gpu_root=$(cd "$1" && pwd)
shift
cd "$(dirname "$0")/.."
source scripts/hv_gpu_fixture.sh
testfile=$(mktemp --suffix=.fsx)
trap 'rm -f "$testfile"' EXIT
{
hv_gpu_fixture
cat <<'FS'
open System
open System.IO
open System.Text.Json

// ---- Captured windows ----
type GuestOp =
    | Create of id: uint32 * words: uint32[]
    | Put of id: uint32 * stride: uint32 * layer: uint32 * region: (int * int * int * int * int * int) * data: byte[]
    | Submit of stream: byte[]
type Capture = { Rgba: byte[]; Ops: GuestOp list }

let gpuRoot = fsi.CommandLineArgs.[1]
let workerArgs = fsi.CommandLineArgs.[2..]
let target = 1u
let width, height = 32, 24
let shapeKeys =
    "target format bind width height depth array_size last_level nr_samples flags".Split(' ')
let load (name: string) : Capture =
    use doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(gpuRoot, "tests", "virgl-input", name)))
    let root = doc.RootElement
    let number (e: JsonElement) (key: string) : uint32 = e.GetProperty(key).GetUInt32()
    let hex (e: JsonElement) (key: string) : byte[] =
        let text : string = e.GetProperty(key).GetString()
        Convert.FromHexString text
    check (number root "width" = uint32 width && number root "height" = uint32 height && number root "target" = target)
        (name + ": unexpected geometry or target")
    let ops =
        [ for e in root.GetProperty("events").EnumerateArray() do
            match e.GetProperty("op").GetString() with
            | "create" ->
                // The order of the capture's fields here is the order on the wire.
                let words = shapeKeys |> Array.map (number e)
                let id = number e "handle"
                check (id >= 1u && id <= 4u && words.[5] = 1u && words.[6] = 1u && words.[7] = 0u)
                    (sprintf "%s: resource %d does not fit this test" name id)
                yield Create (id, words)
            | "put" ->
                check (number e "level" = 0u && number e "z" = 0u && number e "depth" = 1u) (name + ": put is not one 2D level")
                let at key = int (number e key)
                yield Put (number e "handle", number e "stride", number e "layer_stride",
                           (at "x", at "y", 0, at "width", at "height", 1), hex e "data")
            | "submit" -> yield Submit (hex e "data")
            | other -> failwithf "%s: unknown event %s" name other ]
    let rgba = hex root "rgba"
    check (rgba.Length = width * height * 4) (name + ": wrong image size")
    { Rgba = rgba; Ops = ops }
let window, windowAlt = load "window.json", load "window-alt.json"
check (window.Rgba <> windowAlt.Rgba) "the captures expect the same image"

// ---- Guest backing: 1789 + 1212 + 977 = 3978 odd-aligned bytes for each resource ----
// Each resource has a page of its own. The last entries share one page.
let tailPage = 0x7A5C90L
let headPage (id: uint32) = 0x7A5C10L + int64 id * 0x10L
let ownRam = [| 5; 1; 7; 3 |]
let mapTail () = table.[tailPage] <- struct (6, 3)
mapTail ()
for id in 1u .. 4u do table.[headPage id] <- struct (ownRam.[int id - 1], 3)
let entries (id: uint32) : (int64 * uint32) list =
    let head = headPage id <<< 12
    [ head + 0x805L, 1789u; head + 0x21L, 1212u; (tailPage <<< 12) + int64 (id - 1u) * 1000L + 11L, 977u ]
let cells : int[][] =
    [| for id in 1u .. 4u ->
        [| for address, length in entries id do
            for i in 0L .. int64 length - 1L do
                let struct (page, _) = table.[(address + i) >>> 12]
                yield guestBase + page * pageSize + int ((address + i) &&& 4095L) |] |]
let guestAddresses =
    [ for id in 1u .. 4u do
        for address, _ in entries id -> Convert.ToHexString(BitConverter.GetBytes(address: int64)) ]
let wipe () = System.Array.Fill(ram, 0xC3uy, guestBase, guestPages * pageSize)
// Small transfers cross from the second entry into the shared page, inside a pixel.
let offsetFor size = if size > 1900 then 37 else 3002 - size / 2

// ---- The one worker process ----
let startInfo =
    Diagnostics.ProcessStartInfo("dotnet", UseShellExecute = false, RedirectStandardInput = true,
                                 RedirectStandardOutput = true, RedirectStandardError = true)
for arg in Array.concat [ [| "fsi" |]; workerArgs; [| "--exec"; Path.Combine(gpuRoot, "tests", "VirglWorkerHost.fsx") |] ] do
    startInfo.ArgumentList.Add arg
let worker = Diagnostics.Process.Start startInfo
let toWorker : Stream = worker.StandardInput.BaseStream
let fromWorker : Stream = worker.StandardOutput.BaseStream
// Drained all the time, so that the worker never blocks on it.
let diagnostics : Threading.Tasks.Task<string> = worker.StandardError.ReadToEndAsync()
let maxFrame = 16 * 1024 * 1024
// The whole script has 90 s. The last 10 of them are kept for reporting a failure.
let now () : int64 = Environment.TickCount64
let finish =
    let age = DateTime.Now - Diagnostics.Process.GetCurrentProcess().StartTime
    now () + 80000L - int64 age.TotalMilliseconds
// The first reply also waits for the worker's compilation.
let mutable patience = 30000L
let mutable deadline = 0L
let startWaiting () = deadline <- min (now () + patience) finish
let timeLeft () : int = int (max 0L (deadline - now ()))
let await (what: string) (task: Threading.Tasks.Task) =
    if not (task.Wait(timeLeft (): int)) then failwithf "worker %s missed its deadline" what
let readExact (count: int) : byte[] =
    let b = Array.zeroCreate<byte> count
    let mutable at = 0
    while at < count do
        let step : Threading.Tasks.Task<int> = fromWorker.ReadAsync(b, at, count - at)
        await "reply" (step :> Threading.Tasks.Task)
        if step.Result = 0 then failwithf "the worker closed its output after %d of %d bytes" at count
        at <- at + step.Result
    b
// On the pipe a uint32 counts the message bytes which follow it.
let roundTrip (message: byte[]) : byte[] =
    check (message.Length >= 32 && message.Length <= maxFrame - 4) "request size out of bounds"
    let frame = Array.append (BitConverter.GetBytes(uint32 message.Length)) message
    startWaiting ()
    await "request" (toWorker.WriteAsync(frame, 0, frame.Length))
    await "request" (toWorker.FlushAsync())
    let size = u32 (readExact 4) 0
    check (size >= 36u && size <= uint32 (maxFrame - 4)) (sprintf "worker reply claims %d bytes" size)
    let reply = readExact (int size)
    patience <- 10000L
    for i in 0 .. 6 do
        check (u32 reply (i * 4) = u32 message (i * 4)) (sprintf "the worker did not echo header word %d" i)
    check (u32 reply 28 = size - 32u) "worker reply has a wrong payload size"
    reply

// ---- What the worker says about itself ----
// Its GL renderer, and each image which it exported, read back from the image itself.
let rendererTag = "VirGL renderer: "
let presentLine =
    Text.RegularExpressions.Regex(@"\APRESENT lease=([0-9]+) width=([0-9]+) height=([0-9]+) rgba=([0-9a-f]*)\z")
let exports = ResizeArray<uint32 * byte[]>() // expected, in order
// Cumulative counts, printed at every close.
let countersTag = "COUNTERS "
let countersLine =
    Text.RegularExpressions.Regex(
        @"\ACOUNTERS native=([0-9]+) rnd1=([0-9]+) reads=([0-9]+) presents=([0-9]+) shaders=([0-9]+) draws=([0-9]+) leases=([0-9]+) failures=([0-9]+)\z")
let mutable closes = 0 // which the worker acknowledged
// Returns the renderer and the final counts.
let checkDiagnostics (text: string) : string * string =
    let lines = text.Split('\n') |> Array.map (fun line -> line.TrimEnd('\r'))
    let starting (tag: string) = lines |> Array.filter (fun line -> line.StartsWith(tag, StringComparison.Ordinal))
    let renderers = starting rendererTag |> Array.map (fun line -> line.Substring rendererTag.Length)
    check (renderers.Length > 0) "the worker did not name its GL renderer"
    let required = Environment.GetEnvironmentVariable "VIRGL_REQUIRE_RENDERER"
    for renderer in renderers do
        let has (part: string) = renderer.Contains(part, StringComparison.OrdinalIgnoreCase)
        check (has required) (sprintf "the worker renders on %s, not on %s" renderer required)
        for software in [ "llvmpipe"; "softpipe"; "swrast"; "swiftshader"; "lavapipe"; "software" ] do
            check (not (has software)) (sprintf "the worker renders in software: %s" renderer)
    let presented = starting "PRESENT "
    check (presented.Length = exports.Count)
        (sprintf "the worker reported %d exported images, not %d" presented.Length exports.Count)
    for i in 0 .. presented.Length - 1 do
        let m = presentLine.Match presented.[i]
        check m.Success (sprintf "export %d: malformed diagnostic" i)
        let field (n: int) : string = m.Groups.[n].Value
        let lease, image = exports.[i]
        check (field 1 = string lease) (sprintf "export %d: the image belongs to lease %s, not %d" i (field 1) lease)
        check (field 2 = string width && field 3 = string height)
            (sprintf "export %d: the image is %sx%s, not %dx%d" i (field 2) (field 3) width height)
        check (field 4 = Convert.ToHexString(image).ToLowerInvariant())
            (sprintf "export %d: the exported image differs from the captured window" i)
    let counted = starting countersTag
    check (closes > 0 && counted.Length >= closes)
        (sprintf "the worker printed %d counter lines for %d closes" counted.Length closes)
    let counts : int64[][] =
        counted |> Array.map (fun (line: string) ->
            let m = countersLine.Match line
            check m.Success (sprintf "malformed counters: %s" line)
            Array.init 8 (fun (n: int) ->
                let digits : string = m.Groups.[n + 1].Value
                Int64.Parse(digits)))
    for i in 0 .. counts.Length - 1 do
        check (counts.[i].[6] = 0L && counts.[i].[7] = 0L)
            (sprintf "leases or failures left at a close: %s" counted.[i])
    let final = counts.[counts.Length - 1]
    let finalLine : string = counted.[counted.Length - 1]
    for name, n in [ "native", 0; "rnd1", 1; "shaders", 4; "draws", 5 ] do
        check (final.[n] > 0L) (sprintf "the worker counted no %s: %s" name finalLine)
    renderers.[0], finalLine.Substring(countersTag.Length)
let showDiagnostics (text: string) =
    let lines = text.TrimEnd().Split('\n')
    for line in lines.[max 0 (lines.Length - 20) ..] do
        eprintfn "worker: %s" (if line.Length > 160 then line.Substring(0, 160) + "..." else line)

// ---- The delegate's private exchange, checked on both sides ----
type Call = { Op: uint32; Status: uint32; Stale: bool; Payload: byte[]; Result: byte[] }
let OPEN, ATTACH, WRITE, SUBMIT, READ, DETACH, CLOSE, PRESENT = 1u, 2u, 3u, 4u, 5u, 6u, 7u, 8u
let magic = 0x31574756u
let calls = ResizeArray<Call>() // of the current command
let borrowed = ResizeArray<byte[]>()
let created = Collections.Generic.Dictionary<uint32, uint32[]>()
let attached = Collections.Generic.Dictionary<uint32, uint32>()
let generations = Collections.Generic.Dictionary<uint32, uint32>()
let snapshots = Collections.Generic.Dictionary<uint32, byte[]>()
let mutable exchanges = 0
let mutable inside = false
let mutable opened = false
let mutable openCtx = 0u
let mutable epoch = 0u
let mutable nextEpoch = 0u
let mutable lastSeq = 0u
let mutable submitting : byte[] = [||]
let mutable whileWorking : uint32 -> unit = ignore
let mutable corruptOp = 0u

let texel (words: uint32[]) = if words.[0] = 0u then 1 else 4
let sizeOf id = int created.[id].[3] * int created.[id].[4] * texel created.[id]

// The transport adds the length prefix, so the delegate deals in bare messages. The
// worker gets nothing but these messages, unchanged.
let exchange (request: byte[]) : byte[] option =
    check inside "worker request outside a command"
    check (active = 0 && not locked) "queue DMA scope or IOMMU lock held across a worker exchange"
    let message : byte[] = Array.copy request
    check (message.Length >= 32 && u32 message 0 = magic) "truncated worker request or wrong magic"
    let word i = u32 message (i * 4)
    let op, seq, id, gen = word 1, word 3, word 5, word 6
    let payload : byte[] = message.[32..]
    check (word 7 = uint32 payload.Length) (sprintf "op %d: wrong payload size" op)
    let text = Convert.ToHexString message
    for address in guestAddresses do
        check (not (text.Contains(address, StringComparison.Ordinal))) (sprintf "op %d: request holds a guest address" op)

    if op = OPEN then
        check (not opened) "opened twice"
        check (word 2 = nextEpoch) (sprintf "opened epoch %d, not %d" (word 2) nextEpoch)
        check (seq = 1u) (sprintf "opened with sequence %d" seq)
        epoch <- word 2
        nextEpoch <- epoch + 1u
        openCtx <- word 4
        attached.Clear()
        generations.Clear()
    else
        check opened (sprintf "op %d without an open context" op)
        check (word 2 = epoch && word 4 = openCtx) (sprintf "op %d: wrong epoch or context" op)
        check (seq = lastSeq + 1u) (sprintf "op %d: sequence %d after %d" op seq lastSeq)
    lastSeq <- seq

    let size n = check (payload.Length = n) (sprintf "op %d: %d payload bytes, not %d" op payload.Length n)
    let current () =
        match attached.TryGetValue id with
        | true, known when known = gen -> ()
        | _ -> failwithf "op %d: resource %d generation %d is not attached" op id gen
    if op = OPEN || op = CLOSE then size 0
    elif op = ATTACH then
        let previous = match generations.TryGetValue id with | true, g -> g | _ -> 0u
        check (gen > previous) (sprintf "resource %d: generation %d after %d" id gen previous)
        check (not (attached.ContainsKey id)) (sprintf "resource %d attached twice" id)
        check (payload.Length = 40 || payload.Length = 40 + sizeOf id) (sprintf "resource %d: wrong attach size" id)
        check (Array.init 10 (fun i -> u32 payload (i * 4)) = created.[id]) (sprintf "resource %d: wrong description" id)
        generations.[id] <- gen
    elif op = WRITE then
        current ()
        check (payload.Length >= 16) "truncated write"
        let x, y, w, h = u32 payload 0, u32 payload 4, u32 payload 8, u32 payload 12
        let shape = created.[id]
        check (w > 0u && h > 0u && uint64 x + uint64 w <= uint64 shape.[3] && uint64 y + uint64 h <= uint64 shape.[4])
            "write outside its resource"
        size (16 + int w * int h * texel shape)
    elif op = SUBMIT then check (payload = submitting) "the command stream was not forwarded verbatim"
    elif op = READ || op = DETACH || op = PRESENT then
        current ()
        size 0
    else failwithf "unknown worker op %d" op

    whileWorking op
    let reply = roundTrip message
    exchanges <- exchanges + 1
    let status = u32 reply 32
    let result : byte[] = reply.[36..]
    if status = 0u then
        if op = OPEN then opened <- true
        elif op = ATTACH then
            attached.[id] <- gen
            snapshots.[id] <- payload.[40..]
        elif op = DETACH then attached.Remove id |> ignore
        elif op = CLOSE then
            opened <- false
            closes <- closes + 1
        elif op = SUBMIT then
            check (result.Length % 8 = 0) "worker submit result is not made of pairs"
            for i in 0 .. result.Length / 8 - 1 do
                match attached.TryGetValue (u32 result (i * 8)) with
                | true, known when known = u32 result (i * 8 + 4) -> ()
                | _ -> failwith "worker submit result names a stale resource"
        elif op = READ then check (result.Length = sizeOf id) "worker readback is not one tight image"
        elif op = PRESENT then
            check (result.Length = 12 && u32 result 0 <> 0u && u32 result 4 = created.[id].[3] && u32 result 8 = created.[id].[4])
                "wrong worker lease"
    let stale = corruptOp = op
    if stale then
        corruptOp <- 0u
        check (status = 0u) "the reply to corrupt was not a success"
        put32 reply 12 (seq - 1u)
    calls.Add { Op = op; Status = status; Stale = stale; Payload = payload; Result = result }
    borrowed.Add request
    borrowed.Add reply
    Some reply

// ---- Guest side ----
let ops () = [ for c in calls -> c.Op ]
let around (action: unit -> 'r) : 'r =
    calls.Clear()
    inside <- true
    let result = action ()
    inside <- false
    check (not locked && active = 0) "a command kept the DMA scope or the IOMMU lock"
    // Later results must not depend on any frame which crossed the exchange.
    for b in borrowed do System.Array.Fill(b, 0xEEuy)
    borrowed.Clear()
    result
let send (state: HvGpuVirgl.VirglState) (packet: byte[]) : uint32 =
    let r = around (fun () -> HvGpuVirgl.processControl state packet (Some (lend device)))
    check (r.Length = 24 && u32 r 4 = 1u && BitConverter.ToUInt64(r, 8) = fence && u32 r 16 = 0u) "wrong response header"
    let code = u32 r 0
    if code = OK then
        for c in calls do
            check (c.Status = 0u && not c.Stale) (sprintf "fence acknowledged after a failed worker op %d" c.Op)
    code
let expect state code what packet =
    let got = send state packet
    check (got = code) (sprintf "%s: answered 0x%X, not 0x%X" what got code)
// Refused, with guest memory untouched.
let refused state code what packet =
    let guest = Array.copy ram
    expect state code what packet
    check (ram = guest) (what + ": changed guest memory")
let rejected state what packet =
    let guest = Array.copy ram
    let got = send state packet
    check (got >= UNSPEC && got <= BAD_PARAMETER) (sprintf "%s: answered 0x%X, not an error" what got)
    check (ram = guest) (what + ": changed guest memory")
let present state ctx id : uint32 option = around (fun () -> HvGpuVirgl.presentDelegated state ctx id)
let retire state : unit = around (fun () -> HvGpuVirgl.retireDelegated state)
let quietlyWorker what (action: unit -> unit) =
    let before = exchanges
    action ()
    check (exchanges = before) (what + ": reached the worker")
// The action must reach neither the worker nor guest memory.
let quietly what (action: unit -> unit) =
    let scopesBefore = scopes
    quietlyWorker what action
    check (scopes = scopesBefore) (what + ": reached guest memory")

let submit ctx (stream: byte[]) =
    submitting <- stream
    let b = command 0x207u (32 + stream.Length) ctx [24, uint32 stream.Length]
    stream.CopyTo(b, 32)
    b
let create3D id (words: uint32[]) =
    command 0x204u 72 0u ((24, id) :: [ for i in 0 .. 9 -> 28 + i * 4, words.[i] ])
let addResource state ctx id (words: uint32[]) =
    created.[id] <- words
    expect state OK (sprintf "create resource %d" id) (create3D id words)
    expect state OK (sprintf "back resource %d" id) (attach id (entries id))
    expect state OK (sprintf "attach resource %d" id) (attachContext ctx id)
let upload state ctx id region (stride: uint32) (layer: uint32) (data: byte[]) =
    let what = sprintf "upload to resource %d" id
    let offset = offsetFor data.Length
    let at = cells.[int id - 1]
    check (offset + data.Length <= at.Length) (what + ": does not fit the backing")
    data |> Array.iteri (fun i value -> ram.[at.[offset + i]] <- value)
    let guest = Array.copy ram
    expect state OK what (transfer TO_HOST ctx id 0 region (uint64 offset) stride layer)
    check (ram = guest) (what + ": wrote guest memory")
    // Whatever the worker sees from now on is a snapshot.
    wipe ()

let targetPitch = 144
let moveTarget op ctx = transfer op ctx target 0 (0, 0, 0, width, height, 1) 37UL (uint32 targetPitch) 0u
let download state ctx what (image: byte[]) =
    wipe ()
    let guest = Array.copy ram
    for y in 0 .. height - 1 do
        for b in 0 .. width * 4 - 1 do
            guest.[cells.[0].[37 + y * targetPitch + b]] <- image.[y * width * 4 + b]
    expect state OK what (moveTarget FROM_HOST ctx)
    check (ram = guest) (what + ": wrong pixels, padding or canaries")

// Opens a context and runs the capture. The target is left dirty on the GPU.
let replay state ctx (capture: Capture) =
    expect state OK "context" (createContext ctx)
    let mutable draws = 0
    let mutable drewTarget = false
    for op in capture.Ops do
        match op with
        | Create (id, words) -> addResource state ctx id words
        | Put (id, stride, layer, region, data) ->
            let (_, _, _, w, h, _) = region
            let row = w * texel created.[id]
            let pitch = if stride = 0u then row else int stride
            check (data.Length >= pitch * (h - 1) + row) "captured put is truncated"
            upload state ctx id region (uint32 pitch) layer data
        | Submit stream ->
            if draws = 0 then
                // A valid stream with an unknown last opcode must have no effect: the
                // valid one creates the same objects right after it.
                rejected state "unsupported submit" (submit ctx (Array.append stream [| 0xFFuy; 0uy; 0uy; 0uy |]))
                match Seq.tryLast calls with
                | Some c when c.Op = SUBMIT && c.Status = 1u -> ()
                | _ -> failwithf "unsupported submit: the worker did not refuse it with status 1 (ops %A)" (ops ())
            expect state OK "captured submit" (submit ctx stream)
            match Seq.tryLast calls with
            | Some c when c.Op = SUBMIT ->
                for i in 0 .. c.Result.Length / 8 - 1 do
                    if u32 c.Result (i * 8) = target then drewTarget <- true
            | _ -> failwithf "captured submit acknowledged without the worker (ops %A)" (ops ())
            draws <- draws + 1
    check drewTarget "the worker reported no draw to the target"

let unrefAll state = for id in 1u .. 4u do expect state OK (sprintf "unref resource %d" id) (unref id)
let destroy state ctx =
    expect state OK "destroy context" (command 0x201u 24 ctx [])
    check (List.filter ((=) CLOSE) (ops ()) = [CLOSE] && not opened) "destroying the context did not close it once"
    quietly "present after the destroy" (fun () ->
        check (present state ctx target = None) "a lease outlived its context")

// The worker's image is compared at the end, when its diagnostics are complete.
let export state ctx what (expected: uint32 list) (image: byte[]) =
    let lease = present state ctx target
    check (lease.IsSome && ops () = expected) (sprintf "%s: not presented by the worker (ops %A)" what (ops ()))
    for c in calls do
        if c.Op = READ then check (c.Result = image) (what + ": wrong readback before the export")
    exports.Add((lease.Value, image))
    quietly (what + ", second present") (fun () ->
        check (present state ctx target = lease) (what + ": an unchanged target got another lease"))

let revocations = [| 0; 0 |]
let last = 1
let connect index first =
    nextEpoch <- first
    HvGpuVirgl.createDelegatedState first
        (fun request ->
            check (revocations.[index] = 0) "worker request after the revocation"
            exchange request)
        (fun () ->
            check (active = 0 && not locked) "revoked inside a DMA scope"
            revocations.[index] <- revocations.[index] + 1
            // The states share one worker, so only the last revocation ends it.
            if index = last then worker.StandardInput.Close())
// A terminal state refuses everything by itself.
let checkDead what state ctx stream =
    quietly what (fun () ->
        rejected state (what + ", download") (moveTarget FROM_HOST ctx)
        rejected state (what + ", upload") (moveTarget TO_HOST ctx)
        rejected state (what + ", submit") (submit ctx stream)
        rejected state (what + ", new context") (createContext (ctx + 1u))
        check (present state ctx target = None) (what + ": still presents"))
let firstStream (capture: Capture) = capture.Ops |> List.pick (function Submit s -> Some s | _ -> None)

let mutable finished = false
try
    let gpu = connect 0 41u

    // First window: isolation, revoked mappings, exact pixels and leases.
    replay gpu 7u window
    quietly "wrong context" (fun () ->
        refused gpu BAD_CONTEXT "submit in a wrong context" (submit 99u (firstStream window))
        refused gpu BAD_CONTEXT "download in a wrong context" (moveTarget FROM_HOST 99u)
        refused gpu BAD_CONTEXT "upload in a wrong context" (moveTarget TO_HOST 99u)
        check (present gpu 99u target = None) "presented in a wrong context"
        rejected gpu "second context" (createContext 8u))
    // The guest unmaps the last span while the worker reads the target back.
    whileWorking <- fun op -> if op = READ then table.Remove tailPage |> ignore
    wipe ()
    refused gpu BAD_PARAMETER "download racing an unmap" (moveTarget FROM_HOST 7u)
    whileWorking <- ignore
    check (calls.Exists(fun c -> c.Op = READ && c.Result = window.Rgba)) "the worker did not render the first window"
    check (not (table.ContainsKey tailPage)) "the last span was not unmapped"
    refused gpu BAD_PARAMETER "download to a revoked last span" (moveTarget FROM_HOST 7u)
    refused gpu BAD_PARAMETER "upload from a revoked last span" (moveTarget TO_HOST 7u)
    check (not (List.contains WRITE (ops ()))) "a refused upload reached the worker"
    mapTail ()
    download gpu 7u "first window" window.Rgba
    // The exported image also shows that the refused upload changed nothing.
    export gpu 7u "first window" [PRESENT] window.Rgba
    download gpu 7u "first window after presenting" window.Rgba
    // A write of the same pixels still ends the lease: only a render can be presented.
    upload gpu 7u target (0, 0, 0, width, 1, 1) 0u 0u window.Rgba.[.. width * 4 - 1]
    quietly "present after a write" (fun () ->
        check (present gpu 7u target = None) "a lease outlived a write")
    download gpu 7u "first window after a write" window.Rgba
    destroy gpu 7u
    quietly "unref without a context" (fun () -> unrefAll gpu)
    printfn "PASS: first window, split backing, padding, revoked spans, refused submit and lease reuse"

    // Second window, presented before the guest reads it.
    replay gpu 9u windowAlt
    export gpu 9u "second window" [READ; PRESENT] windowAlt.Rgba
    download gpu 9u "second window" windowAlt.Rgba
    unrefAll gpu
    destroy gpu 9u
    printfn "PASS: second window and its lease"

    // The same context and window again, in a new epoch. This render is not read
    // before a partial upload lands on pixels which only the GPU holds.
    replay gpu 9u windowAlt
    let px, py, pw, ph, pitch = 7, 2, 5, 3, 28
    let patch = Array.init (pitch * (ph - 1) + pw * 4) (fun i -> byte (i * 11 + 5))
    let tight = Array.init (pw * ph * 4) (fun i -> patch.[i / (pw * 4) * pitch + i % (pw * 4)])
    let patched = Array.copy windowAlt.Rgba
    for y in 0 .. ph - 1 do Array.blit tight (y * pw * 4) patched (((py + y) * width + px) * 4) (pw * 4)
    check (patched <> windowAlt.Rgba) "the patch changes nothing"
    upload gpu 9u target (px, py, 0, pw, ph, 1) (uint32 pitch) 0u patch
    check (ops () = [READ; WRITE]) (sprintf "partial upload to a dirty target used ops %A" (ops ()))
    check (calls.[0].Result = windowAlt.Rgba) "the worker did not render the second window"
    check (calls.[0].Result <> window.Rgba) "both windows look the same"
    check (Array.init 4 (fun i -> u32 calls.[1].Payload (i * 4)) = [| uint32 px; uint32 py; uint32 pw; uint32 ph |])
        "the worker got a wrong patch box"
    check (calls.[1].Payload.[16..] = tight) "the worker did not get the tight patch"
    quietlyWorker "download of the patched window" (fun () ->
        download gpu 9u "second window with its patch" patched)
    quietly "present after the patch" (fun () ->
        check (present gpu 9u target = None) "a patched target was presented")
    expect gpu OK "detach the patched target" (detachContext 9u target)
    check (ops () = [DETACH]) (sprintf "clean detach used ops %A" (ops ()))
    expect gpu OK "attach the patched target" (attachContext 9u target)
    check (ops () = [ATTACH] && snapshots.[target] = patched) "the worker did not get the whole patched window"

    // The same id again is a new resource without the old pixels.
    let before = generations.[2u]
    let shape = created.[2u]
    expect gpu OK "unref a texture" (unref 2u)
    check (List.contains DETACH (ops ())) "unref left the texture in the worker"
    addResource gpu 9u 2u shape
    check (generations.[2u] > before) "a reused id kept its generation"
    check (snapshots.[2u] |> Array.forall ((=) 0uy)) "a reused id kept its pixels"
    let bytes = sizeOf 2u
    let offset = offsetFor bytes
    wipe ()
    let guest = Array.copy ram
    for i in 0 .. bytes - 1 do guest.[cells.[1].[offset + i]] <- 0uy
    expect gpu OK "download the new texture"
        (transfer FROM_HOST 9u 2u 0 (0, 0, 0, int shape.[3], int shape.[4], 1) (uint64 offset) 0u 0u)
    check (ram = guest) "the new texture is not empty"
    unrefAll gpu
    check (attached.Count = 0) "unref left resources in the worker"
    quietly "present after unref" (fun () -> check (present gpu 9u target = None) "a lease outlived its resource")
    destroy gpu 9u
    printfn "PASS: reopened context, read before partial write, unref and id reuse"

    // GPU pixels survive a detach. Neither it nor the snapshot leaves a render to present.
    replay gpu 7u window
    let old = generations.[target]
    expect gpu OK "detach the dirty target" (detachContext 7u target)
    check (ops () = [READ; DETACH] && calls.[0].Result = window.Rgba) (sprintf "dirty detach used ops %A" (ops ()))
    quietly "present while detached" (fun () ->
        check (present gpu 7u target = None) "a detached target was presented")
    expect gpu OK "attach the target again" (attachContext 7u target)
    check (ops () = [ATTACH] && generations.[target] > old) "attaching again kept the generation"
    check (snapshots.[target] = window.Rgba) "attaching again lost the snapshot"
    quietly "present after attaching again" (fun () ->
        check (present gpu 7u target = None) "a snapshot was presented")
    download gpu 7u "target after attaching again" window.Rgba

    // Reset with an open context.
    check (revocations.[0] = 0) "revoked before the retirement"
    retire gpu
    check (ops () = [CLOSE] && not opened) (sprintf "retirement used ops %A" (ops ()))
    check (revocations.[0] = 1) (sprintf "%d revocations after the retirement" revocations.[0])
    checkDead "retired state" gpu 7u (firstStream window)
    quietly "second retirement" (fun () -> retire gpu)
    check (revocations.[0] = 1) "revoked twice"
    printfn "PASS: dirty detach, snapshots, generations, lease invalidation and one retirement"

    // The guest destroys the last context. The worker really closes it, but its reply
    // gets a stale sequence number. A retirement would ignore the reply to its CLOSE.
    let broken = connect last nextEpoch
    replay broken 13u windowAlt
    corruptOp <- CLOSE
    let scopesBefore = scopes
    rejected broken "destroy with a stale reply" (command 0x201u 24 13u [])
    check (scopes = scopesBefore) "destroy with a stale reply: reached guest memory"
    check (revocations.[last] = 1) "a stale reply did not revoke the worker at once"
    // The target was dirty, so its pixels came back before the one CLOSE.
    let used = ops ()
    check (corruptOp = 0u && List.last used = CLOSE && calls.[calls.Count - 1].Stale) "the last reply was not the stale CLOSE"
    check (used |> List.take (used.Length - 1) |> List.forall ((=) READ)) (sprintf "destroy with a stale reply used ops %A" used)
    check (calls.Exists(fun c -> c.Op = READ && c.Result = windowAlt.Rgba)) "the worker did not render the last window"
    check (not opened) "the worker's input closed on an open context"
    let checkBuried what =
        checkDead what broken 13u (firstStream windowAlt)
        quietly (what + ", revival") (fun () ->
            rejected broken (what + ", same context") (createContext 13u)
            rejected broken (what + ", second destroy") (command 0x201u 24 13u [])
            rejected broken (what + ", new resource") (create3D target created.[target])
            rejected broken (what + ", new backing") (attach target (entries target)))
    checkBuried "state after a stale reply"
    for _ in 1 .. 2 do quietly "retirement after a stale reply" (fun () -> retire broken)
    check (revocations = [| 1; 1 |]) (sprintf "revocations are %A, not one for each state" revocations)
    checkBuried "retired state after a stale reply"
    printfn "PASS: a stale reply to a real close fails closed"

    // The revocation has closed the worker's input, with no context open.
    startWaiting ()
    let rest : Threading.Tasks.Task<int> = fromWorker.ReadAsync(Array.zeroCreate<byte> 1, 0, 1)
    await "end of output" (rest :> Threading.Tasks.Task)
    check (rest.Result = 0) "the worker wrote after its last reply"
    check (worker.WaitForExit(timeLeft (): int)) "the worker did not exit"
    check (worker.ExitCode = 0) (sprintf "the worker exited with code %d" worker.ExitCode)
    await "diagnostics" (diagnostics :> Threading.Tasks.Task)
    let renderer, counters = checkDiagnostics diagnostics.Result
    check (uint32 closes = nextEpoch - 41u) (sprintf "%d closes for %d contexts" closes (nextEpoch - 41u))
    finished <- true
    printfn "PASS: %s: %d contexts, %d exchanges, %d exported images match, clean exit; %s"
        renderer (nextEpoch - 41u) exchanges exports.Count counters
finally
    if not finished then
        try
            if not worker.HasExited then
                worker.Kill(true)
                worker.WaitForExit(3000: int) |> ignore
            if diagnostics.Wait(3000: int) then showDiagnostics diagnostics.Result
        with error -> eprintfn "could not stop the worker: %s" error.Message
    worker.Dispose()
FS
} > "$testfile"
timeout -k 5 90 dotnet fsi --exec "$testfile" "$gpu_root" "$@"
