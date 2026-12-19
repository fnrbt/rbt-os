#pragma once
#include <intrin.h>
unsigned long long HostReadCr8(void);
void HostWriteCr8(unsigned long long);
#define __readcr8 HostReadCr8
#define __writecr8 HostWriteCr8
#include <ntoskrnl.h>
#define NDEBUG
#include <debug.h>
#define MODULE_INVOLVED_IN_ARM3
#include <mm/ARM3/miarm.h>
#include "grants.h"

/* This leaf backend deliberately does not interpret page-directory entries.
 * The PFNs in these logical slots name delegated frames, not machine pages. */
PMMPTE RbtPte(PVOID address);
PVOID RbtAddress(PMMPTE pte);
VOID RbtStore(PMMPTE slot, MMPTE value);
VOID RbtEraseRange(PMMPTE first, SIZE_T count);
ULONG64 RbtExchange(PMMPTE slot, ULONG64 value, BOOLEAN compare, ULONG64 expected);
VOID RbtFlush(VOID);
void arm_enter(struct Root *root, void (*scenario)(struct Root *));
VOID NTAPI MiSetSystemCodeProtection(PMMPTE first, PMMPTE last, ULONG flags);

#undef MiAddressToPte
#define MiAddressToPte(va) RbtPte((PVOID)(va))
#define MiPteToAddress(pte) RbtAddress(pte)
#define KeFlushProcessTb() RbtFlush()
#define MI_WRITE_VALID_PTE(slot, value) RbtStore(slot, value)
#define MI_UPDATE_VALID_PTE(slot, value) RbtStore(slot, value)
#define MI_WRITE_INVALID_PTE(slot, value) RbtStore(slot, value)
#define MI_ERASE_PTE(slot) RbtEraseRange(slot, 1)
#undef InterlockedExchangePte
#undef InterlockedCompareExchangePte
#define InterlockedExchangePte(p, v) RbtExchange(p, v, FALSE, 0)
#define InterlockedCompareExchangePte(p, v, old) RbtExchange(p, v, TRUE, old)
