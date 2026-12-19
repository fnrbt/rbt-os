#include "image.h"

#include "memset.c"
#include "memmove.c"

/* Use upstream's portable C memory routines, including the ULONG fills. */
#undef _M_AMD64
#include "mem.c"
#include "bitmap.c"

#include "tcslen.h"
#define wcslen rtl_wcslen

/* PE fields are already little-endian on both x86-64 targets. */
#define SWAPW(word) (word)
#define SWAPD(dword) (dword)
#define SWAPQ(qword) (qword)
#define LOWORD(value) ((USHORT)(value))
#define HIWORD(value) ((USHORT)((ULONG)(value) >> 16))
#define MAKELONG(low, high) ((ULONG)(USHORT)(low) | ((ULONG)(USHORT)(high) << 16))
#define UNREFERENCED_PARAMETER(parameter) ((void)(parameter))
#define RTL_SIZEOF_THROUGH_FIELD(type, field) (offsetof(type, field) + sizeof(((type *)0)->field))
static const PVOID MmHighestUserAddress = (PVOID)(ULONG_PTR)UINT64_C(0x000007fffffeffff);

/* This pin has checksum verification disabled; do not emit that stub. */
static BOOLEAN NTAPI LdrVerifyMappedImageMatchesChecksum(PVOID, SIZE_T, ULONG);
static NTSTATUS NTAPI RtlpImageNtHeaderEx(ULONG, PVOID, ULONG64, PIMAGE_NT_HEADERS *);
#include "image.c"

static WCHAR NTAPI RtlpUpcaseUnicodeChar(WCHAR);
#include "selected.inc"
