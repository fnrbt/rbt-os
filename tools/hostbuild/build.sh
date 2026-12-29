#!/bin/bash
# tools/hostbuild/build.sh TREE [OUT]
# The host build (RC.md layer v1 portability gate): the OS layer compiled for .NET on a simulated machine.
#   Layer.Host  = host machine (HostMem, VirtualClock) + host module Raw (internal) + the tree's layer files
#                 (os/<f>.fs if present, else tools/hostbuild/standin/<f>.fs)
#   Tests.Host  = layer tests (runner, exit code = failures)
#   RawProbe    = a file that opens Raw outside the layer: it must NOT compile (drivers cannot reach Raw)
# Builds in OUT (default TREE/.cache/hostbuild), never inside the tree. Heavy: run via tools/build/b slot.
set -euo pipefail
TREE=$(cd "$1" && pwd)
HB=$(cd "$(dirname "$0")" && pwd)
OUT=${2:-$TREE/.cache/hostbuild}
mkdir -p "$OUT"/{layer,tests,probe}
OUT=$(cd "$OUT" && pwd)
rm -f "$OUT/OK"   # meter.sh needs a passing build.sh run on the same OUT
LAYER_FILES="rc_attrs units addr time mem hw dev rt rt_boot"
# host fakes that sit between layer files (HostPage: the page.fs functions dev.fs calls), by position
host_after() { case $1 in addr) echo "$HB/layer/HostPage.fs";; esac; }
# The layer tests are written against the v1 .fsi, so they use the tree's layer files only once all of them
# exist (interim files differ from v1); until then the stand-ins, and the tree's partial layer must still
# compile on the host against host Raw (Layer.Tree below).
# rt.fs and rt_boot.fs rely on the native runtime. The host always uses its own (standin/rt.fs,
# standin/rt_boot.fs) and only checks below that they define every public name the tree's files define.
HOST_RT="rt rt_boot"
TREE_LAYER=1; TREE_PARTIAL=""
for f in $LAYER_FILES; do
  case " $HOST_RT " in *" $f "*) continue;; esac
  if [ -f "$TREE/os/$f.fs" ]; then TREE_PARTIAL="$TREE_PARTIAL $f"; else TREE_LAYER=0; fi
done
# os/raw.fs marks a layer-v1 tree (raw.fs is the layer's only hardware door). Without it, same-named files
# are pre-layer (the R0 addr.fs calls the prelude intrinsics directly): stand-ins only, no tree gate.
if [ ! -f "$TREE/os/raw.fs" ] && [ -n "$TREE_PARTIAL" ]; then
  echo "layer: tree has no os/raw.fs, so$TREE_PARTIAL are pre-layer files: tests use the stand-ins, no tree gate"
  TREE_LAYER=0; TREE_PARTIAL=""
fi
# The tests and the host rt are written against the stand-ins' names (the v1 .fsi). Use the tree's layer only
# once it defines every public name the stand-ins define; until then the stand-ins, and the tree's files go
# through the compile gate below.
pubnames() {  # public top-level let/and names (not private/internal, not lyr*)
  grep -hE "^(let|and) " "$@" | grep -vE "^(let|and) (mutable |rec |inline )*(private|internal) " \
    | sed -E "s/^(let|and) (mutable |rec |inline )*([A-Za-z_][A-Za-z0-9_']*).*/\3/" | grep -v '^lyr' | sort -u
}
if [ $TREE_LAYER = 1 ]; then
  LF=""; for f in $LAYER_FILES; do case " $HOST_RT " in *" $f "*) ;; *) LF="$LF $f";; esac; done
  MISSING=$(comm -23 <(for f in $LF; do pubnames "$HB/standin/$f.fs"; done | sort -u) \
                     <(for f in $LF; do pubnames "$TREE/os/$f.fs"; done | sort -u) | tr '\n' ' ')
  if [ -n "$MISSING" ]; then
    echo "layer: the tree's layer files lack $(echo $MISSING | wc -w) stand-in name(s): $MISSING"
    TREE_LAYER=0
  fi
fi
srcOrig() { case " $HOST_RT " in *" $1 "*) echo "$HB/standin/$1.fs"; return;; esac
  if [ $TREE_LAYER = 1 ]; then echo "$TREE/os/$1.fs"; else echo "$HB/standin/$1.fs"; fi; }
