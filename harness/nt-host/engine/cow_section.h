#pragma once
/* Sections of CowFs files. Included only by cow_volume.h, after cow_buffer.
 *
 * All sections and shared views of a file use one set of pages, the master, so
 * they are coherent with each other. The host reports no dirty pages. A file that
 * can be written through a view therefore has a second set, the shadow, holding
 * what the authority last had. Bytes that differ are dirty: they are written back
 * by a flush and by the last release, and file reads see them at once. File
 * writes change the authority, the master and the shadow together.
 *
 * A PAGE_WRITECOPY view maps the master too, but read-only. The first write to a
 * page faults, and RbtCowFault has the host replace that one page of that one view
 * with a copy. All others stay coherent with the file. Nothing here ever sees a
 * private page, so none can be written back. The host frees it with the view.
 *
 * If the last write back fails, the master, shadow and writer's pin stay, and with
 * them the dirty bytes. File reads and new sections go on using them, and a work
 * item tries again until the authority has taken the bytes, or never will.
 *
 * The section object that a client holds owns one unused page. Its record leads
 * to the file. RbtMapCowSection maps the master in its place.
 *
 * An image section has none of these pages. NT parses it from the file, pinned as an
 * image, so that nothing can write to it while the section lives. The host builds
 * every view itself, in new pages, from the bytes that it sees the authority return.
 *
 * Lock order: a process's address creation lock, COW_FILE.Lock, then the locks
 * inside MmMapViewInSystemSpaceEx, or a lease of the shared window. No kernel view
 * is opened during a lease. A bulk read closes its views during one, which is safe as
 * nothing waits for a lease inside those locks. Nothing touches user or pageable client
 * memory, or drops a file or section reference that could come back here, while it
 * holds COW_FILE.Lock. COW_FILE.ImageLock and cow_image_lock are taken without
 * COW_FILE.Lock, never both, and before a lease. */

#ifndef NDEBUG
#define NDEBUG
#endif
#include <debug.h>
#ifndef MODULE_INVOLVED_IN_ARM3
#define MODULE_INVOLVED_IN_ARM3
#endif
#include <mm/ARM3/miarm.h>
#include "projection.h"

#define COW_MAP_LIMIT (4096u * PAGE_SIZE) /* The largest backing that RbtBack reserves. */
#define COW_MAP_WINDOW 65536u             /* The kernel's own views are temporary and this small. */
/* The kinds of pin. Paging names the kind it relies on in Access, as pinning does. */
#define COW_PIN_READ 0u
#define COW_PIN_WRITE 1u
#define COW_PIN_IMAGE 2u

/* The delay in ms before a failed last write back is tried again. */
#define COW_RETRY_FIRST 100
#define COW_RETRY_LAST 5000

/* A doorbell whose last call reads the next part of an image: 0 if the host kept a
 * copy of what the authority returned, 2 if it only had the calls completed. Then
 * the image's address, in units of 64 KiB from the client base, or 0. */
#define COW_IMAGE_FETCH 0x3da00004u
#define COW_IMAGE_COMMIT 0x3da00005u
#define COW_IMAGE_FIRST 0x1020 /* The external window of child.c. */
#define COW_IMAGE_LAST 0x3fbf

/* One per open file, shared by its file objects through COW_OPEN.Mapping.
 * cow_map_guard covers Link, References, Unsaved and Round, ImageLock the last two
 * fields, and Lock the rest. A master implies a Reader or a Writer, and an image
 * section its own file object. Those references keep a file object open and so this
 * too. */
typedef struct {
    LIST_ENTRY Link;
    ULONG64 Id;
    ULONG Volume;
    ULONG References;
    KGUARDED_MUTEX Lock;
    PVOID Master, Shadow;  /* Section objects. */
    PCONTROL_AREA Area;    /* The master's. */
    ULONG Capacity;        /* Of either, in bytes. */
    ULONG Sections;        /* Records that lead here. */
    PFILE_OBJECT Reader, Writer; /* Pinned at the authority, for the pager's own use. */
    COW_PACKET *Packet;    /* So that the last write back can't run out of memory. */
    BOOLEAN Unsaved;       /* The last write back failed, and cow_map_work repeats it. */
    ULONG Round;           /* The last of its rounds that tried. */
    EX_PUSH_LOCK ImageLock;
    SECTION_OBJECT_POINTERS Image; /* NT keeps the file's one parsed image here. */
    BOOLEAN ImageParsed;           /* It was read since this was last cleared. */
} COW_FILE;

typedef struct {
    LIST_ENTRY Link;
    PSECTION Section;
    PCONTROL_AREA Area;
    COW_FILE *File;
    ULONG Protection;
    ULONG Size; /* The section's maximum. */
} COW_SECTION;

typedef struct {
    PVOID Base;
    PUCHAR Bytes;
} COW_SPAN;

BOOLEAN RbtIsCowSection(PVOID section);
BOOLEAN RbtCowMaster(PCONTROL_AREA area);
NTSTATUS RbtCreateCowSection(PVOID *result, ACCESS_MASK access, POBJECT_ATTRIBUTES attrs, PLARGE_INTEGER maximum,
                             ULONG protection, ULONG allocation, PFILE_OBJECT file);
/* These five are also in volume.h. */
NTSTATUS RbtCowImageSection(PVOID *result, ACCESS_MASK access, POBJECT_ATTRIBUTES attrs, PLARGE_INTEGER maximum,
                            ULONG protection, ULONG allocation, PFILE_OBJECT file, HANDLE handle);
BOOLEAN RbtCowImage(PFILE_OBJECT file);
NTSTATUS RbtReadCowImage(PFILE_OBJECT file, PLARGE_INTEGER offset, PVOID buffer, ULONG length, PIO_STATUS_BLOCK iosb);
VOID RbtReleaseCowImage(PFILE_OBJECT file);
NTSTATUS RbtLoadCowImage(PFILE_OBJECT file, PULONG rva);
NTSTATUS RbtMapCowSection(PVOID object, PEPROCESS process, PVOID *base, ULONG_PTR zeroBits, SIZE_T commitSize,
                          PLARGE_INTEGER offset, PSIZE_T viewSize, SECTION_INHERIT inherit, ULONG allocationType,
                          ULONG protect);
VOID RbtReleaseCowSection(PCONTROL_AREA area);
VOID RbtCowUnmapped(PCONTROL_AREA area);
BOOLEAN RbtFlushCowView(PEPROCESS process, PVOID *base, PSIZE_T size, PIO_STATUS_BLOCK iosb, NTSTATUS *status);
BOOLEAN RbtProtectCowView(PMMVAD vad, ULONG protection, PULONG old, NTSTATUS *status);
BOOLEAN RbtCowDataSize(PFILE_OBJECT file, PULONG length);
NTSTATUS RbtReadCowFile(PFILE_OBJECT file, PVOID buffer, ULONG length, PIO_STATUS_BLOCK iosb);

/* Zero is an unowned spin lock, so views can be released before W: is mounted. */
static KSPIN_LOCK cow_map_guard;
static LIST_ENTRY cow_map_files = {&cow_map_files, &cow_map_files};
static LIST_ENTRY cow_map_sections = {&cow_map_sections, &cow_map_sections};

/* The guard covers these too. */
static WORK_QUEUE_ITEM cow_map_work;
static KTIMER cow_map_timer;
static KDPC cow_map_dpc;
static LONG cow_map_delay = COW_RETRY_FIRST;
static BOOLEAN cow_map_armed; /* The timer is set, or cow_map_work queued or running. */
static ULONG cow_map_round;

