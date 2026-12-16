#!/bin/bash
# tools/hostbuild/meter.sh TREE [OUT]   -- host-clean meter (layer v1 port progress)
# Compiles every non-layer OS file (os/files.txt order) as one .NET project against Layer.Host (the host
# machine, internal Raw, the layer files). A file is host-clean when it has no compile error of its own:
# it reaches hardware only through the layer (no prelude intrinsics, no Raw, no raw addresses).
# Needs build.sh to have run with the same OUT (it builds Layer.Host and the overlay generator).
# Writes OUT/meter/host_clean.tsv (file, errors, first error) and prints "host-clean N/M".
set -euo pipefail
TREE=$(cd "$1" && pwd)
HB=$(cd "$(dirname "$0")" && pwd)
OUT=$(cd "${2:-$TREE/.cache/hostbuild}" && pwd)
[ -f "$OUT/OK" ] && [ -f "$OUT/genbin/Gen.dll" ] || { echo "meter: no passing build.sh run in $OUT: run build.sh TREE $OUT first"; exit 2; }
M="$OUT/meter"; rm -rf "$M"; mkdir -p "$M"
# not compiled here: every file build.sh puts in Layer.Host (LAYER_FILES) plus layer files the host replaces
# or leaves out
LAYER="rc_attrs units raw addr addr_k time mem hw dev pci_enum rt rt_boot stubs dma"
# compiled (later files call them) but not counted: on RC's layer allowlist (scripts/check_hw_abstraction.sh),
# so they may use Raw; rt_heap and pci_compat are temporary allowlist entries (RC.23)
UNCOUNTED="rt_str page rt_heap pci_compat"
FILES=(); COUNTED=()
while read -r f; do
  f=${f%%#*}; f=$(echo "$f" | xargs); [ -n "$f" ] || continue
  b=$(basename "$f" .fs)
  case " $LAYER " in *" $b "*) continue;; esac
  FILES+=("$f")
  case " $UNCOUNTED " in *" $b "*) ;; *) COUNTED+=("$f");; esac
done < "$TREE/os/files.txt"
# host copies with [<RawOverlay>] records rewritten (paths kept relative to TREE)
# (the layer sources go first: they declare the abbreviations overlay fields use)
(cd "$TREE" && dotnet "$OUT/genbin/Gen.dll" --tolerant "$M/src" $(cat "$OUT/layer/sources.txt") "${FILES[@]}") > "$M/gen.log" 2>&1 \
  || { tail -5 "$M/gen.log"; echo "meter: overlay generator failed"; exit 1; }
{
  echo '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Library</OutputType>'
  echo '<DefineConstants>$(DefineConstants);HOST;ADDR64</DefineConstants><NoWarn>FS0064;FS3370;FS0025;FS0020</NoWarn>'
  echo '<TreatWarningsAsErrors>false</TreatWarningsAsErrors><OtherFlags>$(OtherFlags) --maxerrors:1000000</OtherFlags></PropertyGroup><ItemGroup>'
  # the rewritten copy if the file has overlays, else the tree's file
  for f in "${FILES[@]}"; do if [ -f "$M/src/$f" ]; then echo "<Compile Include=\"$M/src/$f\" />"; else echo "<Compile Include=\"$TREE/$f\" />"; fi; done
  echo "</ItemGroup><ItemGroup><ProjectReference Include=\"$OUT/layer/Layer.Host.fsproj\" /></ItemGroup></Project>"
} > "$M/Os.Host.fsproj"
dotnet build -c Release -nodeReuse:false -v:q -nologo -clp:NoSummary "$M/Os.Host.fsproj" > "$M/build.log" 2>&1 || true
# errors outside the metered OS files (Layer.Host, the generator's copies of layer files, the project itself)
# would leave every OS file at 0 errors: refuse instead of reporting a false pass
if grep -E "error " "$M/build.log" | grep -vE "/os/[^/(]+\.fs\(" | grep -q .; then
  grep -E "error " "$M/build.log" | grep -vE "/os/[^/(]+\.fs\(" | sort -u | head -10
  rm -f "$M/host_clean.tsv" "$M/missing_names.tsv"; echo "meter: FAIL: errors outside the OS files (above); no table written"; exit 1
fi
python3 - "$M" "${COUNTED[@]}" <<'PY'
import sys, re, collections
m, files = sys.argv[1], sys.argv[2:]
errs = collections.defaultdict(list)
for line in open(m + '/build.log', errors='replace'):
    g = re.search(r'(os/[^/(]+\.fs)\((\d+),\d+\): error (FS\d+): (.*?)( \[|$)', line)
    if g: errs[g.group(1)].append((int(g.group(2)), g.group(3), g.group(4)))
clean = 0
with open(m + '/host_clean.tsv', 'w') as t:
    t.write('file\terrors\tfirst_error\n')
    for f in files:
        e = sorted(set(errs.get(f, [])))
        if not e: clean += 1
        t.write('%s\t%d\t%s\n' % (f, len(e), ('%d %s %s' % e[0])[:160] if e else ''))
# what the unported files still reach for (prelude intrinsics, removed names): name, uses, files
names = collections.defaultdict(lambda: [0, set()])
for f, es in errs.items():
    if f not in files: continue
    for (_, code, msg) in set(es):
        g = re.match(r"The (?:value, constructor, namespace or type|value or constructor|type|namespace or module) '([^']+)' is not defined", msg)
        if code == 'FS0039' and g:
            names[g.group(1)][0] += 1; names[g.group(1)][1].add(f)
with open(m + '/missing_names.tsv', 'w') as t:
    t.write('name\tuses\tfiles\n')
    for n, (c, fs) in sorted(names.items(), key=lambda x: -x[1][0]):
        t.write('%s\t%d\t%d\n' % (n, c, len(fs)))
print('host-clean %d/%d  (per file: %s/host_clean.tsv)' % (clean, len(files), m))
PY
