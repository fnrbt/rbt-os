#!/usr/bin/env bash
# Msg handles (track M, M6a). Boot the OS on q35 -smp 4 with a test
# injected after bootAPs: (1) a msg handle round-trips data, a released
# handle goes stale (msgValid 0, msgAtK null, [MSGCAP] logged), a reused slot
# gets a new handle; out-of-range msgAtK is refused; (2) 500 msgs cross a
# ring from proc A to proc B (B checks the payload and releases); (3) no
# handle leaks: the live count returns to its starting value.
# PASS: "[MSGCAP-T] rt=1 stale=1 reuse=1 range=1 ringh=1 xproc=500 bad=0 leak=0".
# Env: MCC_ROOT, MCC_OS (os/ source dir), MCC_DIR, SMP (4), TMO (300), FSC, QEMU,
# MCC_KVM=1 (run under local KVM: b vm --kvm).
set -uo pipefail
R=${MCC_ROOT:-$(cd "$(dirname "$0")/.." && pwd)}
source "$R/scripts/hostfiles.sh"   # pinned OVMF / host files (b run)
N=${SMP:-4}; TMO=${TMO:-300}
W=${MCC_DIR:-$R/.cache/msgcap_check/$$}
rm -rf "$W"; mkdir -p "$W/os" "$W/tmp" "$W/esp/EFI/BOOT"
trap 'rm -rf "$W/os" "$W/tmp" "$W/esp"' EXIT
export TMPDIR=$W/tmp
cp "${MCC_OS:-$R/os}"/*.fs "$W/os/"
cp "${MCC_OS:-$R/os}"/files.txt "$W/os/" 2>/dev/null
python3 -I - "$W/os/kernel.fs" <<'PY'
import sys; p=sys.argv[1]; s=open(p).read()
k='bootAPs ()\n'
assert k in s, "anchor bootAPs () missing"
add = '''let mutable mcRing = 0
let mutable mcGot = 0
let mutable mcBadData = 0
let mutable mcDone = 0
let mcLocal () =
    let live0 = msgTabLive
    let h = msgAlloc 16
    msgWriteI32 h 0 0x1234
    msgWriteI32 h 12 0x5678
    let rt = if msgReadI32 h 0 = 0x1234 && msgReadI32 h 12 = 0x5678 && msgSize h = 16 then 1 else 0
    let range = if not (kIsNull (msgAtK h 0 16)) && kIsNull (msgAtK h 12 8) && kIsNull (msgAtK h (-1) 1) then 1 else 0
    let bad0 = msgBadCount
    msgRelease h
    let stale = if msgValid h = 0 && kIsNull (msgAtK h 0 4) && msgBadCount > bad0 then 1 else 0
    let h2 = msgAlloc 16
    let reuse = if h2 > 0x10000 && h2 <> h && msgValid h2 = 1 && msgValid h = 0 then 1 else 0
    msgRelease h2
    msgBadCount <- 0
    putS "[MSGCAP-T] rt="
    putd rt
    putS " stale="
    putd stale
    putS " reuse="
    putd reuse
    putS " range="
    putd (range * (if msgTabLive = live0 then 1 else 0))
let mcRingH () =
    let r = ringCreate 8
    let b0 = ringBadCount
    let ok1 = if r >= 0x10000 && ringCapacity r = 8 && ringUsed r = 0 then 1 else 0
    let ok2 = if ringTryWrite r 7 = 1 && ringUsed r = 1 && ringTryRead r = 7 && ringTryRead r = -1 then 1 else 0
    let forged = r + 1
    let ok3 = if ringTryRead forged = -1 && ringTryWrite forged 1 = 0 && ringBadCount = b0 + 2 then 1 else 0
    let ok4 = if ringTryRead 0x1234 = -1 && ringCapacity 0 = 0 then 1 else 0
    ringBadCount <- b0
    putS " ringh="
    putd (ok1 * ok2 * ok3 * ok4)
let mcProcA () =
    let mutable i = 0
    while i < 500 do
        let m = msgAlloc 64
        if m <> 0 then
            msgWriteI32 m 0 i
            msgWriteI32 m 60 (i * 7)
            while ringTryWriteWake mcRing m = 0 do
                yield_ ()
        i <- i + 1
    mcDone <- mcDone + 1
let mcProcB () =
    while mcGot < 500 do
        let m = sync (Recv mcRing) 0
        if msgValid m = 1 then
            let v = msgReadI32 m 0
            if msgReadI32 m 60 <> v * 7 then mcBadData <- mcBadData + 1
            msgRelease m
            mcGot <- mcGot + 1
        else mcBadData <- mcBadData + 1
    mcDone <- mcDone + 1
let mcReport (live0: int) =
    while mcDone < 2 do
        let _ = sync Never 10000000
        ()
    putS " xproc="
    putd (if mcBadData = 0 then mcGot else 0)
    putS " bad="
    putd msgBadCount
    putS " leak="
    putd (msgTabLive - live0)
    nl ()
mcLocal ()
mcRingH ()
mcRing <- ringCreate 64
let mcLive0 = msgTabLive
let _ = spawn (fun () -> mcProcB ())
let _ = spawn (fun () -> mcProcA ())
let _ = spawn (fun () -> mcReport mcLive0)
'''
s=s.replace(k,k+add,1); open(p,'w').write(s)
PY
FSC=${FSC:-$("$R/tools/build/b" path fsc | tail -1)}
if [ -f "$W/os/files.txt" ]; then
    mapfile -t FILES < <(grep -vE '^\s*(#|$)' "$W/os/files.txt")
elif [ -f "$R/scripts/os_files.sh" ]; then
    mapfile -t FILES < <(cd "$R" && bash "$R/scripts/os_files.sh")
else
    mapfile -t FILES < <(grep -vE '^\s*(#|$)' "$R/os/files.txt")
fi
(( ${#FILES[@]} > 0 )) || { echo "MCC FAIL no OS file list"; exit 1; }
ARGS=()
for f in "${FILES[@]}"; do case $f in os/*) ARGS+=("$W/$f");; *) ARGS+=("$R/$f");; esac; done
"$R/tools/build/b" slot --pe -- "$FSC" --emit-pe "$W/esp/EFI/BOOT/BOOTX64.EFI" "${ARGS[@]}" > "$W/build.log" 2>&1 \
    || { tail -20 "$W/build.log"; echo "MCC FAIL build"; exit 1; }
Q=${QEMU:-$("$R/tools/build/b" path qemu | tail -1)}
KV=(); KA=(); [ "${MCC_KVM:-0}" = 1 ] && { KV=(--kvm); KA=(-enable-kvm -cpu host); }
: > "$W/serial.log"; rm -f "$W/vm.started"
"$R/tools/build/b" vm "${KV[@]}" --weight "$N" --max $((TMO + 300)) -- bash -c 'echo "$B_VM_STARTED" > "$0"; exec "${@:1}"' "$W/vm.started" "$Q" -machine q35 -m 1024 -smp "$N" "${KA[@]}" \
    -vga none -net none -display none -serial "file:$W/serial.log" -no-reboot \
    -drive if=pflash,format=raw,readonly=on,file="$OVMF_CODE" \
    -drive if=none,id=esp,format=raw,file=fat:rw:$W/esp -device ide-hd,drive=esp,bus=ide.5 \
    2>"$W/qemu.stderr" & QP=$!
until [ -s "$W/vm.started" ] || ! kill -0 $QP 2>/dev/null; do sleep 2; done
t0=$SECONDS
until grep -aq '\[MSGCAP-T\].*leak=\|PANIC:' "$W/serial.log" || ! kill -0 $QP 2>/dev/null || (( SECONDS - t0 > TMO )); do sleep 2; done
kill $QP 2>/dev/null; wait $QP 2>/dev/null
fail() { echo "MCC FAIL $*"; grep -a 'PANIC\|MSGCAP' "$W/serial.log" | head -8; exit 1; }
grep -aq 'PANIC:' "$W/serial.log" && fail "panic"
l=$(grep -a '\[MSGCAP-T\].*leak=' "$W/serial.log" | head -1 | tr -d '\r')
[ -n "$l" ] || fail "no result within ${TMO}s"
want='[MSGCAP-T] rt=1 stale=1 reuse=1 range=1 ringh=1 xproc=500 bad=0 leak=0'
[ "$l" = "$want" ] || fail "got: $l"
echo "MCC PASS $l"
