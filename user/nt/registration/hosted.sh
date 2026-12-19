#!/usr/bin/env bash
# Run after modules/build.sh. Never mix hosted and stock CMake object trees.
set -euo pipefail
[[ $# == 2 && $1 = /* && $2 = /* ]] || { echo 'usage: hosted.sh REACTOS_CACHE ABSOLUTE_OUTPUT' >&2; exit 2; }
here=$(cd "$(dirname "$0")" && pwd)
cache=$(realpath "$1")
mkdir -p "$2"
cd "$2"
exec 9>.hosted.lock
flock 9
export TMPDIR=$PWD PATH="$cache/tools/usr/bin:$PATH"
export CPLUS_INCLUDE_PATH="$cache/tools/usr/include/x86_64-linux-gnu:$cache/tools/usr/include"
# Keep the -include path independent of the disposable wave checkout.
install_source() {
    if ! cmp -s "$1" "$2"; then cp "$1" "$2"; fi
}
for unit in processor.h host.cmake arena.c videoio.c surface.c primary.c namespace.c mount.c \
            sync.c nls.c client.h client.c imagefile.c imagemap.c; do install_source "$here/$unit" "$unit"; done
mkdir -p out/rbt-clock
install_source "$here/clock/wdm.h" out/rbt-clock/wdm.h
for unit in host.h host.c device.c; do install_source "$here/../framebuf/$unit" "$unit"; done
# Queue the local APC in the real kernel and deliver it on return to passive
# level after releasing the dispatcher lock, not through an APIC interrupt.
apc=$cache/src/ntoskrnl/ke/apc.c
sed -n '170,182p;765,770p' "$apc" | sha256sum | grep -q '^d86d4a51b016f806a52e7608ba3409f8d76e5bfe48854015d8645f2a1d985033 '
sed '179s/HalRequestSoftwareInterrupt(APC_LEVEL)/__writegsbyte(0xc1, 1)/;
     768a\
    if (KeGetCurrentIrql() == PASSIVE_LEVEL && !__readgsbyte(0xc0) && __readgsbyte(0xc1))\
    {\
        __writegsbyte(0xc1, 0);\
        KiCheckForKernelApcDelivery();\
    }
' "$apc" > apc.new
# Supply the already-linked display driver the way Win32k loads its own
# internal drivers. DirectDraw is not a service of this CPU-only adapter.
pdev=$cache/src/win32ss/gdi/eng/pdevobj.c
sed -n '462,626p' "$pdev" | sha256sum | grep -q '^3c260544c0ad78f72eeca3bf2617513d393fa5551faf9bd7014f6e351838b4b0 '
sed '463s/PDEVOBJ_Create/RbtCreatePdev/;
     467s/ldevtype)/ldevtype, PFN_DrvEnableDriver enable)/;
     512i\    if (enable) pldev = LDEVOBJ_pLoadInternal(enable, ldevtype); else
     528i\        EngUnloadImage(pldev);
     586d;599d;608d;
     604s/if (!/if (!enable \&\& !/;
     626a\
PPDEVOBJ PDEVOBJ_Create(PGRAPHICS_DEVICE device, PDEVMODEW mode, ULONG acceleration, ULONG type)\
{ return RbtCreatePdev(device, mode, acceleration, type, NULL); }
' "$pdev" > pdevobj.new
# PDEVOBJ_vRelease already drops the LDEV. A directly supplied driver has
# no mapped-file reference for the loader to release.
ldev=$cache/src/win32ss/gdi/eng/ldevobj.c
sed -n '480,498p' "$ldev" | sha256sum | grep -q '^a5226fd0760187dc7186dc3e54a94ed5eb4bd585d3c21371b245a3f3ab46d0a8 '
sed '480,498s/if (LDEVOBJ_bUnloadImage(pldev))/if (!pldev->pGdiDriverInfo || LDEVOBJ_bUnloadImage(pldev))/' "$ldev" > ldevobj.new
# Keep section-object registration, but never create \Device\PhysicalMemory.
mm=$cache/src/ntoskrnl/mm/section.c
user=$cache/src/win32ss/user/ntuser
sed -n '2353,2357p' "$mm" | sha256sum | grep -q '^2ebb95d44b303946510e657c461b8ed55fee47fe0d2507d7e2cb0d6800271ef6 '
sed -n '2692,2698p' "$mm" | sha256sum | grep -q '^e6179ce9541f095edc6ff25214d7d86a7d1c71921bf5b125a1215bc28395ca8c '
sed '2355d
2695i\    extern NTSTATUS NTAPI RbtImageFileRead(PFILE_OBJECT, PLARGE_INTEGER, PVOID, ULONG, PIO_STATUS_BLOCK);
2695s/MiSimpleRead(FileObject, \&FileOffset, Buffer, BufferSize, TRUE, \&Iosb)/RbtImageFileRead(FileObject, \&FileOffset, Buffer, BufferSize, \&Iosb)/' "$mm" > section.new
# RBT grants are already committed in full. Preserve the upstream RTL heap,
# including its fixed reserve, without staging a one-page transient mapping.
sed -n '123,157p' "$user/usrheap.c" | sha256sum | grep -q '^b301f410d10b37503b4074a36ebf300d1dbd734921a29e0d3ad58fac1fb02535 '
sed '123,124d;125s/PAGE_SIZE/HeapSize/;128,157d;197s/SEC_RESERVE/SEC_COMMIT/' "$user/usrheap.c" > usrheap.new
grep -Fq 'SEC_COMMIT | 1' usrheap.new
# Keep the stock AMD64 KiZwSystemService. It saves and restores PreviousMode
# and the real trap frame even on calls from the new client thread.
# Ps creates the system process and schedules its first worker normally.
# Only the phase-one entry changes: RBT supplies the boot resources.
ps=$cache/src/ntoskrnl/ps/psmgr.c
sed -n '505,518p' "$ps" | sha256sum | grep -q '^1b4e840a49dcf59048ca06fc71ddf7107e59c723b31174b8046dc908a6a66c46 '
sed '511i\    extern VOID NTAPI RbtPhaseOne(PVOID);
     516s/Phase1Initialization/RbtPhaseOne/' "$ps" > psmgr.new
ke=$cache/src/ntoskrnl/ke/amd64
sed -n '89,97p' "$ke/ctxswitch.S" | sha256sum | grep -q '^134ac7f1aa2272751fa35f44d9c77b758dbbfca6fb0f3ab0870238b474c9589e '
sed '92s/mov cr8, rax/mov byte ptr gs:[0x50], al/' "$ke/ctxswitch.S" > ctxswitch.new
install_source ctxswitch.new ctxswitch.S
# Idle and System inherit the same address space. No CR3 reload on a
# same-root switch; no other address space may execute in this component.
sed -n '229,242p' "$ke/thrdini.c" | sha256sum | grep -q '^64a5cb8f312fb08da97e3057948f2533bf21738a5823b4e63b1566605b2feb6f '
sed 's/__writecr3(NewProcess->DirectoryTableBase\[0\]);/if (NewProcess->DirectoryTableBase[0] != OldProcess->DirectoryTableBase[0]) __builtin_trap();/' "$ke/thrdini.c" > thrdini.new
# The common RTL archive is built with the user-mode atom-table layout.
# Build its unchanged operations with the same definition as the kernel
# allocator and Ex handle-table helpers that access this object.
atom=$cache/src/sdk/lib/rtl/atom.c
sed -n '1,15p' "$atom" | sha256sum | grep -q '^4581e09053e078cefb062a568b69e1727cfde39b3896aa52a579eb4e09c34cd2 '
sed '11s/<rtl.h>/<ntoskrnl.h>/;610s/BOOL Unlock/LONG Unlock/' "$atom" > rtlatom.new
install_source rtlatom.new rtlatom.c
# The pinned CM multiplies unsigned ULONG seconds by a negative int. Its
# zero-extended 32-bit result is an absolute time in 1601, not a relative
# timeout. Do the conversion in signed 64-bit NT time units.
delay=$cache/src/ntoskrnl/config/cmdelay.c
sed -n '321,346p' "$delay" | sha256sum | grep -q '^62985c9fd448bec2129fac492ab76ad85292a5fa20132d2a49ffa54d039d4041 '
sed '325s/-10000000;/-10000000LL;/;344s/-10000000;/-10000000LL;/' "$delay" > cmdelay.new
install_source cmdelay.new cmdelay.c
# Keep upstream master-hive and root creation up to the SYSTEM hive handoff.
cm=$cache/src/ntoskrnl/config/cmsysini.c
sed -n '1639,1773p' "$cm" | sha256sum | grep -q '^490739c48344e1a0d77f12906ffdeaec4211267e67c215b6e6d69fccf807c64a '
{
    cat "$cm"
    sed -n '1639,1773{1640s/BOOLEAN/PSECURITY_DESCRIPTOR/;1642s/CmInitSystem1/RbtInitRegistryRoot/;1648d;p;}' "$cm"
    printf '    return SecurityDescriptor;\n}\n'
} > cmsysini.new
bash "$here/primary.sh" "$cache/src" "$PWD"
bash "$here/client.sh" "$cache/src" "$PWD"
bash "$here/imagefile.sh" "$cache/src" "$PWD"
bash "$here/imagemap.sh" "$cache/src" "$PWD"
install_source marea.new marea.c
for unit in section usrheap apc pdevobj mdevobj ldevobj cmsysini psmgr thrdini \
            process procsup attach thread virtual; do install_source "$unit.new" "$unit.c"; done
cmake -G Ninja -S "$cache/src" -B out -DCMAKE_TOOLCHAIN_FILE="$cache/src/toolchain-gcc.cmake" \
    -DARCH=amd64 -DENABLE_CCACHE=OFF -DCMAKE_POLICY_VERSION_MINIMUM=3.5 -DDBG=0 -DKDBG=OFF \
    -DSEPARATE_DBG=0 "-DCMAKE_C_FLAGS=-include $PWD/processor.h" "-DCMAKE_PROJECT_REACTOS_INCLUDE=$PWD/host.cmake"
ninja -C out -j"${JOBS:-4}" ntoskrnl win32k hal ftfd bootvid framebuf dxg dxgthk
bash "$here/build.sh" "$cache" "$PWD/registration" "$PWD/out"
