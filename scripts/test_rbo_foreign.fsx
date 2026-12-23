#load "../os/rbo.fs"

open System
open System.IO
open System.Text

let mutable passed = 0
let mutable failed = 0
let check label cond =
    if cond then passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" label

let private writeStr (bw: BinaryWriter) (s: string) =
    let b = Encoding.UTF8.GetBytes s
    bw.Write(uint32 b.Length)
    bw.Write b

type RawSym = { Name: string; Sec: string; Off: int; Size: int; Flags: byte; Align: int }
type RawReloc = { Instr: int; Form: byte; Site: int; Kind: byte; Sym: string; Addend: int64 }

let private buildV3 (text: byte[]) (rodata: byte[]) (data: byte[]) (syms: RawSym[]) (rels: RawReloc[]) : byte[] =
    use ms = new MemoryStream()
    use bw = new BinaryWriter(ms, Encoding.UTF8, true)
    bw.Write(Encoding.ASCII.GetBytes "RBTAOTM1")
    bw.Write 3u
    bw.Write 0u
    bw.Write 3u
    writeStr bw ".text"; bw.Write 16u; bw.Write(uint32 text.Length); bw.Write text
    writeStr bw ".rodata"; bw.Write 8u; bw.Write(uint32 rodata.Length); bw.Write rodata
    writeStr bw ".data"; bw.Write 8u; bw.Write(uint32 data.Length); bw.Write data
    bw.Write(uint32 syms.Length)
    for s in syms do
        writeStr bw s.Name
        writeStr bw s.Sec
        bw.Write s.Off
        bw.Write s.Size
        bw.Write s.Flags
        bw.Write(uint32 s.Align)
    bw.Write(uint32 rels.Length)
    for r in rels do
        bw.Write r.Instr
        bw.Write r.Form
        bw.Write r.Site
        bw.Write r.Kind
        writeStr bw r.Sym
        bw.Write r.Addend
    bw.Write 0u // data relocs
    bw.Write 0u // gc table
    bw.Flush()
    ms.ToArray()

// 1. Valid v3 symbol flags: 0, 1, 3 (Exported+NoAllocSysV), 4 (Helper), 5 (Exported+Helper)
let text = Array.create 48 0xC3uy
// managed fn at 0..15 (0x90 nop fill so we can prove linkForeign overwrites it with 0xCC)
for i = 0 to 15 do text.[i] <- 0x90uy
// sysv helper at 16..31
text.[16] <- 0x48uy; text.[17] <- 0xC3uy
// sysv root at 32..47 calling helper at 16 (reloc at 32..36)
text.[32] <- 0xE8uy; text.[33] <- 0uy; text.[34] <- 0uy; text.[35] <- 0uy; text.[36] <- 0uy
text.[37] <- 0xC3uy

let goodObj =
    buildV3 text [||] (Array.zeroCreate 8)
        [| { Name = "managed_fn"; Sec = ".text"; Off = 0; Size = 16; Flags = 1uy; Align = 0 }
           { Name = "sysv_helper"; Sec = ".text"; Off = 16; Size = 16; Flags = 4uy; Align = 0 }
           { Name = "sysv_entry"; Sec = ".text"; Off = 32; Size = 16; Flags = 3uy; Align = 16 }
           { Name = "exported_helper"; Sec = ".text"; Off = 16; Size = 0; Flags = 5uy; Align = 0 } |]
        [| { Instr = 32; Form = 1uy; Site = 33; Kind = 0uy; Sym = "sysv_helper"; Addend = 0L } |]

check "parse valid v3 object with flags 1,3,4,5" (Rbo.parse goodObj true 64 |> Option.isSome)

