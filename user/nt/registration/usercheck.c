/* Inspect the private hosted USER state after DriverEntry succeeds, before
 * CSRSS starts any USER threads. Atom lookups use the genuine RTL reader. */
#include <win32k.h>
#include "addresses.h"
#include "grants.h"

#define UPSTREAM(name) ((__typeof__(&name))VA_##name)

static BOOLEAN InGrant(const VOID *ptr, SIZE_T bytes, const VOID *base, SIZE_T size)
{
    return bytes <= size && (ULONG_PTR)ptr - (ULONG_PTR)base <= size - bytes;
}

static BOOLEAN InNonPagedPool(const VOID *ptr, SIZE_T bytes)
{
    return InGrant(ptr, bytes, VA_NonPaged, SIZE_NonPaged);
}

static BOOLEAN EmptyList(const LIST_ENTRY *head)
{
    return head->Flink == head && head->Blink == head;
}

static BOOLEAN CheckHandleTable(const SERVERINFO *info)
{
    const USER_HANDLE_TABLE *table = *(PUSER_HANDLE_TABLE *)VA_gHandleTable;
    const INT count = 4 * 1024; /* UserCreateHandleTable's initial capacity */
    return InGrant(table, sizeof(*table), VA_UserHeap, SIZE_UserHeap) &&
           table->allocated_handles == count && !table->nb_handles &&
           !table->freelist && !info->cHandleEntries &&
           InGrant(table->handles, count * sizeof(*table->handles), VA_UserHeap, SIZE_UserHeap);
}

static BOOLEAN CheckAtomTable(PRTL_ATOM_TABLE table)
{
    const ULONG buckets = 37;
    return InNonPagedPool(table, FIELD_OFFSET(RTL_ATOM_TABLE, Buckets) +
                                 buckets * sizeof(table->Buckets[0])) &&
           table->Signature == 'motA' && table->NumberOfBuckets == buckets &&
           InGrant(table->ExHandleTable, sizeof(*table->ExHandleTable), VA_Paged, SIZE_Paged);
}

static BOOLEAN LookupAtom(PRTL_ATOM_TABLE table, PWSTR name, RTL_ATOM expected)
{
    RTL_ATOM actual;
    return expected >= 0xc000 &&
           NT_SUCCESS(UPSTREAM(RtlLookupAtomInAtomTable)(table, name, &actual)) &&
           actual == expected;
}

static int CheckAtoms(const SERVERINFO *info)
{
    PRTL_ATOM_TABLE session = *(PRTL_ATOM_TABLE *)VA_gAtomTable;
    PRTL_ATOM_TABLE executive = *(PRTL_ATOM_TABLE *)VA_GlobalAtomTable;
    PWSTR const *controls = VA_ControlsList;
    /* Observer image literals may be in the first 64 KiB of a 4 GiB region,
     * which this RTL's integer-atom test mistakes for low-word-only values. */
    WCHAR message[] = L"Message";
    WCHAR contextHelp[] = L"SysCH";
    WCHAR windowObject[] = L"SysWNDO";

    if (session == executive || !CheckAtomTable(session)) return 157;
    if (!CheckAtomTable(executive)) return 158;
    if (!LookupAtom(session, message, info->atomSysClass[ICLS_HWNDMESSAGE])) return 159;
    if (!LookupAtom(session, contextHelp, info->atomContextHelpIdProp)) return 160;
    if (!LookupAtom(executive, windowObject, *(ATOM *)VA_AtomWndObj)) return 161;
    if (UPSTREAM(RtlLookupAtomInAtomTable)(session, windowObject, NULL) != STATUS_OBJECT_NAME_NOT_FOUND)
        return 162;

    for (ULONG i = 0; i < ICLS_DESKTOP; ++i)
        if (!LookupAtom(session, controls[i], info->atomSysClass[i]))
            return 163 + i;

    /* These are integer class atoms, not strings in the hash table. */
    return info->atomSysClass[ICLS_MENU] == 32768 &&
           info->atomSysClass[ICLS_DESKTOP] == 32769 &&
           info->atomSysClass[ICLS_DIALOG] == 32770 &&
           info->atomSysClass[ICLS_SWITCH] == 32771 &&
           info->atomSysClass[ICLS_ICONTITLE] == 32772 &&
           info->atomSysClass[ICLS_TOOLTIPS] == 32774 ? 0 : 152;
}

static BOOLEAN CheckLookaside(const PAGED_LOOKASIDE_LIST *lookaside, SIZE_T entrySize)
{
    return InNonPagedPool(lookaside, sizeof(*lookaside)) &&
           lookaside->L.Type == PagedPool && lookaside->L.Tag == TAG_USRMSG &&
           lookaside->L.Size == entrySize && lookaside->L.Allocate && lookaside->L.Free &&
           lookaside->L.ListEntry.Flink && lookaside->L.ListEntry.Blink;
}

