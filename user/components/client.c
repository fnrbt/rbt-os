/* Same client for ELF/SysV and PE/Win64. No CRT, loader, or inherited I/O. */
#ifdef _WIN32
#define IMPORT __declspec(dllimport)
#define EXPORT __declspec(dllexport)
#else
#define IMPORT
#define EXPORT __attribute__((visibility("default")))
#endif
IMPORT long long emit(unsigned offset, unsigned length);
static volatile unsigned visits;

/* A private exchange page, not the bootstrap IPC page. The last complete
 * record is deliberately adjacent to an unmapped guard page. */
#define PAGE 0x8000030000ULL
#define OFFSET (4096 - 12)
EXPORT unsigned run(unsigned mode) {
    volatile unsigned *record = (volatile unsigned *)(PAGE + OFFSET);
    if (++visits != 1) return 10;
    if (mode == 3) {
        *(volatile unsigned char *)run = 0;
        return 11;
    }
    if (mode == 4) {
        *(volatile unsigned char *)PAGE = 0xc3; /* ret, if execution were allowed */
        ((void (*)(void))PAGE)();
        return 12;
    }
    record[0] = 0; /* local slot */
    record[1] = 4; /* payload bytes */
    record[2] = 100 + mode;
    if (mode == 2) return emit(OFFSET, 12) == -1 ? 0 : 13;
    if (emit(OFFSET, 8) != -22 || emit(OFFSET + 1, 12) != -22 ||
        emit(~0u, 12) != -22 || emit(0, ~0u) != -22) return 14;
    record[1] = ~0u;
    if (emit(OFFSET, 12) != -22) return 15;
    record[1] = 4;
    record[0] = 1;
    if (emit(OFFSET, 12) != -1) return 16;
    record[0] = ~0u;
    if (emit(OFFSET, 12) != -1) return 17;
    record[0] = 0;
    if (emit(OFFSET, 12) != 0) return 18;
    record[2] = 200 + mode; /* the first message must already be a snapshot */
    if (++visits != 2 || emit(OFFSET, 12) != 0) return 19;
    return 0;
}
