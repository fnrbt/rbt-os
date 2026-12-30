#!/usr/bin/env bash
# Replay captured guest windows through the real virgl delegate and queue DMA code to one
# real renderer in a separate process, without a VM. The arguments after GPU_ROOT go to
# the worker's dotnet fsi only. VIRGL_TEST_PROFILE is the decimal worker profile to test, 0
# by default. It only exists here: the device takes the profile from its worker port.
set -euo pipefail
if [ $# -lt 1 ] || [ ! -f "$1/tests/VirglWorkerHost.fsx" ]; then
    echo "usage: VIRGL_REQUIRE_RENDERER=<accelerator> [VIRGL_TEST_PROFILE=<decimal>] bash $0 <GPU_ROOT> [worker FSI arguments]" >&2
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
let testProfile : int =
    let text = Environment.GetEnvironmentVariable "VIRGL_TEST_PROFILE"
    if String.IsNullOrEmpty text then 0
    else
        check (text.Length <= 9 && text |> Seq.forall (fun c -> c >= '0' && c <= '9'))
            (sprintf "VIRGL_TEST_PROFILE is not a decimal profile: %s" text)
        Int32.Parse text
check (HvGpuVirgl.isValidWorkerProfile testProfile) (sprintf "VIRGL_TEST_PROFILE %d is not a valid worker profile" testProfile)
// The device's own policy decides whether the captures with advanced shaders are replayed.
let advanced = HvGpuVirgl.supportsShaderProfile testProfile
let target = 1u
let width, height = 32, 24
let shapeKeys =
    "target format bind width height depth array_size last_level nr_samples flags".Split(' ')
let number (e: JsonElement) (key: string) : uint32 = e.GetProperty(key).GetUInt32()
let hex (e: JsonElement) (key: string) : byte[] =
    let text : string = e.GetProperty(key).GetString()
    Convert.FromHexString text
// The events which every kind of capture has. None: some other event.
let decodeOp (name: string) (maxId: uint32) (e: JsonElement) : GuestOp option =
    match e.GetProperty("op").GetString() with
    | "create" ->
        // The order of the capture's fields here is the order on the wire.
        let words = shapeKeys |> Array.map (number e)
        let id = number e "handle"
        check (id >= 1u && id <= maxId && words.[5] = 1u && words.[6] = 1u && words.[7] = 0u)
            (sprintf "%s: resource %d does not fit this test" name id)
        Some (Create (id, words))
    | "put" ->
        check (number e "level" = 0u && number e "z" = 0u && number e "depth" = 1u) (name + ": put is not one 2D level")
        let at key = int (number e key)
        Some (Put (number e "handle", number e "stride", number e "layer_stride",
                   (at "x", at "y", 0, at "width", at "height", 1), hex e "data"))
    | "submit" -> Some (Submit (hex e "data"))
    | _ -> None
// The same operation with its size, but not its uploaded bytes or its stream.
let withoutBytes (op: GuestOp) : GuestOp =
    match op with
    | Put (id, stride, layer, region, data) -> Put (id, stride, layer, region, Array.zeroCreate<byte> data.Length)
    | Submit _ -> Submit [||]
    | Create _ -> op
let loadUpTo (maxId: uint32) (name: string) : Capture =
    use doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(gpuRoot, "tests", "virgl-input", name)))
    let root = doc.RootElement
    check (number root "width" = uint32 width && number root "height" = uint32 height && number root "target" = target)
        (name + ": unexpected geometry or target")
    let ops =
        [ for e in root.GetProperty("events").EnumerateArray() do
            match decodeOp name maxId e with
            | Some op -> yield op
            | None -> failwithf "%s: unknown event %s" name (e.GetProperty("op").GetString()) ]
    let rgba = hex root "rgba"
    check (rgba.Length = width * height * 4) (name + ": wrong image size")
    { Rgba = rgba; Ops = ops }
let load (name: string) : Capture = loadUpTo 4u name
let window,windowAlt = load "window.json", load "window-alt.json"
check (window.Rgba <> windowAlt.Rgba) "the captures expect the same image"

// ---- Guest backing: 1789 + 1212 + 977 = 3978 odd-aligned bytes for each resource ----
// Each resource has a page of its own. The last entries share one page.
let tailPage = 0x7A5C90L
let headPage (id: uint32) = 0x7A5C10L + int64 id * 0x10L
let ownRam = [| 5; 1; 7; 3 |]
let mapTail () = table.[tailPage] <- struct (6, 3)
mapTail ()
for id in 1u .. 4u do table.[headPage id] <- struct (ownRam.[int id - 1], 3)
// Only advanced captures have resources 5 to 18, all of them small. Each one has a single
// odd-aligned entry of 192 bytes in its own 256 bytes of RAM page 4, which nothing else uses.
let backedIds = if advanced then 18u else 4u
let smallPage = 0x7A5CB0L
let smallBytes = 192
if advanced then table.[smallPage] <- struct (4, 3)
let entries (id: uint32) : (int64 * uint32) list =
    if id > 4u then
        check (id <= backedIds) (sprintf "resource %d has no backing in this test" id)
        [ (smallPage <<< 12) + int64 (id - 5u) * 256L + 21L, uint32 smallBytes ]
    else
        let head = headPage id <<< 12
        [ head + 0x805L, 1789u; head + 0x21L, 1212u; (tailPage <<< 12) + int64 (id - 1u) * 1000L + 11L, 977u ]
let cells : int[][] =
    [| for id in 1u .. backedIds ->
        [| for address, length in entries id do
            for i in 0L .. int64 length - 1L do
                let struct (page, _) = table.[(address + i) >>> 12]
                yield guestBase + page * pageSize + int ((address + i) &&& 4095L) |] |]
if advanced then
    let all = Array.concat cells
    check ((Array.distinct all).Length = all.Length) "two resources share guest RAM"
let guestAddresses =
    [ for id in 1u .. backedIds do
        for address, _ in entries id -> Convert.ToHexString(BitConverter.GetBytes(address: int64)) ]
let wipe () = System.Array.Fill(ram, 0xC3uy, guestBase, guestPages * pageSize)
// Small transfers cross from the second entry into the shared page, inside a pixel.
let offsetFor size = if size > 1900 then 37 else 3002 - size / 2
// In the middle of a small backing. upload checks that the data fits.
let smallOffsetFor size = (smallBytes - size) / 2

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
// Cumulative counts, printed at least at the last close of every epoch.
let countersTag = "COUNTERS "
let countersLine =
    Text.RegularExpressions.Regex(
        @"\ACOUNTERS native=([0-9]+) rnd1=([0-9]+) reads=([0-9]+) presents=([0-9]+) shaders=([0-9]+) draws=([0-9]+) leases=([0-9]+) failures=([0-9]+)\z")
// Cumulative too: successful IMPORTs, and what they added to the native and RND1 counts.
let importsTag = "IMPORTS "
let importsLine =
    Text.RegularExpressions.Regex(@"\AIMPORTS ok=([0-9]+) rnd1_delta=(-?[0-9]+) native_delta=(-?[0-9]+)\z")
let mutable imports = 0 // acknowledged IMPORTs
let mutable closes = 0 // epochs which the worker ended: acknowledged closes of a last context
let mutable earlyCloses = 0 // acknowledged closes which left another context open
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
        check (counts.[i].[7] = 0L) (sprintf "failures left at a close: %s" counted.[i])
    // Only a close which leaves another context open may leave a lease.
    let leased = counts |> Array.filter (fun (c: int64[]) -> c.[6] <> 0L)
    check (leased.Length <= earlyCloses && counts.Length - leased.Length >= closes)
        (sprintf "%d of %d counter lines hold leases, after %d epochs and %d earlier closes"
            leased.Length counts.Length closes earlyCloses)
    let final = counts.[counts.Length - 1]
    let finalLine : string = counted.[counted.Length - 1]
    check (final.[6] = 0L) (sprintf "leases left at the last close: %s" finalLine)
    for name, n in [ "native", 0; "rnd1", 1; "shaders", 4; "draws", 5 ] do
        check (final.[n] > 0L) (sprintf "the worker counted no %s: %s" name finalLine)
    // The worker measures this itself: an import neither allocates nor renders.
    let imported = starting importsTag
    check (imports > 0 && imported.Length > 0) (sprintf "the worker did not measure its %d imports" imports)
    for line in imported do
        let m = importsLine.Match line
        check m.Success (sprintf "malformed import counts: %s" line)
        check (m.Groups.[2].Value = "0" && m.Groups.[3].Value = "0") (sprintf "an import did native work: %s" line)
    let lastImports : string = imported.[imported.Length - 1]
    check (lastImports = sprintf "IMPORTS ok=%d rnd1_delta=0 native_delta=0" imports)
        (sprintf "the worker counted other imports than the %d acknowledged: %s" imports lastImports)
    renderers.[0], finalLine.Substring(countersTag.Length) + "; " + lastImports
let showDiagnostics (text: string) =
    let lines = text.TrimEnd().Split('\n')
    for line in lines.[max 0 (lines.Length - 20) ..] do
        eprintfn "worker: %s" (if line.Length > 160 then line.Substring(0, 160) + "..." else line)

// ---- The delegate's private exchange, checked on both sides ----
type Call =
    { Op: uint32; Ctx: uint32; Id: uint32; Gen: uint32; Status: uint32; Stale: bool; Payload: byte[]; Result: byte[] }
