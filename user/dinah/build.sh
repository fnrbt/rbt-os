#!/bin/sh
set -eu
[ "$#" = 1 ] || { echo 'usage: build.sh OUTDIR' >&2; exit 2; }
here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
mkdir -p -- "$1"
out=$(CDPATH='' cd -- "$1" && pwd)
dinah=${DINAH:-"$here/../../../dinah/dinah"}
case $dinah in /*) ;; */*) dinah=$PWD/$dinah ;; esac
# The compiler creates new files exclusively. Publish only completed images.
stage=$(mktemp -d "$out/.dinah.XXXXXX")
trap 'rm -rf -- "$stage"' EXIT
cd "$here"
"$dinah" native-vm --target rbt-os "$stage/dinah.elf"
"$dinah" native-unit --target rbt-os counters.dinah "$stage/counters.dnu"
"$dinah" native-unit --target rbt-os environment.dinah "$stage/environment.dnu"
bash ../boxes/build.sh "$stage/blend.rbx" ../../../rbt-renderer/PixelRaster.fs ../boxes/Blend.fs
mv -f -- "$stage/dinah.elf" "$stage/counters.dnu" "$stage/environment.dnu" "$stage/blend.rbx" "$out/"
