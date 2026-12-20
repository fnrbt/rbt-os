#!/usr/bin/env bash
set -euo pipefail
mm=$1/mm/ARM3
(cd "$mm" && sha256sum -c --quiet - <<'EOF'
ab73b2f5a2864e55c9fb9c2fe3971c84a4d80ffe0f61e55a864494cce93a4ca8  virtual.c
977edcf670f4608f93b32d0ce28cbfe9fc31eee139032fd9206cc6bf20da8f13  pagfault.c
ccc0e610e311f1fc71427a36fb39e0bc5e90d099c4971b5942ab863dff13094c  section.c
84470770d8fbcb59da26d9b4704282a9d5a9d1316ef7cfb9575004cd753d8ad0  session.c
7b78b66fbbd69b2e949f7b1aeb16995e8d69cbc2d13d8909df9b7901d21bc143  vadnode.c
EOF
)
# The component supplies resident session state and working set storage.
# Preserve MmSessionCreate, IDs, process membership, bitmap and view tables.
sed '464,469d;471d;482,565d
601,617c\
    PEPROCESS Process = PsGetCurrentProcess();\
    ULONG NewFlags, Flags;\
    PMM_SESSION_SPACE SessionGlobal = MmSessionSpace;\
    NTSTATUS Status;\
    BOOLEAN Result;
676,775d;784,785d;794,795d' "$mm/session.c" > session.c.new

# Keep native section/VAD lifetime, quota, map counts and prototype PTEs.
# Replace physical page-table construction and destruction, not USER heaps.
sed -f - "$mm/section.c" > armsection.c.new <<'SED'
16a\
#include "projection.h"\
static ULONG MiRemoveFromSystemSpace(PMMSESSION, PVOID, PCONTROL_AREA *);
602,714c\
    PCONTROL_AREA ControlArea = Segment->ControlArea;\
    RbtRelease(ControlArea);
782i\
    /* A client PE is a root-owned image loan, not a pagefile projection.\
     * Ldr can unload a layout DLL while the process remains live. */\
    if (Vad->u.VadFlags.VadType == VadImageMap) {\
        extern VOID RbtDropPrivate(PMMVAD);\
        MiUnlockProcessWorkingSetUnsafe(CurrentProcess, CurrentThread);\
        RbtDropPrivate(Vad);\
        return;\
    }
793,795c\
    RbtUnproject(ControlArea, (PVOID)(Vad->StartingVpn << PAGE_SHIFT));
1130,1151c\
    Status = RbtProject(ControlArea, Base, SectionOffset->QuadPart >> PAGE_SHIFT,\
                        BYTES_TO_PAGES(*ViewSize), MM_READWRITE);\
    if (!NT_SUCCESS(Status)) {\
        KeAcquireGuardedMutex(Session->SystemSpaceViewLockPointer);\
        Buckets = MiRemoveFromSystemSpace(Session, Base, &ControlArea);\
        RtlClearBits(Session->SystemSpaceBitMap,\
                     ((ULONG_PTR)Base - (ULONG_PTR)Session->SystemSpaceViewStart) >> 16, Buckets);\
        KeReleaseGuardedMutex(Session->SystemSpaceViewLockPointer);\
        MiDereferenceControlArea(ControlArea);\
        return Status;\
    }
1548i\
    if (!RbtBack(ControlArea)) {\
        ExFreePool(ControlArea); ExFreePool(NewSegment); *Segment = NULL;\
        return STATUS_INSUFFICIENT_RESOURCES;\
    }
1940,2022c\
    KIRQL OldIrql;\
    RbtUnproject(ControlArea, BaseAddress);
2786,2798c\
    PAGED_CODE();\
    /* System views here are solely ARM3 projections, never RosMm areas. */\
    if ((ULONG_PTR)MappedBase - (ULONG_PTR)MiSystemViewStart >= MmSystemViewSize)\
        return STATUS_NOT_MAPPED_VIEW;
SED
# Private prototype arrays stand in for resident leaf tables. The native
# commit loop writes demand-zero PTEs, not present hardware translations.
sed -f - "$mm/virtual.c" > virtual.c.new <<'SED'
16a\
#include "projection.h"\
extern PMMPTE RbtLeaf(PMMVAD, ULONG_PTR);\
extern NTSTATUS RbtProtectImage(PMMVAD, ULONG_PTR, ULONG_PTR, ULONG, PULONG);
1066c\
        if (!PoolAddress) return STATUS_INSUFFICIENT_RESOURCES;
