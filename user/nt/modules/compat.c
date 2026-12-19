#include <stdint.h>
#include <stddef.h>

#define API __declspec(dllimport)

typedef struct {
    uint16_t Length, MaximumLength;
    char *Buffer;
} NT_STRING;

typedef struct {
    uint32_t SizeOfBitMap;
    uint32_t *Buffer;
} RTL_BITMAP;

typedef struct {
    uint8_t Name[8];
    uint32_t VirtualSize, VirtualAddress, SizeOfRawData, PointerToRawData;
    uint8_t Other[16];
} SECTION;

typedef struct {
    uint32_t Signature;
    uint16_t Machine, NumberOfSections;
    uint8_t FileFields[12];
    uint16_t SizeOfOptionalHeader, Characteristics;
    uint8_t OptionalHeader[112];
    SECTION Sections[4];
} NT_HEADERS;

API size_t RtlCompareMemory(const void *, const void *, size_t);
API size_t RtlCompareMemoryUlong(const void *, size_t, uint32_t);
API void *RtlImageRvaToVa(const void *, void *, uint32_t, SECTION **);
API void RtlInitString(NT_STRING *, const char *);
API void RtlCopyString(NT_STRING *, const NT_STRING *);
API void RtlInitializeBitMap(RTL_BITMAP *, uint32_t *, uint32_t);
API void RtlSetBits(RTL_BITMAP *, uint32_t, uint32_t);
API void RtlClearBits(RTL_BITMAP *, uint32_t, uint32_t);
API uint32_t RtlNumberOfSetBits(const RTL_BITMAP *);
API uint8_t RtlAreBitsSet(const RTL_BITMAP *, uint32_t, uint32_t);
API uint8_t RtlAreBitsClear(const RTL_BITMAP *, uint32_t, uint32_t);
API int8_t RtlFindMostSignificantBit(uint64_t);
API int8_t RtlFindLeastSignificantBit(uint64_t);
API int32_t RtlCharToInteger(const char *, uint32_t, uint32_t *);
API int32_t RtlIntegerToChar(uint32_t, uint32_t, uint32_t, char *);

int CompatProbe(void)
{
    /* modules/rostests/winetests/ntdll/rtl.c: test_RtlCompareMemory* */
    static const char text[] = "Some Wild String";
    uint32_t words[] = {0x0123, 0x4567, 0x89ab, 0xcdef};
    if (RtlCompareMemory(text, text, 0) != 0 ||
        RtlCompareMemory(text, text, sizeof(text)) != sizeof(text) ||
        RtlCompareMemory(text, "xome Wild String", sizeof(text)) != 0 ||
        RtlCompareMemoryUlong(words, 3, 0x0123) != 0 ||
        RtlCompareMemoryUlong(words, 8, 0x0123) != 4) return 101;

    /* modules/rostests/apitests/ntdll/RtlImageRvaToVa.c: sections 0-3.
       The base is only used for address arithmetic, as in the upstream test. */
    static const NT_HEADERS nt = {
        .NumberOfSections = 4, .SizeOfOptionalHeader = 112,
        .Sections = {
            {.VirtualSize = 0x1000, .VirtualAddress = 0x1000,
             .SizeOfRawData = 0x1000, .PointerToRawData = 0x3000},
            {.VirtualAddress = 0x2000, .PointerToRawData = 0x4000},
            {.VirtualSize = 0x1000, .VirtualAddress = 0x2000,
             .PointerToRawData = 0x4000},
            {.VirtualSize = 0x1000, .VirtualAddress = 0x3000,
             .SizeOfRawData = 0x2000, .PointerToRawData = 0x4000}
        }
    };
    void *base = (void *)(uintptr_t)0x2000000;
    SECTION *section = NULL;
    if (RtlImageRvaToVa(&nt, base, 0x1001, &section) !=
            (void *)(uintptr_t)0x2003001 || section != &nt.Sections[0]) return 102;
    section = NULL;
    if (RtlImageRvaToVa(&nt, base, 0x2000, &section) != NULL ||
        RtlImageRvaToVa(&nt, base, 0x4000, &section) !=
            (void *)(uintptr_t)0x2005000 || section != &nt.Sections[3]) return 103;

    /* modules/rostests/winetests/ntdll/rtlstr.c: test_RtlInitString and
       test_RtlCopyString. Lengths and capacities are bytes, not characters. */
    NT_STRING src, dst;
    char copy[] = "                    ";
    RtlInitString(&src, text);
    if (src.Length != 16 || src.MaximumLength != 17 || src.Buffer != text) return 104;
    RtlInitString(&dst, copy);
    RtlCopyString(&dst, &src);
    if (dst.Length != 16 || dst.MaximumLength != 21 ||
        RtlCompareMemory(copy, text, 16) != 16 || copy[16] != ' ') return 105;
    RtlInitString(&src, NULL);
    if (src.Length || src.MaximumLength || src.Buffer) return 106;

    /* modules/rostests/apitests/ntdll/RtlBitmap.c: Test_RtlNumberOfSetBits,
       Test_RtlSetBits, Test_RtlClearBits and bit-index tests. */
    RTL_BITMAP bitmap;
    uint32_t bits[2] = {0xff00ff0f, 0x3f303f30};
    RtlInitializeBitMap(&bitmap, bits, 64);
    if (RtlNumberOfSetBits(&bitmap) != 36) return 107;
    RtlInitializeBitMap(&bitmap, bits, 56);
    if (RtlNumberOfSetBits(&bitmap) != 30) return 108;
    bits[0] = bits[1] = 0;
    RtlInitializeBitMap(&bitmap, bits, 64);
    RtlSetBits(&bitmap, 13, 22);
    if (bits[0] != 0xffffe000 || bits[1] != 7 ||
        !RtlAreBitsSet(&bitmap, 13, 22) ||
        !RtlAreBitsClear(&bitmap, 0, 13)) return 109;
    RtlClearBits(&bitmap, 13, 22);
    if (bits[0] || bits[1] || !RtlAreBitsClear(&bitmap, 0, 64)) return 110;
    if (RtlFindMostSignificantBit(0) != -1 ||
        RtlFindMostSignificantBit(0x8000000000000001ULL) != 63 ||
        RtlFindLeastSignificantBit(0) != -1 ||
        RtlFindLeastSignificantBit(0x70000000ULL) != 28) return 111;

    /* modules/rostests/winetests/ntdll/rtlstr.c: str2int and int2str. */
    uint32_t value;
    if (RtlCharToInteger("0b1011101100", 0, &value) || value != 748 ||
        RtlCharToInteger("0xabcdefgh", 0, &value) || value != 0xabcdef ||
        RtlCharToInteger("4294967296", 0, &value) || value != 0 ||
        (uint32_t)RtlCharToInteger("0", 20, &value) != 0xc000000dU) return 112;
    char number[10] = "---------";
    if (RtlIntegerToChar(0xffffffffU, 16, 9, number) ||
        RtlCompareMemory(number, "FFFFFFFF\0", 9) != 9 || number[9] != '\0') return 113;
    number[8] = '-';
    if (RtlIntegerToChar(0xffffffffU, 16, 8, number) ||
        RtlCompareMemory(number, "FFFFFFFF", 8) != 8 || number[8] != '-') return 114;
    return 0;
}
