/* Appended to the private copy of pagfault.c to reach its two static entry
 * points without changing either body. Not a replacement for MmAccessFault. */
NTSTATUS DemandResolve(PVOID address, PMMPTE pte, BOOLEAN write, PEPROCESS process)
{
    MMPTE original = *pte;
    ULONG protection = original.u.Hard.Valid ? 0 : original.u.Soft.Protection;
    if (!original.u.Hard.Valid &&
        ((protection != MM_READONLY && protection != MM_READWRITE) ||
         original.u.Long != ((ULONG64)protection << MM_PTE_SOFTWARE_PROTECTION_BITS)))
        grant_fail("fault is not on a resident, private demand-zero leaf");

    NTSTATUS status = MiAccessCheck(pte, write, UserMode, protection, NULL, FALSE);
    if (status != STATUS_SUCCESS)
        return status;
    if (original.u.Hard.Valid)
        grant_fail("host fault on an NT leaf which already permits access");
    return MiResolveDemandZeroFault(address, pte, protection, process, MM_NOIRQL);
}
