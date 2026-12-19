/* A Linux SCO socket exercises btusb's actual isochronous transport. */
#include <errno.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/time.h>
#include <unistd.h>

struct sco_addr {
    sa_family_t family;
    uint8_t bdaddr[6];
};

static void die(const char *op)
{
    perror(op);
    exit(1);
}

static int open_sco(void)
{
    struct sco_addr peer = { .family = AF_BLUETOOTH, .bdaddr = {1, 0, 15, 220, 27, 0} };
    struct timeval timeout = { .tv_sec = 4 };
    int fd = socket(AF_BLUETOOTH, SOCK_SEQPACKET, 2 /* BTPROTO_SCO */);
    if (fd < 0 || setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof timeout) ||
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, sizeof timeout) ||
        connect(fd, (struct sockaddr *)&peer, sizeof peer))
        die("connect SCO");
    /* btusb selects the isochronous alternate via deferred work. */
    usleep(100000);
    return fd;
}

static void frame(int fd, unsigned sequence, int echo)
{
    uint8_t data[48], rx[256];
    for (size_t i = 0; i < sizeof data; ++i)
        data[i] = (uint8_t)(sequence * 61 + i * 11);
    if (send(fd, data, sizeof data, 0) != sizeof data)
        die("send SCO frame");
    if (!echo)
        return;
    ssize_t n = recv(fd, rx, sizeof rx, 0);
    if (n < 0)
        die("receive SCO frame");
    if (n != sizeof data || memcmp(data, rx, sizeof data)) {
        fprintf(stderr, "SCO frame %u was stale or corrupt (length %zd)\n", sequence, n);
        exit(1);
    }
}

int main(void)
{
    int fd = open_sco();
    frame(fd, 1, 1);
    frame(fd, 2, 0); /* close with a frame still in flight */
    close(fd);
    sleep(1);
    fd = open_sco();
    frame(fd, 3, 1);
    frame(fd, 4, 1);
    close(fd);
    puts("[bt] SCO audio bytes matched on initial and reopened links");
    return 0;
}
