#load "../drivers/graphics/intel/intel_scanout.fs"
open IntelScanout
open System
open System.Diagnostics

// Pass Linux include/drm/intel/pciids.h. Expand even the nested GT macros
// with cpp, then compare all 16-bit IDs, including gaps between SKUs.
let families =
    [ 5, "ILK"; 6, "SNB"; 7, "IVB HSW"; 8, "BDW"
      9, "SKL BXT GLK KBL CFL WHL CML"; 11, "ICL EHL JSL"
      12, "TGL RKL ADLS ADLP ADLN RPLS RPLU RPLP DG2 ATS_M" ]
let expected = Array.zeroCreate 65536
let cpp = ProcessStartInfo("cpp", "-P -")
cpp.RedirectStandardInput <- true
cpp.RedirectStandardOutput <- true
let child = Process.Start cpp
child.StandardInput.WriteLine($"#include \"{fsi.CommandLineArgs.[1]}\"")
child.StandardInput.WriteLine("#define DEVICE(id, gen) id:gen")
for gen, names in families do
    for family in names.Split(' ') do
        child.StandardInput.WriteLine($"INTEL_{family}_IDS(DEVICE, {gen}),")
// Tagged 0, not a generation: the desktop GT2 subset with a GT record.
child.StandardInput.WriteLine("INTEL_CFL_S_GT2_IDS(DEVICE, 0),")
child.StandardInput.Close()
let ids = child.StandardOutput.ReadToEnd()
child.WaitForExit()
if child.ExitCode <> 0 then failwith "Linux PCI ID expansion failed"
let cflSGt2 = ResizeArray<int>()
for pair in ids.Split(',', StringSplitOptions.TrimEntries ||| StringSplitOptions.RemoveEmptyEntries) do
    let parts = pair.Split(':')
    let id = Convert.ToInt32(parts.[0], 16)
    if int parts.[1] = 0 then cflSGt2.Add id else expected.[id] <- int parts.[1]
for id in 0..65535 do
    if generation id <> expected.[id] then failwithf "PCI %04x: expected %d, got %d" id expected.[id] (generation id)
let whlU, cflS = cflGt2Ids |> List.ofArray |> List.partition ((=) 0x3EA0)
if whlU <> [0x3EA0] || List.sort cflS <> List.sort (List.ofSeq cflSGt2) then
    failwithf "CFL-S GT2: expected %A, got %A" (List.ofSeq cflSGt2) cflS
for id in cflGt2Ids do
    if generation id <> 9 then failwithf "CFL GT2 %04x is not Gen9" id

for id in [0x0046; 0x0126; 0x0166; 0x0a16; 0x1616; 0x1916; 0x3185; 0x8a52] do
    let gen = generation id
    let old = gen < 9
    let ctl = if old then 0x98000000 else 0x84000000
    let stride = if old then 5504 else 86
    let size = if old then 1365 <<< 16 ||| 767 else 767 <<< 16 ||| 1365
    let regs = Map [0x70180,ctl; 0x70188,stride; (if old then 0x6001c else 0x70190),size; 0x7019c,4096; 0x701ac,4096]
    let decode bytes values = readPlane id gen 1 bytes (fun r -> Map.tryFind (r - 4096) values |> Option.defaultValue 0)
    let limit = 4096L + 5504L * 768L
    if decode limit regs <> Some (struct (4096,1366,768,5504)) || decode (limit - 1L) regs <> None then failwithf "bounds %04x" id
    let offset = if gen < 7 || id = 0x0166 then 0x70184 else 0x701a4
    for reg, value in [0x70180,0; 0x70180,ctl ||| 1024; 0x70180,ctl ||| (if old then 32768 else 2); 0x701ac,0; offset,4; 0x70188,0; (if gen = 11 || id = 0x3185 then 0x701cc else 0x70180),0x30] do
        if decode limit (regs.Add(reg,value)) <> None then failwithf "accepted %04x register %x=%x" id reg value
printfn "PASS: Linux PCI IDs, CFL-S GT2 subset, padded linear scanout, invalid planes and aperture bounds"
