// dotnet fsi user/win/winspool/tests/grant.fsx
//
// Runs PrintGrant.fs as a hostile guest and as the trusted owner, and
// PrintOutput.fs against a captured console. Request buffers have exactly the
// stated length, so any overrun throws.
#load "Kernel.fs"
#load "../PrintGrant.fs"
#load "../PrintOutput.fs"

open System
open System.IO

let mutable checks = 0
let equal label (actual: 'T) (expected: 'T) =
    checks <- checks + 1
    if actual <> expected then failwithf "%s: got %A, expected %A" label actual expected

let denied, stale, invalid, busy, quotaExceeded = -1L, -6L, -87L, -170L, -1816L

let send (p: NtResources.Provider) op (buffer: byte[]) = p.Call op buffer (int64 buffer.Length)
let idBytes (job: uint32) = Array.init 4 (fun i -> byte (job >>> (8 * i)))
let available p = send p 1L [||]
let tryBegin p = send p 2L (Array.create 4 0xEEuy)
let start p =
    let buffer = Array.create 4 0xEEuy
    equal "begin" (send p 2L buffer) 4L
    let job =
        uint32 buffer.[0] ||| (uint32 buffer.[1] <<< 8) |||
        (uint32 buffer.[2] <<< 16) ||| (uint32 buffer.[3] <<< 24)
    equal "positive ID" (job > 0u && job <= 0x7FFFFFFFu) true
    job
let append p job (data: byte[]) = send p 3L (Array.append (idBytes job) data)
let commit p job = send p 4L (idBytes job)
let cancel p job = send p 5L (idBytes job)
let pattern n seed = Array.init n (fun i -> byte (i * 37 + (i >>> 8) + seed))

let tests = ResizeArray<string * (unit -> unit)>()
let test name body = tests.Add((name, body))

test "quota bounds" (fun () ->
    for quota in [ Int32.MinValue; -1; 0; 1048577; Int32.MaxValue ] do
        let rejected = try PrintGrant.create quota |> ignore; false with _ -> true
        equal (sprintf "quota %d" quota) rejected true
    for quota in [ 1; 1048576 ] do
        let p, _ = PrintGrant.create quota
        equal "available" (available p) 0L)

test "exact bytes reach a file chosen by the owner" (fun () ->
    let p, take = PrintGrant.create 1048576
    let data = Array.append [| 0uy; 0xFFuy; 0x0Duy; 0x0Auy; 0x1Auy; 0x1Buy |] (pattern 9994 5)
    let job = start p
    let mutable at = 0
    for size in [ 1; 2; 4092; 4092; 1813 ] do
        equal "append" (append p job data.[at .. at + size - 1]) 0L
        at <- at + size
    equal "all sent" at data.Length
    equal "nothing before commit" (take ()) None
    equal "commit" (commit p job) 0L
    match take () with
    | None -> failwith "no output"
    | Some output ->
        let path = Path.GetTempFileName()
        try
            File.WriteAllBytes(path, output)
            equal "file" (File.ReadAllBytes path) data
        finally File.Delete path
    equal "taken once" (take ()) None)

test "append does not keep the request buffer" (fun () ->
    let p, take = PrintGrant.create 16
    let job = start p
    let request = Array.append (idBytes job) [| 1uy; 2uy |]
    equal "append" (send p 3L request) 0L
    Array.fill request 0 request.Length 0xCCuy
    equal "commit" (commit p job) 0L
    equal "bytes" (take ()) (Some [| 1uy; 2uy |]))

test "malformed requests change nothing" (fun () ->
    let p, take = PrintGrant.create 64
    let job = start p
    equal "append" (append p job [| 7uy |]) 0L
    let big = Array.append (idBytes job) (Array.zeroCreate 5000)
    for op in 1L .. 5L do
        for length in [ Int64.MinValue; -1L; 4097L; 0x100000004L; 0x100000005L; Int64.MaxValue ] do
            equal (sprintf "op %d length %d" op length) (p.Call op big length) invalid
    for length in [ 1L; 4L; 4096L ] do equal "availability" (p.Call 1L big length) invalid
    for op in [ 2L; 4L; 5L ] do
        for length in [ 0L; 3L; 5L; 4096L ] do
            equal (sprintf "op %d length %d" op length) (p.Call op big length) invalid
    for length in 0L .. 4L do equal "append without payload" (p.Call 3L big length) invalid
    for op in [ Int64.MinValue; -1L; 0L; 6L; 0x100000002L; Int64.MaxValue ] do
        for length in [ 0L; 4L; 5L ] do
            equal (sprintf "op %d" op) (p.Call op big length) invalid
    equal "commit" (commit p job) 0L
    equal "job intact" (take ()) (Some [| 7uy |]))