/* ---- Files and records ---- */

static VOID cow_map_drop(COW_FILE *node)
{
    KIRQL irql;
    KeAcquireSpinLock(&cow_map_guard, &irql);
    BOOLEAN last = !--node->References;
    if (last) RemoveEntryList(&node->Link);
    KeReleaseSpinLock(&cow_map_guard, irql);
    if (last) ExFreePoolWithTag(node, COW_TAG);
}

/* The file whose master this is, with a reference. */
static COW_FILE *cow_map_owner(PCONTROL_AREA area)
{
    COW_FILE *found = NULL;
    KIRQL irql;
    if (!area) return NULL;
    KeAcquireSpinLock(&cow_map_guard, &irql);
    for (PLIST_ENTRY link = cow_map_files.Flink; !found && link != &cow_map_files; link = link->Flink) {
        COW_FILE *node = CONTAINING_RECORD(link, COW_FILE, Link);
        if (node->Area == area) found = node;
    }
    if (found) ++found->References;
    KeReleaseSpinLock(&cow_map_guard, irql);
    return found;
}

/* Only compares the address, which need not be one of ours. */
static BOOLEAN cow_map_record(PVOID section, COW_SECTION *copy)
{
    BOOLEAN found = FALSE;
    KIRQL irql;
    KeAcquireSpinLock(&cow_map_guard, &irql);
    for (PLIST_ENTRY link = cow_map_sections.Flink; !found && link != &cow_map_sections; link = link->Flink) {
        const COW_SECTION *record = CONTAINING_RECORD(link, COW_SECTION, Link);
        found = record->Section == section;
        if (found) *copy = *record;
    }
    KeReleaseSpinLock(&cow_map_guard, irql);
    return found;
}

static VOID cow_map_publish(COW_SECTION *record, PVOID object, COW_FILE *node, ULONG protection, ULONG size)
{
    KIRQL irql;
    record->Section = object;
    record->Area = record->Section->Segment->ControlArea;
    record->File = node;
    record->Protection = protection;
    record->Size = size;
    KeAcquireSpinLock(&cow_map_guard, &irql);
    ++node->References;
    InsertTailList(&cow_map_sections, &record->Link);
    KeReleaseSpinLock(&cow_map_guard, irql);
}

BOOLEAN RbtIsCowSection(PVOID section)
{
    COW_SECTION record;
    return section && cow_map_record(section, &record);
}

/* Only these areas may have copy-on-write views. */
BOOLEAN RbtCowMaster(PCONTROL_AREA area)
{
    COW_FILE *node = cow_map_owner(area);
    if (node) cow_map_drop(node);
    return node != NULL;
}

/* ---- The authority ---- */

/* The caller's reference to the file object keeps its context. */
static VOID cow_map_begin(COW_HEAD *head, ULONG op, PFILE_OBJECT file)
{
    const COW_OPEN *open = file->FsContext2;
    cow_begin(head, op, open->Handle);
    head->Request.Volume = open->Volume;
}

static NTSTATUS cow_map_call(PFILE_OBJECT file, ULONG op, ULONG access, ULONG64 offset)
{
    COW_HEAD head;
    cow_map_begin(&head, op, file);
    head.Request.Access = access;
    head.Request.Offset = offset;
    return cow_exchange(&head, NULL);
}

/* For a handle that has not been cleaned up. */
static NTSTATUS cow_map_query(PFILE_OBJECT file, PLONGLONG size)
{
    COW_HEAD head;
    cow_map_begin(&head, CowQuery, file);
    NTSTATUS status = cow_exchange(&head, NULL);
    if (status == STATUS_BUFFER_OVERFLOW) status = STATUS_SUCCESS; /* Only the path didn't fit. */
    if (NT_SUCCESS(status) && head.Reply.Size > MAXLONGLONG) status = STATUS_DRIVER_INTERNAL_ERROR;
    if (NT_SUCCESS(status)) *size = head.Reply.Size;
    return status;
}

/* Pin the file through this handle. The pin counts, so it needs its own unpinning.
 * A size of 0 means the file's. In one transaction with the pin, a writable section
 * larger than the file extends it, and any other is refused. */
static NTSTATUS cow_map_pin(PFILE_OBJECT file, ULONG kind, ULONG64 size, PLONGLONG result)
{
    COW_HEAD head;
    cow_map_begin(&head, CowPinMapping, file);
    head.Request.Access = kind;
    head.Request.Offset = size;
    NTSTATUS status = cow_exchange(&head, NULL);
    if (!NT_SUCCESS(status)) return status;
    if (!head.Reply.Size || head.Reply.Size > MAXLONGLONG) {
        cow_map_call(file, CowUnpinMapping, kind, 0);
        return STATUS_DRIVER_INTERNAL_ERROR;
    }
    *result = head.Reply.Size;
    return status;
}

/* For a handle with this kind of pin, also after its cleanup. Every read reports
 * the size. */
static NTSTATUS cow_map_size(PFILE_OBJECT file, ULONG kind, PLONGLONG size)
{
    COW_HEAD head;
    cow_map_begin(&head, CowPagingRead, file);
    head.Request.Access = kind;
    head.Request.Length = 1;
    NTSTATUS status = cow_exchange(&head, NULL);
    *size = 0;
    if (status == STATUS_END_OF_FILE) return STATUS_SUCCESS;
    if (!NT_SUCCESS(status)) return status;
    if (!head.Reply.Size || head.Reply.Size > MAXLONGLONG) return STATUS_DRIVER_INTERNAL_ERROR;
    *size = head.Reply.Size;
    return STATUS_SUCCESS;
}

/* cow_transact for a file object, which may already have been cleaned up. The memory
 * manager's own requests have no IRP. They are at most COW_MAP_WINDOW bytes, which even
 * the smallest shared window can carry. */
static NTSTATUS cow_map_move(PFILE_OBJECT file, PIRP irp, ULONG op, ULONG access, BOOLEAN append, LONGLONG offset,
                             PUCHAR data, ULONG length, PULONG moved, PLONGLONG at)
{
    return cow_transact(file->FsContext2, irp, op, access, append, offset, data, length, moved, at);
}

/* ---- Kernel views ---- */

static NTSTATUS cow_window_open(COW_SPAN *window, PVOID section, ULONG offset, ULONG length)
{
    ULONG skew = offset & (PAGE_SIZE - 1);
    LARGE_INTEGER start;
    SIZE_T size = ROUND_TO_PAGES(skew + length);
    PVOID base = NULL;
    start.QuadPart = offset - skew;
    window->Base = NULL;
    NTSTATUS status = MmMapViewInSystemSpaceEx(section, &base, &size, &start, 0);
    if (!NT_SUCCESS(status)) return status;
    window->Base = base;
    window->Bytes = (PUCHAR)base + skew;
    return status;
}

static VOID cow_window_close(COW_SPAN *window)
{
    if (window->Base) MmUnmapViewInSystemSpace(window->Base);
    window->Base = NULL;
}

/* Both sets of pages of one range. */
static NTSTATUS cow_window_pair(const COW_FILE *node, ULONG offset, ULONG length, COW_SPAN *live, COW_SPAN *sent)
{
    sent->Base = NULL;
    NTSTATUS status = cow_window_open(live, node->Master, offset, length);
    if (NT_SUCCESS(status) && node->Shadow) {
        status = cow_window_open(sent, node->Shadow, offset, length);
        if (!NT_SUCCESS(status)) cow_window_close(live);
    }
    return status;
}

