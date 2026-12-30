// Host regression for the compiled NativeRender request path.
//   dotnet fsi --quiet --exec --define:HOST_TEST -I:$RBT_GPU_SRC test_native_render.fsx <native-render.so>
//
// The .so is the production x64 object plus test export wrappers. Linux grants no
// ring, so connect must fail closed; requests are formatted into ordinary memory
// and the inline ones are replayed through the real Render/1 service. The software
// device is a deterministic protocol oracle: this proves nothing about hardware,
// the RBT kernel, or grant delivery. Window/1 frames are likewise only formatted
// and parsed in ordinary memory, against the real RVL1 codec; nothing is sent.
#nowarn "9"
#load "../../../os/cap_rpc.fs"
#load "Core/Ir.fs" "Core/IrBinary.fs" "Core/Device.fs"
#load "Software/Memory.fs" "Software/Shader.fs" "Software/Execution.fs" "Software/Raster.fs" "Software/SoftwareDevice.fs"
#load "Render/Portable.fs" "Render/Protocol.fs" "Render/Codec.fs" "Render/Client.fs" "Render/Provider.fs" "Render/Service.fs"

open System
open System.IO
open System.Runtime.InteropServices
open Microsoft.FSharp.NativeInterop

module P = Rbt.Gpu.Render.Portable
module Service = Rbt.Gpu.Render.Service

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Native0 = delegate of unit -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Native1 = delegate of int64 -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Native3 = delegate of int64 * int64 * int64 -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Native4 = delegate of int64 * int64 * int64 * int64 -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Native5 = delegate of int64 * int64 * int64 * int64 * int64 -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Native6 = delegate of int64 * int64 * int64 * int64 * int64 * int64 -> int64

let library = NativeLibrary.Load(Path.GetFullPath fsi.CommandLineArgs.[1])
let bind<'D when 'D :> Delegate> name =
    Marshal.GetDelegateForFunctionPointer<'D>(NativeLibrary.GetExport(library, name))
let connect = bind<Native1> "test_connect"
let close = bind<Native0> "test_close"
let submit = bind<Native4> "test_submit"
let buffers = bind<Native5> "test_buffers"
let write = bind<Native5> "test_write"
let reply = bind<Native5> "test_reply"
let result = bind<Native6> "test_result"
let windowRequest = bind<Native3> "test_window_request"
let windowReply = bind<Native5> "test_window_reply"
let image = bind<Native6> "test_image"
let observers =
    [ for name in [ "test_backend"; "test_width"; "test_height" ] -> name, bind<Native0> name ]

let check name condition = if not condition then failwithf "native render: %s" name
let equal name expected actual =
    if actual <> expected then failwithf "native render: %s: expected %A, got %A" name expected actual

let pageBytes = 4096
let maxEnvelope = 4194304
let maxInline = 4076            // 4096 - 16-byte slot header - 4-byte serial
let magic = 0x31444e52u

let put (address: int64) (bytes: byte[]) = Marshal.Copy(bytes, 0, nativeint address, bytes.Length)
let get (address: int64) length =
    let bytes = Array.zeroCreate<byte> length
    Marshal.Copy(nativeint address, bytes, 0, length)
    bytes
let word (bytes: byte[]) offset = BitConverter.ToUInt32(bytes, offset)

/// Exactly what the portable writer emitted: untouched bytes differ between fills.
let written emit =
    let run (fill: byte) =
        let bytes = Array.create 1024 fill
        emit (P.newWriter bytes)
        bytes
    let zeros, ones = run 0uy, run 255uy
    let last = Array.zip zeros ones |> Array.findIndexBack (fun (a, b) -> a = b)
    Array.sub zeros 0 (last + 1)

let envelope (commands: byte[]) (grants: byte[] list) =
    let header = written (fun w -> P.beginEnvelope w commands.Length grants.Length 0L |> ignore)
    let sizes = grants |> List.map (fun grant -> BitConverter.GetBytes(uint32 grant.Length))
    let body = Array.concat ([ header ] @ sizes @ [ commands ] @ grants)
    Array.append body (Array.zeroCreate ((4 - body.Length % 4) % 4))

