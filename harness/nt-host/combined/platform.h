#pragma once
#define ROOTS_WITH_LEAVES
#include "../roots/platform.h"

struct Root *open_root(void);
void finish(unsigned mode);
void arm_faults(void);
NTSTATUS DemandResolve(PVOID address, PMMPTE pte, BOOLEAN write, PEPROCESS process);
BOOLEAN resident_table_address(PVOID address);
#undef MI_IS_PAGE_TABLE_ADDRESS
#define MI_IS_PAGE_TABLE_ADDRESS(address) resident_table_address(address)