static NTSTATUS cow_map_copy(PVOID target, PVOID source, ULONG sourceOffset, ULONG length)
{
    NTSTATUS status = STATUS_SUCCESS;
    for (ULONG done = 0; NT_SUCCESS(status) && done < length;) {
        ULONG part = min(length - done, COW_MAP_WINDOW);
        COW_SPAN from, to;
        status = cow_window_open(&from, source, sourceOffset + done, part);
        if (!NT_SUCCESS(status)) break;
        status = cow_window_open(&to, target, done, part);
        if (NT_SUCCESS(status)) RtlCopyMemory(to.Bytes, from.Bytes, part);
        cow_window_close(&to);
        cow_window_close(&from);
        done += part;
    }
    return status;
}

/* How much of a transfer lies in the master. */
static ULONG cow_map_overlap(const COW_FILE *node, LONGLONG offset, ULONG length)
{
    if (!node->Master || offset < 0 || offset >= node->Capacity) return 0;
    return (ULONG)min((LONGLONG)length, node->Capacity - offset);
}

/* Put the bytes that differ between the two sets of pages over a copy of the file's. */
static VOID cow_map_merge(PUCHAR bytes, const UCHAR *live, const UCHAR *sent, ULONG length)
{
    for (ULONG i = 0; i < length; ++i) {
        const UCHAR value = ((const volatile UCHAR *)live)[i];
        if (value != sent[i]) bytes[i] = value;
    }
}

/* Put dirty bytes over what the authority returned. */
static NTSTATUS cow_map_overlay(const COW_FILE *node, LONGLONG offset, PUCHAR bytes, ULONG length)
{
    COW_SPAN live, sent;
    length = cow_map_overlap(node, offset, length);
    if (!length || !node->Shadow) return STATUS_SUCCESS;
    NTSTATUS status = cow_window_pair(node, (ULONG)offset, length, &live, &sent);
    if (!NT_SUCCESS(status)) return status;
    cow_map_merge(bytes, live.Bytes, sent.Bytes, length);
    cow_window_close(&sent);
    cow_window_close(&live);
    return status;
}

/* Views of the first 64 KiB unit of a file with a master, for cow_map_sync to move
 * along. Each has as many pages as any unit of the file. */
static NTSTATUS cow_map_reserve(const COW_FILE *node, COW_SPAN *live, COW_SPAN *sent)
{
    return cow_window_pair(node, 0, min(node->Capacity, COW_MAP_WINDOW), live, sent);
}

/* Make a reserved view show another unit, at the same address. The memory manager only
 * knows that the address is taken, and by which section, and both stay true.
 *
 * This can't fail. The host needs a free view record of the section, one of this
 * address space, and page tables for the address. Taking the old projection away frees
 * the first two and leaves the third. At DISPATCH_LEVEL no other thread can use them in
 * between. So a refusal means lost ownership, as in RbtCommit: never go on with it. */
static VOID cow_window_slide(const COW_SPAN *window, PVOID section, ULONG unit, ULONG length)
{
    PCONTROL_AREA area = ((PSECTION)section)->Segment->ControlArea;
    KIRQL irql;
    KeRaiseIrql(DISPATCH_LEVEL, &irql);
    RbtUnproject(area, window->Base);
    if (!NT_SUCCESS(RbtProject(area, window->Base, unit >> PAGE_SHIFT, BYTES_TO_PAGES(length), MM_READWRITE)))
        __builtin_trap();
    KeLowerIrql(irql);
}

/* Bring the file's pages in step with what one call moved. After a write both sets get
 * its bytes. After a read the dirty bytes go over those that the authority returned.
 * The views come from cow_map_reserve, before the call. So nothing here can fail, and a
 * committed write never leaves a stale view. This takes no lock, so there may be a lease. */
static VOID cow_map_sync(const COW_FILE *node, BOOLEAN write, LONGLONG at, PUCHAR bytes, ULONG length,
                         const COW_SPAN *live, const COW_SPAN *sent)
{
    length = cow_map_overlap(node, at, length);
    for (ULONG done = 0, part; done < length; done += part) {
        ULONG offset = (ULONG)at + done, skew = offset % COW_MAP_WINDOW, unit = offset - skew;
        ULONG span = min(node->Capacity - unit, COW_MAP_WINDOW);
        part = min(length - done, COW_MAP_WINDOW - skew);
        cow_window_slide(live, node->Master, unit, span);
        if (sent->Base) cow_window_slide(sent, node->Shadow, unit, span);
        if (write) {
            RtlCopyMemory(live->Bytes + skew, bytes + done, part);
            if (sent->Base) RtlCopyMemory(sent->Bytes + skew, bytes + done, part);
        } else if (sent->Base) {
            cow_map_merge(bytes + done, live->Bytes + skew, sent->Bytes + skew, part);
        }
    }
}

/* ---- The pager. The caller holds the file's lock. ---- */

/* Fill the new master through a handle with this kind of pin. Bytes past the end of
 * the file are zero. */
static NTSTATUS cow_map_fill(COW_FILE *node, PFILE_OBJECT holder, ULONG kind, ULONG size)
{
    NTSTATUS status = STATUS_SUCCESS;
    for (ULONG at = 0; NT_SUCCESS(status) && at < node->Capacity;) {
        ULONG span = min(node->Capacity - at, COW_MAP_WINDOW);
        ULONG data = at < size ? min(size - at, span) : 0;
        COW_SPAN live;
        status = cow_window_open(&live, node->Master, at, span);
        for (ULONG done = 0; NT_SUCCESS(status) && done < data;) {
            ULONG moved;
            LONGLONG from;
            status = cow_map_move(holder, NULL, CowPagingRead, kind, FALSE, (LONGLONG)at + done, live.Bytes + done,
                                  data - done, &moved, &from);
            done += moved;
        }
        if (NT_SUCCESS(status)) RtlZeroMemory(live.Bytes + data, span - data);
        cow_window_close(&live);
        at += span;
    }
    return status;
}

/* Send the dirty bytes of a range, but none past the end of the file. Clients may
 * go on writing: the shadow gets exactly what was sent, so later changes stay
 * dirty. After a failure everything not yet sent stays dirty too. */
static NTSTATUS cow_map_write_back(COW_FILE *node, ULONG from, ULONG to)
{
    LONGLONG size;
    if (!node->Shadow) return STATUS_SUCCESS;
    NTSTATUS status = cow_map_size(node->Writer, COW_PIN_WRITE, &size);
    if (!NT_SUCCESS(status)) return status;
    if (to > size) to = (ULONG)size;

    COW_PACKET *packet = node->Packet;
    const COW_REPLY *reply = &packet->Head.Reply;
    for (ULONG at = from, span; NT_SUCCESS(status) && at < to; at += span) {
        COW_SPAN live, sent;
        span = min(to - at, COW_MAP_WINDOW);
        status = cow_window_pair(node, at, span, &live, &sent);
        if (!NT_SUCCESS(status)) break;
        for (ULONG i = 0, part; NT_SUCCESS(status) && i < span; i += part) {
            part = min(span - i, COW_PAYLOAD);
            const UCHAR *bytes = live.Bytes + i;
            PUCHAR known = sent.Bytes + i;
            ULONG first = (ULONG)RtlCompareMemory(bytes, known, part), last = part;
            if (first >= part) continue;
            while (last > first + 1 && bytes[last - 1] == known[last - 1]) --last;

            cow_map_begin(&packet->Head, CowPagingWrite, node->Writer);
            packet->Head.Request.Access = COW_PIN_WRITE;
            packet->Head.Request.Offset = (ULONG64)at + i + first;
            packet->Head.Request.DataBytes = last - first;
            RtlCopyMemory(packet->Payload, bytes + first, last - first);
            status = cow_exchange(&packet->Head, packet->Payload);
            if (NT_SUCCESS(status) && (reply->Information != last - first || reply->NameBytes || reply->DataBytes))
                status = STATUS_DRIVER_INTERNAL_ERROR;
            if (NT_SUCCESS(status)) RtlCopyMemory(known + first, packet->Payload, last - first);
        }
        cow_window_close(&sent);
        cow_window_close(&live);
    }
    return status;
}

