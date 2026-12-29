#!/usr/bin/env bash
# Usage: run.sh ELF_DIR
# Exercises the current rbt_dl.c against four already-built environment libraries.
set -euo pipefail
umask 077

fail() { printf 'loader/run.sh: %s\n' "$*" >&2; exit 1; }

[[ $# -eq 1 ]] || fail 'usage: run.sh ELF_DIR'
[[ -d $1 && -O $1 ]] || fail "not a directory owned by this user: $1"

here=$(CDPATH='' cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
elf=$(CDPATH='' cd -- "$1" && pwd -P)
mode=$(stat -c %a -- "$elf")
(( (8#$mode & 8#022) == 0 )) || fail "directory is writable by others: $elf"
for name in posix mem surface graphics; do
    file=$elf/librbtx_$name.so.1
    [[ -f $file && ! -L $file && -O $file ]] || fail "missing or unsuitable image: $file"
done

private=$(mktemp -d /srv/rbt/dev/env-library-loader.XXXXXXXXXX)
trap 'rm -rf -- "$private"' EXIT
export TMPDIR=$private # compiler and dotnet temporaries

cc -std=c11 -fPIC -shared -O2 -o "$private/loader.so" "$here/../../../user/libc/rbt_dl.c"
env -u LD_LIBRARY_PATH -u LD_PRELOAD \
    dotnet fsi --exec "$here/Loader.fsx" "$private/loader.so" "$elf"
