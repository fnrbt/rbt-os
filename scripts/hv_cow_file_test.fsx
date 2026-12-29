#load "../os/units.fs" "../services/virtualization/hv_cow.fs"

open System
open System.Buffers.Binary
open System.IO
open HvCow

let check message condition = if not condition then failwith message
let path = fsi.CommandLineArgs.[1]
let shared = Path.Combine(path, "cow-base.img")
let left = Path.Combine(path, "disk0.img")
let right = Path.Combine(path, "disk1.img")
let start = 2048L * 512L
let sectors = 601L
let baseBlocks = 1L + sectors
let overlayBlocks = 3L + 68L * 8L // two allocation-log sectors
let original = File.ReadAllBytes(Path.Combine(path, "raw"))
let baseBefore = File.ReadAllBytes shared

// The production engine uses explicit 512-byte file offsets here instead of
// the kernel block driver. Open the same supplied media again to test replay.
let withBacking overlay mode action =
    use source = File.Open(shared, FileMode.Open, FileAccess.Read, FileShare.Read)
    use disk = File.Open(overlay, FileMode.Open, mode, FileShare.Read)
    let buffers = [| Array.zeroCreate<byte> (int Cow.ScratchBytes); Array.zeroCreate<byte> 131072 |]
    let read (file: FileStream) lba count buf off =
        file.Position <- start + lba * 512L
        file.ReadExactly(buffers.[buf], int off, count * 512)
        true
    let io: Cow.Io =
        { ReadBase = read source
          ReadOverlay = read disk
          WriteOverlay = fun lba count buf off ->
            disk.Position <- start + lba * 512L
            disk.Write(buffers.[buf], int off, count * 512)
            true
          FlushOverlay = fun () -> disk.Flush(true); true
          GetWord = fun buf off -> BinaryPrimitives.ReadInt32LittleEndian(buffers.[buf].AsSpan(int off, 4))
          PutWord = fun buf off value -> BinaryPrimitives.WriteInt32LittleEndian(buffers.[buf].AsSpan(int off, 4), value)
          Copy = fun dst doff src soff n ->
            Array.Copy(buffers.[src], int soff, buffers.[dst], int doff, int n)
            true }
    action io buffers.[1]

let withView overlay mode action =
    withBacking overlay mode (fun io stage ->
        match Cow.openView io baseBlocks overlayBlocks 0 with
        | None -> failwith ("cannot reopen " + overlay)
        | Some view -> action view stage)

let fill (stage: byte[]) value count = Array.Fill(stage, value, 0, count * 512)
let write view stage lba count value =
    fill stage value count
    check (sprintf "write %d + %d" lba count) (Cow.write view lba count 1)
let read view (stage: byte[]) lba count =
    check (sprintf "read %d + %d" lba count) (Cow.read view lba count 1)
    stage.AsSpan(0, count * 512).ToArray()
let expectBase view stage lba count =
    let offset = int lba * 512
    check (sprintf "base mismatch at %d" lba) (read view stage lba count = original.[offset .. offset + count * 512 - 1])
let expectValue view stage lba count value =
    check (sprintf "wrong data at %d" lba) (read view stage lba count = Array.create (count * 512) value)

withView left FileAccess.ReadWrite (fun view stage ->
    check "wrong guest capacity" (Cow.capacity view = sectors)
    expectBase view stage 0L 40
    write view stage 7L 3 0xB5uy // partial writes spanning two clusters
    expectBase view stage 0L 7
    expectValue view stage 7L 3 0xB5uy
    expectBase view stage 10L 22
    write view stage (sectors - 1L) 1 0x8Auy // one-sector final cluster
    for cluster in 2 .. 66 do write view stage (int64 cluster * 8L) 8 (byte cluster)
    // An out-of-space request crossing from a mapped cluster must not write
    // even its mapped prefix. Rewrites of existing slots still work.
    fill stage 0xCCuy 2
    check "overfull overlay allowed write" (not (Cow.write view (67L * 8L - 1L) 2 1))
    expectValue view stage (67L * 8L - 1L) 1 66uy
    expectBase view stage (67L * 8L) 2
    write view stage 7L 1 0x91uy
    check "out-of-range I/O accepted" (not (Cow.write view (sectors - 1L) 2 1) && not (Cow.read view -1L 1 1))
    check "left flush" (Cow.flush view))

withView right FileAccess.ReadWrite (fun view stage ->
    expectBase view stage 0L 32
    expectBase view stage (sectors - 1L) 1
    write view stage 7L 3 0xC4uy
    check "right flush" (Cow.flush view))

withView left FileAccess.Read (fun view stage ->
    expectValue view stage 7L 1 0x91uy
    expectValue view stage 8L 2 0xB5uy
    expectValue view stage (66L * 8L) 8 66uy
    expectValue view stage (sectors - 1L) 1 0x8Auy)

let rightBefore = File.ReadAllBytes right
withBacking left FileAccess.ReadWrite (fun io _ ->
    check "rollback denied" (Cow.rollback io baseBlocks overlayBlocks 0))
withView left FileAccess.ReadWrite (fun view stage ->
    expectBase view stage 0L 32
    expectBase view stage (sectors - 1L) 1
    expectBase view stage (66L * 8L) 8
    write view stage 24L 8 0xDAuy
    check "post-rollback flush" (Cow.flush view))
withView left FileAccess.Read (fun view stage ->
    expectValue view stage 24L 8 0xDAuy
    expectBase view stage 7L 3
    expectBase view stage (66L * 8L) 8)
withView right FileAccess.Read (fun view stage -> expectValue view stage 7L 3 0xC4uy)
check "base was modified" (baseBefore = File.ReadAllBytes shared)
check "rollback touched its peer" (rightBefore = File.ReadAllBytes right)

// A mismatched base/overlay pair cannot be replayed or rolled back.
let alien = Path.Combine(path, "alien", "disk0.img")
let alienBefore = File.ReadAllBytes alien
withBacking alien FileAccess.ReadWrite (fun io _ ->
    check "foreign overlay opened" (Cow.openView io baseBlocks overlayBlocks 0 |> Option.isNone)
    check "foreign overlay rolled back" (not (Cow.rollback io baseBlocks overlayBlocks 0)))
check "denied rollback touched backing" (alienBefore = File.ReadAllBytes alien)

// Reject a non-prefix current-generation map rather than reviving corrupt
// data after the allocator fills the hole.
do
    use corrupt = File.Open(left, FileMode.Open, FileAccess.Write)
    corrupt.Position <- start + 512L + 8L * 2L
    corrupt.Write([| 2uy; 0uy; 0uy; 0uy; 1uy; 0uy; 0uy; 0uy |])
withBacking left FileAccess.Read (fun io _ ->
    check "map hole revived a stale record" (Cow.openView io baseBlocks overlayBlocks 0 |> Option.isNone))
printfn "PASS: bounded file-backed COW replay, isolation and rollback"
