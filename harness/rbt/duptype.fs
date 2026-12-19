module DupType

module A =
    type Cfg = { X: int64; Y: int64 }
    let mutable config = { X = 0L; Y = 0L }
    let store x = config <- { X = x; Y = x + 5L }
    let score () = config.X * 100L + config.Y

module B =
    type Cfg = { Data: int64[]; Weight: int64; Z: int64 }
    let mutable config = { Data = [||]; Weight = 0L; Z = 0L }
    let store x = config <- { Data = [| x |]; Weight = x; Z = x + 5L }
    let score () = config.Weight * 1000L + config.Data.[0] * 100L + config.Z

let main (x: int64) =
    A.store x
    B.store x
    A.score () * 10000L + B.score ()