static NTSTATUS cow_map_pages(ULONG size, ULONG protection, PVOID *section)
{
    LARGE_INTEGER length;
    length.QuadPart = size;
    return MmCreateSection(section, SECTION_ALL_ACCESS, NULL, &length, protection, SEC_COMMIT | SEC_NO_CHANGE,
                           NULL, NULL);
}

/* Make the master, through a handle with this kind of pin: the file can't shrink. */
static NTSTATUS cow_map_load(COW_FILE *node, PFILE_OBJECT file, ULONG kind)
{
    LONGLONG size;
    PVOID master;
    NTSTATUS status = cow_map_size(file, kind, &size);
    if (!NT_SUCCESS(status)) return status;
    if (!size) return STATUS_DRIVER_INTERNAL_ERROR; /* A pinned file has some bytes. */
    ULONG capacity = (ULONG)ROUND_TO_PAGES(min(size, (LONGLONG)COW_MAP_LIMIT));
    status = cow_map_pages(capacity, PAGE_READWRITE, &master);
    if (!NT_SUCCESS(status)) return status;
    node->Master = master;
    node->Capacity = capacity;
    status = cow_map_fill(node, file, kind, (ULONG)min(size, (LONGLONG)capacity));
    if (NT_SUCCESS(status)) {
        node->Area = ((PSECTION)master)->Segment->ControlArea;
        return status;
    }
    /* Another thread must not find pages that were only partly filled. */
    node->Master = NULL;
    node->Capacity = 0;
    ObDereferenceObject(master);
    return status;
}

/* Give a new section of this file, which is pinned for it, its pages. */
static NTSTATUS cow_map_back(COW_FILE *node, PFILE_OBJECT file, BOOLEAN writable)
{
    NTSTATUS status;
    if (!node->Master) {
        status = cow_map_load(node, file, writable ? COW_PIN_WRITE : COW_PIN_READ);
        if (!NT_SUCCESS(status)) return status;
    }
    if (writable && !node->Shadow) {
        /* No view could write until now, so the master is clean. */
        PVOID shadow;
        status = cow_map_pages(node->Capacity, PAGE_READWRITE, &shadow);
        if (!NT_SUCCESS(status)) return status;
        status = cow_map_copy(shadow, node->Master, 0, node->Capacity);
        if (!NT_SUCCESS(status)) {
            ObDereferenceObject(shadow);
            return status;
        }
        node->Shadow = shadow;
    }
    return STATUS_SUCCESS;
}

/* Pin the file for a new section, which may extend it, and give the section its
 * pages. A maximum of 0 is the file's size. On failure, cow_map_settle removes
 * whatever no other section uses. */
static NTSTATUS cow_map_prepare(COW_FILE *node, PFILE_OBJECT file, LONGLONG maximum, BOOLEAN writable, PULONG result)
{
    const ULONG kind = writable ? COW_PIN_WRITE : COW_PIN_READ;
    PFILE_OBJECT *holder = writable ? &node->Writer : &node->Reader;
    LONGLONG want;
    /* Refuse what can't be mapped before the pin extends the file for it. Pages that
     * are already mapped can't grow with the file. */
    if (maximum > COW_MAP_LIMIT) return STATUS_SECTION_TOO_BIG;
    if (node->Master && maximum > node->Capacity) return STATUS_SECTION_NOT_EXTENDED;
    if (!node->Packet && !(node->Packet = cow_packet())) return STATUS_INSUFFICIENT_RESOURCES;

    NTSTATUS status = cow_map_pin(file, kind, maximum, &want);
    if (!NT_SUCCESS(status)) return status;
    if (want > COW_MAP_LIMIT) status = STATUS_SECTION_TOO_BIG;
    else if (node->Master && want > node->Capacity) status = STATUS_SECTION_NOT_EXTENDED;
    else status = cow_map_back(node, file, writable);

    /* One pin of each kind serves all sections, and a writer's serves readers too.
     * After a failure, keep this one only if a new master has no other: until it is
     * settled, the file may not shrink under it. */
    BOOLEAN keep = NT_SUCCESS(status) ? !*holder && !node->Writer
                                      : node->Master && !node->Reader && !node->Writer;
    if (keep) {
        ObReferenceObject(file);
        *holder = file;
    } else {
        cow_map_call(file, CowUnpinMapping, kind, 0);
    }
    if (NT_SUCCESS(status)) *result = (ULONG)want;
    return status;
}

/* The authority will never take these bytes. Any other failure may pass. */
static BOOLEAN cow_map_hopeless(NTSTATUS status)
{
    return cow.Dead || status == STATUS_ACCESS_DENIED || status == STATUS_NOT_MAPPED_VIEW ||
           status == STATUS_INVALID_HANDLE || status == STATUS_FILE_CLOSED;
}

/* With the guard. */
static VOID cow_map_arm(VOID)
{
    LARGE_INTEGER due;
    due.QuadPart = -10000LL * cow_map_delay;
    cow_map_armed = TRUE;
    KeSetTimer(&cow_map_timer, due, &cow_map_dpc);
}

/* Whether cow_map_work must still try to save this file. */
static VOID cow_map_unsaved(COW_FILE *node, BOOLEAN unsaved)
{
    KIRQL irql;
    KeAcquireSpinLock(&cow_map_guard, &irql);
    node->Unsaved = unsaved;
    if (unsaved && !cow_map_armed) {
        cow_map_delay = COW_RETRY_FIRST;
        cow_map_arm();
    }
    KeReleaseSpinLock(&cow_map_guard, irql);
}

/* Once no section or view is left, write back and let go of the file. If the bytes
 * can't be written now, keep them and everything needed to write them. The caller
 * has its own reference to the node, and holds neither its lock nor the guard. */
static VOID cow_map_settle(COW_FILE *node)
{
    PVOID master = NULL, shadow = NULL;
    PFILE_OBJECT reader = NULL, writer = NULL;
    COW_PACKET *packet = NULL;
    BOOLEAN unsaved = FALSE;

    KeAcquireGuardedMutex(&node->Lock);
    /* Every kernel view is closed before the lock is released. While the pages are in
     * use again, their next last release comes back here. */
    BOOLEAN unused = !node->Sections && !(node->Area && node->Area->NumberOfMappedViews);
    if (unused) {
        NTSTATUS status = cow_map_write_back(node, 0, node->Capacity);
        unsaved = !NT_SUCCESS(status) && !cow_map_hopeless(status);
        if (unsaved && !node->Unsaved)
            DbgPrint("RBT CowFs: last write back delayed: 0x%08lx\n", (ULONG)status);
        else if (!NT_SUCCESS(status) && !unsaved)
            DbgPrint("RBT CowFs: mapped data lost in the last write back: 0x%08lx\n", (ULONG)status);
    }
    if (unsaved || node->Unsaved) cow_map_unsaved(node, unsaved);
    if (unused && !unsaved) {
        if (node->Writer) cow_map_call(node->Writer, CowUnpinMapping, COW_PIN_WRITE, 0);
        if (node->Reader) cow_map_call(node->Reader, CowUnpinMapping, 0, 0);
        master = node->Master;
        shadow = node->Shadow;
        reader = node->Reader;
        writer = node->Writer;
        packet = node->Packet;
        node->Master = node->Shadow = NULL;
        node->Reader = node->Writer = NULL;
        node->Area = NULL;
        node->Capacity = 0;
        node->Packet = NULL;
    }
    KeReleaseGuardedMutex(&node->Lock);

    /* The last reference to a file closes it, which calls cow_detach. */
    if (shadow) ObDereferenceObject(shadow);
    if (master) ObDereferenceObject(master);
    if (writer) ObDereferenceObject(writer);
    if (reader) ObDereferenceObject(reader);
    if (packet) ExFreePoolWithTag(packet, COW_TAG);
}

