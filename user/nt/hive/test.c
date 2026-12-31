#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/socket.h>
#include <sys/wait.h>
#include <unistd.h>
#include "cmlib.h"
#include "posix.h"

#define REQUIRE(x) do { if (!(x)) { fprintf(stderr, "%s:%d: %s\n", __FILE__, __LINE__, #x); exit(1); } } while (0)
#define UNITS(a) (sizeof(a) / sizeof(*(a)))

static const uint16_t count_name[] = {'C', 'o', 'u', 'n', 't'};
static const uint16_t lower_count[] = {'c', 'o', 'u', 'n', 't'};
static const uint16_t name_a[] = {'p', 'r', 'i', 'v', 'a', 't', 'e', '-', 'a', 0};
static const uint16_t name_b[] = {'p', 'r', 'i', 'v', 'a', 't', 'e', '-', 'b', 0};
static const uint16_t wide_value[] = {0x3bb, 'A'};
static const uint16_t wide_lower[] = {0x3bb, 'a'};

enum { REG_BINARY = 3, REG_DWORD = 4, READ_WRITE = HIVE_QUERY_ACCESS | HIVE_SET_ACCESS };

typedef struct {
    Hive *local;
    unsigned rights;
    int socket;
} Client;

typedef struct {
    uint8_t record[HIVE_MAX_REPLY_BYTES];
    size_t bytes;
} Reply;

static void send_record(int socket, const void *record, size_t bytes)
{
    REQUIRE(send(socket, record, bytes, MSG_NOSIGNAL) == (ssize_t)bytes);
}

static void exchange(Client client, const uint8_t *record, size_t length, uint32_t status, Reply *reply)
{
    if (client.local) {
        reply->bytes = HiveDispatch(client.local, client.rights, record, length,
                                   reply->record, sizeof(reply->record));
    } else {
        send_record(client.socket, record, length);
        ssize_t bytes = recv(client.socket, reply->record, sizeof(reply->record), MSG_TRUNC);
        REQUIRE(bytes >= HIVE_REPLY_HEADER_BYTES && bytes <= HIVE_MAX_REPLY_BYTES);
        reply->bytes = (size_t)bytes;
    }
    REQUIRE(reply->bytes >= HIVE_REPLY_HEADER_BYTES);
    REQUIRE(HiveReadU32(reply->record) == HIVE_MESSAGE_VERSION);
    REQUIRE(HiveReadU32(reply->record + 4) == status);
}

static void empty_reply(const Reply *r)
{
    REQUIRE(r->bytes == HIVE_REPLY_HEADER_BYTES && !HiveReadU32(r->record + 8) && !HiveReadU32(r->record + 12));
}

static void set(Client client, const uint16_t *name, size_t units, uint32_t type,
                const void *data, size_t bytes, uint32_t status)
{
    uint8_t request[HIVE_MAX_REQUEST_BYTES];
    size_t length = HiveMakeRequest(request, sizeof(request), HIVE_SET_VALUE, name, units, type, data, bytes);
    REQUIRE(length);
    Reply r;
    exchange(client, request, length, status, &r);
    empty_reply(&r);
}

static void query(Client client, const uint16_t *name, size_t units, size_t capacity, uint32_t status, Reply *r)
{
    uint8_t request[HIVE_REQUEST_HEADER_BYTES + HIVE_MAX_NAME_UNITS * 2];
    size_t length = HiveMakeRequest(request, sizeof(request), HIVE_QUERY_VALUE, name, units, 0, NULL, capacity);
    REQUIRE(length);
    exchange(client, request, length, status, r);
}

static void expect_value(Client client, const uint16_t *name, size_t units, uint32_t type,
                         const void *data, size_t bytes)
{
    Reply r;
    query(client, name, units, bytes, HIVE_SUCCESS, &r);
    REQUIRE(r.bytes == HIVE_REPLY_HEADER_BYTES + bytes && HiveReadU32(r.record + 8) == type &&
            HiveReadU32(r.record + 12) == bytes && (!bytes || !memcmp(r.record + HIVE_REPLY_HEADER_BYTES, data, bytes)));
}

