#!/usr/bin/env bash
# Smoke-test prefix/bin/qemu-system-x86_64 + fsc-intel-gpu with the stub model
# (or MODEL=/path/to/model.so ARGS="...") in a busybox initrd guest.
#
#   END=sysrq-b  guest ends with sysrq-b under -no-reboot (what the harness does)
#   END=quit     guest idles; the host sends "quit" on the HMP monitor socket
#   END=poweroff guest powers off (sysrq-o)
#   MEMFD=1      guest RAM from memory-backend-memfd,share=on (harness SHARED_MEMORY=1)
#   MEM=MiB      guest RAM (default 768; >3072 also exercises the above-4G region)
#   NOMOD=1      skip the test module (real model); success = guest reached [smoke] done
#   QEMU_EXTRA="..." extra QEMU args (word-split), e.g. -global fsc-intel-gpu.stolen-e820=off
#   EXTRA_BIN="f1 f2" copy static binaries into the guest /bin; GUEST_CMD="..." run before [smoke] done
#   APPEND=...   extra kernel command line (e.g. pci=nomsi to test the INTx fallback)
#   NAME=x       run dir models/gpu/runs/Q-x (default Q-smoke-$END)
#   ACCEL=kvm|tcg (default: kvm if /dev/kvm is usable, else tcg)
#   MSIX=1       generic-device test instead: -device fsc-pci-model with
#                stub_msix_model.so and the fsc_msix_smoke module (MSI-X incl.
#                mask/PBA, MSI, level INTx, model PCIe/PM caps)
#                The device gets -netdev user (ARP test with flow control)
#                and an aux GSI (pc: 20, q35: 19).
#   MULTI=1      GPU stub (fsc-intel-gpu) + two fsc-pci-model stub_msix
#                instances (same .so: the second gets a private copy) in one
#                VM, each with its own netdev, aux GSI and log= file
#   PLATFORM=1   fsc-platform-model (no PCI function) with
#                stub_platform_model.so: EC ports 0x62/0x66, aux MMIO window,
#                GPE line aux-gpe=$GPE (default 7) handled by a per-run SSDT
#                \_GPE._Lxx (-acpitable), fsc_platform_smoke module
#   DEVOPTS=...  extra fsc-pci-model properties in MSIX mode (e.g. addr=05.0)
#   DGPU=1       MSIX mode + local memory (ABI draft 9): stub with --lmem
#                LMEM_MIB (512) behind a pcie-root-port on q35 (RP=0: on the
#                root bus); before the module loads, the guest resizes BAR2
#                through sysfs resourceN_resize to REBAR_TO (10 = 1 GiB; 13 =
#                8 GiB), then fsc_msix_smoke checks BAR2 <-> model pointer,
#                discard and the all-ones tail
#   FW=ovmf      boot through OVMF (edk2 from the prefix) instead of SeaBIOS
#   MACHINE=q35  machine type (default pc); on q35 the device is PCIe
#                (express=auto), so 0x100+ extended config is reachable
# Never uses /tmp or a display.
set -euo pipefail
Q="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$Q/../../.." && pwd)"
export TMPDIR="${TMPDIR_TRACKQ:-/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackQ}"
mkdir -p "$TMPDIR"
unset DISPLAY WAYLAND_DISPLAY

