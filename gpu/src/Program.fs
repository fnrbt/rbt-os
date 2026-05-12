module Gpu.Program

open System
open System.IO

let private usage () =
    printfn "gpu — GPU ISA compilation and emulation playground"
    printfn ""
    printfn "Usage:"
    printfn "  dotnet run --project src -- <command> [args...]"
    printfn ""
    printfn "Commands:"
    printfn "  test                    Run in-process tests"
    printfn "  disasm <isa> <file.bin> Disassemble raw .text bytes"
    printfn "                          isa: amdgcn3"
    printfn "  help                    Show this message"

let private readU32s (path: string) : uint32 [] =
    let bs = File.ReadAllBytes(path)
    if bs.Length % 4 <> 0 then
        failwithf "%s: length %d is not a multiple of 4" path bs.Length
    let out = Array.zeroCreate (bs.Length / 4)
    for i in 0 .. out.Length - 1 do
        out.[i] <- BitConverter.ToUInt32(bs, i * 4)
    out

let private disasm (args: string list) : int =
    match args with
    | "amdgcn3" :: path :: _ ->
        try
            let words = readU32s path
            let prog  = AmdGcn3.decode words
            printf "%s" (AmdGcn3.disassemble prog)
            0
        with ex ->
            eprintfn "disasm failed: %s" ex.Message
            2
    | _ ->
        eprintfn "usage: disasm <isa> <file.bin>"; 2

[<EntryPoint>]
let main argv =
    match Array.toList argv with
    | []
    | "help" :: _      -> usage (); 0
    | "test" :: _      -> Tests.runAll ()
    | "disasm" :: rest -> disasm rest
    | cmd :: _         -> eprintfn "unknown command: %s" cmd; usage (); 2
