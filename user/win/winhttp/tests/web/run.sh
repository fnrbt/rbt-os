#!/usr/bin/env bash
# Build winhttp.dll, a PE application that uses it, and the broker with WebGrant.fs. Then test the
# provider directly, and the application against it. Everything is on loopback; outputs are outside
# the source tree. Needs clang, lld, llvm, zig and dotnet on PATH.
set -euo pipefail
cd "$(dirname "$0")"
out=${OUT:-/var/tmp/ntweb/web}
mkdir -p "$out"
sdk=$(zig env | python3 -I -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
# The .NET build shares nothing with the others.
dotnet build Tests.fsproj -c Release --artifacts-path "$out/net" -v q -nologo > "$out/dotnet.log" 2>&1 & build=$!
trap 'wait' EXIT
bash ../../build.sh "$out"
clang --target=x86_64-w64-windows-gnu -std=c23 -O2 -ffreestanding -fno-builtin -fno-stack-protector \
    -mno-stack-arg-probe -Wall -Wextra -Werror -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
    -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" -c consumer.c -o "$out/consumer.obj"
printf 'LIBRARY kernel32.dll\nEXPORTS\n%s\n' "$(printf '    %s\n' CloseHandle CreateThread GetCommandLineW \
    GetLastError GetTickCount SetLastError Sleep WaitForSingleObject)" > "$out/kernel32.def"
llvm-dlltool -m i386:x86-64 -D kernel32.dll -d "$out/kernel32.def" -l "$out/kernel32.lib"
lld-link /machine:x64 /subsystem:console /nodefaultlib /dynamicbase /nxcompat /timestamp:0 /entry:EntryPoint \
    /out:"$out/consumer.exe" "$out/consumer.obj" "$out/winhttp.lib" "$out/kernel32.lib"
clang -std=gnu2x -O2 -pthread -Wall -Wextra -Werror host.c -o "$out/host"
wait "$build" || { cat "$out/dotnet.log" >&2; exit 1; }
timeout -s KILL 100 dotnet "$out/net/bin/Tests/release/Tests.dll" "$out/host" "$out/winhttp.dll" "$out/consumer.exe"