let bufferId = 1L
let createAndWrite size =
    written (fun w ->
        P.beginCommands w 2 |> ignore
        P.createBuffer w bufferId size 11 |> ignore
        P.writeBuffer w bufferId 0 |> ignore)
let writeAndRead size =
    written (fun w ->
        P.beginCommands w 2 |> ignore
        P.writeBuffer w bufferId 0 |> ignore
        P.readBuffer w bufferId size |> ignore)
let readOnly size =
    written (fun w ->
        P.beginCommands w 1 |> ignore
        P.readBuffer w bufferId size |> ignore)
let destroy =
    written (fun w ->
        P.beginCommands w 1 |> ignore
        P.destroyBuffer w bufferId |> ignore)

let pattern seed length = Array.init length (fun i -> byte (i * 37 + (i >>> 8) * 11 + seed))

/// A well-formed envelope of exactly `total` bytes.
let envelopeOf total =
    let payload = total - 20 - (createAndWrite 4).Length
    let result = envelope (createAndWrite payload) [ pattern 7 payload ]
    equal "sized envelope" total result.Length
    result

/// Completion framing and classification: pure functions of already loaded words.
let checkCompletions () =
    for name, expected, tag, length, reserved, serial, wanted in
        [ "valid reply", 1L, 1L, 16L, 0L, 7L, 7L
          "valid last serial", 1L, 1L, 16L, 0L, 0xffffffffL, 0xffffffffL
          "reply lane 0", 0L, 0L, 16L, 0L, 7L, 7L
          "reply lane 2", 0L, 2L, 16L, 0L, 7L, 7L
          "reply empty", 0L, 1L, 0L, 0L, 7L, 7L
          "reply short", 0L, 1L, 12L, 0L, 7L, 7L
          "reply long", 0L, 1L, 20L, 0L, 7L, 7L
          "reply size high bit", 0L, 1L, 0x80000010L, 0L, 7L, 7L
          "reply reserved", 0L, 1L, 16L, 1L, 7L, 7L
          "reply reserved high bit", 0L, 1L, 16L, 0x80000000L, 7L, 7L
          "reply stale serial", 0L, 1L, 16L, 0L, 6L, 7L
          "reply future serial", 0L, 1L, 16L, 0L, 8L, 7L
          "reply zero serial", 0L, 1L, 16L, 0L, 0L, 7L ] do
        equal name expected (reply.Invoke(tag, length, reserved, serial, wanted))

    // Tickets here are only classified, never redeemed.
    let maxBytes = int64 maxEnvelope
    for backend in [ 1L; 2L ] do
        for known in [ 0L; backend ] do
            for name, expected, kind, value, ticket, capacity in
                [ "service failure", -1L, 0L, 0L, 0L, 64L
                  "done", 0L, 3L, 0L, 0L, 64L
                  "done without readback", 0L, 3L, 0L, 0L, 0L
                  "bytes", 60L, 1L, 60L, 9L, 64L
                  "bytes fill capacity", 64L, 1L, 64L, 9L, 64L
                  "largest bytes", maxBytes, 1L, maxBytes, 9L, maxBytes
                  "failure with value", -2L, 0L, 1L, 0L, 64L
                  "failure with ticket", -2L, 0L, 0L, 9L, 64L
                  "done with value", -2L, 3L, 1L, 0L, 64L
                  "done with ticket", -2L, 3L, 0L, 9L, 64L
                  "bytes without ticket", -2L, 1L, 64L, 0L, 64L
                  "bytes without value", -2L, 1L, 0L, 9L, 64L
                  "bytes past capacity", -2L, 1L, 65L, 9L, 64L
                  "bytes without readback", -2L, 1L, 64L, 9L, 0L
                  "bytes past the limit", -2L, 1L, maxBytes + 1L, 9L, maxBytes + 4L
                  "bytes size high bit", -2L, 1L, 0x80000000L, 9L, 64L
                  "image on readback lane", -2L, 2L, 64L, 9L, 64L
                  "image without payload", -2L, 2L, 0L, 0L, 64L
                  "unknown kind", -2L, 4L, 0L, 0L, 64L
                  "unknown kind with payload", -2L, 4L, 64L, 9L, 64L
                  "unknown kind, all bits", -2L, 0xffffffffL, 0L, 0L, 64L ] do
                equal (sprintf "%s (backend %d, known %d)" name backend known) expected
                    (result.Invoke(kind, backend, value, ticket, known, capacity))

    // Otherwise valid completions from a changed or unknown backend.
    for backend, known in [ 2L, 1L; 1L, 2L; 0L, 0L; 3L, 0L; 0L, 1L; 3L, 2L; 0xffffffffL, 0L ] do
        for name, kind, value, ticket in
            [ "failure", 0L, 0L, 0L
              "done", 3L, 0L, 0L
              "bytes", 1L, 64L, 9L ] do
            equal (sprintf "%s from backend %d, known %d" name backend known) -2L
                (result.Invoke(kind, backend, value, ticket, known, 64L))

