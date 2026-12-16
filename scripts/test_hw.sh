#!/usr/bin/env bash
# Claimed test (track RC, RC.16): os/hw.fs (layer v1) compiles and behaves under fsc's JIT on a memory-backed
# "register block": reg* accessors, 64-bit halves, DMA+flags writes, sub-blocks, regWait32 (matched / timed out /
# device gone), the extended-capability walk, Bdf packing and the pci/io functions (type-checked, not executed:
# port I/O needs ring 0).
set -u
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
FSC=${FSC:-$("$R/tools/build/b" path fsc | tail -1)}
W=$(mktemp -d -p "${TMPDIR:-$R/.cache}" hwtest.XXXXXX) || exit 2
trap 'rm -rf "$W"' EXIT
qualify() { sed -E 's/(^|[^.A-Za-z0-9_])(rd8|rd16|rd32|rd64|wr8|wr16|wr32|wr64|in8|in16|in32|out8|out16|out32|sfence|mfence|pause|cli|hlt|rdtsc|structAt)([ <])/\1Raw.\2\3/g'; }
{ sed '1,2d' "$R/os/units.fs"
  echo "module Raw ="; sed '1d' "$R/os/raw.fs" | sed 's/^/    /'
  sed '1,2d' "$R/os/addr.fs"
  sed '1,2d' "$R/os/time.fs" | grep -v '^open Raw$' | qualify
  sed '1,2d' "$R/os/hw.fs" | grep -v '^open Raw$' | qualify
  cat <<'FSX'
timeSetTscPerUs 1000L
let hwTestBuf = (0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0)
let m = mmioOf (Raw.objAddr hwTestBuf + 8L)
regWr32 m 0x10<regoff> 0x12345678
printfn "A %d" (regRd32 m 0x10<regoff>)
regWr64Halves m 0x20<regoff> 0x1_0000_0002L
printfn "B %d" (regRd32 m 0x20<regoff> * 10 + regRd32 m 0x24<regoff>)
printfn "C %d" (if regRd64Halves m 0x20<regoff> = 0x1_0000_0002L then 1 else 0)
regWrDmaFlagsHalves m 0x28<regoff> (dmaOfDevice 0x2_0000_1000L) 8
printfn "D %d" (regRd32 m 0x28<regoff> + regRd32 m 0x2C<regoff>)
printfn "E %d" (regRd32 (regSub m 0x10<regoff>) 0<regoff>)
regWr32 m 0x30<regoff> 5
printfn "F %d" (if waitMatched (regWait32 m 0x30<regoff> 7 5 (deadlineInMs 100L<ms>)) then 1 else 0)
printfn "G %d" (if waitTimedOut (regWait32 m 0x30<regoff> 7 6 (deadlineInUs 300L<us>)) then 1 else 0)
regWr32 m 0x34<regoff> -1
printfn "H %d" (if waitDeviceGone (regWait32 m 0x34<regoff> 1 0 (deadlineInMs 100L<ms>)) then 1 else 0)
regWr32 m 0x40<regoff> 0x0201
regWr32 m 0x48<regoff> 0x0003
printfn "I %d" (int (regFindExtCap m 0x40<regoff> 3) + int (regFindExtCap m 0x40<regoff> 9))
let b = bdfOf 3 17 5
printfn "J %d" (bdfBus b * 10000 + bdfDev b * 10 + bdfFn b)
let hwTypeCheckOnly (x: Bdf) =
    pciEnable x true false true
    pciIntxDisable x
    ioWr8 (ioPortOf 0x3F8) 1<regoff> (ioRd8 (ioPortOf 0x3F8) 5<regoff> + pciRd32 x 0<regoff> + int (pciCapFind x 0x11))
    dmaWmb ()
printfn "K 1"
FSX
} > "$W/hw_test.fsx"
(cd "$W" && TMPDIR="$W" timeout 600 "$FSC" "$W/hw_test.fsx") > "$W/out.txt" 2>&1
rc=$?
got=$(grep -aE '^[A-K] -?[0-9]+$' "$W/out.txt" | tr '\n' ' ')
want="A 305419896 B 21 C 1 D 4106 E 305419896 F 1 G 1 H 1 I 72 J 30175 K 1 "
echo "got:  $got"; echo "want: $want"
if [[ $rc -eq 0 && "$got" == "$want" ]]; then echo "HW PASS"; exit 0; fi
grep -avE '^\s*\[[0-9]+\] ' "$W/out.txt" | tail -15
echo "HW FAIL (fsc rc=$rc)"; exit 1
