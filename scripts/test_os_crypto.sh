#!/usr/bin/env bash
# Claimed test (track C): the kernel's [CRYPTO] boot self-test (lib/crypto/crypto.fs)
# runs the standard vectors on the software paths and on the CPU's paths.
# Boots three times:
#   default  TCG, default CPU (qemu64: no AES-NI/SHA-NI -> software only)
#   max      TCG, -cpu max (AES-NI, PCLMULQDQ, SHA-NI, RDRAND, RDSEED)
#   kvm      KVM, -cpu host (the real CPU's instructions; skipped when this
#            host has no usable /dev/kvm, even via `sg kvm`)
# The self-test runs before the ring-3 spawn, so later boot stages don't
# matter here; only the [CRYPTO] lines and a panic are judged.
set -u
ROOT=${ROOT:-$(pwd)}   # run from the repo root
REAL_QEMU=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
rc=0
for mode in default max kvm; do
    W="$ROOT/models/gpu/runs/test-os-crypto-$mode-$$"
    rm -rf "$W"; mkdir -p "$W"
    cpu=""; extra=()
    case $mode in
        max) cpu=max ;;
        kvm)
            if [ -w /dev/kvm ]; then sgrun=""
            elif command -v sg >/dev/null && sg kvm -c 'test -w /dev/kvm' 2>/dev/null; then sgrun=1
            else echo "== cpu=host (KVM): SKIP (no usable /dev/kvm)"; rm -rf "$W"; continue; fi
            # QEMU wrapper adding -enable-kvm (the launcher has no accel knob)
            cat > "$W/qemu-kvm" <<WRAP
#!/usr/bin/env bash
if [ -n "$sgrun" ]; then exec sg kvm -c "\$(printf '%q ' "$REAL_QEMU" -enable-kvm "\$@")"; fi
exec "$REAL_QEMU" -enable-kvm "\$@"
WRAP
            chmod +x "$W/qemu-kvm"
            cpu=host; extra=(QEMU_BIN="$W/qemu-kvm" ICOUNT=off B_KVM=1) ;;
    esac
    env WORKDIR=$W BACKEND_MODE=inqemu TRACE=0 TIMEOUT=${TIMEOUT:-120} QEMU_CPU=$cpu "${extra[@]}" \
      SEED_STATE=$ROOT/models/gpu/harness/reference/seed_gop_1024x768.json \
      bash "$ROOT/scripts/run_fake_gpu_vfio_user.sh" > "$W/run.out" 2>&1
    log=$W/fsc-fakegpu-vfio-qemu.log
    echo "== mode=$mode cpu=${cpu:-default}"
    if [ ! -s "$log" ]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; rc=1; continue; fi
    grep -a "\[CRYPTO\]" "$log" | tr -d '\r' | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g'
    if ! grep -aq "\[CRYPTO\] self-test PASS" "$log"; then
        grep -a -A3 "KERNEL PANIC" "$log" | head -4
        echo "FAIL: no [CRYPTO] self-test PASS"; rc=1; continue
    fi
    if [ "$mode" = max ] && ! grep -aq "\[CRYPTO\] features=31" "$log"; then echo "FAIL: -cpu max should report features=31"; rc=1; continue; fi
    rm -rf "$W"
done
[ $rc = 0 ] && echo "PASS: crypto self-test (software + hardware paths)"
exit $rc