/// Image completions: only hardware backend 2, kind 2, a fresh id and no ticket.
let checkImages () =
    for known in [ 0L; 2L ] do
        for name, expected, backend, kind, value, ticket, previous in
            [ "first image", 0L, 2L, 2L, 1L, 0L, 0L
              "next image", 0L, 2L, 2L, 8L, 0L, 7L
              "later image", 0L, 2L, 2L, 90L, 0L, 7L
              // Image ids are positive signed int32 values: 1..0x7fffffff.
              "last image", 0L, 2L, 2L, 0x7fffffffL, 0L, 0x7ffffffeL
              "first image, sign bit", -2L, 2L, 2L, 0x80000000L, 0L, 0L
              "first image, all bits", -2L, 2L, 2L, 0xffffffffL, 0L, 0L
              "image past the last", -2L, 2L, 2L, 0x80000000L, 0L, 0x7fffffffL
              "service failure", -1L, 2L, 0L, 0L, 0L, 7L
              "replayed image", -2L, 2L, 2L, 7L, 0L, 7L
              "stale image", -2L, 2L, 2L, 6L, 0L, 7L
              "wrapped image", -2L, 2L, 2L, 1L, 0L, 0x7fffffffL
              "zero image", -2L, 2L, 2L, 0L, 0L, 0L
              "negative image", -2L, 2L, 2L, -1L, 0L, 0L
              "image with ticket", -2L, 2L, 2L, 8L, 9L, 7L
              "failure with value", -2L, 2L, 0L, 8L, 0L, 7L
              "failure with ticket", -2L, 2L, 0L, 0L, 9L, 7L
              "bytes", -2L, 2L, 1L, 8L, 9L, 7L
              "bytes without ticket", -2L, 2L, 1L, 8L, 0L, 7L
              "done", -2L, 2L, 3L, 0L, 0L, 7L
              "done with value", -2L, 2L, 3L, 8L, 0L, 7L
              "unknown kind", -2L, 2L, 4L, 8L, 0L, 7L
              "software image", -2L, 1L, 2L, 8L, 0L, 7L
              "software failure", -2L, 1L, 0L, 0L, 0L, 7L
              "unknown backend image", -2L, 3L, 2L, 8L, 0L, 7L
              "no backend image", -2L, 0L, 2L, 8L, 0L, 7L ] do
            equal (sprintf "present: %s (known %d)" name known) expected
                (image.Invoke(backend, kind, value, ticket, known, previous))
    for known in [ 1L; 3L ] do
        equal (sprintf "present: image after backend %d" known) -2L (image.Invoke(2L, 2L, 8L, 0L, known, 7L))
        equal (sprintf "present: failure after backend %d" known) -2L (image.Invoke(2L, 0L, 0L, 0L, known, 7L))

let encode value =
    match CapRpc.encodeRVal1 value with
    | Ok bytes -> bytes
    | Error error -> failwithf "native render: RVL1 encode: %s" error
let extentOf width height = (width <<< 32) ||| height

