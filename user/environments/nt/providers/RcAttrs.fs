namespace global

module RcAttrs =
    type ImmutableAttribute() =
        inherit System.Attribute()

    type PerProcAttribute() =
        inherit System.Attribute()
