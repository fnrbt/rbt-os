#!/usr/bin/env bash
# mkimg.sh IMG SS KIND [EFI]
#  KIND full    : GPT: ESP (EFI if given) + FSCTEST-FAT (host files) + FSCTEST-RAW + "Linux data" + FSCVM-selftest (VM disk)
#       rawonly : GPT: FSCTEST-RAW + "Linux data" (controller recovery)
#       jfsonly : GPT: FSCTEST-JFS + "Linux data" (sibling namespace)
#       jfs     : GPT: ESP + FSCTEST-JFS (blank) + "Linux data"
#       rawfat  : no partition table, whole-disk FAT32 labelled FSCTEST (host files)
#       foreign : GPT: ESP + "Basic data" FAT32 (host files, NOT test-marked) + "Linux data"
#  Writes IMG.meta with partition offsets and sha256 of every partition the OS must not modify.
set -e
IMG=$1; SS=$2; KIND=$3; EFI=${4:-}
T=$(dirname $0)
W=$IMG.parts; rm -rf $W; mkdir -p $W; rm -f $IMG
export MTOOLS_SKIP_CHECK=1
if [ $SS = 512 ]; then ESPM=100; FATM=64; TOTAL=256; else ESPM=300; FATM=300; TOTAL=768; fi
mkfat() { # file sizeMiB label
  truncate -s $(( $2 << 20 )) $1
  mkfs.fat -F 32 -S $SS -s 1 -n $3 $1 >/dev/null
}
hostfiles() { # fat image
  python3 -I - $W <<'PY'
import sys, random
w = sys.argv[1]; r = random.Random(1234)
open(f'{w}/HOST.TXT', 'w').write('hello from the host, written by mtools\n' * 3)
open(f'{w}/HBIG.BIN', 'wb').write(bytes(r.getrandbits(8) for _ in range(3 * 1048576 + 123)))
for i in range(10):
    open(f'{w}/H{i:02d}.DAT', 'wb').write(bytes(r.getrandbits(8) for _ in range(i * 977 + 5)))
PY
  mcopy -i $1 $W/HOST.TXT $W/HBIG.BIN $W/H0?.DAT ::
}
espfill() {
  if [ -n "$EFI" ]; then mmd -i $1 ::EFI ::EFI/BOOT; mcopy -i $1 $EFI ::EFI/BOOT/BOOTX64.EFI; fi
  # Preserve the mixed-case LFN while optionally testing a real firmware image.
  if [[ -n ${FW_STORAGE_FIXTURE:-} ]]; then
    cp -- "$FW_STORAGE_FIXTURE" "$W/Known-Firmware_Long.Name.bin"
  else
    python3 -I -c "import sys,random; open(sys.argv[1],'wb').write(random.Random(4242).randbytes(300*1024+77))" "$W/Known-Firmware_Long.Name.bin"
  fi
  mmd -i $1 ::firmware ::firmware/fsc-test; mcopy -i $1 "$W/Known-Firmware_Long.Name.bin" ::firmware/fsc-test/
}
put() { dd if=$2 of=$IMG bs=1M seek=$(( $1 >> 20 )) conv=notrunc,sparse status=none; }
off() { grep "^$1=" $W/layout | cut -d= -f2 | cut -d: -f1; }
case $KIND in
full)
  python3 -I $T/gptmake.py $IMG $TOTAL $SS "EFI system:esp:1:$ESPM" "FSCTEST-FAT:data:$((ESPM+1)):$FATM" \
     "FSCTEST-RAW:linux:$((ESPM+FATM+1)):32" "Linux data:linux:$((ESPM+FATM+33)):16" \
     "FSCVM-selftest:linux:$((ESPM+FATM+49)):8" > $W/layout
  mkfat $W/esp.img $ESPM EFI; espfill $W/esp.img; put $(off "EFI system") $W/esp.img
  mkfat $W/fat.img $FATM FSCTEST; hostfiles $W/fat.img; put $(off FSCTEST-FAT) $W/fat.img
  python3 -I -c "import sys,random; open(sys.argv[1],'wb').write(random.Random(7).randbytes(16<<20))" $W/linux.img
  put $(off "Linux data") $W/linux.img
  # a VM disk (writable for a VMM, never touched by the storage manager)
  python3 -I -c "import sys,random; open(sys.argv[1],'wb').write(random.Random(9).randbytes(8<<20))" $W/vm.img
  put $(off FSCVM-selftest) $W/vm.img
  ;;
jfs)
  python3 -I $T/gptmake.py $IMG $TOTAL $SS "EFI system:esp:1:$ESPM" "FSCTEST-JFS:linux:$((ESPM+1)):32" \
     "Linux data:linux:$((ESPM+33)):16" > $W/layout
  mkfat $W/esp.img $ESPM EFI; espfill $W/esp.img; put $(off "EFI system") $W/esp.img
  python3 -I -c "import sys,random; open(sys.argv[1],'wb').write(random.Random(7).randbytes(16<<20))" $W/linux.img
  put $(off "Linux data") $W/linux.img
  ;;
rawonly|jfsonly)
  testpart=${KIND%only}
  python3 -I $T/gptmake.py $IMG 64 $SS "FSCTEST-${testpart^^}:linux:1:32" "Linux data:linux:33:16" > $W/layout
  python3 -I -c "import sys,random; open(sys.argv[1],'wb').write(random.Random(7).randbytes(16<<20))" $W/linux.img
  put $(off "Linux data") $W/linux.img
  ;;
rawfat)
  mkfat $IMG $FATM FSCTEST; hostfiles $IMG
  echo "WHOLE=0:$(( FATM << 20 ))" > $W/layout
  ;;
foreign)
  python3 -I $T/gptmake.py $IMG $TOTAL $SS "EFI system:esp:1:$ESPM" "Basic data:data:$((ESPM+1)):$FATM" \
     "Linux data:linux:$((ESPM+FATM+1)):16" > $W/layout
  mkfat $W/esp.img $ESPM EFI; espfill $W/esp.img; put $(off "EFI system") $W/esp.img
  mkfat $W/fat.img $FATM DATA; hostfiles $W/fat.img; put $(off "Basic data") $W/fat.img
  python3 -I -c "import sys,random; open(sys.argv[1],'wb').write(random.Random(7).randbytes(16<<20))" $W/linux.img
  put $(off "Linux data") $W/linux.img
  ;;
esac
# protected regions: everything except FSCTEST-* partitions; plus whole-image hash
: > $IMG.meta
while IFS== read name rest; do
  o=${rest%%:*}; s=${rest##*:}
  h=$(dd if=$IMG bs=1M skip=$((o>>20)) count=$((s>>20)) status=none | sha256sum | cut -c1-16)
  echo "$name $o $s $h" >> $IMG.meta
done < $W/layout
if [ $KIND != rawfat ]; then echo "GPTHEAD 0 1048576 $(head -c 1048576 $IMG | sha256sum | cut -c1-16)" >> $IMG.meta; fi
if [[ $KIND = rawonly || $KIND = jfsonly ]]; then
  echo "GPTTAIL $((63 << 20)) 1048576 $(tail -c 1048576 "$IMG" | sha256sum | cut -c1-16)" >> "$IMG.meta"
fi
cat $IMG.meta
