#load "../../rbt-compiler/ipc/MemPipe.fs"
#load "../../rbt-compiler/ipc/LinuxMemPipe.fs"
#load "../os/mem_pipe.fs"

open System
open Rbt.Ipc.MemPipe
open Rbt.Ipc.LinuxMemPipe

let mutable passed = 0
let mutable failed = 0

let check name cond =
    if cond then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

// 1. In-memory paged backing (simulating UserProcess KPtr[] pages)
let testPagedPipe () =
    let chunkSize = 4096
    let chunkCount = 4 // Peer A owns 2 chunks (8 KiB), Peer B owns 2 chunks (8 KiB)
    let totalBytes = computeRegionBytes chunkSize chunkCount
    check "computeRegionBytes > 0" (totalBytes > chunkSize * chunkCount)
    let pageCount = (totalBytes + 4095) / 4096
    let pages = Array.init pageCount (fun _ -> Array.zeroCreate<byte> 4096)
    let futexWait (_off: int) (_exp: int) (_tmo: int) = 0
    let futexWake (_off: int) (_max: int) = 0
    let b = OsMemPipe.createBackingFromPages pages totalBytes futexWait futexWake
    match initRegion b chunkSize chunkCount, attachPeerA b, attachPeerB b with
    | Ok (), Ok epA, Ok epB ->
        // 1a. Scalar + small bytes round-trip
        let w = beginWrite epA 42u
        writeU8 w 0x7Fuy
        writeI32 w -123456
        writeI64 w 0x0123456789ABCDEFL
        let payload = [| 1uy; 2uy; 3uy; 4uy; 5uy |]
        writeBytes w payload 0 payload.Length
        match commit w with
        | Ok n -> check "small commit bytes" (n = 1 + 4 + 8 + 5)
        | Error e -> check ("small commit err: " + e) false
        match readMessage epB 0 with
        | Ok (Some r) ->
            check "small kind=42" (r.Kind = 42u)
            check "readU8" (readU8 r = Ok 0x7Fuy)
            check "readI32" (readI32 r = Ok -123456)
            check "readI64" (readI64 r = Ok 0x0123456789ABCDEFL)
            let dst = Array.zeroCreate<byte> 5
            check "readBytesExact" (readBytesExact r dst 0 5 = Ok ())
            check "readBytes match" (dst = payload)
            release r
        | _ -> check "small readMessage failed" false

        // 1b. Zero-byte message
        check "empty commit" (writeMessageBytes epA 9u [||] = Ok 0)
        match readMessageBytes epB 0 with
        | Ok (Some (9u, data)) -> check "empty read" (data.Length = 0)
        | _ -> check "empty read failed" false

        // 1c. Multi-chunk chain within pool (7 KiB across 2x 4 KiB chunks)
        let big7k = Array.init 7000 (fun i -> byte ((i * 37 + 11) &&& 0xFF))
        check "7k commit" (writeMessageBytes epB 7u big7k = Ok 7000)
        match readMessageBytes epA 0 with
        | Ok (Some (7u, got)) -> check "7k exact match" (got = big7k)
        | _ -> check "7k read failed" false

        // 1d. Return-ring recycling stress (100 messages over only 2 owned chunks!)
        let mutable recycleOk = true
        for iter = 0 to 99 do
            let msg = Array.init 5000 (fun i -> byte ((i + iter) &&& 0xFF))
            match writeMessageBytes epA (uint32 iter) msg with
            | Error _ -> recycleOk <- false
            | Ok _ ->
                match readMessageBytes epB 0 with
                | Ok (Some (k, got)) when k = uint32 iter && got = msg -> ()
                | _ -> recycleOk <- false
        check "return-ring recycle 100x5k" recycleOk

        // 1e. Close propagation
        close epA
        check "closed visible on peerB" (isClosed epB)
        check "readMessage EOF after close" (match readMessage epB 0 with Ok None -> true | _ -> false)
    | _ ->
        check "init/attach paged pipe failed" false

// 2. Streaming FlagMore across threads with tiny chunk pool (pool = 8 KiB, msg = 100 KiB!)
let testStreamingLinuxMemfd () =
    match createPair "rbt-mempipe-test" 4096 4 with
    | Error e -> check ("createPair failed: " + e) false
    | Ok (pipeA, childFd) ->
        use _a = pipeA
        match attachFd childFd true true with
        | Error e ->
            closeChildFd childFd
            check ("attachFd failed: " + e) false
        | Ok pipeB ->
            use _b = pipeB
            let streamSize = 100000 // 12x larger than peer's 8 KiB owned pool!
            let sent = Array.init streamSize (fun i -> byte ((i * 13 + 7) &&& 0xFF))
            let mutable recvRes : Result<(uint32 * byte[]) option, string> = Error "not run"
            let t = System.Threading.Thread(fun () ->
                recvRes <- readMessageBytes pipeB.Endpoint 5000)
            t.Start()
            let wrRes = writeMessageBytes pipeA.Endpoint 99u sent
            t.Join(10000) |> ignore
            check "stream 100k commit" (wrRes = Ok streamSize)
            match recvRes with
            | Ok (Some (99u, got)) ->
                check "stream 100k exact length" (got.Length = streamSize)
                check "stream 100k exact bytes" (got = sent)
            | other ->
                check ("stream 100k recv failed: " + string other) false

            // Echo reply B -> A
            let reply = Array.init 50000 (fun i -> byte ((i * 5 + 3) &&& 0xFF))
            let mutable echoRes : Result<(uint32 * byte[]) option, string> = Error "not run"
            let t2 = System.Threading.Thread(fun () ->
                echoRes <- readMessageBytes pipeA.Endpoint 5000)
            t2.Start()
            let wr2 = writeMessageBytes pipeB.Endpoint 100u reply
            t2.Join(10000) |> ignore
            check "echo 50k commit" (wr2 = Ok 50000)
            match echoRes with
            | Ok (Some (100u, got)) -> check "echo 50k exact bytes" (got = reply)
            | other -> check ("echo 50k recv failed: " + string other) false

testPagedPipe ()
testStreamingLinuxMemfd ()
printfn "[MEM-PIPE] PASS=%d FAIL=%d" passed failed
if failed > 0 then exit 1
