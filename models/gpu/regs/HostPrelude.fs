/// .NET-side prelude for models/gpu/regs/intel_regs.fs.
///
/// The OS supplies these definitions through its prelude and address layer.
/// For the .NET register checker, compile this file before intel_regs.fs.
[<AutoOpen>]
module HostPrelude

/// Matches the OS address layer's marker for a memory-mapped register view.
type RawOverlayAttribute() =
    inherit System.Attribute()

/// Matches fsc's `type BitsAttribute(n: int) = inherit System.Attribute()`.
/// fsc reads the constructor argument; `N` is an extra convenience for
/// reflection on the .NET side.
type BitsAttribute(n: int) =
    inherit System.Attribute()
    member _.N = n

/// Matches fsc's CompilerIntrinsicAttribute (unused by intel_regs.fs, kept so
/// host code can share other OS helper files later).
type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()
    member _.Name = name
