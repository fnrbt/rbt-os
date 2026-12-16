#!/bin/bash
# build + test the fakefch Core and publish the native model, in the private tree
set -e
T=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackAP/tree/fakefch
cd $T/Core/Tests
dotnet build -c Release -nodeReuse:false -v q -nologo 2>&1 | grep -E "error|warning FS|Warn" | grep -v "^$" | head -40 || true
dotnet bin/Release/net10.0/FakeFch.Core.Tests.dll
cd $T/Native
dotnet publish -c Release -r linux-x64 -nodeReuse:false -v q -nologo 2>&1 | grep -E "error|warning FS" | head -20 || true
ls -la bin/Release/net10.0/linux-x64/publish/libfakefch_model.so
