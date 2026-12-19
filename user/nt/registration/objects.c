/* Bootstrap the linked executive pools and phase-zero Object Manager in the
 * private hosted kernel. Only the backing pages come from RBT grants. */
#include <ntoskrnl.h>
#define NDEBUG
#include <debug.h>
#include <mm/ARM3/miarm.h>
#include "addresses.h"
#include "grants.h"

#define UPSTREAM(name) ((__typeof__(&name))VA_##name)

extern BOOLEAN NTAPI RbtBindPoolPages(PVOID nonPaged, SIZE_T nonPagedBytes,
                                      PVOID paged, SIZE_T pagedBytes);
extern LIST_ENTRY HandleTableListHead;
extern ULONG ObpInitializationPhase;
extern POBJECT_TYPE ObpObjectTypes[];

static BOOLEAN InPool(const VOID *address, SIZE_T bytes, PVOID base, SIZE_T size)
{
    return (ULONG_PTR)address - (ULONG_PTR)base <= size - bytes;
}

static BOOLEAN CheckHandleTable(PLIST_ENTRY head, const HANDLE_TABLE *table)
{
    if (!InPool(table, sizeof(*table), VA_Paged, SIZE_Paged))
        return FALSE;

    const LIST_ENTRY *link = &table->HandleTableList;
    return head->Flink == link && head->Blink == link &&
           link->Flink == head && link->Blink == head &&
           !(table->TableCode & (PAGE_SIZE - 1)) &&
           InPool((PVOID)table->TableCode, PAGE_SIZE, VA_Paged, SIZE_Paged) &&
           table->FirstFree == (1u << HANDLE_TAG_BITS) && table->HandleCount == 0 &&
           table->NextHandleNeedingPool == (LOW_LEVEL_ENTRIES << HANDLE_TAG_BITS);
}

static BOOLEAN CheckObjectType(POBJECT_TYPE type, UCHAR index, PCUNICODE_STRING name)
{
    return InPool(type, sizeof(*type), VA_NonPaged, SIZE_NonPaged) &&
           type->Index == index && (*UPSTREAM(ObpObjectTypes))[index - 1] == type &&
           InPool(type->Name.Buffer, name->Length, VA_Paged, SIZE_Paged) &&
           UPSTREAM(RtlEqualUnicodeString)(&type->Name, name, FALSE);
}

int PrepareObjects(void)
{
    if (KeGetCurrentIrql() != PASSIVE_LEVEL || *UPSTREAM(ObpInitializationPhase) != 0)
        return 111;

    PKTHREAD thread = UPSTREAM(KeGetCurrentThread)();
    LONG apcDisable = thread->CombinedApcDisable;
    PEPROCESS process = CONTAINING_RECORD(thread->ApcState.Process, EPROCESS, Pcb);

    UPSTREAM(KiInitSpinLocks)(KeGetCurrentPrcb(), 0);
    UPSTREAM(ExInitPoolLookasidePointers)();
    if (!UPSTREAM(RbtBindPoolPages)(VA_NonPaged, SIZE_NonPaged, VA_Paged, SIZE_Paged))
        return 111;

    UPSTREAM(InitializePool)(NonPagedPool, 0);
    UPSTREAM(InitializePool)(PagedPool, 0);

    UPSTREAM(ExpInitializeHandleTables)();
    PLIST_ENTRY head = UPSTREAM(HandleTableListHead);
    PHANDLE_TABLE table = UPSTREAM(ExCreateHandleTable)(NULL);
    if (!CheckHandleTable(head, table))
        return 112;
    UPSTREAM(ExDestroyHandleTable)(table, NULL);
    if (head->Flink != head || head->Blink != head ||
        thread->CombinedApcDisable != apcDisable || KeGetCurrentIrql() != PASSIVE_LEVEL)
        return 113;

    if (!UPSTREAM(ObInitSystem)() || *UPSTREAM(ObpInitializationPhase) != 1)
        return 114;

    const EPROCESS_QUOTA_BLOCK *quota = UPSTREAM(PspDefaultQuotaBlock);
    table = *UPSTREAM(ObpKernelHandleTable);
    if (process->ObjectTable != table || !CheckHandleTable(head, table) ||
        process->QuotaBlock != quota || quota->ReferenceCount != 1 || quota->ProcessCount != 1 ||
        quota->QuotaEntry[PsNonPagedPool].Limit != (SIZE_T)-1 ||
        quota->QuotaEntry[PsPagedPool].Limit != (SIZE_T)-1 ||
        quota->QuotaEntry[PsPageFile].Limit != (SIZE_T)-1 ||
        thread->CombinedApcDisable != apcDisable || KeGetCurrentIrql() != PASSIVE_LEVEL)
        return 114;

    static const UNICODE_STRING typeName = RTL_CONSTANT_STRING(L"Type");
    static const UNICODE_STRING dirName = RTL_CONSTANT_STRING(L"Directory");
    static const UNICODE_STRING linkName = RTL_CONSTANT_STRING(L"SymbolicLink");
    if (!CheckObjectType(*UPSTREAM(ObpTypeObjectType), 1, &typeName) ||
        !CheckObjectType(*UPSTREAM(ObpDirectoryObjectType), 2, &dirName) ||
        !CheckObjectType(*UPSTREAM(ObpSymbolicLinkObjectType), 3, &linkName))
        return 115;

    return 0;
}
