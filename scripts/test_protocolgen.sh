#!/usr/bin/env bash
# Stock F# builds the generator and runs the emitted code without rbt or the OS.
set -euo pipefail
cd "$(dirname "$0")/.."
gen=$(tools/build/b path protocolgen)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
cp scripts/Counter.protocol.fs lib/protocols/Wire.fs "$work/"
contract=$work/Counter.protocol.fs
bindings=$work/Counter.protocol.g.fs
generate() { dotnet "$gen" --out "$work" "$@"; }
generate "$contract"
dotnet "$gen" --check --out "$work" "$contract"
cp "$bindings" "$work/original.fs"
cat >"$work/check.fsx" <<'FS'
#load "Wire.fs"
#load "Counter.protocol.g.fs"
open Counter
let check ok what = if not ok then failwith what
let decode = EventCodec.tryDecode
let encode = EventCodec.encode
let delta = { Amount = System.Int64.MinValue + 1L; Enabled = true }
let changed = encode (Changed (delta, 255uy, Wire.wrapBuffer 7))
check (Wire.id changed = 2 && Wire.count changed = 4 && Wire.word changed 0 = 1 && Wire.word changed 1 = System.Int32.MinValue) "field layout"
match decode changed with
| Some (Changed (d, 255uy, b)) -> check (d = delta && Wire.handle b = 7) "record or grant"
| _ -> failwith "missing typed data"
for i, invalid in [2,2; 2,-1; 3,-1; 3,256] do
    let old = Wire.word changed i
    Wire.put changed i invalid
    check ((decode changed).IsNone) "noncanonical scalar"
    Wire.put changed i old
let limits = Range (-32768s,65535us,18446744073709551615UL)
let packed = encode limits
check (decode packed = Some limits && decode (encode Closed) = Some Closed) "integer extrema"
for i, v in [0,32768; 0,-32769; 1,65536; 1,-1] do
    let old = Wire.word packed i
    Wire.put packed i v
    check ((decode packed).IsNone) "narrow overflow"
    Wire.put packed i old
let abi = EventCodec.abi
let missing = Wire.create abi 2 4
let extra = encode Closed
Wire.attachBuffer extra (Wire.wrapBuffer 1)
for f in [missing;extra;Wire.create abi 9 3;Wire.create abi 9 5;Wire.create abi 789 0;Wire.create (abi ^^^ 1L) 9 4] do
    check ((decode f).IsNone) "malformed frame"
let mutable state = 0L
let provider =
    { new ICounter with
        member _.Apply d = if d.Enabled then state <- d.Amount
        member _.Read () = state
        member _.Scale (n,d) = int64 n * state / int64 d }
let dispatch = ICounterCodec.dispatch provider
let mutable discarded = 0
let transport : Wire.Transport =
    { Send = fun f -> match dispatch f with Wire.Delivered -> true | _ -> false
      Request = fun f -> match dispatch f with Wire.Reply r -> Some r | _ -> None
      Discard = fun _ -> discarded <- discarded + 1 }
let client = ICounterCodec.client transport
client.Apply { delta with Amount = 12L }
check (client.Read () = 12L && client.Scale (-3,2) = -18L) "proxy dispatch"
let invalid = Wire.create ICounterCodec.abi 8 3
Wire.put invalid 2 2
match dispatch invalid with
| Wire.Rejected -> check (state = 12L) "malformed call invoked provider"
| _ -> failwith "invalid method fields"
let wrong = ICounterCodec.client { transport with Request = fun _ -> Some extra }
let rejected = try wrong.Read () |> ignore; false with Failure _ -> true
check (rejected && discarded = 1) "wrong reply leaked"
printfn "stock F# wire codecs, range checks, grant validation and method dispatch PASS"
FS
dotnet fsi --exec "$work/check.fsx"
# Numbered cases are reorderable, but a field type change must invalidate the binding.
sed -i 's/Changed of value: Delta \* source: byte/Changed of value: Delta * source: int/' "$contract"
if dotnet "$gen" --check --out "$work" "$contract" 2>"$work/error"; then echo 'accepted stale binding' >&2; exit 1; fi
grep -q 'stale' "$work/error"
generate "$contract"
[[ $(grep 'let abi' "$bindings" | tail -1) != "$(grep 'let abi' "$work/original.fs" | tail -1)" ]]
[[ $(grep 'let abi' "$bindings" | head -1) == "$(grep 'let abi' "$work/original.fs" | head -1)" ]]
# Relay and TypedRelay share every schema name and ID; only the channel target
# differs. Rename the second module after generation so one script loads both.
cat >"$work/Relay.protocol.fs" <<'FS'
module Relay
open Wire
[<Capability>]
type IPeer =
    abstract member Ping: unit -> unit
