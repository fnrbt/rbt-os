// dotnet fsi tools/osimg/box.fsx input.rbo output.rbx
#load "AotFile.fs"
open System.IO
open OsImg.AotFile

let args = fsi.CommandLineArgs
let m = read (File.ReadAllBytes args.[1])
let entry = m.Symbols |> Array.filter (fun s -> s.IsExported && s.Name = "<main>") |> Array.exactlyOne
// rbtc emits an empty statics slot and the zero heap-literal size even
// for a scalar entry. Neither is a dependency of the resulting image.
if m.Arch <> 0 || entry.Section <> ".text" || entry.Offset < 0 || entry.Size <= 0 ||
   entry.Offset > m.Text.Length - entry.Size || m.DataRelocations.Length <> 0 ||
   m.Data.Length > 8 || Array.exists ((<>) 0uy) m.Data ||
   Array.exists (fun s -> s.Name = "__rbt_heap_literals" && s.Size > 0) m.Symbols then
    failwith "expected a stateless x64 scalar module"
let align n a =
    if a < 0 || a > 4096 || (a &&& (a - 1)) <> 0 then failwith "unsupported alignment"
    if a < 2 then n else (n + a - 1) &&& -a
let text = align 16 m.TextAlign
let ro = align (text + m.Text.Length) m.RodataAlign
let size = ro + m.Rodata.Length
if size > 2097152 then failwith "box exceeds contiguous storage limit"
let image = Array.zeroCreate<byte> size
let put32 i v = System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(System.Span<byte>(image, i, 4), v)
put32 0 0x31584252
put32 4 size
put32 8 (text + entry.Offset)
put32 12 (text + m.Text.Length)
Array.blit m.Text 0 image text m.Text.Length
Array.blit m.Rodata 0 image ro m.Rodata.Length
for r in m.Relocations do
    let s = m.Symbols |> Array.filter (fun s -> s.Name = r.Symbol) |> Array.exactlyOne
    let start, length =
        match s.Section with
        | ".text" -> text, m.Text.Length
        | ".rodata" when r.Kind = LeaRel -> ro, m.Rodata.Length
        | _ -> failwithf "unsupported dependency: %s" r.Symbol
    let target = int64 s.Offset + r.Addend
    let site = text + r.SitePos
    if target < 0L || target >= int64 length || r.SitePos < 0 then failwith "invalid relocation"
    let delta = start + int target - site
    match r.Kind, r.SiteKind with
    | (CallRel | LeaRel), (LongBranch | AddressOf) when r.SitePos <= m.Text.Length - 4 -> put32 site (delta - 4)
    | CallRel, ShortBranch when r.SitePos < m.Text.Length && delta >= -127 && delta <= 128 -> image.[site] <- byte (delta - 1)
    | _ -> failwithf "unsupported relocation to %s" r.Symbol
File.WriteAllBytes(args.[2], image)