KVER="${KVER:-7.0.0-48-generic}"
END="${END:-sysrq-b}"
MEMFD="${MEMFD:-0}"
SUFFIX=""; [[ "$MEMFD" = "1" ]] && SUFFIX="-memfd"
NAME="${NAME:-smoke-$END$SUFFIX}"
QP="${QPREFIX:-$Q/prefix}"   # QPREFIX: e.g. a b-built prefix (tools/build/b path qemu)
MSIX="${MSIX:-0}"
DGPU="${DGPU:-0}"
RPARGS=()
if [[ "$DGPU" = "1" ]]; then
    MSIX=1; MACHINE="${MACHINE:-q35}"
    REBAR_TO="${REBAR_TO:-10}"
    MODPARAMS="lmem_bar_mib=$((1 << (REBAR_TO)))"
    if [[ "${RP:-1}" = "1" ]]; then
        DEVOPTS="bus=rp0${DEVOPTS:+,$DEVOPTS}"
        RPARGS=(-device pcie-root-port,id=rp0,chassis=1,slot=1,pref64-reserve=16G
                -global q35-pcihost.pci-hole64-size=64G)
    fi
    # sysfs resize needs the device without a driver: before insmod
    LB=${LMEM_BAR:-2}; LL=$((LB + 1))     # the stub's LMEM BAR (64-bit: BAR2+3, as DG2)
    GUEST_PRE='for d in $(grep -l 0x00fc /sys/bus/pci/devices/*/device); do D=$(dirname $d); echo "[rebar] $(basename $D) sizes=$(cat $D/resource'$LB'_resize) before: $(sed -n '$LL'p $D/resource)"; if echo '"$REBAR_TO"' >$D/resource'$LB'_resize; then echo "[rebar] resize ok"; else echo "[rebar] resize FAILED"; fi; echo "[rebar] after: $(sed -n '$LL'p $D/resource)"; done'
fi
MULTI="${MULTI:-0}"
MACHINE="${MACHINE:-pc}"
GPU_ARGS="--bar0-size 0x1000000 --bar2-size 0x10000000 --period-ns 10000000"
if [[ "$MACHINE" = q35 ]]; then GSI_A=19; GSI_B=18; GSI_A1=17; else GSI_A=20; GSI_B=21; GSI_A1=22; fi
W="$ROOT/models/gpu/runs/Q-$NAME"
MSIX_SO="$QP/lib/models/gpu/stub_msix_model.so"
DEVARGS=()
if [[ "$MULTI" = "1" ]]; then
    TMODS="fsc_smoke fsc_msix_smoke"; DEVID=0x4680; NMSIX=2
    # draft 10 on q35: nicA serves 00:00.0 as an AMD root complex and owns a
    # 4 MiB stolen range aliased into its BAR0
    ALTGLOB=()
    if [[ "$MACHINE" = q35 ]]; then
        ALTARGS=" --hostcfg --stolen-mib 4"
        ALTGLOB=(-global mch.x-alt-id=1022:1630:00 -global mch.x-alt-model=nicA)
    fi
    DEVARGS=(-device "fsc-intel-gpu,id=gpu0,model=$QP/lib/models/gpu/stub_model.so,args=$GPU_ARGS"
             -netdev user,id=n0 -netdev user,id=n1
             -device "fsc-pci-model,id=nicA,model=$MSIX_SO,netdev=n0,mac=52:54:00:fc:00:01,aux-gsi=$GSI_A,aux-gsi1=$GSI_A1,log=$W/model-nicA.log,args=--aux-gsi $GSI_A --aux-gsi1 $GSI_A1 --aux-mmio 4${ALTARGS:-}"
             -device "fsc-pci-model,id=nicB,model=$MSIX_SO,netdev=n1,mac=52:54:00:fc:00:02,aux-gsi=$GSI_B,log=$W/model-nicB.log,args=--aux-gsi $GSI_B"
             "${ALTGLOB[@]}")
elif [[ "${PLATFORM:-0}" = "1" ]]; then
    TMODS=fsc_platform_smoke; DEVID=0xnone; NMSIX=0
    GPE="${GPE:-7}"
    MODPARAMS="gpe=$GPE"
    DEVARGS=(-device "fsc-platform-model,id=ec0,model=${MODEL:-$QP/lib/models/gpu/stub_platform_model.so},aux-gpe=$GPE,log=$W/model-ec0.log${DEVOPTS:+,$DEVOPTS},args=${ARGS:---aux-mmio}"
             -acpitable "file=$W/ssdt-ec.aml")
