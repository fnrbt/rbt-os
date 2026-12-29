/* First program of an RBT environment. It takes its endpoints from the bootstrap
 * link and checks each optional role it was granted. With a Window it then runs
 * the desktop, otherwise it serves Work until it is quiesced. With no grants at
 * all it does a fixed computation and exits. The only system call is the exit: links are polled, so a peer must
 * poll too and never park waiting for a notification. */

typedef unsigned char u8;
typedef unsigned int u32;
typedef unsigned long u64;

/* One guest view of a ring link; see os/ring_link.fs. */
#define LINK_SPAN 0x40000UL
#define ENDPOINT_BASE 0x8001000000UL
#define BOOTSTRAP_BASE (ENDPOINT_BASE - LINK_SPAN)
#define OWN_HEAD 0
#define OWN_TAIL 64
#define PEER_HEAD 0x1000
#define PEER_TAIL (0x1000 + 64)
#define STATUS 0x2000
#define OWN_SLOTS 0x3000
#define PEER_SLOTS 0x13000
#define SLOT_BYTES 0x1000
#define SLOT_COUNT 16

/* Read-only grant from the parent: u32 length, then the contents. */
#define SEED_BASE 0x8002000000UL
#define SEED_BYTES 4

/* Read-only fingerprints by Role.Id: u64 request, u64 response. */
#define ABI_BASE 0x8003000000UL
#define ABI_BYTES 16

/* SharedBuffer contents by endpoint slot, one buffer in each direction. */
#define DATA_BASE 0x8004000000UL
#define DATA_SPAN 0x20000UL
#define DATA_INBOUND 0x10000UL
#define MAX_SHARED 61440

/* Outgoing pixels of the Window endpoint, which has no other buffers: one
 * 960x600 surface, 4 bytes a pixel. */
#define WINDOW_DATA 0x8010000000UL
#define MAX_WINDOW (960 * 600 * 4)

/* Slot words: tag, length, sidecar ticket, reserved, then the wire record.
 * Record words: fingerprint (2), message ID, then up to 13 payload words. A
 * SHARED record has one more word, the byte length of its buffer. */
#define SLOT_HEADER 4
#define RECORD_HEADER 3
#define MAX_PAYLOAD 13
enum { TAG_PLAIN, TAG_SHARED, TAG_GRANT };

/* Message IDs by protocol. */
enum { GRANT = 1, READY = 2 };
enum { RUN = 1, DONE = 2, QUIESCE = 3, STOPPED = 4 };
enum { CPU_START = 1, CPU_INSPECT = 2, CPU_QUIESCE = 3, CPU_CARVE = 4 };
enum { CPU_STARTED = 1, CPU_STATUS = 2, CPU_RETIRED = 3, CPU_GRANTED = 5 };
enum { BLOCK_CAPACITY = 1, BLOCK_READ = 2 };
enum { BLOCK_SIZE = 1, BLOCK_DATA = 2 };
enum { PACKAGE_RESOLVE = 1, PACKAGE_MANIFEST = 2, PACKAGE_READ = 3 };
enum { PACKAGE_RESOLVED = 1, PACKAGE_DESCRIBED = 2, PACKAGE_CONTENTS = 3 };

/* Payload words; an int64 takes two, low half first. */
#define CPU_STATUS_WORDS 7  /* running, cycles (2), remainingUs (2), slots, vcpus */
#define CPU_RETIRED_WORDS 2 /* cycles (2) */
#define CPU_GRANTED_WORDS 2 /* token, ticket */
#define BLOCK_BYTES 4096

/* A package reference: u8 name length, u8 version length, name, version, digest
 * in lowercase hex. See user/packages/GenerationPackages.fs. */
static const u8 notes_name[] = "pkg-notes";
#define NAME_BYTES (sizeof notes_name - 1)
#define MAX_VERSION 32
#define DIGEST_BYTES 64
#define REF_VERSION (2 + NAME_BYTES)
#define MAX_REF (REF_VERSION + MAX_VERSION + DIGEST_BYTES)

/* End of the only manifest accepted, after the asset size: the u16 path length
 * and path, then one entrypoint, asset 0, and no dependencies. A read target
 * ends with the same path. */
