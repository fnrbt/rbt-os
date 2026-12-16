#!/usr/bin/env bash
# Claimed test (track AP): os/cpuinfo.fs identifies the CPU vendor and model
# and the kernel keeps Intel-only CPUID leaves (0x15/0x16) off AMD parts.
# Boots:
#   epyc     TCG -cpu EPYC-v4      AuthenticAMD family 0x17 model 0x01 (Zen)
#   opteron  TCG -cpu Opteron_G5   AuthenticAMD family 0x15 model 0x02
#   intel    TCG -cpu Skylake-Client-v4  GenuineIntel family 0x6 model 0x5e
#   kvm      KVM -cpu host (whatever this host is; vendor must match
#            /proc/cpuinfo); SKIP without a usable /dev/kvm
# Judged: the [CPU] vendor/family/model line, the brand string, an AMD part
# never reporting a CPUID.15/16 TSC source, and no panic before [fsc] Ready.
set -u
ROOT=${ROOT:-$(pwd)}
REAL_QEMU=${QEMU_BIN:-$ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64}
rc=0
hex() { printf '0x%016x' "$1"; }
for mode in epyc opteron intel kvm; do
    W="$ROOT/fakegpu/runs/test-os-cpuinfo-$mode-$$"
    rm -rf "$W"; mkdir -p "$W"
    extra=()
    case $mode in
        epyc) cpu=EPYC-v4; want="vendor=AuthenticAMD family=$(hex 0x17) model=$(hex 0x01) .* amd=Zen/Zen2" ;;
        opteron) cpu=Opteron_G5; want="vendor=AuthenticAMD family=$(hex 0x15) model=$(hex 0x02) " ;;
        intel) cpu=Skylake-Client-v4; want="vendor=GenuineIntel family=$(hex 0x6) model=$(hex 0x5e) " ;;
        kvm)
            if [ -w /dev/kvm ]; then sgrun=""
            elif command -v sg >/dev/null && sg kvm -c 'test -w /dev/kvm' 2>/dev/null; then sgrun=1
            else echo "== cpu=host (KVM): SKIP (no usable /dev/kvm)"; rm -rf "$W"; continue; fi
            cat > "$W/qemu-kvm" <<WRAP
#!/usr/bin/env bash
if [ -n "$sgrun" ]; then exec sg kvm -c "\$(printf '%q ' "$REAL_QEMU" -enable-kvm "\$@")"; fi
exec "$REAL_QEMU" -enable-kvm "\$@"
WRAP
            chmod +x "$W/qemu-kvm"
            hv=$(awk -F': ' '/^vendor_id/{print $2; exit}' /proc/cpuinfo)
            fam=$(awk -F': ' '/^cpu family/{print $2; exit}' /proc/cpuinfo)
            mdl=$(awk -F': ' '/^model\t/{print $2; exit}' /proc/cpuinfo)
            want="vendor=$hv family=$(hex "$fam") model=$(hex "$mdl") "
            cpu=host; extra=(QEMU_BIN="$W/qemu-kvm" ICOUNT=off B_KVM=1) ;;
    esac
    env WORKDIR=$W BACKEND_MODE=inqemu TRACE=0 TIMEOUT=${TIMEOUT:-120} QEMU_CPU=$cpu "${extra[@]}" \
      SEED_STATE=$ROOT/fakegpu/harness/reference/seed_gop_1024x768.json \
      bash "$ROOT/scripts/run_fake_gpu_vfio_user.sh" > "$W/run.out" 2>&1
    log=$W/fsc-fakegpu-vfio-qemu.log
    echo "== mode=$mode cpu=$cpu"
    if [ ! -s "$log" ]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; rc=1; continue; fi
    clean=$(tr -d '\r' < "$log" | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g')
    grep -a "^\[CPU\] \(vendor\|features\)\|^\[TSC\] .*via" <<<"$clean"
    line=$(grep -a "^\[CPU\] vendor=" <<<"$clean" | head -1)
    if [ -z "$line" ]; then echo "FAIL: no [CPU] vendor line"; rc=1; continue; fi
    if ! grep -aqE -- "$want" <<<"$line"; then echo "FAIL: expected /$want/"; rc=1; continue; fi
    if ! grep -aqE 'brand="[^"]*[A-Za-z][^"]*"' <<<"$line"; then echo "FAIL: empty brand string"; rc=1; continue; fi
    if grep -aq "^\[CPU\] features " <<<"$clean"; then :; else echo "FAIL: no [CPU] features line"; rc=1; continue; fi
    if grep -aq "vendor=AuthenticAMD" <<<"$line" && grep -aqE "^\[TSC\] .* via=(4|5) " <<<"$clean"; then
        echo "FAIL: AMD part calibrated from Intel-only CPUID.15/16"; rc=1; continue; fi
    if grep -aq "KERNEL PANIC" <<<"$clean" && ! grep -aq "\[fsc\] Ready\." <<<"$clean"; then
        grep -a -A3 "KERNEL PANIC" <<<"$clean" | head -4; echo "FAIL: panic before [fsc] Ready."; rc=1; continue; fi
    rm -rf "$W"
done
[ $rc = 0 ] && echo "PASS: CPU vendor identification (AMD + Intel)"
exit $rc
