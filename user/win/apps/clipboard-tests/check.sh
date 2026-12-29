#!/usr/bin/env bash
# Run an SDK clipboard consumer natively against the production clipboard.c. Its requests go through
# shared memory to the production WinClipboard.fs and PasteService.fs, in integration.fsx. Only
# KERNEL32, the window and the system call are replaced; the machine's own clipboard is never used.
set -euo pipefail
[[ $# == 0 ]] || { echo 'usage: check.sh' >&2; exit 2; }
if [[ $(uname -s) != Linux || $(uname -m) != x86_64 ]]; then
    echo 'warning: clipboard consumer test NOT RUN: it needs native x86-64 Linux' >&2
    exit 77
fi
cd "$(dirname "$0")"
umask 077
work=$(mktemp -d /tmp/clipboard-tests.XXXXXXXX)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work DOTNET_CLI_HOME=$work DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false

mailbox=-DMAILBOX=0x80025ff000ULL # Its second page is WIN_CLIPBOARD_BASE.
objects=()
for source in ../memory.c ../clipboard.c endpoint.c consumer.c; do
    object=$work/$(basename "$source" .c).obj
    # Freestanding, since there is no CRT: Clang must not turn loops into memset calls.
    clang --target=x86_64-w64-windows-gnu -isystem /usr/x86_64-w64-mingw32/include \
        -ffreestanding -fno-stack-protector -O2 -DAPP_DESKTOP -DWINVER=0x0601 -D_WIN32_WINNT=0x0601 \
        -Wall -Wextra -Werror "$mailbox" -c "$source" -o "$object"
    objects+=("$object")
done
# 4217: the objects import functions that other objects here define, as intended.
# noref: section GC does not keep definitions that only a synthesized __imp_ slot points to.
lld-link /machine:x64 /subsystem:windows /nodefaultlib /fixed /nxcompat /timestamp:0 /ignore:4217 /opt:noref \
    /entry:TestMain /base:0x8000000000 /out:"$work/consumer.exe" "${objects[@]}"
python3 -s -B ../../dinput8/tests/flatten.py "$work/consumer.exe" "$work/consumer.image"
clang -O2 -Wall -Wextra -Werror "$mailbox" ../../winspool/tests/run.c -o "$work/run"

# The PE code has a seccomp filter. The script uses no packages, and dotnet's state stays in $work.
timeout --kill-after=5 20 \
    dotnet fsi --quiet --nologo --exec integration.fsx "$work/run" "$work/consumer.image" "$work/mailbox"
