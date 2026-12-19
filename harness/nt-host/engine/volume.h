#pragma once

#define RBT_FILE_MAX 64

typedef struct {
    ULONG Offset, Length, ImageRva, Reserved;
    WCHAR Name[48];
} RBT_FILE;

typedef struct {
    ULONG Count, Reserved;
    RBT_FILE Files[RBT_FILE_MAX];
} RBT_MEDIA;

#define RBT_SESSION_BOOT (*(const ULONG *)0x8000e001fcULL)
#define RBT_DESKTOP_BOOT (RBT_SESSION_BOOT == 2)
#define RBT_BOOT_MEDIA ((const RBT_MEDIA *)0x8000e02000ULL)
C_ASSERT(sizeof(RBT_MEDIA) <= 2 * PAGE_SIZE);

/* Media and its bytes must remain immutable and resident for the life of the volume. */
BOOLEAN NTAPI RbtStartVolume(const RBT_MEDIA *media);
const RBT_FILE *NTAPI RbtImageFile(PFILE_OBJECT file);
const RBT_FILE *NTAPI RbtDataFile(PFILE_OBJECT file);
NTSTATUS NTAPI RbtReadImage(PFILE_OBJECT file, PLARGE_INTEGER offset, PVOID buffer,
                           ULONG length, PIO_STATUS_BLOCK iosb);
