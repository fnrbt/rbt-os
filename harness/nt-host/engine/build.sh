#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cache=$(realpath "$1")
work=$(realpath -m "$2")
engine=${RBT_ENGINE_CACHE:-$cache/engine-amd64}
# RBT_NT_SPLIT=1 runs the default profile's twins in their own roots, behind
# the ring-3 executive in split.c. return.sh and pack.py read it as well.
# With --desktop and an external program it isolates that program instead; only
# then is RBT_NT_DESKTOP_SPLIT=1 exported. An external program never runs unsplit.
export RBT_NT_SPLIT=${RBT_NT_SPLIT:-0}
unset RBT_NT_PROBE RBT_NT_DESKTOP_SPLIT
if [[ $RBT_NT_SPLIT != [01] ]]; then
    echo "build.sh: RBT_NT_SPLIT must be 0 or 1, not '$RBT_NT_SPLIT'" >&2
    exit 2
fi
# RBT_NT_APP=/path/foo.exe or RBT_NT_PACKAGE=/path/manifest.json makes a desktop
# build launch that program instead of the stock applications. app.py documents
# and checks both, and the other settings.
if [[ -n ${RBT_NT_APP:-} && -n ${RBT_NT_PACKAGE:-} ]]; then
    echo "build.sh: RBT_NT_APP and RBT_NT_PACKAGE are mutually exclusive" >&2
    exit 2
