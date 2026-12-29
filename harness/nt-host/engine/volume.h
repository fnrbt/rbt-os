#pragma once

typedef struct {
    ULONG Offset, Length, ImageRva, Reserved;
    WCHAR Name[48];
} RBT_FILE;

/* The whole records that fit after the header; bootmedia.py derives the same limit.
 * The third page is mapped only if Count needs it, so never read past Count. */
#define RBT_MEDIA_PAGES 3
#define RBT_FILE_MAX ((ULONG)((RBT_MEDIA_PAGES * PAGE_SIZE - 2 * sizeof(ULONG)) / sizeof(RBT_FILE)))

typedef struct {
    ULONG Count, Reserved;
    RBT_FILE Files[RBT_FILE_MAX];
} RBT_MEDIA;

/* Optional side-by-side view of the boot comctl32.dll, for desktop boots only. All
 * zero means absent. The manifests are plain data: volume.c has their names, and
 * their ImageRva, Reserved and Name are zero. ImageIndex is an index in Files. */
#define RBT_SXS_MAGIC 0x31535853
#define RBT_SXS_COUNT 2
#define RBT_SXS_IMAGE_RVA 0x02b00000

typedef struct {
    ULONG Magic, Count, ImageIndex, Reserved;
    RBT_FILE Manifests[RBT_SXS_COUNT]; /* Version 5.82, then 6.0. */
} RBT_SXS_MEDIA;

/* One immutable page. The extension follows its last function pointer, at 0x230. */
#define RBT_BOOT_INVENTORY_BASE 0x8000e00000ULL
#define RBT_SXS_OFFSET 0x238
#define RBT_BOOT_SXS ((const RBT_SXS_MEDIA *)(RBT_BOOT_INVENTORY_BASE + RBT_SXS_OFFSET))
C_ASSERT(sizeof(RBT_SXS_MEDIA) == 240);
C_ASSERT(FIELD_OFFSET(RBT_SXS_MEDIA, Magic) == 0);
C_ASSERT(FIELD_OFFSET(RBT_SXS_MEDIA, Count) == 4);
C_ASSERT(FIELD_OFFSET(RBT_SXS_MEDIA, ImageIndex) == 8);
C_ASSERT(FIELD_OFFSET(RBT_SXS_MEDIA, Reserved) == 12);
C_ASSERT(FIELD_OFFSET(RBT_SXS_MEDIA, Manifests) == 16);
C_ASSERT(RBT_SXS_OFFSET == 0x230 + sizeof(ULONG64));
C_ASSERT(RBT_SXS_OFFSET + sizeof(RBT_SXS_MEDIA) <= PAGE_SIZE);

#define RBT_SESSION_BOOT (*(const ULONG *)0x8000e001fcULL)
#define RBT_DESKTOP_BOOT (RBT_SESSION_BOOT == 2)
#define RBT_BOOT_MEDIA_BASE 0x8000e02000ULL
#define RBT_BOOT_MEDIA ((const RBT_MEDIA *)RBT_BOOT_MEDIA_BASE)
C_ASSERT(RBT_FILE_MAX == 109);
C_ASSERT(sizeof(RBT_MEDIA) <= RBT_MEDIA_PAGES * PAGE_SIZE);
/* The NLS tables follow. */
C_ASSERT(RBT_BOOT_MEDIA_BASE + RBT_MEDIA_PAGES * PAGE_SIZE <= 0x8000e10000ULL);

/* Media and its bytes must remain immutable and resident for the life of the volume. */
BOOLEAN NTAPI RbtStartVolume(const RBT_MEDIA *media);
const RBT_FILE *NTAPI RbtImageFile(PFILE_OBJECT file);
const RBT_FILE *NTAPI RbtDataFile(PFILE_OBJECT file);
NTSTATUS NTAPI RbtReadImage(PFILE_OBJECT file, PLARGE_INTEGER offset, PVOID buffer,
                           ULONG length, PIO_STATUS_BLOCK iosb);
/* The same read without the copy: where the bytes are, and how many there are. They
 * stay there, unchanged, for the life of the volume. A length of zero only asks
 * whether this is a file of the volume that was opened with FILE_READ_DATA. */
NTSTATUS NTAPI RbtImageWindow(PFILE_OBJECT file, LONGLONG offset, ULONG length, const UCHAR **bytes, PULONG count);

/* Images on W:, in cow_section.h. RbtCowImage is true for the file object of an image
 * section made by RbtCowImageSection, also once all its handles are closed. The file
 * can't change until RbtReleaseCowImage. RbtLoadCowImage has the host map a new view
 * into the current process, and returns its offset from the client base; the caller
 * then owns the view. */
BOOLEAN RbtCowImage(PFILE_OBJECT file);
NTSTATUS RbtCowImageSection(PVOID *result, ACCESS_MASK access, POBJECT_ATTRIBUTES attrs, PLARGE_INTEGER maximum,
                            ULONG protection, ULONG allocation, PFILE_OBJECT file, HANDLE handle);
NTSTATUS RbtReadCowImage(PFILE_OBJECT file, PLARGE_INTEGER offset, PVOID buffer, ULONG length, PIO_STATUS_BLOCK iosb);
VOID RbtReleaseCowImage(PFILE_OBJECT file);
NTSTATUS RbtLoadCowImage(PFILE_OBJECT file, PULONG rva);
