/* Connect the known test keyboard through Linux L2CAP, HIDP and evdev.
 * The descriptor is supplied here instead of using a BlueZ SDP client.
 * Keep the socket and ioctl ABI local so guest builds need no libbluetooth. */
#include <errno.h>
#include <fcntl.h>
#include <glob.h>
#include <linux/input.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/socket.h>
#include <unistd.h>

struct l2cap_addr {
    sa_family_t family;
    uint16_t psm;
    uint8_t bdaddr[6];
    uint16_t cid;
    uint8_t addr_type;
};

/* Linux net/bluetooth/hidp/hidp.h */
struct hidp_add {
    int ctrl_sock, intr_sock;
    uint16_t parser, rd_size;
    uint8_t *rd_data;
    uint8_t country, subclass;
    uint16_t vendor, product, version;
    uint32_t flags, idle_to;
    char name[128];
};

static uint8_t keyboard[] = {
    0x05, 1, 0x09, 6, 0xA1, 1, 0x85, 1, /* keyboard, report ID 1 */
    0x05, 7, 0x19, 0xE0, 0x29, 0xE7, 0x15, 0, 0x25, 1,
    0x75, 1, 0x95, 8, 0x81, 2,          /* modifiers */
    0x75, 8, 0x95, 1, 0x81, 1,          /* reserved byte */
    0x19, 0, 0x29, 0x65, 0x15, 0, 0x25, 0x65,
    0x75, 8, 0x95, 6, 0x81, 0, 0xC0,   /* six keyboard usages */
    0x05, 1, 0x09, 2, 0xA1, 1, 0x85, 2, /* mouse, report ID 2 */
    0x09, 1, 0xA1, 0, 0x05, 9, 0x19, 1, 0x29, 3,
    0x15, 0, 0x25, 1, 0x75, 1, 0x95, 3, 0x81, 2,
    0x75, 5, 0x95, 1, 0x81, 1,
    0x05, 1, 0x09, 0x30, 0x09, 0x31, 0x09, 0x38,
    0x15, 0x81, 0x25, 0x7F, 0x75, 8, 0x95, 3, 0x81, 6, 0xC0, 0xC0,
    0x05, 0x0C, 0x09, 1, 0xA1, 1, 0x85, 3, /* consumer, report ID 3 */
    0x09, 0xE2, 0x09, 0xE9, 0x09, 0xEA,
    0x15, 0, 0x25, 1, 0x75, 1, 0x95, 3, 0x81, 2,
    0x75, 5, 0x95, 1, 0x81, 1, 0xC0
};
static const char device_name[] = "fakebt HID oracle keyboard";

static void die(const char *op)
{
    perror(op);
    exit(1);
}

static int channel(int psm)
{
    struct l2cap_addr addr = { .family = AF_BLUETOOTH, .psm = psm,
                              .bdaddr = { 1, 0, 15, 220, 27, 0 } };
    uint8_t security[2] = { 2, 0 };  /* BT_SECURITY_MEDIUM (encrypted) */
    int fd = socket(AF_BLUETOOTH, SOCK_SEQPACKET, 0 /* BTPROTO_L2CAP */);
    if (fd < 0 || setsockopt(fd, 274 /* SOL_BLUETOOTH */, 4 /* BT_SECURITY */,
                            security, sizeof security))
        die("L2CAP security");
    if (connect(fd, (struct sockaddr *)&addr, sizeof addr))
        die(psm == 0x11 ? "HID control connect" : "HID interrupt connect");
    return fd;
}

static unsigned evdev(struct pollfd *pfd, unsigned cap)
{
    unsigned count = 0;
    glob_t paths = {0};
    if (!glob("/dev/input/event*", 0, NULL, &paths)) {
        for (size_t i = 0; i < paths.gl_pathc && count < cap; ++i) {
            char name[128];
            int fd = open(paths.gl_pathv[i], O_RDONLY);
            if (fd >= 0) {
                if (ioctl(fd, EVIOCGNAME(sizeof name), name) >= 0 &&
                    !strncmp(name, device_name, sizeof device_name - 1) &&
                    (!name[sizeof device_name - 1] || name[sizeof device_name - 1] == ' '))
                    pfd[count++] = (struct pollfd){.fd = fd, .events = POLLIN};
                else
                    close(fd);
            }
        }
    }
    globfree(&paths);
    return count;
}

