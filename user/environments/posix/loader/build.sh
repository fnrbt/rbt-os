#!/usr/bin/env bash
# Builds the opt-in POSIX root launcher object. Never links or selects it.
#   RBTC=/abs/rbtc bash build.sh /abs/private/out          guest object
#   RBTC=/abs/rbtc bash build.sh /abs/private/out --host   host validation object
#   RBTC=/abs/rbtc bash build.sh /abs/private/out --scope  test-only package binder
set -euo pipefail
export LC_ALL=C
umask 077

die() { printf 'build.sh: %s\n' "$*" >&2; exit 1; }

(( $# == 1 || $# == 2 )) || die 'usage: RBTC=/abs/rbtc bash build.sh /abs/out [--host|--scope]'
out=$1
defines=(--define RBT_PACKAGE --define RBT_GUEST)
object=rbt_posix_dynamic_start.o
if (( $# == 2 )); then
    case $2 in
        --host)
            defines=()
            object=activation.o
            ;;
        --scope)
            defines=(--define RBT_PACKAGE --define RBT_SCOPE)
            object=scope.o
            ;;
        *) die "unknown option: $2" ;;
    esac
fi

RBTC=${RBTC:-}
[[ $RBTC == /* && -f $RBTC && -x $RBTC ]] || die 'RBTC must be an absolute path to an executable'
[[ $out == /* && -d $out && -O $out ]] || die 'output must be an existing absolute directory you own'
# Do not write through a link into some other file.
[[ ! -L $out/$object ]] || die "refusing symlink output: $out/$object"
[[ ! -e $out/$object || -f $out/$object ]] || die "output is not a regular file: $out/$object"

here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
private=$(mktemp -d /srv/rbt/dev/rbt-posix-loader.XXXXXXXX)
trap 'rm -rf -- "$private"' EXIT
export TMPDIR=$private

# Fixed trusted names: F# function, then ASCII text (NUL-terminated on emit).
names=(
    'bindHeap rbt_bind_heap'
    'envStart rbt_env_start'
    'envPages rbt_env_pages'
    'envSeal  rbt_env_seal'
    'packageDir /pkg'
    'rootName librbt_posix.so.1' # bare: a custom loader dir rejects paths
)

# --no-heap has no string data, so each name becomes little-endian word stores.
emit_name() {
    local fn=$1 text=$2 i j ch byte word
    [[ $text =~ ^[A-Za-z0-9_./-]+$ ]] || die "unsupported name: $text"
    printf '\nlet %s (scratch: int64) : int64 = // %s\n' "$fn" "$text"
    # <= length: always covers the terminating NUL.
    for (( i = 0; i <= ${#text}; i += 8 )); do
        word=
        for (( j = 7; j >= 0; j-- )); do
            ch=${text:i+j:1}
            byte=00
            if [[ -n $ch ]]; then printf -v byte '%02X' "'$ch"; fi
            word+=$byte
        done
        printf '    ptrWrite64 (scratch + %dL) 0x%sL\n' "$i" "$word"
    done
    printf '    scratch\n'
}

{
    cat <<'EOF'
module Names

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_write64")>]
let ptrWrite64 (address: int64) (value: int64) : unit = failwith "intrinsic"
EOF
    for entry in "${names[@]}"; do
        read -r fn text <<<"$entry"
        emit_name "$fn" "$text"
    done
} >"$private/Names.fs"

"$RBTC" --shared --no-heap --emit-obj --target x86_64-linux \
    "${defines[@]}" -o "$out/$object" "$private/Names.fs" "$here/DynamicRoot.fs"
