#!/usr/bin/env bash
# The Device broker's own decisions over the generated Device wire, on stock F# without rbt or the OS.
set -euo pipefail
cd "$(dirname "$0")/.."
gen=$(tools/build/b path protocolgen)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
contract=lib/protocols/Device.protocol.fs
cp lib/protocols/Wire.fs drivers/pci/device_grant.fs scripts/test_device_grant.fsx "$work/"
dotnet "$gen" --out "$work" "$contract"
dotnet "$gen" --check --out "$work" "$contract"
dotnet fsi --define:HOST_TEST --exec "$work/test_device_grant.fsx"
