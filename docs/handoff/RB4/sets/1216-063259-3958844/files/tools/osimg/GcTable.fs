/// Merge per-module RBTGCTB1 stack-map tables (rbt AotObject.serializeGcTable)
/// into one image table, rebasing code offsets to the linked .text.
module OsImg.GcTable

open System
open System.IO
open System.Text

type private Parsed =
    { Funcs: int[][]      // codeOff codeSize frameSize spStart spCount nameOff nameLen
      Sps: int[][]        // codeOff frameSize baseOff slotCount flags bmStart bmCount
      Bitmap: uint64[]
      Strings: byte[] }

let private parse (b: byte[]) =
    use br = new BinaryReader(new MemoryStream(b, false))
    let magic = Encoding.ASCII.GetString(br.ReadBytes 8)
    if magic <> "RBTGCTB1" then failwithf "bad GC table magic '%s'" magic
    let ver = br.ReadUInt32()
    if ver <> 1u then failwithf "GC table version %d unsupported" ver
    let nf = int (br.ReadUInt32())
    let ns = int (br.ReadUInt32())
    let nb = int (br.ReadUInt32())
    let sl = int (br.ReadUInt32())
    let row () = Array.init 7 (fun _ -> br.ReadInt32())
    let funcs = Array.init nf (fun _ -> row ())
    let sps = Array.init ns (fun _ -> row ())
    let bm = Array.init nb (fun _ -> br.ReadUInt64())
    { Funcs = funcs; Sps = sps; Bitmap = bm; Strings = br.ReadBytes sl }

/// `tables`: (blob, delta) where delta = the module's .text offset in the
/// linked text. Modules must be given in increasing delta order.
let merge (tables: (byte[] * int) list) : byte[] =
    let funcs = ResizeArray<int[]>()
    let sps = ResizeArray<int[]>()
    let bm = ResizeArray<uint64>()
    use strs = new MemoryStream()
    for blob, delta in tables do
        if blob.Length > 0 then
            let p = parse blob
            let spBase, bmBase, strBase = sps.Count, bm.Count, int strs.Length
            for f in p.Funcs do
                funcs.Add [| f.[0] + delta; f.[1]; f.[2]; f.[3] + spBase; f.[4]; f.[5] + strBase; f.[6] |]
            for s in p.Sps do
                sps.Add [| s.[0] + delta; s.[1]; s.[2]; s.[3]; s.[4]; s.[5] + bmBase; s.[6] |]
            bm.AddRange p.Bitmap
            strs.Write(p.Strings, 0, p.Strings.Length)
    use ms = new MemoryStream()
    use bw = new BinaryWriter(ms)
    bw.Write(Encoding.ASCII.GetBytes "RBTGCTB1")
    bw.Write 1u
    bw.Write(uint32 funcs.Count)
    bw.Write(uint32 sps.Count)
    bw.Write(uint32 bm.Count)
    bw.Write(uint32 strs.Length)
    for f in funcs do for x in f do bw.Write x
    for s in sps do
        for i in 0 .. 6 do
            if i = 4 then bw.Write(uint32 s.[i]) else bw.Write s.[i]
    for w in bm do bw.Write w
    bw.Write(strs.ToArray())
    bw.Flush()
    ms.ToArray()

/// Function names and their [start, end) offsets in a table (for maps/tests).
let functions (blob: byte[]) : (string * int * int) list =
    if blob.Length = 0 then []
    else
        let p = parse blob
        [ for f in p.Funcs -> Encoding.UTF8.GetString(p.Strings, f.[5], f.[6]), f.[0], f.[0] + f.[1] ]
