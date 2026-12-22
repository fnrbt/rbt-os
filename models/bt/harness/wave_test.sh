#!/usr/bin/env bash
# Claimed wave test for fakebt (track BT), run from the repo root: the model
# unit tests (Core 5.3 Vol 3 Part H crypto via the Linux v7.0
# net/bluetooth/smp.c + selftest.c sample vectors; two controllers on one
# Air medium: inquiry, BR/EDR connect, LE advertise/scan/connect, data
# length).  Exit 0 iff every test passes.
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
cd "$ROOT"
tools/build/dn build models/bt/Tests/FakeBt.Tests.fsproj -nodeReuse:false -v q >/dev/null || { echo "fakebt: build failed"; exit 1; }
out=$(dotnet models/bt/Tests/bin/Debug/net10.0/FakeBt.Tests.dll); rc=$?
echo "$out" | grep -E '^FAIL' || true
echo "$out" | tail -n 1
[[ $rc -eq 0 ]] && echo "$out" | grep -q '^ALL PASS$'
