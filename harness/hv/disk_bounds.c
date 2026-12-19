/* Bare virtio-blk guest: unlike Linux's block layer, this can send a write
 * whose valid prefix ends one sector before the invalid suffix. */
#include <stdint.h>

#define MMIO ((volatile uint32_t *)UINT64_C(0xd0001000))
#define QSIZE 8
#define SECTOR 512
#define CAPACITY UINT64_C(18432) /* 9 MiB partition, not the default RAM disk */
#define WAIT_CYCLES UINT64_C(3000000000)

struct descriptor { uint64_t addr; uint32_t len; uint16_t flags, next; };
struct header { uint32_t op, reserved; uint64_t sector; };
struct avail { uint16_t flags, index, ring[QSIZE]; };
struct used_entry { uint32_t id, length; };
struct used { uint16_t flags, index; struct used_entry ring[QSIZE]; };

#define DESC ((volatile struct descriptor *)UINT64_C(0x200000))
#define AVAIL ((volatile struct avail *)UINT64_C(0x201000))
#define USED ((volatile struct used *)UINT64_C(0x202000))
#define HEADER ((volatile struct header *)UINT64_C(0x203000))
#define STATUS (*(volatile unsigned char *)UINT64_C(0x203010))
#define DATA ((volatile unsigned char *)UINT64_C(0x204000))

static void put(unsigned reg, uint32_t v)
{
    __asm__ volatile ("movl %0, (%1)" : : "r"(v), "r"(MMIO + reg / 4) : "memory");
}

static uint32_t get(unsigned reg)
{
    uint32_t v;
    __asm__ volatile ("movl (%1), %0" : "=r"(v) : "r"(MMIO + reg / 4) : "memory");
    return v;
}

static void serial(const char *s)
{
    for (; *s; ++s) __asm__ volatile ("outb %0, %1" : : "a"(*s), "d"((uint16_t)0x3f8));
}

static __attribute__((noreturn)) void finish(const char *message)
{
    serial(message);
    for (;;) __asm__ volatile ("cli; hlt");
}

static uint64_t tsc(void)
{
    uint32_t lo, hi;
    __asm__ volatile ("rdtsc" : "=a"(lo), "=d"(hi));
    return ((uint64_t)hi << 32) | lo;
}

static void desc(unsigned i, uint64_t addr, uint32_t len, uint16_t flags)
{
    DESC[i].addr = addr;
    DESC[i].len = len;
    DESC[i].flags = flags;
    DESC[i].next = (uint16_t)(i + 1);
}

static unsigned request(unsigned op, uint64_t sector, unsigned count)
{
    HEADER->op = op;
    HEADER->reserved = 0;
    HEADER->sector = sector;
    STATUS = 255;
    desc(0, (uint64_t)HEADER, sizeof(*HEADER), 1);
    for (unsigned i = 0; i < count; ++i)
        desc(i + 1, (uint64_t)DATA + i * SECTOR, SECTOR, op == 0 ? 3 : 1);
    desc(count + 1, (uint64_t)&STATUS, 1, 2);
    uint16_t next = (uint16_t)(AVAIL->index + 1);
    AVAIL->ring[(next - 1) % QSIZE] = 0;
    __asm__ volatile ("mfence" : : : "memory");
    AVAIL->index = next;
    put(0x50, 0);
    uint64_t start = tsc();
    while (USED->index != next) {
        if (tsc() - start >= WAIT_CYCLES) finish("HV-DISK-BOUNDS-FAIL timeout\n");
        __asm__ volatile ("pause");
    }
    put(0x64, 1);
    return STATUS;
}

__asm__(".pushsection .text.entry,\"ax\",@progbits\n"
        ".globl _start\n_start: call disk_bounds\n.popsection\n");

__attribute__((noreturn)) void disk_bounds(void)
{
    if (get(0x8) != 2 || get(0x100) != CAPACITY || get(0x104) != 0)
        finish("HV-DISK-BOUNDS-FAIL disk capacity\n");
    put(0x70, 3);
    put(0x24, 0); put(0x20, 1u << 9);
    put(0x24, 1); put(0x20, 1);
    put(0x70, 11);
    put(0x30, 0); put(0x38, QSIZE);
    put(0x80, (uint32_t)(uint64_t)DESC); put(0x84, 0);
    put(0x90, (uint32_t)(uint64_t)AVAIL); put(0x94, 0);
    put(0xa0, (uint32_t)(uint64_t)USED); put(0xa4, 0);
    put(0x44, 1); put(0x70, 15);
    for (unsigned i = 0; i < SECTOR; ++i) DATA[i] = 0x69;
    if (request(1, CAPACITY - 1, 1) != 0 || request(4, 0, 0) != 0)
        finish("HV-DISK-BOUNDS-FAIL edge sector I/O\n");
    for (unsigned i = 0; i < 2 * SECTOR; ++i) DATA[i] = 0x87;
    if (request(1, CAPACITY - 1, 2) != 1 || request(1, CAPACITY, 1) != 1 ||
        request(0, UINT64_MAX, 1) != 1)
        finish("HV-DISK-BOUNDS-FAIL accepted invalid range\n");
    if (request(0, CAPACITY - 1, 1) != 0) finish("HV-DISK-BOUNDS-FAIL edge read\n");
    for (unsigned i = 0; i < SECTOR; ++i)
        if (DATA[i] != 0x69) finish("HV-DISK-BOUNDS-FAIL valid prefix changed\n");
    finish("HV-DISK-BOUNDS-OK\n");
}
