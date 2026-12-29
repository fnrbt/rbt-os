#include <ntoskrnl.h>
#define NDEBUG
#include <debug.h>
#define MODULE_INVOLVED_IN_ARM3
#include <mm/ARM3/miarm.h>

#define SESSION_START 0x8005000000ULL
#define SESSION_END   0x8006000000ULL
#define USER_START    0x8006800000ULL
#define USER_END      0x800c000000ULL

#define PROVE(test) do { \
    if (!(test)) { \
        DbgPrint("RBT section proof:%u: %s\n", (unsigned)__LINE__, #test); \
        return FALSE; \
    } \
} while (0)

static BOOLEAN section_status(PCSTR operation, NTSTATUS status)
{
    if (NT_SUCCESS(status)) return TRUE;
    DbgPrint("RBT section proof: %s failed: 0x%08lx\n", operation, (ULONG)status);
    return FALSE;
}

static BOOLEAN create_section(ULONG attributes, SIZE_T size, PVOID *section)
{
    LARGE_INTEGER maximum;
    maximum.QuadPart = size;
    PROVE(section_status("MmCreateSection", MmCreateSection(section,
                          SECTION_MAP_READ | SECTION_MAP_WRITE, NULL, &maximum,
                          PAGE_READWRITE, attributes, NULL, NULL)));
    PROVE(!MiIsRosSectionObject(*section));
    return TRUE;
}

static BOOLEAN view_in_window(PVOID base, SIZE_T size, ULONG_PTR start, ULONG_PTR end)
{
    ULONG_PTR address = (ULONG_PTR)base;
    return (address % MM_VIRTMEM_GRANULARITY == 0 &&
            address >= start && address <= end - size);
}

static BOOLEAN views_disjoint(PVOID a, SIZE_T aSize, PVOID b, SIZE_T bSize)
{
    ULONG_PTR first = (ULONG_PTR)a, second = (ULONG_PTR)b;
    return first + aSize <= second || second + bSize <= first;
}

static BOOLEAN map_session(PVOID section, SIZE_T size, PVOID *base)
{
    SIZE_T actual = size;
    PROVE(section_status("MmMapViewInSessionSpace",
                          MmMapViewInSessionSpace(section, base, &actual)));
    PROVE(actual == size && view_in_window(*base, size, SESSION_START, SESSION_END));
    return TRUE;
}

static BOOLEAN map_readonly(PVOID section, PEPROCESS process, SIZE_T offset,
                            SIZE_T size, PVOID *base)
{
    LARGE_INTEGER sectionOffset;
    SIZE_T actual = size;
    PVOID requested = *base;
    sectionOffset.QuadPart = offset;
    PROVE(section_status("MmMapViewOfSection", MmMapViewOfSection(section, process,
                          base, 0, 0, &sectionOffset, &actual, ViewUnmap,
                          SEC_NO_CHANGE, PAGE_READONLY)));
    PROVE(actual == size && sectionOffset.QuadPart == (LONGLONG)offset);
    PROVE((!requested || *base == requested) &&
          view_in_window(*base, size, USER_START, USER_END));
    return TRUE;
}

static BOOLEAN commit_readonly(PVOID page)
{
    PVOID base = page;
    SIZE_T size = PAGE_SIZE;
    PROVE(section_status("ZwAllocateVirtualMemory", ZwAllocateVirtualMemory(NtCurrentProcess(),
                          &base, 0, &size, MEM_COMMIT, PAGE_READONLY)));
    PROVE(base == page && size == PAGE_SIZE);
    return TRUE;
}

static BOOLEAN release_section(PVOID section, PEPROCESS process, PVOID readOnly, PVOID session)
{
    PROVE(section_status("MmUnmapViewOfSection", MmUnmapViewOfSection(process, readOnly)));
    PROVE(section_status("MmUnmapViewInSessionSpace", MmUnmapViewInSessionSpace(session)));
    PROVE(((PSECTION)section)->Segment->ControlArea->NumberOfMappedViews == 0);
    ObDereferenceObject(section);
    return TRUE;
}

static ULONG read_word(const VOID *base, SIZE_T offset)
{
    return *(const volatile ULONG *)((const UCHAR *)base + offset);
}

static VOID write_word(PVOID session, SIZE_T offset, ULONG value)
{
    *(volatile ULONG *)((PUCHAR)session + offset) = value;
}

static BOOLEAN zero_page(const VOID *base, SIZE_T offset)
{
    for (SIZE_T i = 0; i < PAGE_SIZE; i += sizeof(ULONG)) {
        if (read_word(base, offset + i) != 0) return FALSE;
    }
    return TRUE;
}

static ULONG committed_pages(PVOID section)
{
    return ((PSECTION)section)->Segment->NumberOfCommittedPages;
}

