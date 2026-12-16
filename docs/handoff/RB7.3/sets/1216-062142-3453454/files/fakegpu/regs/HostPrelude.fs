/// .NET-side prelude for fakegpu/regs/intel_regs.fs.
///
/// Under fsc these definitions come from the compiler's built-in userPrelude
/// (Main.fs), so this file must NOT be passed to fsc.  Under normal .NET F#,
/// compile it before intel_regs.fs.
[<AutoOpen>]
module HostPrelude

/// Matches fsc's `type BitsAttribute(n: int) = inherit System.Attribute()`.
/// fsc reads the constructor argument; `N` is an extra convenience for
/// reflection on the .NET side.
type BitsAttribute(n: int) =
    inherit System.Attribute()
    member _.N = n

/// Matches os/addr.fs's RawOverlayAttribute: a [<Struct>] record that is a view of memory
/// (rbt-compiler requires it on every register struct; fsc and .NET ignore it).
type RawOverlayAttribute() =
    inherit System.Attribute()

/// Matches fsc's CompilerIntrinsicAttribute (unused by intel_regs.fs, kept so
/// host code can share other OS helper files later).
type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()
    member _.Name = name
