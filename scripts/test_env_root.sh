#!/usr/bin/env bash
# Launch authority and its GuestInit peer over the generated Environment wire, on stock F# without rbt or the OS.
set -euo pipefail
cd "$(dirname "$0")/.."
gen=$(tools/build/b path protocolgen)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
contract=lib/protocols/Environment.protocol.fs
cp lib/protocols/{Wire,Launch,GuestInit}.fs scripts/test_env_root.fsx "$work/"
dotnet "$gen" --out "$work" "$contract"
dotnet "$gen" --check --out "$work" "$contract"
dotnet fsi --exec "$work/test_env_root.fsx"
