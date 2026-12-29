// Run through test_device_grant.sh: these loads resolve in its temporary
// directory, beside the freshly generated Device module. device_grant.fs is the
// production file; HOST_TEST leaves out only its hardware half.
#load "Wire.fs"
#load "Device.protocol.g.fs"
#load "device_grant.fs"

let mutable passed = 0
let mutable failed = 0

let check name ok =
    if ok then passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" name

let minInt = System.Int32.MinValue
let maxInt = System.Int32.MaxValue
let abi = Device.MessageCodec.abi

let frameOf abi id (words: int list) =
    let frame = Wire.create abi id words.Length
    words |> List.iteri (fun i word -> Wire.put frame i word)
    frame

let decode frame = Device.MessageCodec.tryDecode frame
// What a client's record must pass before the broker acts on it.
let accepted frame =
    match decode frame with
    | Some message -> DeviceGrant.allowed message
    | None -> false

// ---- Wire: identity, layout and round trip ----
let samples =
    [ Device.Read32 4, 1, [ 4 ]
      Device.Write32(4, minInt), 2, [ 4; minInt ]
      Device.Put(4092, -1), 3, [ 4092; -1 ]
      Device.Get 8, 4, [ 8 ]
      Device.Transfer(16, 32), 5, [ 16; 32 ]
      Device.Result(-3, maxInt), 6, [ -3; maxInt ] ]

for message, id, words in samples do
    let frame = Device.MessageCodec.encode message
    check (sprintf "%A: header" message) (Wire.abi frame = abi && Wire.id frame = id && Wire.kind frame = 0)
    check (sprintf "%A: words" message) ([ for i in 0 .. Wire.count frame - 1 -> Wire.word frame i ] = words)
    check (sprintf "%A: round trip" message) (decode frame = Some message)
    check (sprintf "%A: decodes from raw words" message) (decode (frameOf abi id words) = Some message)

    for wrong in [ 0L; abi + 1L; abi - 1L; ~~~abi; abi ^^^ 0x100000000L ] do
        check (sprintf "%A: ABI %d refused" message wrong) (decode (frameOf wrong id words) = None)

    // Truncated and oversized records, up to the largest a frame can hold.
    for count in 0 .. 13 do
        if count <> words.Length then
            let resized = List.init count (fun i -> if i < words.Length then words.[i] else 0)
            check (sprintf "%A: %d words refused" message count) (decode (frameOf abi id resized) = None)

    let withBuffer = frameOf abi id words
    Wire.attachBuffer withBuffer (Wire.wrapBuffer 1)
    check (sprintf "%A: attached buffer refused" message) (decode withBuffer = None)
    let withChannel = frameOf abi id words
    Wire.attachChannel withChannel (Wire.wrapChannel<unit> 1L 2L)
    check (sprintf "%A: attached channel refused" message) (decode withChannel = None)

for id in [ minInt; -6; -5; -1; 0; 7; maxInt ] do
    for count in 0 .. 3 do
        check (sprintf "id %d with %d words refused" id count) (decode (frameOf abi id (List.replicate count 4)) = None)

// ---- Transfer range ----
let transfer offset size = accepted (frameOf abi 5 [ offset; size ])

for name, offset, size in
    [ "first word", 0, 4
      "whole page", 0, 4096
      "last word", 4092, 4
      "tail of page", 2048, 2048 ] do
    check ("transfer accepted: " + name) (transfer offset size)

for name, offset, size in
    [ "zero size", 0, 0
      "zero size at last word", 4092, 0
      "negative size", 0, -4
      "misaligned offset", 2, 4
      "misaligned size", 0, 6
      "negative offset", -4, 4
      "offset at end of page", 4096, 4
      "empty at end of page", 4096, 0
      "one word past the page", 0, 4100
      "last word plus one", 4092, 8
      "whole page from second word", 4, 4096
      "sum wraps negative", 4, 0x7FFFFFFC
      "sum wraps from last word", 4092, 0x7FFFFFFC
      "sum wraps to zero", 0x7FFFFFFC, -0x7FFFFFFC
      "minimum size", 0, minInt
      "minimum offset", minInt, 4
      "minimum both", minInt, minInt ] do
    check ("transfer refused: " + name) (not (transfer offset size))