let OPEN, ATTACH, WRITE, SUBMIT, READ, DETACH, CLOSE, PRESENT = 1u, 2u, 3u, 4u, 5u, 6u, 7u, 8u
let IMPORT = 9u
let opNames = [| "?"; "OPEN"; "ATTACH"; "WRITE"; "SUBMIT"; "READ"; "DETACH"; "CLOSE"; "PRESENT"; "IMPORT" |]
let magic = 0x31574756u
let calls = ResizeArray<Call>() // of the current command
let borrowed = ResizeArray<byte[]>()
let created = Collections.Generic.Dictionary<uint32, uint32[]>()
// The worker's one store: resource -> generation, while any context is bound to it.
let attached = Collections.Generic.Dictionary<uint32, uint32>()
let bindings = Collections.Generic.HashSet<struct (uint32 * uint32)>() // worker context, resource
let live = Collections.Generic.HashSet<uint32>() // open worker contexts
let workerNames = Collections.Generic.Dictionary<uint32, uint32>() // guest context -> worker context
let generations = Collections.Generic.Dictionary<uint32, uint32>()
let snapshots = Collections.Generic.Dictionary<uint32, byte[]>()
// The last requests, for reporting a failure.
let trace = Collections.Generic.Queue<string>()
let mutable exchanges = 0
let mutable contexts = 0
let mutable inside = false
let mutable asked = struct (0u, 0u) // the guest's current command and its context
let mutable lastCtx = 0u
let mutable epoch = 0u
let mutable nextEpoch = 0u
let mutable lastSeq = 0u
let mutable submitting : byte[] = [||]
let mutable whileWorking : uint32 -> unit = ignore
let mutable corruptOp = 0u

let texel (words: uint32[]) = if words.[0] = 0u then 1 else 4
let sizeOf id = int created.[id].[3] * int created.[id].[4] * texel created.[id]
let isBound (ctx: uint32) (id: uint32) = bindings.Contains(struct (ctx, id))
// Drops one binding. The storage goes with the last one.
let unbind (ctx: uint32) (id: uint32) =
    bindings.Remove(struct (ctx, id)) |> ignore
    if not (bindings |> Seq.exists (fun (struct (_, other)) -> other = id)) then attached.Remove id |> ignore

// The transport adds the length prefix, so the delegate deals in bare messages. The
// worker gets nothing but these messages, unchanged.
let exchange (request: byte[]) : byte[] option =
    check inside "worker request outside a command"
    check (active = 0 && not locked) "queue DMA scope or IOMMU lock held across a worker exchange"
    let message : byte[] = Array.copy request
    check (message.Length >= 32 && u32 message 0 = magic) "truncated worker request or wrong magic"
    let word i = u32 message (i * 4)
    let op, seq, ctx, id, gen = word 1, word 3, word 4, word 5, word 6
    let payload : byte[] = message.[32..]
    if trace.Count = 16 then trace.Dequeue() |> ignore
    trace.Enqueue(
        sprintf "%s epoch=%d seq=%d ctx=%d resource=%d generation=%d payload=%d"
            (if op < uint32 opNames.Length then opNames.[int op] else string op) (word 2) seq ctx id gen payload.Length)
    check (word 7 = uint32 payload.Length) (sprintf "op %d: wrong payload size" op)
    let text = Convert.ToHexString message
    for address in guestAddresses do
        check (not (text.Contains(address, StringComparison.Ordinal))) (sprintf "op %d: request holds a guest address" op)

    // One sequence runs through all contexts of an epoch, further OPENs included.
    let struct (asking, guest) = asked
    if op = OPEN && live.Count = 0 then
        check (word 2 = nextEpoch) (sprintf "opened epoch %d, not %d" (word 2) nextEpoch)
        check (seq = 1u && ctx = 1u) (sprintf "opened an epoch with sequence %d and context %d" seq ctx)
        epoch <- word 2
        nextEpoch <- epoch + 1u
        lastCtx <- 0u
        attached.Clear()
        bindings.Clear()
        workerNames.Clear()
        generations.Clear()
    else
        check (live.Count > 0) (sprintf "op %d without an open context" op)
        check (word 2 = epoch) (sprintf "op %d: epoch %d, not %d" op (word 2) epoch)
        check (seq = lastSeq + 1u) (sprintf "op %d: sequence %d after %d" op seq lastSeq)
    lastSeq <- seq
    if op = OPEN then
        check (ctx > lastCtx) (sprintf "opened context %d after %d" ctx lastCtx)
        check (asking = 0x200u && not (workerNames.ContainsKey guest))
            (sprintf "guest command 0x%X of context %d opened a worker context" asking guest)
        lastCtx <- ctx
    else
        check (live.Contains ctx) (sprintf "op %d: context %d is not open" op ctx)
        // A command acts through its own context. Any bound context may read back.
        if asking >= 0x201u && asking <= 0x207u && asking <> 0x204u && op <> READ then
            match workerNames.TryGetValue guest with
            | true, name when name = ctx -> ()
            | _ -> failwithf "op %d: guest context %d acted through worker context %d" op guest ctx

    let size n = check (payload.Length = n) (sprintf "op %d: %d payload bytes, not %d" op payload.Length n)
    // Depth lives in the worker alone: it is described once, and later only dropped.
    match created.TryGetValue id with
    | true, words when words.[1] = 20u ->
        check ((op = ATTACH && payload.Length = 40) || op = DETACH)
            (sprintf "op %d with %d payload bytes names depth resource %d" op payload.Length id)
    | _ -> ()
    let stored () =
        match attached.TryGetValue id with
        | true, known when known = gen -> ()
        | _ -> failwithf "op %d: resource %d generation %d is not attached" op id gen
    let current () =
        stored ()
        check (isBound ctx id) (sprintf "op %d: resource %d is not bound to context %d" op id ctx)
    if op = OPEN || op = CLOSE then
        size 0
        check (id = 0u && gen = 0u) (sprintf "op %d names a resource" op)
    elif op = IMPORT then
        // Neither a description nor pixels: the storage is the one already there.
        stored ()
        size 0
        check (not (isBound ctx id)) (sprintf "resource %d imported twice by context %d" id ctx)
    elif op = ATTACH then
        let previous = if generations.Count = 0 then 0u else Seq.max generations.Values
        check (gen > previous) (sprintf "resource %d: generation %d after %d" id gen previous)
        check (not (attached.ContainsKey id)) (sprintf "resource %d attached twice, not imported" id)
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
        if op = OPEN then
            live.Add ctx |> ignore
            workerNames.[guest] <- ctx
            contexts <- contexts + 1
        elif op = ATTACH then
            attached.[id] <- gen
            bindings.Add(struct (ctx, id)) |> ignore
            snapshots.[id] <- payload.[40..]
        elif op = IMPORT then
            bindings.Add(struct (ctx, id)) |> ignore
            imports <- imports + 1
        elif op = DETACH then unbind ctx id
        elif op = CLOSE then
            let mine = bindings |> Seq.filter (fun (struct (owner, _)) -> owner = ctx) |> Seq.toArray
            for struct (_, held) in mine do unbind ctx held
            let names = workerNames |> Seq.filter (fun pair -> pair.Value = ctx) |> Seq.map (fun pair -> pair.Key) |> Seq.toArray
            for name in names do workerNames.Remove name |> ignore
            live.Remove ctx |> ignore
            if live.Count = 0 then closes <- closes + 1 else earlyCloses <- earlyCloses + 1
        elif op = SUBMIT then
            check (result.Length % 8 = 0) "worker submit result is not made of pairs"
            for i in 0 .. result.Length / 8 - 1 do
                let drawn = u32 result (i * 8)
                match attached.TryGetValue drawn with
                | true, known when known = u32 result (i * 8 + 4) && isBound ctx drawn -> ()
                | _ -> failwithf "worker submit result names resource %d, stale or not bound to context %d" drawn ctx
        elif op = READ then check (result.Length = sizeOf id) "worker readback is not one tight image"
        elif op = PRESENT then
            check (result.Length = 12 && u32 result 0 <> 0u && u32 result 4 = created.[id].[3] && u32 result 8 = created.[id].[4])
                "wrong worker lease"
    let stale = corruptOp = op
    if stale then
        corruptOp <- 0u
        check (status = 0u) "the reply to corrupt was not a success"
        put32 reply 12 (seq - 1u)
    calls.Add { Op = op; Ctx = ctx; Id = id; Gen = gen; Status = status; Stale = stale; Payload = payload; Result = result }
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
    asked <- struct (0u, 0u)
    check (not locked && active = 0) "a command kept the DMA scope or the IOMMU lock"
    // Later results must not depend on any frame which crossed the exchange.
    for b in borrowed do System.Array.Fill(b, 0xEEuy)
    borrowed.Clear()
    result
// Any response, errors included, echoes the fence and context of a fenced request only.
let ask (state: HvGpuVirgl.VirglState) (packet: byte[]) : byte[] =
    let fenced = u32 packet 4 &&& 1u
    let id = if fenced = 0u then 0UL else BitConverter.ToUInt64(packet, 8)
    let ctx = if fenced = 0u then 0u else u32 packet 16
    asked <- struct (u32 packet 0, u32 packet 16)
    let r = around (fun () -> HvGpuVirgl.processControl state packet (Some (lend device)))
    check (r.Length >= 24 && u32 r 4 = fenced && BitConverter.ToUInt64(r, 8) = id && u32 r 16 = ctx && u32 r 20 = 0u)
        "wrong response header"
    r
let send (state: HvGpuVirgl.VirglState) (packet: byte[]) : uint32 =
    let r = ask state packet
    check (r.Length = 24) "wrong response size"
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
let AB24, XB24, AR24, XR24 = 0x34324241u, 0x34324258u, 0x34325241u, 0x34325258u
let query state id w h fourcc : uint32 option = around (fun () -> HvGpuVirgl.exportGeneration state id w h fourcc)
let lease state id w h fourcc generation : uint32 option =
    around (fun () -> HvGpuVirgl.exportLease state id w h fourcc generation)
let lastGeneration id = match generations.TryGetValue id with | true, g -> g | _ -> 1u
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
// The target cannot even be named, and its last generation gives no lease.
let unavailable state what =
    quietly what (fun () ->
        for fourcc in [ AB24; AR24 ] do
            check (query state target width height fourcc = None) (what + ": the target still has a generation")
            check (lease state target width height fourcc (lastGeneration target) = None) (what + ": the target was leased"))