# Host copies of the layer files: top-level lyr* definitions (layer internals, RC lint) become `internal`, so
# driver code (another assembly) cannot reach them; the lyr probe below checks it.
lyrcopy() {  # source -> echo host copy path
  local o="$OUT/layer/src/$(basename "$(dirname "$1")")_$(basename "$1")"
  mkdir -p "$OUT/layer/src"
  sed -E 's/^let (mutable )?(lyr[A-Za-z0-9_]*)/let \1internal \2/; s/^let (rec )?(lyr[A-Za-z0-9_]*)/let \1internal \2/' "$1" > "$o"
  echo "$o"
}
src() { lyrcopy "$(srcOrig $1)"; }
host_layer() {  # the host machine and host Raw, ahead of any layer files
  for f in HostMem VirtualClock OverlayAccess HostIrq; do echo "<Compile Include=\"$HB/layer/$f.fs\" />"; done
  # device models plug in through fakegpu's frozen contract, compiled from its own files
  echo "<Compile Include=\"$TREE/models/gpu/Core/Interfaces.fs\" /><Compile Include=\"$TREE/models/gpu/Core/Extensions.fs\" />"
  for f in HostPci HostMachine Raw HostPrelude; do echo "<Compile Include=\"$HB/layer/$f.fs\" />"; done
}
lib_head() {
  echo '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework>'
  echo '<DefineConstants>$(DefineConstants);HOST;ADDR64</DefineConstants><WarningsAsErrors>FS0025</WarningsAsErrors>'
  echo '<NoWarn>FS0064;FS3370</NoWarn><GenerateDocumentationFile>false</GenerateDocumentationFile></PropertyGroup><ItemGroup>'
}
# host Raw must offer every public name the tree's os/raw.fs defines (else layer files fail with FS0039 on Raw.x)
if [ -f "$TREE/os/raw.fs" ]; then
  RAWMISS=$(comm -23 <(pubnames "$TREE/os/raw.fs") <(pubnames "$HB/layer/Raw.fs") | tr '\n' ' ')
  [ -z "$RAWMISS" ] || echo "layer: WARN: host layer/Raw.fs lacks os/raw.fs name(s): $RAWMISS(add them to tools/hostbuild/layer/Raw.fs)"
fi
if [ $TREE_LAYER = 0 ] && [ -n "$TREE_PARTIAL" ]; then
  mkdir -p "$OUT/tree"
  { lib_head; host_layer
    for f in $TREE_PARTIAL; do
      echo "<Compile Include=\"$(lyrcopy "$TREE/os/$f.fs")\" />"
      h=$(host_after $f); [ -z "$h" ] || echo "<Compile Include=\"$h\" />"
    done
    echo '</ItemGroup></Project>'; } > "$OUT/tree/Layer.Tree.fsproj"
  echo "layer: tests use the stand-ins; checking that the tree's layer files compile on the host:$TREE_PARTIAL"
  if ! dotnet build -c Release -nodeReuse:false -v:q -nologo "$OUT/tree/Layer.Tree.fsproj" > "$OUT/tree/build.log" 2>&1; then
    grep -E " error " "$OUT/tree/build.log" | sort -u | head -40; echo "FAIL: the tree's layer files do not compile on the host"; exit 1
  fi
  echo "PASS: tree layer files compile on the host:$TREE_PARTIAL"
fi
{
  lib_head; host_layer
  for f in $LAYER_FILES; do
    echo "<Compile Include=\"$(src $f)\" />"; echo "layer: $f <- $(src $f)" >&2
    h=$(host_after $f); [ -z "$h" ] || echo "<Compile Include=\"$h\" />"
  done
  echo "<Compile Include=\"$HB/layer/HostBoot.fs\" />"     # kernel-boot fake: after the layer files it calls
  echo '</ItemGroup></Project>'
} > "$OUT/layer/Layer.Host.fsproj"
for f in $LAYER_FILES; do srcOrig $f; h=$(host_after $f); [ -z "$h" ] || echo "$h"; done > "$OUT/layer/sources.txt"
proj() {  # name dir files...
  local name=$1 dir=$2; shift 2
  {
    echo '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>'
    echo '<NoWarn>FS0064;FS3370</NoWarn></PropertyGroup><ItemGroup>'
    for f in "$@"; do echo "<Compile Include=\"$f\" />"; done
    echo "</ItemGroup><ItemGroup><ProjectReference Include=\"$OUT/layer/Layer.Host.fsproj\" /></ItemGroup></Project>"
  } > "$OUT/$dir/$name.fsproj"
}
# overlay generator (FCS parse-only): rewrites [<RawOverlay>] record declarations into host classes
dotnet build "$HB/gen/Gen.fsproj" -c Release -nodeReuse:false -v:q -nologo --artifacts-path "$OUT/genart" -o "$OUT/genbin" > "$OUT/gen.build.log" 2>&1 \
  || { grep " error " "$OUT/gen.build.log" | sort -u | head; echo "FAIL: overlay generator does not build"; exit 1; }
