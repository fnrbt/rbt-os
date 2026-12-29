// Host side of nt_profile_media.py: formats and reads the CowFs volumes of NT
// disk partitions with the same code as the OS. Use the Python module instead of
// running this directly; it validates the partition layout first.
//
//   dotnet fsi --define:HOST_TEST --exec scripts/nt_profile_media.fsx
//     format IMAGE (OFFSET BLOCKS)...
//     read IMAGE OFFSET BLOCKS OUTPUT PATH...
//     list IMAGE OFFSET BLOCKS OUTPUT PATH
//
// OFFSET is in bytes, BLOCKS in 4 KiB blocks, and PATH is hexadecimal UTF-16LE.
// read and list open the image read-only and write one answer per file to OUTPUT:
//   u8 status, u32 depth, u32 name bytes, u64 data bytes, UTF-16LE name, data
#load "../lib/storage/BlockClient.fs" "../lib/storage/block_tree.fs" "../lib/storage/VfsScope.fs" "../lib/storage/CowFs.fs"
#load "../user/nt/NtFileNames.fs"

open System
open System.IO
open System.Text

// VfsScope and BlockClient stay qualified: VfsScope.Ok would shadow Result.Ok.
let blockBytes = 4096

let scoped (what: string) (result: VfsScope.ScopeResult<'a>) : 'a =
    match result with
    | VfsScope.Ok value -> value
    | VfsScope.Err error -> failwithf "%s: %A" what error

let checkedResult (what: string) (result: Result<'a, VfsScope.ScopeError>) : 'a =
    match result with
    | Ok value -> value
    | Error error -> failwithf "%s: %A" what error

// ---------------------------------------------------------------------------
// Device
// ---------------------------------------------------------------------------

let openImage (path: string) (access: FileAccess) : FileStream =
    let share = if access = FileAccess.Read then FileShare.Read else FileShare.None
    // A buffer size of one disables buffering, so nothing outside a block is touched.
    new FileStream (path, FileMode.Open, access, share, 1)

/// Exactly the given range of the image, and nothing else.
let createDevice (stream: FileStream) (offset: int64) (blocks: int64) : BlockClient.Device =
    if offset < 0L || blocks <= 0L || offset > stream.Length || blocks > (stream.Length - offset) / int64 blockBytes then
        failwithf "range of %d blocks at byte %d is outside the image" blocks offset
    let writable = stream.CanWrite
    let transfer (block: int64) (data: byte[]) (action: unit -> unit) : Result<unit, BlockClient.BlockError> =
        if isNull data || data.Length <> blockBytes then Error BlockClient.InvalidArg
        elif block < 0L || block >= blocks then Error BlockClient.OutOfBounds
        else
            try
                stream.Position <- offset + block * int64 blockBytes
                action ()
                Ok ()
            with :? IOException -> Error BlockClient.IoError
    let flush () : Result<unit, BlockClient.BlockError> =
        try
            stream.Flush true
            Ok ()
        with :? IOException -> Error BlockClient.IoError
    { Capacity = blocks
      BlockSize = blockBytes
      Writable = writable
      IsLive = fun () -> true
      Read = fun block data -> transfer block data (fun () -> stream.ReadExactly (data, 0, blockBytes))
      Write = fun block data ->
          if writable then transfer block data (fun () -> stream.Write (data, 0, blockBytes))
          else Error BlockClient.Denied
      Flush = fun () -> if writable then flush () else Error BlockClient.Denied }

// ---------------------------------------------------------------------------
// Format
// ---------------------------------------------------------------------------

/// CowFs.format refuses a range whose first two blocks are not blank. The root
/// stays empty: creating the subtrees is up to the OS.
let formatRange (stream: FileStream) (offset: int64) (blocks: int64) : unit =
    let device = createDevice stream offset blocks
    CowFs.format device |> scoped "format" |> CowFs.close
    let volume = CowFs.openVolume device |> scoped "open the formatted volume"
    let entries = CowFs.atomic volume false (fun tx -> CowFs.entries tx CowFs.rootId) |> checkedResult "list the new root"
    CowFs.close volume
    if entries.Length <> 0 then failwith "a new volume is not empty"

// ---------------------------------------------------------------------------
// Read
// ---------------------------------------------------------------------------

// Must match the constants in nt_profile_media.py.
let statusFile = 0
let statusMissing = 1
/// Missing, and the directory which should hold it has no entries at all.
let statusMissingInEmpty = 2
let statusDirectory = 3
let statusNotDirectory = 4
let statusTooLarge = 5

type Answer = { Status: int; Depth: int; Label: byte[]; Data: byte[] }

let problem (status: int) (depth: int) (label: byte[]) : Answer =
    { Status = status; Depth = depth; Label = label; Data = [||] }

let parsePath (hex: string) : byte[][] =
    let raw = Convert.FromHexString hex
    match NtFileNames.parse raw with
    | Ok path when path.Parts.Length > 0 && not path.Absolute && not path.Trailing && not path.ExplicitStream -> path.Parts
    | _ -> failwithf "not a relative NT file path: %s" (Encoding.Unicode.GetString raw)

/// The object at a path, or why there is none.
let walk (tx: CowFs.Tx) (parts: byte[][]) : Result<CowFs.ObjectInfo, Answer> =
    let mutable at : CowFs.ObjectInfo = CowFs.info tx CowFs.rootId |> checkedResult "read the root"
    let mutable failure : Answer option = None
    let mutable i = 0
    while failure.IsNone && i < parts.Length do
        if not at.Directory then failure <- Some (problem statusNotDirectory i [||])
        else
            match CowFs.lookupEntry tx at.Id parts.[i] NtFileNames.fold |> checkedResult "look up a name" with
            | Some entry -> at <- entry.Info
            | None ->
                let siblings = CowFs.entries tx at.Id |> checkedResult "list a directory"
                failure <- Some (problem (if siblings.Length = 0 then statusMissingInEmpty else statusMissing) i [||])
        i <- i + 1
    match failure with
    | Some answer -> Error answer
    | None -> Ok at

/// limit bounds sparse files, whose length says nothing about the volume's size.
let readObject (tx: CowFs.Tx) (limit: int64) (info: CowFs.ObjectInfo) (label: byte[]) : Answer =
    if info.Directory then problem statusDirectory 0 label
    elif info.Length > limit then problem statusTooLarge 0 label
    else
        let data = CowFs.readStream tx info.Id 0L (int info.Length) |> checkedResult "read a file"
        if int64 data.Length <> info.Length then failwith "short read of a file"
        { Status = statusFile; Depth = 0; Label = label; Data = data }

let readPath (tx: CowFs.Tx) (limit: int64) (parts: byte[][]) : Answer =
    match walk tx parts with
    | Error answer -> answer
    | Ok info -> readObject tx limit info [||]

let listPath (tx: CowFs.Tx) (limit: int64) (parts: byte[][]) : Answer[] =
    match walk tx parts with
    | Error answer -> [| answer |]
    | Ok info when not info.Directory -> [| problem statusNotDirectory parts.Length [||] |]
    | Ok info ->
        CowFs.entries tx info.Id
        |> checkedResult "list a directory"
        |> Array.map (fun (entry: CowFs.Entry) -> readObject tx limit entry.Info entry.Name)

/// Run one read transaction, then write its answers.
let query (image: string) (offset: int64) (blocks: int64) (output: string)
          (body: CowFs.Tx -> int64 -> Answer[]) : unit =
    use stream = openImage image FileAccess.Read
    // Read-only, so opening neither flushes nor frees what a crash left detached.
    let volume = CowFs.openVolume (createDevice stream offset blocks) |> scoped "open the volume"
    let limit = min (blocks * int64 blockBytes) (int64 System.Array.MaxLength)
    let answers = CowFs.atomic volume false (fun tx -> Ok (body tx limit)) |> checkedResult "read the volume"
    CowFs.close volume
    use writer = new BinaryWriter (new FileStream (output, FileMode.CreateNew, FileAccess.Write))
    for answer in answers do
        writer.Write (byte answer.Status)
        writer.Write (uint32 answer.Depth)
        writer.Write (uint32 answer.Label.Length)
        writer.Write (uint64 answer.Data.Length)
        writer.Write (answer.Label)
        writer.Write (answer.Data)

// ---------------------------------------------------------------------------
// Commands
// ---------------------------------------------------------------------------

let execute (args: string list) : unit =
    match args with
    | "format" :: image :: ranges when not ranges.IsEmpty && ranges.Length % 2 = 0 ->
        use stream = openImage image FileAccess.ReadWrite
        for range in List.chunkBySize 2 ranges do
            formatRange stream (Int64.Parse range.[0]) (Int64.Parse range.[1])
    | "read" :: image :: offset :: blocks :: output :: paths when not paths.IsEmpty ->
        let parsed = paths |> List.map parsePath |> Array.ofList
        query image (Int64.Parse offset) (Int64.Parse blocks) output (fun tx limit -> Array.map (readPath tx limit) parsed)
    | [ "list"; image; offset; blocks; output; path ] ->
        let parts = parsePath path
        query image (Int64.Parse offset) (Int64.Parse blocks) output (fun tx limit -> listPath tx limit parts)
    | _ -> failwith "expected format, read or list; see the head of this script"

try
    execute (List.tail (List.ofArray fsi.CommandLineArgs))
with error ->
    eprintfn "%s" error.Message
    exit 1
