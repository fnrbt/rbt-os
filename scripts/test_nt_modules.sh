#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
cache=${REACTOS_MODULE_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/fsc-reactos-modules/57f246028d7c0d0c4d31742f81d1becc991ff727}
bash user/nt/modules/build.sh "$cache"
base=${WORKDIR:-$PWD/.cache/nt-modules-$$}
hosted=${REACTOS_HOSTED_OUTPUT:-$base/hosted}
bash user/nt/registration/hosted.sh "$cache" "$hosted"
for profile in kernel32 native registration registration/driver registration/engine; do
    if [[ $profile == registration/engine ]]; then
        export OS_KVM_NT_PAGES=$hosted/registration/driver.pages
    else
        export OS_KVM_NT_PAGES=$cache/$profile.pages
    fi
    export WORKDIR=$base/$profile
    B_PINS='efi qemu nonative' tools/build/b run bash scripts/test_nt_exec.sh
    for n in 1 4; do
        awk -v profile="$profile" '
            {sub(/\r$/, "")}
            $0 == "[NT] isolated twin PE PASS" {seen++}
            /^\[NT-PERF\] prepared=/ {
                if ($2 != ("prepared=" 2^prepared) || $3 !~ /^owned-pages=[1-9][0-9]*$/) bad=1
                prepared++; print
            }
            /^\[NT-PERF\] sample=/ {
                if ($2 != ("sample=" samples+0) || $3 !~ /^cycles=[1-9][0-9]*$/) bad=1
                samples++; print
            }
            END {exit bad || seen!=1 || prepared!=4 || samples!=(profile~/^registration/ ? 0 : 4)}
        ' "$WORKDIR/smp$n/serial.log"
    done
    echo "PASS: $profile isolated AMD64 pair, SMP 1 and 4"
done
