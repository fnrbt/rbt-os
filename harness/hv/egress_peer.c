/* Linux fixture. The guest gets real socket traffic, not synthesized TCP. */
#include <arpa/inet.h>
#include <poll.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <unistd.h>

static void fail(const char *what)
{
    fprintf(stderr, "HVEGRESS-PEER-FAIL: %s\n", what);
    exit(1);
}

static int bound_socket(const char *ip, unsigned port, int type)
{
    int fd = socket(AF_INET, type, 0);
    struct sockaddr_in a = { .sin_family = AF_INET, .sin_port = htons(port),
                             .sin_addr.s_addr = inet_addr(ip) };
    if (fd < 0 || bind(fd, (struct sockaddr *)&a, sizeof(a)))
        fail("bind");
    return fd;
}

static void check_source(const struct sockaddr_in *a)
{
    /* The peer has no route back to vmnet's 10.0.100.2. */
    if (a->sin_addr.s_addr != inet_addr("10.0.200.2"))
        fail("unexpected source (no masquerade)");
}

static void dns_reply(int fd)
{
    static const unsigned char question[] = {
        6, 'e','g','r','e','s','s', 3, 'f','s','c', 4, 't','e','s','t', 0,
        0, 1, 0, 1 /* A, IN */
    };
    static const unsigned char answer[] = {
        0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 30, 0, 4, 10, 0, 201, 2
    };
    unsigned char msg[512];
    struct sockaddr_in a;
    socklen_t addrlen = sizeof(a);
    ssize_t got = recvfrom(fd, msg, sizeof(msg), 0, (struct sockaddr *)&a, &addrlen);
    if (got < 0)
        fail("DNS receive");
    check_source(&a);
    size_t end = 12 + sizeof(question);
    if ((size_t)got < end || msg[2] & 0xf8 || msg[4] || msg[5] != 1 ||
        memcmp(msg + 12, question, sizeof(question)))
        fail("unexpected DNS query");
    msg[2] = 0x84 | (msg[2] & 1); /* response, authoritative, preserve RD */
    memset(msg + 3, 0, 9);
    msg[5] = msg[7] = 1;
    memcpy(msg + end, answer, sizeof(answer));
    if (sendto(fd, msg, end + sizeof(answer), 0, (struct sockaddr *)&a, addrlen) !=
        (ssize_t)(end + sizeof(answer)))
        fail("DNS send");
}

static void tcp_exchange(int listener)
{
    enum { total = 65536 };
    static const char input[] = "0123456789abcde\n";
    static const char output[] = "fedcba987654321\n";
    struct sockaddr_in a;
    socklen_t addrlen = sizeof(a);
    int fd = accept(listener, (struct sockaddr *)&a, &addrlen);
    if (fd < 0)
        fail("accept");
    check_source(&a);
    char buf[4096];
    for (int read_bytes = 0; read_bytes < total; ) {
        size_t left = total - read_bytes;
        ssize_t n = read(fd, buf, left < sizeof(buf) ? left : sizeof(buf));
        if (n <= 0)
            fail("TCP short read");
        for (ssize_t i = 0; i < n; ++i)
            if (buf[i] != input[(read_bytes + i) % (sizeof(input) - 1)])
                fail("TCP invalid payload");
        read_bytes += n;
    }
    for (size_t i = 0; i < sizeof(buf); ++i)
        buf[i] = output[i % (sizeof(output) - 1)];
    for (int written = 0; written < total; ) {
        size_t offset = written % sizeof(buf);
        ssize_t n = send(fd, buf + offset, sizeof(buf) - offset, MSG_NOSIGNAL);
        if (n <= 0)
            fail("TCP short write");
        written += n;
    }
    if (shutdown(fd, SHUT_WR) || read(fd, buf, 1) != 0)
        fail("TCP close");
    close(fd);
}

int main(void)
{
    setvbuf(stdout, NULL, _IOLBF, 0);
    alarm(60);
    int dns = bound_socket("10.0.201.53", 53, SOCK_DGRAM);
    int tcp = bound_socket("10.0.201.2", 1977, SOCK_STREAM);
    int outside = bound_socket("10.0.202.2", 1977, SOCK_STREAM);
    if (listen(tcp, 1) || listen(outside, 1))
        fail("listen");
    struct pollfd ready[] = {{ dns, POLLIN, 0 }, { tcp, POLLIN, 0 }, { outside, POLLIN, 0 }};
    puts("HVEGRESS-PEER-READY");
    int resolved = 0;
    for (;;) {
        if (poll(ready, 3, -1) < 0)
            fail("poll");
        if (ready[2].revents & POLLIN)
            fail("forwarded outside the test service network");
        if (ready[0].revents & POLLIN) {
            dns_reply(dns);
            resolved = 1;
        }
        if (ready[1].revents & POLLIN) {
            if (!resolved)
                fail("TCP attempted before DNS");
            tcp_exchange(tcp);
            puts("HVEGRESS-PEER-OK src=10.0.200.2 bytes=65536/65536");
            return 0;
        }
    }
}