static void expect_count(Client client, uint32_t count)
{
    uint8_t bytes[4];
    HiveWriteU32(bytes, count);
    expect_value(client, lower_count, UNITS(lower_count), REG_DWORD, bytes, sizeof(bytes));
}

static void set_count(Client client, uint32_t count, uint32_t status)
{
    uint8_t bytes[4];
    HiveWriteU32(bytes, count);
    set(client, count_name, UNITS(count_name), REG_DWORD, bytes, sizeof(bytes), status);
}

// Only the runner resolves filenames. The hive service sees a lent descriptor.
static int grant_storage(const char *path, int flags)
{
    int fd = open(path, flags | O_CLOEXEC, 0600);
    REQUIRE(fd >= 0);
    return fd;
}

static void seed(int fd, const uint16_t *name, uint32_t count)
{
    Hive *hive;
    REQUIRE(HiveOpenFd(fd, name, 1, &hive) == HIVE_SUCCESS);
    set_count((Client){hive, READ_WRITE, -1}, count, HIVE_SUCCESS);
    HiveClose(hive);
}

static void build_fixture(const char *path)
{
    int fd = grant_storage(path, O_CREAT | O_EXCL | O_RDWR);
    seed(fd, NULL, 0x1234abcd);
    REQUIRE(close(fd) == 0);
    fd = grant_storage(path, O_RDONLY);
    Hive *hive;
    REQUIRE(HiveOpenFd(fd, NULL, 0, &hive) == HIVE_SUCCESS);
    expect_count((Client){hive, HIVE_QUERY_ACCESS, -1}, 0x1234abcd);
    HiveClose(hive);
    REQUIRE(close(fd) == 0);
}

static void serve(int fd_a, int fd_b, int sockets[3][2])
{
    Hive *a, *b;
    REQUIRE(HiveOpenFd(fd_a, name_a, 0, &a) == HIVE_SUCCESS);
    REQUIRE(HiveOpenFd(fd_b, name_b, 0, &b) == HIVE_SUCCESS);
    Hive *const targets[] = {a, a, b};
    const unsigned rights[] = {READ_WRITE, HIVE_QUERY_ACCESS, READ_WRITE};
    struct pollfd input[UNITS(targets)];
    for (size_t i = 0; i < UNITS(input); ++i) {
        REQUIRE(close(sockets[i][0]) == 0);
        input[i] = (struct pollfd){sockets[i][1], POLLIN, 0};
    }
    size_t live = UNITS(input);
    while (live) {
        REQUIRE(poll(input, UNITS(input), -1) > 0);
        for (size_t i = 0; i < UNITS(input); ++i) {
            if (!input[i].revents) continue;
            uint8_t request[HIVE_MAX_REQUEST_BYTES], reply[HIVE_MAX_REPLY_BYTES];
            ssize_t bytes = recv(input[i].fd, request, sizeof(request), MSG_TRUNC);
            REQUIRE(bytes >= 0);
            if (!bytes) {
                REQUIRE(close(input[i].fd) == 0);
                input[i].fd = -1;
                --live;
                continue;
            }
            size_t sent = HiveDispatch(targets[i], rights[i], request, (size_t)bytes, reply, sizeof(reply));
            send_record(input[i].fd, reply, sent);
        }
    }
    HiveClose(b);
    HiveClose(a);
    REQUIRE(close(fd_b) == 0 && close(fd_a) == 0);
    _exit(0);
}

static void expect_malformed(Client a, uint32_t count)
{
    uint8_t request[HIVE_MAX_REQUEST_BYTES + 1] = {0};
    size_t length = HiveMakeRequest(request, sizeof(request), HIVE_SET_VALUE, lower_count,
                                    UNITS(lower_count), REG_DWORD, "bad!", 4);
    Reply r;
    exchange(a, request, length - 1, HIVE_INVALID_PARAMETER, &r);
    empty_reply(&r);
    exchange(a, request, length + 1, HIVE_INVALID_PARAMETER, &r);
    empty_reply(&r);
    exchange(a, request, sizeof(request), HIVE_INVALID_PARAMETER, &r);
    empty_reply(&r);
    HiveWriteU32(request + 8, UINT32_MAX);
    exchange(a, request, length, HIVE_INVALID_PARAMETER, &r);
    empty_reply(&r);
    HiveWriteU32(request + 8, 2 * UNITS(lower_count));
    request[HIVE_REQUEST_HEADER_BYTES] = 0;
    exchange(a, request, length, HIVE_INVALID_PARAMETER, &r);
    empty_reply(&r);
    expect_count(a, count);
}

