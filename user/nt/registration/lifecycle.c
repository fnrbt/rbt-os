#include <win32k.h>

extern DECLSPEC_IMPORT PKWIN32_SESSION_CALLOUT ExpWindowStationObjectParse;
extern DECLSPEC_IMPORT PKWIN32_SESSION_CALLOUT ExpDesktopObjectDelete;
extern DWORD gdwNOIOSectionSize;

enum { DesktopHeapBytes = 1024, ProbeSessionId = 0 };

typedef struct {
    LONG_PTR References;
    OB_DELETE_METHOD Delete;
} PRIVATE_OBJECT;

typedef struct {
    PRIVATE_OBJECT Header;
    WINSTATION_OBJECT Body;
} PRIVATE_STATION;

typedef struct {
    PRIVATE_OBJECT Header;
    DESKTOP Body;
    ULONG_PTR Heap[DesktopHeapBytes / sizeof(ULONG_PTR)];
    SIZE_T Used;
} PRIVATE_DESKTOP;

typedef struct {
    OBJECT_TYPE DesktopType;
    PRIVATE_DESKTOP Desktops[2];
} PRIVATE_SESSION;

typedef struct {
    ACCESS_STATE State;
    PWINSTATION_OBJECT Station;
    ACCESS_MASK StationAccess;
} PRIVATE_ACCESS;

C_ASSERT(FIELD_OFFSET(PRIVATE_STATION, Body) == FIELD_OFFSET(PRIVATE_DESKTOP, Body));

static PRIVATE_OBJECT *objectHeader(PVOID body)
{
    return (PRIVATE_OBJECT *)((UCHAR *)body - FIELD_OFFSET(PRIVATE_DESKTOP, Body));
}

/* Win32k's kernel imports are bound locally, not added to registration.dll's ABI. */
#define LOCAL_IMPORT(symbol, implementation) \
    __typeof__(&symbol) const __imp_##symbol = implementation

static LONG_PTR FASTCALL referenceObject(PVOID body)
{
    return ++objectHeader(body)->References;
}
LOCAL_IMPORT(ObfReferenceObject, referenceObject);

static LONG_PTR FASTCALL dereferenceObject(PVOID body)
{
    PRIVATE_OBJECT *header = objectHeader(body);
    LONG_PTR remaining = --header->References;
    if (!remaining && header->Delete)
        header->Delete(body);
    return remaining;
}
LOCAL_IMPORT(ObfDereferenceObject, dereferenceObject);

/* ObCreateObject receives the type capability. There is no directory or
 * allocator shared by stations in other images, and no arbitrary pool use. */
static NTSTATUS NTAPI createObject(KPROCESSOR_MODE attributesMode, POBJECT_TYPE type,
                                   POBJECT_ATTRIBUTES attributes, KPROCESSOR_MODE accessMode,
                                   PVOID parseContext, ULONG size, ULONG pagedCharge,
                                   ULONG nonPagedCharge, PVOID *body)
{
    PRIVATE_SESSION *session = CONTAINING_RECORD(type, PRIVATE_SESSION, DesktopType);
    if (size != sizeof(DESKTOP) || attributesMode != KernelMode || accessMode != KernelMode ||
        attributes->RootDirectory || parseContext || pagedCharge || nonPagedCharge)
        return STATUS_NOT_SUPPORTED;
    for (SIZE_T i = 0; i < ARRAYSIZE(session->Desktops); ++i)
    {
        PRIVATE_DESKTOP *slot = &session->Desktops[i];
        if (!slot->Header.References)
        {
            slot->Header.References = 1;
            slot->Header.Delete = type->TypeInfo.DeleteProcedure;
            slot->Used = 0;
            *body = &slot->Body;
            return STATUS_SUCCESS;
        }
    }
    return STATUS_INSUFFICIENT_RESOURCES;
}
LOCAL_IMPORT(ObCreateObject, createObject);

/* The headless probe has no kernel current process. Its local objects all use
 * session zero; authority comes from the explicit type, station and access state. */
static ULONG NTAPI currentSessionId(VOID)
{
    return ProbeSessionId;
}
LOCAL_IMPORT(PsGetCurrentProcessSessionId, currentSessionId);

/* The private capability is the security policy for this headless probe;
 * no OS token, handle table, security descriptor or named object is granted. */
NTSTATUS NTAPI IntAssignDesktopSecurityOnParse(PWINSTATION_OBJECT station, PDESKTOP desktop,
                                               PACCESS_STATE state)
{
    if (!state)
        return STATUS_ACCESS_DENIED;
    const PRIVATE_ACCESS *access = CONTAINING_RECORD(state, PRIVATE_ACCESS, State);
    return access->Station == station && (access->StationAccess & WINSTA_CREATEDESKTOP)
        ? STATUS_SUCCESS : STATUS_ACCESS_DENIED;
}