[<Capability>]
type IRelay =
    abstract member Offer: port: Channel<unit> -> unit
    [<RequestReply>]
    abstract member Open: token: int -> Channel<unit>
[<Protocol>]
type Event =
    | [<WireId(4)>] Bound of token: int * port: Channel<unit>
FS
generate "$work/Relay.protocol.fs"
grep -qF 'Wire.channel<unit> frame' "$work/Relay.protocol.g.fs"
mkdir "$work/typed"
sed 's/Channel<unit>/Channel<IPeer>/' "$work/Relay.protocol.fs" >"$work/typed/Relay.protocol.fs"
dotnet "$gen" --out "$work/typed" "$work/typed/Relay.protocol.fs"
if grep -qF 'channel<unit>' "$work/typed/Relay.protocol.g.fs"; then echo 'typed channel emitted as opaque' >&2; exit 1; fi
sed 's/^module Relay$/module TypedRelay/' "$work/typed/Relay.protocol.g.fs" >"$work/TypedRelay.protocol.g.fs"
cat >"$work/opaque.fsx" <<'FS'
#load "Wire.fs"
#load "Relay.protocol.g.fs"
#load "TypedRelay.protocol.g.fs"
let check ok what = if not ok then failwith what
// A rejected frame still holds its grant, which can be taken exactly once.
let discardOnce frame tx rx =
    check (Wire.kind frame = 2) "rejection consumed the grant"
    check (Wire.detach frame = Wire.Moved (tx, rx)) "rejection changed the grant"
    check (Wire.detach frame = Wire.Empty) "grant discarded twice"
let port = Wire.wrapChannel<unit> 11L 12L
let typedPort = Wire.wrapChannel<TypedRelay.IPeer> 21L 22L

let opaque = Relay.EventCodec.encode (Relay.Bound (7, port))
check (Wire.id opaque = 4 && Wire.count opaque = 1 && Wire.kind opaque = 2) "opaque layout"
match Relay.EventCodec.tryDecode opaque with
| Some (Relay.Bound (7, got)) ->
    let exact : Wire.Channel<unit> = got
    check (exact = port) "opaque endpoints"
| _ -> failwith "opaque round trip"
let missing = Wire.create Relay.EventCodec.abi 4 1
let wrong = Wire.create Relay.EventCodec.abi 4 1
Wire.attachBuffer wrong (Wire.wrapBuffer 5)
for frame in [missing; wrong] do
    check ((Relay.EventCodec.tryDecode frame).IsNone) "missing or wrong attachment"
check (Wire.kind wrong = 1) "rejection consumed the buffer"

let typed = TypedRelay.EventCodec.encode (TypedRelay.Bound (7, typedPort))
check (Wire.id typed = 4 && Wire.count typed = 1 && Wire.kind typed = 2) "typed and opaque layouts differ"
check (Relay.EventCodec.abi <> TypedRelay.EventCodec.abi && Relay.IRelayCodec.abi <> TypedRelay.IRelayCodec.abi) "target missing from ABI"
check (Relay.IPeerCodec.abi = TypedRelay.IPeerCodec.abi) "unrelated contract changed ABI"
check ((Relay.EventCodec.tryDecode typed).IsNone) "typed grant decoded as opaque"
check ((TypedRelay.EventCodec.tryDecode opaque).IsNone) "opaque grant decoded as typed"
discardOnce typed 21L 22L
discardOnce opaque 11L 12L

