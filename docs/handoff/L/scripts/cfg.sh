#!/usr/bin/env bash
# usage: cfg.sh NAME EFI   (env: MACHINE SMP MEMORY USB STOLEN_MB TIMEOUT ...)
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackL
export TMPDIR=$S/tmp; unset DISPLAY
W=/home/dave/Dev/fsc/fakegpu/runs/L-$1; mkdir -p $W; rm -rf $W/dma $W/frames; mkdir -p $W/dma
cp "$2" $W/fsc-fakegpu-vfio-BOOTX64.EFI
WORKDIR=$W SKIP_BUILD=1 BACKEND_MODE=inqemu SEED_STATE=/home/dave/Dev/fsc/fakegpu/harness/reference/seed_gop_1024x768.json \
  TRACE=0 DMA_SNAPSHOT_DIR=$W/dma FRAME_DUMP_DIR=$W/frames STOLEN_MB=${STOLEN_MB:-64} TIMEOUT=${TIMEOUT:-60} bash $S/runhw.sh > $W/run.out 2>&1
sed 's/\x1b\[[0-9;]*[a-zA-Z]//g' $W/fsc-fakegpu-vfio-qemu.log | tr -d '\r' > $W/serial.txt
echo "== $1: $(grep -a -c . $W/serial.txt) lines; $(grep -a 'qemu rc' $W/run.out)"
grep -a "takeover OK\|log mirrored\|EXC\|OVERFLOW\|SMP\] \|Ready\|Hello\|XHCI\] Found\|XHCI\] Not\|USB\] \|PAGE\]\|BOOT\] rsp\|GPU\] \|GPU-INTEL\] Bound" $W/serial.txt | cut -c1-160 | head -30; grep -a "scanout finish\|\] PASS\|\] FAIL" $W/run.out | cut -c1-200