PWIN32HEAP UserCreateHeap(PVOID *section, PVOID *base, SIZE_T bytes)
{
    PDESKTOP body = CONTAINING_RECORD(section, DESKTOP, hsectionDesktop);
    PRIVATE_DESKTOP *slot = CONTAINING_RECORD(body, PRIVATE_DESKTOP, Body);
    if (bytes != sizeof(slot->Heap))
        return NULL;
    *section = slot;
    *base = slot->Heap;
    return (PWIN32HEAP)slot;
}

static PVOID NTAPI allocateHeap(PVOID heap, ULONG flags, SIZE_T size)
{
    PRIVATE_DESKTOP *slot = heap;
    if (size > sizeof(slot->Heap) - slot->Used)
        return NULL;
    UCHAR *allocation = (UCHAR *)slot->Heap + slot->Used;
    slot->Used += ALIGN_UP_BY(size, sizeof(ULONG_PTR));
    if (flags & HEAP_ZERO_MEMORY)
        RtlZeroMemory(allocation, size);
    return allocation;
}
LOCAL_IMPORT(RtlAllocateHeap, allocateHeap);

/* Use the pinned RTL comparison/initialization code and NT case-map data.
 * The three-level table stores UTF-16 case deltas (wine/locale.c: casemap). */
extern const USHORT _binary_casemap_bin_start[];
WCHAR NTAPI rtlUpperName(WCHAR ch) __asm__("RtlUpcaseUnicodeChar");
WCHAR NTAPI rtlUpperName(WCHAR ch)
{
    const USHORT *upper = _binary_casemap_bin_start + 2;
    return ch + upper[upper[upper[ch >> 8] + ((ch >> 4) & 15)] + (ch & 15)];
}
extern __typeof__(RtlInitUnicodeString) rtlInitName __asm__("RtlInitUnicodeString");
extern __typeof__(RtlEqualUnicodeString) rtlEqualName __asm__("RtlEqualUnicodeString");
LOCAL_IMPORT(RtlInitUnicodeString, rtlInitName);
LOCAL_IMPORT(RtlEqualUnicodeString, rtlEqualName);

BOOLEAN co_UserDestroyWindow(PVOID object)
{
    /* Section and object grants here do not confer authority over GUI windows. */
    __builtin_trap();
}

static NTSTATUS parse(PWINSTATION_OBJECT station, POBJECT_TYPE type, PCWSTR name,
                      PRIVATE_ACCESS *access, ULONG flags, PBOOLEAN created, PVOID *body)
{
    UNICODE_STRING complete, remaining;
    RtlInitUnicodeString(&complete, name);
    remaining = complete;
    WIN32_PARSEMETHOD_PARAMETERS request = {
        .ParseObject = station,
        .ObjectType = type,
        .AccessState = access ? &access->State : NULL,
        .AccessMode = KernelMode,
        .Attributes = flags,
        .CompleteName = &complete,
        .RemainingName = &remaining,
        .Context = created,
        .Object = body,
    };
    return ExpWindowStationObjectParse(&request);
}

static VOID NTAPI deleteDesktop(PVOID body)
{
    PDESKTOP desktop = body;
    /* Security failures release an object that was never linked to a station. */
    if (desktop->rpwinstaParent)
    {
        WIN32_DELETEMETHOD_PARAMETERS request = { .Object = desktop };
        if (!NT_SUCCESS(ExpDesktopObjectDelete(&request)))
            __builtin_trap();
    }
}