/* Try each unsaved file once, then set the timer again if any is left. */
static VOID NTAPI cow_map_worker(PVOID context)
{
    BOOLEAN left = FALSE;
    COW_FILE *node;
    KIRQL irql;
    UNREFERENCED_PARAMETER(context);
    ++cow_map_round; /* Only this worker uses it, and it runs once at a time. */
    do {
        node = NULL;
        KeAcquireSpinLock(&cow_map_guard, &irql);
        for (PLIST_ENTRY link = cow_map_files.Flink; !node && link != &cow_map_files; link = link->Flink) {
            COW_FILE *each = CONTAINING_RECORD(link, COW_FILE, Link);
            if (each->Unsaved && each->Round != cow_map_round) node = each;
        }
        if (node) {
            node->Round = cow_map_round;
            ++node->References;
        }
        KeReleaseSpinLock(&cow_map_guard, irql);
        if (node) {
            cow_map_settle(node);
            cow_map_drop(node);
        }
    } while (node);

    KeAcquireSpinLock(&cow_map_guard, &irql);
    for (PLIST_ENTRY link = cow_map_files.Flink; !left && link != &cow_map_files; link = link->Flink)
        left = CONTAINING_RECORD(link, COW_FILE, Link)->Unsaved;
    cow_map_armed = FALSE;
    if (left) {
        cow_map_delay = min(cow_map_delay * 2, COW_RETRY_LAST);
        cow_map_arm();
    }
    KeReleaseSpinLock(&cow_map_guard, irql);
}

static VOID NTAPI cow_map_tick(PKDPC dpc, PVOID context, PVOID first, PVOID second)
{
    UNREFERENCED_PARAMETER(dpc);
    UNREFERENCED_PARAMETER(context);
    UNREFERENCED_PARAMETER(first);
    UNREFERENCED_PARAMETER(second);
    ExQueueWorkItem(&cow_map_work, DelayedWorkQueue);
}

/* ---- Hooks of cow_volume.h ---- */

/* Call once from cow_init, before the device can be opened. */
static VOID cow_map_init(VOID)
{
    ExInitializeWorkItem(&cow_map_work, cow_map_worker, NULL);
    KeInitializeTimer(&cow_map_timer);
    KeInitializeDpc(&cow_map_dpc, cow_map_tick, NULL);
}

/* The authority's file id does not tell the streams of a file apart. Only the
 * unnamed stream, "file" or "file::$DATA", is tracked and can be mapped. */
static BOOLEAN cow_map_unnamed(PCUNICODE_STRING name)
{
    ULONG count = name->Length / sizeof(WCHAR), start = count;
    while (start && name->Buffer[start - 1] != L'\\') --start;
    while (start < count && name->Buffer[start] != L':') ++start;
    return start == count || start + 1 == count || name->Buffer[start + 1] == L':';
}

static NTSTATUS cow_attach(PFILE_OBJECT file, COW_OPEN *open, const COW_REPLY *reply)
{
    COW_FILE *found = NULL;
    KIRQL irql;
    open->Mapping = NULL;
    if ((reply->Attributes & FILE_ATTRIBUTE_DIRECTORY) || !cow_map_unnamed(&file->FileName)) return STATUS_SUCCESS;

    COW_FILE *fresh = ExAllocatePoolZero(NonPagedPool, sizeof(*fresh), COW_TAG);
    if (!fresh) return STATUS_INSUFFICIENT_RESOURCES;
    fresh->Id = reply->Id;
    fresh->Volume = open->Volume;
    KeInitializeGuardedMutex(&fresh->Lock);

    KeAcquireSpinLock(&cow_map_guard, &irql);
    for (PLIST_ENTRY link = cow_map_files.Flink; !found && link != &cow_map_files; link = link->Flink) {
        COW_FILE *node = CONTAINING_RECORD(link, COW_FILE, Link);
        if (node->Id == fresh->Id && node->Volume == fresh->Volume) found = node;
    }
    if (!found) {
        found = fresh;
        fresh = NULL;
        InsertTailList(&cow_map_files, &found->Link);
    }
    ++found->References;
    KeReleaseSpinLock(&cow_map_guard, irql);
    if (fresh) ExFreePoolWithTag(fresh, COW_TAG);
    open->Mapping = found;
    return STATUS_SUCCESS;
}

/* A mapping references its file objects, so this one has no part in any. */
static VOID cow_detach(PFILE_OBJECT file, COW_OPEN *open)
{
    COW_FILE *node = open->Mapping;
    UNREFERENCED_PARAMETER(file);
    open->Mapping = NULL;
    if (node) cow_map_drop(node);
}

/* In cow_volume.h, after this file is included. */
static NTSTATUS cow_transfer(COW_OPEN *open, PIRP irp, PIO_STACK_LOCATION stack);

/* Does what cow_transfer does, in step with the file's views. All writes to a
 * tracked file hold its lock, so none can slip past a master that is being filled.
 * Without a master cow_transfer itself does them. Reads come here only while there
 * may be dirty bytes. */
static BOOLEAN cow_mapped_io(PIRP irp, PIO_STACK_LOCATION stack, COW_OPEN *open, NTSTATUS *result)
{
    COW_FILE *node = open->Mapping;
    PFILE_OBJECT file = stack->FileObject;
    COW_SPAN live = {0}, sent = {0};
    COW_IO io;
    ULONG moved = 0;
    LONGLONG at = 0;

    /* cow_transfer reports whatever is wrong with the request. */
    if (!node || !NT_SUCCESS(cow_io_begin(open, irp, stack, &io)) || !io.Length) return FALSE;

    KeAcquireGuardedMutex(&node->Lock);
    if (io.Write ? !node->Master : !node->Shadow) {
        if (io.Write) *result = cow_transfer(open, irp, stack);
        KeReleaseGuardedMutex(&node->Lock);
        return io.Write;
    }
    /* Have the views of cow_map_sync before the call. If there is no room for them, do
     * nothing at all. Only the authority knows where an append will go. */
    NTSTATUS status = STATUS_SUCCESS;
    if (io.Append || cow_map_overlap(node, io.Offset, io.Length)) status = cow_map_reserve(node, &live, &sent);
    if (NT_SUCCESS(status))
        status = cow_map_move(file, irp, io.Write ? CowWrite : CowRead, io.Key, io.Append, io.Offset, io.Buffer,
                              io.Length, &moved, &at);
    if (NT_SUCCESS(status) && live.Base) cow_map_sync(node, io.Write, at, io.Buffer, moved, &live, &sent);
    cow_window_close(&sent);
    cow_window_close(&live);
    KeReleaseGuardedMutex(&node->Lock);
    *result = NT_SUCCESS(status) ? cow_io_end(irp, file, at + moved, moved) : status;
    return TRUE;
}

