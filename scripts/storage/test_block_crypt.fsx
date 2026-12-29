// Run: dotnet fsi --define:HOST_TEST --exec scripts/storage/test_block_crypt.fsx
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/BlockXts.fs" "../../lib/storage/BlockCrypt.fs"

open System
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open BlockClient

let equal name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let ok name result = equal name (Ok ()) result

/// In-memory parent. Capacity counts blocks. An optional gate holds two transfers
/// inside parent I/O until both arrive; it times out rather than deadlocking.
type Parent(capacity: int64, blockSize: int, writable: bool) =
    let sectors = ConcurrentDictionary<int64, byte[]>()
    let mutable attempts = 0
    let mutable missed = false

    member val Live = true with get, set
    member val Fault: BlockError option = None with get, set
    member val Gate: Barrier option = None with get, set
    /// Runs inside a parent read, after the buffer is filled.
    member val OnRead: (unit -> unit) option = None with get, set
    member _.Attempts = Volatile.Read(&attempts)
    member _.Missed = Volatile.Read(&missed)
    member _.Raw(sector: int64) : byte[] =
        match sectors.TryGetValue sector with
        | true, data -> Array.copy data
        | _ -> Array.zeroCreate blockSize
    member _.SetRaw(sector: int64, data: byte[]) = sectors.[sector] <- Array.copy data

    member private p.Enter() : Result<unit, BlockError> =
        Interlocked.Increment(&attempts) |> ignore
        if not p.Live then Error Revoked
        else match p.Fault with Some e -> Error e | None -> Ok ()

    member private p.Check(sector: int64, data: byte[]) : Result<unit, BlockError> =
        match p.Enter() with
        | Error e -> Error e
        | Ok () when sector < 0L || sector >= capacity -> Error OutOfBounds
        | Ok () when data.Length <> blockSize -> Error InvalidArg
        | Ok () -> Ok ()

    member private p.Rendezvous() =
        match p.Gate with
        | Some gate -> if not (gate.SignalAndWait 5000) then Volatile.Write(&missed, true)
        | None -> ()

    member p.Device : Device =
        { Capacity = capacity
          BlockSize = blockSize
          Writable = writable
          IsLive = fun () -> p.Live
          Read = fun sector data ->
            match p.Check(sector, data) with
            | Error e -> Error e
            | Ok () ->
                let raw = p.Raw sector
                Array.blit raw 0 data 0 blockSize
                p.Rendezvous() // Both buffers are filled before either is decrypted.
                match p.OnRead with
                | Some callback -> callback ()
                | None -> ()
                Ok ()
          Write = fun sector data ->
            match p.Check(sector, data) with
            | Error e -> Error e
            | Ok () when not writable -> Error Denied
            | Ok () ->
                p.Rendezvous() // Both buffers are encrypted before either is stored.
                p.SetRaw(sector, data)
                Ok ()
          Flush = fun () ->
            match p.Enter() with
            | Error e -> Error e
            | Ok () -> if writable then Ok () else Error Denied }

let newKey () = Array.init 64 byte

let openWith (key: byte[]) (parent: Parent) : Device * (unit -> unit) =
    match BlockCrypt.create parent.Device key with
    | Ok opened -> opened
    | Error e -> failwithf "create: %A" e

let openCrypt parent = openWith (newKey ()) parent

let read name (device: Device) sector =
    let data = Array.create device.BlockSize 0xCCuy
    ok name (device.Read sector data)
    data

let knownAnswer () =
    let sector = 0x0102030405060708L
    let plain = Array.init 32 byte
    let cipher = Convert.FromHexString "d4ac081e5899b06da220a50ce9a83ec49a27eb5cdc184ae457352db323a40ee6"
    let parent = Parent(sector + 1L, 32, true)
    let key = newKey ()
    let device, close = openWith key parent
    equal "caller key unchanged" (newKey ()) key
    Array.Clear key // The device must own its key material.
    equal "capacity" (sector + 1L) device.Capacity
    equal "block size" 32 device.BlockSize
    equal "writable" true device.Writable
    equal "live" true (device.IsLive ())

    let input = Array.copy plain
    ok "KAT write" (device.Write sector input)
    equal "write buffer unchanged" plain input
    equal "KAT ciphertext" cipher (parent.Raw sector)
    parent.SetRaw(sector, cipher)
    equal "KAT decrypt" plain (read "KAT read" device sector)
    equal "read leaves ciphertext" cipher (parent.Raw sector)
    ok "flush" (device.Flush ())
    close ()