/// Window/1 framing in ordinary memory. Returns an extent the native parser accepted.
let checkWindow (frame: int64) (guard: int64) =
    for name, id, target, value in
        [ "window open", 0x01020304L, 0L, CapRpc.RText "window"
          "window extent", 0xffffffffL, 100L, CapRpc.REmpty
          "window extent, wide handle", 1L, 0x100000064L, CapRpc.REmpty ] do
        put frame (Array.create (2 * pageBytes) 0xA5uy)
        let length = int (windowRequest.Invoke(frame, id, target))
        check (name + " length") (length > 20 && length <= pageBytes)
        check (name + " overran the frame") (get guard pageBytes |> Array.forall ((=) 0xA5uy))
        let bytes = get frame length
        equal (name + " id") (uint32 id) (word bytes 0)
        equal (name + " target") target (BitConverter.ToInt64(bytes, 4))
        equal (name + " method") 2u (word bytes 12)
        equal (name + " flags") 0u (word bytes 16)
        let payload = Array.sub bytes 20 (length - 20)
        equal (name + " payload") (encode value) payload
        match CapRpc.decodeRVal1 payload with
        | Ok decoded -> equal (name + " decoded") (encode value) (encode decoded)
        | Error error -> failwithf "native render: %s: %s" name error

    let tag = int64 CapRpc.chanMsgReply
    equal "channel reply tag" 2L tag
    let id = 0x01020304L
    let framed (id: int64) (flags: uint32) payload =
        Array.concat [ BitConverter.GetBytes(uint32 id); BitConverter.GetBytes flags; payload ]
    let invoke (bytes: byte[]) count tag expected target =
        put frame bytes
        windowReply.Invoke(frame, count, tag, expected, target)
    let receive (bytes: byte[]) target = invoke bytes (int64 bytes.Length) tag id target

    for name, expected, target, value in
        [ "first dynamic handle", 100L, 0L, CapRpc.RObject 100L
          "wide handle", 0x100000064L, 0L, CapRpc.RObject 0x100000064L
          "open unknown", 0L, 0L, CapRpc.RError 2
          "fixed handle", -1L, 0L, CapRpc.RObject 99L
          "channel handle", -1L, 0L, CapRpc.RObject 10L
          "zero handle", -1L, 0L, CapRpc.RObject 0L
          "negative handle", -1L, 0L, CapRpc.RObject -1L
          "open empty", -1L, 0L, CapRpc.REmpty
          "open word", -1L, 0L, CapRpc.RWord(extentOf 1280L 720L)
          "open text", -1L, 0L, CapRpc.RText "window"
          "open error 1", -1L, 0L, CapRpc.RError 1
          "open error 5", -1L, 0L, CapRpc.RError 5
          "smallest extent", extentOf 1L 1L, 100L, CapRpc.RWord(extentOf 1L 1L)
          "largest extent", extentOf 4096L 4096L, 100L, CapRpc.RWord(extentOf 4096L 4096L)
          "extent unknown", -1L, 100L, CapRpc.RError 2
          "extent error 5", -1L, 100L, CapRpc.RError 5
          "extent empty", -1L, 100L, CapRpc.REmpty
          "extent object", -1L, 100L, CapRpc.RObject(extentOf 1280L 720L)
          "extent text", -1L, 100L, CapRpc.RText "window"
          "extent zero", -1L, 100L, CapRpc.RWord 0L
          "extent zero width", -1L, 100L, CapRpc.RWord(extentOf 0L 720L)
          "extent zero height", -1L, 100L, CapRpc.RWord(extentOf 1280L 0L)
          "extent wide", -1L, 100L, CapRpc.RWord(extentOf 4097L 720L)
          "extent tall", -1L, 100L, CapRpc.RWord(extentOf 1280L 4097L)
          "extent height high bit", -1L, 100L, CapRpc.RWord(extentOf 1280L 0x80000000L)
          "extent width high bit", -1L, 100L, CapRpc.RWord(extentOf 0x80000000L 720L)
          "extent all bits", -1L, 100L, CapRpc.RWord -1L ] do
        equal (sprintf "window reply: %s" name) expected (receive (framed id 0u (encode value)) target)

    /// What a decoded reply is worth to the request it answers.
    let worth target value =
        let within size = size >= 1L && size <= 4096L
        match value with
        | CapRpc.RObject handle when target = 0L && handle >= 100L -> handle
        | CapRpc.RError 2 when target = 0L -> 0L
        | CapRpc.RWord extent when target <> 0L && within (extent >>> 32) && within (extent &&& 0xffffffffL) -> extent
        | _ -> -1L

    for name, target, value in
        [ "handle", 0L, CapRpc.RObject 100L
          "unknown", 0L, CapRpc.RError 2
          "extent", 100L, CapRpc.RWord(extentOf 1280L 720L) ] do
        let payload = encode value
        let good = framed id 0u payload
        let length = int64 good.Length
        let rejects reason actual = equal (sprintf "window %s: %s" name reason) -1L actual
        equal (sprintf "window %s: last id" name) (worth target value)
            (invoke (framed 0xffffffffL 0u payload) length tag 0xffffffffL target)
        for other in [ 0L; id - 1L; id + 1L; id ||| 0x80000000L ] do
            rejects (sprintf "reply id %d" other) (receive (framed other 0u payload) target)
            rejects (sprintf "expected id %d" other) (invoke good length tag other target)
        for other in [ 0L; 1L; 3L; tag ||| 0x100000000L ] do
            rejects (sprintf "tag %d" other) (invoke good length other id target)
        for flags in [ 1u; 0x80000000u; UInt32.MaxValue ] do
            rejects (sprintf "sidecar flags %x" flags) (receive (framed id flags payload) target)
        // The whole frame stays in memory, so only the count can reveal a truncation.
        for count in [ 0L .. length - 1L ] @ [ -1L; length + 0x100000000L; Int64.MaxValue ] do
            rejects (sprintf "count %d of %d" count length) (invoke good count tag id target)
        for extra in [ 1; 4 ] do
            rejects (sprintf "%d extra bytes" extra) (receive (Array.append good (Array.zeroCreate extra)) target)
        // Corrupt each payload byte; the real decoder says what the result means.
        for index in 0 .. payload.Length - 1 do
            for mask in [ 0x01uy; 0x80uy; 0xFFuy ] do
                let bad = Array.copy payload
                bad.[index] <- bad.[index] ^^^ mask
                let actual = receive (framed id 0u bad) target
                match CapRpc.decodeRVal1 bad with
                | Error _ -> rejects (sprintf "undecodable byte %d ^ %x" index mask) actual
                | Ok decoded ->
                    // A stricter native parser may also refuse a non-canonical encoding.
                    let wanted = worth target decoded
                    let canonical = CapRpc.encodeRVal1 decoded = Ok bad
                    check (sprintf "window %s: byte %d ^ %x: %d, wanted %d" name index mask actual wanted)
                        (actual = wanted || (not canonical && actual = -1L))

    let extent = receive (framed id 0u (encode (CapRpc.RWord(extentOf 1280L 720L)))) 100L
    equal "window extent for presents" (extentOf 1280L 720L) extent
    extent