static NTSTATUS cow_mapped_flush(PFILE_OBJECT file, COW_OPEN *open)
{
    COW_FILE *node = open->Mapping;
    UNREFERENCED_PARAMETER(file);
    if (!node) return STATUS_SUCCESS;
    KeAcquireGuardedMutex(&node->Lock);
    NTSTATUS status = cow_map_write_back(node, 0, node->Capacity);
    KeReleaseGuardedMutex(&node->Lock);
    return status;
}

/* ---- Hooks of the memory manager ---- */

/* For NtCreateSection, which has checked the handle's own rights for this
 * protection. The rights of the open bound those of every handle to it. */
NTSTATUS RbtCreateCowSection(PVOID *result, ACCESS_MASK access, POBJECT_ATTRIBUTES attrs, PLARGE_INTEGER maximum,
                             ULONG protection, ULONG allocation, PFILE_OBJECT file)
{
    COW_OPEN *open = cow_opened(file);
    COW_FILE *node = open ? open->Mapping : NULL;
    BOOLEAN writable = protection == PAGE_READWRITE;
    LONGLONG limit = maximum ? maximum->QuadPart : 0;
    LARGE_INTEGER ownerSize;
    PVOID object;
    ULONG size;
    ULONG delay = COW_POLL_FIRST;

    if (!node) return STATUS_INVALID_FILE_FOR_SECTION;
    if ((allocation & ~SEC_NO_CHANGE) != SEC_COMMIT) return STATUS_INVALID_PARAMETER_6;
    if (!writable && protection != PAGE_READONLY && protection != PAGE_WRITECOPY) return STATUS_INVALID_PAGE_PROTECTION;
    if (limit < 0) return STATUS_INVALID_PARAMETER_4;
    if (!(open->Access & FILE_READ_DATA) || (writable && !(open->Access & FILE_WRITE_DATA))) return STATUS_ACCESS_DENIED;

    /* This reads the client's object attributes, so it comes before the lock. */
    ownerSize.QuadPart = PAGE_SIZE;
    NTSTATUS status = MmCreateSection(&object, access, attrs, &ownerSize, protection, SEC_COMMIT | SEC_NO_CHANGE,
                                      NULL, NULL);
    if (!NT_SUCCESS(status)) return status;
    COW_SECTION *record = ExAllocatePoolZero(NonPagedPool, sizeof(*record), COW_TAG);
    if (!record) {
        ObDereferenceObject(object);
        return STATUS_INSUFFICIENT_RESOURCES;
    }

    do {
        /* Pages kept only for a delayed write back would limit the section's size. */
        cow_map_settle(node);
        KeAcquireGuardedMutex(&node->Lock);
        status = cow_map_prepare(node, file, limit, writable, &size);
        if (NT_SUCCESS(status)) {
            ++node->Sections;
            cow_map_publish(record, object, node, protection, size);
            ((PSECTION)object)->SizeOfSection.QuadPart = size; /* For queries. */
        }
        KeReleaseGuardedMutex(&node->Lock);
        /* Pinning can break an oplock. */
    } while (status == STATUS_RETRY && (status = cow_await_break(NULL, &delay)) == STATUS_SUCCESS);
    if (!NT_SUCCESS(status)) {
        ExFreePoolWithTag(record, COW_TAG);
        ObDereferenceObject(object);
        cow_map_settle(node); /* The caller's file object keeps the node. */
        return status;
    }
    *result = object;
    return STATUS_SUCCESS;
}

/* ---- Images ---- */

/* In section.c. It parses the file through RbtReadCowImage, unless the file's
 * section pointers already lead to an image. */
extern NTSTATUS MmCreateImageSection(PSECTION *, ACCESS_MASK, POBJECT_ATTRIBUTES, PLARGE_INTEGER, ULONG, ULONG,
                                     PFILE_OBJECT);

/* The host stages one image at a time. */
static EX_PUSH_LOCK cow_image_lock;

static VOID cow_image_enter(PEX_PUSH_LOCK lock)
{
    KeEnterCriticalRegion();
    ExAcquirePushLockExclusive(lock);
}

static VOID cow_image_leave(PEX_PUSH_LOCK lock)
{
    ExReleasePushLockExclusive(lock);
    KeLeaveCriticalRegion();
}

/* The open of a file object of W: that an image section was made from, also after
 * its cleanup. RbtCowImageSection alone sets the section pointers. */
static COW_OPEN *cow_image_open(PFILE_OBJECT file)
{
    if (!file || cow_drive(file->DeviceObject) != 0 || !file->SectionObjectPointer) return NULL;
    return file->FsContext2;
}

BOOLEAN RbtCowImage(PFILE_OBJECT file)
{
    return cow_image_open(file) != NULL;
}

/* For NtCreateSection with SEC_IMAGE. The handle itself must allow both reading and
 * execution, not only the open behind it. The authority then decides whether this
 * instance may execute files at all.
 *
 * The file object that an image is parsed from keeps its pin for as long as the
 * image lives, through any number of sections and views. */
NTSTATUS RbtCowImageSection(PVOID *result, ACCESS_MASK access, POBJECT_ATTRIBUTES attrs, PLARGE_INTEGER maximum,
                            ULONG protection, ULONG allocation, PFILE_OBJECT file, HANDLE handle)
{
    const ACCESS_MASK rights = FILE_READ_DATA | FILE_EXECUTE;
    COW_OPEN *open = cow_opened(file);
    COW_FILE *node = open ? open->Mapping : NULL;
    LARGE_INTEGER whole;
    PVOID granted;
    ULONG delay = COW_POLL_FIRST;

    if (!node) return STATUS_INVALID_FILE_FOR_SECTION;
    if (open->Volume != 0 || (open->Access & rights) != rights) return STATUS_ACCESS_DENIED;
    NTSTATUS status = ObReferenceObjectByHandle(handle, rights, IoFileObjectType, ExGetPreviousMode(), &granted, NULL);
    if (!NT_SUCCESS(status)) return status;
    BOOLEAN same = granted == file;
    ObDereferenceObject(granted);
    if (!same) return STATUS_ACCESS_DENIED;
    whole.QuadPart = 0;

    for (;;) {
        /* MmCreateImageSection reads the client's object attributes, so this can't be
         * under node->Lock. */
        cow_image_enter(&node->ImageLock);
        status = cow_map_call(file, CowPinMapping, COW_PIN_IMAGE, 0);
        if (NT_SUCCESS(status)) {
            PSECTION section;
            node->ImageParsed = FALSE;
            file->SectionObjectPointer = &node->Image;
            status = MmCreateImageSection(&section, access, attrs, maximum ? maximum : &whole, protection, allocation,
                                          file);
            if (NT_SUCCESS(status)) *result = section;
            /* An image that existed already has a pin of its own. */
            if (!NT_SUCCESS(status) || !node->ImageParsed) cow_map_call(file, CowUnpinMapping, COW_PIN_IMAGE, 0);
        }
        cow_image_leave(&node->ImageLock);

        /* Pinning can break an oplock. Nothing is pinned or locked any more. The
         * caller's reference keeps the file object and so the node, but the handle
         * may be closed during the wait. */
        if (status != STATUS_RETRY) return status;
        status = cow_await_break(NULL, &delay);
        if (status != STATUS_SUCCESS) return status;
        if (!cow_opened(file)) return STATUS_FILE_CLOSED;
    }
}

/* NT's PE parser reads the headers with this, under ImageLock. Like a paging read it
 * needs the pin. The buffer is kernel memory, but may be pageable. */
