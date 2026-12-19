#!/usr/bin/env bash
set -euo pipefail
mm=$1/mm/ARM3
(cd "$mm" && sha256sum -c --quiet - <<'EOF'
297ba2d84f9a815feaba27dbd30094995acd86256b04017d77245e4333c73da3  procsup.c
EOF
)
# One source transformation for ARM3 stacks and process address spaces.
sed -f - "$mm/procsup.c" > procsup.c.new <<'SED'
16a\
\
extern PVOID NTAPI RbtAllocateStack(BOOLEAN);\
extern VOID NTAPI RbtFreeStack(PVOID, BOOLEAN);\
extern NTSTATUS NTAPI RbtGrowStack(PKTHREAD, PVOID, ULONG);\
extern NTSTATUS NTAPI RbtMapImage(PEPROCESS, PVOID, PVOID *, PUNICODE_STRING, POBJECT_NAME_INFORMATION *);\
extern VOID RbtDropPrivate(PMMVAD);\
extern BOOLEAN NTAPI RbtAllocateProcessRoot(PULONG_PTR);\
extern VOID NTAPI RbtReleaseProcessRoot(ULONG_PTR);
172a\
    KAPC_STATE ApcState;
170,907s/KeAttachProcess(\&Process->Pcb);/KeStackAttachProcess(\&Process->Pcb, \&ApcState);/
170,907s/KeDetachProcess();/KeUnstackDetachProcess(\&ApcState);/
222c\
        RbtDropPrivate((PMMVAD)Vad);
246,251d
254,259d
272i\
\
    RbtFreeStack(StackBase, GuiStack);
272,327d
335i\
    PVOID BaseAddress;\
    PSLIST_ENTRY SListEntry;\
\
    if (!GuiStack)
335,355d
358i\
        // Use a dead stack before asking the backing allocator for one.
358,359d
370i\
    }\
\
    return RbtAllocateStack(GuiStack);
370,440d
448i\
    return RbtGrowStack(KeGetCurrentThread(), StackPointer, GrowSize);
448,528d
577a\
    KAPC_STATE ApcState;
813a\
    KAPC_STATE ApcState;
995c\
    KAPC_STATE ApcState;
997,1001d;1007,1012d
1019c\
    KeStackAttachProcess(&Process->Pcb, &ApcState);
1036,1085d;1089,1094d
1107i\
        KeUnstackDetachProcess(&ApcState);
1115,1116c\
        Status = RbtMapImage(Process, Section, &ImageBase, &FileName, AuditName);\
        if (!NT_SUCCESS(Status)) { KeUnstackDetachProcess(&ApcState); return Status; }
1144,1168d
1174c\
    KeUnstackDetachProcess(&ApcState);
1186,1188c\
    /* System and the boot idle process share the reserved root token. */\
    DirectoryTableBase[0] = 0;\
    DirectoryTableBase[1] = 0;
1221,1223c\
    PMMWSL WorkingSetList;
1236,1306c\
    WorkingSetList = ExAllocatePoolZero(NonPagedPool, PAGE_SIZE, 'swbR');\
    if (!WorkingSetList) return FALSE;\
    if (!RbtAllocateProcessRoot(&DirectoryTableBase[0])) {\
        ExFreePoolWithTag(WorkingSetList, 'swbR');\
        return FALSE;\
    }\
    DirectoryTableBase[1] = 0;\
    Process->Vm.VmWorkingSetList = WorkingSetList;
1381,1383c\
            RbtDropPrivate(Vad);
1401,1402d
1415d;1417d
1433,1477d
1482c\
    /* PspDeleteProcess cleans the VADs and detaches before reaching here. */\
    if (Process->Pcb.DirectoryTableBase[0]) {\
        RbtReleaseProcessRoot(Process->Pcb.DirectoryTableBase[0]);\
        ExFreePoolWithTag(Process->Vm.VmWorkingSetList, 'swbR');\
        Process->Vm.VmWorkingSetList = NULL;\
    }
SED