int main(int argc, char **argv)
{
    if (argc != 2 || (strcmp(argv[1], "ax211") && strcmp(argv[1], "mt7922")))
        return 2;
    int ctrl = channel(0x11), intr = channel(0x13);
    int hidp = socket(AF_BLUETOOTH, SOCK_RAW, 6 /* BTPROTO_HIDP */);
    struct hidp_add add = { .ctrl_sock = ctrl, .intr_sock = intr, .parser = 0x0111,
                            .rd_size = sizeof keyboard, .rd_data = keyboard,
                            .subclass = 0x40, .vendor = 0x1b, .product = 1, .version = 1 };
    strcpy(add.name, device_name);
    if (hidp < 0 || ioctl(hidp, _IOW('H', 200, int), &add))
        die("HIDPCONNADD");
    struct pollfd pfd[4];
    unsigned count = 0;
    for (unsigned attempt = 0; attempt < 40; ++attempt) {
        count = evdev(pfd, sizeof pfd / sizeof pfd[0]);
        if (count >= 2)
            break;
        while (count > 0)
            close(pfd[--count].fd);
        usleep(50000);
    }
    if (count < 2) {
        errno = ENODEV;
        die("HIDP evdev");
    }
    const uint8_t report_mode = 0x71;
    if (send(ctrl, &report_mode, sizeof report_mode, 0) != sizeof report_mode)
        die("HIDP SET_PROTOCOL");
    const int key = !strcmp(argv[1], "ax211") ? KEY_A : KEY_B;
    const int keys[] = { KEY_LEFTSHIFT, key, BTN_LEFT, KEY_VOLUMEUP };
    unsigned states[4] = {0};
    int xyz[3] = {0};
    for (;;) {
        int n = poll(pfd, count, 1000);
        if (n < 0)
            die("evdev poll");
        if (!n)
            break;
        for (unsigned p = 0; p < count; ++p) {
            if (!(pfd[p].revents & POLLIN)) {
                if (pfd[p].revents) {
                    errno = EIO;
                    die("evdev disconnected");
                }
                continue;
            }
            struct input_event events[16];
            ssize_t len = read(pfd[p].fd, events, sizeof events);
            if (len <= 0)
                die("evdev read");
            for (size_t i = 0; i < len / sizeof events[0]; ++i) {
                struct input_event e = events[i];
                if (e.type == EV_REL) {
                    if (e.code == REL_X) xyz[0] += e.value;
                    if (e.code == REL_Y) xyz[1] += e.value;
                    if (e.code == REL_WHEEL) xyz[2] += e.value;
                } else if (e.type == EV_KEY) {
                    unsigned k = 0;
                    while (k < 4 && keys[k] != e.code)
                        ++k;
                    if (k >= 4 || states[k] >= 2 || e.value != (states[k] == 0)) {
                        fprintf(stderr, "unexpected evdev key %u value %d\n", e.code, e.value);
                        return 1;
                    }
                    ++states[k];
                }
            }
        }
    }
    if (states[0] != 2 || states[1] != 2 || states[2] != 2 || states[3] != 2 ||
        xyz[0] != 6 || xyz[1] != -4 || xyz[2] != 1) {
        fprintf(stderr, "HID composite edges=%u/%u/%u/%u rel=%d/%d/%d\n",
                states[0], states[1], states[2], states[3], xyz[0], xyz[1], xyz[2]);
        return 1;
    }
    puts("[bt] HIDP evdev observed keyboard, relative pointer, and consumer reports");
    return 0;
}