static int exercise(PRIVATE_SESSION *session, unsigned identity)
{
    PRIVATE_STATION station = { .Header.References = 1, .Body.dwSessionId = ProbeSessionId };
    PRIVATE_STATION other = { .Header.References = 1, .Body.dwSessionId = ProbeSessionId };
    PRIVATE_ACCESS access = { .Station = &station.Body, .StationAccess = WINSTA_CREATEDESKTOP };
    POBJECT_TYPE type = &session->DesktopType;
    PVOID body;
    BOOLEAN created;
    NTSTATUS status;
    PCWSTR name = identity & 1 ? L"\\Sessi\u00F6nOne" : L"\\Sessi\u00F6nTwo";
    PCWSTR folded = identity & 1 ? L"SESSI\u00D6NONE" : L"SESSI\u00D6NTWO";
    InitializeListHead(&station.Body.DesktopListHead);
    InitializeListHead(&other.Body.DesktopListHead);

    if (parse(&station.Body, ExWindowStationObjectType, L"", NULL, 0, NULL, &body) != STATUS_SUCCESS ||
        body != &station.Body || dereferenceObject(body) != 1)
        return 89;
    if (parse(&station.Body, type, L"", NULL, 0, NULL, &body) != STATUS_OBJECT_TYPE_MISMATCH || body ||
        parse(&station.Body, type, L"\\Outer\\Inner", NULL, 0, NULL, &body) != STATUS_OBJECT_PATH_INVALID || body ||
        parse(&station.Body, type, name, NULL, 0, NULL, &body) != STATUS_OBJECT_NAME_NOT_FOUND || body)
        return 90;
    if (parse(&other.Body, type, name, &access, 0, &created, &body) != STATUS_ACCESS_DENIED || created || body ||
        !IsListEmpty(&other.Body.DesktopListHead))
        return 91;
    status = parse(&station.Body, type, name, &access, 0, &created, &body);
    if (status != STATUS_SUCCESS || !created || body != &session->Desktops[0].Body)
        return 92;
    PDESKTOP desktop = body;
    if (desktop->rpwinstaParent != &station.Body || desktop->dwSessionId != station.Body.dwSessionId ||
        station.Header.References != 2 || !desktop->pDeskInfo ||
        desktop->pDeskInfo->pvDesktopBase != session->Desktops[0].Heap ||
        (UCHAR *)desktop->pDeskInfo->pvDesktopLimit - (UCHAR *)desktop->pDeskInfo->pvDesktopBase != DesktopHeapBytes ||
        !IsListEmpty(&desktop->PtiList) || !IsListEmpty(&desktop->ShellHookWindows))
        return 93;
    if (parse(&other.Body, type, name, NULL, 0, NULL, &body) != STATUS_OBJECT_NAME_NOT_FOUND || body ||
        parse(&station.Body, type, folded, NULL, 0, NULL, &body) != STATUS_OBJECT_NAME_NOT_FOUND || body ||
        parse(&station.Body, type, folded, NULL, OBJ_CASE_INSENSITIVE, NULL, &body) != STATUS_SUCCESS ||
        body != desktop || dereferenceObject(body) != 1)
        return 94;
    if (parse(&station.Body, type, name, &access, 0, &created, &body) != STATUS_OBJECT_NAME_COLLISION || created || body ||
        parse(&station.Body, type, folded, &access, OBJ_OPENIF | OBJ_CASE_INSENSITIVE, &created, &body) != STATUS_OBJECT_NAME_EXISTS ||
        created || body != desktop || dereferenceObject(body) != 1)
        return 95;
    status = parse(&station.Body, type, L"Spare", &access, 0, &created, &body);
    if (status != STATUS_SUCCESS || !created || body != &session->Desktops[1].Body)
        return 96;
    PDESKTOP spare = body;
    if (parse(&station.Body, type, L"Full", &access, 0, &created, &body) != STATUS_INSUFFICIENT_RESOURCES || created || body ||
        parse(&station.Body, type, name, NULL, 0, NULL, &body) != STATUS_SUCCESS || body != desktop ||
        dereferenceObject(desktop) != 1 || station.Header.References != 3 ||
        dereferenceObject(body) != 0 || station.Header.References != 2 ||
        parse(&station.Body, type, name, NULL, 0, NULL, &body) != STATUS_OBJECT_NAME_NOT_FOUND || body ||
        parse(&station.Body, type, L"Spare", NULL, 0, NULL, &body) != STATUS_SUCCESS || body != spare ||
        dereferenceObject(body) != 1)
        return 97;
    status = parse(&station.Body, type, L"Reused", &access, 0, &created, &body);
    if (status != STATUS_SUCCESS || !created || body != desktop ||
        dereferenceObject(spare) != 0 || dereferenceObject(body) != 0 ||
        station.Header.References != 1 || !IsListEmpty(&station.Body.DesktopListHead))
        return 98;

    /* A name that fits UNICODE_STRING but not this grant exercises upstream
     * initialization failure after the desktop has already been linked. */
    WCHAR oversizedName[DesktopHeapBytes / sizeof(WCHAR)];
    for (SIZE_T i = 0; i < ARRAYSIZE(oversizedName) - 1; ++i)
        oversizedName[i] = L'A';
    oversizedName[ARRAYSIZE(oversizedName) - 1] = 0;
    if (parse(&station.Body, type, oversizedName, &access, 0, &created, &body) != STATUS_NO_MEMORY ||
        created || body || !IsListEmpty(&station.Body.DesktopListHead) ||
        session->Desktops[0].Header.References != 0 || dereferenceObject(&station.Body) != 0)
        return 99;
    return 0;
}

int ProbeLifecycle(WIN32_CALLOUTS_FPNS *initial, unsigned identity)
{
    PRIVATE_SESSION session = {0};
    WIN32_CALLOUTS_FPNS calls = *initial;
    POBJECT_TYPE savedType = ExDesktopObjectType;
    DWORD savedSize = gdwNOIOSectionSize;

    /* The non-interactive heap size is configurable in upstream Win32k; give
     * this private image only the bounded heap storage available on this stack. */
    gdwNOIOSectionSize = DesktopHeapBytes / 1024;
    session.DesktopType.TypeInfo.DeleteProcedure = deleteDesktop;
    ExDesktopObjectType = &session.DesktopType;
    calls.WindowStationParseProcedure = IntWinStaObjectParse;
    calls.DesktopDeleteProcedure = IntDesktopObjectDelete;
    PsEstablishWin32Callouts(&calls);
    int result = exercise(&session, identity);
    PsEstablishWin32Callouts(initial);
    ExDesktopObjectType = savedType;
    gdwNOIOSectionSize = savedSize;
    return result;
}