static const u8 notes_asset[] = { 7, 0, 'a', 'p', 'p', '.', 'r', 'b', 'o', 1, 0, 0, 0, 0, 0 };
#define ASSET_PATH_BYTES 9
#define MANIFEST_EXTRA (1 + 2 + 4 + sizeof notes_asset) /* bytes besides the reference */
#define BUNDLE_HEADER 16 /* "RBP1", then three i32 segment lengths */

/* Grant payload: the Role record, the endpoint token, and a copy of the ticket,
 * which conveys no authority here. */
enum { ROLE_ID, ROLE_VERSION, ROLE_RIGHTS, TOKEN, TICKET, GRANT_WORDS };
#define TOKEN_GENERATION 1
#define MAX_ENDPOINT 15

/* Roles this program can use. A grant must match one exactly. */
enum { WORK, CPU, PACKAGE, WINDOW, BLOCK, CHILD, ROLE_COUNT };
static const struct { u32 id, version, rights; } roles[ROLE_COUNT] = {
    [WORK] = { 1, 1, 1 },
    [CPU] = { 2, 1, 1 },
    [PACKAGE] = { 16, 1, 1 },
    [WINDOW] = { 20, 1, 1 },
    [BLOCK] = { 18, 1, 7 },
    [CHILD] = { 23, 1, 1 }, /* speaks Work */
};

enum {
    EXIT_OK,
    EXIT_ENTRY,    /* bad grant length or missing fingerprint in registers */
    EXIT_SEED,     /* mapped grant does not have the announced length */
    EXIT_CURSOR,   /* peer cursor out of range */
    EXIT_CLOSED,   /* link disconnected */
    EXIT_RECORD,   /* malformed slot or record */
    EXIT_CONTRACT, /* wrong fingerprint, or none in the table for a granted role */
    EXIT_GRANT,    /* unexpected bootstrap message or refused grant */
    EXIT_NO_WORK,  /* Ready with grants, but neither Work nor Window */
    EXIT_CPU,      /* wrong reply from the CPU role */
    EXIT_REQUEST,  /* unexpected message on Work */
    EXIT_CHILD,    /* wrong reply from the child service */
    EXIT_BLOCK,    /* wrong reply from the block role */
    EXIT_PACKAGE,  /* wrong reply from the package role */
    EXIT_COMPUTE,  /* wrong result of the computation */
    EXIT_WINDOW,   /* for desktop.h: wrong message from the window role */
};

struct link {
    u64 base;
    u64 data; /* 0 on the bootstrap link, which has no buffers */
    u64 send_abi;
    u64 receive_abi;
    u32 head;
    u32 tail;
};

struct message {
    u32 tag;
    u32 id;
    u32 count;
    u32 shared; /* buffer length, 0 unless the tag is SHARED */
    u32 payload[MAX_PAYLOAD];
};

static _Noreturn void leave(u64 status) {
    u64 number = 0x62;
    __asm__ volatile("syscall" : "+a"(number) : "D"(status) : "rcx", "r11", "memory");
    __builtin_trap();
}

static void require(int condition, u64 status) {
    if (!condition) leave(status);
}

static u32 load(u64 address) {
    return __atomic_load_n((const volatile u32 *)address, __ATOMIC_ACQUIRE);
}

static void publish(u64 address, u32 value) {
    __atomic_store_n((volatile u32 *)address, value, __ATOMIC_RELEASE);
}

/* ---- links --------------------------------------------------------------- */

static struct link open_link(u64 base, u64 data, u64 send_abi, u64 receive_abi) {
    struct link link = { base, data, send_abi, receive_abi, 0, 0 };
    return link;
}

/* Wait for the next message and copy its record. The slot and any buffer stay
 * ours until acknowledge. The peer can change a slot at any time, so each word
 * is loaded once. */
