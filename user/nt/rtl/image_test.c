#include "image.h"
#include <stdio.h>
#include <stdlib.h>

#define CHECK(expr) do { if (!(expr)) { \
    fprintf(stderr, "%s:%d: %s\n", __FILE__, __LINE__, #expr); exit(1); \
} } while (0)

/* Section layout and RVA vectors from ReactOS apitests/ntdll/RtlImageRvaToVa.c
 * (Thomas Faber, LGPLv2.1+), without the Windows fault/SEH tests. */
static void test_rva(void)
{
    struct {
        IMAGE_NT_HEADERS nt;
        IMAGE_SECTION_HEADER sections[8];
    } headers = {
        .nt.FileHeader = { .NumberOfSections = 8, .SizeOfOptionalHeader = sizeof(IMAGE_OPTIONAL_HEADER) },
        .sections = {
            { .VirtualAddress = 0x1000, .Misc.VirtualSize = 0x1000, .SizeOfRawData = 0x1000, .PointerToRawData = 0x3000 },
            { .VirtualAddress = 0x2000, .PointerToRawData = 0x4000 },
            { .VirtualAddress = 0x2000, .Misc.VirtualSize = 0x1000, .PointerToRawData = 0x4000 },
            { .VirtualAddress = 0x3000, .Misc.VirtualSize = 0x1000, .SizeOfRawData = 0x2000, .PointerToRawData = 0x4000 },
            { .VirtualAddress = 0x4000, .Misc.VirtualSize = 0x2000, .SizeOfRawData = 0x1000, .PointerToRawData = 0x6000 },
            { .VirtualAddress = 0x7000, .Misc.VirtualSize = 0x1000, .SizeOfRawData = 0x1000, .PointerToRawData = 0x7000 },
            { .VirtualAddress = 0x9000, .Misc.VirtualSize = 0x1000, .SizeOfRawData = 0x1000, .PointerToRawData = 0x8000 },
            { .VirtualAddress = 0x8000, .Misc.VirtualSize = 0x1000, .SizeOfRawData = 0x1000, .PointerToRawData = 0x9000 },
        }
    };
    static const struct { ULONG rva, raw; unsigned index; } vectors[] = {
        {0, 0, 0}, {0xfff, 0, 0}, {0x1000, 0x3000, 0}, {0x1001, 0x3001, 0},
        {0x1fff, 0x3fff, 0}, {0x2000, 0, 0}, {0x2fff, 0, 0}, {0x3000, 0x4000, 3},
        {0x3fff, 0x4fff, 3}, {0x4000, 0x5000, 3}, {0x4fff, 0x5fff, 3}, {0x5000, 0, 0},
        {0x5fff, 0, 0}, {0x6000, 0, 0}, {0x6fff, 0, 0}, {0x7000, 0x7000, 5},
        {0x7fff, 0x7fff, 5}, {0x8000, 0x9000, 7}, {0x8fff, 0x9fff, 7},
        {0x9000, 0x8000, 6}, {0x9fff, 0x8fff, 6}
    };
    unsigned char view[0xa000];
    for (size_t i = 0; i < sizeof(vectors) / sizeof(*vectors); ++i) {
        ULONG rva = vectors[i].rva;
        void *va = vectors[i].raw ? view + vectors[i].raw : NULL;
        IMAGE_SECTION_HEADER *section = va ? &headers.sections[vectors[i].index] : NULL;
        IMAGE_SECTION_HEADER *cache = NULL;
        CHECK(RtlImageRvaToSection(&headers.nt, view, rva) == section);
        CHECK(RtlImageRvaToVa(&headers.nt, view, rva, NULL) == va);
        CHECK(RtlImageRvaToVa(&headers.nt, view, rva, &cache) == va && cache == section);
        cache = &headers.sections[0];
        CHECK(RtlImageRvaToVa(&headers.nt, view, rva, &cache) == va);
        CHECK(cache == (va ? section : &headers.sections[0]));
    }
}

