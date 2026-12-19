#pragma once
#include "../paging/platform.h"
#include "fixture.h"

/* The canonical recursive view is not addressable from Linux user mode. */
PMMPTE RbtPxe(PVOID address);
#define MiAddressToPxe(address) RbtPxe(address)

/* Keep the real system PTE allocator's relative offsets, but in hosted storage. */
extern MMPTE HostedSystemPtes[SystemSlots];
#undef MI_SYSTEM_PTE_BASE
#define MI_SYSTEM_PTE_BASE HostedSystemPtes

/* procsup writes the replacement PTE directly, then invalidates its alias. */
void RbtInvalidate(PVOID address);
#define __invlpg(address) RbtInvalidate(address)