static void prove_private_hives(const char *path_a, const char *path_b)
{
    Hive *hive;
    int fd_a = grant_storage(path_a, O_CREAT | O_EXCL | O_RDWR);
    int fd_b = grant_storage(path_b, O_CREAT | O_EXCL | O_RDWR);
    REQUIRE(HiveOpenFd(fd_b, name_b, 0, &hive) == HIVE_NOT_REGISTRY_FILE);
    seed(fd_a, name_a, 0x1234abcd);
    seed(fd_b, name_b, 0x87654321);
    REQUIRE(HiveOpenFd(-1, name_a, 0, &hive) == HIVE_INVALID_PARAMETER);
    REQUIRE(HiveOpenFd(fd_b, name_a, 0, &hive) == HIVE_NOT_REGISTRY_FILE);
    REQUIRE(HiveOpenFd(fd_b, name_b, 1, &hive) == HIVE_INVALID_PARAMETER);

    int sockets[3][2];
    for (size_t i = 0; i < UNITS(sockets); ++i)
        REQUIRE(socketpair(AF_UNIX, SOCK_SEQPACKET | SOCK_CLOEXEC, 0, sockets[i]) == 0);
    pid_t server = fork();
    REQUIRE(server >= 0);
    if (!server) serve(fd_a, fd_b, sockets);
    REQUIRE(close(fd_a) == 0 && close(fd_b) == 0);
    for (size_t i = 0; i < UNITS(sockets); ++i) REQUIRE(close(sockets[i][1]) == 0);
    Client a = {.socket = sockets[0][0]}, read_a = {.socket = sockets[1][0]}, b = {.socket = sockets[2][0]};

    expect_count(a, 0x1234abcd);
    expect_count(b, 0x87654321);
    set_count(a, 0x10203040, HIVE_SUCCESS);
    expect_count(read_a, 0x10203040);
    set_count(read_a, 0, HIVE_ACCESS_DENIED);
    expect_malformed(a, 0x10203040);
    expect_count(b, 0x87654321);
    set_count(b, 0xfedcba98, HIVE_SUCCESS);

    uint8_t payload[HIVE_MAX_DATA_BYTES];
    for (size_t i = 0; i < sizeof(payload); ++i) payload[i] = (uint8_t)(i ^ 0xa5);
    Reply r;
    query(a, wide_value, UNITS(wide_value), 2, HIVE_OBJECT_NAME_NOT_FOUND, &r);
    empty_reply(&r);
    set(a, wide_value, UNITS(wide_value), REG_BINARY, payload, 8, HIVE_SUCCESS);
    set(a, wide_lower, UNITS(wide_lower), REG_BINARY, payload, sizeof(payload), HIVE_SUCCESS);
    expect_value(a, wide_lower, UNITS(wide_lower), REG_BINARY, payload, sizeof(payload));
    query(a, wide_value, UNITS(wide_value), 255, HIVE_BUFFER_TOO_SMALL, &r);
    REQUIRE(r.bytes == HIVE_REPLY_HEADER_BYTES && HiveReadU32(r.record + 8) == REG_BINARY &&
            HiveReadU32(r.record + 12) == sizeof(payload));
    set(a, wide_lower, UNITS(wide_lower), REG_BINARY, payload + 1, 2, HIVE_SUCCESS);
    set(a, NULL, 0, REG_BINARY, NULL, 0, HIVE_SUCCESS);
    expect_value(a, NULL, 0, REG_BINARY, NULL, 0);

    uint16_t slot[HIVE_MAX_NAME_UNITS];
    for (size_t i = 0; i < UNITS(slot); ++i) slot[i] = 0x3bb;
    for (unsigned i = 3; i < HIVE_MAX_VALUES; ++i) {
        slot[0] = (uint16_t)('0' + i);
        set(a, slot, UNITS(slot), REG_BINARY, payload, 128, HIVE_SUCCESS);
    }
    slot[0] = 'z';
    set(a, slot, UNITS(slot), REG_BINARY, payload, sizeof(payload), HIVE_INSUFFICIENT_RESOURCES);
    query(a, slot, UNITS(slot), 0, HIVE_OBJECT_NAME_NOT_FOUND, &r);
    empty_reply(&r);
    slot[0] = (uint16_t)('0' + HIVE_MAX_VALUES - 1);

    for (size_t i = 0; i < UNITS(sockets); ++i) REQUIRE(close(sockets[i][0]) == 0);
    int child_status;
    REQUIRE(waitpid(server, &child_status, 0) == server && WIFEXITED(child_status) && !WEXITSTATUS(child_status));

    fd_a = grant_storage(path_a, O_RDONLY);
    REQUIRE(HiveOpenFd(fd_a, name_a, 0, &hive) == HIVE_SUCCESS);
    a = (Client){hive, READ_WRITE, -1};
    set_count(a, 0, HIVE_ACCESS_DENIED); // The backing fd cannot be upgraded by an endpoint grant.
    expect_count(a, 0x10203040);
    expect_value(a, wide_value, UNITS(wide_value), REG_BINARY, payload + 1, 2);
    expect_value(a, slot, UNITS(slot), REG_BINARY, payload, 128);
    HiveClose(hive);
    REQUIRE(close(fd_a) == 0);

    fd_b = grant_storage(path_b, O_RDWR);
    REQUIRE(HiveOpenFd(fd_b, name_b, 0, &hive) == HIVE_SUCCESS);
    b = (Client){hive, HIVE_QUERY_ACCESS, -1};
    expect_count(b, 0xfedcba98);
    query(b, wide_value, UNITS(wide_value), 0, HIVE_OBJECT_NAME_NOT_FOUND, &r);
    empty_reply(&r);
    HiveClose(hive);

    // A valid header with an interior (not cell-start) value-list reference.
    HCELL_INDEX root, interior;
    REQUIRE(pread(fd_b, &root, sizeof(root), FIELD_OFFSET(HBASE_BLOCK, RootCell)) == sizeof(root));
    off_t offset = HBLOCK_SIZE + root + sizeof(HCELL) + FIELD_OFFSET(CM_KEY_NODE, ValueList.List);
    REQUIRE(pread(fd_b, &interior, sizeof(interior), offset) == sizeof(interior));
    interior += 1;
    REQUIRE(pwrite(fd_b, &interior, sizeof(interior), offset) == sizeof(interior));
    REQUIRE(HiveOpenFd(fd_b, name_b, 0, &hive) == HIVE_REGISTRY_CORRUPT);
    REQUIRE(close(fd_b) == 0);
}

