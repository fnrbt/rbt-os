
/* Keep the original class handler private in the stock sysinfo unit. */
NTSTATUS NTAPI HostNtQuerySystemInformation(SYSTEM_INFORMATION_CLASS kind,
                                           PVOID data, ULONG size, PULONG returned)
{
    if (kind != SystemBasicInformation) return STATUS_INVALID_INFO_CLASS;
    ULONG required;
    NTSTATUS status = QSISystemBasicInformation(data, size, &required);
    if (returned) *returned = required;
    return status;
}
