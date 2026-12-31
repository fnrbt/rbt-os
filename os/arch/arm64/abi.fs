[<AutoOpen>]
module ArmAbi

/// The compiler matches this attribute by name and exports the function under the AAPCS64 ABI.
type NoAllocSysVAttribute(name: string) =
    inherit System.Attribute()
    member _.Name = name
