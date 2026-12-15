#!/usr/bin/env bash
# usage: matrix.sh EFI NAME...   -- run named configs in parallel, each in runs/m-NAME, then verify
V=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackV
EFI=$1; shift
cd $V
img() { # kind ss -> cached base image path (ESP holds EFI)
  local f=$V/img/$1-$2.img
  if [ ! -f $f ] || [ $f -ot $EFI ]; then tools/mkimg.sh $f $2 $1 $EFI >/dev/null; fi
  echo $f
}
one() {
  local n=$1 R=$V/runs/m-$1; rm -rf $R; mkdir -p $R
  local kind=full ss=512 env=() disk=nvme
  case $n in
    q35-nvme)      ;;
    q35-nvme-smp4|q35-nvme-smp4-[0-9]) env=(SMP=4 EXTRA="-d cpu_reset,guest_errors -D $R/qlog.txt") ;;
    pc-nvme)       env=(MACH=pc) ;;
    pc-nvme-smp4)  env=(MACH=pc SMP=4) ;;
    q35-nvme-4kn)  ss=4096 ;;
    q35-ahci|q35-ahci[0-9]) disk=ahci ;;
    q35-ahci-smp4) disk=ahci; env=(SMP=4 HOLE64=0) ;;
    pc-ahci)       disk=ahci; env=(MACH=pc) ;;
    q35-rawfat)    kind=rawfat ;;
    q35-foreign)   kind=foreign ;;
    q35-jfs)       kind=jfs ;;
    q35-nvme-fault) env=(SMP=4 EXTRA="-fw_cfg name=opt/fsc/stor_fault,string=1") ;;
    q35-ahci-fault) disk=ahci; env=(SMP=4 HOLE64=0 EXTRA="-fw_cfg name=opt/fsc/stor_fault,string=1") ;;
    boot-nvme)     env=(BOOT=nvme) ;;
    boot-ahci)     disk=ahci; env=(BOOT=ahci) ;;
    *) echo "unknown $n"; return ;;
  esac
  local base=$(img $kind $ss)
  cp --sparse=always $base $R/d.img; cp $base.meta $R/d.img.meta; ln -s $base.parts $R/d.img.parts
  local o=""
  [ $ss = 4096 ] && o=":logical_block_size=4096,physical_block_size=4096"
  if [ $disk = nvme ]; then env+=("NVME=$R/d.img$o"); else env+=("AHCI=$R/d.img"); fi
  env "${env[@]}" ./run.sh $EFI $R 400 > $R/run.log 2>&1
  python3 -I tools/verify.py $R/d.img $R/serial.txt $EFI > $R/verify.txt 2>&1
  echo "$n: $(tail -1 $R/verify.txt) | $(grep -a -E '\[STOR\] self-test' $R/serial.txt | tr -d '\n')"
}
# build the base images serially first
for n in "$@"; do
  case $n in q35-nvme-4kn) img full 4096 ;; q35-rawfat) img rawfat 512 ;; q35-foreign) img foreign 512 ;;
             q35-jfs) img jfs 512 ;; *) img full 512 ;; esac >/dev/null
done
for n in "$@"; do one $n & done
wait
