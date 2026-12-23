#load "../tools/osimg/AotFile.fs" "../os/rbo.fs"
open System.IO
open OsImg.AotFile

let work = fsi.CommandLineArgs.[1]
let blend = File.ReadAllBytes(Path.Combine(work, "blend.rbo"))
let expected = File.ReadAllBytes(Path.Combine(work, "blend.rbx"))
let pack b =
    match Rbo.load b with
    | Some image -> image
    | None -> failwith "rejected valid RBO"
let reject reason bytes =
    if Rbo.load bytes <> None then failwithf "accepted %s" reason

if pack blend <> expected then failwith "Blend differs from tools/osimg/box.fsx"
// V1 has the same sections and relocations but no per-symbol alignment.
let version1 =
    let m = read blend
    let prefix = (write { m with Symbols = [||]; Relocations = [||]; GcTable = [||] }).Length - 12
    let mutable pos = prefix
    use stream = new MemoryStream()
    stream.Write(blend, 0, prefix)
    for _ in m.Symbols do
        let skipString i = i + 4 + System.BitConverter.ToInt32(blend, i)
        let stop = skipString (skipString pos) + 9
        stream.Write(blend, pos, stop - pos)
        pos <- stop + 4
    stream.Write(blend, pos, blend.Length - pos)
    let bytes = stream.ToArray()
    bytes.[8] <- 1uy
    bytes
if pack version1 <> expected then failwith "v1 Blend image"
for length = 0 to blend.Length - 1 do reject "truncated Blend" (Array.take length blend)
reject "trailing garbage" (Array.append blend [|0uy|])
let corrupt (offset: int) (value: int) =
    let b = Array.copy blend
    System.BitConverter.GetBytes(value).CopyTo(b, offset)
    reject (sprintf "invalid word at %d" offset) b
corrupt 0 0
corrupt 8 4
corrupt 12 1
corrupt 16 2
corrupt 20 0x7FFFFFFF
corrupt 29 17
corrupt 33 -1

// This compiler resolves calls within Blend before writing the object. Cover
// link-time calls, both rel8 boundaries, and RIP-relative rodata separately.
let symbol name section offset size =
    { Name = name; Section = section; Offset = offset; Size = size; IsExported = true; Align = 1 }
let rel ins form site kind target addend =
    { Offset = ins; SiteKind = form; SitePos = site; Kind = kind; Symbol = target; Addend = addend }
let entry = symbol "<main>" ".text" 2 126
let fn = symbol "fn" ".text" 128 2
let constant = symbol "c" ".rodata" 0 4
let text = Array.create 144 0xC3uy
Array.blit [|0xEBuy;0uy;0xE8uy;0uy;0uy;0uy;0uy;0x48uy;0x8Duy;5uy;0uy;0uy;0uy;0uy|] 0 text 0 14
text.[126] <- 0xEBuy
let forward = rel 0 ShortBranch 1 CallRel "fn" 1L
let call = rel 2 LongBranch 3 CallRel "fn" 0L
let lea = rel 7 AddressOf 10 LeaRel "c" 3L
let backward = rel 126 ShortBranch 127 CallRel "<main>" -2L
let sample =
    { empty with Text = text; TextAlign = 32; RodataAlign = 64; Rodata = [|7uy;8uy;9uy;10uy|]
                 Symbols = [|entry;fn;constant|]; Relocations = [|forward;call;lea;backward|] }
let linked = pack (write sample)
let at i = System.BitConverter.ToInt32(linked, i)
if linked.Length <> 196 || at 8 <> 34 || at 12 <> 176 || linked.[33] <> 127uy || at 35 <> 121 ||
   at 42 <> 149 || linked.[159] <> 128uy || linked.[192..] <> sample.Rodata then
    failwith "scalar section placement or internal displacements"

let bad reason m = reject reason (write m)
let badRel reason r = bad reason { sample with Relocations = [|r|] }
badRel "rel8 overflow" { forward with Addend = 2L }
badRel "rel8 underflow" { backward with SitePos = 128 }
badRel "out-of-text site" { call with SitePos = 141 }
badRel "unresolved import" { call with Symbol = "extern" }
badRel "external target" { call with Addend = System.Int64.MaxValue }
badRel "absolute relocation" { call with Kind = Abs64; SiteKind = Imm64 }
badRel "jump to rodata" { lea with Kind = CallRel }
badRel "out-of-rodata target" { lea with Addend = 4L }
bad "mutable address"
    { sample with Data = Array.zeroCreate 4; Symbols = [|entry;fn;{constant with Section = ".data"}|]
                  Relocations = [|{lea with Addend = 0L}|] }
bad "heap literals" { sample with Symbols = [|entry;fn;{constant with Name = "__rbt_heap_literals"}|]; Relocations = [||] }
bad "nonzero data" { sample with Data = [|1uy|] }
bad "extra statics" { sample with Data = Array.zeroCreate 9 }
bad "data relocation" { sample with DataRelocations = [|{ Section = ".rodata"; Offset = 0; Symbol = "fn"; Addend = 0L }|] }
bad "duplicate symbol" { sample with Symbols = [|entry;fn;constant;fn|] }
bad "private entry" { sample with Symbols = [|{entry with IsExported = false};fn;constant|] }
bad "invalid entry span" { sample with Symbols = [|{entry with Size = 143};fn;constant|] }
bad "oversized image" { sample with Text = Array.zeroCreate 2097152 }

// Run the same parser under rbtc's native backend, then separately compile
// the real grant, call and release path with the IPC layer.
let literal (bytes: byte[]) = bytes |> Array.map (sprintf "%duy") |> String.concat ";"
let probe = sprintf """module RboProbe
let blend () = [|%s|]
#if RBO_HOST
let check input (expected: byte[]) =
    match Rbo.load input with
    | None -> false
    | Some image ->
        let mutable i = 0
        while i < image.Length && i < expected.Length && image.[i] = expected.[i] do i <- i + 1
        i = image.Length && i = expected.Length
let main () =
    if check (blend ()) [|%s|] && check [|%s|] [|%s|] then 1L else 0L
#else
let main () : int64 =
    match Rbo.load (blend ()) with
    | None -> -1L
    | Some image ->
        let result = boxCall image 0xFFFF000000000000L
        boxRelease image
        match result with Some pixel -> pixel | None -> -1L
#endif
"""
File.WriteAllText(Path.Combine(work, "probe.fs"), probe (literal blend) (literal expected) (literal (write sample)) (literal linked))
