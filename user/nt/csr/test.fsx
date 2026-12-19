#load "../../../os/units.fs"
#load "../status.fs"
#load "../record.fs"
#load "capture.fs"
#load "endpoint.fs"

open Units
open NtStatus
open NtCsrCapture

let ok name = function
    | Ok value -> value
    | Error code -> failwithf "%s: unexpected status 0x%08x" name (int code)

let error name code = function
    | Error actual when actual = code -> ()
    | Error actual -> failwithf "%s: expected status 0x%08x, got 0x%08x" name (int code) (int actual)
    | Ok _ -> failwithf "%s: unexpectedly accepted" name

let equal name expected actual =
    if actual <> expected then failwithf "%s: expected %A, got %A" name expected actual

let field = 64<bytes>
let output = 72<bytes>
let nullable = 80<bytes>
let start = 16<bytes>
let at = int start
let payload = [| 0x4Duy; 0uy; 0x45uy; 0uy; 0uy; 0uy |]

let roundTrip () =
    let section = Array.create 160 0xA5uy
    let grant = grantCapture section start 120<bytes> |> ok "round-trip grant"
    let input = Array.create 28 0xCCuy
    input.[24] <- 0xDDuy
    let args =
        [ { Field = output; Length = 8<bytes>; Input = [||] }
          { Field = field; Length = 6<bytes>; Input = payload }
          { Field = nullable; Length = 0<bytes>; Input = [||] } ]
    let wire = encodeRequest (Some grant) 0xFEDCBA98 input args |> ok "encode"
    equal "x64 LPC data and total lengths" [| 52uy; 0uy; 92uy; 0uy |] wire.[0..3]
    equal "normalized capture reference" [| 16uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |] wire.[40..47]
    equal "encoded buffer offsets" [| 64uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 56uy |] wire.[64..72]
    equal "encoded null slot" (Array.zeroCreate<byte> 8) wire.[80..87]
    equal "capture length" [| 72uy; 0uy; 0uy; 0uy |] section.[at..at + 3]
    equal "capture table" [| 72uy; 64uy; 0uy |] [| section.[at + 32]; section.[at + 40]; section.[at + 48] |]
    equal "unaltered inline scalar" 0xDDuy wire.[88]
    encodeRequest (Some grant) 2 input args |> error "sealed grant" invalidHandle

    let request = receive (Some grant) wire |> ok "receive"
    // Neither mutable client source can retarget or rewrite the private server snapshot.
    wire.[48] <- 0uy
    wire.[64] <- 56uy
    wire.[88] <- 0uy
    section.[at + 32] <- 64uy
    section.[at + 64] <- 0uy
    equal "snapshotted API number" 0xFEDCBA98 (apiNumber request |> ok "API number")
    equal "snapshotted inline scalar" [| 0xDDuy |] (readInline request 88<bytes> 1<bytes> |> ok "inline scalar")
    equal "snapshotted capture" payload (read request field 3 2<bytes> |> ok "input bytes")
    equal "UTF-16 terminated read" payload (readUnicodeString request field |> ok "Unicode input")
    equal "zero-initialized output" (Array.zeroCreate<byte> 8) (read request output 8 1<bytes> |> ok "initial output")
    equal "null without elements" [||] (read request nullable 0 7<bytes> |> ok "null capture")
    read request nullable 1 1<bytes> |> error "null with elements" invalidParameter
    read request field 65536 65536<bytes> |> error "element multiplication overflow" invalidParameter
    read request field 2 0<bytes> |> error "zero element width" invalidParameter
    read request field -1 1<bytes> |> error "negative count" invalidParameter
    read request field 9 1<bytes> |> error "capture end" invalidParameter
    read request 65<bytes> 1 1<bytes> |> error "misaligned lookup" invalidParameter
    readInline request 48<bytes> 1<bytes> |> error "inline header read" invalidParameter
    write request field (Array.create 9 0xFFuy) |> error "out-of-bounds write" invalidParameter
    equal "failed write preserved data" payload (read request field 6 1<bytes> |> ok "input after error")

    let result = [| 11uy; 22uy; 33uy; 44uy; 55uy; 66uy; 77uy; 88uy |]
    write request output result |> ok "write captured result"
    equal "private output before release" 0uy section.[at + 56]
    let reply = release request accessDenied |> ok "release"
    equal "returned status" [| 0x22uy; 0uy; 0uy; 0xC0uy |] reply.[52..55]
    equal "returned argument offset" 64uy reply.[64]
    equal "copyback output" result section.[at + 56..at + 63]
    equal "copyback input" payload section.[at + 64..at + 69]
    equal "copyback table" 72uy section.[at + 32]
    equal "left section guard" (Array.create at 0xA5uy) section.[0..at - 1]
    equal "right section guard" (Array.create (160 - at - 72) 0xA5uy) section.[at + 72..]
    apiNumber request |> error "API number after release" invalidHandle
    readInline request 88<bytes> 1<bytes> |> error "inline read after release" invalidHandle
    read request nullable 0 1<bytes> |> error "null access after release" invalidHandle
    read request field 1 1<bytes> |> error "read after release" invalidHandle
    readUnicodeString request field |> error "Unicode read after release" invalidHandle
    write request output [| 0uy |] |> error "write after release" invalidHandle
    release request success |> error "second release" invalidHandle
    receive (Some grant) wire |> error "replayed grant" invalidHandle
    equal "result after failed second write" result section.[at + 56..at + 63]

