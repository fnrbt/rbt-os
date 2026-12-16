/// amdtool: command-line front end for Gpu.Amd (track AG).
///   disasm <gfx8|gfx9> <file.bin>          llvm-objdump-style listing
///   fuzz <gfx8|gfx9> <workdir> [n] [seed]  random encodings vs LLVM (text + re-encode)
///   llvmdis <gfx8|gfx9> <file.bin> <workdir> compare our listing with llvm-objdump's
module AmdTool.Program

open System
open System.IO
open System.Diagnostics
open Gpu.Amd
open Gpu.Amd.AmdIsa

let llvmBin () =
    match Environment.GetEnvironmentVariable "LLVM_BIN" with
    | null | "" -> "/usr/bin"
    | s -> s

let run (exe: string) (args: string list) : string =
    let psi = ProcessStartInfo(exe)
    for a in args do psi.ArgumentList.Add a
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    psi.UseShellExecute <- false
    use p = Process.Start psi
    let out = p.StandardOutput.ReadToEndAsync()
    let err = p.StandardError.ReadToEndAsync()
    p.WaitForExit()
    if p.ExitCode <> 0 then failwith (exe + " failed: " + err.Result)
    out.Result

let genOf (s: string) =
    match s with
    | "gfx8" | "gfx803" -> Gen.Gfx8
    | "gfx9" | "gfx902" | "gfx90c" -> Gen.Gfx9
    | _ -> failwith ("unknown target " + s)

let cpuOf (g: Gen) = if g = Gen.Gfx9 then "gfx902" else "gfx803"

let readWords (path: string) =
    let bs = File.ReadAllBytes path
    Array.init (bs.Length / 4) (fun i -> BitConverter.ToUInt32(bs, i * 4))

/// Run llvm-objdump on raw words: offset -> (text, nwords).
let llvmDisasm (g: Gen) (dir: string) (ws: uint32 []) =
    Directory.CreateDirectory dir |> ignore
    let s = Path.Combine(dir, "f.s")
    let o = Path.Combine(dir, "f.o")
    let sb = Text.StringBuilder(".text\n")
    for i in 0 .. 8 .. ws.Length - 1 do
        let chunk = ws.[i .. min (ws.Length - 1) (i + 7)]
        sb.Append(".long ").Append(String.Join(",", chunk |> Array.map (fun w -> "0x" + w.ToString("x8")))).Append('\n') |> ignore
    File.WriteAllText(s, sb.ToString())
    run (Path.Combine(llvmBin (), "llvm-mc")) [ "-triple=amdgcn-amd-amdhsa"; "-mcpu=" + cpuOf g; "-filetype=obj"; s; "-o"; o ] |> ignore
    let dis = run (Path.Combine(llvmBin (), "llvm-objdump")) [ "-d"; "--mcpu=" + cpuOf g; o ]
    let d = Collections.Generic.Dictionary<int, string * int>()
    for line in dis.Split('\n') do
        let k = line.LastIndexOf "//"
        if k > 0 then
            let text = line.Substring(0, k).Trim()
            let rest = line.Substring(k + 2).Trim()
            let c = rest.IndexOf ':'
            if c > 0 then
                match Int32.TryParse(rest.Substring(0, c), Globalization.NumberStyles.HexNumber, null) with
                | true, off ->
                    let n = rest.Substring(c + 1).Split([| ' ' |], StringSplitOptions.RemoveEmptyEntries)
                            |> Array.takeWhile (fun t -> t.Length = 8 && t |> Seq.forall Uri.IsHexDigit) |> Array.length
                    d.[off] <- (text, n)
                | _ -> ()
    d

let norm (s: string) = String.Join(" ", s.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries))

// --- random instruction generator ------------------------------------------

let interestingSrc = [| 0; 1; 2; 5; 10; 101; 102; 104; 106; 107; 108; 112; 124; 126; 127; 128; 129; 160; 192; 193; 208;
                        235; 240; 242; 247; 248; 251; 253; 255; 256; 257; 300; 511 |]