elif [[ "$MSIX" = "1" ]]; then
    TMODS=fsc_msix_smoke; DEVID=0x00fc; NMSIX=1
    MODEL="${MODEL:-$MSIX_SO}"
    LMARGS=""; [[ "$DGPU" = "1" ]] && LMARGS=" --lmem ${LMEM_MIB:-512}"
    DEVARGS=("${RPARGS[@]}" -netdev user,id=n0
             -device "fsc-pci-model,model=$MODEL,netdev=n0,aux-gsi=$GSI_A${DEVOPTS:+,$DEVOPTS},args=${ARGS:---aux-gsi $GSI_A --aux-mmio 4$LMARGS}")
else
    TMODS=fsc_smoke; DEVID=0x4680; NMSIX=0
    MODEL="${MODEL:-$QP/lib/models/gpu/stub_model.so}"
    DEVARGS=(-device "fsc-intel-gpu,model=$MODEL,args=${ARGS:-$GPU_ARGS}")
fi
TIMEOUT="${TIMEOUT:-180}"
source "$ROOT/scripts/timescale.sh"
ts_scale TIMEOUT
NOMOD="${NOMOD:-0}"   # 1: don't load the test module (e.g. for a real model); no PASS check
QEMU="$QP/bin/qemu-system-x86_64"
if [[ -z "${ACCEL:-}" ]]; then
    if [[ -r /dev/kvm && -w /dev/kvm ]]; then ACCEL=kvm; else ACCEL=tcg; fi
fi

rm -rf "$W"; mkdir -p "$W"
LOG="$W/qemu.log"

# kernel: shared cache populated by the harness (one sudo copy)
KC="$ROOT/models/gpu/runs/.kernel/vmlinuz-$KVER"
if [[ ! -r "$KC" ]]; then
    mkdir -p "$(dirname "$KC")"
    sudo -n cp "/boot/vmlinuz-$KVER" "$KC" && sudo -n chown "$(id -u):$(id -g)" "$KC"
fi

if [[ "${PLATFORM:-0}" = "1" ]]; then
    L=$(printf '_L%02X' "$GPE")
    cat >"$W/ssdt-ec.asl" <<ASL
DefinitionBlock ("", "SSDT", 2, "FSC", "FSCEC", 1)
{
    OperationRegion (\\FECP, SystemIO, 0x66, 1)
    Field (\\FECP, ByteAcc, NoLock, Preserve) { FECC, 8 }
    Scope (\\_GPE)
    {
        Method ($L, 0, Serialized) { \\FECC = 0x20 }
    }
}
ASL
    iasl -p "$W/ssdt-ec" "$W/ssdt-ec.asl" >"$W/iasl.log" 2>&1 || { cat "$W/iasl.log"; exit 1; }
fi

# guest module
mkdir -p "$W/mod"
for t in $TMODS; do cp "$Q/test/$t.c" "$W/mod/"; echo "obj-m += $t.o" >>"$W/mod/Kbuild"; done
make -s -C "/lib/modules/$KVER/build" M="$W/mod" modules >"$W/mod/build.log" 2>&1 || { cat "$W/mod/build.log"; exit 1; }

# initrd: busybox + lspci (with its libraries) + the module
I="$W/initrd"
mkdir -p "$I"/{bin,dev,proc,sys,tmp,mods,usr/share/misc,lib64,lib/x86_64-linux-gnu}
cp /usr/bin/busybox "$I/bin/"
ln -s busybox "$I/bin/sh"
cp /usr/bin/lspci "$I/bin/lspci.real"
for lib in $(ldd /usr/bin/lspci | awk '/=>/ {print $3} /ld-linux/ {print $1}'); do
    cp -L "$lib" "$I$lib" 2>/dev/null || cp -L "$lib" "$I/lib/x86_64-linux-gnu/"
