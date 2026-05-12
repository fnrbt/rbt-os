module Gpu.Glsl

// IR -> GLSL emitter. Useful as a baseline ("does the IR round-trip through
// a known-good shader compiler?") before targeting hardware ISAs.

open Gpu.Ir

let placeholder () : unit = ()