static void prove_failed_write(void)
{
    int fd = memfd_create("private-hive-seal-test", MFD_CLOEXEC | MFD_ALLOW_SEALING);
    REQUIRE(fd >= 0);
    seed(fd, NULL, 42);
    REQUIRE(fcntl(fd, F_ADD_SEALS, F_SEAL_WRITE) == 0);
    Hive *hive;
    REQUIRE(HiveOpenFd(fd, NULL, 0, &hive) == HIVE_SUCCESS);

    Client client = {hive, READ_WRITE, -1};
    set_count(client, 43, HIVE_REGISTRY_IO_FAILED);
    Reply r;
    query(client, count_name, UNITS(count_name), sizeof(uint32_t), HIVE_REGISTRY_IO_FAILED, &r);
    empty_reply(&r);
    HiveClose(hive);

    REQUIRE(HiveOpenFd(fd, NULL, 0, &hive) == HIVE_SUCCESS);
    expect_count((Client){hive, HIVE_QUERY_ACCESS, -1}, 42);
    HiveClose(hive);
    REQUIRE(close(fd) == 0);
}

static void serve_with_ro_view(int fd, int rw_fd, void *rw_view, Hive *hive, int sock[2],
                               unsigned *ipc_query_count_shm)
{
    REQUIRE(close(sock[0]) == 0);
    for (;;) {
        uint8_t request[HIVE_MAX_REQUEST_BYTES], reply[HIVE_MAX_REPLY_BYTES];
        ssize_t bytes = recv(sock[1], request, sizeof(request), MSG_TRUNC);
        REQUIRE(bytes >= 0);
        if (!bytes) break;
        if (bytes >= HIVE_REQUEST_HEADER_BYTES && HiveReadU32(request + 4) == HIVE_QUERY_VALUE)
            __atomic_fetch_add(ipc_query_count_shm, 1u, __ATOMIC_RELAXED);
        size_t sent = HiveDispatch(hive, READ_WRITE, request, (size_t)bytes, reply, sizeof(reply));
        send_record(sock[1], reply, sent);
    }
    REQUIRE(close(sock[1]) == 0);
    HiveDestroyRoShm(hive, rw_view, rw_fd);
    HiveClose(hive);
    REQUIRE(close(fd) == 0);
    _exit(0);
}