# the layer files come first: they declare the abbreviations overlay fields use (KPtr, DmaAddr, ...)
(cd "$HB" && dotnet "$OUT/genbin/Gen.dll" "$OUT/gen" $(for f in $LAYER_FILES; do srcOrig $f; done) tests/OverlaySample.fs tests/DriverTests.fs)
# device models from their own trees (compiled into the tests, never built in place): fakenic's I226
FAKENIC_SRC=$(sed -n 's#.*<Compile Include="\([^"]*\)".*#\1#p' "$TREE/models/nic/Core/FakeNic.Core.fsproj" | sed "s#^#$TREE/models/nic/Core/#")
proj Tests.Host tests "$HB/tests/Check.fs" "$HB/tests/MachineTests.fs" "$HB/tests/MemTests.fs" \
  "$OUT/gen/tests/OverlaySample.fs" "$HB/tests/OverlayTests.fs" "$HB/tests/PciTests.fs" "$OUT/gen/tests/DriverTests.fs" "$HB/tests/RtTests.fs" \
  $FAKENIC_SRC "$HB/devices/IgcModel.fs" "$HB/tests/IgcModelTests.fs" \
  "$HB/doubles/Ipc.fs" "$HB/doubles/Netdev.fs" "$HB/doubles/Platform.fs" "$TREE/drivers/network/igc.fs" \
  "$HB/tests/IgcDriverTests.fs" "$HB/tests/Program.fs"
cat > "$OUT/probe/Probe.fs" <<'P'
module Probe
open Raw
[<EntryPoint>]
let main _ = rd32 0L
P
proj RawProbe probe "$OUT/probe/Probe.fs"
# opaque value types (layer README "OPAQUE VALUE TYPES"): each line must fail on its own
mkdir -p "$OUT/opaque"
OPAQUE_CASES=(
  'let f (b: Bdf) = b.Packed'
  'let f (b: Bar) = b.Info'
  'let f (d: DmaBuf) = d.Dma'
  'let f (h: HeapSize) = h.Roots'
  'let f (w: IrqWait) = w.Flag'
  'let f (m: MemDesc) = m.Phys'
)
B="dotnet build -c Release -nodeReuse:false -v:q -nologo"
if ! $B "$OUT/tests/Tests.Host.fsproj" > "$OUT/tests/build.log" 2>&1; then
  grep -E " error " "$OUT/tests/build.log" | sort -u | head -40; echo "FAIL: host build does not compile"; exit 1
fi
for i in "${!OPAQUE_CASES[@]}"; do
  printf 'module Opaque\n%s\n[<EntryPoint>]\nlet main _ = 0\n' "${OPAQUE_CASES[$i]}" > "$OUT/opaque/Opaque.fs"
  proj Opaque opaque "$OUT/opaque/Opaque.fs"
  if $B "$OUT/opaque/Opaque.fsproj" > "$OUT/opaque/build.log" 2>&1; then
    echo "FAIL: driver code can see an opaque representation: ${OPAQUE_CASES[$i]}"; exit 1
  elif ! grep -q "accessible\|not defined" "$OUT/opaque/build.log"; then
    echo "FAIL: opaque probe failed for another reason: ${OPAQUE_CASES[$i]}"; grep " error " "$OUT/opaque/build.log" | head -3; exit 1
  fi
done
echo "PASS: opaque value types: ${#OPAQUE_CASES[@]} representation uses refused"
# layer internals (lyr*, RC lint): every one the layer defines must be out of driver code's reach
LYR=$(grep -ohE "^let (mutable |rec )?internal lyr[A-Za-z0-9_]*" "$OUT"/layer/src/*.fs | awk '{print $NF}' | sort -u)
if [ -n "$LYR" ]; then
  { echo 'module Lyr'; for n in $LYR; do echo "let use_$n () = box $n"; done; echo '[<EntryPoint>]'; echo 'let main _ = 0'; } > "$OUT/opaque/Lyr.fs"
  proj Lyr opaque "$OUT/opaque/Lyr.fs"
  $B "$OUT/opaque/Lyr.fsproj" > "$OUT/opaque/lyr.log" 2>&1 || true
  n=$(echo "$LYR" | wc -w)
  for x in $LYR; do
    grep -q "'$x' is not defined\|$x.*not accessible" "$OUT/opaque/lyr.log" || { echo "FAIL: driver code can reach layer internal $x"; exit 1; }
  done
  echo "PASS: layer internals: $n lyr* names out of driver reach"
fi
if $B "$OUT/probe/RawProbe.fsproj" > "$OUT/probe/build.log" 2>&1; then
  echo "FAIL: RawProbe compiled: module Raw is visible outside the layer"; exit 1
elif grep -q "FS0039\|FS1094\|not accessible\|is not defined" "$OUT/probe/build.log"; then
  echo "PASS: a file outside the layer cannot open Raw"
else
  echo "FAIL: RawProbe failed for another reason:"; grep " error " "$OUT/probe/build.log" | head -5; exit 1
fi
dotnet "$OUT/tests/bin/Release/net10.0/Tests.Host.dll"
touch "$OUT/OK"