let mutable offered : Wire.Channel<unit> list = []
let provider =
    { new Relay.IRelay with
        member _.Offer p = offered <- p :: offered
        member _.Open _ = port }
let dispatch = Relay.IRelayCodec.dispatch provider
let mutable discards = 0
let discard frame =
    discards <- discards + 1
    discardOnce frame 21L 22L
let transport : Wire.Transport =
    { Send = fun f -> match dispatch f with Wire.Delivered -> true | _ -> false
      Request = fun f -> match dispatch f with Wire.Reply r -> Some r | _ -> None
      Discard = discard }
let client = Relay.IRelayCodec.client transport
client.Offer port
check (offered = [port] && client.Open 3 = port && discards = 0) "opaque method round trip"
let typedFrame id =
    let frame = Wire.create TypedRelay.IRelayCodec.abi id 0
    Wire.attachChannel frame typedPort
    frame
let call = typedFrame 1
match dispatch call with
| Wire.Rejected -> check (offered = [port]) "rejected call invoked provider"
| _ -> failwith "typed call dispatched as opaque"
discardOnce call 21L 22L
let mismatched = Relay.IRelayCodec.client { transport with Request = fun _ -> Some (typedFrame (-2)) }
let failed = try mismatched.Open 3 |> ignore; false with Failure e -> e = "invalid wire reply"
check (failed && discards = 1) "typed reply accepted or not discarded once"
printfn "opaque channel round trip, ABI separation and rejected grant ownership PASS"
FS
dotnet fsi --exec "$work/opaque.fsx"
reject() {
    printf 'module Invalid\nopen Wire\n%s\n' "$1" >"$work/Invalid.protocol.fs"
    if generate "$work/Invalid.protocol.fs" 2>"$work/error"; then echo "accepted: $1" >&2; exit 1; fi
    grep -q 'protocolgen:' "$work/error"
    [[ ! -e $work/Invalid.protocol.g.fs ]]
}
reject '[<Protocol>] type Bad = A of int[]'
reject '[<Protocol>] type Bad = A of (int -> int)'
reject '[<Protocol>] type Bad = A of obj'
reject '[<Protocol>] type Bad = A of SharedBuffer * SharedBuffer'
reject '[<Protocol>] type Bad = A of int64 * int64 * int64 * int64 * int64 * int64 * int64'
reject '[<Protocol>] type Bad = | [<WireId(2)>] A | [<WireId(2)>] B'
reject '[<Protocol>] type Bad = | [<WireId(0)>] A'
reject '[<Capability>] type IBad = abstract member Ask: int -> int'
reject $'type Data = { mutable V:int }\n[<Protocol>] type Bad = A of Data'
reject $'[<Measure>] type addr\n[<Protocol>] type Bad = A of int64<addr>'
for target in int string obj 'unit[]' '(unit * unit)' '(unit -> unit)' 'Channel<unit>'; do
    reject "[<Protocol>] type Bad = A of Channel<$target>"
    grep -q 'Channel requires' "$work/error"
done
reject '[<Protocol>] type Bad = A of Channel<(unit | null)>'
reject '[<Protocol>] type Bad = A of Channel<_>'
reject "[<Protocol>] type Bad<'T> = A of Channel<'T>"
reject $'type Unit = { V: int }\n[<Protocol>] type Bad = A of Channel<Unit>'
grep -q 'Channel requires' "$work/error"
reject '[<Protocol>] type Bad = A of Channel<unit> * SharedBuffer'
reject '[<Protocol>] type Bad = A of int64 * int64 * int64 * int64 * int64 * int64 * Channel<unit>'
echo 'schema rejection and ABI drift checks PASS'