let distinctSectors () =
    for size in [ 16; 17; 31; 37; 512; 4096 ] do
        let parent = Parent(4L, size, true)
        let device, close = openCrypt parent
        let plain = Array.init size (fun i -> byte (i * 7))
        for sector in 0L .. 3L do ok "write" (device.Write sector plain)
        let raw = [ for sector in 0L .. 3L -> parent.Raw sector ]
        equal "ciphertexts differ by sector" 4 (raw |> List.distinct |> List.length)
        equal "no plaintext stored" false (List.contains plain raw)
        for sector in 0L .. 3L do equal "round trip" plain (read "read" device sector)
        close ()

let largestBlock () =
    let size = 16 * 1024 * 1024
    let parent = Parent(1L, size, true)
    let device, close = openCrypt parent
    let plain = Array.init size (fun i -> byte (i * 7 + i / 256))
    ok "write" (device.Write 0L plain)
    equal "encrypted" false (parent.Raw 0L = plain)
    equal "round trip" true (read "read" device 0L = plain)
    close ()

let together (first: unit -> Result<unit, BlockError>) (second: unit -> Result<unit, BlockError>) =
    let start (work: unit -> Result<unit, BlockError>) =
        Task.Factory.StartNew(Func<Result<unit, BlockError>>(work), TaskCreationOptions.LongRunning)
    let a, b = start first, start second
    if not (Task.WaitAll([| a :> Task; b :> Task |], 20000)) then failwith "concurrent operations timed out"
    ok "first concurrent operation" a.Result
    ok "second concurrent operation" b.Result

let concurrent () =
    let size = 4096
    let parent, reference = Parent(4L, size, true), Parent(4L, size, true)
    let device, close = openCrypt parent
    let serial, closeSerial = openCrypt reference
    use gate = new Barrier(2)
    parent.Gate <- Some gate
    let overlapped name first second =
        together first second
        equal (name + " overlap in parent I/O") false parent.Missed

    for round in 0 .. 31 do
        let plain = Array.init 3 (fun n -> Array.init size (fun i -> byte (i * 3 + round * 5 + n * 101)))
        for n in 0 .. 2 do ok "serial write" (serial.Write (int64 n) plain.[n])

        overlapped "writes" (fun () -> device.Write 0L plain.[0]) (fun () -> device.Write 1L plain.[1])
        for sector in 0L .. 1L do
            equal "concurrent ciphertext" (reference.Raw sector) (parent.Raw sector)

        let a, b = Array.zeroCreate<byte> size, Array.zeroCreate<byte> size
        overlapped "reads" (fun () -> device.Read 0L a) (fun () -> device.Read 1L b)
        equal "concurrent read 0" plain.[0] a
        equal "concurrent read 1" plain.[1] b

        Array.Clear a
        overlapped "read and write" (fun () -> device.Read 0L a) (fun () -> device.Write 2L plain.[2])
        equal "read during write" plain.[0] a
        equal "write during read" (reference.Raw 2L) (parent.Raw 2L)
    close ()
    closeSerial ()

let invalidCreate () =
    let rejects name (parent: Parent) key =
        match BlockCrypt.create parent.Device key with
        | Error e -> equal name InvalidArg e
        | Ok (_, close) -> close (); failwithf "%s: accepted" name
    for size in [ -1; 0; 1; 15; 16 * 1024 * 1024 + 1; Int32.MaxValue ] do
        rejects (sprintf "block size %d" size) (Parent(4L, size, true)) (newKey ())
    for capacity in [ Int64.MinValue; -1L; 0L ] do
        rejects (sprintf "capacity %d" capacity) (Parent(capacity, 32, true)) (newKey ())
    for length in [ 0; 16; 32; 63; 65; 128 ] do
        rejects (sprintf "key length %d" length) (Parent(4L, 32, true)) (Array.init length byte)
    let half = Array.init 32 byte
    rejects "repeated key halves" (Parent(4L, 32, true)) (Array.append half half)

