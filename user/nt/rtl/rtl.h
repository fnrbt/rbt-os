#ifndef NT_RTL_BINDING_H
#define NT_RTL_BINDING_H

#include <stddef.h>
#include <stdint.h>

/* Windows-width ABI types; pointers are native-width. */
typedef unsigned char UCHAR, BOOLEAN, *PUCHAR;
typedef short SHORT;
typedef unsigned short USHORT, WCHAR, *PUSHORT;
typedef unsigned int ULONG, *PULONG;
typedef int LONG, NTSTATUS;
typedef size_t SIZE_T;
typedef uintptr_t ULONG_PTR;
typedef long long LONGLONG;
typedef unsigned long long ULONG64, ULONGLONG, *PULONGLONG, *PUINT64;
typedef void VOID, *PVOID;
typedef char *PCHAR;
typedef const char *PCSTR;
typedef const WCHAR *PCWSTR, *LPCWSTR;
typedef WCHAR *PWCHAR;
typedef struct { USHORT Length, MaximumLength; PWCHAR Buffer; } UNICODE_STRING, *PUNICODE_STRING;
typedef const UNICODE_STRING *PCUNICODE_STRING;
typedef struct { ULONG SizeOfBitMap; ULONG *Buffer; } RTL_BITMAP, *PRTL_BITMAP;
typedef signed char CCHAR;
typedef struct { ULONG StartingIndex, NumberOfBits; } RTL_BITMAP_RUN, *PRTL_BITMAP_RUN;

#define FALSE 0
#define TRUE 1
#define MAXINDEX 0xFFFFFFFF
#define MAXUSHORT 0xffffu
#define UNICODE_NULL ((WCHAR)0)
#define CONST const
#ifdef _WIN64
#define NTAPI __stdcall
#else
#define NTAPI
#define __cdecl
#define _WIN64 1 /* Same PE and ABI layouts in the x86-64 host test. */
#endif
#define FORCEINLINE static inline
#define IN
#define OUT
#define _In_
#define _In_opt_
#define _Out_
#define _In_range_(a,b)
#define __drv_aliasesMem
#define __analysis_assume(x) ((void)0)
#define ASSERT(x) ((void)0)
#define min(a,b) ((a) < (b) ? (a) : (b))
#define BitScanForward(index,mask) ((ULONG)(mask) ? (*(index) = (ULONG)__builtin_ctz((ULONG)(mask)), 1) : 0)
#define BitScanReverse(index,mask) ((ULONG)(mask) ? (*(index) = 31u - (ULONG)__builtin_clz((ULONG)(mask)), 1) : 0)
#define BitScanForward64(index,mask) ((mask) ? (*(index) = (ULONG)__builtin_ctzll(mask), 1) : 0)
#define BitScanReverse64(index,mask) ((mask) ? (*(index) = 63u - (ULONG)__builtin_clzll(mask), 1) : 0)
WCHAR NTAPI RtlUpcaseUnicodeChar(WCHAR c);
void NTAPI RtlInitializeBitMap(PRTL_BITMAP, ULONG *, ULONG);
void NTAPI RtlClearAllBits(PRTL_BITMAP);
void NTAPI RtlSetAllBits(PRTL_BITMAP);
void NTAPI RtlClearBits(PRTL_BITMAP, ULONG, ULONG);
void NTAPI RtlSetBits(PRTL_BITMAP, ULONG, ULONG);
ULONG NTAPI RtlFindSetBits(PRTL_BITMAP, ULONG, ULONG);
void NTAPI RtlInitUnicodeString(PUNICODE_STRING, PCWSTR);
LONG NTAPI RtlCompareUnicodeString(PCUNICODE_STRING, PCUNICODE_STRING, BOOLEAN);
SIZE_T NTAPI RtlCompareMemory(const void *, const void *, SIZE_T);
SIZE_T NTAPI RtlCompareMemoryUlong(void *, SIZE_T, ULONG);
void NTAPI RtlFillMemory(void *, SIZE_T, UCHAR);
void NTAPI RtlFillMemoryUlong(void *, SIZE_T, ULONG);
void NTAPI RtlFillMemoryUlonglong(void *, SIZE_T, ULONGLONG);
void NTAPI RtlMoveMemory(void *, const void *, SIZE_T);
void NTAPI RtlZeroMemory(void *, SIZE_T);
#endif