let fuzzSamples (g: Gen) (n: int) (seed: int) : (OpInfo * uint32 []) list =
    let rnd = Random seed
    let pick (a: int []) = a.[rnd.Next a.Length]
    let maybe0 (v: int) = if rnd.Next 3 = 0 then 0 else v
    let src9 () = pick interestingSrc
    let src8 () = let v = pick interestingSrc in if v > 255 then rnd.Next 102 else v
    // no-literal operand slots (VOP3/VOP3P on gfx8/9, MUBUF soffset): llvm-objdump
    // 21 crashes on a literal selector there, so keep them out of the corpus
    let noLit (v: int) = if v = 255 then 1 else v
    let vreg () = maybe0 (rnd.Next 256)
    let sreg () = maybe0 (pick [| 0; 2; 4; 10; 20; 100; 106; 124; 126 |])
    let bit p = if rnd.Next p = 0 then 1 else 0
    let rows = AmdTables.rows |> Array.filter (fun (gg, _, _, _, _) -> gg = int g)
    [ for (_, k, op, _, _) in rows do
        let info = (tryInfo g (kindOfName k) op).Value
        for _ in 1 .. n do
            let lit = Some (uint32 (rnd.Next()) ^^^ (if rnd.Next 2 = 0 then 0x80000000u else 0u))
            let lit = if rnd.Next 3 = 0 then Some (uint32 (pick [| 0x3f800000; -16; 64; 65; 0x3e22f983; 0x4000; 0xffff |])) else lit
            let f =
                match info.Kind with
                | Kind.SOP2 | Kind.SOPC -> { zeroFields with Sdst = sreg (); Src0 = src8 (); Src1 = src8 (); Lit = lit }
                | Kind.SOP1 -> { zeroFields with Sdst = sreg (); Src0 = src8 (); Lit = lit }
                | Kind.SOPK -> { zeroFields with Sdst = sreg (); Simm16 = rnd.Next 65536; Lit = lit }
                | Kind.SOPP -> { zeroFields with Simm16 = (if rnd.Next 4 = 0 then 0 else rnd.Next 65536) }
                | Kind.SMEM ->
                    { zeroFields with Sdst = sreg (); Src0 = maybe0 (rnd.Next 50); Imm = bit 4 ^^^ 1; Glc = bit 3
                                      Soe = (if g = Gen.Gfx9 then bit 5 else 0)
                                      Ext = (if rnd.Next 2 = 0 then uint32 (rnd.Next 0x200) else uint32 (rnd.Next 0x200000)) }
                | Kind.VOP2 | Kind.VOP1 | Kind.VOPC ->
                    { zeroFields with Vdst = vreg (); Vsrc1 = vreg (); Src0 = (let s = src9 () in if s = 249 || s = 250 then 1 else s); Lit = lit }
                | Kind.VOP2_SDWA | Kind.VOP1_SDWA | Kind.VOPC_SDWA ->
                    let ext = uint32 (rnd.Next 256) ||| (uint32 (rnd.Next 7) <<< 8) ||| (uint32 (rnd.Next 3) <<< 11)
                              ||| (uint32 (bit 4) <<< 13) ||| (uint32 (rnd.Next 7) <<< 16) ||| (uint32 (bit 4) <<< 19)
                              ||| (uint32 (bit 4) <<< 20) ||| (uint32 (bit 4) <<< 21) ||| (uint32 (bit 4) <<< 23)
                              ||| (uint32 (rnd.Next 7) <<< 24) ||| (uint32 (bit 4) <<< 27) ||| (uint32 (bit 4) <<< 28)
                              ||| (uint32 (bit 4) <<< 29) ||| (uint32 (bit 4) <<< 31)
                    { zeroFields with Vdst = vreg (); Vsrc1 = vreg (); Src0 = 0xF9; Ext = ext }
                | Kind.VOP2_DPP | Kind.VOP1_DPP ->
                    let ctrl = pick [| 0; 0x1B; 0xE4; 0x101; 0x10F; 0x111; 0x121; 0x130; 0x134; 0x138; 0x13C; 0x140; 0x141; 0x142; 0x143 |]
                    let ext = uint32 (rnd.Next 256) ||| (uint32 ctrl <<< 8) ||| (uint32 (bit 3) <<< 19) ||| (uint32 (bit 4) <<< 20)
                              ||| (uint32 (bit 4) <<< 21) ||| (uint32 (bit 4) <<< 22) ||| (uint32 (bit 4) <<< 23)
                              ||| (uint32 (rnd.Next 16) <<< 24) ||| (uint32 (rnd.Next 16) <<< 28)
                    { zeroFields with Vdst = vreg (); Vsrc1 = vreg (); Src0 = 0xFA; Ext = ext }
                | Kind.VOP3 | Kind.VOP3B ->
                    { zeroFields with Vdst = vreg (); Sdst = sreg (); Src0 = noLit (src9 ()); Src1 = noLit (src9 ()); Src2 = noLit (src9 ())
                                      Abs = (if rnd.Next 3 = 0 then rnd.Next 8 else 0); Neg = (if rnd.Next 3 = 0 then rnd.Next 8 else 0)
                                      Clamp = bit 4; Omod = (if rnd.Next 4 = 0 then rnd.Next 4 else 0)
                                      OpSel = (if g = Gen.Gfx9 && rnd.Next 4 = 0 then rnd.Next 16 else 0) }
                | Kind.VOP3P ->
                    { zeroFields with Vdst = vreg (); Src0 = noLit (src9 ()); Src1 = noLit (src9 ()); Src2 = noLit (src9 ()); Clamp = bit 4
                                      OpSel = (if rnd.Next 3 = 0 then rnd.Next 8 else 0)
                                      OpSelHi = (if rnd.Next 2 = 0 then 7 else rnd.Next 8)
                                      Neg = (if rnd.Next 3 = 0 then rnd.Next 8 else 0); NegHi = (if rnd.Next 3 = 0 then rnd.Next 8 else 0) }
                | Kind.DS ->
                    { zeroFields with Vdst = vreg (); Addr = vreg (); Data0 = vreg (); Data1 = vreg ()
                                      Offset0 = maybe0 (rnd.Next 256); Offset1 = maybe0 (rnd.Next 256); Gds = bit 6 }
                | Kind.FLAT | Kind.SCRATCH | Kind.SCRATCH_S | Kind.GLOBAL | Kind.GLOBAL_S ->
                    let seg = match info.Kind with Kind.SCRATCH | Kind.SCRATCH_S -> 1 | Kind.GLOBAL | Kind.GLOBAL_S -> 2 | _ -> 0
                    let saddr =
                        match info.Kind with
                        | Kind.SCRATCH | Kind.GLOBAL -> 0x7F
                        | Kind.SCRATCH_S | Kind.GLOBAL_S -> pick [| 0; 2; 10; 50; 102; 106; 124; 126 |]
                        | _ -> 0
                    { zeroFields with Vdst = vreg (); Addr = vreg (); Data = vreg (); Seg = seg; Saddr = saddr
                                      Offset = (if g = Gen.Gfx9 then maybe0 (rnd.Next 0x2000) else 0); Glc = bit 3; Slc = bit 3
                                      Lds = (if g = Gen.Gfx9 then bit 8 else 0) }
                | Kind.MUBUF ->
                    { zeroFields with Data = vreg (); Addr = vreg (); Srsrc = rnd.Next 26; Soffset = noLit (src8 ())
                                      Offen = bit 2; Idxen = bit 3; Offset = maybe0 (rnd.Next 4096); Glc = bit 3; Slc = bit 3
                                      Lds = bit 8; Tfe = bit 8 }
                | _ -> zeroFields
            let words = encodeFields info { f with Op = info.Op }
            // literal: keep it only when the encoding consumes one
            let words =
                match tryDecodeOne g words 0 with
                | Some inst -> inst.Words
                | None -> [| words.[0] |]
            yield info, words ]

