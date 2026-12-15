#!/usr/bin/env bash
# Build + publish the MT7922 model .so from the overlay.
set -e
cd /home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackX2/ov/fakewifi/NativeMt7922
/home/dave/Dev/fsc/tools/build/dn publish FakeWifi.Mt7922.Native.fsproj -c Release -r linux-x64 -o out -nodeReuse:false 2>&1 | grep -E ' error |warning FS' | sort -u | head -40
rm -f out/*.dbg
ls -la out/libfakewifi_mt7922.so
