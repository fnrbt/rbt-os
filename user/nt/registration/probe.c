#include <win32k.h>

int ProbeLifecycle(WIN32_CALLOUTS_FPNS *initial, unsigned identity);

/* Private imports whose declarations are not in the Win32k headers. */
DECLSPEC_IMPORT BOOLEAN NTAPI KeRemoveSystemServiceTable(ULONG Index);
extern DECLSPEC_IMPORT PKWIN32_PROCESS_CALLOUT PspW32ProcessCallout;
extern DECLSPEC_IMPORT PKWIN32_THREAD_CALLOUT PspW32ThreadCallout;
extern DECLSPEC_IMPORT PKWIN32_JOB_CALLOUT PspW32JobCallout;
extern DECLSPEC_IMPORT PGDI_BATCHFLUSH_ROUTINE KeGdiFlushUserBatch;
extern DECLSPEC_IMPORT PKWIN32_SESSION_CALLOUT ExpWindowStationObjectParse;
extern DECLSPEC_IMPORT PKWIN32_SESSION_CALLOUT ExpWindowStationObjectDelete;
extern DECLSPEC_IMPORT PKWIN32_SESSION_CALLOUT ExpWindowStationObjectOkToClose;
extern DECLSPEC_IMPORT PKWIN32_SESSION_CALLOUT ExpDesktopObjectOkToClose;
extern DECLSPEC_IMPORT PKWIN32_SESSION_CALLOUT ExpDesktopObjectDelete;
extern DECLSPEC_IMPORT PKWIN32_SESSION_CALLOUT ExpDesktopObjectOpen;
extern DECLSPEC_IMPORT PKWIN32_SESSION_CALLOUT ExpDesktopObjectClose;
extern DECLSPEC_IMPORT PKWIN32_POWEREVENT_CALLOUT PopEventCallout;

static OBJECT_TYPE stationTypes[2], desktopTypes[2];
static ULONG_PTR services[2][2];
static ULONG counts[2][2];
static UCHAR arguments[2][2];
static ULONG pendingBatch;

static NTSTATUS NTAPI processCallout(PEPROCESS process, BOOLEAN create)
{
    return process && create ? STATUS_SUCCESS : STATUS_INVALID_PARAMETER;
}

static NTSTATUS NTAPI threadCallout(PETHREAD thread, PSW32THREADCALLOUTTYPE type)
{
    return thread && type == PsW32ThreadCalloutInitialize ? STATUS_SUCCESS : STATUS_INVALID_PARAMETER;
}

static NTSTATUS NTAPI jobCallout(PWIN32_JOBCALLOUT_PARAMETERS parameters)
{
    return (NTSTATUS)parameters->CalloutType;
}

static NTSTATUS NTAPI powerCallout(PWIN32_POWEREVENT_PARAMETERS parameters)
{
    return (NTSTATUS)parameters->Code;
}

static NTSTATUS NTAPI flushCallout(VOID)
{
    ULONG count = pendingBatch;
    pendingBatch = 0;
    return (NTSTATUS)count;
}

static NTSTATUS NTAPI readMarker(PVOID parameter)
{
    return *(const NTSTATUS *)parameter;
}

static NTSTATUS NTAPI takeMarker(PVOID parameter)
{
    NTSTATUS *marker = parameter;
    NTSTATUS status = *marker;
    *marker = STATUS_SUCCESS;
    return status;
}

static BOOLEAN matchesCallouts(const WIN32_CALLOUTS_FPNS *calls)
{
    return PspW32ProcessCallout == calls->ProcessCallout &&
           PspW32ThreadCallout == calls->ThreadCallout &&
           PspW32JobCallout == calls->JobCallout &&
           PopEventCallout == calls->PowerEventCallout &&
           KeGdiFlushUserBatch == calls->BatchFlushRoutine &&
           ExpWindowStationObjectParse == calls->WindowStationParseProcedure &&
           ExpWindowStationObjectDelete == calls->WindowStationDeleteProcedure &&
           ExpWindowStationObjectOkToClose == calls->WindowStationOkToCloseProcedure &&
           ExpDesktopObjectOkToClose == calls->DesktopOkToCloseProcedure &&
           ExpDesktopObjectDelete == calls->DesktopDeleteProcedure &&
           ExpDesktopObjectOpen == calls->DesktopOpenProcedure &&
           ExpDesktopObjectClose == calls->DesktopCloseProcedure;
}