let bigBytes = maxEnvelope + pageBytes
let arenaBytes = 4 * pageBytes + 2 * bigBytes
let arena : nativeint =
    NativePtr.toNativeInt (NativePtr.ofVoidPtr<byte> (NativeMemory.AlignedAlloc(unativeint arenaBytes, unativeint pageBytes)))

let run () =
    // below | private page | slot | guard | request ... | reply ...
    let below = int64 arena
    let page = below + int64 pageBytes
    let slot = page + int64 pageBytes
    let guard = slot + int64 pageBytes
    let request = guard + int64 pageBytes
    let reply = request + int64 bigBytes
    put below (Array.zeroCreate arenaBytes)

    let sample = envelope (createAndWrite 64) [ pattern 1 64 ]
    let size = int64 sample.Length
    equal "envelope magic" magic (word sample 0)
    equal "envelope present" 0u (word sample 12)

    // No grant on Linux: connect returns before touching a ring and stays denied.
    let untouched = Array.create pageBytes 0x5Auy
    let unregistered stage =
        for name, observe in observers do
            equal (sprintf "%s %s" name stage) 0L (observe.Invoke())
        equal (sprintf "private extent %s" stage) (Array.zeroCreate<byte> 8) (get (page + 32L) 8)
    put request sample
    put reply untouched
    unregistered "before connect"
    equal "submit before connect" -1L (submit.Invoke(request, size, reply, 4096L))
    equal "connect without a grant" 0L (connect.Invoke page)
    unregistered "after denied connect"
    equal "submit after denied connect" -1L (submit.Invoke(request, size, reply, 4096L))
    equal "close" 0L (close.Invoke())
    equal "submit after close" -1L (submit.Invoke(request, size, reply, 4096L))
    unregistered "after close"
    check "denied submit wrote the readback" (get reply pageBytes = untouched)

    // Buffer validation. Every base address below is inside the arena.
    let accepts name expected envelopeAt length readback capacity =
        equal name (if expected then 1L else 0L)
            (buffers.Invoke(page, envelopeAt, length, readback, capacity))
    accepts "valid buffers" true request size reply 4096L
    accepts "null envelope" false 0L size reply 4096L
    accepts "null readback" false request size 0L 4096L
    accepts "short envelope" false request 12L reply 4096L
    accepts "unpadded envelope" false request (size - 1L) reply 4096L
    accepts "negative length" false request -4L reply 4096L
    accepts "negative capacity" false request size reply -4L
    accepts "envelope wrap" false request (Int64.MaxValue - 3L) reply 4096L
    accepts "readback wrap" false request size reply (Int64.MaxValue - 3L)

    accepts "readback ends at envelope" true request size guard 4096L
    accepts "readback runs into envelope" false request size guard 4100L
    accepts "readback is envelope" false request size request 4096L
    accepts "readback ends at private page" true request size below 4096L
    accepts "readback runs into private page" false request size below 4100L
    accepts "readback is private page" false request size page 4096L
    put page sample
    accepts "envelope is private page" false page size reply 4096L
    put page (Array.zeroCreate pageBytes)

    for name, offset, value in
        [ "bad magic", 0, magic ^^^ 1u
          "no commands", 4, 0u
          "commands past the end", 4, uint32 sample.Length
          "command size wrap", 4, UInt32.MaxValue
          "too many grants", 8, 1025u
          "unexpected present", 12, 1u
          "wide present, high bit", 12, 0x80000000u
          "wide present, all bits", 12, UInt32.MaxValue ] do
        let bad = Array.copy sample
        BitConverter.GetBytes(value: uint32).CopyTo(bad, offset)
        put request bad
        accepts name false request size reply 4096L

    put request (envelopeOf maxEnvelope)
    accepts "largest envelope and readback" true request (int64 maxEnvelope) reply (int64 maxEnvelope)
    accepts "readback too large" false request (int64 maxEnvelope) reply (int64 maxEnvelope + 4L)
    put request (envelopeOf (maxEnvelope + 4))
    accepts "envelope too large" false request (int64 maxEnvelope + 4L) reply 4096L

    checkCompletions ()
    checkImages ()

    // Present admission. The page is ordinary memory that no ring or channel knows about.
    let extent = checkWindow slot guard
    let patch (bytes: byte[]) changes =
        let copy = Array.copy bytes
        for offset, value in changes do
            BitConverter.GetBytes(value: uint32).CopyTo(copy, (offset: int))
        copy
    // Narrow: grant lengths at +16. Wide: high bit of +8, high id at +16, grant lengths at +20.
    let wideBit = 0x80000000u
    let narrow = patch sample [ 12, 7u ]
    let wideOf high =
        let header = Array.sub (patch narrow [ 8, word sample 8 ||| wideBit ]) 0 16
        Array.concat [ header; BitConverter.GetBytes(high: uint32); Array.skip 16 sample ]
    let wide = wideOf 1u
    let present name expected (bytes: byte[]) =
        put request bytes
        accepts name expected request (int64 bytes.Length) 0L 0L
    present "narrow present without an extent" false narrow
    present "wide present without an extent" false wide
    put (page + 32L) (BitConverter.GetBytes(extent: int64))
    present "wide present with zero high id" false (wideOf 0u)
    for name, bytes, header in [ "narrow", narrow, 16; "wide", wide, 20 ] do
        present (name + " present") true bytes
        for capacity in [ 4L; 4096L ] do
            accepts (sprintf "%s present with readback %d" name capacity) false
                request (int64 bytes.Length) reply capacity
        for length in [ 16; 20 ] do
            accepts (sprintf "%s present truncated to %d" name length) false request (int64 length) 0L 0L
        // One command byte more than fits after this header and its single grant length.
        present (name + " present commands past the end") false
            (patch bytes [ 4, uint32 (bytes.Length - header - 4 + 1) ])
        present (name + " present with too many grants") false
            (patch bytes [ 8, (word bytes 8 &&& wideBit) ||| 1025u ])
        present (name + " present with bad magic") false (patch bytes [ 0, magic ^^^ 1u ])
        // A plausible extent is not a login.
        put request bytes
        equal (name + " present while denied") -1L (submit.Invoke(request, int64 bytes.Length, 0L, 0L))
    put page (Array.zeroCreate pageBytes)
    unregistered "after offline presents"

    // Format one slot, then destroy the producer's copy before looking at it.
    let format serial (bytes: byte[]) ticket =
        put slot (Array.create (2 * pageBytes) 0xA5uy)
        put request bytes
        equal "write" 0L (write.Invoke(slot, serial, request, int64 bytes.Length, ticket))
        put request (Array.create bytes.Length 0xFFuy)
        check "write overran the slot" (get guard pageBytes |> Array.forall ((=) 0xA5uy))
        let result = get slot pageBytes
        let isInline = bytes.Length <= maxInline
        // rbt_ring.h slot: tag, length, ticket, reserved, then data (serial, envelope).
        equal "slot tag" 1u (word result 0)
        equal "slot size" (if isInline then uint32 bytes.Length + 4u else 4u) (word result 4)
        equal "slot ticket" (uint32 ticket) (word result 8)
        equal "slot reserved" 0u (word result 12)
        equal "slot serial" (uint32 serial) (word result 16)
        if isInline then
            check "inline envelope bytes" (Array.sub result 20 bytes.Length = bytes)
        else
            check "grant bytes copied into the slot"
                (Array.sub result 20 (pageBytes - 20) |> Array.forall ((=) 0xA5uy))
        result

    format 0x01020304L (envelopeOf maxInline) 0L |> ignore
    // Header formatting only: this ticket is a number, not a grant.
    format 0x01020305L (envelopeOf (maxInline + 4)) 0x1234L |> ignore

    // Replay what the native formatter produced through the real service.
    let device =
        match Rbt.Gpu.Software.SoftwareDevice.create () with
        | Ok device -> device
        | Error error -> failwithf "software device: %A" error
    use session = new Service.Session(device, None)
    let serve serial bytes =
        let result = format serial bytes 0L
        let length = int (word result 4) - 4
        session.Submit(uint64 (word result 16), Array.sub result 20 length, length)
    let expectDone name result =
        match result with
        | Ok Service.Done -> ()
        | other -> failwithf "native render: %s: %A" name other
    let expectBytes name (expected: byte[]) result =
        match result with
        | Ok(Service.Bytes actual) -> check name (actual = expected)
        | other -> failwithf "native render: %s: %A" name other

    let first, second = pattern 11 64, pattern 90 64
    serve 1L (envelope (createAndWrite 64) [ first ]) |> expectDone "create and write"
    serve 2L (envelope (readOnly 64) []) |> expectBytes "first readback" first
    serve 3L (envelope (writeAndRead 64) [ second ]) |> expectBytes "second readback" second
    serve 4L (envelope destroy []) |> expectDone "destroy"
    // Last, because a failed batch closes the service's device.
    match serve 5L (envelope (readOnly 64) []) with
    | Error _ -> ()
    | Ok output -> failwithf "native render: destroyed buffer still readable: %A" output

try run ()
finally NativeMemory.AlignedFree(arena.ToPointer())

printfn "native render: ok (host formatting and software protocol oracle only)"