done
cp /usr/share/misc/pci.ids "$I/usr/share/misc/" 2>/dev/null || true
for t in $TMODS; do cp "$W/mod/$t.ko" "$I/mods/"; done
for b in ${EXTRA_BIN:-}; do cp "$b" "$I/bin/"; done
cat >"$I/init" <<EOF
#!/bin/sh
/bin/busybox --install -s /bin
mount -t proc proc /proc; mount -t sysfs sysfs /sys; mount -t devtmpfs devtmpfs /dev 2>/dev/null
echo "[smoke] start"
D=\$(grep -l $DEVID /sys/bus/pci/devices/*/device 2>/dev/null | head -1 | xargs -r dirname)
if [ -n "\$D" ]; then
echo "[smoke] device \$D vendor=\$(cat \$D/vendor) device=\$(cat \$D/device) class=\$(cat \$D/class)"
/bin/lspci.real -nn -vvv -s \$(basename \$D) | sed 's/^/[lspci] /'
B0=\$(head -1 \$D/resource | awk '{print \$1}')
echo "[smoke] devmem BAR0 base=\$B0"
devmem \$((B0 + 0x4000)) 32 0x600dcafe
echo "[smoke] devmem readback \$(devmem \$((B0 + 0x4000)) 32) magic=\$(devmem \$B0 32)"
fi
/bin/lspci.real -nn | sed 's/^/[lspci-all] /'
${GUEST_PRE:-true}
for t in $TMODS; do [ "$NOMOD" = "1" ] || insmod /mods/\$t.ko ${MODPARAMS:-}; done
for t in $TMODS; do dmesg | grep -E "\$t" | sed 's/^/[dmesg] /'; grep \$t /proc/interrupts | sed 's/^/[interrupts] /'; done
dmesg | grep -iE "ACPI.*(SSDT|GPE|error|warn)|_GPE" | sed 's/^/[acpi] /'
grep -iE "acpi" /proc/interrupts | sed 's/^/[interrupts] /'
for g in /sys/firmware/acpi/interrupts/gpe[0-9A-F][0-9A-F] /sys/firmware/acpi/interrupts/sci; do n=\$(awk '{print \$1}' \$g 2>/dev/null); [ -n "\$n" ] && [ "\$n" != 0 ] && echo "[acpi] \$(basename \$g): \$(cat \$g)"; done
for d in \$(grep -l 0x00fc /sys/bus/pci/devices/*/device); do /bin/lspci.real -nn -vv -s \$(basename \$(dirname \$d)) | sed 's/^/[lspci-fc] /'; done
dmesg | grep -iE "BIOS-e820|efi: mem|stolen|conflict|KASLR|graphics memory|Kernel command line" | sed 's/^/[e820] /'
grep -iE "reserved|stolen|System RAM|Kernel code" /proc/iomem | sed 's/^/[iomem] /'
${GUEST_CMD:-true}
echo "[smoke] done"
case "$END" in
  sysrq-b) echo b >/proc/sysrq-trigger ;;
  poweroff) echo o >/proc/sysrq-trigger ;;
  quit) while true; do sleep 1; done ;;
esac
sleep 30
EOF
chmod +x "$I/init"
(cd "$I" && find . -print0 | cpio --null -o --format=newc 2>/dev/null | gzip -1 >"$W/initrd.cpio.gz")
rm -rf "$I"

MEM="${MEM:-768}"
MEMARGS=(-m "$MEM")
if [[ "$MEMFD" = "1" ]]; then
    MEMARGS=(-object memory-backend-memfd,id=fscmem,size=${MEM}M,share=on -machine memory-backend=fscmem -m "$MEM")
fi
MON="$W/monitor.sock"
FWARGS=()
if [[ "${FW:-seabios}" = ovmf ]]; then
    FWARGS=(-drive "if=pflash,format=raw,readonly=on,file=$QP/share/qemu/edk2-x86_64-code.fd")
fi
CMD=("$QEMU" -machine "$MACHINE" -accel "$ACCEL" -kernel "$KC" -initrd "$W/initrd.cpio.gz"
     -append "console=ttyS0 loglevel=4 panic=-1 rdinit=/init ${APPEND:-}"
     "${DEVARGS[@]}" "${FWARGS[@]}"
     ${QEMU_EXTRA:-} -smp 1 "${MEMARGS[@]}" -vga none -net none -display none -nographic
     -serial stdio -monitor "unix:$MON,server=on,wait=off" -no-reboot)