// Author the normalized bytes independently of encodeRequest/record helpers.
// There are two slots, but only the first is registered. Both contain the same
// plausible data offset; arbitrary inline words must not acquire authority.
let fixture () =
    let section = Array.zeroCreate<byte> 160
    section.[at] <- 56uy
    section.[at + 16] <- 2uy
    section.[at + 32] <- 64uy
    Array.fill section (at + 48) 8 0xFFuy
    let wire = Array.zeroCreate<byte> 80
    wire.[0] <- 40uy
    wire.[2] <- 80uy
    wire.[40] <- byte at
    wire.[48] <- 7uy
    wire.[64] <- 48uy
    wire.[72] <- 48uy
    section, wire

let directReceive () =
    let section, wire = fixture ()
    let grant = grantCapture section start 56<bytes> |> ok "exact-length grant"
    let wrong = grantCapture section 24<bytes> 56<bytes> |> ok "other region grant"
    receive (Some wrong) wire |> error "different capture grant" invalidParameter
    receive None wire |> error "capture without grant" invalidParameter
    let request = receive (Some grant) wire |> ok "hand-authored request"
    equal "last pointer-sized suffix" (Array.create 8 0xFFuy) (read request field 4 2<bytes> |> ok "suffix read")
    read request output 0 1<bytes> |> error "unregistered non-null with zero count" invalidParameter
    read request output 1 1<bytes> |> error "unregistered offset" invalidParameter
    write request output [| 1uy |] |> error "unregistered write" invalidParameter
    readUnicodeString request field |> error "unterminated Unicode at capture boundary" invalidParameter
    release request success |> ok "direct release" |> ignore

    let plain = encodeRequest None 5 (Array.zeroCreate<byte> 8) [] |> ok "encode no capture"
    let noCapture = receive None plain |> ok "receive no capture"
    equal "zero-sized null without a view" [||] (read noCapture field 0 1<bytes> |> ok "no view null")
    read noCapture field 1 1<bytes> |> error "nonempty read without a view" invalidParameter
    release noCapture success |> ok "release no capture" |> ignore

