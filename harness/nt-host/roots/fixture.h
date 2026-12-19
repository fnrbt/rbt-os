#pragma once
#include "../paging/grants.h"

enum {
    PageBytes = 4096, SystemSlots = 4, HyperSlots = 256,
    AliasSlots = SystemSlots + HyperSlots,
    ParentRoot = 1, FirstRoot, FirstPdpt, FirstWs, SecondRoot, SecondPdpt, SecondWs,
    KernelA, KernelB, FirstPd, FirstPt, SecondPd, SecondPt,
#ifdef ROOTS_WITH_LEAVES
    FirstUserPdpt, FirstUserPd, FirstUserPt,
    SecondUserPdpt, SecondUserPd, SecondUserPt,
    DataFirst,
#ifdef HOST_NATIVE_PROCESS
    DataLast = DataFirst + 7,
#else
    DataLast = DataFirst + 3,
#endif
    MaxPfn = DataLast,
#else
    MaxPfn = SecondPt,
#endif
    Slots = AliasSlots + MaxPfn,
    GrantRead = 1, GrantWrite = 2,
};

#define ROOTS_SYSV __attribute__((sysv_abi))
void ROOTS_SYSV roots_install_pcr(void *pcr);
void ROOTS_SYSV roots_retarget(struct Root *root, unsigned slot, unsigned long long pfn);
void ROOTS_SYSV roots_expect_guard(void *address);
void __attribute__((ms_abi)) roots_run(struct Root *root);
