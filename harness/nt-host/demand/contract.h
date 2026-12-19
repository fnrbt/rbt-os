#pragma once

struct Root;

enum { DemandPage = 4096 };
enum DemandSlot { SlotWritable, SlotReadOnly, SlotExhausted, SlotSystem, SlotCount = SlotSystem + 2 };
enum DemandFrame { FrameWritable = 1, FrameReadOnly, FrameTable };
#define DEMAND_RESOLVED 0x00000111u
#define DEMAND_DENIED 0xc0000005u
#define DEMAND_EXHAUSTED 0xc0000017u

void __attribute__((sysv_abi)) demand_install_pcr(void *pcr);
void __attribute__((ms_abi)) demand_init(struct Root *root);
unsigned __attribute__((ms_abi)) demand_fault(void *address, unsigned write);
