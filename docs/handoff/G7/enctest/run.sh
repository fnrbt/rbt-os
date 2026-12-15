#!/bin/bash
# run.sh NAME args... : encode, decode with ffmpeg (strict), compare to recon
T=$(dirname $0); n=$1; shift
d=$T/r/$n; rm -rf $d; mkdir -p $d
$T/out/enctest $d "$@" > $d/enc.log 2>&1 || { echo "$n ENCFAIL"; tail -3 $d/enc.log; exit 1; }
ffmpeg -v error -xerror -err_detect explode -i $d/out.h264 -f rawvideo -pix_fmt yuv420p $d/dec.yuv 2> $d/dec.log
rc=$?
if cmp -s $d/dec.yuv $d/rec.yuv; then m=EXACT; else m="MISMATCH $(cmp $d/dec.yuv $d/rec.yuv 2>&1 | head -1)"; fi
ps=$(ffmpeg -v error -f rawvideo -pix_fmt yuv420p -s $1x$2 -i $d/src.yuv -f rawvideo -pix_fmt yuv420p -s $1x$2 -i $d/dec.yuv -lavfi psnr -f null - 2>&1; ffmpeg -f rawvideo -pix_fmt yuv420p -s $1x$2 -i $d/src.yuv -f rawvideo -pix_fmt yuv420p -s $1x$2 -i $d/dec.yuv -lavfi psnr -f null - 2>&1 | grep -o "average:[0-9.inf]*")
echo "$n decrc=$rc $m bytes=$(stat -c %s $d/out.h264) $(echo $ps | grep -o 'average:[0-9.inf]*')"
[ -s $d/dec.log ] && head -3 $d/dec.log; true