printf '%q ' "${CMD[@]}" >"$W/cmdline.txt"; echo >>"$W/cmdline.txt"

start=$(date +%s.%N)
timeout "${TIMEOUT}s" "${CMD[@]}" </dev/null >"$LOG" 2>&1 &
QPID=$!
if [[ "$END" = "quit" ]]; then
    for _ in $(seq 1 $((TIMEOUT * 2))); do
        grep -q '^\[smoke\] done' "$LOG" 2>/dev/null && break
        sleep 0.5
    done
    python3 -I - "$MON" <<'PY'
import socket, sys, time
s = socket.socket(socket.AF_UNIX); s.connect(sys.argv[1]); time.sleep(0.3)
s.sendall(b"quit\n"); time.sleep(0.5)
PY
fi
set +e; wait $QPID; rc=$?; set -e
end=$(date +%s.%N)
echo "qemu rc=$rc accel=$ACCEL end=$END memfd=$MEMFD elapsed=$(awk -v a=$start -v b=$end 'BEGIN{printf "%.1f", b-a}')s log=$LOG" | tee "$W/result.txt"
grep -E '^\[(smoke|dmesg|interrupts|lspci|lspci-all|acpi|e820|iomem|rebar)\]|stub-model|stub-msix|stub-plat|fsc-intel-gpu|fsc-pci-model' "$LOG" | grep -v "^\[stub-model\] ctrl write" >"$W/summary.txt" || true
# verdict for b's run retention (b prune slims PASS runs, keeps FAIL runs whole)
verdict() { echo "CHECK: $([[ $1 = 0 ]] && echo PASS || echo FAIL)" >>"$W/summary.txt"; exit "$1"; }
if [[ "$NOMOD" = "1" ]]; then grep -q '^\[smoke\] done' "$LOG"; verdict $?; fi
cat "$W"/model-*.log >>"$W/summary.txt" 2>/dev/null || true
ok=1
if [[ "$NMSIX" -gt 0 ]]; then
    np=$(grep -c 'fsc_msix_smoke: .* RESULT PASS' "$LOG" || true)
    ns=$(cat "$LOG" "$W"/model-*.log 2>/dev/null | grep -c '\[stub-msix\] stop: .*PASS' || true)
    [[ "$np" = "$NMSIX" && "$ns" = "$NMSIX" ]] || ok=0
    ! grep -q 'fsc_msix_smoke: .*FAIL' "$LOG" || ok=0
    if [[ "$DGPU" = "1" ]]; then
        grep -q '^\[rebar\] resize ok' "$LOG" && grep -q 'fsc_msix_smoke: lmem ' "$LOG" || ok=0
    fi
    if [[ "$ACCEL" = tcg ]]; then   # PKG C-state MSRs (TCG only; KVM skips)
        grep -q 'fsc_msix_smoke: pkgcst limit 10: ' "$LOG" || { echo "missing: pkgcst"; ok=0; }
    fi
    if [[ "$MULTI" = "1" && "$MACHINE" = q35 ]]; then     # draft 10
        for pat in 'hostbr ok' 'stolen ok' 'aux line 1 GSI'; do
            grep -q "fsc_msix_smoke: .*$pat" "$LOG" || { echo "missing: $pat"; ok=0; }
        done
    fi
fi
if [[ "$TMODS" = fsc_platform_smoke ]]; then
    grep -q 'fsc_platform_smoke: RESULT PASS' "$LOG" && grep -q '\[stub-plat\] stop: .*PASS' "$W"/model-ec0.log || ok=0
fi
if [[ "$TMODS" == *fsc_smoke* && "$TMODS" != fsc_msix_smoke && "$TMODS" != fsc_platform_smoke ]]; then
    grep -q 'fsc_smoke: RESULT PASS' "$LOG" && grep -q '\[stub-model\] PASS' "$LOG" || ok=0
fi
[[ "$ok" = 1 ]]; verdict $?