let allFail name error (device: Device) =
    equal (name + " read") (Error error) (device.Read 0L (Array.zeroCreate device.BlockSize))
    equal (name + " write") (Error error) (device.Write 0L (Array.zeroCreate device.BlockSize))
    equal (name + " flush") (Error error) (device.Flush ())

let badTransfers () =
    let parent = Parent(4L, 32, true)
    let device, close = openCrypt parent
    let plain = Array.init 32 byte
    for sector in 0L .. 3L do ok "seed" (device.Write sector plain)
    let before = [ for sector in 0L .. 3L -> parent.Raw sector ]
    for sector in [ Int64.MinValue; -1L; 4L; Int64.MaxValue ] do
        equal "read bounds" (Error OutOfBounds) (device.Read sector (Array.zeroCreate 32))
        equal "write bounds" (Error OutOfBounds) (device.Write sector plain)
    for length in [ 0; 16; 31; 33; 64 ] do
        equal "read length" (Error InvalidArg) (device.Read 0L (Array.zeroCreate length))
        equal "write length" (Error InvalidArg) (device.Write 0L (Array.zeroCreate length))
        equal "read length before bounds" (Error InvalidArg) (device.Read 4L (Array.zeroCreate length))
        equal "write length before bounds" (Error InvalidArg) (device.Write 4L (Array.zeroCreate length))
    equal "rejected transfers store nothing" before [ for sector in 0L .. 3L -> parent.Raw sector ]
    close ()

let parentErrors () =
    for error in [ IoError; Denied; Revoked ] do
        let parent = Parent(4L, 32, true)
        let device, close = openCrypt parent
        parent.Fault <- Some error
        allFail (sprintf "parent %A" error) error device
        close ()

    let parent = Parent(4L, 32, true)
    let device, close = openCrypt parent
    parent.Live <- false
    equal "revoked is not live" false (device.IsLive ())
    allFail "revoked" Revoked device
    close ()

let readOnly () =
    let parent = Parent(4L, 32, false)
    let plain = Array.init 32 byte
    let source = Parent(4L, 32, true)
    let writer, closeWriter = openCrypt source
    ok "seed" (writer.Write 2L plain)
    let cipher = source.Raw 2L
    parent.SetRaw(2L, cipher)
    let device, close = openCrypt parent
    equal "not writable" false device.Writable
    equal "readonly read" plain (read "readonly read" device 2L)
    let attempts = parent.Attempts
    equal "readonly write" (Error Denied) (device.Write 2L plain)
    equal "denied before length and bounds" (Error Denied) (device.Write 4L [||])
    equal "readonly flush" (Error Denied) (device.Flush ())
    equal "denied without parent I/O" attempts parent.Attempts
    equal "readonly data unchanged" cipher (parent.Raw 2L)
    close ()
    closeWriter ()

let closed () =
    let parent = Parent(4L, 32, true)
    let device, close = openCrypt parent
    ok "write before close" (device.Write 0L (Array.init 32 byte))
    close ()
    close ()
    let attempts = parent.Attempts
    equal "closed is not live" false (device.IsLive ())
    allFail "closed" Revoked device
    equal "revoked before length and bounds" (Error Revoked) (device.Read 4L [||])
    equal "no parent I/O after close" attempts parent.Attempts

let closeDuringRead () =
    let parent = Parent(4L, 32, true)
    let device, close = openCrypt parent
    ok "seed" (device.Write 0L (Array.init 32 byte))
    parent.OnRead <- Some close
    let attempts = parent.Attempts
    let dst = Array.create 32 0xCCuy
    equal "read overlapping close" (Error Revoked) (device.Read 0L dst)
    equal "parent read happened" (attempts + 1) parent.Attempts
    equal "destination untouched" (Array.create 32 0xCCuy) dst
    equal "closed by callback" false (device.IsLive ())
    close ()

for name, test in
    [ "known answer", knownAnswer
      "distinct sectors", distinctSectors
      "largest block", largestBlock
      "concurrent", concurrent
      "invalid create", invalidCreate
      "bad transfers", badTransfers
      "parent errors", parentErrors
      "read-only", readOnly
      "close", closed
      "close during read", closeDuringRead ] do
    test ()
    printfn "ok %s" name
