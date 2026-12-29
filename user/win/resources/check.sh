#!/usr/bin/env bash
# Host tests for NtResources.fs. All output goes to /var/tmp.
# transport.S is assembled and linked by its consumer, ../winspool/build.sh.
set -euo pipefail
cd "$(dirname "$0")"
work=$(mktemp -d /var/tmp/rbt-resources.XXXXXXXX)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work

dotnet fsi --define:HOST_TEST --exec NtResourcesTests.fsx