1303,1319c\
    /* No hardware MDL walk. Keep the native probes, rundown, process\
       attaches and bounded pool transfer for all copy sizes. */
1483,1616c\
    /* VirtualQuery must inspect the same section prototypes and private\
       leaves as commit and fault; RBT owns the hardware page tables. */\
    extern ULONG RbtImageProtection(PMMVAD, ULONG_PTR);\
    PMMPTE ProtoPte;\
    MMPTE TempProtoPte;\
    ULONG State = MEM_RESERVE, Protect = 0;\
    BOOLEAN DemandZeroPte = TRUE;\
    *NextVa = (PUCHAR)Va + PAGE_SIZE;\
    if (Vad->u.VadFlags.VadType == VadImageMap) {\
        *ReturnedProtect = RbtImageProtection(Vad, (ULONG_PTR)Va);\
        return *ReturnedProtect ? MEM_COMMIT : MEM_RESERVE;\
    }\
    if (Vad->u.VadFlags.PrivateMemory) {\
        PMMPTE leaf = RbtLeaf(Vad, (ULONG_PTR)Va);\
        if (leaf) {\
            *ReturnedProtect = leaf->u.Hard.Valid ? PAGE_READWRITE :\
                               leaf->u.Long ? MmProtectToValue[leaf->u.Soft.Protection] : 0;\
            return leaf->u.Long ? MEM_COMMIT : MEM_RESERVE;\
        }\
    }
1927d
2170,2172d;2174d
2251i\
    if (Vad->u.VadFlags.VadType == VadImageMap) {\
        Status = RbtProtectImage(Vad, StartingAddress, EndingAddress, NewAccessProtection, &OldProtect);\
        if (!NT_SUCCESS(Status)) goto FailPath;\
        goto ImageProtected;\
    }
2429i\
ImageProtected:
2312,2423c\
        PointerPte = RbtLeaf(Vad, StartingAddress);\
        LastPte = RbtLeaf(Vad, EndingAddress);\
        if (!PointerPte || !LastPte || (ProtectionMask & ~MM_GUARDPAGE) != MM_READWRITE) {\
            Status = STATUS_INVALID_PAGE_PROTECTION;\
        } else {\
            OldProtect = MmProtectToValue[PointerPte->u.Soft.Protection];\
            for (PMMPTE p = PointerPte; p <= LastPte; ++p) {\
                if (!p->u.Long) { Status = STATUS_NOT_COMMITTED; break; }\
                if (p->u.Hard.Valid) { Status = STATUS_INVALID_PAGE_PROTECTION; break; }\
            }\
            if (NT_SUCCESS(Status)) for (; PointerPte <= LastPte; ++PointerPte)\
                PointerPte->u.Soft.Protection = ProtectionMask;\
        }
2426a\
        if (!NT_SUCCESS(Status)) goto FailPath;
3060c\
    /* One hosted CPU, coherent WB memory. Serialize instruction fetch\
       locally without invalidating the entire machine's cache. */\
    ULONG leaf = 0;\
    __asm__ volatile ("cpuid" : "+a"(leaf) : : "rbx", "rcx", "rdx", "memory");
4479d
4989a\
        if (QuotaCharge) RbtCommit(FoundVad->ControlArea,\
            MI_GET_PROTOTYPE_PTE_FOR_VPN(FoundVad, StartingAddress >> PAGE_SHIFT),\
            ((EndingAddress - StartingAddress) >> PAGE_SHIFT) + 1);
5029,5031c\
    PointerPte = RbtLeaf(FoundVad, StartingAddress);\
    LastPte = RbtLeaf(FoundVad, EndingAddress);\
    if (!PointerPte || !LastPte || (ProtectionMask & ~MM_GUARDPAGE) != MM_READWRITE) {\
        Status = STATUS_INVALID_PAGE_PROTECTION; goto FailPath;\
    }\
    ULONG newPages = 0;\
    for (PMMPTE p = PointerPte; p <= LastPte; ++p) if (!p->u.Long) newPages++;
