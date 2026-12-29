/*
 * rbt_guest_probe.c — Minimal C11 Linux guest end-to-end probe for rbt-os.
 *
 * Exercises:
 *   1. virtio-fs mount ("nixstore" -> /nix/store), reads /nix/store/rbt-demo/hello.txt,
 *      verifies write fails with EROFS.
 *   2. AF_VSOCK CID 2 port 5000 (RWL1): SHM_CREATE, SHM_DATA, wl_surface.commit WIRE,
 *      SHM_CLOSE.
 *   3. AF_VSOCK CID 2 port 5001 (portal RCT1): any direct path access -> ERR.
 *   4. AF_VSOCK CID 2 port 5002 (system-linux RCT1): health -> OK, shell -> ERR.
 *
 * Prints "[LINUX-GUEST-PROBE] ALL PASS" and exits 0 when all checks pass.
 */

#define _GNU_SOURCE

#include "rbt_vsock_proto.h"

#include <errno.h>
#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mount.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <unistd.h>
#include <linux/vm_sockets.h>

#define PROBE_DEMO_DIR   "/nix/store"
#define PROBE_DEMO_FILE  "/nix/store/rbt-demo/hello.txt"
#define PROBE_RO_TEST    "/nix/store/rbt-demo/write-should-fail.txt"
#define PROBE_RESP_MAX   8192u

static int write_all(int fd, const void *buf, size_t len) {
    const uint8_t *p = (const uint8_t *)buf;
    size_t off = 0u;
    while (off < len) {
        ssize_t n = send(fd, p + off, len - off, MSG_NOSIGNAL);
        if (n < 0) {
            if (errno == EINTR) {
                continue;
            }
            return -1;
        }
        if (n == 0) {
            return -1;
        }
        off += (size_t)n;
    }
    return 0;
}

static int read_exact(int fd, void *buf, size_t len) {
    uint8_t *p = (uint8_t *)buf;
    size_t off = 0u;
    while (off < len) {
        ssize_t n = recv(fd, p + off, len - off, 0);
        if (n < 0) {
            if (errno == EINTR) {
                continue;
            }
            return -1;
        }
        if (n == 0) {
            return -1;
        }
        off += (size_t)n;
    }
    return 0;
}

static int connect_vsock_host(uint32_t port) {
    int fd;
    struct sockaddr_vm addr;

    fd = socket(AF_VSOCK, SOCK_STREAM, 0);
    if (fd < 0) {
        fprintf(stderr, "[LINUX-GUEST-PROBE] socket(AF_VSOCK) port=%u failed: %s\n",
                (unsigned)port, strerror(errno));
        return -1;
    }
    memset(&addr, 0, sizeof(addr));
    addr.svm_family = AF_VSOCK;
    addr.svm_cid = RBT_VSOCK_CID_HOST;
    addr.svm_port = port;
    if (connect(fd, (struct sockaddr *)&addr, sizeof(addr)) != 0) {
        fprintf(stderr, "[LINUX-GUEST-PROBE] connect(cid=%u, port=%u) failed: %s\n",
                (unsigned)RBT_VSOCK_CID_HOST, (unsigned)port, strerror(errno));
        close(fd);
        return -1;
    }
    return fd;
}

static int send_wl_frame(int fd, uint16_t frame_type, const uint8_t *payload, uint32_t len) {
    uint8_t hdr_bytes[RBT_WL_HEADER_SIZE];
    rbt_wl_header_t hdr;
    hdr.magic = RBT_WL_MAGIC;
    hdr.frame_type = frame_type;
    hdr.flags = 0u;
    hdr.payload_len = len;
    if (rbt_wl_encode_header(hdr_bytes, &hdr) != RBT_PROTO_OK) {
        return -1;
    }
    if (write_all(fd, hdr_bytes, sizeof(hdr_bytes)) != 0) {
        return -1;
    }
    if (len > 0u && payload != NULL) {
        return write_all(fd, payload, len);
    }
    return 0;
}

static int send_ctl_json(int fd, uint16_t msg_type, const char *json) {
    uint8_t hdr_bytes[RBT_CTL_HEADER_SIZE];
    rbt_ctl_header_t hdr;
    uint32_t len = (uint32_t)strlen(json);
    hdr.magic = RBT_CTL_MAGIC;
    hdr.msg_type = msg_type;
    hdr.flags = RBT_CTL_FLAG_NONE;
    hdr.payload_len = len;
    if (rbt_ctl_encode_header(hdr_bytes, &hdr) != RBT_PROTO_OK) {
        return -1;
    }
    if (write_all(fd, hdr_bytes, sizeof(hdr_bytes)) != 0) {
        return -1;
    }
    return write_all(fd, json, len);
}

