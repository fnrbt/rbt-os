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
    printfn "  test [filter]           Run in-process tests (names containing filter)"
    printfn "  disasm <isa> <file.bin> Disassemble raw .text bytes"
    printfn "                          isa: amdgcn3 | gen12 [--hex] [-v] [--offsets] [--program-subset]"
    printfn "  exec amdgcn3 ...        Execute a GCN3 shader against an in-memory image"
    printfn "    --shader <path>       shader .text bytes (input)"
    printfn "    --memory <path>       flat memory image (read/write, in-place)"
    printfn "    --kernarg-offset <h>  byte offset within memory where kernargs live"
    printfn "    --lanes <n>           wave64 lane count (default 64; max 64)"
    printfn "    --max-steps <n>       step cap (default 100000)"
    printfn "  trace-gen12 <k> <simd>  Trace thread 0 of a Mesa corpus kernel on the Gen12 emulator"
    printfn "  dump-gen12-backend <dir> Write every IR->Gen12 backend test kernel as <dir>/<name>.bin"
    printfn "  pack <dir> [--all]       Write GKP kernel packages (docs/gkp.md): the integer samples,"
    printfn "                           gkp_format.fs/.h, GkpSamples.fs, gkp_samples.h, MANIFEST.txt;"
    printfn "                           --all also packs every backend test kernel into <dir>/all/"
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
    | "gen12" :: path :: rest ->
        try
            let bytes = File.ReadAllBytes path
            let mutable flags = Gpu.Intel.Gen12Print.PrintFlags.None
            for r in rest do
                match r with
                | "--hex" -> flags <- flags ||| Gpu.Intel.Gen12Print.PrintFlags.Hex
                | "-v" | "--verbose" -> flags <- flags ||| Gpu.Intel.Gen12Print.PrintFlags.Verbose
                | "--offsets" -> flags <- flags ||| Gpu.Intel.Gen12Print.PrintFlags.ByteOffsets
                | "--program-subset" -> flags <- flags ||| Gpu.Intel.Gen12Print.PrintFlags.NoLabels
                | other -> failwithf "unknown option %s" other
            printf "%s" (Gpu.Intel.Gen12Print.disassemble Gpu.Intel.Gen12Types.gfx12 flags bytes)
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

