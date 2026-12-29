module PackageRead

open Wire

// Scoped, read-only access to exact packages. Every payload travels in one
// buffer whose size is exactly `length`; layouts are in GenerationPackages.fs.
[<Protocol>]
type Request =
    | [<WireId(1)>] Resolve of length: int * name: SharedBuffer
    | [<WireId(2)>] Manifest of length: int * package: SharedBuffer
    | [<WireId(3)>] Read of length: int * offset: int64 * count: int * target: SharedBuffer

[<Protocol>]
type Response =
    | [<WireId(1)>] Resolved of length: int * package: SharedBuffer
    | [<WireId(2)>] Described of length: int * metadata: SharedBuffer
    | [<WireId(3)>] Contents of length: int * bytes: SharedBuffer
    | [<WireId(4)>] EndOfAsset
    | [<WireId(5)>] Failed of status: int