// The target is attached, but holds no render to lease.
let unrendered state what =
    quietly what (fun () ->
        let generation = generations.[target]
        check (query state target width height AB24 = Some generation) (what + ": wrong generation")
        check (lease state target width height AB24 generation = None) (what + ": the target was leased"))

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
    let offset = if id > 4u then smallOffsetFor data.Length else offsetFor data.Length
    let at = cells.[int id - 1]
    check (offset >= 0 && offset + data.Length <= at.Length) (what + ": does not fit the backing")
    data |> Array.iteri (fun i value -> ram.[at.[offset + i]] <- value)
    let guest = Array.copy ram
    expect state OK what (transfer TO_HOST ctx id 0 region (uint64 offset) stride layer)
    check (ram = guest) (what + ": wrote guest memory")
    // Whatever the worker sees from now on is a snapshot.
    wipe ()

let targetPitch = 144
let moveTarget op ctx = transfer op ctx target 0 (0, 0, 0, width, height, 1) 37UL (uint32 targetPitch) 0u
// Reads one box back to the guest, and compares all of guest memory with the tight image.
let downloadBox state ctx what (id: uint32) (region: int * int * int * int * int * int) (stride: uint32) (layer: uint32) (image: byte[]) =
    let (_, _, _, w, h, _) = region
    check (image.Length = w * h * 4) (what + ": the expected image has another size")
    wipe ()
    let guest = Array.copy ram
    for y in 0 .. h - 1 do
        for b in 0 .. w * 4 - 1 do
            guest.[cells.[int id - 1].[37 + y * int stride + b]] <- image.[y * w * 4 + b]
    expect state OK what (transfer FROM_HOST ctx id 0 region 37UL stride layer)
    check (ram = guest) (what + ": wrong pixels, padding or canaries")
let download state ctx what (image: byte[]) =
    downloadBox state ctx what target (0, 0, 0, width, height, 1) (uint32 targetPitch) 0u image

// One captured upload. With exact, the worker must get exactly its bytes, which have one row.
let putCaptured exact state ctx (id: uint32) (stride: uint32) (layer: uint32) (region: int * int * int * int * int * int) (data: byte[]) =
    let (_, _, _, w, h, _) = region
    let row = w * texel created.[id]
    let pitch = if stride = 0u then row else int stride
    check (data.Length >= pitch * (h - 1) + row) "captured put is truncated"
    upload state ctx id region (uint32 pitch) layer data
    if exact then
        check (ops () = [WRITE] && calls.[0].Id = id && calls.[0].Payload.[16..] = data.[.. row - 1])
            (sprintf "resource %d: the worker did not get the captured bytes" id)
// One captured stream. Returns the resources which the worker reports as drawn to.
let submitCaptured state ctx (stream: byte[]) : uint32 list =
    expect state OK "captured submit" (submit ctx stream)
    match Seq.tryLast calls with
    | Some c when c.Op = SUBMIT -> [ for i in 0 .. c.Result.Length / 8 - 1 -> u32 c.Result (i * 8) ]
    | _ -> failwithf "captured submit acknowledged without the worker (ops %A)" (ops ())

// Runs the capture in an open context. The target is left dirty on the GPU. The worker must
// get the exact bytes of each buffer upload; with everyUpload, which is only for captures
// whose uploads all have one row, those of each texture upload too.
let drawWith everyUpload state ctx (provide: uint32 -> uint32[] -> unit) (capture: Capture) =
    let mutable draws = 0
    let mutable drewTarget = false
    for op in capture.Ops do
        match op with
        | Create (id, words) -> provide id words
        | Put (id, stride, layer, region, data) ->
            // Vertices may change with every frame, so the worker must get exactly these.
            putCaptured (everyUpload || created.[id].[0] = 0u) state ctx id stride layer region data
        | Submit stream ->
            if draws = 0 then
                // A valid stream with an unknown last opcode must have no effect: the
                // valid one creates the same objects right after it.
                rejected state "unsupported submit" (submit ctx (Array.append stream [| 0xFFuy; 0uy; 0uy; 0uy |]))
                match Seq.tryLast calls with
                | Some c when c.Op = SUBMIT && c.Status = 1u -> ()
                | _ -> failwithf "unsupported submit: the worker did not refuse it with status 1 (ops %A)" (ops ())
            if List.contains target (submitCaptured state ctx stream) then drewTarget <- true
            draws <- draws + 1
    check drewTarget "the worker reported no draw to the target"
let draw state ctx (provide: uint32 -> uint32[] -> unit) (capture: Capture) = drawWith false state ctx provide capture
// The same in a new context with new resources.
let replay state ctx (capture: Capture) =
    expect state OK "context" (createContext ctx)
    draw state ctx (addResource state ctx) capture

let unrefAll state = for id in 1u .. 4u do expect state OK (sprintf "unref resource %d" id) (unref id)
let destroy state ctx =
    expect state OK "destroy context" (command 0x201u 24 ctx [])
    check (List.filter ((=) CLOSE) (ops ()) = [CLOSE] && live.Count = 0) "destroying the last context did not close it once"
    unavailable state "export after the destroy"

// The worker's image is compared at the end, when its diagnostics are complete.
// It is always RGBA there, whatever the target's format, which is the only fourcc to export as.
let exportAs (own: uint32) state what (image: byte[]) =
    let generation = generations.[target]
    quietly (what + ", refused exports") (fun () ->
        check (query state target width height own = Some generation) (what + ": wrong generation")
        for id, w, h, fourcc in
            [ yield! [ 0u, width, height, own; 99u, width, height, own
                       target, width + 1, height, own; target, width, height - 1, own; target, height, width, own
                       target, 0, 0, own; target, -width, -height, own ]
              for other in [ AB24; XB24; AR24; XR24; 0u; 67u; 0x41423234u ] do
                if other <> own then yield (target, width, height, other) ] do
            let case = sprintf "%s: resource %d as %dx%d 0x%X" what id w h fourcc
            check (query state id w h fourcc = None) (case + " has a generation")
            check (lease state id w h fourcc generation = None) (case + " was leased")
        for wrong in [ 0u; generation - 1u; generation + 1u; UInt32.MaxValue ] do
            check (lease state target width height own wrong = None) (sprintf "%s: leased generation %d" what wrong))
    let first = lease state target width height own generation
    // Exactly one PRESENT: the image is not read back for it.
    check (first.IsSome && ops () = [PRESENT]) (sprintf "%s: not presented by the worker (ops %A)" what (ops ()))
    exports.Add((first.Value, image))
    quietly (what + ", second export") (fun () ->
        check (query state target width height own = Some generation) (what + ": the export changed the generation")
        check (lease state target width height own generation = first) (what + ": an unchanged target got another lease"))
let export state what (image: byte[]) = exportAs AB24 state what image

// ---- What the guest may ask for ----
let checkAdmission () =
    for granted, features, expected in
        [ true, 1UL, true; true, 0x100000001UL, true; true, UInt64.MaxValue, true
          true, 0UL, false; true, 2UL, false; true, 0x100000000UL, false
          false, 0UL, false; false, 1UL, false; false, UInt64.MaxValue, false ] do
        check (HvGpuVirgl.admitWorker granted features = expected)
            (sprintf "worker admission with grant %b and features 0x%X" granted features)
// Whatever capsets the device lists, each one can be fetched.
let checkCapsets state =
    let mutable index = 0u
    let mutable more = true
    while more do
        let info = ask state (command 0x108u 32 5u [24, index])
        if u32 info 0 = 0x1102u then
            check (info.Length = 40) "wrong capset info size"
            let id, version, size = u32 info 24, u32 info 28, u32 info 32
            check (id <> 0u && size > 0u) (sprintf "capset %d is empty" index)
            let caps = ask state (command 0x109u 32 5u [24, id; 28, version])
            check (u32 caps 0 = 0x1103u && caps.Length > 24 && uint32 (caps.Length - 24) <= size)
                (sprintf "capset %d cannot be fetched as listed" index)
            check (HvGpuVirgl.capsetPayload testProfile id version = Some caps.[24..])
                (sprintf "capset %d is not the one of profile %d" index testProfile)
            index <- index + 1u
            check (index <= 64u) "the capset list does not end"
        else
            check (u32 info 0 = BAD_PARAMETER && info.Length = 24) "wrong end of the capset list"
            more <- false
    check (index > 0u) "a delegated state lists no capset"
    let unfenced = command 0x108u 32 5u [24, 0u]
    put32 unfenced 4 0u
    check (u32 (ask state unfenced) 0 = 0x1102u) "unfenced capset query refused"
    for id in [ 0u; UInt32.MaxValue ] do
        refused state BAD_PARAMETER (sprintf "capset id %d" id) (command 0x109u 32 5u [24, id; 28, 1u])
    for op in [ 0x108u; 0x109u ] do
        let flagged = command op 32 5u []
        put32 flagged 4 3u
        refused state BAD_PARAMETER "capset query with a ring flag" flagged
        let ringed = command op 32 5u []
        ringed.[20] <- 1uy
        refused state BAD_PARAMETER "capset query with a ring index" ringed
        rejected state "truncated capset query" (command op 28 5u [])
