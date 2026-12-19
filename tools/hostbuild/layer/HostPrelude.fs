/// Host build: the few declarations the OS gets from its compiler prelude that also matter on .NET.
/// (BitsAttribute: fsc/rbt preludes. RawOverlayAttribute is the OS's own, in addr.fs.)
[<AutoOpen>]
module HostPrelude
type NoAllocAttribute() =
    inherit System.Attribute()
type BitsAttribute(n: int) =
    inherit System.Attribute()
    member _.N = n
