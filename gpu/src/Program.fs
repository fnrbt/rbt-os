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
    printfn "  exec amdgcn3 ...        Execute a GCN3 shader against an in-memory image"
    printfn "    --shader <path>       shader .text bytes (input)"
    printfn "    --memory <path>       flat memory image (read/write, in-place)"
    printfn "    --kernarg-offset <h>  byte offset within memory where kernargs live"
    printfn "    --lanes <n>           wave64 lane count (default 64; max 64)"
    printfn "    --max-steps <n>       step cap (default 100000)"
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

/// Tiny long-option parser. Doesn't try to be argparse — accepts only
/// `--name value` pairs in any order.
let private parseOpts (args: string list) : Map<string, string> =
    let rec walk (acc: Map<string,string>) (xs: string list) : Map<string,string> =
        match xs with
        | [] -> acc
        | (k: string) :: v :: rest when k.StartsWith("--") ->
            walk (Map.add (k.Substring 2) v acc) rest
        | other -> failwithf "bad args near %A" other
    walk Map.empty args

let private parseIntOpt (m: Map<string, string>) (name: string) (defaultVal: int) : int =
    match Map.tryFind name m with
    | None -> defaultVal
    | Some s ->
        let s = if s.StartsWith "0x" then "0x" + s.Substring 2 else s
        System.Convert.ToInt32(s, if s.StartsWith "0x" then 16 else 10)

let private parseIntOptReq (m: Map<string, string>) (name: string) : int =
    match Map.tryFind name m with
    | None   -> failwithf "missing --%s" name
    | Some s ->
        if s.StartsWith "0x" then System.Convert.ToInt32(s.Substring 2, 16)
        else int s

let private exec (args: string list) : int =
    match args with
    | "amdgcn3" :: rest ->
        try
            let opts = parseOpts rest
            let shaderPath = Map.find "shader" opts
            let memoryPath = Map.find "memory" opts
            let kernargOff = parseIntOptReq opts "kernarg-offset"
            let lanes      = parseIntOpt opts "lanes" 64
            let maxSteps   = parseIntOpt opts "max-steps" 100_000
            if lanes < 1 || lanes > 64 then failwithf "lanes must be in [1,64], got %d" lanes
            // Decode shader.
            let words = readU32s shaderPath
            let prog  = AmdGcn3.decode words
            // Slurp memory image; emulator mutates it in place.
            let memBytes = File.ReadAllBytes(memoryPath)
            let mem = { AmdEmu.Bytes = memBytes; AmdEmu.Base = 0uL }
            // Set up wave: kernarg pointer in s[8:9], lane id in v0.
            let wave = AmdEmu.initWave ()
            wave.Sgpr.[8] <- uint32 (kernargOff &&& 0xFFFFFFFF)
            wave.Sgpr.[9] <- 0u
            for lane in 0 .. lanes - 1 do
                wave.Vgpr.[lane, 0] <- uint32 lane
            // Mask EXEC to lanes [0, lanes).
            wave.Exec <-
                if lanes = 64 then 0xFFFF_FFFF_FFFF_FFFFuL
                else (1uL <<< lanes) - 1uL
            match AmdEmu.run wave mem prog maxSteps with
            | Error e ->
                eprintfn "exec: %s" e
                3
            | Ok steps ->
                File.WriteAllBytes(memoryPath, memBytes)
                printfn "exec: ok lanes=%d steps=%d" lanes steps
                0
        with ex ->
            eprintfn "exec failed: %s" ex.Message
            2
    | _ ->
        eprintfn "usage: exec <isa> [options...]"; 2

[<EntryPoint>]
let main argv =
    match Array.toList argv with
    | []
    | "help" :: _      -> usage (); 0
    | "test" :: _      -> Tests.runAll ()
    | "disasm" :: rest -> disasm rest
    | "exec" :: rest   -> exec rest
    | cmd :: _         -> eprintfn "unknown command: %s" cmd; usage (); 2
