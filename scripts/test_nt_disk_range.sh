#!/usr/bin/env bash
# Run the production NT disk requests over the production block client and server,
# first word by word, then from the engine's own disk driver on the same exchange
# page. Only endpoints, buffer grants and the medium are doubles.
set -euo pipefail
cd "$(dirname "$0")/.."
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
driver=harness/nt-host/engine/disk.c
{
cat <<'C'
#include <stdint.h>
#include <string.h>
#define NTAPI
#define FALSE 0
#define TRUE 1
#define min(a, b) ((a) < (b) ? (a) : (b))
#define RTL_NUMBER_OF(a) (sizeof(a) / sizeof(*(a)))
#define RTL_CONSTANT_STRING(s) {0}
#define NT_SUCCESS(status) ((status) >= 0)
#define UNREFERENCED_PARAMETER(p) ((void)(p))
#define DbgPrint(...) ((void)0)
#define RtlCopyMemory memcpy
typedef void VOID, *PVOID;
typedef uint8_t UCHAR, BOOLEAN, *PUCHAR;
typedef uint32_t ULONG, *PULONG;
typedef int32_t NTSTATUS;
typedef int64_t LONG64, LONGLONG;
typedef uintptr_t ULONG_PTR;
typedef int KMUTEX, KGUARDED_MUTEX;
enum { STATUS_SUCCESS = 0, STATUS_NOT_SUPPORTED = -9, STATUS_INVALID_PARAMETER, STATUS_IO_DEVICE_ERROR,
       STATUS_NO_MEDIA_IN_DEVICE, STATUS_MEDIA_WRITE_PROTECTED, STATUS_INSUFFICIENT_RESOURCES };
enum { IRP_MJ_CREATE, IRP_MJ_CLEANUP, IRP_MJ_CLOSE, IRP_MJ_READ, IRP_MJ_WRITE, IRP_MJ_FLUSH_BUFFERS,
       IRP_MJ_SHUTDOWN, IRP_MJ_DEVICE_CONTROL, IRP_MJ_COUNT };
enum { DRVO_LEGACY_DRIVER = 1, DO_BUFFERED_IO = 4, FILE_DEVICE_DISK = 7, FILE_DEVICE_SECURE_OPEN = 256 };
typedef struct { int Unused; } UNICODE_STRING, *PUNICODE_STRING;
typedef struct { PVOID DeviceExtension; ULONG SectorSize, Flags; } DEVICE_OBJECT, *PDEVICE_OBJECT;
typedef NTSTATUS (*PDRIVER_DISPATCH)(PDEVICE_OBJECT, PVOID);
typedef struct { ULONG Flags; PDRIVER_DISPATCH MajorFunction[IRP_MJ_COUNT]; } DRIVER_OBJECT, *PDRIVER_OBJECT;

static PUCHAR grant;
static LONG64 (*pager)(ULONG);
static int held, transferring, faults;
LONG64 RbtCall(ULONG word)
{
    if (transferring && held != 1) ++faults; /* The page is only stable under IoLock. */
    return pager(word);
}
static void KeInitializeGuardedMutex(KGUARDED_MUTEX *lock) { *lock = 0; }
static void KeInitializeMutex(KMUTEX *lock, ULONG level) { *lock = (int)level; }
static void KeAcquireGuardedMutex(KGUARDED_MUTEX *lock) { faults += (*lock)++ != 0; ++held; }
static void KeReleaseGuardedMutex(KGUARDED_MUTEX *lock) { faults += --*lock != 0; --held; }
static void IopReadyDeviceObjects(PDRIVER_OBJECT object) { (void)object; }
static NTSTATUS disk_dispatch(PDEVICE_OBJECT object, PVOID irp) { (void)object; (void)irp; return -1; }
static NTSTATUS IoCreateDevice(PDRIVER_OBJECT object, size_t size, PUNICODE_STRING name, ULONG type,
                               ULONG flags, BOOLEAN exclusive, PDEVICE_OBJECT *device)
{
    static _Alignas(16) UCHAR extension[1024];
    static DEVICE_OBJECT created;
    (void)object; (void)name; (void)type; (void)flags; (void)exclusive;
    if (size > sizeof(extension)) return STATUS_INSUFFICIENT_RESOURCES;
    memset(extension, 0, sizeof(extension));
    created = (DEVICE_OBJECT){.DeviceExtension = extension};
    *device = &created;
    return STATUS_SUCCESS;
}
C
# Commands, state and game transfers, without the IRP paths; then the negotiation.
sed -n '/^#define RBT_DISK_DESCRIBE /,/^static NTSTATUS disk_control(/p' "$driver" |
    sed -e '/^static NTSTATUS disk_transfer(/,/^}/d' -e '/^static NTSTATUS disk_control(/d' \
        -e 's/^#define RBT_DISK_GRANT .*/#define RBT_DISK_GRANT grant/'
sed -n '/^static NTSTATUS NTAPI disk_driver_init(/,/^}/p' "$driver"
cat <<'C'
NTSTATUS host_open(PUCHAR page, LONG64 (*call)(ULONG))
{
    DRIVER_OBJECT object = {0};
    grant = page;
    pager = call;
    game_disk = NULL;
    return disk_driver_init(&object, NULL);
}
NTSTATUS host_read(BOOLEAN profile, ULONG lba, ULONG count, PVOID bytes)
{
    transferring = 1;
    NTSTATUS status = RbtGameTransfer(profile, FALSE, lba, count, bytes);
    transferring = 0;
    return status;
}
int host_faults(void) { return faults + held; }
C
} > "$work/disk_host.c"
"${CC:-cc}" -std=gnu11 -O1 -Wall -Wno-unused-function -shared -fPIC -o "$work/disk_host.so" "$work/disk_host.c"

