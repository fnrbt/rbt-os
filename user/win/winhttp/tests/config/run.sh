#!/usr/bin/env bash
# Build and run the WebConfig tests with all outputs outside the source tree.
set -euo pipefail
cd "$(dirname "$0")"
out=${OUT:-/var/tmp/ntweb/config}
mkdir -p "$out"
dotnet run --project ConfigTests.fsproj --artifacts-path "$out"
