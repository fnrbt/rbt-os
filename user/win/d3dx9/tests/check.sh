#!/usr/bin/env bash
# Run an SDK consumer natively against the D3DX9 sources and the real Direct3D 9
# texture code, then link the same consumer against the library that build.sh makes.
# The DLL itself is only inspected, not run.
set -euo pipefail
[[ $# == 0 ]] || { echo 'usage: check.sh' >&2; exit 2; }
if [[ $(uname -s) != Linux || $(uname -m) != x86_64 ]]; then
    echo 'warning: D3DX9 consumer test NOT RUN: it needs native x86-64 Linux' >&2
    exit 77
fi
# RBTC overrides the F# compiler, as in build.sh of the other libraries.
rbtc=${RBTC:-}
if [[ $rbtc == */* && $rbtc != /* ]]; then rbtc=$PWD/$rbtc; fi
cd "$(dirname "$0")/.."
rbtc=${rbtc:-$PWD/../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}
export RBTC=$rbtc LC_ALL=C

shopt -s nullglob
modules=(*.fs) sources=(*.c)
[[ -f build.sh && ${#modules[@]} != 0 && ${#sources[@]} != 0 ]] ||
    { echo 'd3dx9: build.sh, *.fs or *.c is missing' >&2; exit 2; }

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global

sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
wincc=(clang --target=x86_64-w64-windows-gnu -std=gnu2x -Wall -Wextra -Werror -O2 -ffreestanding
       -fms-extensions -fwrapv -fno-stack-protector -fno-unwind-tables -fno-asynchronous-unwind-tables
       -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601
       -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" -I "$work")
link=(lld-link /machine:x64 /entry:TestMain /fixed /base:0x8000000000 /nodefaultlib /subsystem:windows /timestamp:0)

compression=../../../../rbt-gpu/src/Core/BlockCompression.fs
fsharp=("$rbtc" --shared --no-heap --target x86_64-windows --emit-obj)
dotnet fsi ../d3d9/texture-commands.fsx "$work/texture-commands.inc"
"${wincc[@]}" -c ../d3d9/textures.c -o "$work/textures.obj"
"${wincc[@]}" -c tests/consumer.c -o "$work/consumer.obj"
objects=()
for source in "${sources[@]}"; do
    "${wincc[@]}" -c "$source" -o "$work/library-${source%.c}.obj"
    objects+=("$work/library-${source%.c}.obj")
done

# All F# in one object, so that nothing the modules share is defined twice.
"${fsharp[@]}" -o "$work/all-fs.obj" "$compression" ../d3d9/Textures.fs "${modules[@]}"
"${link[@]}" /out:"$work/consumer.exe" "$work/consumer.obj" "$work/textures.obj" "$work/all-fs.obj" "${objects[@]}"
clang -std=gnu2x -Wall -Wextra -Werror -O2 ../d3d9/tests/texture-host.c -o "$work/host"

# The host is shared and names its own consumer. It has no trace to save here.
status=0
"$work/host" "$work/consumer.exe" "$work/trace" 2>"$work/errors" || status=$?
sed 's/^texture-consumer\.c:/consumer.c:/' "$work/errors" >&2
case $status in
    0) ;;
    1|2) exit "$status" ;; # The host explained these.
    *) echo "consumer.c: exited with status $status (139 is a memory fault)" >&2; exit "$status" ;;
esac

# --- the built library ----------------------------------------------------------

./build.sh "$work/built"
libraries=("$work"/built/d3dx9*.lib)
[[ ${#libraries[@]} == 1 ]] || { echo "build.sh made ${#libraries[@]} d3dx9*.lib files, not 1" >&2; exit 1; }
"${fsharp[@]}" -o "$work/textures-fs.obj" "$compression" ../d3d9/Textures.fs
"${link[@]}" /out:"$work/linked.exe" "$work/consumer.obj" "$work/textures.obj" "$work/textures-fs.obj" "${libraries[0]}"

sort >"$work/expected" <<'EOF'
D3DXCreateTextureFromFileA
D3DXCreateTextureFromFileInMemory
D3DXCreateTextureFromFileW
D3DXGetImageInfoFromFileInMemory
D3DXMatrixLookAtLH
D3DXMatrixMultiply
D3DXMatrixPerspectiveFovLH
D3DXMatrixRotationX
D3DXVec3Normalize
D3DXVec3TransformCoord
EOF
llvm-readobj --coff-imports "$work/linked.exe" >"$work/imports"
sed -n 's/^ *Symbol: \([^ ]*\).*/\1/p' "$work/imports" | sort >"$work/imported"
diff -u "$work/expected" "$work/imported" || { echo 'the consumer does not import exactly these functions' >&2; exit 1; }
dll=$(sed -n 's/^ *Name: //p' "$work/imports")
[[ -n $dll && -f $work/built/$dll ]] || { echo "build.sh did not make the imported DLL: $dll" >&2; exit 1; }
llvm-readobj --coff-exports "$work/built/$dll" | sed -n 's/^ *Name: //p' | sort >"$work/exported"
missing=$(comm -23 "$work/expected" "$work/exported")
[[ -z $missing ]] || { echo "$dll does not export:" $missing >&2; exit 1; }
echo "D3DX9 consumer passed, and links against $dll"
