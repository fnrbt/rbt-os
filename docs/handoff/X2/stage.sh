#!/bin/bash
# Build the submission overlay (sources only) from the dev overlay.
set -e
T=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackX2
S=$T/stage; O=$T/ov
rm -rf "$S"; mkdir -p "$S/fakewifi/Mt7922/Core" "$S/fakewifi/Mt7922/harness" "$S/fakewifi/NativeMt7922"
cp "$O"/fakewifi/Mt7922/Core/*.fs "$O"/fakewifi/Mt7922/Core/*.fsproj "$S/fakewifi/Mt7922/Core/"
cp "$O"/fakewifi/Mt7922/harness/*.sh "$O"/fakewifi/Mt7922/harness/*.py "$S/fakewifi/Mt7922/harness/"
cp "$O"/fakewifi/NativeMt7922/Host.fs "$O"/fakewifi/NativeMt7922/Exports.fs "$O"/fakewifi/NativeMt7922/*.fsproj "$S/fakewifi/NativeMt7922/"
find "$S" -type f | sed "s|$S/||" | sort
