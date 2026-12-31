#!/usr/bin/env bash
# The public x64 endpoint wrappers of os/ipc.fs, in FSI: the production OS files over the
# paged memory of vheap_host.fs. Only rt.fs and ipc.fs are host copies, in which the overlay
# generator turned each [<RawOverlay>] record into a class that loads and stores its fields.
#   bash scripts/test_ipc_endpoint.sh
set -euo pipefail
root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$root"
mkdir -p .cache
work=$(mktemp -d "$root/.cache/ipc-endpoint.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT

dotnet build tools/hostbuild/gen/Gen.fsproj -c Release -nodeReuse:false -v:q -nologo \
    --artifacts-path "$work/genart" -o "$work/genbin" -p:NuGetAudit=false
dotnet "$work/genbin/Gen.dll" "$work/generated" os/units.fs os/addr.fs os/rt.fs os/ipc.fs

# Loaded after vheap_host.fs and before raw.fs, so that Raw.structAt builds the generated views.
cat > "$work/host_layer.fs" <<'EOF'
[<AutoOpen>]
module HostLayer

module OverlayAccess =
    let read (address: int64) (offset: int) (width: int) : int64 =
        let at = address + int64 offset
        match width with
        | 4 -> int64 (uint32 (VheapHost.ptrRead32 at))
        | 8 -> VheapHost.ptrRead64 at
        | _ -> failwithf "overlay read of %d bytes at 0x%x" width at
    let write (address: int64) (offset: int) (width: int) (value: int64) : unit =
        let at = address + int64 offset
        match width with
        | 4 -> VheapHost.ptrWrite32 at (int value)
        | 8 -> VheapHost.ptrWrite64 at value
        | _ -> failwithf "overlay write of %d bytes at 0x%x" width at

/// Throws for a type that is not a generated overlay class.
let structAt<'T> (address: int64) : 'T =
    System.Activator.CreateInstance(typeof<'T>, [| box address |]) :?> 'T
EOF

cat > "$work/checks.fsx" <<'EOF'
let mutable checks = 0
let equal name (expected: 'a) (actual: 'a) =
    checks <- checks + 1
    if expected <> actual then failwithf "FAIL: %s: expected %A, got %A" name expected actual
let check name cond = equal name true cond

let asCtl (token: int64) : EndpointCtl = token * 1L<endpointctl>
let asTx (token: int64) : SendEndpoint = token * 1L<sendendpoint>
let asRx (token: int64) : RecvEndpoint = token * 1L<recvendpoint>
/// The ticket of one token on the ring handle of another.
let forge (ticketOf: int64) (ringOf: int64) =
    (ticketOf &&& ~~~0xFFFFFFFFL) ||| (ringOf &&& 0xFFFFFFFFL)

/// No operation accepts any of these tokens.
let denied name ctl tx rx =
    equal (name + ": send") ENDPOINT_CLOSED (endpointTrySend tx 1)
    equal (name + ": send4") ENDPOINT_CLOSED (endpointTrySend4 tx 1 2 3 4)
    equal (name + ": room") ENDPOINT_CLOSED (endpointSendRoom tx)
    equal (name + ": recv") ENDPOINT_CLOSED (endpointTryRecv rx)
    equal (name + ": read3") (struct (ENDPOINT_CLOSED, 0, 0, 0)) (endpointTryRead3 rx)
    check (name + ": close send") (not (endpointCloseSend tx))
    check (name + ": close recv") (not (endpointCloseRecv rx))
    check (name + ": revoke") (not (endpointRevoke ctl))

boot ()
rtMemoryInit (pageInit ())

let none = struct (asCtl 0L, asTx 0L, asRx 0L)
equal "no endpoint before the ring table" none (endpointCreate 4)
let first = ringCreate 4
check "ring table" (first <> 0)
ringFree first
let idle = pageFreeCount ()

let create cap =
    let before = pageFreeCount ()
    let struct (ctl, tx, rx) = endpointCreate cap
    check "created" (ctl <> asCtl 0L && tx <> asTx 0L && rx <> asRx 0L)
    check "storage allocated" (pageFreeCount () < before)
    struct (ctl, tx, rx)
let balanced name = equal (name + ": storage returned once") idle (pageFreeCount ())

let wordsAndBackpressure () =
    let struct (ctl, tx, rx) = create 4
    equal "empty" -1 (endpointTryRecv rx)
    equal "one slot stays empty" 3 (endpointSendRoom tx)
    for i in 0 .. 2 do equal "fill" 1 (endpointTrySend tx i)
    // Every send from here on follows a full ring, and the indices wrap repeatedly.
    for i in 3 .. 12 do
        equal "full" 0 (endpointTrySend tx i)
        equal "oldest" (i - 3) (endpointTryRecv rx)
        equal "room again" 1 (endpointTrySend tx i)
    for i in 10 .. 12 do equal "drain" i (endpointTryRecv rx)
    equal "a negative word is refused" ENDPOINT_CLOSED (endpointTrySend tx -1)
    equal "and not queued" -1 (endpointTryRecv rx)
    check "revoke" (endpointRevoke ctl)
    denied "revoked" ctl tx rx
    balanced "revoke"

let signedRecords () =
    let struct (ctl, tx, rx) = create 8
    // Offset by one word, so that the second record straddles the end of the ring.
    equal "offset" 1 (endpointTrySend tx 5)
    equal "offset read" 5 (endpointTryRecv rx)
    for tag in 0 .. 3 do
        equal "record" 1 (endpointTrySend4 tx tag -1 System.Int32.MinValue -2)
        equal "no room for a second record" 0 (endpointTrySend4 tx 99 1 2 3)
        equal "nothing written in part" 3 (endpointSendRoom tx)
        equal "header" tag (endpointTryRecv rx)
        equal "signed body" (struct (1, -1, System.Int32.MinValue, -2)) (endpointTryRead3 rx)
    equal "no body" (struct (-1, 0, 0, 0)) (endpointTryRead3 rx)
    equal "a negative header is refused" ENDPOINT_CLOSED (endpointTrySend4 tx -1 1 2 3)
    check "revoke" (endpointRevoke ctl)
    balanced "records"

let wrongRightsAndRawHandles () =
    let raw = ringCreate 4
    let struct (ctl, tx, rx) = create 4
    equal "word" 1 (endpointTrySend tx 7)
    let c, s, r = int64 ctl, int64 tx, int64 rx
    denied "null" (asCtl 0L) (asTx 0L) (asRx 0L)
    denied "wrong right" (asCtl s) (asTx r) (asRx c)
    denied "wrong direction" (asCtl r) (asTx c) (asRx s)
    // A raw ring is no endpoint, even with a live ticket.
    let h = int64 raw
    denied "raw handle" (asCtl h) (asTx h) (asRx h)
    denied "raw handle with a ticket" (asCtl (forge c h)) (asTx (forge s h)) (asRx (forge r h))
    // Nor is an endpoint a raw ring.
    let rb = int s
    equal "legacy write" 0 (ringTryWrite4 rb 1 2 3 4)
    equal "legacy count" (0, 0) (ringCapacity rb, ringUsed rb)
    ringFree rb
    equal "raw ring untouched" 0 (ringUsed raw)
    equal "endpoint untouched" 2 (endpointSendRoom tx)
    equal "word still queued" 7 (endpointTryRecv rx)
    ringFree raw
    check "revoke" (endpointRevoke ctl)
    balanced "rights"

let closeDrainRecycle () =
    let struct (ctl, tx, rx) = create 4
    let held = pageFreeCount ()
    equal "word" 1 (endpointTrySend tx 41)
    equal "final word" 1 (endpointTrySend tx 42)
    check "close" (endpointCloseSend tx)
    check "closes once" (not (endpointCloseSend tx))
    equal "stale send" ENDPOINT_CLOSED (endpointTrySend tx 43)
    equal "pending word" 41 (endpointTryRecv rx)
    equal "final word survives" 42 (endpointTryRecv rx)
    equal "drained but not yet retired" held (pageFreeCount ())
    equal "receiver still open" (int64 ctl) (endpointRecvChannel rx)
    // EOF retires the ring. Later reads return the same status, but free nothing.
    equal "EOF" ENDPOINT_CLOSED (endpointTryRecv rx)
    balanced "EOF"
    equal "receiver gone" 0L (endpointRecvChannel rx)
    denied "after EOF" ctl tx rx
    balanced "after EOF"

    let struct (ctl2, tx2, rx2) = create 4
    let slot (tx: SendEndpoint) = ringHIdx (int tx)
    let generation (tx: SendEndpoint) = ringHGen (int tx)
    equal "slot recycled" (slot tx) (slot tx2)
    equal "generation advanced" (generation tx + 1) (generation tx2)
    equal "word" 1 (endpointTrySend tx2 5)
    let c, s, r = int64 ctl, int64 tx, int64 rx
    let c2, s2, r2 = int64 ctl2, int64 tx2, int64 rx2
    denied "stale" ctl tx rx
    denied "old ticket" (asCtl (forge c c2)) (asTx (forge s s2)) (asRx (forge r r2))
    denied "old generation" (asCtl (forge c2 c)) (asTx (forge s2 s)) (asRx (forge r2 r))
    equal "new ring untouched" 2 (endpointSendRoom tx2)
    equal "new word intact" 5 (endpointTryRecv rx2)
    // Revocation, unlike a closing sender, drops what is queued.
    equal "unread word" 1 (endpointTrySend tx2 6)
    check "revoke" (endpointRevoke ctl2)
    denied "revoked with a word queued" ctl2 tx2 rx2
    balanced "recycled"

wordsAndBackpressure ()
signedRecords ()
wrongRightsAndRawHandles ()
closeDrainRecycle ()
equal "a bad capacity" none (endpointCreate 3)
balanced "bad capacity"
equal "no bad raw handle reported" 0 ringBadCount

// The BufHolder overlay writes the records that the shared holder policy reads by offset, and
// the reverse. Last, because the first buffer allocates the permanent tables.
let bufferOwnership () =
    let live = struct (bufLive, bufHLive)
    let h = bufAllocTry 4096
    check "buffer" (h > 0)
    let last = bufAtPtr h 4095 1
    check "writable" (not (kIsNull last))
    kWr8 last 0<bytes> 0xA5
    bufRetain h
    equal "two references" 2 (bufRefs h)
    equal "a shared buffer does not freeze" noFrozenBuf (bufFreeze h)
    bufRelease h
    equal "sole reference" 1 (bufRefs h)
    equal "give" 1 (bufGiveTo h (bufMe ()))
    equal "a pending grant does not freeze" noFrozenBuf (bufFreeze h)
    equal "take" 1 (bufTakeGrant h)
    equal "a grant is taken once" 0 (bufTakeGrant h)
    equal "moved, not copied" 1 (bufRefs h)
    let frozen = bufFreeze h
    check "a sole holder freezes" (frozen <> noFrozenBuf)
    equal "handle no longer mutable" 0 (bufValid h)
    check "no writable address" (kIsNull (bufAtPtr h 4095 1))
    equal "sealed byte" 0xA5 (bufFrozenRd8 frozen 4095<bytes>)
    equal "sealed length" 4096 (bufFrozenLength frozen)
    bufFrozenRelease frozen
    equal "released byte" -1 (bufFrozenRd8 frozen 4095<bytes>)
    equal "released length" -1 (bufFrozenLength frozen)
    // The stale grant has no authority over a later buffer, even one that reuses its slot.
    let h2 = bufAllocTry 64
    check "second buffer" (h2 > 0)
    let fresh = bufFreeze h2
    check "the second buffer freezes" (fresh <> noFrozenBuf)
    equal "stale byte" -1 (bufFrozenRd8 frozen 0<bytes>)
    equal "stale length" -1 (bufFrozenLength frozen)
    bufFrozenRelease frozen
    equal "fresh length after a stale release" 64 (bufFrozenLength fresh)
    bufFrozenRelease fresh
    equal "no buffer or holder leaked" live (struct (bufLive, bufHLive))

bufferOwnership ()
printfn "PASS=%d FAIL=0" checks
EOF

# The order of test_user_supervision_mmu.fsx, up to ipc.fs, as one #load.
sources=("$root/os/rbt_prelude.fs" "$root/scripts/vheap_host.fs" "$work/host_layer.fs")
for name in rc_attrs units raw addr time hw mem stubs rt_str base cpuinfo rt_boot pci ioapic page_scalar page dev; do
    sources+=("$root/os/$name.fs")
done
sources+=("$work/generated/os/rt.fs" "$root/os/ipc_scalar.fs" "$work/generated/os/ipc.fs")
{
    printf '#load'
    printf ' "%s"' "${sources[@]}"
    printf '\nopen Units\nopen Addr\nopen Page\nopen IpcScalar\n'
    cat "$work/checks.fsx"
} > "$work/run.fsx"

if ! dotnet fsi --quiet --nologo --define:ADDR64 --define:RBT "$work/run.fsx" > "$work/fsi.out" 2>&1; then
    cat "$work/fsi.out"
    exit 1
fi
grep -aE '^PASS=[0-9]+ FAIL=0$' "$work/fsi.out" || { cat "$work/fsi.out"; exit 1; }