static int recv_ctl_json(int fd, uint16_t *type_out, char *buf, size_t cap) {
    uint8_t hdr_bytes[RBT_CTL_HEADER_SIZE];
    rbt_ctl_header_t hdr;
    if (read_exact(fd, hdr_bytes, sizeof(hdr_bytes)) != 0) {
        return -1;
    }
    if (rbt_ctl_decode_header(hdr_bytes, &hdr) != RBT_PROTO_OK) {
        return -1;
    }
    if (hdr.payload_len >= cap) {
        return -1;
    }
    if (hdr.payload_len > 0u) {
        if (read_exact(fd, buf, hdr.payload_len) != 0) {
            return -1;
        }
    }
    buf[hdr.payload_len] = '\0';
    *type_out = hdr.msg_type;
    return 0;
}

static int probe_virtiofs(void) {
    char buf[512];
    int fd;
    ssize_t n;

    if (mkdir("/nix", 0755) != 0 && errno != EEXIST) {
        fprintf(stderr, "[LINUX-GUEST-PROBE] mkdir /nix failed: %s\n", strerror(errno));
        return -1;
    }
    if (mkdir(PROBE_DEMO_DIR, 0755) != 0 && errno != EEXIST) {
        fprintf(stderr, "[LINUX-GUEST-PROBE] mkdir %s failed: %s\n", PROBE_DEMO_DIR, strerror(errno));
        return -1;
    }
    if (mount("nixstore", PROBE_DEMO_DIR, "virtiofs", MS_RDONLY, NULL) != 0 && errno != EBUSY) {
        fprintf(stderr, "[LINUX-GUEST-PROBE] mount virtiofs nixstore failed: %s\n", strerror(errno));
        return -1;
    }

    fd = open(PROBE_DEMO_FILE, O_RDONLY);
    if (fd < 0) {
        fprintf(stderr, "[LINUX-GUEST-PROBE] open %s failed: %s\n", PROBE_DEMO_FILE, strerror(errno));
        return -1;
    }
    n = read(fd, buf, sizeof(buf) - 1u);
    close(fd);
    if (n <= 0) {
        fprintf(stderr, "[LINUX-GUEST-PROBE] read %s failed: n=%ld errno=%s\n",
                PROBE_DEMO_FILE, (long)n, strerror(errno));
        return -1;
    }
    buf[n] = '\0';
    if (strstr(buf, "rbt-os") == NULL) {
        fprintf(stderr, "[LINUX-GUEST-PROBE] unexpected hello.txt content: %s\n", buf);
        return -1;
    }
    printf("[LINUX-GUEST-PROBE] virtiofs read OK: %s", buf);
    if (buf[n - 1] != '\n') {
        putchar('\n');
    }

    fd = open(PROBE_RO_TEST, O_WRONLY | O_CREAT | O_TRUNC, 0644);
    if (fd >= 0) {
        close(fd);
        fprintf(stderr, "[LINUX-GUEST-PROBE] FAIL: write to RO virtiofs succeeded\n");
        return -1;
    }
    if (errno != EROFS) {
        fprintf(stderr, "[LINUX-GUEST-PROBE] FAIL: expected EROFS, got %d (%s)\n",
                errno, strerror(errno));
        return -1;
    }
    printf("[LINUX-GUEST-PROBE] virtiofs write rejected with EROFS OK\n");
    return 0;
}

static int probe_rwl1_vsock(void) {
    int fd = connect_vsock_host(RBT_WL_VSOCK_PORT);
    uint8_t create_pl[RBT_WL_SHM_CREATE_SIZE];
    uint8_t data_pl[RBT_WL_SHM_DATA_HDR_SIZE + 4u];
    uint8_t wl_commit[8];
    uint8_t close_pl[RBT_WL_SHM_CLOSE_SIZE];

    if (fd < 0) {
        return -1;
    }
    if (rbt_wl_encode_shm_create(create_pl, 1u, 64u) != RBT_PROTO_OK ||
        send_wl_frame(fd, RBT_WL_FRAME_SHM_CREATE, create_pl, sizeof(create_pl)) != 0) {
        close(fd);
        return -1;
    }
    if (rbt_wl_encode_shm_data_hdr(data_pl, 1u, 0u, 4u) != RBT_PROTO_OK) {
        close(fd);
        return -1;
    }
    data_pl[RBT_WL_SHM_DATA_HDR_SIZE + 0u] = 0x11u;
    data_pl[RBT_WL_SHM_DATA_HDR_SIZE + 1u] = 0x22u;
    data_pl[RBT_WL_SHM_DATA_HDR_SIZE + 2u] = 0x33u;
    data_pl[RBT_WL_SHM_DATA_HDR_SIZE + 3u] = 0x44u;
    if (send_wl_frame(fd, RBT_WL_FRAME_SHM_DATA, data_pl, sizeof(data_pl)) != 0) {
        close(fd);
        return -1;
    }
    /* Wayland wl_surface.commit: object_id=1, size=8, opcode=6 */
    rbt_put_le32(wl_commit + 0, 1u);
    rbt_put_le32(wl_commit + 4, (8u << 16) | 6u);
    if (send_wl_frame(fd, RBT_WL_FRAME_WIRE, wl_commit, sizeof(wl_commit)) != 0) {
        close(fd);
        return -1;
    }
    if (rbt_wl_encode_shm_close(close_pl, 1u) != RBT_PROTO_OK ||
        send_wl_frame(fd, RBT_WL_FRAME_SHM_CLOSE, close_pl, sizeof(close_pl)) != 0) {
        close(fd);
        return -1;
    }
    close(fd);
    printf("[LINUX-GUEST-PROBE] vsock port 5000 RWL1 OK\n");
    return 0;
}