testfile=$work/test_nt_disk_range.fsx
{
printf '#load "%s"\n' "$PWD/lib/storage/VfsScope.fs" "$PWD/user/nt/nt_vfs_bridge.fs"
printf 'let nativePath = "%s"\n' "$work/disk_host.so"
cat <<'FS'
open System
open System.Diagnostics
open System.Runtime.InteropServices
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

// One pinned arena: the exchange page between two guard pages, then a 64 KiB slot
// for each buffer. The driver uses the same exchange page through its address.
let memory = GC.AllocateArray<byte>(33 * 0x10000, true)
let exchange : KPtr = 0x2000L<kva>
let kptrNull : KPtr = 0L<kva>
let kIsNull (p: KPtr) = p = kptrNull
let kAdd (p: KPtr) (off: int<bytes>) : KPtr = p + int64 (int off) * 1L<kva>
let kRd8 (p: KPtr) (off: int<bytes>) : int = int memory.[int p + int off]
let kWr8 (p: KPtr) (off: int<bytes>) (value: int) : unit = memory.[int p + int off] <- byte value
let kRd32 (p: KPtr) (off: int<bytes>) : int = BitConverter.ToInt32(memory, int p + int off)
let deadlineNever = Int64.MaxValue
let ENDPOINT_CLOSED = -2

// Two processes, and the references each has to a buffer: held by the client,
// granted to the provider but not taken, and taken by the provider.
let client = 11
let provider = 22
let stranger = 33
let successor = 44 // a later process in the provider's slot
let mutable running = client
// Live serials by pid, zero for a free slot. No pid equals a serial.
let clientPid = 2
let providerPid = 5
let processes = [| 0; 0; client; stranger; 0; provider; 0; 0 |]
let ipcSerialOfPid (pid: int) : int = if pid > 0 && pid < processes.Length then processes.[pid] else 0
let procSerialAlive (serial: int) : int = if serial > 0 && Array.contains serial processes then 1 else 0
let procIdentityOf (pid: Pid) (serial: int) : ProcIdentity =
    ((int64 serial <<< 32) ||| int64 pid) * 1L<procidentity>
let procIdentityPid (identity: ProcIdentity) : Pid =
    int (int64 identity &&& 0xFFFFFFFFL) * 1<pid>
let providerIdentity = procIdentityOf (providerPid * 1<pid>) provider
type Block =
    { Address: int64; Length: int; Contiguous: bool
      mutable Held: int; mutable Pending: int; mutable Taken: int }
let blocks = ResizeArray<Block>()
let mutable largest = Int32.MaxValue           // larger allocations fail
let mutable largestContiguous = Int32.MaxValue // larger allocations are scattered
let block (handle: int) =
    check (handle > 0 && handle <= blocks.Count) "unknown buffer"
    let b = blocks.[handle - 1]
    check (b.Held + b.Pending + b.Taken > 0) "buffer used after its release"
    b
let bufH (raw: int) : BufH = raw * 1<bufh>
let bufRaw (handle: BufH) : int = int handle
let bufAllocTry (size: int) : int =
    if size > largest then 0
    else
        blocks.Add { Address = int64 (blocks.Count + 1) * 0x10000L; Length = size
                     Contiguous = size <= largestContiguous; Held = 1; Pending = 0; Taken = 0 }
        blocks.Count
let bufLen (handle: int) : int = (block handle).Length
let bufIsContig (handle: int) : int = if (block handle).Contiguous then 1 else 0
let bufAddrPtr (handle: int) : KPtr = (block handle).Address * 1L<kva>
let bufAddrK (handle: BufH) : KPtr = bufAddrPtr (bufRaw handle)
let bufRelease (handle: int) : unit =
    let b = block handle
    if running = client then b.Held <- b.Held - 1 else b.Taken <- b.Taken - 1
    check (b.Held >= 0 && b.Taken >= 0) "released a reference of another process"
let bufShareTo (handle: int) (receiver: int) : int =
    let b = block handle
    check (running = client && b.Held > 0) "shared without holding"
    if procSerialAlive receiver <> 1 then 0
    else
        b.Pending <- b.Pending + 1
        1
let bufCancelGrant (handle: int) (_: int) : unit =
    let b = block handle
    if b.Pending > 0 then b.Pending <- b.Pending - 1
let bufTakeFrom (handle: int) (sender: int) : int =
    let b = block handle
    if running <> provider || sender <> client || b.Pending = 0 then 0
    else
        b.Pending <- b.Pending - 1
        b.Taken <- b.Taken + 1
        1

let mutable copies = 0
let mutable copied = 0
let kCopy (dst: KPtr) (src: KPtr) (size: int<bytes>) : unit =
    let n = int size
    let mapped (p: KPtr) =
        let at = int64 p
        (at >= int64 exchange && at + int64 n <= int64 exchange + 4096L) ||
        blocks.Exists(fun b -> b.Held > 0 && at >= b.Address && at + int64 n <= b.Address + int64 b.Length)
    check (running = client && n > 0 && mapped dst && mapped src) "copy touched unavailable memory"
    Array.Copy(memory, int src, memory, int dst, n)
    copies <- copies + 1
    copied <- copied + n

// The endpoint pair holds one frame. A peer of zero is a revoked endpoint.
let requestTx = 101L<sendendpoint>
let replyRx = 102L<recvendpoint>
let mutable requestPeer = provider
let mutable replyPeer = provider
let mutable refuseSend = false
let mutable dropQueued = false // revoked before the provider reads the frame
let mutable queued : struct (int * int * int * int) option = None
let mutable sends = 0
let mutable waits = 0
let mutable serve : int -> int -> int -> int -> int = fun _ _ _ _ -> failwith "no server"
let revoke () =
    requestPeer <- 0
    replyPeer <- 0
let restore () =
    requestPeer <- provider
    replyPeer <- provider
    processes.[providerPid] <- provider
let endpointReceiverForSend (tx: SendEndpoint) : int = if tx = requestTx then requestPeer else 0
let endpointSenderForRecv (rx: RecvEndpoint) : int = if rx = replyRx then replyPeer else 0
let endpointMoveSend (_: SendEndpoint) (_: ProcIdentity) (_: bool) : SendEndpoint = 0L<sendendpoint>
let endpointMoveRecv (_: RecvEndpoint) (_: ProcIdentity) (_: bool) : RecvEndpoint = 0L<recvendpoint>
let endpointRecvEvent (rx: RecvEndpoint) = rx
let endpointTrySend4To (tx: SendEndpoint) (receiver: int) (a: int) (b: int) (c: int) (d: int) : int =
    check (tx = requestTx && queued.IsNone) "a second request is outstanding"
    if refuseSend || receiver <> requestPeer then 0
    else
        queued <- Some (struct (a, b, c, d))
        sends <- sends + 1
        1
let syncUntil (rx: RecvEndpoint) (_: int64) : int =
    waits <- waits + 1
    check (rx = replyRx && queued.IsSome) "waited without a request"
    let struct (header, low, high, buf) = queued.Value
    queued <- None
    if dropQueued then
        revoke ()
        ENDPOINT_CLOSED
    else
        running <- provider
        let result =
            try serve header low high buf
            finally running <- client
        if replyPeer = 0 then ENDPOINT_CLOSED else result
FS
# The port, its liveness check, and both ends of one request; not the server loop.
sed -n '/^type HvDiskPort = /,/^let private hvDiskServe /{ /^let private hvDiskServe /!p; }' \
    services/virtualization/hv_block.fs
# Everything after the display, except the adapter for block leases.
sed -n '/^type DesktopDisk = {/,$p' user/nt/nt_services.fs |
    sed '/^let desktopDiskFromBlockGrant /,/^    desktopDiskFromBlocks /d'
cat <<'FS'

// The medium: primary disk, hive, profile, installation, then foreign sectors that
// the port can reach but no slice may.
let hive, profile, install = 64, 80, 112
let installed = 1000
let capacity = install + installed + 64
let rng = Random 1
let media = Array.zeroCreate<byte> (capacity * 512)
rng.NextBytes media

let requests = ResizeArray<int * int * int>() // operation, sector, count
let mutable requested = 0
let mutable shortfall = Int32.MaxValue        // sectors moved before the device fails
let mutable afterTransfer : unit -> unit = ignore
let transfer op (sector: int64) count buf =
    requests.Add((op, int sector, count))
    if op <> HV_DISK_FLUSH then
        requested <- requested + count * 512
        let address, at, size = int (bufAddrPtr buf), int sector * 512, min count shortfall * 512
        if op = HV_DISK_READ then Array.Copy(media, at, memory, address, size)
        else Array.Copy(memory, address, media, at, size)
    afterTransfer ()
    count <= shortfall
serve <- hvDiskServeIo transfer (int64 capacity) client

let clear () =
    requests.Clear()
    requested <- 0
    sends <- 0
    waits <- 0
    copies <- 0
    copied <- 0
let settled what =
    check (queued.IsNone && running = client) (what + ": request left behind")
    for b in blocks do check (b.Pending = 0 && b.Taken = 0) (what + ": grant leaked")

// The exchange and its guards as they must be. All of it is random before each
// request, apart from the LBA at offset zero.
let expected = Array.zeroCreate<byte> 0x3000
let call env word (lba: int) =
    rng.NextBytes expected
    BitConverter.TryWriteBytes(Span<byte>(expected, 0x1000, 4), lba) |> ignore
    Array.Copy(expected, 0, memory, 0x1000, expected.Length)
    clear ()
    desktopDiskRequest env exchange word
let verify what =
    check (MemoryExtensions.SequenceEqual(ReadOnlySpan<byte>(memory, 0x1000, 0x3000), ReadOnlySpan<byte>(expected)))
        (what + ": wrong exchange bytes")
    settled what
let mutable checkedRequests = 0
/// One request which yields count sectors from source in one copy or, with a count
/// of zero, fails and changes nothing. The provider sees exactly the reads in io.
let expectSent sent env word lba source count io what =
    let what = sprintf "%s, 0x%08x at %d" what word lba
    let result = call env word lba
    check (result = (if count > 0 then 0 else 1)) (sprintf "%s: returned %d" what result)
    Array.Copy(media, source * 512, expected, 0x1000, count * 512)
    verify what
    check (List.ofSeq requests = [ for first, n in io -> (HV_DISK_READ, first, n) ])
        (sprintf "%s: provider saw %A" what (List.ofSeq requests))
    check (sends = sent && waits = sent) (sprintf "%s: %d sends, %d waits" what sends waits)
    check (copies = min count 1 && copied = count * 512) (sprintf "%s: %d copies of %d bytes" what copies copied)
    checkedRequests <- checkedRequests + 1
let expect env word lba source count (io: (int * int) list) what =
    expectSent io.Length env word lba source count io what
/// A request that is answered or refused without any I/O.
let answers env word value what =
    let result = call env word 0
    check (result = value && requests.Count = 0 && sends = 0 && copies = 0) (sprintf "%s: 0x%08x returned %d" what word result)
    verify what
let refuse env word lba what = expect env word lba 0 0 [] what

let shortWord count = 0x3d500000 ||| (count - 1)
let startWord total = 0x3d580000 ||| total
let nextWord left = 0x3d540000 ||| left
let query = 0x3d900040
let short env lba count what = expect env (shortWord count) lba (install + lba) count [ (install + lba, count) ] what
let start env lba total what = expect env (startWord total) lba (install + lba) 8 [ (install + lba, total) ] what
let next env lba left what = expect env (nextWord left) lba (install + lba) (min 8 left) [] what
let whole env lba total what =
    start env lba total what
    for left in total - 8 .. -8 .. 1 do next env (lba + total - left) left what
    refuse env (nextWord 1) (lba + total) (what + ", nothing left")

// ---- stages and slices
let port (windowProvider: ProcIdentity) : HvDiskPort =
    { Request = requestTx; Reply = replyRx; Capacity = int64 capacity; WindowProvider = windowProvider }
let desktop (port: HvDiskPort) stage =
    let disk = desktopBlockSlice port 0L (int64 hive)
    let legacy = desktopBlockSlice port (int64 hive) (int64 (profile - hive))
    let env = desktopDiskBind (desktopEnvironment disk legacy) stage
    desktopAttachMedia env (desktopBlockSlice port (int64 profile) (int64 (install - profile)))
        (desktopInstallSlice port (int64 install) (int64 installed))
let stageOf bytes what =
    let stage = desktopMediaStage ()
    check (stage <> 0 && bufLen stage = bytes && bufIsContig stage = 1) (what + ": wrong stage")
    stage
let liveBlocks () = blocks |> Seq.filter (fun b -> b.Held > 0) |> Seq.length
let large = stageOf 32768 "enough memory"
largest <- 4096
let small = stageOf 4096 "pressure"
largest <- Int32.MaxValue
largestContiguous <- 4096
bufRelease (stageOf 4096 "fragmentation")
largestContiguous <- 0
check (desktopMediaStage () = 0) "scattered stage accepted"
largest <- 0
check (desktopMediaStage () = 0) "stage without memory"
largest <- Int32.MaxValue
largestContiguous <- Int32.MaxValue
check (liveBlocks () = 2) "rejected stage leaked"
let sectorStage = bufAllocTry 512

for first, count in [ -1L, 8L; 0L, 0L; 0L, -1L; 0L, int64 capacity + 1L; 1L, int64 capacity
                      1L, Int64.MaxValue; Int64.MaxValue, 1L ] do
    check ((desktopInstallSlice (port providerIdentity) first count).IsNone) "installation slice outside the port"
    check ((desktopBlockSlice (port providerIdentity) first count).IsNone) "block slice outside the port"

// ---- reads
let direct = desktop (port providerIdentity) large
answers direct query 64 "window query"
answers direct 0x3d900000 installed "installation capacity"
for count in 1 .. 8 do short direct (rng.Next(installed - count + 1)) count "short read"
for total in 9 .. 64 do whole direct (rng.Next(installed - total + 1)) total "window"
for count in [ 1; 7; 8 ] do short direct (installed - count) count "last sectors"
for total in [ 9; 63; 64 ] do whole direct (installed - total) total "last window"

// Foreign sectors follow the slice, so only its own bounds refuse these.
for word, lba in [ shortWord 1, installed; shortWord 8, installed - 7; startWord 9, installed - 8; startWord 64, installed - 63 ] do
    refuse direct word lba "beyond the slice"
for lba in [ -1; -8; Int32.MinValue; Int32.MaxValue ] do
    for word in [ shortWord 1; shortWord 8; startWord 9; startWord 64; nextWord 8 ] do refuse direct word lba "signed LBA"
for word in [ 0x3d500008; 0x3d53ffff; 0x3d540000; 0x3d540039; 0x3d57ffff; 0x3d580000; 0x3d580001; 0x3d580008
              0x3d580041; 0x3d5bffff; 0x3d5c0000; 0x3d5c0040; 0x3d5fffff ] do
    refuse direct word 0 "invalid count"
printfn "PASS: stages, slices, 1..8 and 9..64 sector reads, bounds, signed LBAs and invalid counts"

// ---- what ends a window
let primary env = expect env 0x3d100005 0 5 1 [ (5, 1) ] "primary read"
let legacyHive env = expect env 0x37100003 0 (hive + 3) 1 [ (hive + 3, 1) ] "hive read"
let legacyProfile env = expect env 0x3d600004 0 (profile + 4) 1 [ (profile + 4, 1) ] "profile read"
let write env =
    let after = Array.copy media
    check (call env 0x3d200006 (-1) = 0) "primary write failed"
    Array.Copy(expected, 0x1000, after, 6 * 512, 512)
    check (media = after && List.ofSeq requests = [ (HV_DISK_WRITE, 6, 1) ]) "wrong primary write"
    verify "primary write"
let flush env =
    check (call env 0x3d300000 0 = 0 && List.ofSeq requests = [ (HV_DISK_FLUSH, 0, 0) ]) "wrong flush"
    verify "flush"
let failing sectors action =
    shortfall <- sectors
    action ()
    shortfall <- Int32.MaxValue
let failedWindow env =
    failing 20 (fun () -> expect env (startWord 64) 116 0 0 [ (install + 116, 64) ] "failed window")
// Each runs with 48 sectors left, the next at LBA 116.
let interruptions : (string * (DesktopEnvironment -> unit)) list =
    [ "primary read", primary
      "primary write", write
      "primary flush", flush
      "primary capacity", (fun env -> answers env 0x3d000000 hive "capacity")
      "disk descriptor", (fun env -> answers env 0x3d400001 512 "descriptor")
      "hive read", legacyHive
      "hive capacity", (fun env -> answers env 0x37000000 (profile - hive) "hive capacity")
      "profile read", legacyProfile
      "refused profile read", (fun env -> refuse env 0x3d600020 0 "profile bound")
      "obsolete profile write", (fun env -> refuse env 0x3d700000 0 "profile write")
      "media capacity", (fun env -> answers env 0x3d900000 installed "capacity")
      "window query", (fun env -> answers env query 64 "query")
      "short read", (fun env -> short env 116 8 "short read")
      "short read out of bounds", (fun env -> refuse env (shortWord 1) installed "bound")
      "invalid count", (fun env -> refuse env 0x3d500008 116 "count")
      "invalid start", (fun env -> refuse env (startWord 8) 116 "start")
      "other window", (fun env -> start env 300 64 "other window")
      "failed window", failedWindow
      "repeated continuation", (fun env -> refuse env (nextWord 56) 108 "repeated")
      "skipped continuation", (fun env -> refuse env (nextWord 40) 124 "skipped")
      "wrong LBA", (fun env -> refuse env (nextWord 48) 117 "LBA")
      "too few left", (fun env -> refuse env (nextWord 47) 116 "remaining")
      "too many left", (fun env -> refuse env (nextWord 49) 116 "remaining")
      "nothing left", (fun env -> refuse env (nextWord 0) 116 "remaining")
      "engine restart", desktopDiskReset ]
let partway env what =
    start env 100 64 what
    next env 108 56 what
for what, interrupt in interruptions do
    partway direct what
    interrupt direct
    refuse direct (nextWord 48) 116 ("after " + what)
    whole direct 100 64 ("again after " + what)
printfn "PASS: %d interruptions end a window, and none of its data is handed out later" interruptions.Length

// ---- failures
for sectors in [ 0; 1; 7; 8; 20; 63 ] do
    failing sectors (fun () -> expect direct (startWord 64) 40 0 0 [ (install + 40, 64) ] "partial window")
    refuse direct (nextWord 56) 48 "after a partial window"
for sectors in [ 0; 1; 7 ] do
    failing sectors (fun () -> expect direct (shortWord 8) 40 0 0 [ (install + 40, 8) ] "partial short read")
for word, sector in [ 0x3d100005, 5; 0x37100003, hive + 3; 0x3d600004, profile + 4 ] do
    failing 0 (fun () -> expect direct word 0 0 0 [ (sector, 1) ] "failed sector")

let changes : (string * (unit -> unit)) list =
    [ "revoked", revoke
      "request endpoint revoked", (fun () -> requestPeer <- 0)
      "reply endpoint revoked", (fun () -> replyPeer <- 0)
      "provider replaced", (fun () ->
        requestPeer <- stranger
        replyPeer <- stranger)
      "provider dead", (fun () -> processes.[providerPid] <- 0)
      // Both endpoints still name the old serial.
      "provider pid reused", (fun () -> processes.[providerPid] <- successor) ]
// The serial must be live in the provider's own slot, not just in any slot.
check (hvDiskWindowLive (port providerIdentity)) "live provider rejected"
for pid, serial in [ clientPid, provider; 0, provider; providerPid, 0; providerPid, successor ] do
    check (not (hvDiskWindowLive (port (procIdentityOf (pid * 1<pid>) serial))))
        (sprintf "window for pid %d, serial %d" pid serial)
for what, change in changes do
    // While pages are left. They stay lost, even if the provider seems to return.
    partway direct what
    change ()
    refuse direct (nextWord 48) 116 what
    answers direct query 0 what
    refuse direct (startWord 64) 100 what
    restore ()
    refuse direct (nextWord 48) 116 (what + ", then restored")
    // During the read, after its data has arrived.
    afterTransfer <- change
    expect direct (startWord 64) 100 0 0 [ (install + 100, 64) ] (what + " during the read")
    afterTransfer <- ignore
    restore ()
    refuse direct (nextWord 56) 108 (what + " during the read, then restored")
    answers direct query 64 "restored"
revoke ()
refuse direct (shortWord 8) 0 "revoked short read"
restore ()
for word in [ shortWord 8; startWord 64; 0x3d100005 ] do
    refuseSend <- true
    refuse direct word 0 "refused send"
    refuseSend <- false
    dropQueued <- true
    expectSent 1 direct word 0 0 0 [] "revoked while queued"
    dropQueued <- false
    restore ()
whole direct 0 64 "after every failure"
printfn "PASS: partial reads, revocation and lost providers leave the exchange unchanged and no grant behind"

// ---- without windows
let indirect = desktop (port 0L<procidentity>) large
let narrow = desktop (port providerIdentity) small
let single = desktop (port providerIdentity) sectorStage
let unbound = desktop (port providerIdentity) 0
for what, env, most in [ "indirect provider", indirect, 8; "page stage", narrow, 8; "sector stage", single, 1 ] do
    answers env query 0 what
    refuse env (startWord 9) 0 what
    refuse env (startWord 64) 0 what
    refuse env (nextWord 56) 8 what
    short env 0 1 what
    short env (installed - most) most what
    if most < 8 then refuse env (shortWord 8) 0 what
    primary env
    write env
    flush env
    legacyHive env
    legacyProfile env
answers unbound query 0 "no stage"
for word in [ shortWord 1; startWord 64; 0x3d100005; 0x3d200006; 0x37100003; 0x3d600004 ] do
    refuse unbound word 0 "no stage"
printfn "PASS: indirect providers and smaller stages offer no window and keep the old requests (%d checked)" checkedRequests

// ---- the engine's driver
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type PagerCall = delegate of uint32 -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type HostOpen = delegate of nativeint * PagerCall -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type HostRead = delegate of byte * uint32 * uint32 * nativeint -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type HostFaults = delegate of unit -> int
let library = NativeLibrary.Load nativePath
let hostOpen = Marshal.GetDelegateForFunctionPointer<HostOpen>(NativeLibrary.GetExport(library, "host_open"))
let hostRead = Marshal.GetDelegateForFunctionPointer<HostRead>(NativeLibrary.GetExport(library, "host_read"))
let hostFaults = Marshal.GetDelegateForFunctionPointer<HostFaults>(NativeLibrary.GetExport(library, "host_faults"))

let words = ResizeArray<int>()
let mutable current = direct
let mutable beforeWord : int -> unit = ignore // given the number of words so far
let mutable escaped : exn option = None       // must not unwind through the driver
let pagerCall =
    PagerCall(fun word ->
        try
            words.Add(int word)
            beforeWord words.Count
            int64 (desktopDiskRequest current exchange (int word))
        with e ->
            escaped <- Some e
            1L)
let native what action =
    clear ()
    words.Clear()
    let status : int = action ()
    match escaped with
    | Some e -> failwith (what + ": " + e.Message)
    | None -> check (hostFaults.Invoke() = 0) (what + ": pager called without IoLock, or lock not released")
    settled what
    status
let connect env =
    current <- env
    let page = Marshal.UnsafeAddrOfPinnedArrayElement(memory, int exchange)
    check (native "driver start" (fun () -> hostOpen.Invoke(page, pagerCall)) = 0) "driver did not start"

let target = GC.AllocateArray<byte>(302 * 512, true) // a guard sector at both ends
let targetAt = Marshal.UnsafeAddrOfPinnedArrayElement(target, 512)
let driverRead isProfile lba count what =
    Array.Fill(target, 0xa5uy)
    native what (fun () -> hostRead.Invoke(isProfile, uint32 lba, uint32 count, targetAt))
let arrived source count what =
    let wanted = Array.create target.Length 0xa5uy
    Array.Copy(media, source * 512, wanted, 512, count * 512)
    check (MemoryExtensions.SequenceEqual(ReadOnlySpan<byte>(target), ReadOnlySpan<byte>(wanted))) (what + ": wrong bytes")
// The words and provider reads the wire contract asks for.
let rec plan windows lba count =
    if count = 0 then [], []
    else
        let total = min count (if windows then 64 else 8)
        let restWords, restReads = plan windows (lba + total) (count - total)
        let own =
            if total <= 8 then [ shortWord total ]
            else startWord total :: [ for left in total - 8 .. -8 .. 1 -> nextWord left ]
        own @ restWords, (HV_DISK_READ, install + lba, total) :: restReads
let driverReads windows lba count what =
    let what = sprintf "%s, %d sectors at %d, windows %b" what count lba windows
    check (driverRead 0uy lba count what = 0) (what + ": failed")
    let wantedWords, wantedReads = plan windows lba count
    check (List.ofSeq words = wantedWords) (sprintf "%s: words %A" what (List.ofSeq words))
    check (List.ofSeq requests = wantedReads) (sprintf "%s: provider saw %A" what (List.ofSeq requests))
    check (sends = wantedReads.Length && waits = sends) (what + ": wrong sends or waits")
    check (copies = words.Count && copied = count * 512 && requested = copied) (what + ": extra bytes or copies")
    arrived (install + lba) count what

for what, env, windows in [ "direct", direct, true; "indirect", indirect, false; "page stage", narrow, false; "direct again", direct, true ] do
    connect env
    for lba, count in [ 0, 64; 64, 64; 0, 128; installed - 1, 1; installed - 9, 9; installed - 64, 64
                        installed - 73, 73; 5, 72; 5, 73; 7, 300 ] do
        driverReads windows lba count what
    for _ in 1 .. 200 do
        let count = 1 + rng.Next 200
        driverReads windows (rng.Next(installed - count + 1)) count what
    for lba, count in [ installed - 7, 8; installed, 1; installed + 1, 0; -1, 1; 0, -1 ] do
        check (driverRead 0uy lba count what < 0 && words.Count = 0) (what + ": read outside the installation")
        arrived 0 0 what
    check (driverRead 1uy 3 5 what = 0 && List.ofSeq words = [ for lba in 3 .. 7 -> 0x3d600000 ||| lba ]) (what + ": profile words")
    arrived (profile + 3) 5 (what + ", profile")

// Only complete pages before the failure arrive, and the next read starts afresh.
let interrupted at action sectors what =
    beforeWord <- fun n -> if n = at then action ()
    check (driverRead 0uy 0 128 what < 0) (what + ": succeeded")
    beforeWord <- ignore
    shortfall <- Int32.MaxValue
    restore ()
    arrived install sectors what
    driverReads true 0 128 ("after " + what)
interrupted 1 (fun () -> shortfall <- 5) 0 "first window fails"
interrupted 9 (fun () -> shortfall <- 5) 64 "second window fails"
interrupted 4 revoke 24 "revoked between pages"
interrupted 4 (fun () -> desktopDiskReset direct) 24 "reset between pages"
printfn "PASS: driver negotiation, split reads, exact tails, locking and failures on the shared page"

// ---- cost of 64 KiB, which the game reads through a 32 KiB bounce buffer
// Reading one sector per request, as before ranges, takes 65536 / 512 = 128
// requests and waits. That is arithmetic: this test does not run the old code.
let measure name env perRead =
    connect env
    let read () =
        for lba in [ 0; 64 ] do
            check (hostRead.Invoke(0uy, uint32 lba, 64u, targetAt) = 0) (name + ": failed")
    let repeat rounds () =
        for _ in 1 .. rounds do read ()
        0
    let run rounds = native name (repeat rounds)
    run 500 |> ignore
    let rounds = 2000
    let watch = Stopwatch.StartNew()
    run rounds |> ignore
    watch.Stop()
    check (sends = perRead * rounds && waits = sends && requests.Count = sends) (name + ": wrong number of requests")
    check (requested = 65536 * rounds && copied = requested && words.Count = 16 * rounds) (name + ": wrong number of bytes")
    printfn "%s: %d x 64 KiB in %.1f ms warm; each %d requests, %d waits, %d words, %d bytes"
        name rounds watch.Elapsed.TotalMilliseconds (sends / rounds) (waits / rounds) (words.Count / rounds) (requested / rounds)
measure "8-sector requests" indirect 16
measure "64-sector windows" direct 2
printfn "(In-memory host timing. It says nothing about hardware.)"

for stage in [ large; small; sectorStage ] do bufRelease stage
check (liveBlocks () = 0) "stage leaked"
printfn "PASS: 64 KiB takes 2 provider requests and waits instead of 16, and no extra bytes"
FS
} > "$testfile"
dotnet fsi --exec "$testfile"
