#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
src=$1
# RBT_NT_DESKTOP_SPLIT=1 only. NT's own probes accept executive addresses, so
# admit the client's stack before the executive writes a callback, APC or
# exception frame there. NT also reads the TEB after it has waited, when the
# client's other threads may have changed it: take what thread exit (kill.c)
# and win32k's batch (gdibatch.c) need from it once, before that.
if [[ ${RBT_NT_DESKTOP_SPLIT:-0} != 1 ]]; then
    echo "desktop_callback.sh: requires RBT_NT_DESKTOP_SPLIT=1" >&2
    exit 2
fi
(cd "$src" && sha256sum -c --quiet - <<'EOF'
c0ff097db315b43e0fbab9d287d8dfd8c52d25a7b3156436de120e826088e790  ke/amd64/usercall.c
bd857b4f3344cc7a1b2eaffe826c2f6c88981c9f94e9300acc085b1225373b2a  ke/amd64/except.c
81e13fd2b86fa0b8638902dafb5138d6d0efab1e76b50eb6ad67f2f588591c45  ps/kill.c
a637513268ac7d38f1e58439c610290b160ded7a3feb5d72f3a514e6431c86fe  ../win32ss/gdi/ntgdi/gdibatch.c
EOF
)

python3 - "$src" "$here" <<'PY'
from pathlib import Path
import sys

upstream, engine = map(Path, sys.argv[1:])
usercall = (upstream / 'ke/amd64/usercall.c').read_text()
exception = (upstream / 'ke/amd64/except.c').read_text()
kill = (upstream / 'ps/kill.c').read_text()
batch = (upstream / '../win32ss/gdi/ntgdi/gdibatch.c').read_text()


def replace_once(text, old, new):
    if text.count(old) != 1:
        sys.exit(f'desktop_callback.sh: expected exactly one {old!r}')
    return text.replace(old, new, 1)


# The part of an engine source that a generated unit has in common with it.
def shared(source, name):
    text = (engine / source).read_text()
    first = f'/* desktop_callback.sh copies from here: {name} */\n'
    last = f'/* desktop_callback.sh copies up to here: {name} */\n'
    if text.count(first) != 1 or text.count(last) != 1 or text.index(first) > text.index(last):
        sys.exit(f'desktop_callback.sh: {source} must mark its {name} exactly once')
    return text[text.index(first) + len(first):text.index(last)]


include = '''#define NDEBUG
#include <debug.h>
'''
query = '''
/* May the current thread's user stack be written over [base, base + size)?
   Called at PASSIVE_LEVEL or APC_LEVEL with interrupts enabled. */
extern BOOLEAN NTAPI RbtSplitUserStack(PVOID base, SIZE_T size);
'''
usercall = replace_once(usercall, include, include + query + '''
/* Ends the current client. Called at PASSIVE_LEVEL. */
extern DECLSPEC_NORETURN VOID NTAPI RbtSplitBadStack(VOID);
''')
exception = replace_once(exception, include, include + query)

# Both callers, KiDeliverApc and PspUserThreadStartup, are at APC_LEVEL with
# no lock held. Self-termination needs PASSIVE_LEVEL.
usercall = replace_once(usercall, '''    Context = &ApcFrame->Context;

    /* Protect with SEH */
''', '''    Context = &ApcFrame->Context;

    /* Reject a wrapped or foreign destination before anything is written */
    if ((TrapFrame->Rsp < sizeof(*ApcFrame) + 15) ||
        !RbtSplitUserStack(ApcFrame, sizeof(*ApcFrame)))
    {
        KeLowerIrql(PASSIVE_LEVEL);
        RbtSplitBadStack();
    }

    /* Protect with SEH */
''')

# Lay the frame out before the SEH block, so that a refusal is a plain return
# with the user stack pointer and memory untouched.
usercall = replace_once(usercall, '''    /* Enter a SEH Block */
    _SEH2_TRY
    {
        /* Calculate and align the stack. This is unaligned by 8 bytes, since the following
           UCALLOUT_FRAME compensates for that and on entry we already have a full stack
           frame with home space for the next call, i.e. we are already inside the function
           body and the stack needs to be 16 byte aligned. */
        UserArguments = (PUCHAR)ALIGN_DOWN_POINTER_BY(OldStack - ArgumentLength, 16) - 8;

        /* The callout frame is below the arguments */
        CalloutFrame = ((PUCALLOUT_FRAME)UserArguments) - 1;

        /* Make sure it's all writable */
''', '''    /* The arguments, the callout frame and up to 15 + 8 bytes of alignment
       must fit below the old stack pointer without wrapping */
    if (OldStack < (SIZE_T)ArgumentLength + 15 + 8 + sizeof(UCALLOUT_FRAME))
        return STATUS_ACCESS_VIOLATION;

    /* Calculate and align the stack. This is unaligned by 8 bytes, since the following
       UCALLOUT_FRAME compensates for that and on entry we already have a full stack
       frame with home space for the next call, i.e. we are already inside the function
       body and the stack needs to be 16 byte aligned. */
    UserArguments = (PUCHAR)ALIGN_DOWN_POINTER_BY(OldStack - ArgumentLength, 16) - 8;

    /* The callout frame is below the arguments */
    CalloutFrame = ((PUCALLOUT_FRAME)UserArguments) - 1;

    /* Admit everything from the callout frame up to the old stack pointer. The
       probe below covers only a pointer's worth of the frame. */
    if (!RbtSplitUserStack(CalloutFrame, OldStack - (ULONG_PTR)CalloutFrame))
        return STATUS_ACCESS_VIOLATION;

    /* Enter a SEH Block */
    _SEH2_TRY
    {
        /* Make sure it's all writable */
''')

