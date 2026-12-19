module Port

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ctx_read64")>]
let private read (offset: int) : int64 = 0L

let input () = read -8
