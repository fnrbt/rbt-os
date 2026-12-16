#!/usr/bin/env bash
# tglbless.sh: TGL golden candidates (BLESS=1 into $S/tglgold) from the private tree s2tree, one at a time.
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackJ2
T=$S/s2tree; cd $T || exit 2
export B_ROOT=$T B_STORE=/home/dave/Dev/fsc/.cache/b
run() { n=$1; shift
  d=$S/tglruns/$n; rm -rf "$d"; mkdir -p "$d"
  env WORKDIR="$d" NAME="$n" GOLDEN_DIR=$S/tglgold BLESS=1 TIMEOUT=150 "$@" \
    /home/dave/Dev/fsc/tools/build/b run bash $T/fakegpu/harness/accept_modeset.sh > "$d.out" 2>&1
  echo "$n rc=$? $(grep -a '^RESULT\|^EFI:' "$d.out" | tr '\n' ' ')"; }
run tgl-tc5-dp1440 EXTRA_MODEL_ARGS="--platform tgl --ext-sink dp:2560x1440 --ext-port tc5"
run tgl-tc1-hdmi1080 EXTRA_MODEL_ARGS="--platform tgl --ext-sink hdmi:1920x1080 --ext-port tc1 --tc-mode legacy"
run tgl-tc6-tbt EXTRA_MODEL_ARGS="--platform tgl --ext-sink dp:2560x1440 --ext-port tc6 --tc-mode tbt"