let malformed () =
    let wireByte i value (_: byte[]) (wire: byte[]) = wire.[i] <- value
    let captureByte i value (section: byte[]) (_: byte[]) = section.[at + i] <- value
    let corruptions =
        [ "wrong LPC data length", wireByte 0 39uy
          "wrong LPC total length", wireByte 2 79uy
          "kernel-owned client ID", wireByte 8 1uy
          "capture offset high word", wireByte 44 1uy
          "request status", wireByte 52 1uy
          "null capture with supplied grant", wireByte 40 0uy
          "capture length below header", captureByte 0 28uy
          "capture length above grant", captureByte 0 60uy
          "capture length not aligned", captureByte 0 55uy
          "capture length wrapping", captureByte 3 255uy
          "capture count beyond table", captureByte 16 4uy
          "capture count over 65535", captureByte 18 1uy
          "previous capture reference", captureByte 8 1uy
          "unlocked capture", captureByte 24 1uy
          "pointer-offset high word", captureByte 36 1uy
          "header relocation", captureByte 32 56uy
          "misaligned relocation", captureByte 32 65uy
          "relocation outside actual message", captureByte 32 80uy
          "duplicate relocation", captureByte 40 64uy
          "null target in non-null relocation", wireByte 64 0uy
          "target in offset table", wireByte 64 40uy
          "misaligned target", wireByte 64 49uy
          "target without pointer-sized tail", wireByte 64 52uy
          "target outside capture", wireByte 64 56uy
          "target high word", wireByte 68 1uy ]
    for name, corrupt in corruptions do
        let section, wire = fixture ()
        let grant = grantCapture section start 56<bytes> |> ok "malformed grant"
        corrupt section wire
        let before = Array.copy section
        receive (Some grant) wire |> error name invalidParameter
        equal (name + " did not change view") before section
    let section, wire = fixture ()
    let grant = grantCapture section start 56<bytes> |> ok "framing grant"
    receive (Some grant) wire.[0..78] |> error "truncation" invalidParameter
    let partialSlot = wire.[0..69]
    partialSlot.[0] <- 30uy
    partialSlot.[2] <- 70uy
    receive (Some grant) partialSlot |> error "truncated pointer slot" invalidParameter
    receive (Some grant) (Array.append wire [| 0uy |]) |> error "trailing byte" invalidParameter
    receive (Some grant) (Array.zeroCreate<byte> 377) |> error "message above port limit" invalidParameter
    receive (Some grant) wire |> ok "grant survived malformed framing" |> ignore
    let section, wire = fixture ()
    let exact = section.[0..at + 55]
    let bound = grantCapture exact start 56<bytes> |> ok "mapped end grant"
    receive (Some bound) wire |> error "capture ending at mapped view bound" invalidParameter
    grantCapture section 0<bytes> 56<bytes> |> error "zero view offset is reserved" invalidParameter
    grantCapture section 8<bytes> 2147483647<bytes> |> error "grant range overflow" invalidParameter
    grantCapture (Array.zeroCreate<byte> 65537) start 56<bytes> |> error "oversized view" invalidParameter

let encodeBounds () =
    let section = Array.create 128 0xA5uy
    let before = Array.copy section
    let grant = grantCapture section start 48<bytes> |> ok "encoder bound grant"
    let data = Array.zeroCreate<byte> 8
    let fitting = { Field = field; Length = 1<bytes>; Input = [| 42uy |] }
    let invalid name args = encodeRequest (Some grant) 0 data args |> error name invalidParameter
    invalid "view too small" [ { fitting with Length = 9<bytes> } ]
    invalid "input larger than reservation" [ { fitting with Length = 0<bytes> } ]
    invalid "negative length" [ { fitting with Length = -1<bytes> } ]
    invalid "huge length" [ { fitting with Length = 2147483647<bytes> } ]
    invalid "duplicate field" [ fitting; fitting ]
    invalid "field outside provided inline data" [ { fitting with Field = output } ]
    equal "rejected encodings left the view alone" before section
    let wire = encodeRequest (Some grant) 0 data [ fitting ] |> ok "one-byte capture"
    let request = receive (Some grant) wire |> ok "padded capture accepted"
    equal "one-byte argument" [| 42uy |] (read request field 1 1<bytes> |> ok "one-byte read")
    release request success |> ok "release padded capture" |> ignore

