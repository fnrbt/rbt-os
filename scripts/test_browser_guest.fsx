#load "../../rbt-compiler/stdlib/BitConverter.fs"
#load "../user/browser/EngineElf.fs"
open System
open System.IO

let work = fsi.CommandLineArgs.[1]
let file name = Path.Combine(work, name)
let frames path expected =
    use reader = new BinaryReader(File.OpenRead(file path))
    let ops = expected |> Array.map (fun side ->
        let header = reader.ReadUInt32()
        if int (header >>> 24) <> 128 + side then failwithf "wrong profile: %s %x" path header
        let size = int header &&& 0xFFFFFF
        let data = reader.ReadBytes size
        if size < 4 || data.Length <> size then failwith "invalid display list"
        data)
    if reader.BaseStream.Position <> reader.BaseStream.Length then failwith "trailing frame data"
    ops
let a = frames "variant.wire" [|0;0;0;1;0|]
let b = frames "reopen.wire" [|1;0;0|]
if a.[0] = a.[3] || b.[0] <> a.[3] || a.[4] <> a.[0] || b.[2] <> a.[0] then failwith "DOM paint/state disagreement"

// Keep stdin open with no further input. The VM itself must schedule the
// third frame, not a subsequent keystroke or synthetic event from the test.
let checkTimer () =
    let start = Diagnostics.ProcessStartInfo(file "variant.pages", UseShellExecute=false, RedirectStandardInput=true, RedirectStandardOutput=true)
    use worker = Diagnostics.Process.Start start
    use reader = new BinaryReader(worker.StandardOutput.BaseStream)
    worker.StandardInput.BaseStream.Write([|128uy; byte 't'|],0,2)
    worker.StandardInput.BaseStream.Flush()
    for i in [0;0;3] do
        let header = reader.ReadUInt32()
        let data = reader.ReadBytes(int header &&& 0xFFFFFF)
        if data <> a.[i] then failwithf "timer paint mismatch %d" i
    worker.StandardInput.Close()
    if not (worker.WaitForExit 2000) || worker.ExitCode <> 0 then failwith "timer world did not retire"
checkTimer ()

let readHeader name =
    use stream = File.OpenRead(file name)
    use r = new BinaryReader(stream)
    let head = r.ReadBytes EngineElf.headerSize
    let size = int stream.Length
    let image = EngineElf.parse head size |> Option.defaultWith (fun () -> failwithf "rejected %s" name)
    for i,load in Array.indexed image.Loads do
        if EngineElf.find image load.Start <> i || EngineElf.find image (load.Finish-1L) <> i || EngineElf.find image load.Finish = i then
            failwithf "bad fault boundaries in load %d" i
    if EngineElf.find image EngineElf.stackBase >= 0 then failwith "stack is executable image data"
    let reject (index: int) (n: int64) =
        let data = Array.copy head
        BitConverter.GetBytes(int64 n).CopyTo(data,index)
        if Option.isSome (EngineElf.parse data size) then failwithf "accepted malformed image at %d" index
    reject 24 image.Loads.[0].Start // data entry
    reject (64+8) (int64 size) // file overrun
    reject (64+16) 0L // supervisor mapping
    reject (64+40) Int64.MaxValue // end wraps
    reject (64+56+16) image.Loads.[0].Start // overlap
    if Option.isSome (EngineElf.parse head (size - 4096)) then failwith "accepted truncated ELF"
    head, size
let head, size = readHeader "guest.pages"
readHeader "variant.pages" |> ignore
// Pass the genuine client headers (including its RX entry) to rbtc. Omit
// unrelated VM ranges so this probe does not compile a giant byte literal.
let prefix = head.[0..64+4*56-1]
prefix.[56] <- 4uy
prefix.[57] <- 0uy
let bytes = prefix |> Array.map (fun v -> string v + "uy") |> String.concat ";"
File.WriteAllText(file "ImageProbe.fs", $"""module ImageProbe
let main () =
    let data = [|{bytes}|]
    match EngineElf.parse data {size} with
    | Some image when EngineElf.find image image.Entry = 1 && EngineElf.find image EngineElf.stackBase < 0 ->
        data.[124] <- 7uy
        match EngineElf.parse data {size} with None -> 42 | _ -> 1
    | _ -> 2
""")