test "one job at a time" (fun () ->
    let p, take = PrintGrant.create 64
    let job = start p
    let buffer = Array.create 4 0xEEuy
    equal "second begin" (send p 2L buffer) busy
    equal "buffer untouched" buffer (Array.create 4 0xEEuy)
    equal "append" (append p job [| 1uy |]) 0L
    equal "commit" (commit p job) 0L
    equal "first job intact" (take ()) (Some [| 1uy |]))

test "cancel" (fun () ->
    let p, take = PrintGrant.create 4
    let first = start p
    equal "append" (append p first [| 1uy; 2uy; 3uy; 4uy |]) 0L
    equal "cancel" (cancel p first) 0L
    equal "commit after cancel" (commit p first) stale
    equal "no output" (take ()) None
    let second = start p
    equal "quota restored" (append p second [| 9uy; 8uy; 7uy; 6uy |]) 0L
    equal "commit" (commit p second) 0L
    equal "only the second job" (take ()) (Some [| 9uy; 8uy; 7uy; 6uy |]))

test "stale and forged job IDs" (fun () ->
    let p, take = PrintGrant.create 64
    let refused label job =
        equal (label + " append") (append p job [| 66uy |]) stale
        equal (label + " commit") (commit p job) stale
        equal (label + " cancel") (cancel p job) stale
    for job in [ 0u; 1u; UInt32.MaxValue ] do refused "no job" job
    let old = start p
    equal "cancel" (cancel p old) 0L
    refused "canceled" old
    let job = start p
    for forged in [ 0u; old; job + 1u; job ||| 0x80000000u; job ||| 0x01000000u; UInt32.MaxValue ] do
        refused "forged" forged
    equal "append" (append p job [| 5uy |]) 0L
    equal "commit" (commit p job) 0L
    refused "committed" job
    equal "active job unharmed" (take ()) (Some [| 5uy |]))

test "job IDs are fresh and never wrap" (fun () ->
    let p, take = PrintGrant.create 1
    let mutable seen = Set.empty
    for i in 1 .. 1000 do
        let job = start p
        equal "fresh" (seen.Contains job) false
        seen <- seen.Add job
        if i % 3 = 0 then
            equal "commit" (commit p job) 0L
            take () |> ignore
        elif i % 3 = 1 then equal "quota" (append p job [| 1uy; 2uy |]) quotaExceeded
        else equal "cancel" (cancel p job) 0L
    equal "last ID" (PrintGrant.nextJob 0x7FFFFFFEL) 0x7FFFFFFFL
    equal "exhausted" (PrintGrant.nextJob 0x7FFFFFFFL) 0L)

test "quota over several writes" (fun () ->
    let p, take = PrintGrant.create 10
    let job = start p
    equal "first" (append p job (pattern 6 1)) 0L
    equal "second" (append p job (pattern 3 1)) 0L
    equal "one byte over" (append p job (pattern 2 1)) quotaExceeded
    equal "job is gone" (append p job [| 1uy |]) stale
    equal "no partial commit" (commit p job) stale
    equal "no output" (take ()) None
    let exact = start p
    equal "first half" (append p exact (pattern 5 2)) 0L
    equal "exact fit" (append p exact (pattern 5 3)) 0L
    equal "commit" (commit p exact) 0L
    equal "bytes" (take ()) (Some (Array.append (pattern 5 2) (pattern 5 3))))

test "quota in one write and at the maximum" (fun () ->
    let small, takeSmall = PrintGrant.create 1
    let job = start small
    equal "over" (append small job (pattern 4092 1)) quotaExceeded
    equal "no partial commit" (commit small job) stale
    equal "no output" (takeSmall ()) None
    let p, take = PrintGrant.create 1048576
    let data = pattern 1048576 4
    let fill job =
        for chunk in Array.chunkBySize 4092 data do
            if append p job chunk <> 0L then failwith "append within quota"
    let over = start p
    fill over
    equal "one byte over" (append p over [| 1uy |]) quotaExceeded
    let job = start p
    fill job
    equal "commit" (commit p job) 0L
    equal "all bytes" (take () = Some data) true)

