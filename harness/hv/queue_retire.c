/* Bare guest for the QueueReady fence. Fixed RAM is identity mapped by the
 * test loader. The payload enters at 0x100000; it does not use a runtime. */
#include <stdint.h>

#define NET ((volatile uint32_t *)0xd0002000UL)
#define QSIZE 8
#define RX 0
#define TX 1
#define HEADER 12
#define WAIT_CYCLES UINT64_C(3000000000)

enum {
    DEVICE_ID = 0x008, DRIVER_FEATURES = 0x020, DRIVER_FEATURES_SEL = 0x024,
    QUEUE_SEL = 0x030, QUEUE_NUM = 0x038, QUEUE_READY = 0x044,
    QUEUE_NOTIFY = 0x050, INTERRUPT_STATUS = 0x060, INTERRUPT_ACK = 0x064,
    STATUS = 0x070, QUEUE_DESC = 0x080, QUEUE_AVAIL = 0x090, QUEUE_USED = 0x0a0,
    SHM_SEL = 0x0ac, SHM_LEN_LOW = 0x0b0, SHM_LEN_HIGH = 0x0b4,
};

struct descriptor { uint64_t addr; uint32_t len; uint16_t flags, next; };
struct virtqueue {
    struct descriptor desc[QSIZE];
    struct { uint16_t flags, idx, ring[QSIZE]; } avail;
    struct { uint16_t flags, idx; struct { uint32_t id, len; } ring[QSIZE]; } used;
    uint8_t data[128];
};

/* Use the same register MOVs as Linux's MMIO accessors. */
static void write32(unsigned off, uint32_t value)
{
    __asm__ volatile ("movl %0, (%1)" : : "r"(value), "r"(NET + off / 4) : "memory");
}

static uint32_t read32(unsigned off)
{
    uint32_t value;
    __asm__ volatile ("movl (%1), %0" : "=r"(value) : "r"(NET + off / 4) : "memory");
    return value;
}

static void serial(const char *s)
{
    for (; *s; ++s) __asm__ volatile ("outb %0, %1" : : "a"(*s), "d"((uint16_t)0x3f8));
}

static __attribute__((noreturn)) void halt(void)
{
    __asm__ volatile ("cli; hlt");
    __builtin_unreachable();
}

static __attribute__((noreturn)) void fail(const char *reason)
{
    serial("HV-QUEUE-FAIL ");
    serial(reason);
    serial("\n");
    halt();
}

static uint64_t tsc(void)
{
    uint32_t lo, hi;
    __asm__ volatile ("rdtsc" : "=a"(lo), "=d"(hi));
    return (uint64_t)hi << 32 | lo;
}

static void configure(unsigned q, volatile struct virtqueue *v)
{
    write32(QUEUE_SEL, q);
    write32(QUEUE_NUM, QSIZE);
    write32(QUEUE_DESC, (uintptr_t)&v->desc);
    write32(QUEUE_AVAIL, (uintptr_t)&v->avail);
    write32(QUEUE_USED, (uintptr_t)&v->used);
    write32(QUEUE_READY, 1);
}

static void publish(volatile struct virtqueue *v, unsigned index)
{
    v->avail.ring[(index - 1) % QSIZE] = 0;
    __atomic_thread_fence(__ATOMIC_RELEASE);
    v->avail.idx = index;
}

static void wait_used(volatile struct virtqueue *v, unsigned index, const char *why)
{
    const uint64_t begin = tsc();
    while (v->used.idx != index) {
        if (tsc() - begin > WAIT_CYCLES) fail(why);
        __asm__ volatile ("pause");
    }
    __atomic_thread_fence(__ATOMIC_ACQUIRE);
}

static void send(volatile struct virtqueue *tx, unsigned index)
{
    publish(tx, index);
    write32(QUEUE_NOTIFY, TX);
    wait_used(tx, index, "TX did not complete");
}

static void expect_irq(void)
{
    const uint64_t begin = tsc();
    while (!(read32(INTERRUPT_STATUS) & 1)) {
        if (tsc() - begin > WAIT_CYCLES) fail("used-buffer IRQ lost");
    }
}