let nop = 0xBF800000u

let fuzz (g: Gen) (dir: string) (n: int) (seed: int) =
    let samples = fuzzSamples g n seed |> Array.ofList
    // sample index -> llvm (text, nwords); batches that crash llvm-objdump
    // (LLVM bugs on some random encodings) are bisected down to the culprit,
    // which is skipped and counted.
    let llvmOf = Collections.Generic.Dictionary<int, string * int>()
    let crashed = ref 0
    let rec batch (idx: int[]) =
        let ws = ResizeArray<uint32>()
        let offs = Array.zeroCreate idx.Length
        for j in 0 .. idx.Length - 1 do
            offs.[j] <- ws.Count * 4
            ws.AddRange(snd samples.[idx.[j]])
            ws.AddRange([| nop; nop; nop |])
        match (try Some (llvmDisasm g dir (ws.ToArray())) with _ -> None) with
        | Some d ->
            for j in 0 .. idx.Length - 1 do
                match d.TryGetValue offs.[j] with
                | true, v -> llvmOf.[idx.[j]] <- v
                | _ -> ()
        | None when idx.Length = 1 ->
            crashed.Value <- crashed.Value + 1
            let hexs = String.Join(" ", snd samples.[idx.[0]] |> Array.map (fun w -> w.ToString("X8")))
            Console.WriteLine("LLVM-CRASH " + (fst samples.[idx.[0]]).Mnemonic + " " + hexs)
        | None ->
            let h = idx.Length / 2
            batch idx.[.. h - 1]
            batch idx.[h ..]
    for b in 0 .. 512 .. samples.Length - 1 do
        batch [| b .. min (samples.Length - 1) (b + 511) |]
    let stats = Collections.Generic.Dictionary<Kind, int * int>()
    let shown = Collections.Generic.Dictionary<string, int>()
    let mutable bad = 0
    let mutable ok = 0
    for k in 0 .. samples.Length - 1 do
        let info, words = samples.[k]
        match llvmOf.TryGetValue k with
        | true, (text, nw) when not (text.StartsWith ".long") && not (text.StartsWith "<unknown>") && not (text.Contains "/*Invalid") ->
            let ours =
                match (try tryDecodeOne g words 0 with _ -> None) with
                | Some inst ->
                    let re = encode inst
                    let txt = try print inst with e -> "<print error " + e.Message + ">"
                    if re <> inst.Words then "<re-encode mismatch> " + txt
                    elif inst.Words.Length <> nw then "<length " + string inst.Words.Length + " vs " + string nw + "> " + txt
                    else txt
                | None -> "<undecoded>"
            let (a, b) = match stats.TryGetValue info.Kind with | true, v -> v | _ -> (0, 0)
            if norm ours = norm text then
                ok <- ok + 1
                stats.[info.Kind] <- (a + 1, b)
            else
                bad <- bad + 1
                stats.[info.Kind] <- (a, b + 1)
                let c = match shown.TryGetValue info.Mnemonic with | true, c -> c | _ -> 0
                if c < 2 then
                    shown.[info.Mnemonic] <- c + 1
                    let hexs = String.Join(" ", words |> Array.map (fun w -> w.ToString("X8")))
                    Console.WriteLine("MISMATCH " + hexs + "\n  llvm: " + norm text + "\n  ours: " + norm ours)
        | _ -> ()
    for KeyValue(k, (a, b)) in stats |> Seq.sortBy (fun kv -> int kv.Key) do
        Console.WriteLine("  " + string k + ": " + string a + " ok, " + string b + " mismatch")
    Console.WriteLine("fuzz " + string g + ": " + string ok + " ok, " + string bad + " mismatch (LLVM-accepted samples), " + string crashed.Value + " skipped (llvm-objdump crash)")
    if bad = 0 then 0 else 1