static void peek(struct link *link, struct message *message) {
    u32 unread;
    for (;;) {
        /* Status before the head, so a final message is not missed. */
        u32 closed = load(link->base + STATUS);
        unread = load(link->base + PEER_HEAD) - link->tail;
        if (unread != 0) break;
        require(!closed, EXIT_CLOSED);
        __builtin_ia32_pause();
    }
    require(unread <= SLOT_COUNT, EXIT_CURSOR);
    const volatile u32 *slot = (const volatile u32 *)
        (link->base + PEER_SLOTS + (u64)(link->tail % SLOT_COUNT) * SLOT_BYTES);
    u32 tag = slot[0], length = slot[1], ticket = slot[2], reserved = slot[3];
    require(tag <= TAG_GRANT && ticket == 0 && reserved == 0, EXIT_RECORD);
    u32 fixed = RECORD_HEADER + (tag == TAG_SHARED);
    require(length % 4 == 0 && length >= fixed * 4 && length <= (fixed + MAX_PAYLOAD) * 4, EXIT_RECORD);
    const volatile u32 *record = slot + SLOT_HEADER;
    u64 abi = record[0];
    abi |= (u64)record[1] << 32;
    require(abi == link->receive_abi, EXIT_CONTRACT);
    message->tag = tag;
    message->id = record[2];
    message->count = length / 4 - fixed;
    for (u32 i = 0; i < message->count; i++) message->payload[i] = record[RECORD_HEADER + i];
    message->shared = 0;
    if (tag == TAG_SHARED) {
        message->shared = record[RECORD_HEADER + message->count];
        require(link->data != 0 && message->shared >= 1 && message->shared <= MAX_SHARED, EXIT_RECORD);
    }
}

static void acknowledge(struct link *link) {
    publish(link->base + OWN_TAIL, ++link->tail);
}

/* Take one message that carries nothing besides its words. */
static void receive(struct link *link, struct message *message) {
    peek(link, message);
    require(message->tag == TAG_PLAIN, EXIT_RECORD);
    acknowledge(link);
}

/* Send a message, with a copy of length bytes as its buffer unless length is 0.
 * The peer may read the previous buffer until it has taken every message, so
 * a new one waits for that. Bytes already in the outgoing buffer are not copied;
 * the caller must then have waited itself before writing them. */
static void send_shared(struct link *link, u32 id, const u32 *payload, u32 count,
                        const u8 *bytes, u32 length) {
    u32 capacity = link->data == WINDOW_DATA ? MAX_WINDOW : MAX_SHARED;
    require(count <= MAX_PAYLOAD && length <= capacity && (length == 0 || link->data != 0), EXIT_RECORD);
    u32 limit = length != 0 ? 1 : SLOT_COUNT;
    for (;;) {
        u32 closed = load(link->base + STATUS);
        u32 queued = link->head - load(link->base + PEER_TAIL);
        require(!closed, EXIT_CLOSED);
        require(queued <= SLOT_COUNT, EXIT_CURSOR);
        if (queued < limit) break;
        __builtin_ia32_pause();
    }
    volatile u8 *data = (volatile u8 *)link->data;
    if ((u64)bytes != link->data)
        for (u32 i = 0; i < length; i++) data[i] = bytes[i];
    volatile u32 *slot = (volatile u32 *)
        (link->base + OWN_SLOTS + (u64)(link->head % SLOT_COUNT) * SLOT_BYTES);
    slot[0] = length != 0 ? TAG_SHARED : TAG_PLAIN;
    slot[1] = (RECORD_HEADER + count + (length != 0)) * 4;
    slot[2] = 0;
    slot[3] = 0;
    volatile u32 *record = slot + SLOT_HEADER;
    record[0] = (u32)link->send_abi;
    record[1] = (u32)(link->send_abi >> 32);
    record[2] = id;
    for (u32 i = 0; i < count; i++) record[RECORD_HEADER + i] = payload[i];
    if (length != 0) record[RECORD_HEADER + count] = length;
    publish(link->base + OWN_HEAD, ++link->head);
}

static void send(struct link *link, u32 id) {
    send_shared(link, id, 0, 0, 0, 0);
}

static void send_word(struct link *link, u32 id, u32 value) {
    send_shared(link, id, &value, 1, 0, 0);
}

static int is(const struct message *message, u32 id, u32 count) {
    return message->id == id && message->count == count;
}

/* Take a plain message that must have this shape. */
static void expect(struct link *link, struct message *message, u32 id, u32 count, u64 status) {
    receive(link, message);
    require(is(message, id, count), status);
}

/* ---- bootstrap ----------------------------------------------------------- */

