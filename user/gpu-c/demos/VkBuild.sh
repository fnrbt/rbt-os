#!/usr/bin/env bash
# Build the opt-in x86_64 F# Vulkan clients as relocatable objects.
#
#   RBTC=/absolute/path/to/rbtc [VK_CAPTURE=1 | RBT_WINDOW=1] bash VkBuild.sh OUT
#
# Clients are headless by default. RBT_WINDOW=1 also presents each verified frame, so
# those objects need rbt_window_present_vk_image at link time; output names are unchanged.
#
# Reads   OUT/triangle.vert.spv and OUT/triangle.frag.spv (from VkShader).
# Writes  OUT/vk_3d_demo.o and OUT/vkcube.o, entry rbt_demo_main; or, with
#         VK_CAPTURE=1, OUT/{vk_3d_demo,vkcube}.capture.o, entry rbt_demo_capture.
#
# VkAssets.py packs each demo's inputs, including the cube's 80 precomputed MVP
# matrices, so the clients need no runtime math library.
set -euo pipefail
export LC_ALL=C

die() { printf 'VkBuild: %s\n' "$*" >&2; exit 1; }

[[ $# -eq 1 ]] || die "usage: RBTC=/absolute/path [VK_CAPTURE=1 | RBT_WINDOW=1] bash VkBuild.sh OUT"
[[ ${RBTC:-} == /* && -f $RBTC && -x $RBTC ]] || die "RBTC must be an absolute path to an executable"
[[ -d $1 ]] || die "no such directory: $1"
out=$(cd -- "$1" && pwd -P)
here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)

case ${VK_CAPTURE:-0} in
    0) entry=rbt_demo_main;    suffix=.o;         mode=() ;;
    1) entry=rbt_demo_capture; suffix=.capture.o; mode=(--define VK_CAPTURE) ;;
    *) die "VK_CAPTURE must be 0 or 1" ;;
esac

case ${RBT_WINDOW:-0} in
    0) ;;
    1) [[ ${VK_CAPTURE:-0} == 0 ]] || die "VK_CAPTURE=1 and RBT_WINDOW=1 are mutually exclusive"
       mode+=(--define RBT_WINDOW) ;;
    *) die "RBT_WINDOW must be 0 or 1" ;;
esac

sources=()
for name in VkAbi VkDevice VkPipeline VkDemo; do
    [[ -f $here/$name.fs ]] || die "missing source: $here/$name.fs"
    sources+=("$here/$name.fs")
done

work=
trap '[[ -z $work ]] || rm -rf -- "$work"' EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM
work=$(mktemp -d -- "$out/.vkbuild.XXXXXX")

# verify OBJECT: ET_REL, entry exported, blob local/read-only/aligned, no other global data.
verify() {
    local object=$1 header symbols sections index
    header=$(readelf -hW -- "$object")
    symbols=$(readelf -sW -- "$object")
    sections=$(readelf -SW -- "$object" | sed 's/\[ */[/')

    grep -Eq '^ *Type: +REL ' <<<"$header" || die "$object: not ET_REL"
    grep -Eq '^ *Machine: .*X86-64' <<<"$header" || die "$object: not x86-64"

    # Symbol columns: Num Value Size Type Bind Vis Ndx Name
    index=$(awk -v entry="$entry" '
        $1 !~ /^[0-9]+:$/ { next }
        $8 == "rbt_vk_assets" {
            assets++; section = $7
            if ($5 != "LOCAL" || $7 !~ /^[0-9]+$/ || $2 !~ /[08]$/) bad = bad " " $8
            next
        }
        $5 == "LOCAL" || $7 == "UND" { next }
        $8 == entry { entries++; next }
        $4 != "FUNC" { bad = bad " " $8 }
        END {
            if (assets != 1) bad = bad " (rbt_vk_assets count " assets + 0 ")"
            if (entries != 1) bad = bad " (" entry " count " entries + 0 ")"
            if (bad != "") { print "bad symbols:" bad > "/dev/stderr"; exit 1 }
            print section
        }' <<<"$symbols") || die "$object: symbol check failed"

    # Section columns, from the right: Flg Lk Inf Al
    awk -v want="[$index]" '
        $1 == want { found = 1; flags = $(NF - 3); align = $NF }
        END { exit !(found && flags ~ /A/ && flags !~ /[WX]/ && align >= 8 && align % 8 == 0) }
    ' <<<"$sections" || die "$object: asset section is not read-only and 8-byte aligned"

    if ! grep -Fq '.note.GNU-stack' <<<"$sections"; then
        printf 'VkBuild: warning: %s has no .note.GNU-stack; link with -z noexecstack\n' "$object" >&2
    elif awk '$2 == ".note.GNU-stack" && $(NF - 3) ~ /X/ { x = 1 } END { exit !x }' <<<"$sections"; then
        die "$object: requests an executable stack"
    fi
}

# build NAME ASSET_KIND [RBTC_FLAG...]; fixed relative names keep temp paths out of objects.
build() {
    local name=$1 kind=$2 inputs=()
    shift 2
    [[ $kind != triangle ]] || inputs=("$out/triangle.vert.spv" "$out/triangle.frag.spv")
    mkdir -- "$work/$name"
    cd -- "$work/$name"

    python3 -I -B "$here/VkAssets.py" "$kind" ${inputs[@]+"${inputs[@]}"} assets.bin
    "$RBTC" --shared --no-heap --emit-obj --target x86_64-linux \
        "$@" ${mode[@]+"${mode[@]}"} -o client.o "${sources[@]}"

    objcopy -I binary -O elf64-x86-64 -B i386:x86-64 \
        --rename-section .data=.rodata,alloc,load,readonly,data,contents \
        --redefine-sym _binary_assets_bin_start=rbt_vk_assets \
        assets.bin blob.o
    # A separate pass, so .rodata is unambiguously the section's name.
    objcopy --set-section-alignment .rodata=8 blob.o assets.o

    ld -m elf_x86_64 -r -z noexecstack -o linked.o client.o assets.o
    objcopy --localize-symbol=rbt_vk_assets \
        --localize-symbol=_binary_assets_bin_end \
        --localize-symbol=_binary_assets_bin_size \
        linked.o final.o
    verify final.o
}

build vk_3d_demo triangle
build vkcube cube --define CUBE

# Publish only after both objects were built and verified.
for name in vk_3d_demo vkcube; do
    mv -f -- "$work/$name/final.o" "$out/$name$suffix"
done
