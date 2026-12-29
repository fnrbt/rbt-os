#!/bin/sh
# Host test of the virgl-check predicates, under app's shell settings.
set -uf
IFS='
'
case $0 in */*) dir=${0%/*} ;; *) dir=. ;; esac
. "$dir/virgl-check" || exit 1

failed=0
bad() {
    printf 'FAIL %s\n' "$1" >&2
    failed=1
}

good_renderer() { virgl_renderer "$1" || bad "rejected renderer: $1"; }
bad_renderer() { ! virgl_renderer "$1" || bad "accepted renderer: $1"; }

# The remaining arguments of both are gfxinfo lines for pid 1234.
app=com.android.calculator2
good_frames() {
    want=$1
    shift
    got=$(printf '%s\n' "$@" | virgl_frames 1234 $app) && [ "$got" = "$want" ] ||
        bad "frames: want $want, got '$got'"
}
bad_frames() {
    name=$1
    shift
    if got=$(printf '%s\n' "$@" | virgl_frames 1234 $app) || [ -n "$got" ]; then
        bad "frames: accepted $name, got '$got'"
    fi
}

es='OpenGL ES 3.2 Mesa 26.0.8'
good_renderer 'GLES: Mesa, virgl, OpenGL ES 3.0 Mesa 26.0.8'
good_renderer "GLES: Mesa, virgl (Mesa Intel(R) UHD Graphics 770 (ADL-S GT1)), $es"
good_renderer "GLES: Mesa, virgl (AMD Radeon RX 6800 (radeonsi, navi21, LLVM 19.1.1)), $es"
good_renderer 'GLES: Mesa, virgl, OpenGL ES 2.0 Mesa 25.3.1'
good_renderer 'GLES: Mesa, virgl, OpenGL ES 3.1 Mesa 26.1.0-devel (git-0a1b2c3d4e)'

for name in llvmpipe LLVMPIPE softpipe swrast SwiftShader ANGLE lavapipe Software zink; do
    bad_renderer "GLES: Mesa, virgl ($name (host)), $es"
    bad_renderer "GLES: Mesa, $name, $es"
done
bad_renderer ''
bad_renderer 'GLES: '
bad_renderer 'GLES: Google Inc., Google SwiftShader, OpenGL ES 3.0 SwiftShader 4.1.0.7'
bad_renderer "GLES: Mesa, virgl, $es
GLES: Mesa, virgl, $es"
bad_renderer "GLES: Mesa, virgl, $es
"
bad_renderer "GLES: Mesa, virgl (), $es"
bad_renderer "GLES: Mesa, virgl ( ), $es"
bad_renderer "GLES: Mesa, virglrenderer, $es"
bad_renderer "GLES: Mesa, virgl, other, $es"
bad_renderer "GLES: Mesa, virgl (host), other (x), $es"
bad_renderer "GLES: Intel, virgl, $es"
bad_renderer "GLES: Mesa, Mesa Intel(R) UHD Graphics 770, $es"
bad_renderer "x GLES: Mesa, virgl, $es"
bad_renderer "GLES: Mesa, virgl, $es extra"
bad_renderer 'GLES: Mesa, virgl, OpenGL ES 3.2'
bad_renderer 'GLES: Mesa, virgl, OpenGL ES 1.1 Mesa 26.0.8'
bad_renderer 'GLES: Mesa, virgl, 4.6 (Compatibility Profile) Mesa 26.0.8'

header="** Graphics info for pid 1234 [$app] **"
gl='Pipeline=Skia (OpenGL)'
total='Total frames rendered:'
good_frames 7 "$header" "$total 7" "$gl"
good_frames 7 "$header" "$total 7" "$gl" "$total 5"
good_frames 3 "$header" "$total 0" "$gl" "$total 3"
good_frames 999999999 "$header" "$total 999999999" "$gl"

bad_frames 'empty input' ''
bad_frames 'missing header' "$total 7" "$gl"
bad_frames 'missing pipeline' "$header" "$total 7"
bad_frames 'missing count' "$header" "$gl"
bad_frames 'wrong pid' "** Graphics info for pid 12345 [$app] **" "$total 7" "$gl"
bad_frames 'wrong package' "** Graphics info for pid 1234 [$app.other] **" "$total 7" "$gl"
bad_frames 'repeated header' "$header" "$total 7" "$gl" "$header"
bad_frames 'stale second process' "$header" "$total 7" "$gl" \
    "** Graphics info for pid 1200 [$app] **" "$total 9" "$gl"
bad_frames 'count before header' "$total 7" "$header" "$gl"
bad_frames 'Vulkan pipeline' "$header" "$total 7" 'Pipeline=Skia (Vulkan)'
bad_frames 'mixed pipelines' "$header" "$total 7" "$gl" 'Pipeline=Skia (Vulkan)'
bad_frames 'unrelated line' "$header" "$total 7" "$gl" 'Janky frames: 0'
bad_frames 'zero count' "$header" "$total 0" "$gl" "$total 0"
for count in '' ' ' -1 +1 07 0x7 7.5 '7 ' '7 8' seven '*' 1000000000 4294967296 99999999999999999999; do
    bad_frames "count '$count'" "$header" "$total $count" "$gl"
    bad_frames "count '$count' after a valid one" "$header" "$total 7" "$gl" "$total $count"
done

# The expected identity itself must be well formed.
for pid in '' 0 12x '*'; do
    ! printf '%s\n' "** Graphics info for pid $pid [$app] **" "$total 7" "$gl" |
        virgl_frames "$pid" $app > /dev/null || bad "accepted pid '$pid'"
done
! printf '%s\n' '** Graphics info for pid 1234 [] **' "$total 7" "$gl" |
    virgl_frames 1234 '' > /dev/null || bad 'accepted an empty package'

[ $failed = 0 ] || exit 1
echo 'virgl-check: ok'