static u32 find_role(const struct message *grant) {
    for (u32 role = 0; role < ROLE_COUNT; role++)
        if (grant->payload[ROLE_ID] == roles[role].id &&
            grant->payload[ROLE_VERSION] == roles[role].version &&
            grant->payload[ROLE_RIGHTS] == roles[role].rights) return role;
    leave(EXIT_GRANT);
}

/* Check a granted token and ticket and claim the slot, which must be new. */
static u32 claim_slot(u32 token, u32 ticket, u32 *used, u64 status) {
    u32 slot = token & 0xFFFF;
    require(token >> 16 == TOKEN_GENERATION && slot >= 1 && slot <= MAX_ENDPOINT, status);
    require((int)ticket > 0 && (*used & (1U << slot)) == 0, status);
    *used |= 1U << slot;
    return slot;
}

/* Fill slots[role] from the grants up to Ready; 0 means not granted. A role is
 * granted at most once. Returns the claimed slots, one bit each. */
static u32 bootstrap(struct link *link, u32 slots[ROLE_COUNT]) {
    struct message message;
    u32 used = 0;
    for (u32 role = 0; role < ROLE_COUNT; role++) slots[role] = 0;
    for (;;) {
        peek(link, &message);
        acknowledge(link);
        if (message.tag == TAG_PLAIN && is(&message, READY, 0)) break;
        require(message.tag == TAG_GRANT && is(&message, GRANT, GRANT_WORDS), EXIT_GRANT);
        u32 role = find_role(&message);
        require(slots[role] == 0, EXIT_GRANT);
        slots[role] = claim_slot(message.payload[TOKEN], message.payload[TICKET], &used, EXIT_GRANT);
    }
    require(used == 0 || slots[WORK] != 0 || slots[WINDOW] != 0, EXIT_NO_WORK);
    return used;
}

static struct link endpoint(u32 slot, u64 send_abi, u64 receive_abi) {
    u64 index = slot - 1;
    return open_link(ENDPOINT_BASE + index * LINK_SPAN, DATA_BASE + index * DATA_SPAN,
                     send_abi, receive_abi);
}

/* Endpoint in this slot, with the separate request and response contracts of a
 * role. Its cursors start at zero, so open each slot only once. */
static struct link client(u32 role, u32 slot) {
    const volatile u64 *abi = (const volatile u64 *)(ABI_BASE + (u64)roles[role].id * ABI_BYTES);
    u64 request = abi[0], response = abi[1];
    require(request != 0 && response != 0, EXIT_CONTRACT);
    struct link link = endpoint(slot, request, response);
    if (role == WINDOW) link.data = WINDOW_DATA;
    return link;
}

/* ---- roles --------------------------------------------------------------- */

/* Carve a child grant from ours, then run it through its own endpoint. */
static void check_cpu(struct link *link, u32 *used) {
    /* pages, slots, children, budgetUs (2) */
    static const u32 share[] = { 512, 1, 1, 500000, 0 };
    struct message message;
    send_shared(link, CPU_CARVE, share, sizeof share / sizeof *share, 0, 0);
    peek(link, &message);
    require(message.tag == TAG_GRANT && is(&message, CPU_GRANTED, CPU_GRANTED_WORDS), EXIT_CPU);
    acknowledge(link);
    u32 slot = claim_slot(message.payload[0], message.payload[1], used, EXIT_CPU);
    struct link child = client(CPU, slot);
    send(&child, CPU_START);
    expect(&child, &message, CPU_STARTED, 0, EXIT_CPU);
    send(&child, CPU_INSPECT);
    expect(&child, &message, CPU_STATUS, CPU_STATUS_WORDS, EXIT_CPU);
    send(&child, CPU_QUIESCE);
    expect(&child, &message, CPU_RETIRED, CPU_RETIRED_WORDS, EXIT_CPU);
}

static void check_child(struct link *link) {
    struct message message;
    send_word(link, RUN, 41);
    expect(link, &message, DONE, 1, EXIT_CHILD);
    require(message.payload[0] == 42, EXIT_CHILD);
    send(link, QUIESCE);
    expect(link, &message, STOPPED, 0, EXIT_CHILD);
}