static BOOLEAN matchesService(const KSERVICE_TABLE_DESCRIPTOR *slot,
                              PULONG_PTR base, PULONG count, ULONG limit, PUCHAR number)
{
    return slot->Base == base && slot->Count == count && slot->Limit == limit && slot->Number == number;
}

int RegistrationProbe(unsigned identity)
{
    static const WIN32_CALLOUTS_FPNS empty;
    WIN32_CALLOUTS_FPNS calls = {
        .ProcessCallout = processCallout,
        .ThreadCallout = threadCallout,
        .PowerEventCallout = powerCallout,
        .JobCallout = jobCallout,
        .BatchFlushRoutine = flushCallout,
        .DesktopOpenProcedure = readMarker,
        .DesktopOkToCloseProcedure = takeMarker,
        .DesktopCloseProcedure = readMarker,
        .DesktopDeleteProcedure = takeMarker,
        .WindowStationOkToCloseProcedure = readMarker,
        .WindowStationDeleteProcedure = takeMarker,
        .WindowStationParseProcedure = (identity & 1) ? takeMarker : readMarker,
    };
    const ULONG index = 1, flavor = identity & 1, other = flavor ^ 1;
    const KSERVICE_TABLE_DESCRIPTOR *slot = &KeServiceDescriptorTableShadow[index];
    POBJECT_TYPE station = &stationTypes[flavor], desktop = &desktopTypes[flavor];
    NTSTATUS marker = 0x51 + flavor;
    WIN32_POWEREVENT_PARAMETERS power = { .Code = (ULONG)marker };

    if (!matchesService(slot, NULL, NULL, 0, NULL) || !matchesCallouts(&empty) ||
        ExWindowStationObjectType || ExDesktopObjectType)
        return 81;
    if (KeAddSystemServiceTable(services[flavor], counts[flavor], flavor + 1,
                                arguments[flavor], SSDT_MAX_ENTRIES) ||
        KeRemoveSystemServiceTable(SSDT_MAX_ENTRIES) || KeRemoveSystemServiceTable(index))
        return 82;
    if (!KeAddSystemServiceTable(services[flavor], counts[flavor], flavor + 1, arguments[flavor], index) ||
        KeAddSystemServiceTable(services[other], NULL, other + 1, arguments[other], index) ||
        !matchesService(slot, services[flavor], counts[flavor], flavor + 1, arguments[flavor]))
        return 83;
    if (!KeRemoveSystemServiceTable(index) || !matchesService(slot, NULL, NULL, 0, NULL) ||
        KeRemoveSystemServiceTable(index))
        return 84;
    /* Leave the second registration installed. A fresh instance must not see it. */
    if (!KeAddSystemServiceTable(services[other], NULL, other + 1, arguments[other], index) ||
        !matchesService(slot, services[other], NULL, other + 1, arguments[other]))
        return 85;

    PsEstablishWin32Callouts(&calls);
    if (!matchesCallouts(&calls)) return 86;
    pendingBatch = (ULONG)marker;
    if (PopEventCallout(&power) != (NTSTATUS)power.Code ||
        KeGdiFlushUserBatch() != (NTSTATUS)power.Code || KeGdiFlushUserBatch() != 0 ||
        ExpWindowStationObjectParse(&marker) != (NTSTATUS)power.Code ||
        marker != (flavor ? STATUS_SUCCESS : (NTSTATUS)power.Code))
        return 87;

    /* Only test the type metadata write; this does not create OB objects. */
    ExWindowStationObjectType = station;
    ExDesktopObjectType = desktop;
    desktop->TypeInfo.ValidAccessMask = flavor + 1;
    if (!NT_SUCCESS(InitWindowStationImpl()) ||
        station->TypeInfo.DefaultNonPagedPoolCharge != sizeof(WINSTATION_OBJECT) ||
        station->TypeInfo.ValidAccessMask != WINSTA_ACCESS_ALL ||
        station->TypeInfo.GenericMapping.GenericRead != WINSTA_READ ||
        station->TypeInfo.GenericMapping.GenericWrite != WINSTA_WRITE ||
        station->TypeInfo.GenericMapping.GenericExecute != WINSTA_EXECUTE ||
        station->TypeInfo.GenericMapping.GenericAll != WINSTA_ACCESS_ALL ||
        ExWindowStationObjectType != station || ExDesktopObjectType != desktop ||
        desktop->TypeInfo.ValidAccessMask != flavor + 1)
        return 88;
    return ProbeLifecycle(&calls, identity);
}
