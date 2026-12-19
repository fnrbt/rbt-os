#ifndef NT_RTL_IMAGE_H
#define NT_RTL_IMAGE_H

#include "rtl.h"

#define FIELD_OFFSET(type, field) offsetof(type, field)
#define _ANONYMOUS_UNION
#define _ANONYMOUS_STRUCT
#define DUMMYUNIONNAME
#define DUMMYUNIONNAME2
#define DUMMYSTRUCTNAME
#define DUMMYSTRUCTNAME2
#define ANYSIZE_ARRAY 1
typedef char CHAR;
#include <ntimage.h>

_Static_assert(sizeof(void *) == 8 && __BYTE_ORDER__ == __ORDER_LITTLE_ENDIAN__,
    "64-bit little-endian image helpers");
_Static_assert(sizeof(IMAGE_DOS_HEADER) == 64 && sizeof(IMAGE_FILE_HEADER) == 20 &&
    sizeof(IMAGE_OPTIONAL_HEADER64) == 240 && sizeof(IMAGE_NT_HEADERS) == 264 &&
    sizeof(IMAGE_SECTION_HEADER) == 40, "Win64 PE layout");

#define STATUS_SUCCESS ((NTSTATUS)0)
#define STATUS_INVALID_PARAMETER ((NTSTATUS)0xc000000d)
#define STATUS_INVALID_IMAGE_FORMAT ((NTSTATUS)0xc000007b)
#define RTL_IMAGE_NT_HEADER_EX_FLAG_NO_RANGE_CHECK 1u

/* Relocation tags from ReactOS winnt_old.h (not in the DDK ntimage.h). */
#define IMAGE_REL_BASED_ABSOLUTE 0
#define IMAGE_REL_BASED_HIGH 1
#define IMAGE_REL_BASED_LOW 2
#define IMAGE_REL_BASED_HIGHLOW 3
#define IMAGE_REL_BASED_HIGHADJ 4
#define IMAGE_REL_BASED_MIPS_JMPADDR 5
#define IMAGE_REL_BASED_DIR64 10

/* FreeLoader binding: trusted readable views, no SEH or full PE validation. */
NTSTATUS NTAPI RtlImageNtHeaderEx(ULONG, PVOID, ULONG64, PIMAGE_NT_HEADERS *);
PIMAGE_NT_HEADERS NTAPI RtlImageNtHeader(PVOID);
PVOID NTAPI RtlImageDirectoryEntryToData(PVOID, BOOLEAN, USHORT, PULONG);
PIMAGE_SECTION_HEADER NTAPI RtlImageRvaToSection(PIMAGE_NT_HEADERS, PVOID, ULONG);
PVOID NTAPI RtlImageRvaToVa(PIMAGE_NT_HEADERS, PVOID, ULONG, PIMAGE_SECTION_HEADER *);
PIMAGE_BASE_RELOCATION NTAPI LdrProcessRelocationBlockLongLong(ULONG_PTR, ULONG, PUSHORT, LONGLONG);
ULONG NTAPI LdrRelocateImage(PVOID, PCSTR, ULONG, ULONG, ULONG);
ULONG NTAPI LdrRelocateImageWithBias(PVOID, LONGLONG, PCSTR, ULONG, ULONG, ULONG);

#endif