# Query with interrupts enabled, as upstream probes, since it may fault pages
# in. Refuse as upstream does for a failed probe: interrupts off, then FALSE,
# which sends KiDispatchException on to second-chance handling.
exception = replace_once(exception, '''    /* Enable interrupts */
    _enable();

    /* Set up the user-stack */
''', '''    /* Enable interrupts */
    _enable();

    /* Reject a wrapped or foreign destination before anything is written */
    if ((Context->Rsp < sizeof(*UserStack) + 15) ||
        !RbtSplitUserStack(UserStack, sizeof(*UserStack)))
    {
        _disable();
        return FALSE;
    }

    /* Set up the user-stack */
''')

# split_exit.inc decides what an exiting client thread may free. PspExitThread
# reads its TEB here, before it waits for anything.
kill = replace_once(kill, include, include + '\n' + shared('split_exit.inc', 'thread rundown'))
kill = replace_once(kill, '''    PKAPC Apc;
    PTOKEN PrimaryToken;
    PAGED_CODE();
''', '''    PKAPC Apc;
    PTOKEN PrimaryToken;
    RBT_SPLIT_RUNDOWN Rundown;
    BOOLEAN Isolated;
    PAGED_CODE();
''')
kill = replace_once(kill, '''    KeLowerIrql(PASSIVE_LEVEL);

    /* Can't be a worker thread */
''', '''    KeLowerIrql(PASSIVE_LEVEL);

    /* From the first wait on, an isolated client's other threads can change
       this thread's TEB. Take what is needed from it now */
    Isolated = RbtSplitRundownBegin(&Rundown);

    /* Can't be a worker thread */
''')
kill = replace_once(kill, '''            if (Teb->FreeStackOnTermination)
            {
''', '''            if (Isolated)
            {
                RbtSplitRundownStack(&Rundown);
            }
            else if (Teb->FreeStackOnTermination)
            {
''')
# No service that an isolated client may call creates a debug object, so whatever
# its TEB holds is not one. Its handles are closed with the process.
kill = replace_once(kill, '''            /* Free the debug handle */
            if (Teb->DbgSsReserved[1]) ObCloseHandle(Teb->DbgSsReserved[1],
                                                     UserMode);
''', '''            /* Free the debug handle. An isolated client cannot have one */
            if (!Isolated && Teb->DbgSsReserved[1])
                ObCloseHandle(Teb->DbgSsReserved[1], UserMode);
''')
kill = replace_once(kill, '''        /* Decommit the TEB */
        MmDeleteTeb(CurrentProcess, Teb);
''', '''        /* Decommit the TEB */
        if (Isolated)
            RbtSplitRundownTeb(CurrentProcess, Teb);
        else
            MmDeleteTeb(CurrentProcess, Teb);
''')

# Win32k cannot ask the executive who is isolated without a new import, so every
# client's batch is copied and checked. What gdi32 itself writes always passes.
batch = replace_once(batch, include, include + '\n' + shared('split_gui.inc', 'batch check'))
batch = replace_once(batch, '''  ULONG GdiBatchCount = pTeb->GdiBatchCount;
''', '''  ULONG GdiBatchCount = *(volatile ULONG *)&pTeb->GdiBatchCount;
''')
batch = replace_once(batch, '''    HDC hDC = (HDC) pTeb->GdiTebBatch.HDC;

''', '''    GDI_TEB_BATCH Batch;
    HDC hDC;

    /* Drawing can wait or call back, and the client then runs. Take the whole
       batch and reset it first: what is added meanwhile is for the next flush */
    _SEH2_TRY
    {
      RtlCopyMemory(&Batch, &pTeb->GdiTebBatch, sizeof(Batch));
      pTeb->GdiTebBatch.Offset = 0;
      pTeb->GdiBatchCount = 0;
      pTeb->GdiTebBatch.HDC = 0;
    }
    _SEH2_EXCEPT(EXCEPTION_EXECUTE_HANDLER)
    {
      _SEH2_YIELD(return STATUS_SUCCESS;)
    }
    _SEH2_END;

    /* Drop a malformed batch as a whole */
    if (!gui_batch_shape((const UCHAR *)Batch.Buffer, sizeof(Batch.Buffer), GdiBatchCount))
      return STATUS_SUCCESS;
    hDC = (HDC) Batch.HDC;

''')
batch = replace_once(batch, '''      PCHAR pHdr = (PCHAR)&pTeb->GdiTebBatch.Buffer[0];
''', '''      PCHAR pHdr = (PCHAR)&Batch.Buffer[0];
''')
batch = replace_once(batch, '''           DC_UnlockDc(pDC);
       }

       // Exit and clear out for the next round.
       pTeb->GdiTebBatch.Offset = 0;
       pTeb->GdiBatchCount = 0;
       pTeb->GdiTebBatch.HDC = 0;
''', '''           DC_UnlockDc(pDC);
       }
''')

Path('usercall.c.new').write_text(usercall)
Path('except.c.new').write_text(exception)
Path('kill.c.new').write_text(kill)
Path('gdibatch.c.new').write_text(batch)
PY
