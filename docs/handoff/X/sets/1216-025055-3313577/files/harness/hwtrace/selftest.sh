#!/usr/bin/env bash
# hwtrace self test (no hardware): parse a synthetic QEMU vfio trace, scrub it,
# and summarise the committed AX200 reference trace.  Run from the repo root.
set -euo pipefail
H="$(cd "$(dirname "$0")" && pwd)"
T="$(mktemp -d "${TMPDIR:-$H}/hwt-selftest.XXXXXX")"; trap 'rm -rf "$T"' EXIT
mkdir -p "$T/run"
{
  echo '1@100.000000:vfio_pci_read_config  (0000:25:00.0, @0x0, len=0x4) 0x27238086'
  for c in $(printf '@@HWT probe-begin\n' | od -An -tx1); do echo "1@100.000010:serial_write write addr 0x00 val 0x$c"; done
  echo '1@100.000100:vfio_region_read  (0000:25:00.0:region0+0x24, 4) = 0x8040000'
  echo '1@100.000200:vfio_region_write  (0000:25:00.0:region0+0x448, 0x3003030, 4)'
  echo '1@100.000300:vfio_region_read  (0000:25:00.0:region0+0x450, 4) = 0x0'
  echo '1@100.000400:vfio_region_read  (0000:25:00.0:region0+0x380, 4) = 0x0293a7a2'
  echo '1@100.000500:vfio_msi_interrupt  (0000:25:00.0) vector 3 0xfee00000/0x24'
} > "$T/run/trace.log"
python3 -I "$H/hwtrace.py" convert-vfio "$T/run" -o "$T/a.hwt"
python3 -I "$H/hwtrace.py" scrub "$T/a.hwt" -o "$T/b.hwt" --mac 02:93:a7:a2:11:01 2>/dev/null
grep -q "^0.0 R cfg 0x0 4 0x27238086" "$T/a.hwt"
grep -q " MARK - - - - probe-begin" "$T/a.hwt"
grep -q " IRQ msi 0x3 " "$T/a.hwt"
! grep -q "0x293a7a2" "$T/b.hwt"
s="$(python3 -I "$H/hwtrace.py" seq "$T/b.hwt" --decode iwl --map "$H/maps/iwlwifi.map")"
echo "$s" | grep -q "R prph+0x3030 = 0x0"
echo "$s" | grep -q "R CSR_GP_CNTRL = 0x8040000"
ref="$(ls "$H"/traces/*.hwt | head -1)"
out="$(python3 -I "$H/hwtrace.py" summary "$ref" --decode iwl --map "$H/maps/iwlwifi.map")"
for p in probe up scan down unload; do echo "$out" | grep -q "^== phase $p:" || { echo "missing phase $p"; exit 1; }; done
! grep -qiE '([0-9a-f]{2}:){5}[0-9a-f]{2}' <(grep -v 'xx:xx:xx:xx:xx:xx' "$ref")
echo "hwtrace selftest PASS"
