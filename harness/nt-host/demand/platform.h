#pragma once
#include "../paging/platform.h"
#include "contract.h"

PMMPTE DemandPteBase(VOID);
#undef MI_SYSTEM_PTE_BASE
#define MI_SYSTEM_PTE_BASE DemandPteBase()
#undef MI_IS_PAGE_TABLE_ADDRESS
#define MI_IS_PAGE_TABLE_ADDRESS(address) \
    ((ULONG_PTR)(address) - (ULONG_PTR)DemandPteBase() < SlotCount * sizeof(MMPTE))

NTSTATUS DemandResolve(PVOID address, PMMPTE pte, BOOLEAN write, PEPROCESS process);
