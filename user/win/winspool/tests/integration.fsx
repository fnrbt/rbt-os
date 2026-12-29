// dotnet fsi integration.fsx RUN IMAGE MAILBOX
//
// Runs the native consumer and answers its print requests with the real
// PrintGrant.fs. This is the broker's side: it takes a private snapshot of each
// request, and empties the grant's mailbox once per commit, as the owner.
#load "Kernel.fs"
#load "../PrintGrant.fs"

open System
open System.Diagnostics
open System.IO
open System.IO.MemoryMappedFiles
open System.Threading

let limit = TimeSpan.FromSeconds 60.0

// ---------------------------------------------------------------- the grant
let mutable grant : (NtResources.Provider * (unit -> byte[] option)) option = None
let mutable lastOutput : byte[] option = None
let mutable requests = 0
let mutable commits = 0

let servicePrint = 3L

/// `request` has exactly the stated length, so any overrun throws.
let printRequest (op: int64) (request: byte[]) : int64 =
    requests <- requests + 1
    match grant with
    | None -> PrintGrant.errDenied      // what the dispatcher says without a provider
    | Some (provider, take) ->
        let result = provider.Call op request (int64 request.Length)
        if result > int64 request.Length then
            failwithf "operation %d claims %d of %d bytes" op result request.Length
        let output = take ()
        let committed = op = PrintGrant.opCommit && result = 0L
        if Option.isSome output <> committed then
            failwithf "operation %d returned %d, but output present is %b" op result (Option.isSome output)
        if committed then
            lastOutput <- output
            commits <- commits + 1
        result

// ---------------------------------------------------------------- test controls
let serviceTest = 0x54455354L
let opGrant = 1L                // argument: quota per job, or 0 for no grant
let opRevoke = 2L
let opOutputSize = 3L           // -1 for a committed empty document
let opOutputEquals = 4L         // argument: offset of the payload in the output

let closeGrant () =
    match grant with
    | Some (provider, _) -> provider.Close ()
    | None -> ()

let control (op: int64) (argument: int64) (data: byte[]) : int64 =
    if op = opGrant then
        closeGrant ()
        lastOutput <- None
        grant <- if argument = 0L then None else Some (PrintGrant.create (int argument))
        0L
    elif op = opRevoke then
        // The closed provider stays, so that its own refusals are what the guest sees.
        if Option.isNone grant then failwith "nothing to revoke"
        closeGrant ()
        0L
    elif op = opOutputSize then
        match lastOutput with
        | None -> 0L
        | Some output -> if output.Length = 0 then -1L else int64 output.Length
    elif op = opOutputEquals then
        match lastOutput with
        | Some output when argument >= 0L && argument + int64 data.Length <= int64 output.Length ->
            if Array.sub output (int argument) data.Length = data then 1L else 0L
        | _ -> 0L
    else failwithf "unknown control %d" op

// ---------------------------------------------------------------- the mailbox
// endpoint.c has the same layout. The state is 1 while a request is pending.
// Each barrier orders the state against the rest, as acquire and release do there.
let mailboxBytes = 8192L
let payloadAt = 4096L

let serve (view: MemoryMappedViewAccessor) =
    let service = view.ReadInt64 8L
    let op = view.ReadInt64 16L
    let argument = view.ReadInt64 24L
    let length = view.ReadInt64 32L
    if length < 0L || length > PrintGrant.maxRequest then
        failwithf "service %d, operation %d: length %d" service op length
    let data = Array.zeroCreate<byte> (int length)
    for i in 0 .. data.Length - 1 do data.[i] <- view.ReadByte (payloadAt + int64 i)
    let result =
        if service = servicePrint then printRequest op data
        elif service = serviceTest then control op argument data
        else failwithf "the library called service %d" service
    if service = servicePrint && result > 0L then
        for i in 0 .. int result - 1 do view.Write (payloadAt + int64 i, data.[i])
    view.Write (40L, result)
    Thread.MemoryBarrier ()
    view.Write (0L, 0)

// ---------------------------------------------------------------- the consumer
let supervise (runner: string) (image: string) (mailbox: string) : int =
    use file = MemoryMappedFile.CreateFromFile (mailbox, FileMode.CreateNew, null, mailboxBytes)
    use view = file.CreateViewAccessor (0L, mailboxBytes)
    let info = ProcessStartInfo (runner, UseShellExecute = false)
    for argument in [ mailbox; image; "consumer.c" ] do info.ArgumentList.Add argument
    let clock = Stopwatch.StartNew ()
    use child = Process.Start info
    try
        let mutable spin = SpinWait ()
        let mutable running = true
        while running do
            if clock.Elapsed > limit then failwithf "consumer.c: no result after %g seconds" limit.TotalSeconds
            if view.ReadInt32 0L = 1 then
                Thread.MemoryBarrier ()
                serve view
                spin.Reset ()
            elif child.HasExited then running <- false
            else spin.SpinOnce ()
        child.ExitCode
    finally
        if not child.HasExited then
            child.Kill ()
            child.WaitForExit 5000 |> ignore

let status =
    try
        match fsi.CommandLineArgs with
        | [| _; runner; image; mailbox |] ->
            match supervise runner image mailbox with
            | 0 when commits = 0 ->
                eprintfn "consumer.c passed without committing anything"
                1
            | 0 ->
                printfn "PrintGrant.fs: %d requests, %d commits" requests commits
                0
            | 1 | 2 as code -> code     // run already explained these
            | 159 ->
                eprintfn "consumer.c: killed by SIGSYS: PE code made a system call"
                1
            | code ->
                eprintfn "consumer.c: exited with status %d (139 is a memory fault)" code
                1
        | _ ->
            eprintfn "usage: integration.fsx RUN IMAGE MAILBOX"
            2
    with error ->
        eprintfn "integration.fsx: %s" error.Message
        1
exit status