// The same rule restated in 64 bits, where nothing can wrap.
let edges =
    [ minInt; minInt + 4; -4096; -4; -1; 0; 1; 2; 3; 4; 5; 8; 2048; 4088; 4091; 4092; 4093; 4095
      4096; 4097; 4100; 8192; 0x7FFFFFFC; maxInt ]
for offset in edges do
    for size in edges do
        let first, length = int64 offset, int64 size
        let expected =
            first >= 0L && length > 0L && first % 4L = 0L && length % 4L = 0L && first + length <= 4096L
        check (sprintf "transfer (%d, %d) = %b" offset size expected) (transfer offset size = expected)

// ---- Offsets of reads and writes ----
for offset in edges @ [ 0x24; 0x64; 0x80; 0x88; 0x90; 0x98 ] do
    let inPage = List.contains offset [ 0; 4; 8; 2048; 4088; 4092; 0x24; 0x64; 0x80; 0x88; 0x90; 0x98 ]
    check (sprintf "Read32 %d" offset) (accepted (frameOf abi 1 [ offset ]) = (offset = 0 || offset = 4))
    check (sprintf "Write32 %d" offset) (accepted (frameOf abi 2 [ offset; 1 ]) = (offset = 4))
    check (sprintf "Put %d" offset) (accepted (frameOf abi 3 [ offset; 1 ]) = inPage)
    check (sprintf "Get %d" offset) (accepted (frameOf abi 4 [ offset ]) = inPage)

check "a client may not send Result" (not (accepted (frameOf abi 6 [ 0; 0 ])))

// ---- Lease admission ----
let owner, stranger = 0x100000007L, 0x200000007L
let phases =
    [ DeviceGrant.phaseIdle; DeviceGrant.phaseActive; DeviceGrant.phaseBusy
      DeviceGrant.phaseQuarantined; DeviceGrant.phaseClosed ]
check "phases are distinct" ((List.distinct phases).Length = 5)

for phase in phases do
    check (sprintf "current lease in phase %d" phase)
        (DeviceGrant.admits owner owner phase 1L 1L = (phase = DeviceGrant.phaseActive))
    check (sprintf "stranger in phase %d" phase) (not (DeviceGrant.admits owner stranger phase 1L 1L))

// Acquire is epoch 1, retire is 2, and the next acquire is 3.
check "first lease refused once retired" (not (DeviceGrant.admits owner owner DeviceGrant.phaseIdle 2L 1L))
check "first lease refused after handoff" (not (DeviceGrant.admits owner owner DeviceGrant.phaseActive 3L 1L))
check "second lease admitted after handoff" (DeviceGrant.admits owner owner DeviceGrant.phaseActive 3L 3L)
check "future generation refused" (not (DeviceGrant.admits owner owner DeviceGrant.phaseActive 3L 4L))
check "generation compared in 64 bits" (not (DeviceGrant.admits owner owner DeviceGrant.phaseActive 0x100000001L 1L))
check "old owner refused after move" (not (DeviceGrant.admits stranger owner DeviceGrant.phaseActive 1L 1L))

// ---- Final cleanup: one failure of any kind retains the resources ----
for phase in phases do
    for masked in [ false; true ] do
        for stopped in [ false; true ] do
            let quiet = phase = DeviceGrant.phaseIdle && masked && stopped
            check (sprintf "vector free: phase %d, masked %b, stopped %b" phase masked stopped)
                (DeviceGrant.quiesced phase masked stopped = quiet)
            for freed in [ false; true ] do
                check (sprintf "page free: phase %d, masked %b, stopped %b, vector freed %b" phase masked stopped freed)
                    (DeviceGrant.mayFreePages phase masked stopped freed = (quiet && freed))

check "clean close frees the pages" (DeviceGrant.mayFreePages DeviceGrant.phaseIdle true true true)
check "quarantined close retains the pages" (not (DeviceGrant.mayFreePages DeviceGrant.phaseQuarantined true true true))
check "failed interrupt stop retains the pages" (not (DeviceGrant.mayFreePages DeviceGrant.phaseIdle true false true))
check "failed vector free retains the pages" (not (DeviceGrant.mayFreePages DeviceGrant.phaseIdle true true false))

printfn "device grant: %d passed, %d failed" passed failed
if failed > 0 then exit 1