test "the mailbox holds one job" (fun () ->
    let p, take = PrintGrant.create 8
    let first = start p
    equal "append" (append p first [| 1uy |]) 0L
    equal "commit" (commit p first) 0L
    for _ in 1 .. 3 do equal "begin while full" (tryBegin p) busy
    equal "commit again" (commit p first) stale
    equal "cancel after commit" (cancel p first) stale
    equal "still available" (available p) 0L
    let output = take ()
    equal "first" output (Some [| 1uy |])
    let second = start p
    equal "append" (append p second [| 2uy; 3uy |]) 0L
    equal "taken bytes are not staging" output (Some [| 1uy |])
    equal "commit" (commit p second) 0L
    equal "second" (take ()) (Some [| 2uy; 3uy |])
    // A document without data is still a committed document.
    let empty = start p
    equal "commit empty" (commit p empty) 0L
    equal "empty fills the mailbox" (tryBegin p) busy
    equal "empty" (take ()) (Some [||]))

let refusesAll (p: NtResources.Provider) job =
    equal "availability" (available p) denied
    equal "begin" (tryBegin p) denied
    equal "append" (append p job [| 1uy |]) denied
    equal "commit" (commit p job) denied
    equal "cancel" (cancel p job) denied
    equal "unknown op" (send p 99L [||]) denied
    equal "bad length" (p.Call 3L [||] -1L) denied

test "closing cancels an unfinished job" (fun () ->
    let p, take = PrintGrant.create 8
    let job = start p
    equal "append" (append p job [| 1uy |]) 0L
    p.Close ()
    refusesAll p job
    p.Close ()
    refusesAll p job
    equal "no output" (take ()) None)

test "closing keeps a committed job for the owner" (fun () ->
    let p, take = PrintGrant.create 8
    let job = start p
    equal "append" (append p job [| 1uy; 2uy |]) 0L
    equal "commit" (commit p job) 0L
    p.Close ()
    refusesAll p job
    equal "output" (take ()) (Some [| 1uy; 2uy |])
    equal "once" (take ()) None
    refusesAll p job)

test "grants are isolated" (fun () ->
    let a, takeA = PrintGrant.create 4
    let b, takeB = PrintGrant.create 8
    let jobB = start b
    equal "B's job in A" (append a jobB [| 1uy |]) stale
    equal "B's job in A" (commit a jobB) stale
    let jobA = start a
    equal "A" (append a jobA [| 0xAAuy |]) 0L
    equal "B" (append b jobB (Array.create 8 0xBBuy)) 0L
    equal "A over its own quota" (append a jobA (Array.create 4 0xAAuy)) quotaExceeded
    let jobA = start a
    equal "A" (append a jobA [| 0xA1uy |]) 0L
    equal "commit A" (commit a jobA) 0L
    equal "B has no output" (takeB ()) None
    a.Close ()
    equal "B is open" (available b) 0L
    equal "commit B" (commit b jobB) 0L
    equal "B's bytes" (takeB ()) (Some (Array.create 8 0xBBuy))
    equal "A's bytes" (takeA ()) (Some [| 0xA1uy |]))

let raw1 = "RAW1"B

/// The text printed while body runs.
let printed (body: unit -> unit) =
    console.Clear() |> ignore
    body ()
    console.ToString()

let optIn () =
    match PrintOutput.fromConfig raw1 with
    | Some p -> p
    | None -> failwith "RAW1 was refused"

test "output needs the exact opt-in" (fun () ->
    let refused =
        [ [||]; "R"B; "RAW"B; "RAW1\000"B; "RAW1\n"B; " RAW1"B; "RAW1RAW1"B; "raw1"B; "1WAR"B
          Array.zeroCreate 4; Array.create 4 0xFFuy ]
        @ [ for at in 0 .. 3 do
              for bit in 0 .. 7 ->
                  Array.mapi (fun i b -> if i = at then b ^^^ (1uy <<< bit) else b) raw1 ]
    let text = printed (fun () ->
        for config in refused do
            equal (sprintf "config %A" config) (PrintOutput.fromConfig config |> Option.isNone) true
        equal "RAW1" (available (optIn ())) 0L)
    equal "silent" text "")