let endpointTransport () =
    let call request port = NtCsrEndpoint.submit port (fst request) (Some (snd request))
    let captureOffset = NtCsrEndpoint.captureStart
    let payloadOffset = int captureOffset + 40
    let request server first last =
        let section = Array.create (int (captureOffset + NtCsrEndpoint.captureCapacity) + 1) 0xA5uy
        let inlineData = Array.zeroCreate<byte> 24
        let input = Array.zeroCreate<byte> 8
        let put = NtRecord.Wire.writeU32
        put inlineData 0<bytes> server
        put inlineData 16<bytes> 8
        put input 0<bytes> first
        put input 4<bytes> last
        let view = grantCapture section captureOffset NtCsrEndpoint.captureCapacity |> ok "connect view"
        let wire = encodeRequest (Some view) 0 inlineData [ { Field = 72<bytes>; Length = 8<bytes>; Input = input } ] |> ok "connect record"
        wire, section
    let port = NtCsrEndpoint.create ()
    let other = NtCsrEndpoint.create ()
    let valid = request 0xF5C0 1 3
    let disconnected = -1073741769<status>
    let status message = NtRecord.Wire.readU32 message 52<bytes> * 1<status>

    equal "unconnected request" invalidHandle (call valid port)
    equal "bring up first port" success (NtCsrEndpoint.connect port)
    equal "second connect cannot replace the view" invalidHandle (NtCsrEndpoint.connect port)
    equal "bring up second port" success (NtCsrEndpoint.connect other)
    NtCsrEndpoint.reply port |> error "no unsolicited reply" invalidHandle

    let malformed, malformedView = request 0xF5C0 1 3
    malformed.[44] <- 1uy
    let before = Array.copy malformedView
    equal "malformed record transport status" invalidParameter (call (malformed, malformedView) port)
    equal "bad record left the view unchanged" before malformedView
    NtCsrEndpoint.reply port |> error "bad record did not queue a reply" invalidHandle

    let denied, deniedView = request 0xF5C1 1 3
    equal "queue ungranted server request" success (call (denied, deniedView) port)
    deniedView.[payloadOffset] <- 0xCCuy
    equal "ungranted server reply" accessDenied
        (NtCsrEndpoint.reply port |> ok "denied request reply" |> status)
    equal "rejected service cannot write the view" 0xCCuy deniedView.[payloadOffset]

    let wire, view = valid
    equal "queue negotiation" success (call valid port)
    equal "cannot replace queued capture" invalidHandle (call valid port)
    NtCsrEndpoint.reply other |> error "reply cannot cross ports" invalidHandle
    wire.[64] <- 0uy
    view.[payloadOffset] <- 255uy
    equal "reply used owned snapshot" success (NtCsrEndpoint.reply port |> ok "first reply" |> status)
    equal "negotiated revision" 1uy view.[payloadOffset]
    equal "negotiated capture limit" (int NtCsrEndpoint.captureCapacity)
        (NtRecord.Wire.readU32 view ((payloadOffset + 4) * 1<bytes>))
    equal "left guard" 0xA5uy view.[int captureOffset - 1]
    equal "right guard" 0xA5uy view.[payloadOffset + 8]
    NtCsrEndpoint.reply port |> error "reply cannot be collected twice" invalidHandle

    equal "queue duplicate negotiation" success (call (request 0xF5C0 1 3) port)
    equal "duplication reply" nameCollision (NtCsrEndpoint.reply port |> ok "duplicate reply" |> status)
    let cancelled = request 0xF5C0 1 3
    equal "second port is independently connected" success (call cancelled other)
    let cancelledView = snd cancelled
    cancelledView.[payloadOffset] <- 0xEEuy
    equal "cancel outstanding view when closing" success (NtCsrEndpoint.close other)
    NtCsrEndpoint.reply other |> error "no copyback after disconnect" disconnected
    equal "disconnected view unchanged" 0xEEuy cancelledView.[payloadOffset]
    equal "no port resurrection" disconnected (NtCsrEndpoint.connect other)
    equal "no stale request accepted" disconnected (call cancelled other)
    NtCsrEndpoint.retire port
    equal "retired owner closes its port" disconnected (call valid port)

roundTrip ()
directReceive ()
malformed ()
encodeBounds ()
endpointTransport ()
printfn "CSR capture transport PASS"
