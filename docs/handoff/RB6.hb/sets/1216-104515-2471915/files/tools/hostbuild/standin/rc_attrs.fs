// STAND-IN for os/rc_attrs.fs (RC.8)
[<AutoOpen>]
module RcAttrs
type PerProcAttribute() =
    inherit System.Attribute()
type ImmutableAttribute() =
    inherit System.Attribute()
type HeapEntryAttribute() =
    inherit System.Attribute()
