#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cache=$(realpath "$1")
work=$(realpath -m "$2")
engine=${RBT_ENGINE_CACHE:-$cache/engine-amd64}
mkdir -p "$work" "$engine/out/engine-clock"
export TMPDIR=$work PATH="$cache/tools/usr/bin:$PATH" PYTHONPATH="$here/../../../user/nt/modules:$cache/pefile.whl"
export CPLUS_INCLUDE_PATH="$cache/tools/usr/include/x86_64-linux-gnu:$cache/tools/usr/include"
exec 9>"$engine/build.lock"
flock 9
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
                                          PLARGE_INTEGER, ULONG, ULONG, PFILE_OBJECT);
2695c\
    Status = RbtReadImage(FileObject, &FileOffset, Buffer, BufferSize, &Iosb);
4073i\
    Section = SectionObject;\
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
                                            AllocationAttributes, FileObject);
4747s/MmMakeFileAccess\[Protection\]/MmMakeFileAccess[Protection \& 7]/
4759i\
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
    bash "$here/child.sh" "$src"
    bash "$here/return.sh" "$src"
    # The software IRR acknowledges a vector before entering the handler.
    sed '36,37d' "$src/ke/amd64/traphandler.c" > traphandler.c.new
    printf '#include_next <wdm.h>\n#undef KI_USER_SHARED_DATA\n#define KI_USER_SHARED_DATA 0x8000e01000ULL\n' > wdm.h.new
    stage() { if ! cmp -s "$1" "$2"; then cp "$1" "$2"; fi; }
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
    # Without a shell namespace or COM server, use the upstream classic
    # dialog for requests that do not ask for Explorer-style controls.
    dialog="$cache/src/dll/win32/comdlg32/filedlg.c"
    echo "1f19c7c55329d1b8f5d65b190b9004755f857fa52cfc2673f182491389a9e3ec  $dialog" | sha256sum -c --quiet
    sed '4709,4710c\    return !(flags \& OFN_EXPLORER);' "$dialog" > filedlg.c.new
    stage filedlg.c.new filedlg.c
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
    stage "$cache/src/win32ss/w32ksvc64.h" w32ksvc64.h
    for unit in pcr.inc ctxswitch.S trap.S traphandler.c usercall_asm.S thrdini.c psmgr.c section.c sysldr.c cmsysini.c cmdelay.c \
                armsection.c vadnode.c virtual.c session.c iomgr.c null.inc procsup.c stubs.c work.c process.c wslist.cpp pagfault.c; do
        stage "$unit.new" "$unit"
    done
    for unit in boot.c pool.c loader.c registry.c hive.c hive.h processor.h platform.cmake projection.c projection.h proof.c \
                graphics.c client.c io.c stacks.c roots.c workers.c child.c nls.c parameters.c interrupts.c \
                video.c video_settings.c video_probe.c volume.c volume.h documents.c documents.h disk.c disk.h input.c input.h logon.c; do
        stage "$here/$unit" "$unit"
    done
    cmake -G Ninja -S "$cache/src" -B out -DCMAKE_TOOLCHAIN_FILE="$cache/src/toolchain-gcc.cmake" \
        -DARCH=amd64 -DENABLE_CCACHE=OFF -DCMAKE_POLICY_VERSION_MINIMUM=3.5 -DDBG=0 -DKDBG=OFF \
        -DSEPARATE_DBG=0 "-DCMAKE_C_FLAGS=-include $PWD/processor.h" "-DCMAKE_PROJECT_REACTOS_INCLUDE=$PWD/platform.cmake"
    targets=(ntoskrnl hal bootvid win32k ftfd framebuf dxg dxgthk smss rbtlogon)
    if [[ ${3:-} == --desktop ]]; then
        targets+=(kbdus winmine calc notepad comdlg32 shcore)
    fi
    ninja -C out -j"${JOBS:-6}" "${targets[@]}"
    if [[ ${3:-} == --desktop && ${NT_PUZZLES:-0} == 1 ]]; then
        bash "$here/puzzles.sh" "$engine"
    fi
)
python3 -B "$here/pack.py" "$cache" "$engine/out" "$work" "${@:3}"
