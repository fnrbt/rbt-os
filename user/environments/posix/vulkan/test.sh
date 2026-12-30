#!/usr/bin/env bash
# Differential proof: one unmodified Python Vulkan consumer, native vs RBT.
# usage: test.sh OUT   (OUT already holds librbt_posix.so.1, libvulkan.so.1 and
# the triangle.{vert,frag}.spv fixtures written by shader/prepare.sh)
# RBT_VK_WHEELS may name a directory holding the pinned wheels.
set -euo pipefail

[[ $# == 1 ]] || { echo "usage: test.sh OUT" >&2; exit 2; }
here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
OUT=$(realpath -e -- "$1")

for library in librbt_posix.so.1 libvulkan.so.1; do
    [[ -f $OUT/$library ]] || { echo "missing $OUT/$library" >&2; exit 1; }
done
for fixture in triangle.vert.spv triangle.frag.spv; do
    [[ -f $OUT/$fixture && -s $OUT/$fixture ]] ||
        { echo "missing or empty $OUT/$fixture; run shader/prepare.sh first" >&2; exit 1; }
done
python3 -c 'import sys; sys.exit(sys.version_info[:2] != (3, 12))' ||
    { echo "Python 3.12 is required by the pinned cffi wheel" >&2; exit 1; }

work=$(mktemp -d "$OUT/vulkan-wheels.XXXXXX")
trap 'rm -rf -- "$work"' EXIT
rm -f -- "$OUT"/{native,rbt}{,-depth}.bgra

base=https://files.pythonhosted.org/packages
wheels=(
    "$base/f7/e5/7b28a123d33fc9c3d55383628fc38322c890a97dfa2c538a7638cd71d57f/vulkan-1.3.275.1-py3-none-any.whl"
    e1e0ddf57d3a7d19f79ebf1e192b20dbd378172b027cad4f495d961b51409586
    "$base/b2/d5/da47df7004cb17e4955df6a43d14b3b4ae77737dff8bf7f8f333196717bf/cffi-1.17.1-cp312-cp312-manylinux_2_17_x86_64.manylinux2014_x86_64.whl"
    b62ce867176a75d03a665bad002af8e6d54644fad99a3c70905c543130e39d93
    "$base/b6/ae/315bbeee126a769cbde43cf4908acb4b40408d8bf8bbf334dd7368d8dadf/pycparser-3.12-py3-none-any.whl"
    a076f3f489b39b43ed13563a1dafe42447445bec2e294154ec5c57fcdda4c85e
)

mkdir -- "$work/download"
modules=
for ((i = 0; i < ${#wheels[@]}; i += 2)); do
    url=${wheels[i]}
    name=${url##*/}
    wheel=$work/download/$name
    if [[ -n ${RBT_VK_WHEELS:-} ]]; then
        cp -- "$RBT_VK_WHEELS/$name" "$wheel"
    else
        curl -fsSL --proto '=https' --retry 3 -o "$wheel" "$url"
    fi
    printf '%s  %s\n' "${wheels[i + 1]}" "$wheel" | sha256sum --check --quiet -
    unzip -q "$wheel" -d "$work/$i"
    modules+=${modules:+:}$work/$i
done

export PYTHONPATH=$modules
export VK_DRIVER_FILES=${VK_DRIVER_FILES:-/usr/share/vulkan/icd.d/intel_icd.json}
for name in "${!LD_@}"; do unset "$name"; done

timeout 300 python3 -B "$here/probe.py" "$OUT" native
LD_LIBRARY_PATH=$OUT timeout 300 python3 -B "$here/probe.py" "$OUT" rbt

for suffix in "" -depth; do
    for mode in native rbt; do
        image=$OUT/$mode$suffix.bgra
        [[ -f $image && -s $image ]] ||
            { echo "missing or empty $image" >&2; exit 1; }
    done
    sha256sum -- "$OUT/native$suffix.bgra" "$OUT/rbt$suffix.bgra"
    cmp -- "$OUT/native$suffix.bgra" "$OUT/rbt$suffix.bgra"
done
echo "PASS: native and RBT color and depth pixels are identical"