/* What GlobalMemoryStatusEx divides by and subtracts, from where it gets them. */
static BOOLEAN query_memory(SIZE_T *available)
{
    SYSTEM_BASIC_INFORMATION basic;
    SYSTEM_PERFORMANCE_INFORMATION performance;
    PROVE(section_status("SystemBasicInformation", ZwQuerySystemInformation(SystemBasicInformation,
                          &basic, sizeof(basic), NULL)));
    PROVE(section_status("SystemPerformanceInformation", ZwQuerySystemInformation(SystemPerformanceInformation,
                          &performance, sizeof(performance), NULL)));
    PROVE(basic.NumberOfPhysicalPages && performance.AvailablePages <= basic.NumberOfPhysicalPages);
    PROVE((SIZE_T)performance.AvailablePages + performance.CommittedPages == basic.NumberOfPhysicalPages);
    PROVE(performance.CommitLimit == basic.NumberOfPhysicalPages);
    *available = performance.AvailablePages;
    return TRUE;
}

/* The whole backing is charged at once, even if it is only reserved. */
static BOOLEAN prove_memory(SIZE_T size)
{
    SIZE_T before, during, after;
    PVOID section;
    PROVE(query_memory(&before));
    PROVE(create_section(SEC_RESERVE, size, &section));
    PROVE(query_memory(&during));
    ObDereferenceObject(section);
    PROVE(query_memory(&after));
    PROVE(before - during == size / PAGE_SIZE && after == before);
    return TRUE;
}

BOOLEAN NTAPI RbtProveSections(ULONG identity)
{
    const SIZE_T offset = MM_VIRTMEM_GRANULARITY;
    const SIZE_T size = 3 * MM_VIRTMEM_GRANULARITY;
    const ULONG firstValue = 0x52420000u | (identity & 0xffffu);
    const ULONG sparseValue = firstValue ^ 0x01000000u;
    const ULONG newValue = firstValue ^ 0x02000000u;
    const ULONG privateValue = firstValue ^ 0x03000000u;
    PEPROCESS process = PsGetCurrentProcess();
    PVOID section, session, readOnly = NULL;

    PROVE(prove_memory(size));
    PROVE(create_section(SEC_RESERVE | 1, size, &section));
    PROVE(map_session(section, size, &session));
    PROVE(map_readonly(section, process, 0, size, &readOnly));
    PROVE(committed_pages(section) == 0);

    PROVE(commit_readonly(readOnly));
    PROVE(committed_pages(section) == 1);
    write_word(session, 0, firstValue);
    PROVE(read_word(readOnly, 0) == firstValue);

    PVOID sparse = (PUCHAR)readOnly + offset;
    PROVE(commit_readonly(sparse));
    PROVE(committed_pages(section) == 2);
    write_word(session, offset, sparseValue);
    PROVE(commit_readonly(readOnly) && commit_readonly(sparse));
    PROVE(committed_pages(section) == 2);
    PROVE(read_word(readOnly, 0) == firstValue && read_word(readOnly, offset) == sparseValue);

    /* Reuse the same user VA so a stale zero-offset alias cannot pass. */
    PROVE(section_status("MmUnmapViewOfSection", MmUnmapViewOfSection(process, readOnly)));
    PROVE(map_readonly(section, process, offset, size - offset, &readOnly));
    PROVE(read_word(readOnly, 0) == sparseValue);
    write_word(session, offset, newValue);
    PROVE(read_word(readOnly, 0) == newValue && committed_pages(section) == 2);
    PROVE(release_section(section, process, readOnly, session));

    /* Reuse the released range with a new backing. Neither dirtied page may
     * survive destruction, and SEC_COMMIT must need no explicit commits. */
    PROVE(create_section(SEC_COMMIT, size, &section));
    PROVE(committed_pages(section) == size / PAGE_SIZE);
    PROVE(map_session(section, size, &session));
    PROVE(map_readonly(section, process, 0, size, &readOnly));
    PROVE(zero_page(readOnly, 0) && zero_page(readOnly, offset));
    PROVE(read_word(session, 0) == 0 && read_word(session, offset) == 0);

    /* Keep independently backed mappings live at the same section offset. */
    PVOID separateSection, separateSession, separateReadOnly = NULL;
    PROVE(create_section(SEC_COMMIT, offset, &separateSection));
    PROVE(map_session(separateSection, offset, &separateSession));
    PROVE(map_readonly(separateSection, process, 0, offset, &separateReadOnly));
    PROVE(views_disjoint(session, size, separateSession, offset));
    PROVE(views_disjoint(readOnly, size, separateReadOnly, offset));
    write_word(session, 0, firstValue);
    PROVE(read_word(readOnly, 0) == firstValue && zero_page(separateReadOnly, 0));
    write_word(separateSession, 0, privateValue);
    PROVE(read_word(separateReadOnly, 0) == privateValue && read_word(readOnly, 0) == firstValue);

    PROVE(release_section(separateSection, process, separateReadOnly, separateSession));
    PROVE(read_word(readOnly, 0) == firstValue);
    return release_section(section, process, readOnly, session);
}
