# Compiler and ReactOS SDK flags shared by build.sh and test-denied.sh. Source it with
# cache set to the absolute module cache; it sets sdk and sdk_flags.
# The cache's MinGW headers are dangling links to a package it does not fetch;
# use its ReactOS SDK headers.
sdk=$cache/src/sdk/include
sdk_flags=(-std=gnu11 -O2 -Wall -Wextra -Werror -ffreestanding -fno-stack-protector -fms-extensions
           -nostdinc -DWIN32_LEAN_AND_MEAN
           -D_AMD64_ -D_M_AMD64 -D_M_X64 -D_WIN64 -D__REACTOS__ -D_WIN32_WINNT=0x502 -DWINVER=0x502)
for dir in "$sdk"{,/crt,/psdk,/reactos,/vcruntime} "$cache/out/sdk/include"{,/psdk} \
    "$cache/src/sdk/lib/"{pseh/include,vcruntime/inc} "$sdk/ddk" "$cache/out/sdk/include/ddk"; do
    sdk_flags+=(-isystem "$dir")
done
unset dir