static void test_directory(void)
{
    struct {
        IMAGE_DOS_HEADER dos;
        IMAGE_NT_HEADERS nt;
        IMAGE_SECTION_HEADER section;
        unsigned char raw[32], mapped[32];
    } view = {
        .dos.e_magic = IMAGE_DOS_SIGNATURE,
        .nt.Signature = IMAGE_NT_SIGNATURE,
        .nt.FileHeader = { .NumberOfSections = 1, .SizeOfOptionalHeader = sizeof(IMAGE_OPTIONAL_HEADER) },
        .nt.OptionalHeader = {
            .Magic = IMAGE_NT_OPTIONAL_HDR64_MAGIC,
            .NumberOfRvaAndSizes = 1,
        },
        .section.SizeOfRawData = 32,
    };
    unsigned char *base = (unsigned char *)&view;
    view.dos.e_lfanew = (unsigned char *)&view.nt - base;
    view.section.PointerToRawData = view.raw - base;
    view.section.VirtualAddress = view.mapped - base;
    view.nt.OptionalHeader.SizeOfHeaders = view.raw - base;
    IMAGE_DATA_DIRECTORY *directory = view.nt.OptionalHeader.DataDirectory;
    *directory = (IMAGE_DATA_DIRECTORY){view.section.VirtualAddress + 7, 9};

    IMAGE_NT_HEADERS *header = NULL;
    CHECK(RtlImageNtHeaderEx(0, &view, sizeof(view), &header) == STATUS_SUCCESS && header == &view.nt);
    CHECK(RtlImageNtHeader(&view) == &view.nt);
    CHECK(RtlImageNtHeaderEx(0, &view, sizeof(view.dos), &header) == STATUS_INVALID_IMAGE_FORMAT && !header);
    view.nt.Signature = 0;
    CHECK(RtlImageNtHeader(&view) == NULL);
    view.nt.Signature = IMAGE_NT_SIGNATURE;

    ULONG length = 0;
    CHECK(RtlImageDirectoryEntryToData(&view, TRUE, 0, &length) == view.mapped + 7 && length == 9);
    CHECK(RtlImageDirectoryEntryToData(&view, FALSE, 0, &length) == view.raw + 7 && length == 9);
    CHECK(RtlImageDirectoryEntryToData(base + 1, TRUE, 0, &length) == view.raw + 7 && length == 9);
    CHECK(RtlImageDirectoryEntryToData(&view, TRUE, 1, &length) == NULL);
    directory->VirtualAddress = view.dos.e_lfanew;
    CHECK(RtlImageDirectoryEntryToData(&view, FALSE, 0, &length) == &view.nt && length == 9);
    directory->VirtualAddress = 0;
    CHECK(RtlImageDirectoryEntryToData(&view, TRUE, 0, &length) == NULL);
}

static void test_relocation(void)
{
    struct {
        IMAGE_DOS_HEADER dos;
        IMAGE_NT_HEADERS nt;
        struct { ULONG value, unchanged; ULONGLONG pointer; } data;
        struct { IMAGE_BASE_RELOCATION header; USHORT entries[4]; } reloc;
    } view = {
        .dos.e_magic = IMAGE_DOS_SIGNATURE,
        .nt.Signature = IMAGE_NT_SIGNATURE,
        .nt.OptionalHeader.Magic = IMAGE_NT_OPTIONAL_HDR64_MAGIC,
        .data = {0x40000, 0x12345678, 0x8000030000ULL},
        .reloc = {
            .entries = {IMAGE_REL_BASED_HIGHLOW << 12, (IMAGE_REL_BASED_ABSOLUTE << 12) | 4,
                        (IMAGE_REL_BASED_DIR64 << 12) | 8, IMAGE_REL_BASED_ABSOLUTE << 12},
        },
    };
    unsigned char *base = (unsigned char *)&view;
    view.dos.e_lfanew = (unsigned char *)&view.nt - base;
    view.nt.OptionalHeader.ImageBase = (ULONG_PTR)base - 0x10000;
    view.nt.OptionalHeader.NumberOfRvaAndSizes = IMAGE_NUMBEROF_DIRECTORY_ENTRIES;
    view.nt.OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_BASERELOC] = (IMAGE_DATA_DIRECTORY){
        (unsigned char *)&view.reloc - base, sizeof(view.reloc)
    };
    view.reloc.header = (IMAGE_BASE_RELOCATION){ (unsigned char *)&view.data - base, sizeof(view.reloc) };

    enum { success = 0, conflict = 1, invalid = 2 };
    view.nt.FileHeader.Characteristics = IMAGE_FILE_RELOCS_STRIPPED;
    CHECK(LdrRelocateImage(&view, NULL, success, conflict, invalid) == conflict);
    CHECK(view.data.value == 0x40000 && view.data.pointer == 0x8000030000ULL);
    view.nt.FileHeader.Characteristics = 0;
    CHECK(LdrRelocateImage(&view, NULL, success, conflict, invalid) == success);
    CHECK(view.data.value == 0x50000 && view.data.pointer == 0x8000040000ULL && view.data.unchanged == 0x12345678);
    CHECK(LdrRelocateImageWithBias(&view, -0x80, NULL, success, conflict, invalid) == success);
    CHECK(view.data.value == 0x5ff80 && view.data.pointer == 0x800004ff80ULL && view.data.unchanged == 0x12345678);
}

void test_image(void)
{
    test_rva();
    test_directory();
    test_relocation();
}
