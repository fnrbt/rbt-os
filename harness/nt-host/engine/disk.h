#pragma once

#define RBT_DISK_NAME L"\\Device\\RbtDisk"

/* Publish the private disk if the transport reports usable media. */
BOOLEAN NTAPI RbtStartDisk(VOID);

/* Exercise lower disk IRPs without modifying the mounted volume. */
BOOLEAN NTAPI RbtDiskProof(VOID);
