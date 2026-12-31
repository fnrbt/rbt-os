#!/usr/bin/env bash
# Zero-copy bulk disk verification for user/nt/nt_services.fs:
# Proves 0 kCopy / 0 desktopStageCopy calls and 1 provider IPC per 64..256 sector extent
# via desktopBlockBulkSlice, desktopBulkRead, desktopBulkWrite, desktopInstallBulkRead,
# DesktopDiskPipe, and direct-mapped shared exchange alias elision.
set -euo pipefail
cd "$(dirname "$0")/.."
export TMPDIR="${TMPDIR:-$PWD/.tmp}"
mkdir -p "$TMPDIR"
work=$(mktemp -d "$TMPDIR/nt-disk-zc.XXXXXXXX")
trap 'rm -rf "$work"' EXIT

testfile="$work/test_nt_disk_zero_copy.fsx"
{
printf '#load "%s"\n' "$PWD/lib/storage/VfsScope.fs" "$PWD/user/nt/nt_vfs_bridge.fs"
cat <<'FS'
open System
[<Measure>] type bytes
[<Measure>] type kva
[<Measure>] type bufh
[<Measure>] type endpointctl
[<Measure>] type sendendpoint
[<Measure>] type recvendpoint
[<Measure>] type pid
[<Measure>] type procidentity
type Pid = int<pid>
type KPtr = int64<kva>
type BufH = int<bufh>
type EndpointCtl = int64<endpointctl>
type SendEndpoint = int64<sendendpoint>
type RecvEndpoint = int64<recvendpoint>
type ProcIdentity = int64<procidentity>
type BdevPartition = int
module Cow =
    let Sector = 512<bytes>
let check condition msg = if not condition then failwith msg

let memory = Array.zeroCreate<byte> (16 * 0x40000) // 4 MiB arena
let kptrNull : KPtr = 0L<kva>
let kIsNull (p: KPtr) = p = kptrNull
let kAdd (p: KPtr) (off: int<bytes>) : KPtr = p + int64 (int off) * 1L<kva>
let kRd8 (p: KPtr) (off: int<bytes>) : int = int memory.[int p + int off]
let kWr8 (p: KPtr) (off: int<bytes>) (v: int) : unit = memory.[int p + int off] <- byte v
let kRd32 (p: KPtr) (off: int<bytes>) : int = BitConverter.ToInt32(memory, int p + int off)
let deadlineNever = Int64.MaxValue
let ENDPOINT_CLOSED = -2

let client = 11
let provider = 22
let mutable running = client
let processes = [| 0; 0; client; 0; 0; provider |]
let ipcSerialOfPid (pid: int) : int = if pid > 0 && pid < processes.Length then processes.[pid] else 0
let procSerialAlive (serial: int) : int = if serial > 0 && Array.contains serial processes then 1 else 0
let procIdentityOf (pid: Pid) (serial: int) : ProcIdentity =
    ((int64 serial <<< 32) ||| int64 pid) * 1L<procidentity>
let procIdentityPid (identity: ProcIdentity) : Pid =
    int (int64 identity &&& 0xFFFFFFFFL) * 1<pid>
let providerIdentity = procIdentityOf (5 * 1<pid>) provider

type Block = { Address: int64; Length: int; Contiguous: bool; mutable Held: int; mutable Pending: int; mutable Taken: int }
let blocks = ResizeArray<Block>()
let block (h: int) = blocks.[h - 1]
let bufH (raw: int) : BufH = raw * 1<bufh>
let bufRaw (h: BufH) : int = int h
let bufAllocTry (size: int) : int =
    blocks.Add { Address = int64 (blocks.Count + 1) * 0x40000L; Length = size; Contiguous = true; Held = 1; Pending = 0; Taken = 0 }
    blocks.Count
let bufLen (h: int) : int = (block h).Length
let bufIsContig (h: int) : int = if (block h).Contiguous then 1 else 0
let bufAddrPtr (h: int) : KPtr = (block h).Address * 1L<kva>
let bufAddrK (h: BufH) : KPtr = bufAddrPtr (bufRaw h)
let bufRelease (h: int) : unit =
    let b = block h
    if running = client then b.Held <- b.Held - 1 else b.Taken <- b.Taken - 1
let bufShareTo (h: int) (_: int) : int = (block h).Pending <- (block h).Pending + 1; 1
let bufCancelGrant (h: int) (_: int) : unit = (block h).Pending <- (block h).Pending - 1
let bufTakeFrom (h: int) (_: int) : int = (block h).Pending <- (block h).Pending - 1; (block h).Taken <- (block h).Taken + 1; 1

let mutable kCopyCalls = 0
let mutable kCopyBytes = 0
let kCopy (dst: KPtr) (src: KPtr) (size: int<bytes>) : unit =
    kCopyCalls <- kCopyCalls + 1
    kCopyBytes <- kCopyBytes + int size
    Array.Copy(memory, int src, memory, int dst, int size)

let requestTx = 101L<sendendpoint>
let replyRx = 102L<recvendpoint>
let mutable queued : struct (int * int * int * int) option = None
let mutable serve : int -> int -> int -> int -> int = fun _ _ _ _ -> 1
let endpointReceiverForSend (_: SendEndpoint) : int = provider
let endpointSenderForRecv (_: RecvEndpoint) : int = provider
let endpointMoveSend (_: SendEndpoint) (_: ProcIdentity) (_: bool) : SendEndpoint = 0L<sendendpoint>
let endpointMoveRecv (_: RecvEndpoint) (_: ProcIdentity) (_: bool) : RecvEndpoint = 0L<recvendpoint>
let endpointRecvEvent (rx: RecvEndpoint) = rx
let endpointTrySend4To (_: SendEndpoint) (_: int) (a: int) (b: int) (c: int) (d: int) : int =
    queued <- Some (struct (a, b, c, d)); 1
let syncUntil (_: RecvEndpoint) (_: int64) : int =
    let struct (a, b, c, d) = queued.Value
    queued <- None
    running <- provider
    try serve a b c d finally running <- client
FS
sed -n '/^type HvDiskPort = /,/^let private hvDiskServe /{ /^let private hvDiskServe /!p; }' \
    services/virtualization/hv_block.fs
sed -n '/^type DesktopDisk = {/,$p' user/nt/nt_services.fs |
    sed '/^let desktopDiskFromBlockGrant /,/^    desktopDiskFromBlocks /d'
cat <<'FS'

let capacity = 2048
let rng = Random 7
let media = Array.zeroCreate<byte> (capacity * 512)
rng.NextBytes media
let mutable providerCalls = 0
let transfer op (sector: int64) count buf =
    providerCalls <- providerCalls + 1
    if op <> HV_DISK_FLUSH then
        let addr, at, size = int (bufAddrPtr buf), int sector * 512, count * 512
        if op = HV_DISK_READ then Array.Copy(media, at, memory, addr, size)
        else Array.Copy(memory, addr, media, at, size)
    true
serve <- hvDiskServeIo transfer (int64 capacity) client

let port : HvDiskPort = { Request = requestTx; Reply = replyRx; Capacity = int64 capacity; WindowProvider = providerIdentity }
let disk = desktopBlockSlice port 0L 512L
let bulk = desktopBlockBulkSlice port 0L 512L
let install = desktopInstallSlice port 512L 1024L
let stage = desktopMediaStage ()
let env =
    desktopEnvironment disk None
    |> fun e -> desktopAttachBulkDisk e bulk
    |> fun e -> desktopAttachMedia e None install
    |> fun e -> desktopDiskBind e stage

// 1. 256-sector (128 KiB) zero-copy bulk read: 0 kCopy, 1 provider IPC (vs 32x 4 KB copies!)
let shared128k = bufH (bufAllocTry (256 * 512))
kCopyCalls <- 0; kCopyBytes <- 0; providerCalls <- 0
check (desktopBulkRead env shared128k 64L 256 = 0) "bulk read 256 sectors failed"
check (kCopyCalls = 0 && kCopyBytes = 0) (sprintf "expected 0 copies on 128 KiB bulk read, got %d (%d B)" kCopyCalls kCopyBytes)
check (providerCalls = 1) (sprintf "expected 1 provider IPC for 128 KiB read, got %d" providerCalls)
check (MemoryExtensions.SequenceEqual(ReadOnlySpan<byte>(memory, int (bufAddrK shared128k), 256 * 512), ReadOnlySpan<byte>(media, 64 * 512, 256 * 512)))
    "128 KiB bulk read data mismatch"

// 2. 256-sector (128 KiB) zero-copy bulk write: 0 kCopy, 1 provider IPC
let writePattern = Array.init (256 * 512) (fun i -> byte ((i * 29 + 7) % 251))
Array.Copy(writePattern, 0, memory, int (bufAddrK shared128k), writePattern.Length)
kCopyCalls <- 0; kCopyBytes <- 0; providerCalls <- 0
check (desktopBulkWrite env shared128k 128L 256 = 0) "bulk write 256 sectors failed"
check (kCopyCalls = 0 && kCopyBytes = 0) "expected 0 copies on 128 KiB bulk write"
check (providerCalls = 1) "expected 1 provider IPC for 128 KiB write"
check (MemoryExtensions.SequenceEqual(ReadOnlySpan<byte>(media, 128 * 512, 256 * 512), ReadOnlySpan<byte>(writePattern)))
    "128 KiB bulk write data mismatch"

// 3. 64-sector (32 KiB) zero-copy installation bulk read: 0 kCopy (replaces 8x 4 KB desktopStageCopy!)
let shared32k = bufH (bufAllocTry (64 * 512))
kCopyCalls <- 0; kCopyBytes <- 0; providerCalls <- 0
check (desktopInstallBulkRead env shared32k 100L 64 = 0) "install bulk read 64 sectors failed"
check (kCopyCalls = 0 && kCopyBytes = 0) "expected 0 copies on 32 KiB install bulk read"
check (providerCalls = 1) "expected 1 provider IPC for 32 KiB install read"
check (MemoryExtensions.SequenceEqual(ReadOnlySpan<byte>(memory, int (bufAddrK shared32k), 64 * 512), ReadOnlySpan<byte>(media, (512 + 100) * 512, 64 * 512)))
    "32 KiB install bulk read mismatch"

// 4. Batched DesktopDiskPipe (3 bulk ops + flush in 1 drain, 0 kCopy)
let pipe = desktopDiskPipeCreate 8
check (desktopDiskPipeEnqueue pipe desktopPipeOpRead 128L 256 shared128k 1L) "pipe enqueue read"
check (desktopDiskPipeEnqueue pipe desktopPipeOpInstallRead 200L 64 shared32k 2L) "pipe enqueue install"
check (desktopDiskPipeEnqueue pipe desktopPipeOpFlush 0L 0 0<bufh> 3L) "pipe enqueue flush"
kCopyCalls <- 0; kCopyBytes <- 0; providerCalls <- 0
let doneCount = desktopDiskPipeDrain env pipe
check (doneCount = 3 && pipe.BulkOpsCompleted = 3L && pipe.BulkSectorsMoved = 320L && pipe.ZeroCopyTransfers = 2L)
    "DesktopDiskPipe stats mismatch"
check (kCopyCalls = 0 && kCopyBytes = 0) "DesktopDiskPipe did unexpected kCopy"
check (providerCalls = 3) "DesktopDiskPipe expected 3 provider IPCs"

// 5. Direct-mapped shared exchange alias elision (exchange = env.Buffer -> 0 kCopy!)
kCopyCalls <- 0; kCopyBytes <- 0
BitConverter.TryWriteBytes(Span<byte>(memory, int env.Buffer, 4), 10) |> ignore
check (desktopDiskRequest env env.Buffer (0x3d500000 ||| 7) = 0) "direct-aliased install read failed"
check (kCopyCalls = 0 && kCopyBytes = 0) "expected 0 kCopy when exchange aliases env.Buffer"
check (MemoryExtensions.SequenceEqual(ReadOnlySpan<byte>(memory, int env.Buffer, 8 * 512), ReadOnlySpan<byte>(media, (512 + 10) * 512, 8 * 512)))
    "direct-aliased install read data mismatch"

printfn "PASS: NT disk zero-copy bulk (128 KiB bulk read/write, 32 KiB install read, DesktopDiskPipe, exchange alias elision — 0 kCopy)"
FS
} > "$testfile"

dotnet fsi --exec "$testfile"
