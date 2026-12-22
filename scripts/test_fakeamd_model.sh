#!/usr/bin/env bash
# fakeamd model self-test (no VM, ~seconds): the init-time contracts amdgpu
# relies on (NBIO identity, SMU10 mailbox, PSP10 ring + TMR loads, SDMA and CP
# ring tests through doorbells, GMC invalidation), for raven and picasso,
# with zero HWLINT.  The Linux boot (models/amd/multi/vega) is the authority.
set -euo pipefail
cd "$(dirname "$0")/.."
out=$(tools/build/dn run -c Release --project models/amd/Tests/FakeAmd.Tests.fsproj 2>&1) || { echo "$out" | tail -n 40; exit 1; }
echo "$out" | grep -v '^\[b ' | tail -n 6
echo "$out" | grep -q '^fakeamd self-test: PASS$'