5038,5039s/(1 + LastPte - PointerPte)/newPages/
5050,5053d;5056,5067d;5073,5078d
5092c\
        else if (!ChangeProtection && Protect != (PointerPte->u.Hard.Valid ? PAGE_READWRITE : MmProtectToValue[PointerPte->u.Soft.Protection]))
5362i\
    if (!(FreeType & MEM_RELEASE) || (PRegionSize &&\
        ((StartingAddress >> PAGE_SHIFT) != Vad->StartingVpn || (EndingAddress >> PAGE_SHIFT) != Vad->EndingVpn))) {\
        Status = STATUS_NOT_SUPPORTED; goto FailPath;\
    }
5572c\
        extern VOID RbtDropPrivate(PMMVAD);\
        RbtDropPrivate(Vad);
SED
# RBT already holds a zeroed page for every reserved slot. Only the physical
# acquisition and PFN database operations differ for these resident leaves.
sed -f - "$mm/pagfault.c" > pagfault.c.new <<'SED'
682i\
    BOOLEAN loan = (ULONG_PTR)Address >= 0x8006800000ULL && (ULONG_PTR)Address < 0x800c000000ULL;\
    if (loan) {\
        PageFrameNumber = ((ULONG_PTR)Address - 0x8004000000ULL) >> PAGE_SHIFT;\
        NeedZero = FALSE;\
    } else
724s/MiInitializePfn/if (!loan) MiInitializePfn/
767c\
    if (HaveLock && !loan)
SED
cat >> pagfault.c.new <<'EOF'

NTSTATUS NTAPI RbtResolvePrivate(PVOID address, PMMPTE pte, BOOLEAN write)
{
    ULONG protection = pte->u.Soft.Protection;
    NTSTATUS status = MiAccessCheck(pte, write, UserMode, protection, NULL, FALSE);
    if (status == STATUS_GUARD_PAGE_VIOLATION && KeGetCurrentThread()->Teb) {
        status = MiCheckForUserStackOverflow(address, NULL);
        if (status != STATUS_PAGE_FAULT_GUARD_PAGE) return status;
        protection = pte->u.Soft.Protection;
    } else if (status != STATUS_SUCCESS) return status;
    if (protection != MM_READWRITE) return STATUS_ACCESS_VIOLATION;
    return MiResolveDemandZeroFault(address, pte, protection, PsGetCurrentProcess(), MM_NOIRQL);
}
EOF
# Confine automatic allocation to the user grant window. Publish the view
# only after address selection, still under the address creation lock.
sed -f - "$mm/vadnode.c" > vadnode.c.new <<'SED'
17a\
#include "projection.h"
20c\
#include <mm/ARM3/miavl.h>
278s/(ULONG_PTR)MM_HIGHEST_VAD_ADDRESS/0x800bffffffULL/
359i\
    if (Vad->u.VadFlags.PrivateMemory && StartingAddress != MM_SHARED_USER_DATA_VA) {\
        extern NTSTATUS RbtPrivate(PMMVAD);\
        NTSTATUS status = RbtPrivate(Vad);\
        if (!NT_SUCCESS(status)) {\
            KeReleaseGuardedMutex(&CurrentProcess->AddressCreationLock);\
            return status;\
        }\
    }\
    if (!Vad->u.VadFlags.PrivateMemory && Vad->ControlArea) {\
        NTSTATUS status = STATUS_CONFLICTING_ADDRESSES;\
        if (StartingAddress >= 0x8006800000ULL && EndingAddress < 0x800c000000ULL)\
            status = RbtProject(Vad->ControlArea, (PVOID)StartingAddress,\
                                Vad->FirstPrototypePte - Vad->ControlArea->Segment->PrototypePte,\
                                ViewSize >> PAGE_SHIFT, Vad->u.VadFlags.Protection);\
        if (!NT_SUCCESS(status)) {\
            KeReleaseGuardedMutex(&CurrentProcess->AddressCreationLock);\
            return status;\
        }\
    }
511s/(ULONG_PTR)MM_LOWEST_USER_ADDRESS/0x8006800000ULL/
623s/(ULONG_PTR)MM_LOWEST_USER_ADDRESS/0x8006800000ULL/
SED
