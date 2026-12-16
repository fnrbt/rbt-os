#!/bin/bash
# usage: rbt_check.sh TREE SHIMDIR MODE   (MODE: core | all | test)
# Builds a copy of TREE; sources = nuget.org + a local feed with the Rbt.Unicode.Core shim.
set -u
T=$1; SH=$2; MODE=$3
FEED=$SH/feed; mkdir -p $FEED
SRC="https://api.nuget.org/v3/index.json;$FEED"
st() { /usr/bin/time -f "RSS %M KB %e s :: $*" "$@"; }
if [ "$MODE" != core ]; then
  [ -f $FEED/rbt.unicode.core.0.1.6.nupkg ] || st dotnet pack $SH/RbtUnicode.fsproj -c Release -o $FEED -nodeReuse:false -p:RestoreSources="https://api.nuget.org/v3/index.json" | tail -3
fi
cd $T
case $MODE in
 core)
  st dotnet build compiler/FSharpFrontend/Core/Compiler.FSharpFrontend.Core.fsproj -c Release -nodeReuse:false -p:RestoreSources="https://api.nuget.org/v3/index.json" 2>&1 | grep -E " error |Warn|Error|RSS|Elapsed" | sort -u | tail -8
  A=compiler/FSharpFrontend/Core/obj/project.assets.json
  echo "== restore graph of Core: libraries"
  python3 -c "import json;d=json.load(open('$A'));print('\n'.join(sorted(d['libraries'])))" | grep -viE "^(system|microsoft|runtime)\." 
  if grep -qiE "Rbt\.Unicode|\"Js(\.|/)|js/Js.fsproj|FSharpRuntime" $A; then echo "FAIL: Js/Unicode in Core restore graph"; exit 1; else echo "OK: no Js / Rbt.Unicode in Core restore graph"; fi ;;
 all)
  st dotnet build RbtCompiler.slnx -c Release -nodeReuse:false -p:RestoreSources="$SRC" 2>&1 | grep -E " error |Warn|Error|RSS|Elapsed" | sort -u | tail -12 ;;
 test)
  st dotnet build test-cps/Test.fsproj -c Release -nodeReuse:false -p:RestoreSources="$SRC" 2>&1 | grep -E " error |Error|RSS|Elapsed" | sort -u | tail -8
  st timeout 3000 dotnet test-cps/bin/Release/net10.0/Test.dll > test-cps.out 2>&1; echo "test rc=$?"; tail -40 test-cps.out ;;
 alltest)
  bash $0 $T $SH all; bash $0 $T $SH test ;;
esac
