#!/usr/bin/env bash
# Stock F# runs os/env_memory.fs on the host against the real Launch and UserProcess modules.
set -euo pipefail
cd "$(dirname "$0")/.."
gen=$(tools/build/b path protocolgen)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
dotnet "$gen" --out "$work" lib/protocols/Environment.protocol.fs
cp lib/protocols/Wire.fs lib/protocols/Launch.fs os/user_process.fs os/env_memory.fs \
    scripts/test_env_memory.fsx "$work/"
dotnet fsi --define:HOST_TEST --exec "$work/test_env_memory.fsx"