/* An ERR ends a portal stream, so every denial is probed on its own connection. */
static int probe_portal_denied(uint16_t msg_type, const char *json) {
    int fd = connect_vsock_host(RBT_PORTAL_VSOCK_PORT);
    uint16_t rtype = 0u;
    char resp[PROBE_RESP_MAX] = {0};
    int rc = 0;

    if (fd < 0) {
        return -1;
    }
    if (send_ctl_json(fd, msg_type, json) != 0 ||
        recv_ctl_json(fd, &rtype, resp, sizeof(resp)) != 0 ||
        rtype != RBT_CTL_RESP_ERR) {
        fprintf(stderr, "[LINUX-GUEST-PROBE] portal path access did not fail closed "
                "req=%s type=0x%x resp=%s\n", json, (unsigned)rtype, resp);
        rc = -1;
    }
    close(fd);
    return rc;
}

static int probe_portal_vsock(void) {
    static const char *const denied[] = {
        "{\"op\":\"read\",\"path\":\"welcome.txt\"}",
        "{\"path\":\"welcome.txt\"}",
        "{\"op\":\"read\",\"path\":\"../secret\"}",
    };
    size_t i;

    for (i = 0; i < sizeof(denied) / sizeof(denied[0]); i++) {
        if (probe_portal_denied(RBT_CTL_PORTAL_FILE_OPEN, denied[i]) != 0 ||
            probe_portal_denied(RBT_CTL_PORTAL_FILE_SAVE, denied[i]) != 0) {
            return -1;
        }
    }
    printf("[LINUX-GUEST-PROBE] vsock port 5001 portal OK\n");
    return 0;
}

static int probe_system_linux_vsock(void) {
    int fd = connect_vsock_host(RBT_SYSTEM_LINUX_VSOCK_PORT);
    uint16_t rtype = 0u;
    char resp[PROBE_RESP_MAX];

    if (fd < 0) {
        return -1;
    }
    if (send_ctl_json(fd, RBT_CTL_SYSTEM_LINUX_REQUEST, "{\"verb\":\"health\"}") != 0 ||
        recv_ctl_json(fd, &rtype, resp, sizeof(resp)) != 0 ||
        rtype != RBT_CTL_RESP_OK ||
        strstr(resp, "heartbeats") == NULL) {
        fprintf(stderr, "[LINUX-GUEST-PROBE] system-linux health failed type=0x%x resp=%s\n", (unsigned)rtype, resp);
        close(fd);
        return -1;
    }
    if (send_ctl_json(fd, RBT_CTL_SYSTEM_LINUX_REQUEST, "{\"verb\":\"shell\"}") != 0 ||
        recv_ctl_json(fd, &rtype, resp, sizeof(resp)) != 0 ||
        rtype != RBT_CTL_RESP_ERR) {
        fprintf(stderr, "[LINUX-GUEST-PROBE] system-linux shell did not fail closed type=0x%x resp=%s\n",
                (unsigned)rtype, resp);
        close(fd);
        return -1;
    }
    close(fd);
    printf("[LINUX-GUEST-PROBE] vsock port 5002 system-linux OK\n");
    return 0;
}

int main(void) {
    if (probe_virtiofs() != 0) {
        return 1;
    }
    if (probe_rwl1_vsock() != 0) {
        return 2;
    }
    if (probe_portal_vsock() != 0) {
        return 3;
    }
    if (probe_system_linux_vsock() != 0) {
        return 4;
    }
    printf("[LINUX-GUEST-PROBE] ALL PASS\n");
    fflush(stdout);
    return 0;
}