/* Reads only: the view may hold someone's data, so nothing is ever written. */
static void check_block(struct link *link) {
    struct message message;
    send(link, BLOCK_CAPACITY);
    expect(link, &message, BLOCK_SIZE, 1, EXIT_BLOCK);
    require((int)message.payload[0] > 0, EXIT_BLOCK);
    send_word(link, BLOCK_READ, 0);
    peek(link, &message);
    require(message.tag == TAG_SHARED && is(&message, BLOCK_DATA, 0) &&
            message.shared == BLOCK_BYTES, EXIT_BLOCK);
    /* The contents are unknown; loading them all shows that they are mapped. */
    const volatile u64 *block = (const volatile u64 *)(link->data + DATA_INBOUND);
    for (u32 i = 0; i < BLOCK_BYTES / sizeof *block; i++) (void)block[i];
    acknowledge(link);
}

static int same(const u8 *a, const u8 *b, u32 length) {
    for (u32 i = 0; i < length; i++)
        if (a[i] != b[i]) return 0;
    return 1;
}

static u32 get32(const u8 *bytes) {
    return bytes[0] | (u32)bytes[1] << 8 | (u32)bytes[2] << 16 | (u32)bytes[3] << 24;
}

/* Copy the buffer of a package reply, whose only word is the buffer's length. */
static u32 take_package(struct link *link, u32 id, u8 *bytes, u32 capacity) {
    struct message message;
    peek(link, &message);
    require(message.tag == TAG_SHARED && is(&message, id, 1) &&
            message.payload[0] == message.shared && message.shared <= capacity, EXIT_PACKAGE);
    const volatile u8 *data = (const volatile u8 *)(link->data + DATA_INBOUND);
    for (u32 i = 0; i < message.shared; i++) bytes[i] = data[i];
    acknowledge(link);
    return message.shared;
}

/* Whether these bytes are exactly one canonical reference to pkg-notes. */
static int is_notes_ref(const u8 *ref, u32 length) {
    if (length < REF_VERSION || ref[0] != NAME_BYTES || ref[1] < 1 || ref[1] > MAX_VERSION ||
        length != REF_VERSION + ref[1] + DIGEST_BYTES || !same(ref + 2, notes_name, NAME_BYTES)) return 0;
    u32 digest = REF_VERSION + ref[1];
    for (u32 i = REF_VERSION; i < digest; i++)
        if (ref[i] < 33 || ref[i] > 126 || ref[i] == '/' || ref[i] == '\\') return 0;
    for (u32 i = digest; i < length; i++)
        if (!((ref[i] >= '0' && ref[i] <= '9') || (ref[i] >= 'a' && ref[i] <= 'f'))) return 0;
    return 1;
}

/* Resolve pkg-notes and check its manifest and the header of its bundle, which
 * is never run. Copies the version and returns its length. */
static u32 check_package(struct link *link, u8 version[MAX_VERSION]) {
    u8 target[MAX_REF + ASSET_PATH_BYTES]; /* the reference, then the path to read */
    u32 length = NAME_BYTES;
    send_shared(link, PACKAGE_RESOLVE, &length, 1, notes_name, length);
    length = take_package(link, PACKAGE_RESOLVED, target, MAX_REF);
    require(is_notes_ref(target, length), EXIT_PACKAGE);

    u8 manifest[MAX_REF + MANIFEST_EXTRA];
    send_shared(link, PACKAGE_MANIFEST, &length, 1, target, length);
    u32 described = take_package(link, PACKAGE_DESCRIBED, manifest, sizeof manifest);
    const u8 *asset = manifest + 1 + length; /* u16 asset count, i32 size, notes_asset */
    require(described == length + MANIFEST_EXTRA && manifest[0] == 1 &&
            same(manifest + 1, target, length) && asset[0] == 1 && asset[1] == 0 &&
            same(asset + 6, notes_asset, sizeof notes_asset), EXIT_PACKAGE);
    u32 size = get32(asset + 2);
    require((int)size > BUNDLE_HEADER, EXIT_PACKAGE);

    for (u32 i = 0; i < ASSET_PATH_BYTES; i++) target[length + i] = notes_asset[i];
    /* target length, offset (2), count */
    const u32 read[] = { length + ASSET_PATH_BYTES, 0, 0, BUNDLE_HEADER };
    u8 header[BUNDLE_HEADER];
    send_shared(link, PACKAGE_READ, read, sizeof read / sizeof *read, target, read[0]);
    require(take_package(link, PACKAGE_CONTENTS, header, BUNDLE_HEADER) == BUNDLE_HEADER, EXIT_PACKAGE);
    require(header[0] == 'R' && header[1] == 'B' && header[2] == 'P' && header[3] == '1', EXIT_PACKAGE);
    u64 total = BUNDLE_HEADER;
    for (u32 at = 4; at < BUNDLE_HEADER; at += 4) {
        u32 segment = get32(header + at);
        require((int)segment > 0, EXIT_PACKAGE);
        total += segment;
    }
    require(total == size, EXIT_PACKAGE);

    for (u32 i = 0; i < target[1]; i++) version[i] = target[REF_VERSION + i];
    return target[1];
}