NTSTATUS RbtReadCowImage(PFILE_OBJECT file, PLARGE_INTEGER offset, PVOID buffer, ULONG length, PIO_STATUS_BLOCK iosb)
{
    COW_OPEN *open = cow_image_open(file);
    COW_FILE *node = open ? open->Mapping : NULL;
    NTSTATUS status = !node ? STATUS_ACCESS_DENIED : offset->QuadPart < 0 ? STATUS_INVALID_PARAMETER : STATUS_SUCCESS;
    ULONG done = 0;
    while (NT_SUCCESS(status) && done < length) {
        ULONG part = min(length - done, COW_MAP_WINDOW);
        COW_HEAD head;
        COW_LEASE lease;
        cow_map_begin(&head, CowPagingRead, file);
        head.Request.Access = COW_PIN_IMAGE;
        head.Request.Offset = offset->QuadPart + done;
        head.Request.Length = part;
        cow_lease(&lease, BYTES_TO_PAGES(part));
        status = cow_call(&lease, &head, part);
        ULONG moved = head.Reply.DataBytes;
        if (NT_SUCCESS(status)) {
            if (head.Reply.NameBytes) status = STATUS_DRIVER_INTERNAL_ERROR;
            else if (!moved) status = STATUS_END_OF_FILE;
            else RtlCopyMemory((PUCHAR)buffer + done, cow_bulk(&lease), moved);
        }
        cow_return(&lease);
        if (!NT_SUCCESS(status)) break;
        done += moved;
        if (moved < part) break;
    }
    /* The end of the file only cuts a read short. */
    if (status == STATUS_END_OF_FILE && done) status = STATUS_SUCCESS;
    if (node) node->ImageParsed = TRUE;
    iosb->Status = status;
    iosb->Information = NT_SUCCESS(status) ? done : 0;
    return status;
}

/* NT is about to drop the file object of an image that nothing uses any more. */
VOID RbtReleaseCowImage(PFILE_OBJECT file)
{
    if (cow_image_open(file)) cow_map_call(file, CowUnpinMapping, COW_PIN_IMAGE, 0);
}

/* Have the host complete a paging read and keep a copy of the answer. This differs
 * from cow_call in one way: it rings while it holds the lock, because the host
 * takes the last call in the ring, which must be this one. */
static NTSTATUS cow_image_fetch(PFILE_OBJECT file, ULONG64 offset, PULONG moved, PULONG64 size)
{
    COW_HEAD head;
    COW_LEASE lease;
    KIRQL irql;
    LONG64 kept = 1;
    BOOLEAN done = FALSE;

    cow_map_begin(&head, CowPagingRead, file);
    head.Request.Access = COW_PIN_IMAGE;
    head.Request.Offset = offset;
    head.Request.Length = COW_MAP_WINDOW;
    cow_lease(&lease, BYTES_TO_PAGES(COW_MAP_WINDOW));
    head.Request.Bulk = COW_BULK + lease.First * PAGE_SIZE;
    head.Request.BulkBytes = COW_MAP_WINDOW;

    KeAcquireSpinLock(&cow.Lock, &irql);
    if (!cow.Dead) {
        head.Request.Cookie = ++cow.Calls * COW_ENTRIES + lease.Slot;
        cow.Entries[lease.Slot].Cookie = head.Request.Cookie;
        cow.Entries[lease.Slot].Done = FALSE;
        RtlCopyMemory(COW_WINDOW + COW_SUBMIT_RING + cow.Posted % COW_ENTRIES * COW_HEADER, &head, sizeof(head));
        InterlockedExchange(&COW_WORD(COW_SUBMIT_TAIL), (LONG)++cow.Posted);
        kept = RbtCall(COW_IMAGE_FETCH);
        cow_reap();
        done = cow.Entries[lease.Slot].Done;
        /* As in cow_call. A host that only served the calls says 2. */
        if (!done || (kept != 0 && kept != 2)) cow.Dead = TRUE;
        if (done) RtlCopyMemory(&head, &cow.Entries[lease.Slot].Reply, sizeof(head));
    }
    KeReleaseSpinLock(&cow.Lock, irql);
    cow_return(&lease);

    const COW_REPLY *reply = &head.Reply;
    if (!done) return STATUS_IO_DEVICE_ERROR;
    if (reply->Magic != COW_MAGIC) return STATUS_DRIVER_INTERNAL_ERROR;
    NTSTATUS status = cow_verdict(CowPagingRead, reply);
    if (!NT_SUCCESS(status)) return status;
    if (kept) return STATUS_ACCESS_DENIED;
    if (!reply->DataBytes || reply->DataBytes > COW_MAP_WINDOW || reply->NameBytes ||
        offset + reply->DataBytes > reply->Size) return STATUS_DRIVER_INTERNAL_ERROR;
    *moved = reply->DataBytes;
    *size = reply->Size;
    return STATUS_SUCCESS;
}

/* Have the host build a view of the image in the current process, which must be an
 * external one, and return where it is. The image's section pins the file, and the
 * host checks that no call lets go of that pin on the way. */
NTSTATUS RbtLoadCowImage(PFILE_OBJECT file, PULONG rva)
{
    ULONG64 at = 0, size = 0;
    NTSTATUS status = STATUS_SUCCESS;
    if (!cow_image_open(file)) return STATUS_INVALID_FILE_FOR_SECTION;

    cow_image_enter(&cow_image_lock);
    do {
        ULONG moved = 0;
        status = cow_image_fetch(file, at, &moved, &size);
        at += moved;
    } while (NT_SUCCESS(status) && at < size);
    /* This also discards what the host has of an image that couldn't be read. */
    LONG64 unit = RbtCall(COW_IMAGE_COMMIT);
    cow_image_leave(&cow_image_lock);

    BOOLEAN mapped = unit >= COW_IMAGE_FIRST && unit <= COW_IMAGE_LAST;
    if (!NT_SUCCESS(status)) {
        /* The host may have found the last answer complete although this side didn't. */
        if (mapped && RbtCall(0x3f000000u | (ULONG)unit)) __builtin_trap();
        return status;
    }
    if (!mapped) return STATUS_INVALID_IMAGE_FORMAT;
    *rva = (ULONG)unit << 16;
    return STATUS_SUCCESS;
}

/* ---- Views of data ---- */

/* The caller's reference to the section keeps its record, and so the file's
 * pages. A view then counts in the master's control area. All kinds of view map the
 * master itself: RbtProject makes a PAGE_WRITECOPY one copy-on-write. */
NTSTATUS RbtMapCowSection(PVOID object, PEPROCESS process, PVOID *base, ULONG_PTR zeroBits, SIZE_T commitSize,
                          PLARGE_INTEGER offset, PSIZE_T viewSize, SECTION_INHERIT inherit, ULONG allocationType,
                          ULONG protect)
{
    COW_SECTION section;
    LONGLONG start = offset ? offset->QuadPart : 0;
    if (!cow_map_record(object, &section)) return STATUS_INVALID_PARAMETER_1;
    if (allocationType & ~(MEM_TOP_DOWN | SEC_NO_CHANGE)) return STATUS_INVALID_PARAMETER_9;
    if (protect != PAGE_READONLY && protect != PAGE_WRITECOPY &&
        (protect != PAGE_READWRITE || section.Protection != PAGE_READWRITE)) return STATUS_SECTION_PROTECTION;
    if (start & (MM_VIRTMEM_GRANULARITY - 1)) return STATUS_MAPPED_ALIGNMENT;
    if (start < 0 || start >= section.Size || *viewSize > (SIZE_T)(section.Size - start)) return STATUS_INVALID_VIEW_SIZE;
    ULONG length = *viewSize ? (ULONG)*viewSize : section.Size - (ULONG)start;
    if (commitSize > length) return STATUS_INVALID_PARAMETER_5;

    LARGE_INTEGER at;
    at.QuadPart = start;
    PVOID address = *base;
    SIZE_T size = ROUND_TO_PAGES(length);
    NTSTATUS status = MmMapViewOfSection(section.File->Master, process, &address, zeroBits, 0, &at, &size, inherit,
                                         allocationType, protect);
    if (!NT_SUCCESS(status)) return status;
    *base = address;
    *viewSize = size;
    return status;
}

