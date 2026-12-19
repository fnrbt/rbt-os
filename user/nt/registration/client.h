#pragma once

/* Shared by the hosted driver probe and the kernel. Slots and grant tuples
 * identify a raw image file and its fixed, non-executable kernel mirror. */
enum RBT_IMAGE_SLOT {
    RbtImageCsrss,
    RbtImageNtdll,
    RbtImageCsrsrv,
    RbtImageBasesrv,
    RbtImageWinsrv,
    RbtImageAdvapi32,
    RbtImageAdvapi32Vista,
    RbtImageGdi32,
    RbtImageKernel32,
    RbtImageKernel32Vista,
    RbtImageMsvcrt,
    RbtImageNtdllVista,
    RbtImageRpcrt4,
    RbtImageUser32,
    RbtImageWs2_32,
    RbtImageWs2help,
    RbtImageCount
};
#define RBT_FIRST_KNOWN_DLL RbtImageCsrsrv

typedef struct {
    PVOID Raw;
    ULONG RawBytes;
    PVOID Base;
    ULONG ViewBytes;
} RBT_IMAGE_GRANT;

typedef int (*RBT_CHECK_GUI)(PVOID, PVOID);
extern int NTAPI RbtClient(const RBT_IMAGE_GRANT Grants[RbtImageCount],
                           PVOID KernelStack, PVOID UserStack, RBT_CHECK_GUI Check, BOOLEAN Launch);

/* One kernel-side mirror per grant. Application text is never executable here. */
#define RBT_PEB ((PVOID)0x80019c0000ULL)
#define RBT_TEB ((PVOID)0x80019c1000ULL)
#define RBT_API_TEB ((PVOID)0x80019c5000ULL)
#define RBT_SB_TEB ((PVOID)0x80019c7000ULL)
extern PVOID NTAPI RbtTebGrant(VOID);

static inline BOOLEAN RbtIsClientTeb(PVOID Teb)
{
    return Teb == RBT_TEB || Teb == RBT_API_TEB || Teb == RBT_SB_TEB;
}
C_ASSERT(sizeof(PEB) <= PAGE_SIZE);
C_ASSERT(sizeof(TEB) <= 2 * PAGE_SIZE);

extern NTSTATUS NTAPI RbtMapNls(PVOID, PEPROCESS, PVOID *, ULONG_PTR, SIZE_T,
                               PLARGE_INTEGER, PSIZE_T, SECTION_INHERIT, ULONG, ULONG);
extern __typeof__(RbtMapNls) RbtMapImage;
extern NTSTATUS NTAPI RbtMapKnownDll(PVOID, PEPROCESS, PVOID *, PSIZE_T);
extern int NTAPI RbtCheckNlsMap(VOID);
extern NTSTATUS NTAPI RbtKnownDlls(VOID);
extern BOOLEAN NTAPI RbtIsKnownDll(PCUNICODE_STRING);
extern NTSTATUS NTAPI RbtImageSection(ULONG, PVOID, ULONG, PHANDLE);
extern NTSTATUS NTAPI RbtBindImage(ULONG, HANDLE, PVOID, SIZE_T);
extern BOOLEAN NTAPI RbtAcquireMirror(PEPROCESS, PULONG_PTR);
extern VOID NTAPI RbtReleaseMirror(PEPROCESS);
extern BOOLEAN NTAPI RbtPrivateVad(ULONG_PTR, ULONG_PTR);
