#!/bin/bash
# usage: rbt_native.sh TREE [nocore] : JS-free checks (nuget.org only, no Rbt.Unicode anywhere)
set -u
T=$1; cd $T
SRC="https://api.nuget.org/v3/index.json"
st() { /usr/bin/time -f "RSS %M KB %e s :: $*" "$@"; }
if [ "${2:-}" != nocore ]; then
  st dotnet build compiler/FSharpFrontend/Core/Compiler.FSharpFrontend.Core.fsproj -c Release -nodeReuse:false -p:RestoreSources="$SRC" 2>&1 | grep -E " error |Error\(s\)|RSS" | sort -u | tail -8
  A=compiler/FSharpFrontend/Core/obj/project.assets.json
  if grep -qiE "Rbt\.Unicode|js/Js.fsproj|FSharpRuntime" $A; then echo "FAIL: Js/Unicode in Core restore graph"; else echo "OK: no Js / Rbt.Unicode in Core restore graph"; fi
fi
st dotnet build test-native/Test.Native.fsproj -c Release -nodeReuse:false -p:RestoreSources="$SRC" > build-native.log 2>&1; brc=$?
grep -E " error |Error\(s\)|RSS" build-native.log | sort -u | tail -8
if [ $brc -ne 0 ] || grep -qE "^\s*[1-9][0-9]* Error\(s\)" build-native.log; then echo "FAIL: test-native build failed (stale binary not run)"; exit 1; fi
A=test-native/obj/project.assets.json
if grep -qiE "Rbt\.Unicode|js/Js.fsproj|FSharpRuntime" $A; then echo "FAIL: Js/Unicode in test-native restore graph"; else echo "OK: no Js / Rbt.Unicode in test-native restore graph"; fi
st timeout 3000 dotnet test-native/bin/Release/net10.0/Test.Native.dll > test-native.out 2>&1; echo "test-native rc=$?"
grep -cE "^\s*PASS" test-native.out | sed 's/^/PASS lines: /'; grep -E "FAIL|test-native:|passed, |ALL PASSED" test-native.out | head -20
if [ -f rbtc/Rbtc.fsproj ]; then
  st dotnet build rbtc/Rbtc.fsproj -c Release -nodeReuse:false -p:RestoreSources="$SRC" > build-rbtc.log 2>&1 || { grep -E " error " build-rbtc.log | sort -u | head; echo "FAIL: rbtc build"; exit 1; }
  D=$(mktemp -d -p "$PWD" rbtc-smoke.XXXX)
  printf 'module R1\nlet apply (f: int -> int) (v: int) = f v + 1\nlet main (x: int) : int = apply (fun y -> y * 3) x + apply (fun y -> y + x) 100\n' > $D/r1.fs
  st dotnet rbtc/bin/Release/net10.0/rbtc.dll -o $D/r1.rbo --entry main --arg 5 $D/r1.fs; echo "rbtc rc=$? size=$(stat -c %s $D/r1.rbo 2>/dev/null)"
  printf 'module K1\nlet mutable keep = "hi"\nlet main (x: int) : int =\n    let a : int[] = Array.zeroCreate (x + 2)\n    keep <- "there"\n    a.Length\n' > $D/k1.fs
  out=$(dotnet rbtc/bin/Release/net10.0/rbtc.dll --kernel -o $D/k1.rbo --entry main --arg 1 $D/k1.fs 2>&1); echo "$out" | tail -6
  und=$(echo "$out" | sed -n '/^undefined:/,$p' | tail -n +2)
  if [ -z "$und" ] && [ -s $D/k1.kernel.rbo ]; then echo "rbtc --kernel: nothing undefined: OK"; else echo "FAIL: rbtc --kernel undefined: $und"; fi
  rm -rf $D
fi