/* Called for every backing that the projection port releases. */
VOID RbtReleaseCowSection(PCONTROL_AREA area)
{
    COW_SECTION *record = NULL;
    KIRQL irql;
    KeAcquireSpinLock(&cow_map_guard, &irql);
    for (PLIST_ENTRY link = cow_map_sections.Flink; !record && link != &cow_map_sections; link = link->Flink) {
        COW_SECTION *each = CONTAINING_RECORD(link, COW_SECTION, Link);
        if (each->Area == area) record = each;
    }
    if (record) RemoveEntryList(&record->Link);
    KeReleaseSpinLock(&cow_map_guard, irql);
    if (!record) return;

    COW_FILE *node = record->File;
    ExFreePoolWithTag(record, COW_TAG);
    KeAcquireGuardedMutex(&node->Lock);
    --node->Sections;
    KeReleaseGuardedMutex(&node->Lock);
    cow_map_settle(node);
    cow_map_drop(node);
}

/* Called after every user view of a section is gone, also at process exit. The
 * area may no longer exist unless it is a master, which is kept by its file. */
VOID RbtCowUnmapped(PCONTROL_AREA area)
{
    COW_FILE *node = cow_map_owner(area);
    if (!node) return;
    cow_map_settle(node);
    cow_map_drop(node);
}

/* NtFlushVirtualMemory. FALSE if the address is not in a view of a CowFs file.
 * No size means the rest of the view. The bytes reach the authority; making them
 * durable is left to NtFlushBuffersFile, as on other NT volumes. What is flushed is
 * the master's part of the range, so a view's private pages are left out. */
BOOLEAN RbtFlushCowView(PEPROCESS process, PVOID *base, PSIZE_T size, PIO_STATUS_BLOCK iosb, NTSTATUS *status)
{
    KAPC_STATE state;
    COW_FILE *node = NULL;
    BOOLEAN attached = process != PsGetCurrentProcess();
    ULONG_PTR first = (ULONG_PTR)PAGE_ALIGN(*base), limit = 0;
    ULONG_PTR last = *size ? (ULONG_PTR)*base + *size - 1 : first;
    ULONG from = 0;

    if (attached) KeStackAttachProcess(&process->Pcb, &state);
    MmLockAddressSpace(&process->Vm);
    PMMVAD vad = process->VmDeleted ? NULL : MiLocateAddress((PVOID)first);
    if (vad && !MI_IS_MEMORY_AREA_VAD(vad) && !vad->u.VadFlags.PrivateMemory && vad->u.VadFlags.VadType == VadNone &&
        vad->ControlArea && (first >> PAGE_SHIFT) >= vad->StartingVpn && (first >> PAGE_SHIFT) <= vad->EndingVpn) {
        node = cow_map_owner(vad->ControlArea);
        limit = ((ULONG_PTR)vad->EndingVpn << PAGE_SHIFT) | (PAGE_SIZE - 1);
        if (node) from = (ULONG)((vad->FirstPrototypePte - vad->ControlArea->Segment->PrototypePte) << PAGE_SHIFT) +
                         (ULONG)(first - ((ULONG_PTR)vad->StartingVpn << PAGE_SHIFT));
    }
    MmUnlockAddressSpace(&process->Vm);
    if (attached) KeUnstackDetachProcess(&state);
    if (!node) return FALSE;

    /* The node's reference is enough now. If the view goes away meanwhile, its
     * release has written everything back. */
    if (!*size) last = limit;
    *status = last < first || last > limit ? STATUS_NOT_MAPPED_VIEW : STATUS_SUCCESS;
    if (NT_SUCCESS(*status)) {
        KeAcquireGuardedMutex(&node->Lock);
        ULONG to = from + (ULONG)ROUND_TO_PAGES(last - first + 1);
        *status = cow_map_write_back(node, from, min(to, node->Capacity));
        KeReleaseGuardedMutex(&node->Lock);
    }
    cow_map_drop(node);
    iosb->Status = *status;
    iosb->Information = NT_SUCCESS(*status) ? last - first + 1 : 0;
    *base = (PVOID)first;
    return TRUE;
}

/* The caller holds the address creation lock. A view keeps the protection that
 * it was mapped with: anything else could add a right that was never checked,
 * and the host can't change the pages of a mapped view. */
BOOLEAN RbtProtectCowView(PMMVAD vad, ULONG protection, PULONG old, NTSTATUS *status)
{
    if (vad->u.VadFlags.PrivateMemory || vad->u.VadFlags.VadType != VadNone || !vad->ControlArea) return FALSE;
    if (!RbtCowMaster(vad->ControlArea)) return FALSE;
    *old = MmProtectToValue[vad->u.VadFlags.Protection];
    *status = protection == *old ? STATUS_SUCCESS : STATUS_INVALID_PAGE_PROTECTION;
    return TRUE;
}

/* ---- Snapshots for the kernel's own sections, such as win32k's fonts ---- */

/* FALSE unless this is a mappable file opened for reading, below 4 GiB. */
BOOLEAN RbtCowDataSize(PFILE_OBJECT file, PULONG length)
{
    const COW_OPEN *open = cow_opened(file);
    LONGLONG size;
    if (!open || !open->Mapping || !(open->Access & FILE_READ_DATA) ||
        !NT_SUCCESS(cow_map_query(file, &size)) || size > MAXULONG) return FALSE;
    *length = (ULONG)size;
    return TRUE;
}

/* The buffer is resident kernel memory. The caller holds no lock that the holder of
 * an oplock may need: a read can break one, and then waits for it. It starts over
 * after that, because the file may have changed. */
NTSTATUS RbtReadCowFile(PFILE_OBJECT file, PVOID buffer, ULONG length, PIO_STATUS_BLOCK iosb)
{
    NTSTATUS status;
    ULONG done, delay = COW_POLL_FIRST;
    do {
        const COW_OPEN *open = cow_opened(file);
        COW_FILE *node = open ? open->Mapping : NULL;
        status = node ? STATUS_SUCCESS : STATUS_FILE_CLOSED;
        done = 0;
        if (!node) break;
        KeAcquireGuardedMutex(&node->Lock);
        while (done < length) {
            PUCHAR bytes = (PUCHAR)buffer + done;
            ULONG moved;
            LONGLONG at;
            status = cow_map_move(file, NULL, CowRead, 0, FALSE, done, bytes, min(length - done, COW_MAP_WINDOW),
                                  &moved, &at);
            if (NT_SUCCESS(status)) status = cow_map_overlay(node, at, bytes, moved);
            if (!NT_SUCCESS(status)) break;
            done += moved;
        }
        KeReleaseGuardedMutex(&node->Lock);
    } while (status == STATUS_RETRY && (status = cow_await_break(NULL, &delay)) == STATUS_SUCCESS);
    iosb->Status = status;
    iosb->Information = done;
    return status;
}
