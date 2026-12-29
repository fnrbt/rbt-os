[<AutoOpen>]
module Kernel

// Host stand-ins for the OS prelude. A KPtr is a bounds-checked array, so an
// access outside the request snapshot throws.
[<Measure>] type bytes

type KPtr = byte[]

let kRd8 (k: KPtr) (off: int<bytes>) : int = int k.[int off]
let kWr8 (k: KPtr) (off: int<bytes>) (v: int) : unit = k.[int off] <- byte v

/// Everything printed to the console since the last clear.
let console = System.Text.StringBuilder()
let putS (text: string) : unit = console.Append text |> ignore
let putx8 (v: int) : unit = console.Append((v &&& 0xFF).ToString "x2") |> ignore

module NtResources =
    type Provider =
        { Call: int64 -> KPtr -> int64 -> int64
          Close: unit -> unit }