let texture format bind w h : uint32[] = [| 2u; format; bind; w; h; 1u; 1u; 0u; 0u; 0u |]
let buffer bind w : uint32[] = [| 0u; 64u; bind; w; 1u; 1u; 1u; 0u; 0u; 0u |]
let checkShapes state =
    let accept what words =
        expect state OK what (create3D 9u words)
        expect state OK (what + ", unref") (unref 9u)
    for format in [ 1u; 2u; 67u; 134u ] do
        for bind in [ 0x2u; 0x8u; 0xAu; 0x82u; 0x40002u; 0x100008u; 0x400002u; 0x54008Au ] do
            accept (sprintf "format %d bind 0x%X" format bind) (texture format bind 16u 8u)
    accept "8 MiB texture" (texture 1u 2u 2048u 1024u)
    accept "widest texture" (texture 1u 2u 4096u 512u)
    accept "tallest texture" (texture 1u 2u 512u 4096u)
    let refuse what words = refused state BAD_PARAMETER what (create3D 9u words)
    for format in [ 0u; 3u; 4u; 64u; 68u; 121u ] do
        refuse (sprintf "format %d" format) (texture format 2u 16u 8u)
    for bind in [ 0u; 0x80u; 0x40000u; 0x100000u; 0x88u; 0x40008u; 0x3u; 0x12u; 0x80002u; 0x80000002u ] do
        refuse (sprintf "bind 0x%X" bind) (texture 1u bind 16u 8u)
    // D24S8 with its own bind is a valid shape, refused only for the missing capability.
    if not (HvGpuVirgl.supportsDepth24Stencil8 testProfile) then
        refuse "unsupported D24S8 depth/stencil" (texture 20u 1u 16u 8u)
    // Malformed with or without that capability.
    for bind in [ 0u; 0x2u; 0x3u; 0x8u; 0x9u; 0xAu; 0x10u; 0x11u; 0x20u; 0x21u; 0x81u; 0x40001u; 0x80000001u ] do
        refuse (sprintf "D24S8 bind 0x%X" bind) (texture 20u bind 16u 8u)
    for format in [ 0u; 1u; 2u; 16u; 17u; 18u; 19u; 21u; 22u; 64u; 67u; 134u ] do
        refuse (sprintf "format %d as depth/stencil" format) (texture format 1u 16u 8u)
    // A buffer is a vertex buffer or Mesa's stream uploader, never both.
    let largest = 4u * 1024u * 1024u
    for bind in [ 16u; 32u ] do
        for size in [ 1u; 96u; 1048576u; largest ] do
            accept (sprintf "buffer bind %d size %d" bind size) (buffer bind size)
        for size in [ 0u; largest + 1u; UInt32.MaxValue ] do
            refuse (sprintf "buffer bind %d size %d" bind size) (buffer bind size)
        // Target, format, height, depth, layers, mip levels, samples and flags.
        for at, value in [ 0, 1u; 0, 2u; 1, 0u; 1, 20u; 1, 67u; 4, 0u; 4, 2u; 5, 2u; 6, 2u; 7, 1u; 8, 1u; 9, 1u ] do
            let words = buffer bind 96u
            words.[at] <- value
            refuse (sprintf "buffer bind %d, description word %d = %d" bind at value) words
    for bind in [ 0u; 1u; 2u; 8u; 17u; 18u; 33u; 34u; 48u; 64u; 80u; 96u; 0x80000010u; 0x80000020u ] do
        refuse (sprintf "buffer bind 0x%X" bind) (buffer bind 1048576u)
    for w, h in [ 0u, 8u; 8u, 0u; 4097u, 1u; 1u, 4097u; 2048u, 1025u; UInt32.MaxValue, 1u; 65536u, 65536u ] do
        refuse (sprintf "size %dx%d" w h) (texture 1u 2u w h)
    // Depth, layers, mip levels, samples and flags.
    for at, value in [ 5, 2u; 6, 2u; 7, 1u; 8, 1u; 8, 4u; 9, 1u ] do
        let words = texture 1u 2u 16u 8u
        words.[at] <- value
        refuse (sprintf "description word %d = %d" at value) words
    refused state BAD_RESOURCE "resource id 0" (create3D 0u (texture 1u 2u 16u 8u))
    refused state BAD_CONTEXT "context id 0" (createContext 0u)
// Each format keeps its bytes, except that an unused X byte is always 255.
let checkFormats state ctx =
    let id, w, h = 2u, 4, 3
    let bytes = w * h * 4
    expect state OK "format context" (createContext ctx)
    for format, fourcc in [ 67u, AB24; 134u, XB24; 1u, AR24; 2u, XR24 ] do
        let what = sprintf "format %d" format
        let canonical (image: byte[]) =
            if format = 2u || format = 134u then image |> Array.mapi (fun i b -> if i % 4 = 3 then 255uy else b)
            else image
        let expectImage (image: byte[]) =
            quietlyWorker (what + ", clean download") (fun () ->
                wipe ()
                let guest = Array.copy ram
                let offset = offsetFor bytes
                for i in 0 .. bytes - 1 do guest.[cells.[int id - 1].[offset + i]] <- image.[i]
                expect state OK (what + ", download") (transfer FROM_HOST ctx id 0 (0, 0, 0, w, h, 1) (uint64 offset) 0u 0u)
                check (ram = guest) (what + ": wrong pixels"))
        addResource state ctx id (texture format 10u (uint32 w) (uint32 h))
        check (snapshots.[id].Length = 0) (what + ": sent initial pixels")
        expectImage (canonical (Array.zeroCreate<byte> bytes))
        let data = Array.init bytes (fun i -> byte (i * 5 + 1))
        upload state ctx id (0, 0, 0, w, h, 1) 0u 0u data
        check (ops () = [WRITE] && calls.[0].Payload.[16..] = canonical data) (what + ": the worker got other pixels")
        expectImage (canonical data)
        quietly (what + ", export") (fun () ->
            for other in [ AB24; XB24; AR24; XR24 ] do
                let expected = if other = fourcc then Some generations.[id] else None
                check (query state id w h other = expected) (sprintf "%s: wrong answer for fourcc 0x%X" what other)
            check (lease state id w h fourcc generations.[id] = None) (what + ": leased without a render"))
        expect state OK (what + ", detach") (detachContext ctx id)
        quietly (what + ", detached") (fun () ->
            check (query state id w h fourcc = None) (what + ": a detached texture has a generation"))
        expect state OK (what + ", attach again") (attachContext ctx id)
        check (snapshots.[id] = canonical data) (what + ": wrong snapshot")
        expect state OK (what + ", unref") (unref id)
    addResource state ctx id (texture 67u 8u (uint32 w) (uint32 h))
    quietly "sampler texture" (fun () ->
        check (query state id w h AB24 = None) "a texture which cannot be rendered to has an export generation")
    expect state OK "unref the sampler texture" (unref id)
    destroy state ctx

// Exactly one worker call, for this resource.
let singleOn id what op ctx generation =
    match Seq.toList calls with
    | [c] when c.Op = op && c.Ctx = ctx && c.Id = id && c.Gen = generation -> ()
    | _ -> failwithf "%s: not one %s of resource %d generation %d by context %d (%A)" what opNames.[int op] id generation ctx
               [ for c in calls -> opNames.[int c.Op], c.Ctx, c.Id, c.Gen ]
// A new resource, which the worker gets as a description without pixels.
let addFresh state ctx what id (words: uint32[]) =
    addResource state ctx id words
    singleOn id (sprintf "%s, attach of resource %d" what id) ATTACH workerNames.[ctx] generations.[id]
    check (calls.[0].Payload.Length = 40) (sprintf "%s: resource %d was attached with pixels" what id)

// Mesa's stream uploader: a 1 MiB buffer with bind 32, whose first upload is 144 bytes
// with the whole buffer as its stride.
let checkUploader state ctx =
    let id, size, stride = 3u, 144, 1048576u
    let what = "uploader buffer"
    expect state OK (what + ", context") (createContext ctx)
    addResource state ctx id (buffer 32u stride)
    let generation = generations.[id]
    singleOn id (what + ", attach") ATTACH workerNames.[ctx] generation
    check (Array.init 10 (fun i -> u32 calls.[0].Payload (i * 4)) = [| 0u; 64u; 32u; stride; 1u; 1u; 1u; 0u; 0u; 0u |]
           && calls.[0].Payload.Length = 40)
        (what + ": the worker got another description, or pixels")
    let data = Array.init size (fun i -> byte (i * 7 + 3))
    upload state ctx id (0, 0, 0, size, 1, 1) stride 0u data
    singleOn id (what + ", upload") WRITE workerNames.[ctx] generation
    check (Array.init 4 (fun i -> u32 calls.[0].Payload (i * 4)) = [| 0u; 0u; uint32 size; 1u |]
           && calls.[0].Payload.[16..] = data)
        (what + ": the worker got other bytes")
    // The worker acknowledged the bytes, so the shadow is clean and serves the guest.
    quietlyWorker (what + ", readback") (fun () ->
        wipe ()
        let guest = Array.copy ram
        let offset = offsetFor size
        for i in 0 .. size - 1 do guest.[cells.[int id - 1].[offset + i]] <- data.[i]
        expect state OK (what + ", readback") (transfer FROM_HOST ctx id 0 (0, 0, 0, size, 1, 1) (uint64 offset) stride 0u)
        check (ram = guest) (what + ": wrong bytes or canaries"))
    expect state OK (what + ", unref") (unref id)
    singleOn id (what + ", unref") DETACH workerNames.[ctx] generation
    destroy state ctx

let revocations = [| 0; 0 |]
let last = 1
let connect index first =
    nextEpoch <- first
    HvGpuVirgl.createDelegatedState testProfile first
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
        refused state UNSPEC (what + ", capset info") (command 0x108u 32 ctx [24, 0u])
        refused state UNSPEC (what + ", capset") (command 0x109u 32 ctx [24, 1u; 28, 1u]))
    unavailable state (what + ", export")
let firstStream (capture: Capture) = capture.Ops |> List.pick (function Submit s -> Some s | _ -> None)
// Unknown profiles, and 4 without the 2 which it needs: dead from the start, revoked once.
let checkInvalidProfiles () =
    for profile in [ 4; 8; -1; Int32.MinValue; Int32.MaxValue ] do
        let what = sprintf "invalid profile %d" profile
        check (not (HvGpuVirgl.isValidWorkerProfile profile)) (what + ": accepted by the validator")
        let revoked = [| 0 |]
        let state =
            HvGpuVirgl.createDelegatedState profile 41u
                (fun _ -> failwithf "%s: exchanged with the worker" what)
                (fun () -> revoked.[0] <- revoked.[0] + 1)
        check (revoked.[0] = 1) (sprintf "%s: revoked %d times at its creation" what revoked.[0])
        checkDead what state 7u (firstStream window)
        quietly (what + ", retirement") (fun () -> retire state)
        check (revoked.[0] = 1) (sprintf "%s: revoked %d times in the end" what revoked.[0])

