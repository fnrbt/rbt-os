// Every graphics case in order. Consumer goes first: it selects the libraries.
#load "StorageCase.fsx"
#load "FboCase.fsx"
#load "RasterCases.fsx"

open System.IO
open System.Runtime.InteropServices
open Avalonia.RbtOs

/// Consumer keeps its own reference to the library, so this only drops the extra one.
let private extras (library: string) (raster: unit -> unit) : unit =
    let gles = NativeLibrary.Load library
    try
        raster ()
        StorageCase.run gles
        FboCase.run gles
    finally
        NativeLibrary.Free gles

let mesa (out: string) : unit =
    Consumer.mesa out
    extras RbtGl2Native.LibraryName (fun () -> RasterCases.mesa out)

let run (out: string) : unit =
    Consumer.run out
    extras (Path.Combine(out, RbtGl2Native.LibraryName)) (fun () -> RasterCases.run out)
