#!/usr/bin/env bash
# Optional: MEDIA_ELF=prebuilt.elf, BROWSER_MEDIA=.../browser/media,
# WORKDIR=... to retain the fw_cfg inputs, OS_EFI=... for the KVM proof.
set -euo pipefail
cd "$(dirname "$0")/.."
if [[ -z ${WORKDIR:-} ]]; then
    WORKDIR=$(mktemp -d)
    trap 'rm -rf "$WORKDIR"' EXIT
fi
mkdir -p "$WORKDIR"
export WORKDIR="$(realpath "$WORKDIR")" DOTNET_PROCESSOR_COUNT=${DOTNET_PROCESSOR_COUNT:-2}
if [[ -n ${MEDIA_ELF:-} ]]; then
    if [[ ! $MEDIA_ELF -ef $WORKDIR/decoder.elf ]]; then install -m755 "$MEDIA_ELF" "$WORKDIR/decoder.elf"; fi
else
    bash user/media/build.sh "${BROWSER_MEDIA:-../browser/media}" "$WORKDIR/decoder.elf"
fi
ffmpeg -y -loglevel error -f lavfi -i color=red:s=64x48 -frames:v 1 \
    -c:v libaom-av1 -threads 1 -cpu-used 8 -still-picture 1 "$WORKDIR/red.avif"
ffmpeg -y -loglevel error -f lavfi -i testsrc2=s=64x48:r=8 \
    -f lavfi -i sine=frequency=440:sample_rate=48000 -t 0.5 -c:v libx264 -threads 1 \
    -g 1 -pix_fmt yuv420p -c:a aac -movflags +faststart "$WORKDIR/movie.mp4"
timeout 15 python3 -I scripts/test_media_guest.py "$WORKDIR"
compiler=("${RBTC:-$(tools/build/b path rbtc)}")
if [[ ${compiler[0]} == *.dll ]]; then compiler=(dotnet "${compiler[0]}"); fi
"${compiler[@]}" --run --entry main ../rbt-compiler/stdlib/BitConverter.fs \
    user/media/Protocol.fs "$WORKDIR/Loader.fs" 2>&1 | tee "$WORKDIR/native.log"
grep -qx 'result 42' "$WORKDIR/native.log"
echo 'PASS: native decoder ELF, AVIF, H264/AAC, seek/reset, loader and response validation'
if [[ -n ${OS_EFI:-} ]]; then
    OS_KVM_WHERE=local OS_KVM_MEDIA="$WORKDIR" OS_KVM_HELLO='[MEDIA] PASS' bash scripts/os_kvm.sh
    grep -aF '[MEDIA] worker stopped pc=' "$WORKDIR/serial.log"
    grep -aF '[MEDIA] PASS' "$WORKDIR/serial.log"
fi