// ---- One resource in two contexts, as after a PRIME import ----
let wholeStream (capture: Capture) : byte[] =
    capture.Ops |> List.choose (function Submit s -> Some s | _ -> None) |> Array.concat
let rec commandsFrom (at: int) (stream: byte[]) : byte[] list =
    if at >= stream.Length then []
    else
        let size = 4 * (1 + int (u32 stream at >>> 16))
        check (at + size <= stream.Length) "a captured stream is truncated"
        stream.[at .. at + size - 1] :: commandsFrom (at + size) stream
// The capture's own surface of the target under an unused handle, created and destroyed.
// It draws nothing, so only the binding of the target decides whether it is accepted.
let touchTarget (capture: Capture) : byte[] =
    let creations =
        commandsFrom 0 (wholeStream capture) |> List.filter (fun c -> (u32 c 0 &&& 0xFFu) = 1u && c.Length >= 8)
    match creations |> List.tryFind (fun c -> u32 c 0 = 0x00050801u && u32 c 8 = target) with
    | None -> failwith "the capture creates no surface of its target"
    | Some surface ->
        let handle = 1u + (creations |> List.map (fun c -> u32 c 4) |> List.max)
        let stream = Array.append surface (Array.zeroCreate<byte> 8)
        put32 stream 4 handle
        put32 stream surface.Length 0x00010803u
        put32 stream (surface.Length + 4) handle
        stream
// The worker itself refuses the stream, and stays usable.
let workerRefuses state what ctx stream =
    rejected state what (submit ctx stream)
    match Seq.toList calls with
    | [c] when c.Op = SUBMIT && c.Status = 1u && c.Result.Length = 0 -> ()
    | _ -> failwithf "%s: not refused by the worker with status 1 (%A)" what [ for c in calls -> c.Op, c.Status ]
let workerAccepts state what ctx stream =
    expect state OK what (submit ctx stream)
    check (ops () = [SUBMIT] && calls.[0].Result.Length = 0) (sprintf "%s: reported a draw (ops %A)" what (ops ()))
let single what op ctx generation = singleOn target what op ctx generation
// An open context without the target reaches it in no way.
let checkUnbound state ctx what touch (foreign: Capture) =
    quietly (what + ", unbound target") (fun () ->
        refused state BAD_RESOURCE (what + ", unbound download") (moveTarget FROM_HOST ctx)
        refused state BAD_RESOURCE (what + ", unbound upload") (moveTarget TO_HOST ctx)
        refused state BAD_RESOURCE (what + ", unbound detach") (detachContext ctx target)
        check (around (fun () -> HvGpuVirgl.presentDelegated state ctx target) = None) (what + ": presented an unbound target"))
    workerRefuses state (what + ", unbound surface") ctx touch
    // Were this executed, the target would show the other window.
    workerRefuses state (what + ", unbound draw") ctx (wholeStream foreign)

// The owner draws the capture, the importer binds the target and outlives the owner. With
// early, the lease is taken before the owner goes and the importer detaches; otherwise the
// importer alone exports, and its close is the last to let go of the dirty target.
let share state owner importer (capture: Capture) (foreign: Capture) early what =
    let touch = touchTarget capture
    replay state owner capture
    let generation = generations.[target]
    let retained case =
        quietly case (fun () ->
            check (query state target width height AB24 = Some generation) (case + ": the target lost its generation"))
    expect state OK (what + ", second context") (createContext importer)
    check (ops () = [OPEN] && live.Count = 2) (sprintf "%s: second context used ops %A" what (ops ()))
    let ownerName, importerName = workerNames.[owner], workerNames.[importer]
    quietly (what + ", same context again") (fun () ->
        refused state BAD_CONTEXT (what + ", same context again") (createContext importer))
    checkUnbound state importer (what + ", before the import") touch foreign

    let bind case =
        expect state OK case (attachContext importer target)
        single case IMPORT importerName generation
        quietly (case + " again") (fun () -> expect state OK (case + " again") (attachContext importer target))
        workerAccepts state (case + ", surface") importer touch
    bind (what + ", import")
    // The target is dirty, but the owner still holds it: nothing is read back.
    expect state OK (what + ", importer detaches first") (detachContext importer target)
    single (what + ", importer detaches first") DETACH importerName generation
    retained (what + ", after the importer's detach")
    checkUnbound state importer (what + ", after the importer's detach") touch foreign
    workerAccepts state (what + ", the owner's surface after the importer's detach") owner touch
    bind (what + ", second import")
    let lease0 =
        if early then
            export state (what + ", both contexts") capture.Rgba
            Some (fst exports.[exports.Count - 1])
        else None

    expect state OK (what + ", owner closes") (command 0x201u 24 owner [])
    let used = Seq.toList calls
    check (used |> List.forall (fun c -> c.Id <> target))
        (sprintf "%s: closing the owner touched the shared target (ops %A)" what (ops ()))
    let final = List.last used
    check (final.Op = CLOSE && final.Ctx = ownerName && (used |> List.filter (fun c -> c.Op <> READ)).Length = 1)
        (sprintf "%s: closing the owner used ops %A" what (ops ()))
    check (live.Count = 1 && isBound importerName target) (what + ": the importer lost its binding")
    retained (what + ", after the owner's close")
    quietly (what + ", closed owner") (fun () ->
        refused state BAD_CONTEXT (what + ", the closed owner submits") (submit owner touch)
        refused state BAD_CONTEXT (what + ", the closed owner downloads") (moveTarget FROM_HOST owner)
        refused state BAD_CONTEXT (what + ", the closed owner uploads") (moveTarget TO_HOST owner)
        refused state BAD_CONTEXT (what + ", the closed owner attaches") (attachContext owner target)
        check (around (fun () -> HvGpuVirgl.presentDelegated state owner target) = None) (what + ": the closed owner presented"))
    workerAccepts state (what + ", the importer's surface after the owner's close") importer touch

    if early then
        let sameLease case =
            quietly case (fun () ->
                check (lease state target width height AB24 generation = lease0) (case + ": the lease was lost"))
        sameLease (what + ", lease after the owner's close")
        // Nobody has read the render yet, so these pixels come through the import.
        download state importer (what + ", importer's download") capture.Rgba
        single (what + ", importer's download") READ importerName generation
        check (calls.[0].Result = capture.Rgba) (what + ": the importer read other pixels")
        sameLease (what + ", lease after the importer's download")

        expect state OK (what + ", last detach") (detachContext importer target)
        single (what + ", last detach") DETACH importerName generation
        check (not (attached.ContainsKey target)) (what + ": the target outlived its last detach")
        unavailable state (what + ", after the last detach")
        checkUnbound state importer (what + ", after the last detach") touch foreign

        // Now a first attachment again: new generation, a snapshot, nothing to lease.
        expect state OK (what + ", fresh attach") (attachContext importer target)
        check (generations.[target] > generation) (what + ": a fresh attach kept the generation")
        single (what + ", fresh attach") ATTACH importerName generations.[target]
        check (snapshots.[target] = capture.Rgba) (what + ": the fresh attach lost the pixels")
        unrendered state (what + ", after the fresh attach")
        quietly (what + ", stale generation") (fun () ->
            check (lease state target width height AB24 generation = None) (what + ": leased the shared generation again"))
        destroy state importer
    else
        // The first PRESENT of this render, with only the importer left to ask for it.
        export state (what + ", importer alone") capture.Rgba
        expect state OK (what + ", importer closes") (command 0x201u 24 importer [])
        check (ops () = [READ; CLOSE] && live.Count = 0) (sprintf "%s: the last close used ops %A" what (ops ()))
        check (calls.[0].Id = target && calls.[0].Ctx = importerName && calls.[0].Result = capture.Rgba)
            (what + ": the last close did not read the target back")
        unavailable state (what + ", after the last close")
        quietly (what + ", closed importer") (fun () ->
            refused state BAD_CONTEXT (what + ", the closed importer submits") (submit importer touch)
            refused state BAD_CONTEXT (what + ", the closed importer downloads") (moveTarget FROM_HOST importer))
    quietly (what + ", unref") (fun () -> unrefAll state)

// ---- Two contexts which both draw, over one set of resources ----
let shaderHandles (capture: Capture) : uint32 list =
    commandsFrom 0 (wholeStream capture)
    |> List.filter (fun c -> (u32 c 0 &&& 0xFFFFu) = 0x0401u && c.Length >= 8)
    |> List.map (fun c -> u32 c 4)
    |> List.distinct
    |> List.sort
// The capture's own BIND_SHADER commands, for shaders which it leaves alive. They draw nothing.
let shaderBinds (capture: Capture) : byte[] =
    let commands = commandsFrom 0 (wholeStream capture)
    let destroyed =
        commands |> List.filter (fun c -> (u32 c 0 &&& 0xFFu) = 3u && c.Length >= 8) |> List.map (fun c -> u32 c 4)
    let kept = shaderHandles capture |> List.filter (fun handle -> not (List.contains handle destroyed))
    let binds =
        commands |> List.filter (fun c -> (u32 c 0 &&& 0xFFu) = 31u && c.Length >= 12 && List.contains (u32 c 4) kept)
    check (not binds.IsEmpty) "the capture binds no shader which it keeps"
    Array.concat binds