/* The program of an environment that was granted CPU time and nothing else:
 * count the primes below SIEVE_LIMIT. */
#define SIEVE_LIMIT 2048
#define SIEVE_PRIMES 309
static void compute(void) {
    u32 composite[SIEVE_LIMIT / 32];
    for (u32 i = 0; i < SIEVE_LIMIT / 32; i++) composite[i] = 0;
    u32 primes = 0;
    for (u32 n = 2; n < SIEVE_LIMIT; n++) {
        if (composite[n / 32] & (1U << n % 32)) continue;
        primes++;
        for (u32 m = n * n; m < SIEVE_LIMIT; m += n) composite[m / 32] |= 1U << m % 32;
    }
    require(primes == SIEVE_PRIMES, EXIT_COMPUTE);
}

static _Noreturn void serve(struct link *link, u32 seed) {
    struct message message;
    for (;;) {
        receive(link, &message);
        if (is(&message, QUIESCE, 0)) break;
        require(is(&message, RUN, 1), EXIT_REQUEST);
        send_word(link, DONE, message.payload[0] + seed);
    }
    send(link, STOPPED);
    leave(EXIT_OK);
}

/* static int desktop(unsigned window_slot, unsigned block_slot,
 *                    const unsigned char *version, unsigned version_length);
 * It uses the helpers above and returns the exit status. block_slot is 0 without
 * a block grant, and version_length is 0 without a package grant. */
#include "desktop.h"

/* Called only from entry.S. */
_Noreturn void init(u64 seed_length, u64 bootstrap_abi, u64 work_abi) {
    /* A new process has zero in these registers: a host that forgot to set
     * the fingerprints must not get an unchecked contract. */
    require(bootstrap_abi != 0 && work_abi != 0, EXIT_ENTRY);
    require(seed_length == 0 || seed_length == SEED_BYTES, EXIT_ENTRY);
    u32 seed = 1;
    if (seed_length != 0) {
        require(load(SEED_BASE) == SEED_BYTES, EXIT_SEED);
        seed = load(SEED_BASE + 4);
    }
    u32 slots[ROLE_COUNT];
    struct link boot = open_link(BOOTSTRAP_BASE, 0, bootstrap_abi, bootstrap_abi);
    u32 used = bootstrap(&boot, slots);
    if (used == 0) {
        compute();
        leave(EXIT_OK);
    }
    if (slots[CPU] != 0) {
        struct link cpu = client(CPU, slots[CPU]);
        check_cpu(&cpu, &used);
    }
    if (slots[CHILD] != 0) {
        struct link child = endpoint(slots[CHILD], work_abi, work_abi);
        check_child(&child);
    }
    u8 version[MAX_VERSION] = { 0 };
    u32 version_length = 0;
    if (slots[PACKAGE] != 0) {
        struct link package = client(PACKAGE, slots[PACKAGE]);
        version_length = check_package(&package, version);
    }
    /* The desktop opens the block endpoint itself, so it must be unused here. */
    if (slots[WINDOW] != 0)
        leave((u32)desktop(slots[WINDOW], slots[BLOCK], version, version_length));
    if (slots[BLOCK] != 0) {
        struct link block = client(BLOCK, slots[BLOCK]);
        check_block(&block);
    }
    struct link work = endpoint(slots[WORK], work_abi, work_abi);
    serve(&work, seed);
}