static void prove_zero_copy_ro_view(void)
{
    int fd = memfd_create("private-hive-ro-view-test", MFD_CLOEXEC | MFD_ALLOW_SEALING);
    REQUIRE(fd >= 0);
    seed(fd, name_a, 0x11223344u);

    Hive *hive = NULL;
    REQUIRE(HiveOpenFd(fd, name_a, 0, &hive) == HIVE_SUCCESS);

    int rw_fd = -1, ro_fd = -1;
    void *rw_view = NULL;
    REQUIRE(HiveCreateRoShm(hive, &rw_fd, &ro_fd, &rw_view) == 1);

    // Shared counter to prove the server received ZERO IPC query syscalls during Ring-3 reads.
    unsigned *ipc_queries = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED | MAP_ANONYMOUS, -1, 0);
    REQUIRE(ipc_queries != MAP_FAILED);
    *ipc_queries = 0u;

    int sock[2];
    REQUIRE(socketpair(AF_UNIX, SOCK_SEQPACKET | SOCK_CLOEXEC, 0, sock) == 0);

    pid_t server = fork();
    REQUIRE(server >= 0);
    if (!server) {
        REQUIRE(close(ro_fd) == 0);
        serve_with_ro_view(fd, rw_fd, rw_view, hive, sock, ipc_queries);
    }

    // Client process drops all RW handles/views; keeps ONLY kernel-enforced O_RDONLY ro_fd + IPC socket.
    HiveDestroyRoShm(hive, rw_view, rw_fd);
    HiveClose(hive);
    REQUIRE(close(fd) == 0);
    REQUIRE(close(sock[1]) == 0);

    // 1. Kernel-enforced RO check: attempting PROT_WRITE | MAP_SHARED on ro_fd MUST fail with EACCES.
    errno = 0;
    void *bad_rw = mmap(NULL, HIVE_RO_VIEW_BYTES, PROT_READ | PROT_WRITE, MAP_SHARED, ro_fd, 0);
    REQUIRE(bad_rw == MAP_FAILED && errno == EACCES);

    // 2. Map strictly PROT_READ and query values in-place in Ring 3 (0 copies, 0 syscalls).
    const void *ro_view = NULL;
    REQUIRE(HiveMapRoView(ro_fd, &ro_view) == 1);
    REQUIRE(close(ro_fd) == 0);

    uintptr_t bin_start = (uintptr_t)ro_view + 2 * HIVE_RO_PAGE_BYTES;
    uintptr_t bin_end = (uintptr_t)ro_view + HIVE_RO_VIEW_BYTES;

    HiveValueSlice slice;
    REQUIRE(HiveQueryValueZeroCopy(ro_view, HIVE_RO_VIEW_BYTES, lower_count, UNITS(lower_count), &slice) == HIVE_SUCCESS);
    REQUIRE(slice.type == REG_DWORD && slice.length == 4u);
    REQUIRE((uintptr_t)slice.data >= bin_start && (uintptr_t)slice.data + slice.length <= bin_end);
    REQUIRE(HiveReadU32((const uint8_t *)slice.data) == 0x11223344u);
    uint32_t gen0 = slice.generation;
    REQUIRE((gen0 & 1u) == 0u && gen0 >= 2u);

    // Absent value returns HIVE_OBJECT_NAME_NOT_FOUND with 0 IPC calls.
    REQUIRE(HiveQueryValueZeroCopy(ro_view, HIVE_RO_VIEW_BYTES, wide_value, UNITS(wide_value), &slice) ==
            HIVE_OBJECT_NAME_NOT_FOUND);

    // 3. Writes still go through the hive service over IPC and bump generation by +2.
    Client ipc_client = {NULL, READ_WRITE, sock[0]};
    set_count(ipc_client, 0x55667788u, HIVE_SUCCESS);

    uint8_t big_payload[HIVE_MAX_DATA_BYTES];
    for (size_t i = 0; i < sizeof(big_payload); ++i) big_payload[i] = (uint8_t)((i * 7u) ^ 0x3cu);
    set(ipc_client, wide_value, UNITS(wide_value), REG_BINARY, big_payload, sizeof(big_payload), HIVE_SUCCESS);
    set(ipc_client, NULL, 0, REG_BINARY, NULL, 0, HIVE_SUCCESS);

    // 4. Execute 10,000 Ring-3 zero-copy queries (small inline + 256B external + Unicode case-fold + default)
    //    and prove 0 copies (direct pointer into ro_view bin) and 0 IPC syscalls!
    for (int iter = 0; iter < 2500; ++iter) {
        REQUIRE(HiveQueryValueZeroCopy(ro_view, HIVE_RO_VIEW_BYTES, count_name, UNITS(count_name), &slice) == HIVE_SUCCESS);
        REQUIRE(slice.type == REG_DWORD && slice.length == 4u && slice.generation == gen0 + 6u);
        REQUIRE((uintptr_t)slice.data >= bin_start && (uintptr_t)slice.data + slice.length <= bin_end);
        REQUIRE(HiveReadU32((const uint8_t *)slice.data) == 0x55667788u);

        REQUIRE(HiveQueryValueZeroCopy(ro_view, HIVE_RO_VIEW_BYTES, wide_lower, UNITS(wide_lower), &slice) == HIVE_SUCCESS);
        REQUIRE(slice.type == REG_BINARY && slice.length == sizeof(big_payload) && slice.generation == gen0 + 6u);
        REQUIRE((uintptr_t)slice.data >= bin_start && (uintptr_t)slice.data + slice.length <= bin_end);
        REQUIRE(memcmp(slice.data, big_payload, sizeof(big_payload)) == 0);

        REQUIRE(HiveQueryValueZeroCopy(ro_view, HIVE_RO_VIEW_BYTES, NULL, 0, &slice) == HIVE_SUCCESS);
        REQUIRE(slice.type == REG_BINARY && slice.length == 0u && slice.data == NULL);

        REQUIRE(HiveQueryValueZeroCopy(ro_view, HIVE_RO_VIEW_BYTES, lower_count, UNITS(lower_count), &slice) == HIVE_SUCCESS);
        REQUIRE(HiveReadU32((const uint8_t *)slice.data) == 0x55667788u);
    }
    REQUIRE(__atomic_load_n(ipc_queries, __ATOMIC_ACQUIRE) == 0u);

    // Invalid parameters rejected cleanly.
    uint16_t nul_name[2] = {'a', 0};
    REQUIRE(HiveQueryValueZeroCopy(ro_view, HIVE_RO_VIEW_BYTES, nul_name, 2, &slice) == HIVE_INVALID_PARAMETER);
    REQUIRE(HiveQueryValueZeroCopy(ro_view, 64, count_name, UNITS(count_name), &slice) == HIVE_INVALID_PARAMETER);

    HiveUnmapRoView(ro_view);
    REQUIRE(close(sock[0]) == 0);
    int child_status = 0;
    REQUIRE(waitpid(server, &child_status, 0) == server && WIFEXITED(child_status) && !WEXITSTATUS(child_status));
    REQUIRE(munmap(ipc_queries, 4096) == 0);
}

int main(int argc, char **argv)
{
    REQUIRE(argc == 2 || argc == 3);
    if (argc == 2) {
        build_fixture(argv[1]);
    } else {
        prove_private_hives(argv[1], argv[2]);
        prove_failed_write();
        prove_zero_copy_ro_view();
        puts("CMLIB: bounded value IPC, denial, private descriptors, reopen, I/O failure, malformed input and 0-copy RO shared hive view PASS");
    }
    return 0;
}