// The owner draws the first capture. The importer binds the same four resources and draws
// the second one with the same object handles; the owner sees that, and outlives it. With
// readFirst the owner downloads the new window before the importer closes, otherwise after.
let overlap state owner importer (first: Capture) (second: Capture) readFirst what =
    let shaders = shaderHandles first
    check (not shaders.IsEmpty && shaders = shaderHandles second)
        (sprintf "%s: the captures do not use the same shader handles" what)
    replay state owner first
    let ownerName = workerNames.[owner]
    let allGenerations () = [ for id in 1u .. 4u -> generations.[id] ]
    let original = allGenerations ()
    let generation = generations.[target]
    let latestLease () : uint32 = fst exports.[exports.Count - 1]
    let holds case contexts (expected: uint32) =
        quietly case (fun () ->
            check (query state target width height AB24 = Some generation) (case + ": the generation changed")
            check (lease state target width height AB24 generation = Some expected) (case + ": the lease changed")
            for ctx in contexts do
                check (around (fun () -> HvGpuVirgl.presentDelegated state ctx target) = Some expected)
                    (sprintf "%s: context %d presents another lease" case ctx))
    let ownerReads case (image: byte[]) =
        download state owner case image
        single case READ ownerName generation
        check (calls.[0].Result = image) (case + ": the worker returned other pixels")
    export state (what + ", first window") first.Rgba
    let oldLease = latestLease ()
    ownerReads (what + ", first window") first.Rgba

    expect state OK (what + ", second context") (createContext importer)
    check (ops () = [OPEN] && live.Count = 2) (sprintf "%s: second context used ops %A" what (ops ()))
    let importerName = workerNames.[importer]
    for id in 1u .. 4u do
        let case = sprintf "%s, import of resource %d" what id
        expect state OK case (attachContext importer id)
        singleOn id case IMPORT importerName generations.[id]
        check (isBound ownerName id && isBound importerName id) (case + ": not bound to both contexts")
    holds (what + ", after the imports") [ owner; importer ] oldLease

    // The capture's writes and commands only: its resources are the imported ones.
    draw state importer
        (fun id words -> check (created.[id] = words) (sprintf "%s: the captures describe resource %d differently" what id))
        second
    check (allGenerations () = original) (what + ": the second window replaced a resource")

    export state (what + ", second window") second.Rgba
    let newLease = latestLease ()
    check (newLease <> oldLease) (what + ": the second window kept the first one's lease")
    holds (what + ", second window's lease") [ owner; importer ] newLease
    if readFirst then
        ownerReads (what + ", second window") second.Rgba
        holds (what + ", after the owner's download") [ owner; importer ] newLease

    expect state OK (what + ", importer closes") (command 0x201u 24 importer [])
    check (ops () = [CLOSE] && calls.[0].Ctx = importerName && live.Count = 1)
        (sprintf "%s: closing the importer used ops %A" what (ops ()))
    for id in 1u .. 4u do
        check (isBound ownerName id) (sprintf "%s: the owner lost resource %d" what id)
    holds (what + ", after the importer's close") [ owner ] newLease
    if readFirst then
        quietlyWorker (what + ", clean download after the close") (fun () ->
            download state owner (what + ", clean download after the close") second.Rgba)
    else
        // Only the worker has these pixels, and the context which drew them is gone.
        ownerReads (what + ", download after the close") second.Rgba
    // The importer's equal handles took nothing from the owner with them.
    workerAccepts state (what + ", the owner's shaders after the close") owner (shaderBinds first)
    workerAccepts state (what + ", the owner's surface after the close") owner (touchTarget first)
    holds (what + ", before the unref") [ owner ] newLease

    for id in 1u .. 4u do
        let case = sprintf "%s, unref of resource %d" what id
        expect state OK case (unref id)
        singleOn id case DETACH ownerName generations.[id]
    check (attached.Count = 0) (what + ": unref left resources in the worker")
    unavailable state (what + ", after the unref")
    destroy state owner

// ---- Depth/stencil, only for a worker which is certified to have it ----
let depthId = 2u
// It cannot be named, leased or presented as anything, and nobody asks the worker.
let depthStaysPrivate state ctx case =
    quietly case (fun () ->
        for fourcc in [ AB24; XB24; AR24; XR24; 20u ] do
            check (query state depthId width height fourcc = None) (sprintf "%s: has a generation as 0x%X" case fourcc)
            check (lease state depthId width height fourcc generations.[depthId] = None)
                (sprintf "%s: was leased as 0x%X" case fourcc)
        check (around (fun () -> HvGpuVirgl.presentDelegated state ctx depthId) = None) (case + ": was presented"))
// Exactly three resources, one whole vertex upload, and one submit whose two draws have a
// depth/stencil attachment. Anything else would not prove what this test claims.
let checkDepthCapture (capture: Capture) =
    let w, h = uint32 width, uint32 height
    let creates =
        capture.Ops |> List.choose (function Create (id, words) -> Some (id, words) | _ -> None) |> List.sortBy fst
    check (creates = [ target, texture 67u 10u w h; depthId, texture 20u 1u w h; 3u, buffer 16u 96u ])
        (sprintf "the depth capture has other resources: %A" creates)
    let puts =
        capture.Ops |> List.choose (function Put (id, _, _, region, data) -> Some (id, region, data.Length) | _ -> None)
    check (puts = [ 3u, (0, 0, 0, 96, 1, 1), 96 ]) (sprintf "the depth capture has other uploads: %A" puts)
    let submits = capture.Ops |> List.filter (function Submit _ -> true | _ -> false)
    check (submits.Length = 1 && List.last capture.Ops = submits.Head) "the depth capture does not end with its one submit"
    let commands = commandsFrom 0 (wholeStream capture)
    let draws = commands |> List.filter (fun c -> (u32 c 0 &&& 0xFFu) = 8u)
    check (draws.Length = 2) (sprintf "the depth capture draws %d times, not twice" draws.Length)
    let surfaces =
        commands |> List.filter (fun c -> u32 c 0 = 0x00050801u && u32 c 8 = depthId) |> List.map (fun c -> u32 c 4)
    check (commands |> List.exists (fun c -> (u32 c 0 &&& 0xFFFFu) = 5u && c.Length >= 12 && List.contains (u32 c 8) surfaces))
        "the depth capture never attaches its depth surface"
    // A DSA object with its depth or front stencil test enabled.
    check (commands |> List.exists (fun c -> u32 c 0 = 0x00050301u && ((u32 c 8 ||| u32 c 12) &&& 1u) = 1u))
        "the depth capture enables neither a depth nor a stencil test"

let checkDepth state ctx other (capture: Capture) =
    let what = "depth"
    checkDepthCapture capture
    // Its backing is valid and large enough, so only the format can refuse these.
    let noTransfers case =
        quietly case (fun () ->
            for name, op in [ "upload", TO_HOST; "download", FROM_HOST ] do
                for box in [ 0, 0, 0, width, height, 1; 3, 2, 0, 5, 4, 1; 0, 0, 0, 0, 0, 0 ] do
                    refused state BAD_PARAMETER (sprintf "%s, %s of %A" case name box)
                        (transfer op ctx depthId 0 box 37UL (uint32 targetPitch) 0u))
    let private_ case = depthStaysPrivate state ctx case

    expect state OK (what + ", context") (createContext ctx)
    let provide id words =
        addFresh state ctx what id words
        if id = depthId then
            noTransfers (what + ", before the draws")
            private_ (what + ", before the draws")
    draw state ctx provide capture
    // Only the color target became dirty.
    check (ops () = [SUBMIT] && calls.[0].Result.Length = 8 && u32 calls.[0].Result 0 = target)
        (sprintf "%s: the submit did not report exactly the color target (ops %A)" what (ops ()))
    let workerCtx, generation = workerNames.[ctx], generations.[target]
    noTransfers (what + ", after the draws")
    private_ (what + ", after the draws")

    // The worker's exported image is compared at the end; the guest reads the same pixels.
    export state what capture.Rgba
    let exported = Some (fst exports.[exports.Count - 1])
    download state ctx (what + ", color readback") capture.Rgba
    single (what + ", color readback") READ workerCtx generation
    check (calls.[0].Result = capture.Rgba) (what + ": the worker returned other pixels")

    // Another context cannot import the depth.
    expect state OK (what + ", second context") (createContext other)
    quietly (what + ", import") (fun () ->
        refused state BAD_PARAMETER (what + ", import") (attachContext other depthId))
    expect state OK (what + ", second context closes") (command 0x201u 24 other [])
    check (ops () = [CLOSE] && live.Count = 1) (sprintf "%s: closing the second context used ops %A" what (ops ()))

    // One DETACH and nothing else; the contents are gone, so it can never come back.
    let depthGeneration = generations.[depthId]
    expect state OK (what + ", detach") (detachContext ctx depthId)
    singleOn depthId (what + ", detach") DETACH workerCtx depthGeneration
    quietly (what + ", detached") (fun () ->
        refused state BAD_PARAMETER (what + ", attach again") (attachContext ctx depthId)
        refused state BAD_RESOURCE (what + ", detach again") (detachContext ctx depthId)
        for op in [ TO_HOST; FROM_HOST ] do
            refused state BAD_RESOURCE (what + ", detached transfer")
                (transfer op ctx depthId 0 (0, 0, 0, width, height, 1) 37UL (uint32 targetPitch) 0u)
        check (lease state target width height AB24 generation = exported) (what + ": the detach ended the color lease"))
    private_ (what + ", detached")
    quietlyWorker (what + ", clean color readback") (fun () ->
        download state ctx (what + ", clean color readback") capture.Rgba)

    quietly (what + ", unref") (fun () -> expect state OK (what + ", unref") (unref depthId))
    for id in [ target; 3u ] do
        let case = sprintf "%s, unref of resource %d" what id
        expect state OK case (unref id)
        singleOn id case DETACH workerCtx generations.[id]
    check (attached.Count = 0) (what + ": unref left resources in the worker")
    destroy state ctx

