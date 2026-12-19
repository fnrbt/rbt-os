#!/bin/sh
set -eu
here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
cache=${HIVE_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/fsc-reactos-cmlib}
case "$cache" in /*) ;; *) echo 'HIVE_CACHE must be absolute' >&2; exit 1;; esac
umask 077
mkdir -p "$cache"
work=$(mktemp -d "$cache/run.XXXXXXXX")
trap 'rm -rf "$work"' EXIT HUP INT TERM
"$here/build.sh" "$work" host
"$work/hive-test" "$work/private-a" "$work/private-b"
