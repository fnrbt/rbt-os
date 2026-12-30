#!/usr/bin/env bash
# Usage: bash test.sh OUT
# Calls the published POSIX image in OUT against a real Vfs/1 service.
set -euo pipefail

[[ $# == 1 && $1 == /* && -d $1 ]] || { echo 'usage: bash test.sh OUT (absolute directory)' >&2; exit 1; }
here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
# FS3370 is only informational: os/cap_rpc.fs uses the older ref-cell operators.
exec timeout --kill-after=10 300 \
  dotnet fsi --nologo --nowarn:3370 -d:HOST_TEST -d:CAPRPC_HOST --exec "$here/Caller.fsx" "$1"