// ---- Large constants and many textures, only for a worker with the scoped shader translator ----
// Exactly these resources and one-row uploads, then one submit.
let checkShaderCapture what (resources: (uint32 * uint32[]) list) (uploads: (uint32 * int * int) list) (capture: Capture) =
    let creates =
        capture.Ops |> List.choose (function Create (id, words) -> Some (id, words) | _ -> None) |> List.sortBy fst
    check (creates = resources) (sprintf "%s: the capture has other resources: %A" what creates)
    let puts =
        capture.Ops |> List.choose (function Put (id, _, _, region, data) -> Some (id, region, data.Length) | _ -> None)
    check (puts = [ for id, w, size in uploads -> id, (0, 0, 0, w, 1, 1), size ])
        (sprintf "%s: the capture has other uploads: %A" what puts)
    let submits = capture.Ops |> List.filter (function Submit _ -> true | _ -> false)
    check (submits.Length = 1 && List.last capture.Ops = submits.Head)
        (what + ": the capture does not end with its one submit")
    // Otherwise a target which nothing drew to could match.
    check (capture.Rgba |> Array.exists ((<>) 0uy)) (what + ": the capture expects an empty image")
// What the vertex and the fragment stage have bound at each draw: the size of the inline
// constants in bytes, and the resource in each of the first eight texture slots (0: none).
let boundAtDraws (capture: Capture) : (int[] * uint32[][]) list =
    let views = Collections.Generic.Dictionary<uint32, uint32>() // view handle -> resource
    let constants = Array.zeroCreate<int> 2
    let textures = Array.init 2 (fun _ -> Array.zeroCreate<uint32> 8)
    [ for c in commandsFrom 0 (wholeStream capture) do
        let head = u32 c 0
        let op = head &&& 0xFFu
        if (head &&& 0xFFFFu) = 0x0601u && c.Length >= 12 then views.[u32 c 4] <- u32 c 8
        elif op = 12u && c.Length >= 12 && u32 c 4 < 2u && u32 c 8 = 0u then
            constants.[int (u32 c 4)] <- c.Length - 12
        elif op = 10u && c.Length >= 12 && u32 c 4 < 2u then
            for i in 0 .. (c.Length - 12) / 4 - 1 do
                let slot = uint64 (u32 c 8) + uint64 i
                if slot < 8UL then
                    textures.[int (u32 c 4)].[int slot] <-
                        (match views.TryGetValue (u32 c (12 + i * 4)) with
                         | true, id -> id
                         | _ -> 0u)
        elif op = 8u then yield Array.copy constants, Array.map Array.copy textures ]
let loadUniforms () : Capture =
    let what = "large constants"
    let capture = loadUpTo 18u "uniform-high.json"
    checkShaderCapture what
        [ target, texture 67u 10u (uint32 width) (uint32 height); 2u, buffer 16u 192u ] [ 2u, 192, 192 ] capture
    check (boundAtDraws capture |> List.exists (fun (constants, _) -> constants = [| 4096; 4096 |]))
        (what + ": no draw has 4096 bytes of constants in both stages")
    capture
let loadTextures () : Capture =
    let what = "sixteen textures"
    let capture = loadUpTo 18u "mixed.json"
    checkShaderCapture what
        [ yield target, texture 67u 2u (uint32 width) (uint32 height)
          for id in 2u .. 17u do yield id, texture 67u 10u 1u 1u
          yield 18u, buffer 16u 96u ]
        [ for id in 2u .. 17u do yield id, 1, 4
          yield 18u, 96, 96 ]
        capture
    check (boundAtDraws capture |> List.exists (fun (_, textures) -> Array.sort (Array.concat textures) = [| 2u .. 17u |]))
        (what + ": no draw has eight textures of its own in each stage")
    capture
// The events of the texture capture, except for the uploaded bytes and the stream.
let loadCombined () : Capture =
    let what = "large constants with sixteen textures"
    let capture = loadUpTo 18u "combined.json"
    let layout (capture: Capture) : GuestOp list = List.map withoutBytes capture.Ops
    check (layout capture = layout (loadTextures ())) (what + ": the capture has other events than mixed.json")
    check (capture.Rgba |> Array.exists ((<>) 0uy)) (what + ": the capture expects an empty image")
    // Both limits in the same draw, not in two draws of one submit.
    check (boundAtDraws capture |> List.exists (fun (constants, textures) ->
               constants = [| 4096; 4096 |] && Array.sort (Array.concat textures) = [| 2u .. 17u |]))
        (what + ": no single draw has 4096 bytes of constants and eight textures of its own in each stage")
    capture

// One capture in a context and an epoch of its own, which leaves nothing behind.
let checkShaders state ctx what (capture: Capture) =
    expect state OK (what + ", context") (createContext ctx)
    let workerCtx = workerNames.[ctx]
    drawWith true state ctx (addFresh state ctx what) capture
    let generation = generations.[target]
    check (ops () = [SUBMIT] && calls.[0].Result.Length = 8 && u32 calls.[0].Result 0 = target)
        (sprintf "%s: the submit did not report exactly the target (ops %A)" what (ops ()))
    // The worker's exported image is compared at the end; the guest reads the same pixels.
    export state what capture.Rgba
    download state ctx (what + ", readback") capture.Rgba
    single (what + ", readback") READ workerCtx generation
    check (calls.[0].Result = capture.Rgba) (what + ": the worker returned other pixels")
    for op in capture.Ops do
        match op with
        | Create (id, _) ->
            let case = sprintf "%s, unref of resource %d" what id
            expect state OK case (unref id)
            singleOn id case DETACH workerCtx generations.[id]
        | _ -> ()
    check (attached.Count = 0) (what + ": unref left resources in the worker")
    destroy state ctx

// ---- Two checkpoints of one context, only for a worker with both depth/stencil and scoped shaders ----
// The capture keeps the guest's own order, its readbacks and its teardown.
type MaskedRecord =
    | Wire of GuestOp
    | Get of id: uint32 * stride: uint32 * layer: uint32 * region: (int * int * int * int * int * int)
    | GetReply of id: uint32 * image: byte[]
    | Unref of id: uint32
let maskedDraws = [ 9u; 15u ]
// Every record with its packet number. Uploads, streams and images are named by size only.
let maskedSequence : (uint32 * MaskedRecord) list =
    let w, h = uint32 width, uint32 height
    let put id size stride = Wire (Put (id, stride, 0u, (0, 0, 0, size, 1, 1), Array.zeroCreate<byte> size))
    let stream = Wire (Submit [||])
    let get = Get (target, uint32 (width * 4), 0u, (0, 0, 0, width, height, 1))
    let reply = GetReply (target, Array.zeroCreate<byte> (width * height * 4))
    [ (5u, Wire (Create (target, texture 1u 10u w h)))
      (6u, Wire (Create (depthId, texture 20u 1u w h)))
      (7u, Wire (Create (3u, buffer 16u 192u)))
      (8u, put 3u 192 192u)
      (9u, stream)
      (11u, get)
      (11u, reply)
      (13u, Wire (Create (4u, buffer 32u 1048576u)))
      (14u, put 4u 156 1048576u)
      (15u, stream)
      (17u, get)
      (17u, reply)
      (19u, stream)
      (20u, stream)
      (21u, Unref depthId)
      (22u, stream)
      (23u, Unref target)
      (24u, Unref 3u)
      (25u, Unref 4u) ]
let decodeMasked (name: string) (line: string) : uint32 * MaskedRecord =
    use doc = JsonDocument.Parse(line)
    let e = doc.RootElement
    let decoded =
        match decodeOp name 4u e with
        | Some op -> Wire op
        | None ->
            match e.GetProperty("op").GetString() with
            | "get" ->
                let at key = int (number e key)
                let stride = number e "stride"
                check (number e "level" = 0u && at "size" = int stride * (at "height" - 1) + at "width" * 4)
                    (name + ": the size of a get does not match its box")
                Get (number e "handle", stride, number e "layer_stride",
                     (at "x", at "y", at "z", at "width", at "height", at "depth"))
            | "get_reply" -> GetReply (number e "handle", hex e "data")
            | "unref" -> Unref (number e "handle")
            | other -> failwithf "%s: unknown event %s" name other
    number e "packet", decoded
let loadMasked () : (uint32 * MaskedRecord) list =
    let name = "masked7.jsonl"
    let records =
        File.ReadAllLines(Path.Combine(gpuRoot, "tests", "virgl-input", name))
        |> Array.toList
        |> List.map (decodeMasked name)
    check (records.Length = maskedSequence.Length)
        (sprintf "%s: %d records, not %d" name records.Length maskedSequence.Length)
    // The layer stride of an upload, which has one layer, is replayed but not prescribed.
    let outline (record: MaskedRecord) : MaskedRecord =
        match record with
        | Wire (Put (id, stride, _, region, data)) -> Wire (withoutBytes (Put (id, stride, 0u, region, data)))
        | Wire op -> Wire (withoutBytes op)
        | GetReply (id, image) -> GetReply (id, Array.zeroCreate<byte> image.Length)
        | Get _ | Unref _ -> record
    for (packet, record), (expectedPacket, expected) in List.zip records maskedSequence do
        check (packet = expectedPacket && outline record = expected)
            (sprintf "%s: packet %d is not the expected packet %d: %A" name packet expectedPacket (outline record))
        match record with
        | Wire (Submit stream) ->
            check (stream.Length > 0 && stream.Length % 4 = 0) (sprintf "%s: packet %d has no whole stream" name packet)
        | GetReply (_, image) ->
            check (image |> Array.exists ((<>) 0uy)) (sprintf "%s: packet %d expects an empty image" name packet)
        | _ -> ()
    records
// What the worker says about an exported BGRA image. The guest's bytes are never converted.
let rgbaOfBgra (image: byte[]) : byte[] =
    Array.init image.Length (fun i ->
        match i % 4 with
        | 0 -> image.[i + 2]
        | 2 -> image.[i - 2]
        | _ -> image.[i])