let private pack (dir: string) (all: bool) : int =
    Directory.CreateDirectory dir |> ignore
    File.WriteAllText(Path.Combine(dir, "gkp_format.fs"), Gpu.Intel.Gen12Package.fsharpHeader ())
    File.WriteAllText(Path.Combine(dir, "gkp_format.h"), Gpu.Intel.Gen12Package.cHeader ())
    let samples = IntelBackendTests.samplePackages ()
    let dwords (b: byte[]) = Array.init (b.Length / 4) (fun i -> BitConverter.ToUInt32(b, 4 * i))
    let ident (name: string) = name.Replace("-", "_")
    let fs = Text.StringBuilder()
    let c = Text.StringBuilder()
    let man = Text.StringBuilder()
    fs.AppendLine("// GKP sample packages as little-endian dwords (non-negative int64 literals,")
      .AppendLine("// so fsc's 64-bit ints and .NET F# read them alike). Generated by `Gpu pack`.")
      .AppendLine("[<AutoOpen>]").AppendLine("module GkpSamples").AppendLine("") |> ignore
    c.AppendLine("/* GKP sample packages as little-endian dwords. Generated by `Gpu pack`. */")
     .AppendLine("#include <stdint.h>") |> ignore
    man.AppendLine("GKP sample packages (format: ../gpu/docs/gkp.md). Integer-only; SIMD16.")
       .AppendLine("Dispatch: GROUPS x 1 x 1 thread groups; buffer bN = binding table index N (RAW buffer surface).")
       .AppendLine("") |> ignore
    for (name, bytes, groups, desc) in samples do
        File.WriteAllBytes(Path.Combine(dir, name + ".gkp"), bytes)
        let ws = dwords bytes
        let body (fmt: uint32 -> string) = String.Join(";", ws |> Array.map fmt)
        fs.AppendLine(sprintf "let %s : int64[] = [| %s |]" (ident name) (body (fun w -> sprintf "%dL" w))) |> ignore
        c.AppendLine(sprintf "static const uint32_t %s[%d] = { %s };" (ident name) ws.Length
                         (String.Join(", ", ws |> Array.map (fun w -> sprintf "0x%08xu" w)))) |> ignore
        match Gpu.Intel.Gen12Package.read bytes with
        | Error e -> failwithf "%s: %s" name e
        | Ok p ->
            let (x, y, z) = p.LocalSize
            let idd = Gpu.Intel.Gen12Package.iddTemplate p
            man.AppendLine(sprintf "%s.gkp  %d bytes  SIMD%d  local %dx%dx%d  threads/group %d  GROUPS %d"
                               name bytes.Length p.Simd x y z (Gpu.Intel.Gen12Package.threadsPerGroup p) groups)
               .AppendLine(sprintf "  reference: %s" desc)
               .AppendLine(sprintf "  bindings: %s" (String.Join(", ", p.Bindings |> List.map (fun b ->
                    sprintf "bti %d %A %A access %d" b.Bti b.Kind b.Elem b.Access))))
               .AppendLine(sprintf "  CURBE: cross-thread %d regs, per-thread %d reg(s), per-thread dword 0 = thread index in group"
                               p.CrossThreadRegs p.PerThreadRegs)
               .AppendLine(sprintf "  IDD template: %s" (String.Join(" ", idd |> Array.map (sprintf "%08x"))))
               .AppendLine(sprintf "  walker: SIMD field %d, thread width %d, right mask 0x%08x, X dim = GROUPS"
                               (match p.Simd with 8 -> 0 | 16 -> 1 | _ -> 2) (Gpu.Intel.Gen12Package.threadsPerGroup p)
                               (Gpu.Intel.Gen12Package.rightMask p))
               .AppendLine("") |> ignore
    File.WriteAllText(Path.Combine(dir, "GkpSamples.fs"), fs.ToString())
    File.WriteAllText(Path.Combine(dir, "gkp_samples.h"), c.ToString())
    File.WriteAllText(Path.Combine(dir, "MANIFEST.txt"), man.ToString())
    let mutable rc = 0
    if all then
        let sub = Path.Combine(dir, "all")
        Directory.CreateDirectory sub |> ignore
        for (name, k, opts) in IntelBackendTests.allKernelsWithOptions () do
            match IntelBackend.compileKernelWith opts k with
            | Ok g -> File.WriteAllBytes(Path.Combine(sub, name + ".gkp"), Gpu.Intel.Gen12Package.write (IntelBackend.toPackage k g))
            | Error e -> eprintfn "%s: %s" name e; rc <- 1
    rc

[<EntryPoint>]
let main argv =
    match Array.toList argv with
    | []
    | "help" :: _      -> usage (); 0
    | "trace-gen12" :: k :: simd :: _ -> IntelTests.traceKernel k (int simd)
    | "swsb-sweep" :: simd :: _ -> IntelTests.swsbSweep (int simd)
    | "dump-gen12-backend" :: dir :: _ ->
        Directory.CreateDirectory dir |> ignore
        let mutable rc = 0
        for (name, k, opts) in IntelBackendTests.allKernelsWithOptions () do
            match IntelBackend.compileKernelWith opts k with
            | Ok g -> File.WriteAllBytes(Path.Combine(dir, name + ".bin"), g.Code)
            | Error e -> eprintfn "%s: %s" name e; rc <- 1
        rc
    | "pack" :: dir :: rest -> pack dir (List.contains "--all" rest)
    | "test" :: f :: _ -> Tests.runAll f
    | "test" :: _      -> Tests.runAll ""
    | "disasm" :: rest -> disasm rest
    | "exec" :: rest   -> exec rest
    | cmd :: _         -> eprintfn "unknown command: %s" cmd; usage (); 2
