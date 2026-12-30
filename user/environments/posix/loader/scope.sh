#!/usr/bin/env bash
# Gate the opt-in launcher's package file policy: production sources, host only.
# Proves file routing, not guest or kernel authority. Opens and runs no library.
# Usage: RBTC=/absolute/rbtc bash scope.sh /absolute/OUT
set -euo pipefail
umask 077
ulimit -c 0
export LC_ALL=C DOTNET_CLI_TELEMETRY_OPTOUT=1
unset LD_LIBRARY_PATH LD_PRELOAD LD_AUDIT LD_RUN_PATH LIBRARY_PATH CPATH C_INCLUDE_PATH

die() { printf 'posix-package: %s\n' "$*" >&2; exit 1; }

[[ $# == 1 && $1 == /* ]] || die 'usage: RBTC=/absolute/rbtc bash scope.sh /absolute/OUT'
[[ ${RBTC-} == /* && -f $RBTC && -x $RBTC ]] || die 'RBTC must name an absolute executable'
export RBTC
[[ $(uname -sm) == 'Linux x86_64' ]] || die 'requires x86-64 Linux'
out=${1%/}
here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
libc=$here/../../../libc
pal=$here/../../../dotnet-pal

[[ -d $out && ! -L $out && -O $out ]] || die "not a directory we own: $out"
[[ $(stat -c %a -- "$out") == 700 ]] || die "mode must be 0700: $out"

# A regular file of ours, not a symlink, that nobody else can write.
trusted() {
  local mode
  [[ -f $1 && ! -L $1 && -O $1 && -r $1 ]] || die "not a regular file we own: $1"
  mode=$(stat -c %a -- "$1")
  (( (8#$mode & 8#022) == 0 )) || die "unsafe mode $mode: $1"
}
image=$out/librbt_posix.so.1
trusted "$image"

tmp=$(mktemp -d /srv/rbt/dev/rbt-posix-package.XXXXXXXX)
trap 'rm -rf -- "$tmp"' EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
export TMPDIR=$tmp

bash "$here/build.sh" "$tmp" --scope
trusted "$tmp/scope.o"

# Nothing else may escape: the sources also define dlopen, __tls_get_addr, etc.
exports=(
  rbt_musl_dl_reset
  rbt_musl_dl_using_shared_libc
  rbt_pal_pkg_adapter_init
  rbt_pal_pkg_adapter_register
  rbt_posix_destroy
  rbt_posix_open
  rbt_posix_prepare_package
)
{
  printf '{\n  global:\n'
  printf '    %s;\n' "${exports[@]}"
  printf '  local: *;\n};\n'
} >"$tmp/package.map"

# Unmodified production sources, with no mock or libc-errno defines.
cc -O2 -std=c11 -fPIC -ffunction-sections -fdata-sections -shared -pthread \
  -Wl,-z,defs,-z,noexecstack,--gc-sections "-Wl,--version-script=$tmp/package.map" \
  "$libc"/rbt_{dl,dl_pal,musl_dl,posix,posix_pal_adapter}.c "$pal/rbt_pal.c" \
  "$tmp/scope.o" -o "$tmp/package.so"

actual=$(nm -D --defined-only "$tmp/package.so" | awk '{ print $NF }' | sort)
[[ $actual == "$(printf '%s\n' "${exports[@]}" | sort)" ]] ||
  die "unexpected dynamic exports: ${actual//$'\n'/ }"

dotnet fsi --exec "$here/Package.fsx" "$tmp/package.so" "$image"
