/* Real TCP listeners and bounded connect probes for the private VM network. */
#include <arpa/inet.h>
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

static void fail(const char *why)
{
    perror(why);
    exit(1);
}

static int addr(const char *ip, const char *port, struct sockaddr_in *out)
{
    char *end;
    long p = strtol(port, &end, 10);
    *out = (struct sockaddr_in){ .sin_family = AF_INET, .sin_port = htons(p) };
    return end != port && !*end && p > 0 && p < 65536 &&
           inet_pton(AF_INET, ip, &out->sin_addr) == 1;
}

static int exact(int fd, unsigned char *buf, size_t len, int sending)
{
    while (len) {
        ssize_t n = sending ? write(fd, buf, len) : read(fd, buf, len);
        if (n <= 0)
            return 0;
        buf += n;
        len -= n;
    }
    return 1;
}

int main(int argc, char **argv)
{
    struct sockaddr_in endpoint;
    unsigned char data[4096];
    int yes = 1;
    if (argc != 4 || !addr(argv[2], argv[3], &endpoint))
        return 2;
    const char *op = argv[1];
    int fd = socket(AF_INET, SOCK_STREAM, 0);
    if (fd < 0)
        fail("socket");
    signal(SIGPIPE, SIG_IGN);
    if (!strcmp(op, "listen")) {
        if (setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, sizeof(yes)) ||
            bind(fd, (void *)&endpoint, sizeof(endpoint)) || listen(fd, 4))
            fail("listen");
        printf("HVISO-LISTEN %s:%s\n", argv[2], argv[3]);
        fflush(stdout);
        for (;;) {
            struct sockaddr_in peer;
            socklen_t size = sizeof(peer);
            int conn = accept(fd, (void *)&peer, &size);
            if (conn < 0)
                fail("accept");
            printf("HVISO-ACCEPT %s:%s from=%s\n", argv[2], argv[3], inet_ntoa(peer.sin_addr));
            fflush(stdout);
            struct timeval timeout = { .tv_sec = 4 };
            if (setsockopt(conn, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout)) ||
                setsockopt(conn, SOL_SOCKET, SO_SNDTIMEO, &timeout, sizeof(timeout)))
                fail("socket timeout");
            if (exact(conn, data, sizeof(data), 0))
                exact(conn, data, sizeof(data), 1);
            close(conn);
        }
    }
    alarm(5);
    if (!strcmp(op, "deny")) {
        if (fcntl(fd, F_SETFL, O_NONBLOCK))
            fail("fcntl");
        if (connect(fd, (void *)&endpoint, sizeof(endpoint)) == 0 || errno != EINPROGRESS)
            return 1;
        struct pollfd p = { .fd = fd, .events = POLLOUT };
        return poll(&p, 1, 1500) == 0 ? 0 : 1;
    }
    if (strcmp(op, "echo"))
        return 2;
    if (connect(fd, (void *)&endpoint, sizeof(endpoint)))
        fail("connect");
    for (size_t i = 0; i < sizeof(data); i++)
        data[i] = i ^ (i >> 8);
    if (!exact(fd, data, sizeof(data), 1) || !exact(fd, data, sizeof(data), 0))
        fail("exchange");
    for (size_t i = 0; i < sizeof(data); i++)
        if (data[i] != (unsigned char)(i ^ (i >> 8)))
            return 1;
    return 0;
}