let baseVa = 0x530000800000L
match Rbo.linkForeign goodObj baseVa with
| None -> check "linkForeign valid v3 object" false
| Some img ->
    check "exports ONLY NoAllocSysV root (no managed, no helper)" (img.Exports = [| ("sysv_entry", baseVa + 32L) |])
    check "managed code bytes overwritten with INT3 (0xCC)" (img.TextBytes.[0] = 0xCCuy && img.TextBytes.[15] = 0xCCuy)
    check "helper bytes preserved" (img.TextBytes.[16] = 0x48uy && img.TextBytes.[17] = 0xC3uy)
    check "call rel32 patched from 37 -> 16 (-21)" (BitConverter.ToInt32(img.TextBytes, 33) = -21)

// 2. Invalid v3 flag combinations MUST be rejected
for badFlag in [| 2uy; 6uy; 7uy; 8uy; 0xFFuy |] do
    let bad = buildV3 [| 0xC3uy |] [||] [||] [| { Name = "x"; Sec = ".text"; Off = 0; Size = 1; Flags = badFlag; Align = 0 } |] [||]
    check (sprintf "reject invalid v3 flags 0x%02X" badFlag) (Rbo.parse bad true 64 |> Option.isNone)

// 3. linkForeign rejects external/undefined relocation inside NoAllocSysV closure
let badExt =
    buildV3 text [||] [||]
        [| { Name = "sysv_entry"; Sec = ".text"; Off = 32; Size = 16; Flags = 3uy; Align = 16 } |]
        [| { Instr = 32; Form = 1uy; Site = 33; Kind = 0uy; Sym = "rt_gc"; Addend = 0L } |]
check "linkForeign rejects external reloc in SysV closure" (Rbo.linkForeign badExt baseVa |> Option.isNone)

// 4. linkForeign rejects .data relocation inside NoAllocSysV closure
let badData =
    buildV3 text [||] (Array.zeroCreate 8)
        [| { Name = "sysv_entry"; Sec = ".text"; Off = 32; Size = 16; Flags = 3uy; Align = 16 }
           { Name = "__rbt_statics"; Sec = ".data"; Off = 0; Size = 8; Flags = 1uy; Align = 8 } |]
        [| { Instr = 32; Form = 2uy; Site = 33; Kind = 1uy; Sym = "__rbt_statics"; Addend = 0L } |]
check "linkForeign rejects .data reloc in SysV closure" (Rbo.linkForeign badData baseVa |> Option.isNone)

// 5. linkForeign rejects __rbt_heap_literals relocation inside NoAllocSysV closure
let badLit =
    buildV3 text (Array.zeroCreate 16) [||]
        [| { Name = "sysv_entry"; Sec = ".text"; Off = 32; Size = 16; Flags = 3uy; Align = 16 }
           { Name = "__rbt_heap_literals"; Sec = ".rodata"; Off = 8; Size = 8; Flags = 1uy; Align = 8 } |]
        [| { Instr = 32; Form = 2uy; Site = 33; Kind = 1uy; Sym = "__rbt_heap_literals"; Addend = 0L } |]
check "linkForeign rejects __rbt_heap_literals reloc in SysV closure" (Rbo.linkForeign badLit baseVa |> Option.isNone)

// 6. linkForeign ignores external reloc belonging strictly to a managed symbol
let mixedOk =
    buildV3 text [||] [||]
        [| { Name = "managed_fn"; Sec = ".text"; Off = 0; Size = 16; Flags = 1uy; Align = 0 }
           { Name = "sysv_entry"; Sec = ".text"; Off = 32; Size = 16; Flags = 3uy; Align = 16 } |]
        [| { Instr = 0; Form = 1uy; Site = 1; Kind = 0uy; Sym = "rt_gc"; Addend = 0L } |]
check "linkForeign accepts shared rbo with external reloc only in managed code"
    (match Rbo.linkForeign mixedOk baseVa with
     | Some img -> img.Exports = [| ("sysv_entry", baseVa + 32L) |] && img.TextBytes.[0] = 0xCCuy
     | None -> false)

printfn "test_rbo_foreign: passed=%d failed=%d" passed failed
if failed > 0 then exit 1
