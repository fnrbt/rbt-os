#!/usr/bin/env bash
# usage: build.sh OUT.EFI  -- shared os/ + track V overlay (os/ in scratch); kernel hook applied to a copy
set -e
V=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackV
O=${OVL:-$V/os}
OUT=$1
export TMPDIR=$V/tmp/b$$; mkdir -p $TMPDIR
cd /home/dave/Dev/fsc
python3 -I - $O/kernel_v.fs <<'PY'
import sys
s=open('/home/dave/Dev/fsc/os/kernel.fs').read()
a="// --- Boot APs ---\n"
assert s.count(a)==1
if "storageInit ()" not in s: s=s.replace(a,"// --- NVMe / AHCI storage (track V): drivers + manager proc, only if disks found ---\nlet _ = storageInit ()\n\n"+a)
open(sys.argv[1],'w').write(s)
PY
# canonical list (os/files.txt); drop my own entries if the shared list already has them
BASE=$(bash /home/dave/Dev/fsc/scripts/os_files.sh | grep -v -x -e os/bdev.fs -e os/nvme.fs -e os/ahci.fs -e os/storage.fs | tr '\n' ' ')
FILES=""
for f in $BASE; do
  case $f in
    os/xhci.fs) FILES="$FILES $f $O/bdev.fs $O/nvme.fs $O/ahci.fs";;
    os/vfs.fs) FILES="$FILES $f $O/storage.fs";;
    os/kernel.fs) FILES="$FILES $O/kernel_v.fs";;
    *) if [ -n "${PATCHOS:-}" ] && [ -f "$PATCHOS/$(basename $f)" ] && [[ $f == os/* ]]; then FILES="$FILES $PATCHOS/$(basename $f)"; else FILES="$FILES $f"; fi;;
  esac
done
echo "files:$FILES" > "$OUT.files"
# compiler from the shared build service (current sources); output stays in scratch
FSCB=$(tools/build/b path fsc 2>/dev/null)
tools/build/b slot -- "$FSCB" --emit-pe "$OUT" $FILES > "$OUT.buildlog" 2>&1 || { grep -v "^   at" "$OUT.buildlog" | tail -15; rm -rf $TMPDIR; exit 1; }
rm -rf $TMPDIR
tail -1 "$OUT.buildlog"
