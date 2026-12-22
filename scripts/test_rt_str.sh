#!/usr/bin/env bash
# Boot the native string layer and check exact UTF-8 length, indexing, copying,
# truncation and decoding (including malformed UTF-16) in the real runtime.
set -eu -o pipefail
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
B="$R/tools/build/b"
export B_REMOTE=''
if [[ -z ${B_PIN_DIR:-} ]]; then
    cd "$R"
    exec env B_PINS='qemu nonative' "$B" run bash scripts/test_rt_str.sh
fi
source "$R/scripts/hostfiles.sh"
QEMU=${QEMU_BIN:-$R/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
TIMEOUT=${TIMEOUT:-30}
mkdir -p "$R/.cache"
W=$(mktemp -d "$R/.cache/rtstr.XXXXXX")
trap 'rm -rf "$W"' EXIT

cat > "$W/main.fs" <<'EOF'
module RtStrTest

let check (s: string) (decoded: string) (want: int[]) (dst: KPtr) =
    let n = want.Length
    if int (strByteLen s) <> n then kernelPanic "rt_str UTF-8 length"
    if strByteAt s (-1) <> 0 || strByteAt s n <> 0 then kernelPanic "rt_str byte index bounds"
    let mutable i = 0
    while i < n do
        if strByteAt s i <> want.[i] then kernelPanic "rt_str byte index value"
        i <- i + 1
    // Every cap, including zero, exact fit and one spare byte. Independently
    // find the last whole code point from the expected UTF-8 byte sequence.
    let mutable cap = 0
    while cap <= n + 1 do
        let mutable len = min cap n
        while len > 0 && len < n && (want.[len] &&& 0xC0) = 0x80 do
            len <- len - 1
        let mutable j = 0
        while j <= n + 1 do
            kWr8 dst (j * 1<bytes>) 0xCC
            j <- j + 1
        let count = strCopyBytes s dst (cap * 1<bytes>)
        if int count <> len then kernelPanic "rt_str exact truncation"
        j <- 0
        while j < len do
            if kRd8 dst (j * 1<bytes>) <> want.[j] then kernelPanic "rt_str copied bytes"
            j <- j + 1
        if kRd8 dst (len * 1<bytes>) <> 0xCC then kernelPanic "rt_str write past result"
        cap <- cap + 1
    if strFromBytes dst (n * 1<bytes>) <> decoded then kernelPanic "rt_str round trip"

let checkValid (s: string) (want: int[]) (dst: KPtr) = check s s want dst

let main () : int64 =
    uartInit ()
    if pageMapCount () = 0 then kernelPanic "rt_str missing UEFI map"
    pageInit () |> ignore
    let dst = pageAllocK ()
    if dst = kptrNull then kernelPanic "rt_str no buffer"
    checkValid "" [||] dst
    checkValid "hello" [| 0x68; 0x65; 0x6C; 0x6C; 0x6F |] dst
    checkValid "héllo €" [| 0x68; 0xC3; 0xA9; 0x6C; 0x6C; 0x6F; 0x20; 0xE2; 0x82; 0xAC |] dst
    checkValid "\U0001D11Ex" [| 0xF0; 0x9D; 0x84; 0x9E; 0x78 |] dst
    let hi = System.String [| 'a'; char 0xD800; 'b' |]
    let lo = System.String [| char 0xDC00 |]
    if hi.Length <> 3 || strCharUnchecked hi 1 <> 0xD800 ||
       lo.Length <> 1 || strCharUnchecked lo 0 <> 0xDC00 then kernelPanic "rt_str malformed fixtures"
    check hi "a\uFFFDb" [| 0x61; 0xEF; 0xBF; 0xBD; 0x62 |] dst
    check lo "\uFFFD" [| 0xEF; 0xBF; 0xBD |] dst
    checkValid "中文 ok" [| 0xE4; 0xB8; 0xAD; 0xE6; 0x96; 0x87; 0x20; 0x6F; 0x6B |] dst
    pageFreeK dst
    putS "[RTSTR] PASS: 7 UTF-8 cases\n"
    portOut32 0xF4 0x10  // QEMU isa-debug-exit status 33
    0L
EOF
awk '$1 !~ /^#/ && NF { print $1 } $1 == "os/page.fs" { exit }' "$R/os/files.txt" > "$W/files.txt"
printf '%s\n' "${W#"$R"/}/main.fs" >> "$W/files.txt"
efi=$(B_ROOT="$R" B_EFI_COMPILER=rbt "$B" path efi --files-from "$W/files.txt")
mkdir -p "$W/esp/EFI/BOOT"
cp "$efi" "$W/esp/EFI/BOOT/BOOTX64.EFI"
rc=0
"$B" vm --mem 512 --max "$TIMEOUT" --tag rt-str -- \
    timeout --kill-after=2 "$TIMEOUT" "$QEMU" -machine q35 -m 256 -smp 1 \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "format=raw,file=fat:rw:$W/esp" \
    -display none -vga none -monitor none -no-reboot -net none \
    -device isa-debug-exit,iobase=0xf4,iosize=4 -serial "file:$W/serial.log" || rc=$?
if [[ $rc != 33 ]] || ! tr -d '\r' < "$W/serial.log" | grep -aFx '[RTSTR] PASS: 7 UTF-8 cases'; then
    tail -40 "$W/serial.log" || true
    echo "FAIL: native rt_str probe (QEMU status $rc)"
    exit 1
fi