test "a committed job prints once, at close" (fun () ->
    let p = optIn ()
    let mutable job = 0u
    let before = printed (fun () ->
        job <- start p
        equal "append" (append p job [| 0x52uy; 0x42uy; 0x54uy; 0uy |]) 0L
        equal "append" (append p job [| 0xFFuy; 0x0Duy; 0x0Auy |]) 0L
        equal "commit" (commit p job) 0L
        equal "one job per launch" (tryBegin p) busy)
    equal "nothing before close" before ""
    equal "line" (printed p.Close) "PRINT-DATA 52425400ff0d0a\n"
    let after = printed (fun () ->
        refusesAll p job
        p.Close ()
        refusesAll p job)
    equal "nothing after close" after "")

test "canceled and unfinished jobs never print" (fun () ->
    let secret = Array.create 8 0xA5uy
    let abandon (finish: NtResources.Provider -> uint32 -> unit) =
        let p = optIn ()
        let text = printed (fun () ->
            let job = start p
            equal "append" (append p job secret) 0L
            finish p job
            p.Close ()
            p.Close ())
        equal "silent" text ""
    abandon (fun _ _ -> ())
    abandon (fun p job -> equal "cancel" (cancel p job) 0L)
    abandon (fun p job ->
        equal "over quota" (append p job (Array.create 89 0xA5uy)) quotaExceeded
        equal "commit" (commit p job) stale)
    // A later, shorter job carries none of the canceled bytes.
    let p = optIn ()
    let text = printed (fun () ->
        let first = start p
        equal "append" (append p first secret) 0L
        equal "cancel" (cancel p first) 0L
        let second = start p
        equal "append" (append p second [| 1uy |]) 0L
        equal "commit" (commit p second) 0L
        p.Close ())
    equal "only the second job" text "PRINT-DATA 01\n")

test "output size limits" (fun () ->
    let data = pattern 96 3
    let p = optIn ()
    let text = printed (fun () ->
        let over = start p
        equal "97 bytes" (append p over (pattern 97 3)) quotaExceeded
        let job = start p
        equal "96 bytes" (append p job data) 0L
        equal "commit" (commit p job) 0L
        p.Close ())
    equal "full line" text ("PRINT-DATA " + Convert.ToHexString(data).ToLowerInvariant() + "\n")
    let p = optIn ()
    let text = printed (fun () ->
        equal "commit empty" (commit p (start p)) 0L
        p.Close ())
    equal "empty job" text "PRINT-DATA \n")

test "zero-copy shared buffer handoff (0 commit copies)" (fun () ->
    let p, takeSlice, stats, handoff = PrintGrant.createZeroCopy 65536
    // 1. Direct shared buffer handoff: owner gets the exact same buffer reference (0 copies!)
    let shared = pattern 8192 17
    let job1 = handoff shared 128 4096
    equal "handoff job ID" (job1 > 0L) true
    equal "busy while mailbox full" (handoff shared 0 16) busy
    match takeSlice () with
    | None -> failwith "missing shared print slice"
    | Some s ->
        equal "exact buffer identity (0 copies)" (obj.ReferenceEquals(s.Data, shared)) true
        equal "exact offset" s.Offset 128
        equal "exact length" s.Length 4096
    // 2. Multi-chunk append + commit also performs 0 commit copies via PrintSlice ownership transfer
    let job2 = start p
    let c1 = pattern 4092 21
    let c2 = pattern 1000 22
    equal "append 1" (append p job2 c1) 0L
    equal "append 2" (append p job2 c2) 0L
    equal "commit 2" (commit p job2) 0L
    match takeSlice () with
    | None -> failwith "missing committed print slice"
    | Some s ->
        equal "slice offset" s.Offset 0
        equal "slice length" s.Length (c1.Length + c2.Length)
        equal "slice bytes" (Array.sub s.Data 0 s.Length) (Array.append c1 c2)
    let handoffs, commitCopies = stats ()
    equal "zero-copy handoffs" handoffs 2L
    equal "zero commit copies" commitCopies 0L
    p.Close ()
    equal "handoff refused after close" (handoff shared 0 16) denied)

let mutable failed = 0
for name, body in tests do
    try
        body ()
        printfn "ok    %s" name
    with e ->
        failed <- failed + 1
        printfn "FAIL  %s: %s" name e.Message
printfn "print grant: %d tests, %d checks, %d failed" tests.Count checks failed
exit (if failed = 0 then 0 else 1)