let checkMasked state ctx (records: (uint32 * MaskedRecord) list) =
    let what = "masked checkpoints"
    expect state OK (what + ", context") (createContext ctx)
    check (ops () = [OPEN] && live.Count = 1) (sprintf "%s: the context used ops %A" what (ops ()))
    let workerCtx = workerNames.[ctx]
    let consumed = ResizeArray<uint32>()
    let shown = ResizeArray<uint32 * uint32>() // lease and generation at each checkpoint
    // Until the next draw, the target keeps the lease of the last checkpoint.
    let keepsLease case =
        if shown.Count > 0 && attached.ContainsKey target then
            let last, generation = shown.[shown.Count - 1]
            quietly (case + ", lease") (fun () ->
                check (query state target width height AR24 = Some generation) (case + ": the target's generation changed")
                check (lease state target width height AR24 generation = Some last) (case + ": the target's lease changed"))
    let rec replayFrom (rest: (uint32 * MaskedRecord) list) =
        match rest with
        | [] -> ()
        | (packet, Get (id, stride, layer, region)) :: (answered, GetReply (from, image)) :: later ->
            let case = sprintf "%s, packet %d" what packet
            check (answered = packet && from = id && id = target) (case + ": the reply belongs to another get")
            let generation = generations.[id]
            // The draw left the only pixels in the worker, so this is one READ.
            downloadBox state ctx case id region stride layer image
            singleOn id case READ workerCtx generation
            check (calls.[0].Result = image) (case + ": the worker returned other pixels")
            exportAs AR24 state case (rgbaOfBgra image)
            let current : uint32 = fst exports.[exports.Count - 1]
            for earlier, earlierGeneration in shown do
                check (current <> earlier) (case + ": a new render kept the lease of an earlier one")
                check (generation = earlierGeneration) (case + ": the target's generation changed")
            shown.Add((current, generation))
            depthStaysPrivate state ctx (case + ", depth")
            consumed.Add packet
            consumed.Add answered
            replayFrom later
        | (packet, record) :: later ->
            let case = sprintf "%s, packet %d" what packet
            match record with
            | Wire (Create (id, words)) ->
                addFresh state ctx case id words
                if id = depthId then depthStaysPrivate state ctx (case + ", depth")
                keepsLease case
            | Wire (Put (id, stride, layer, region, data)) ->
                putCaptured true state ctx id stride layer region data
                keepsLease case
            | Wire (Submit stream) ->
                // Both draws dirty the color target alone, and the teardown dirties nothing.
                let draws = List.contains packet maskedDraws
                let reported = submitCaptured state ctx stream
                check (ops () = [SUBMIT] && calls.[0].Ctx = workerCtx && calls.[0].Payload = stream)
                    (sprintf "%s: the worker did not get exactly the captured stream (ops %A)" case (ops ()))
                check (reported = (if draws then [ target ] else []))
                    (sprintf "%s: the submit reported draws to %A" case reported)
                if not draws then keepsLease case
            | Unref id ->
                let generation = generations.[id]
                expect state OK case (unref id)
                singleOn id case DETACH workerCtx generation
                check (not (attached.ContainsKey id)) (case + ": the resource outlived its unref")
                if id = depthId then depthStaysPrivate state ctx (case + ", depth")
                if id = target then unavailable state (case + ", export")
                keepsLease case
            | Get _ | GetReply _ -> failwithf "%s: a get and its reply are not a pair" case
            consumed.Add packet
            replayFrom later
    replayFrom records
    check (List.ofSeq consumed = List.map fst maskedSequence)
        (sprintf "%s: replayed packets %A" what (List.ofSeq consumed))
    check (shown.Count = 2) (sprintf "%s: %d checkpoints, not 2" what shown.Count)
    check (attached.Count = 0 && bindings.Count = 0) (what + ": the teardown left resources in the worker")
    destroy state ctx

let mutable finished = false
try
    checkAdmission ()
    checkInvalidProfiles ()
    printfn "PASS: invalid worker profiles are revoked once and never reach a worker"
    let gpu = connect 0 41u
    quietly "capset queries" (fun () -> checkCapsets gpu)
    quietly "resource descriptions" (fun () -> checkShapes gpu)
    checkFormats gpu 5u
    printfn "PASS: admission, capset queries, resource descriptions and X bytes"
    checkUploader gpu 6u
    printfn "PASS: stream uploader buffer with bind 32, its first upload and readback"

    // First window: isolation, revoked mappings, exact pixels and leases.
    replay gpu 7u window
    quietly "wrong context" (fun () ->
        refused gpu BAD_CONTEXT "submit in a wrong context" (submit 99u (firstStream window))
        refused gpu BAD_CONTEXT "download in a wrong context" (moveTarget FROM_HOST 99u)
        refused gpu BAD_CONTEXT "upload in a wrong context" (moveTarget TO_HOST 99u)
        check (around (fun () -> HvGpuVirgl.presentDelegated gpu 99u target) = None) "presented in a wrong context"
        refused gpu BAD_CONTEXT "the same context twice" (createContext 7u))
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
    export gpu "first window" window.Rgba
    quietlyWorker "download of a clean exported target" (fun () ->
        download gpu 7u "first window after presenting" window.Rgba)
    // A write of the same pixels still ends the lease: only a render can be presented.
    upload gpu 7u target (0, 0, 0, width, 1, 1) 0u 0u window.Rgba.[.. width * 4 - 1]
    unrendered gpu "export after a write"
    download gpu 7u "first window after a write" window.Rgba
    let former = generations.[target]
    destroy gpu 7u
    quietly "unref without a context" (fun () -> unrefAll gpu)
    printfn "PASS: first window, split backing, padding, revoked spans, refused submit and lease reuse"

    // Second window, presented before anything reads it. The export leaves the shadow
    // dirty, so the guest's download still fetches the pixels from the worker.
    replay gpu 9u windowAlt
    quietly "generation of an earlier context" (fun () ->
        check (generations.[target] > former) "a new context reused a generation"
        check (lease gpu target width height AB24 former = None) "leased the generation of an earlier context")
    export gpu "second window" windowAlt.Rgba
    download gpu 9u "second window" windowAlt.Rgba
    check (ops () = [READ] && calls.[0].Result = windowAlt.Rgba)
        (sprintf "download of a dirty exported target used ops %A" (ops ()))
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
    unrendered gpu "export after the patch"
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
    unavailable gpu "export after unref"
    destroy gpu 9u
    printfn "PASS: reopened context, read before partial write, unref and id reuse"

    share gpu 21u 22u window windowAlt true "first shared window"
    share gpu 22u 21u windowAlt window false "second shared window"
    printfn "PASS: two contexts share a render, its owner closes first, and the last detach and close end it"

    overlap gpu 23u 24u window windowAlt true "first overlap"
    overlap gpu 24u 23u windowAlt window false "second overlap"
    printfn "PASS: two contexts draw to the same imported resources with equal handles, and the owner outlives the importer"

    if HvGpuVirgl.supportsDepth24Stencil8 testProfile then
        checkDepth gpu 25u 26u (load "stencil.json")
        printfn "PASS: depth/stencil draws, exported and read back, with the depth private to the worker"
    else printfn "SKIP: depth/stencil draws: profile %d has no D24S8, and only its refusal was tested" testProfile

    if advanced then
        checkShaders gpu 27u "large constants" (loadUniforms ())
        printfn "PASS: 4096 bytes of constants in each of the vertex and fragment stages, exported and read back"
        checkShaders gpu 28u "sixteen textures" (loadTextures ())
        printfn "PASS: eight vertex and eight fragment textures in one draw, exported and read back"
        checkShaders gpu 29u "large constants with sixteen textures" (loadCombined ())
        printfn "PASS: 4096 bytes of constants and eight textures in each stage of one draw, exported and read back"
    else printfn "SKIP: large constants and sixteen textures: profile %d has no scoped shader translator" testProfile

    // Mandatory with both capabilities: a missing or different capture is a failure.
    if HvGpuVirgl.supportsDepth24Stencil8 testProfile && HvGpuVirgl.supportsShaderProfile testProfile then
        checkMasked gpu 30u (loadMasked ())
        printfn "PASS: masked7 capture: both checkpoints read back and leased, and all 19 records replayed through the teardown"

    // GPU pixels survive a detach. Neither it nor the snapshot leaves a render to present.
    replay gpu 7u window
    let old = generations.[target]
    expect gpu OK "detach the dirty target" (detachContext 7u target)
    check (ops () = [READ; DETACH] && calls.[0].Result = window.Rgba) (sprintf "dirty detach used ops %A" (ops ()))
    unavailable gpu "export while detached"
    expect gpu OK "attach the target again" (attachContext 7u target)
    check (ops () = [ATTACH] && generations.[target] > old) "attaching again kept the generation"
    check (snapshots.[target] = window.Rgba) "attaching again lost the snapshot"
    unrendered gpu "export after attaching again"
    quietly "generation before the detach" (fun () ->
        check (lease gpu target width height AB24 old = None) "leased the generation before the detach")
    download gpu 7u "target after attaching again" window.Rgba

    // Reset with two open contexts.
    expect gpu OK "second context before the retirement" (createContext 8u)
    check (revocations.[0] = 0) "revoked before the retirement"
    retire gpu
    check (ops () = [CLOSE; CLOSE] && live.Count = 0) (sprintf "retirement used ops %A" (ops ()))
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
    check (live.Count = 0) "the worker's input closed on an open context"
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
    check (uint32 closes = nextEpoch - 41u) (sprintf "%d last closes for %d epochs" closes (nextEpoch - 41u))
    check (closes + earlyCloses = contexts) (sprintf "%d closes for %d contexts" (closes + earlyCloses) contexts)
    finished <- true
    printfn "PASS: %s: %d contexts in %d epochs, %d exchanges, %d exported images match, clean exit; %s"
        renderer contexts closes exchanges exports.Count counters
finally
    if not finished then
        for request in trace do eprintfn "request: %s" request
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
