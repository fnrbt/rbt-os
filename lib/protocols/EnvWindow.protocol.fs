module EnvWindow

open Wire

// Provider to guest only. Requests in the other direction are the ordinary
// generated Graphics.RequestCodec messages for the single guest surface 0.
// Reply carries the compositor's value; Event is one raw compositor event:
// its exact byte length, then the payload as ten little-endian 32-bit words
// (enough for the 40-byte configure event), zero padded.
[<Protocol>]
type Response =
    | [<WireId(1)>] Reply of value: int
    | [<WireId(2)>] Event of length: int * a: int * b: int * c: int * d: int * e: int * f: int * g: int * h: int * i: int * j: int