static void prepare_rx(volatile struct virtqueue *v)
{
    v->desc[0].addr = (uintptr_t)&v->data;
    v->desc[0].len = sizeof(v->data);
    v->desc[0].flags = 2;
    publish(v, 1);
}

static void expect_arp(volatile struct virtqueue *v, const char *why)
{
    wait_used(v, 1, why);
    if (v->used.ring[0].len < HEADER + 42 || v->data[HEADER + 12] != 8 ||
        v->data[HEADER + 13] != 6 || v->data[HEADER + 21] != 2)
        fail("bad ARP reply");
}

static void expect_retired(volatile struct virtqueue *v)
{
    if (v->used.idx != 1 || v->used.flags != 0x5a5a) fail("old used ring changed");
    for (unsigned i = 0; i < sizeof(v->data); ++i)
        if (v->data[i] != 0xa5) fail("old RX buffer changed");
}

/* Entry starts with a 16-byte-aligned stack, before the ABI's return address. */
__asm__(".pushsection .text.entry,\"ax\",@progbits\n"
        ".globl _start\n_start: call queue_retire\n"
        ".popsection\n");

__attribute__((noreturn)) void queue_retire(void)
{
    volatile struct virtqueue *const old = (void *)0x200000UL;
    volatile struct virtqueue *const tx = (void *)0x201000UL;
    volatile struct virtqueue *const replacement = (void *)0x202000UL;
    static const uint8_t arp[] = {
        255, 255, 255, 255, 255, 255, 0x52, 0x54, 0, 0x12, 0x34, 0x56, 8, 6,
        0, 1, 8, 0, 6, 4, 0, 1, 0x52, 0x54, 0, 0x12, 0x34, 0x56, 10, 0, 100, 2,
        0, 0, 0, 0, 0, 0, 10, 0, 100, 1,
    };

    if (read32(DEVICE_ID) != 1) fail("virtio-net missing");
    write32(SHM_SEL, 1);
    if (read32(SHM_LEN_LOW) != UINT32_MAX || read32(SHM_LEN_HIGH) != UINT32_MAX)
        fail("absent shared-memory region appeared present");
    write32(STATUS, 0);
    write32(STATUS, 3);
    write32(DRIVER_FEATURES_SEL, 1);
    write32(DRIVER_FEATURES, 1); /* VIRTIO_F_VERSION_1 */
    write32(STATUS, 11);
    prepare_rx(old);
    configure(RX, old);
    for (unsigned i = 0; i < sizeof(arp); ++i) tx->data[HEADER + i] = arp[i];
    tx->desc[0].addr = (uintptr_t)&tx->data;
    tx->desc[0].len = HEADER + 60;
    configure(TX, tx);
    write32(STATUS, 15);
    send(tx, 1);
    expect_arp(old, "initial RX did not complete");
    expect_irq();

    write32(QUEUE_SEL, RX);
    write32(QUEUE_READY, 0);
    /* No MMIO read before reusing the old ring: the store itself must fence. */
    old->used.flags = 0x5a5a;
    for (unsigned i = 0; i < sizeof(old->data); ++i) old->data[i] = 0xa5;
    publish(old, 2);
    if (read32(QUEUE_READY)) fail("RX stayed ready");
    expect_irq(); /* disabling RX must not clear an outstanding completion */
    write32(INTERRUPT_ACK, 1);
    send(tx, 2);
    expect_irq(); /* TX still completes and signals while RX is retired */
    for (uint64_t begin = tsc(); tsc() - begin < 50000000;) {
        expect_retired(old);
        __asm__ volatile ("pause");
    }

    prepare_rx(replacement);
    configure(RX, replacement);
    send(tx, 3);
    expect_arp(replacement, "reconfigured RX did not complete");
    expect_retired(old);
    write32(STATUS, 0);
    if (read32(STATUS)) fail("device reset did not finish");
    serial("HV-QUEUE-RETIRE-OK\n");
    halt();
}
