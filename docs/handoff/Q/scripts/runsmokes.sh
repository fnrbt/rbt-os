#!/usr/bin/env bash
# usage: runsmokes.sh PREFIX spec...   spec = name|VAR=val;VAR=val   (max 3 at once)
P=$1; shift
cd ${QDIR:-/home/dave/Dev/fsc/fakegpu/qemu}
one() {
    n=${1%%|*}; e=${1#*|}
    IFS=';' read -ra kv <<<"$e"
    timeout 2400 /home/dave/Dev/fsc/tools/build/b vm --weight 1 -- env QPREFIX="$P" "${kv[@]}" NAME="$n" TIMEOUT=400 ./smoke.sh >/dev/null 2>&1
    echo "$n rc=$?"
}
export -f one; export P
printf '%s\n' "$@" | xargs -P 3 -I{} bash -c 'one "$@"' _ {}