fi
selector=${RBT_NT_APP:-${RBT_NT_PACKAGE:-}}
if [[ $RBT_NT_SPLIT == 1 && $# != 2 ]]; then
    if [[ $# != 3 || $3 != --desktop || -z $selector ]]; then
        echo "build.sh: RBT_NT_SPLIT=1 takes no profile, or --desktop with RBT_NT_APP or RBT_NT_PACKAGE, not '${*:3}'" >&2
        exit 2
    fi
    export RBT_NT_DESKTOP_SPLIT=1
fi
if [[ -n $selector && ${RBT_NT_DESKTOP_SPLIT:-0} != 1 ]]; then
    echo "build.sh: RBT_NT_APP and RBT_NT_PACKAGE require RBT_NT_SPLIT=1 and --desktop" >&2
    exit 2
fi
# RBT_NT_DOMAIN_PROOF=/path/manifest.json is for tests only: it runs a second
# package beside RBT_NT_PACKAGE's. app.py documents it and checks the pair.
domain=OFF
if [[ -n ${RBT_NT_DOMAIN_PROOF:-} ]]; then
    if [[ -z ${RBT_NT_PACKAGE:-} || ${RBT_NT_DESKTOP_SPLIT:-0} != 1 ]]; then
        echo "build.sh: RBT_NT_DOMAIN_PROOF requires RBT_NT_PACKAGE, RBT_NT_SPLIT=1 and --desktop" >&2
        exit 2
    fi
    # app.py refuses these too, but only after their DLLs have been built.
    if [[ ${RBT_NT_XAUDIO2_7:-0} != 0 || ${RBT_NT_SHELL:-0} != 0 ]]; then
        echo "build.sh: RBT_NT_DOMAIN_PROOF conflicts with RBT_NT_XAUDIO2_7 and RBT_NT_SHELL" >&2
        exit 2
    fi
    domain=ON
fi
# RBT_NT_XAUDIO2_7=1 and RBT_NT_SHELL=1 add this repository's own DLLs to that
# program's: XAudio2 2.7 with its winmm.dll, and rbtshell.dll. Only these builds
# may then supply those names. Neither option replaces a stock DLL or adds a grant.
# RBT_NT_ASYNC=1 makes that program's NtQuerySystemTime use its ring without a
# doorbell; platform.cmake and pack.py read it as well.
for option in RBT_NT_XAUDIO2_7 RBT_NT_SHELL RBT_NT_ASYNC; do
    value=${!option:-0}
    if [[ $value != [01] ]]; then
        echo "build.sh: $option must be 0 or 1, not '$value'" >&2
        exit 2
    fi
    if [[ $value == 1 && ( ${RBT_NT_DESKTOP_SPLIT:-0} != 1 || -z $selector ) ]]; then
        echo "build.sh: $option=1 requires RBT_NT_SPLIT=1, --desktop and RBT_NT_APP or RBT_NT_PACKAGE" >&2
        exit 2
    fi
    export "$option=$value"
done
# Refuse the given DLL names, in any case, in the caller's RBT_NT_DLLS. app.py
# also rejects duplicates, including any in a manifest, but only after the
# trusted DLLs have been built.
reserve_dlls() {
    local LC_ALL=C option=$1 paths path name
    shift
    IFS=: read -r -d '' -a paths < <(printf '%s\0' "${RBT_NT_DLLS:-}") || true
    for path in "${paths[@]}"; do
        while [[ $path == */ || $path == */. ]]; do path=${path%.}; path=${path%/}; done
        path=${path##*/}
        for name in "$@"; do
            if [[ ${path,,} == "$name" ]]; then
                echo "build.sh: RBT_NT_DLLS must not supply $path with $option=1" >&2
                exit 2
            fi
        done
    done
}
# Run a trusted build script into a new directory. Require the named DLLs there
# as regular nonempty files, and append only those to RBT_NT_DLLS.
add_trusted_dlls() {
    local script=$1 out=$trusted/$2 name
    shift 2
    bash "$script" "$out"
    if [[ -L $out || ! -d $out ]]; then
        echo "build.sh: $script did not create a real output directory" >&2
        exit 1
    fi
    for name in "$@"; do
        if [[ -L $out/$name || ! -f $out/$name || ! -s $out/$name ]]; then
            echo "build.sh: $script did not produce $name as a regular nonempty file" >&2
            exit 1
        fi
    done
    for name in "$@"; do
        export RBT_NT_DLLS="${RBT_NT_DLLS:+$RBT_NT_DLLS:}$out/$name"
    done
}
if [[ $RBT_NT_XAUDIO2_7 == 1 ]]; then reserve_dlls RBT_NT_XAUDIO2_7 xaudio2_7.dll winmm.dll; fi
if [[ $RBT_NT_SHELL == 1 ]]; then reserve_dlls RBT_NT_SHELL rbtshell.dll; fi
xaudio=OFF
if [[ $RBT_NT_XAUDIO2_7 == 1 || $RBT_NT_SHELL == 1 ]]; then
    if [[ $work == *:* ]]; then
        echo "build.sh: RBT_NT_DLLS cannot name files under '$work': it contains a colon" >&2
        exit 2
    fi
    mkdir -p "$work"
    # pack.py is the last to read these DLLs, so keep them until this script exits.
    trusted=$(mktemp -d "$work/.trusted-dlls.XXXXXXXX")
    trap 'rm -rf -- "$trusted"' EXIT
    if [[ $RBT_NT_XAUDIO2_7 == 1 ]]; then
        add_trusted_dlls "$here/../../../user/win/xaudio2/stage.sh" xaudio2 xaudio2_7.dll winmm.dll
        xaudio=ON
    fi
    if [[ $RBT_NT_SHELL == 1 ]]; then
        add_trusted_dlls "$here/../../../user/win/shell/build.sh" shell rbtshell.dll
    fi
fi
external=$(python3 -B "$here/app.py" --enabled)
if [[ $external != ON && $external != OFF ]]; then
    echo "build.sh: app.py --enabled must write ON or OFF, not '$external'" >&2
    exit 1
fi
# ON only if the validated private DLLs include rbttcp.dll.
tcp=$(python3 -B "$here/app.py" --tcp)
# Who draws the external program's file dialogs. Only a manifest can choose.
dialogs=$(python3 -B "$here/app.py" --dialogs)
if [[ $dialogs != private && $dialogs != explorer ]]; then
    echo "build.sh: app.py --dialogs must write private or explorer, not '$dialogs'" >&2
    exit 1
fi
if [[ $external == ON && ${RBT_NT_DESKTOP_SPLIT:-0} != 1 ||
      $external == OFF && ${RBT_NT_DESKTOP_SPLIT:-0} == 1 ]]; then
    echo "build.sh: the external program and the desktop split must be enabled together" >&2
    exit 2
fi
mkdir -p "$work" "$engine/out/engine-clock"
# Only a successful RBT_NT_DOMAIN_PROOF build leaves this file; pack.py writes it.
rm -f -- "$work/launches"
# NT_CAPDLLS=1 opts a desktop build into the capability file dialogs.
capdlls=OFF
if [[ ${3:-} == --desktop && ${NT_CAPDLLS:-0} == 1 ]]; then capdlls=ON; fi
export TMPDIR=$work PATH="$cache/tools/usr/bin:$PATH" PYTHONPATH="$here/../../../user/nt/modules:$cache/pefile.whl"
export CPLUS_INCLUDE_PATH="$cache/tools/usr/include/x86_64-linux-gnu:$cache/tools/usr/include"
exec 9>"$engine/build.lock"
flock 9
stage() { if ! cmp -s "$1" "$2"; then cp "$1" "$2"; fi; }
if [[ $capdlls == OFF ]]; then
    # The classic file dialogs, for the engine tree's comdlg32 and, if the
    # package asks for them, the client tree's. Only the sources are shared.
    (
        cd "$engine"
        bash "$here/dialogs.sh" "$cache/src"
        stage filedlg.c.new filedlg.c
        stage filedlg31.c.new filedlg31.c
    )
fi
if [[ ${RBT_NT_DESKTOP_SPLIT:-0} == 1 && ${RBT_NT_REUSE_CLIENT:-0} != 1 ]]; then
    # Client code must find its TEB through GS. Build the split's client images
    # from the stock tree without the engine's overrides, and before anything
    # below can read them. native.py's client_out selects this output; its
    # GUI_ARTIFACTS, NTDLL, CSRSS, KBDUS and DESKTOP_EXTRAS (except the
    # RBT-owned CAP_DLL) must all be listed here. client.cmake delays the same
    # comdlg32 and shcore imports as apps.cmake. The images' sources are stock,
    # except for one expression that client.cmake corrects in kernel32's create.c,
    # and comdlg32's file dialogs if the package asks for private ones. Always
    # pass that choice: this tree is shared, and its cache holds the last one.
    # wsock32 is built for probes that request it, not for the default image.
    private_dialogs=
    if [[ $dialogs == private ]]; then private_dialogs=$(realpath "$engine"); fi
    client_args=(-G Ninja -S "$cache/src" -B "$engine/client-amd64"
        -DCMAKE_TOOLCHAIN_FILE="$cache/src/toolchain-gcc.cmake"
        "-DCMAKE_PROJECT_INCLUDE=$here/client.cmake"
        -DARCH=amd64 -DENABLE_CCACHE=OFF -DCMAKE_POLICY_VERSION_MINIMUM=3.5 -DDBG=0 -DKDBG=OFF
        -DSEPARATE_DBG=0 "-DRBT_NT_PRIVATE_DIALOGS:STRING=$private_dialogs")
    # GCC's C++ runtime needs condition variables from kernel32_vista when
    # linking shell32. Build that import library before adding it to the flags.
    vista="$engine/client-amd64/dll/win32/kernel32/kernel32_vista/CMakeFiles/libkernel32_vista.dir/libkernel32_vista.a"
    if [[ ! -f $vista ]]; then
        cmake "${client_args[@]}" "-DCMAKE_CXX_FLAGS=-idirafter $cache/desktop-crt"
        ninja -C "$engine/client-amd64" -j4 kernel32_vista libkernel32_vista_implib_target
    fi
    cmake "${client_args[@]}" "-DCMAKE_CXX_FLAGS=-idirafter $cache/desktop-crt -Wl,$vista"
    ninja -C "$engine/client-amd64" -j"${JOBS:-6}" \
        ntdll ntdll_vista csrss csrsrv basesrv winsrv advapi32 advapi32_vista gdi32 \
        kernel32 kernel32_vista msvcrt rpcrt4 user32 ws2_32 ws2help kbdus \
        usp10 ole32 comctl32 imm32 uxtheme combase coml2 oleaut32 shell32 shlwapi \
        comdlg32 shcore userenv kernelbase_ros wsock32
fi
(
    cd "$engine"
    src=$cache/src/ntoskrnl
    (cd "$src" && sha256sum -c --quiet - <<'EOF'
ba4b44b8002f1903842545cf3cf73790597be9c4749f1afc9cf0f4c81b49deb3  ke/amd64/kiinit.c
ac9e85c2438b7e118dd659863b8c69be10f1f13fed064e1d97be2577ddbd844e  ke/amd64/trap.S
5018678b689b3f7d7fa4dd5b87bfd0c5530aaaddae3f8ed72951cb0bd2fca71c  ke/amd64/traphandler.c
d1087e25d1098d406fc14f071a372ce78480ea77959b8470c79ef306158dac26  ke/amd64/stubs.c
c7bbc95e860556b4a6ef77d51fa3f6ec1076b66a0b988f552e66b45abacc2912  ex/work.c
8a84c0a4d17c0b27c7f300ef63120247af526c5b9e09d696cc751f64fab1a94b  ke/amd64/usercall_asm.S
5b65b198358a8e7f381aeaaff5b8271496007f03e1ae802e4a864cbef985fba9  ke/amd64/ctxswitch.S
8c9e1484b99164fffe3cf63078adf4b12875e6fca1c6b95ff49f2b85d99005f0  ke/amd64/thrdini.c
885eab31d32ca39c086131f0907b49c8802bafe74115a8b708f4933481894f00  ps/psmgr.c
11c05f0d758fdb7d3b750ce983aa0ccfe47646eae304138e5bdbf0b0a6ffee07  mm/section.c
EOF
    )
    if [[ $RBT_NT_SPLIT == 1 ]]; then
        # split.c takes its service numbers from this table's order.
        (cd "$src" && echo '7a45c179cac766baaa98f6ca0f76abe07632a1ce2e8d747ca5d6b35e7e4fa5cb  include/sysfuncs.h' | sha256sum -c --quiet)
    fi
    # No physical bus grant: do not publish \\Device\\PhysicalMemory.
    # Keep NT file access checks, the image parser and section objects.
    # Supply immutable media instead of DMA for admitted images and data.
    sed -f - "$src/mm/section.c" > section.c.new <<'SED'
/^    MmCreatePhysicalMemorySection();$/d
53c\
#include <mm/ARM3/miarm.h>\
#include "volume.h"\
extern NTSTATUS NTAPI RbtMapFileImage(PSECTION, PEPROCESS, PVOID *, PSIZE_T);\
extern NTSTATUS NTAPI RbtCreateDataSection(PVOID *, ACCESS_MASK, POBJECT_ATTRIBUTES,\
                                          PLARGE_INTEGER, ULONG, ULONG, PFILE_OBJECT);\
extern BOOLEAN RbtIsGameSection(PSECTION);\
extern NTSTATUS RbtMapGameSection(PSECTION, PEPROCESS, PVOID *, ULONG_PTR, SIZE_T,\
                                  PLARGE_INTEGER, PSIZE_T, SECTION_INHERIT, ULONG, ULONG);\
extern BOOLEAN RbtCowFile(PFILE_OBJECT);\
extern BOOLEAN RbtIsCowSection(PVOID);\
extern NTSTATUS RbtCreateCowSection(PVOID *, ACCESS_MASK, POBJECT_ATTRIBUTES,\
                                    PLARGE_INTEGER, ULONG, ULONG, PFILE_OBJECT);\
extern NTSTATUS RbtMapCowSection(PVOID, PEPROCESS, PVOID *, ULONG_PTR, SIZE_T,\
                                 PLARGE_INTEGER, PSIZE_T, SECTION_INHERIT, ULONG, ULONG);
4050i\
    /* An ARM3 section of its own, which leads to the pages of a CowFs file. */\
    if (RbtIsCowSection(SectionObject))\
        return RbtMapCowSection(SectionObject, Process, BaseAddress, ZeroBits, CommitSize,\
                                SectionOffset, ViewSize, InheritDisposition, AllocationType, Protect);
1045i\
        /* A CowFs file stays pinned until its image is gone. */\
        RbtReleaseCowImage(ImageSectionObject->FileObject);
2695c\
    if (RbtCowImage(FileObject))\
        Status = RbtReadCowImage(FileObject, &FileOffset, Buffer, BufferSize, &Iosb);\
    else\
        Status = RbtReadImage(FileObject, &FileOffset, Buffer, BufferSize, &Iosb);
4073i\
    Section = SectionObject;\
    if (RbtIsGameSection(Section))\
        return RbtMapGameSection(Section, Process, BaseAddress, ZeroBits, CommitSize,\
                                 SectionOffset, ViewSize, InheritDisposition, AllocationType, Protect);\
    if (Section->u.Flags.Image) {\
        if (ZeroBits || CommitSize || (SectionOffset && SectionOffset->QuadPart) || AllocationType ||\
            Protect != PAGE_READWRITE || InheritDisposition != ViewShare) return STATUS_NOT_SUPPORTED;\
        return RbtMapFileImage(Section, Process, BaseAddress, ViewSize);\
    }
4739i\
            /* Win32k already referenced this file via a checked handle. */\
            if (!(AllocationAttributes & SEC_IMAGE))\
                return RbtCreateDataSection(Section, DesiredAccess, ObjectAttributes,\
                                            MaximumSize, SectionPageProtection,\
                                            AllocationAttributes, FileObject);\
            /* An image of a CowFs file takes a handle, whose rights can be checked. */\
            if (RbtCowFile(FileObject)) return STATUS_INVALID_FILE_FOR_SECTION;
4747s/MmMakeFileAccess\[Protection\]/MmMakeFileAccess[Protection \& 7]/
4759i\
            if (RbtCowFile(FileObject)) {\
                if (AllocationAttributes & SEC_IMAGE)\
                    Status = RbtCowImageSection(Section, DesiredAccess, ObjectAttributes,\
                                                MaximumSize, SectionPageProtection,\
                                                AllocationAttributes, FileObject, FileHandle);\
                else\
                    Status = RbtCreateCowSection(Section, DesiredAccess, ObjectAttributes,\
                                                 MaximumSize, SectionPageProtection,\
                                                 AllocationAttributes, FileObject);\
                ObDereferenceObject(FileObject);\
                return Status;\
            }\
            if (!(AllocationAttributes & SEC_IMAGE)) {\
                Status = RbtCreateDataSection(Section, DesiredAccess, ObjectAttributes,\
                                              MaximumSize, SectionPageProtection,\
                                              AllocationAttributes, FileObject);\
                ObDereferenceObject(FileObject);\
                return Status;\
            }\
            if (!RbtImageFile(FileObject)) {\
                ObDereferenceObject(FileObject);\
                return STATUS_INVALID_FILE_FOR_SECTION;\
            }
SED
    # Keep the private initialization routine, not the hardware bootstrap.
    sed -n '90,159p' "$src/ke/amd64/kiinit.c" > pcr.inc.new
    sed 's/gs:/fs:/g;s/mov cr8, rax/mov byte ptr fs:[0x50], al/' "$src/ke/amd64/ctxswitch.S" > ctxswitch.S.new
    # The local NTDLL entry jumps with EAX=service number and the normal
    # call frame intact. Keep ReactOS's trap frame, APCs and dispatcher.
    sed 's/gs:/fs:/g
         816c\    mov r10, rcx\n    lea rcx, RbtServiceReturn[rip]\n    pushfq\n    pop r11\n    cld
         842,844d
         914d;938d;1123d
         951c\    push r11\n    popfq\n    jmp rcx\nRbtServiceReturn:\n    ret' "$src/ke/amd64/trap.S" > trap.S.new
    sed 's/gs:/fs:/g;108d;118d;121c\    jmp rcx' "$src/ke/amd64/usercall_asm.S" > usercall_asm.S.new
    # ctxswitch.S has already loaded the incoming shared kernel stack.
    # Switch the APC process's root, then bind GS for every incoming thread.
    sed '15a\extern VOID NTAPI RbtSwapProcessRoot(PKPROCESS, PKPROCESS);\nextern VOID RbtBindTls(PVOID);
         232,239c\    if (OldProcess != NewProcess)\n        RbtSwapProcessRoot(NewProcess, OldProcess);
         250,255c\    RbtBindTls(NewThread->Teb ? (PVOID)NewThread->Teb : Pcr);\n\n#if defined(_WIN64) && defined(BUILD_WOW64_ENABLED)\n    if (NewThread->Teb)\n    {
         272d;273a\#endif' "$src/ke/amd64/thrdini.c" > thrdini.c.new
    # The engine directory is shared between builds. Drop the desktop split's
    # units so that an earlier build's output cannot stand in for this one's.
    rm -f usercall.c.new except.c.new kill.c.new gdibatch.c.new
    bash "$here/child.sh" "$src"
    bash "$here/return.sh" "$src"
    if [[ ${RBT_NT_DESKTOP_SPLIT:-0} == 1 ]]; then
        bash "$here/desktop_callback.sh" "$src"
        # Do not let a lingering compiler server inherit the build lock.
        bash "$here/object_scope.sh" 9>&-
        for unit in usercall.c except.c kill.c gdibatch.c; do
            if [[ ! -s $unit.new ]]; then
                echo "build.sh: desktop_callback.sh did not generate $unit.new for the desktop split" >&2
                exit 1
            fi
        done
    fi
    # The software IRR acknowledges a vector before entering the handler.
    sed '36,37d' "$src/ke/amd64/traphandler.c" > traphandler.c.new
    printf '#include_next <wdm.h>\n#undef KI_USER_SHARED_DATA\n#define KI_USER_SHARED_DATA 0x8000e01000ULL\n' > wdm.h.new
    stage wdm.h.new out/engine-clock/wdm.h
    bash "$here/loader.sh" "$src"
    bash "$here/registry.sh" "$src"
    bash "$here/projection.sh" "$src"
    bash "$here/io.sh" "$src"
    bash "$here/stacks.sh" "$src"
    bash "$here/smss.sh" "$cache/src/base/system/smss"
    stage smss.c.new smss.c
    stage sminit.c.new sminit.c
    # Win32k defaults to 20 MiB per interactive desktop on x64. Use its
    # Server 2003 quota for this instance's 16 MiB session-view grant.
    desktop="$cache/src/win32ss/user/ntuser/desktop.c"
    echo "078db5aaebe45d45a06cdd93fa1915fd50f8c08d44043967e47ed3cdca202c8e  $desktop" | sha256sum -c --quiet
    sed '44s/20 \* 1024/3 * 1024/' "$desktop" > desktop.c.new
    stage desktop.c.new desktop.c
    # Alt+Tab sends WM_SYSCOMMAND synchronously. Its modal loop can consume
    # and recycle any following hardware message, even into the posted list.
    # Keep each active node linked but out of nested peeks and mouse coalescing.
    # Resume from its live successor only after the callback returns.
    queue="$cache/src/win32ss/user/ntuser/msgqueue.c"
    echo "8b6c305c7457a7b5b0160c8f11cc53126183e0366f6e233a9760b6311a5d6a9a  $queue" | sha256sum -c --quiet
    sed -f - "$queue" > msgqueue.c.new <<'SED'
533s/if (/if (Message->QS_Flags \&\& /
1952d
1957a\
   BOOL OwnLock = !MessageQueue->ptiSysLock;
1965c\
   if (OwnLock)
1967i\
      IntReferenceMessageQueue(MessageQueue);
1980,1986d
1999,2001d
2009i\
         CurrentMessage->QS_Flags = 0;
2010a\
         /* AttachThreadInput can tear down the old queue during dispatch. */\
         if (!MessageQueue->cThreads) break;\
         CurrentMessage->QS_Flags = QS_Flags;\
         if (pti->MessageQueue != MessageQueue) break;\
         ListHead = CurrentMessage->ListEntry.Flink;
2018d
2025,2028c\
             MsqDestroyMessage(CurrentMessage);
2032,2033d
2054a\
      else\
      {\
         ListHead = ListHead->Flink;\
      }
2057,2058c\
   if (OwnLock)\
   {\
      if (MessageQueue->ptiSysLock == pti) MessageQueue->ptiSysLock = NULL;\
      pti->pcti->CTI_flags &= ~CTI_THREADSYSLOCK;\
      IntDereferenceMessageQueue(MessageQueue);\
   }
SED
    stage msgqueue.c.new msgqueue.c
    dlls=$here/../../../user/nt/dlls
    stage "$dlls/picker.h" picker.h
    if [[ $capdlls == ON ]]; then
        # Keep the stock dialogs and resources. Rename only the definitions of
        # the four entry points that capdialogs.c supplies, not their prototypes.
        dialogs="$cache/src/dll/win32/comdlg32/filedlg.c"
        echo "1f19c7c55329d1b8f5d65b190b9004755f857fa52cfc2673f182491389a9e3ec  $dialogs" | sha256sum -c --quiet
        sed '4725s/GetOpenFileNameA/RbtStockGetOpenFileNameA/
             4760s/GetOpenFileNameW/RbtStockGetOpenFileNameW/
             4796s/GetSaveFileNameA/RbtStockGetSaveFileNameA/
             4825s/GetSaveFileNameW/RbtStockGetSaveFileNameW/' "$dialogs" > capfiledlg.c.new
        stage capfiledlg.c.new capfiledlg.c
        stage "$dlls/dialogs.c" capdialogs.c
        stage "$dlls/client.h" client.h
        stage "$dlls/captest.c" captest.c
    fi
    bash "$here/rootless.sh" "$cache/src"
    stage vis.c.new vis.c
    stage windc.c.new windc.c
    stage winpos.c.new winpos.c
    stage window.c.new window.c
    stage dclife.c.new dclife.c
    # Attaching changes only the root, not the calling thread's GS.
    sed '13a\extern VOID NTAPI RbtSwapProcessRoot(PKPROCESS, PKPROCESS);
         56i\    extern SIZE_T NTAPI RbtKernelStackSize(BOOLEAN);\n    StackLimit = (PUCHAR)StackBase - RbtKernelStackSize(TRUE);
         180,181c\    /* Switch to the attached process or restore the saved process. */\n    RbtSwapProcessRoot(NewProcess, OldProcess);' "$src/ke/amd64/stubs.c" > stubs.c.new
    sed '18i\extern BOOLEAN NTAPI RbtWorkerCode(PVOID);
         154c\        ASSERT(RbtWorkerCode(WorkItem->WorkerRoutine));
         735c\    if (!RbtWorkerCode(WorkItem->WorkerRoutine))' "$src/ex/work.c" > work.c.new
    # Kernel Ex atom handles and user RTL handles have different in-memory
    # layouts. Build the stock atom routines against the kernel definitions.
    (cd "$cache/src" && echo '502815a53ed4d09792c4685b603546cd6ead4f9bcecb1e816c3a80241daf5866  sdk/lib/rtl/atom.c' | sha256sum -c --quiet)
    sed '11s/<rtl.h>/<ntoskrnl.h>/;610s/BOOL Unlock/LONG Unlock/' "$cache/src/sdk/lib/rtl/atom.c" > rtlatom.c.new
    stage rtlatom.c.new rtlatom.c
    stage "$here/apps.cmake" apps.cmake
    # Earlier builds generated this header. rbtlaunch.bin has replaced it.
    rm -f rbtapp.h rbtapp.h.new
    # registry.c includes the Winsock catalog only with RBT_NT_TCP.
    if [[ $tcp == ON ]]; then
        stage "$here/../../../user/win/winsock/catalog.h" catalog.h
    else
        rm -f catalog.h
    fi
    stage "$cache/src/win32ss/w32ksvc64.h" w32ksvc64.h
    for unit in pcr.inc ctxswitch.S trap.S traphandler.c usercall_asm.S thrdini.c psmgr.c section.c sysldr.c cmsysini.c cmdelay.c \
                armsection.c vadnode.c virtual.c session.c iomgr.c iofunc.c null.inc procsup.c stubs.c work.c process.c wslist.cpp pagfault.c; do
        stage "$unit.new" "$unit"
    done
    for unit in boot.c pool.c loader.c registry.c hive.c hive.h processor.h platform.cmake delay.cmake projection.c projection.h memory_budget.h proof.c \
                graphics.c client.c io.c ea.inc stacks.c roots.c workers.c child.c nls.c parameters.c interrupts.c \
                video.c video_settings.c video_probe.c volume.c volume.h documents.c documents.h disk.c disk.h input.c input.h logon.c \
                rbtcap.c rbtcap.h rootless.c rootless.h split.c split.h \
                game_media.h game_volume.h cow_volume.h cow_lease.h cow_private.h cow_control.h cow_section.h game_window.h wave.c wave.h; do
        stage "$here/$unit" "$unit"
    done
    if [[ ${RBT_NT_DESKTOP_SPLIT:-0} == 1 ]]; then
        # NtSplit generates the capture files. All of these are required: a
        # stale cached copy must never stand in for a missing one.
        for unit in split_desktop.inc split_policy.inc split_gui.inc split_tcp.inc \
                    split_exit.inc split_resources.inc split_io.inc split_fsctl.h \
                    split_capture.h split_base_capture.inc split_gui_capture.inc; do
            if [[ ! -s $here/$unit ]]; then
                echo "build.sh: the desktop split requires $here/$unit" >&2
                exit 1
            fi
            stage "$here/$unit" "$unit"
        done
        for unit in usercall.c except.c kill.c gdibatch.c NtObjectScope.obj; do
            stage "$unit.new" "$unit"
        done
    fi
    cmake -G Ninja -S "$cache/src" -B out -DCMAKE_TOOLCHAIN_FILE="$cache/src/toolchain-gcc.cmake" \
        -DARCH=amd64 -DENABLE_CCACHE=OFF -DCMAKE_POLICY_VERSION_MINIMUM=3.5 -DDBG=0 -DKDBG=OFF \
        -DSEPARATE_DBG=0 "-DCMAKE_C_FLAGS=-include $PWD/processor.h" "-DCMAKE_PROJECT_REACTOS_INCLUDE=$PWD/platform.cmake" \
        "-DRBT_CAPDLLS=$capdlls" "-DRBT_NT_SPLIT=$RBT_NT_SPLIT" \
        "-DRBT_NT_DESKTOP_SPLIT=${RBT_NT_DESKTOP_SPLIT:-0}" "-DRBT_NT_ASYNC=$RBT_NT_ASYNC" "-DRBT_NT_EXTERNAL=$external" \
        "-DRBT_NT_TCP=$tcp" "-DRBT_NT_XAUDIO2_7=$xaudio" "-DRBT_NT_DOMAIN_PROOF=$domain"
    targets=(ntoskrnl hal bootvid win32k ftfd framebuf dxg dxgthk smss rbtlogon)
    if [[ ${3:-} == --desktop ]]; then
        targets+=(kbdus winmine clipbrd calc notepad regedit comdlg32 shcore)
    fi
    if [[ $capdlls == ON ]]; then
        # Ninja links against these outputs but never writes them. Do not let
        # a lingering compiler server inherit the build lock.
        RBT_CAP_BASE=0x8003dc0000 bash "$dlls/build.sh" "$cache" "$engine/out" 9>&-
        targets+=(captest)
    fi
    ninja -C out -j"${JOBS:-6}" "${targets[@]}"
    if [[ ${3:-} == --desktop && ${NT_PUZZLES:-0} == 1 ]]; then
        bash "$here/puzzles.sh" "$engine"
    fi
)
if [[ $RBT_NT_SPLIT == 1 && ${RBT_NT_DESKTOP_SPLIT:-0} != 1 ]]; then
    bash "$here/probe.sh" "$cache" "$work"
    export RBT_NT_PROBE="$work/autochk.exe"
fi
python3 -B "$here/pack.py" "$cache" "$engine/out" "$work" "${@:3}"
