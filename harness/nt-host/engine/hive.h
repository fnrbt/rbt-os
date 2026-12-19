#pragma once

/* The order is part of the on-disk format. */
typedef enum {
    RbtSystemHive,
    RbtSoftwareHive,
    RbtDefaultHive,
    RbtHiveCount,
} RBT_HIVE_SLOT;

NTSTATUS RbtLoadHiveSet(ULONG identity, PCMHIVE hives[RbtHiveCount],
                        PBOOLEAN granted, PULONG generation);
NTSTATUS RbtWriteHiveSet(ULONG identity, ULONG generation,
                         PCMHIVE const hives[RbtHiveCount]);
BOOLEAN NTAPI RbtSaveHives(VOID);