let llvmdis (g: Gen) (path: string) (dir: string) =
    let ws = readWords path
    let llvm = llvmDisasm g dir ws
    let mutable bad = 0
    let mutable n = 0
    for (off, inst, words) in decodeAll g ws do
        let ours = match inst with Some i -> print i | None -> ".long 0x" + words.[0].ToString("x")
        match llvm.TryGetValue off with
        | true, (text, nw) ->
            n <- n + 1
            let lenOk = nw = words.Length
            let reOk = match inst with Some i -> encode i = i.Words | None -> true
            if norm text <> norm ours || not lenOk || not reOk then
                bad <- bad + 1
                Console.WriteLine("DIFF +" + off.ToString("x") + "\n  llvm: " + norm text + "\n  ours: " + norm ours
                                  + (if lenOk then "" else " <length>") + (if reOk then "" else " <re-encode>"))
        | _ ->
            bad <- bad + 1
            Console.WriteLine("DIFF +" + off.ToString("x") + " (no llvm instruction at this offset) ours: " + ours)
    Console.WriteLine(Path.GetFileName path + ": " + string n + " instructions, " + string bad + " differences")
    if bad = 0 then 0 else 1

[<EntryPoint>]
let main argv =
    match List.ofArray argv with
    | [ "disasm"; t; path ] -> printf "%s" (disassemble (genOf t) (readWords path)); 0
    | "fuzz" :: t :: dir :: rest ->
        let n = match rest with x :: _ -> int x | [] -> 8
        let seed = match rest with _ :: s :: _ -> int s | _ -> 1
        fuzz (genOf t) dir n seed
    | [ "llvmdis"; t; path; dir ] -> llvmdis (genOf t) path dir
    | _ ->
        eprintfn "usage: amdtool disasm|fuzz|llvmdis ..."
        2
