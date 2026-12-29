module Wire

[<System.AttributeUsage(System.AttributeTargets.Class ||| System.AttributeTargets.Struct)>]
type ProtocolAttribute() = inherit System.Attribute()
[<System.AttributeUsage(System.AttributeTargets.Interface)>]
type CapabilityAttribute() = inherit System.Attribute()
[<System.AttributeUsage(System.AttributeTargets.Method)>]
type RequestReplyAttribute() = inherit System.Attribute()
[<System.AttributeUsage(System.AttributeTargets.Method ||| System.AttributeTargets.Property)>]
type WireIdAttribute(id: int) =
    inherit System.Attribute()
    member _.Id = id

// Local tickets are not packet words. Only the transport binds attachments
// to kernel-granted references on receive. A Channel moves an idle pair;
// a SharedBuffer transfers one additional reference and leaves the sender's.
[<Struct>]
type SharedBuffer = private SharedBuffer of int

type Channel<'T> = private { Send: int64; Receive: int64 }
let internal wrapBuffer h = SharedBuffer h
let internal handle (SharedBuffer h) = h
let internal wrapChannel<'T> send receive : Channel<'T> = { Send = send; Receive = receive }
let internal tickets c = struct (c.Send, c.Receive)

type internal Attachment = Empty | Shared of SharedBuffer | Moved of int64 * int64

type Frame = private { Abi: int64; Id: int; Data: int[]; mutable Grant: Attachment }
let create abi id words =
    if words < 0 || words > 13 then invalidArg "words" "wire record exceeds 64 bytes"
    { Abi = abi; Id = id; Data = Array.zeroCreate words; Grant = Empty }
let abi f = f.Abi
let id f = f.Id
let count f = f.Data.Length
let word f i = f.Data.[i]
let put f i v = f.Data.[i] <- v
let internal attachment f = f.Grant
let internal detach f =
    let grant = f.Grant
    f.Grant <- Empty
    grant
let kind f = match f.Grant with Empty -> 0 | Shared _ -> 1 | Moved _ -> 2
let attachBuffer f b =
    if kind f <> 0 || handle b <= 0 then invalidArg "b" "invalid buffer grant"
    f.Grant <- Shared b
let attachChannel f c =
    if kind f <> 0 || c.Send = 0L || c.Receive = 0L then invalidArg "c" "invalid endpoint pair"
    f.Grant <- Moved (c.Send, c.Receive)
let buffer f = match f.Grant with Shared b -> b | _ -> failwith "expected buffer grant"
let channel<'T> f : Channel<'T> =
    match f.Grant with Moved (tx, rx) -> wrapChannel<'T> tx rx | _ -> failwith "expected endpoint pair"

// Transport callbacks and interface implementations never leave their heap.
type Transport = { Send: Frame -> bool; Request: Frame -> Frame option; Discard: Frame -> unit }
type Dispatch = Rejected | Delivered | Reply of Frame