static BOOLEAN CheckMessageQueues(void)
{
    const PAGED_LOOKASIDE_LIST *post = *(PPAGED_LOOKASIDE_LIST *)VA_pgMessageLookasideList;
    const PAGED_LOOKASIDE_LIST *send = *(PPAGED_LOOKASIDE_LIST *)VA_pgSendMsgLookasideList;
    return EmptyList(VA_usmList) &&
           CheckLookaside(post, sizeof(USER_MESSAGE)) &&
           CheckLookaside(send, sizeof(USER_SENT_MESSAGE));
}

static BOOLEAN CheckTimers(void)
{
    const ULONG bits = 32768 - 256; /* IDs 256 through 32767 */
    const ULONG words = bits / (sizeof(ULONG) * 8);
    const RTL_BITMAP *bitmap = VA_WindowLessTimersBitMap;
    const KTIMER *master = *(PKTIMER *)VA_MasterTimer;
    const ERESOURCE *lock = VA_TimerLock;

    if (!EmptyList(VA_TimersListHead) || !lock->SystemResourcesList.Flink ||
        !lock->SystemResourcesList.Blink || bitmap->SizeOfBitMap != bits ||
        !InNonPagedPool(bitmap->Buffer, words * sizeof(*bitmap->Buffer)) ||
        !InNonPagedPool(master, sizeof(*master)) ||
        master->Header.Type != TimerNotificationObject || master->Header.SignalState ||
        master->Header.Inserted || !EmptyList(&master->Header.WaitListHead))
        return FALSE;

    for (ULONG i = 0; i < words; ++i)
        if (bitmap->Buffer[i])
            return FALSE;

    return TRUE;
}

static BOOLEAN CheckSysParams(void)
{
    const SPIVALUES *values = VA_gspv;
    return *(BOOL *)VA_gbSpiInitialized &&
           values->ncm.cbSize == sizeof(values->ncm) && values->mm.cbSize == sizeof(values->mm) &&
           values->im.cbSize == sizeof(values->im) && values->filterkeys.cbSize == sizeof(values->filterkeys);
}

static BOOLEAN CheckObjectType(const OBJECT_TYPE *type, PCUNICODE_STRING name,
                               ULONG bodySize, const GENERIC_MAPPING *access)
{
    POBJECT_TYPE const *types = VA_ObpObjectTypes;
    if (!InNonPagedPool(type, sizeof(*type)) || !type->Index || type->Index > 32 ||
        types[type->Index - 1] != type || type->Name.Length != name->Length ||
        !InGrant(type->Name.Buffer, name->Length, VA_Paged, SIZE_Paged) ||
        !UPSTREAM(RtlEqualUnicodeString)(&type->Name, name, FALSE))
        return FALSE;

    const OBJECT_TYPE_INITIALIZER *init = &type->TypeInfo;
    return init->PoolType == NonPagedPool && init->SecurityRequired &&
           init->DefaultNonPagedPoolCharge == bodySize && init->ValidAccessMask == access->GenericAll &&
           init->GenericMapping.GenericRead == access->GenericRead &&
           init->GenericMapping.GenericWrite == access->GenericWrite &&
           init->GenericMapping.GenericExecute == access->GenericExecute &&
           init->GenericMapping.GenericAll == access->GenericAll;
}

static BOOLEAN CheckDesktopTypes(void)
{
    static const UNICODE_STRING stationName = RTL_CONSTANT_STRING(L"WindowStation");
    static const UNICODE_STRING desktopName = RTL_CONSTANT_STRING(L"Desktop");
    static const GENERIC_MAPPING stationAccess = { WINSTA_READ, WINSTA_WRITE, WINSTA_EXECUTE, WINSTA_ACCESS_ALL };
    static const GENERIC_MAPPING desktopAccess = { DESKTOP_READ, DESKTOP_WRITE, DESKTOP_EXECUTE, DESKTOP_ALL_ACCESS };
    const OBJECT_TYPE *station = *(POBJECT_TYPE *)VA_ExWindowStationObjectType;
    const OBJECT_TYPE *desktop = *(POBJECT_TYPE *)VA_ExDesktopObjectType;
    const KEVENT *started = *(PKEVENT *)VA_gpDesktopThreadStartedEvent;

    return CheckObjectType(station, &stationName, sizeof(WINSTATION_OBJECT), &stationAccess) &&
           CheckObjectType(desktop, &desktopName, sizeof(DESKTOP), &desktopAccess) &&
           InNonPagedPool(started, sizeof(*started)) &&
           started->Header.Type == EventSynchronizationObject && !started->Header.SignalState &&
           EmptyList(&started->Header.WaitListHead);
}

int CheckUser(void)
{
    const SERVERINFO *info = *(PSERVERINFO *)VA_gpsi;
    if (!InGrant(info, sizeof(*info), VA_UserHeap, SIZE_UserHeap) || !CheckHandleTable(info))
        return 151;
    int status = CheckAtoms(info);
    if (status) return status;
    if (!CheckMessageQueues())
        return 153;
    if (!CheckTimers())
        return 154;
    if (!CheckSysParams())
        return 155;
    if (!CheckDesktopTypes())
        return 156;
    return 0;
}
