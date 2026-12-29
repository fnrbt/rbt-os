#!/usr/bin/env bash
# Host regression test of the paired-worker supervision stimulus: the bytes returned by
# pairCode in os/usermode.fs, compiled as they stand, must be exactly the assembled
# harness/probes/supervision_pair.S. The same worker, with only its syscall replaced by a
# return, also runs natively here; that tests the stimulus, not RBT. Then runs the serial
# checker's own tests.
# Needs x86-64 Linux, gcc, binutils, dotnet and python3: no VM.
set -euo pipefail
root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

fail() {
    echo "test_supervision_pair: $*" >&2
    exit 1
}

gcc -c -o "$work/pair.o" "$root/harness/probes/supervision_pair.S"

relocations=$(LC_ALL=C readelf -rW "$work/pair.o")
[[ $relocations == *"There are no relocations in this file."* ]] ||
    fail "the probe has relocations: $relocations"

symbols=$(LC_ALL=C objdump -t "$work/pair.o")
awk '$NF == "supervision_pair" && $1 ~ /^0+$/ && $4 == ".text" { found = 1 }
     END { exit !found }' <<<"$symbols" ||
    fail "supervision_pair is not at .text+0: $symbols"

objcopy --only-section=.text -O binary "$work/pair.o" "$work/expected.bin"
size=$(stat -c %s "$work/expected.bin")
((size > 0 && size <= 4096)) || fail "the probe is $size bytes, not 1..4096"

# The host build may differ only where syscall (0f 05) became ret; nop (c3 90).
# cmp -l prints one line per differing byte: decimal offset, then both bytes in octal.
gcc -DSUPERVISION_PAIR_HOST -c -o "$work/pair-host.o" "$root/harness/probes/supervision_pair.S"
objcopy --only-section=.text -O binary "$work/pair-host.o" "$work/host.bin"
[[ $(stat -c %s "$work/host.bin") == "$size" ]] || fail "the host build changes the probe size"
differences=$(cmp -l "$work/expected.bin" "$work/host.bin") || (($? == 1)) ||
    fail "cannot compare the host build"
awk 'NR == 1 { at = $1; first = ($2 == "17" && $3 == "303") }
     NR == 2 { second = ($1 == at + 1 && $2 == "5" && $3 == "220") }
     END { exit !(NR == 2 && first && second) }' <<<"$differences" ||
    fail "the host build differs beyond syscall -> ret; nop: $differences"

gcc -O2 -Wall -Wextra -Werror -pthread -o "$work/supervision_pair_test" \
    "$root/harness/probes/supervision_pair_test.c" "$work/pair-host.o"
(cd "$work" && ulimit -c 0 && ./supervision_pair_test) ||
    fail "the native host stimulus test failed"

# The whole declaration, up to the closing |] of its literal. Anything after that would
# change the result without being compiled here, so it is refused, not dropped.
awk -v declaration='let private pairCode () =' '
    function bad(why) { print "test_supervision_pair: pairCode: " why > "/dev/stderr"; failed = 1; exit 1 }
    index($0, declaration) == 1 {
        if (seen++) bad("declared more than once")
        on = 1
        print "let pairCode () =" substr($0, length(declaration) + 1)
        if (index($0, "|]")) { on = 0; after = 1; if ($0 !~ /[|]\][ \t\r]*$/) bad("text after the closing |]") }
        next
    }
    on {
        if ($0 ~ /^[^ \t\r]/) bad("no closing |] before the next declaration")
        print
        if (index($0, "|]")) { on = 0; after = 1; if ($0 !~ /[|]\][ \t\r]*$/) bad("text after the closing |]") }
        next
    }
    after && /[^ \t\r]/ {
        if ($0 ~ /^[ \t]/) bad("the body continues after the closing |]")
        after = 0
    }
    END {
        if (failed) exit 1
        if (!seen) bad("declaration not found in os/usermode.fs")
        if (on) bad("no closing |]")
    }' "$root/os/usermode.fs" > "$work/pair.fsx"

cat >> "$work/pair.fsx" <<'FS'

let bytes : byte[] = pairCode () |> Array.map (fun value -> Checked.byte value)
System.IO.File.WriteAllBytes(fsi.CommandLineArgs.[1], bytes)
FS
TMPDIR=$work dotnet fsi --nologo --quiet "$work/pair.fsx" "$work/actual.bin" ||
    fail "pairCode did not compile or evaluate to bytes"

cmp "$work/expected.bin" "$work/actual.bin" ||
    fail "pairCode differs from harness/probes/supervision_pair.S"
echo "supervision pair: $size bytes match"

python3 -B "$root/scripts/test_supervision_pair.py"
