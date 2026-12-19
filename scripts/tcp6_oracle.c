#define _GNU_SOURCE
#include <arpa/inet.h>
#include <errno.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/wait.h>
#include <unistd.h>

#define STREAM 32768

static void die(const char *why)
{
    perror(why);
    _exit(1);
}

static unsigned char pattern(int i, int key)
{
    return (unsigned char)((i * 31) ^ (i >> 7) ^ (i >> 13) ^ key);
}

static void exchange(int fd, int channel, int peer)
{
    unsigned char bytes[STREAM];
    int tx_key = 17 + channel * 53 + (peer ? 99 : 0);
    int rx_key = 17 + channel * 53 + (peer ? 0 : 99);
    struct timeval t = { .tv_sec = 12 };
    if (setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &t, sizeof(t)) ||
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &t, sizeof(t))) die("timeout");
    for (int i = 0; i < STREAM; ++i) bytes[i] = pattern(i, tx_key);
    for (int at = 0; at < STREAM;) {
        ssize_t n = send(fd, bytes + at, STREAM - at, MSG_NOSIGNAL);
        if (n <= 0) die("send");
        at += (int)n;
    }
    if (shutdown(fd, SHUT_WR)) die("shutdown");
    int received = 0;
    for (;;) {
        ssize_t n = read(fd, bytes, sizeof(bytes));
        if (n < 0) die("read");
        if (!n) break;
        if (n > STREAM - received) { errno = EOVERFLOW; die("extra bytes"); }
        for (int i = 0; i < n; ++i)
            if (bytes[i] != pattern(received + i, rx_key)) { errno = EBADMSG; die("payload"); }
        received += (int)n;
    }
    if (received != STREAM) { errno = EBADMSG; die("short payload"); }
    close(fd);
    printf("TCP6-%s-OK channel=%d bytes=%d/%d\n", peer ? "PEER" : "LINUX", channel, STREAM, received);
    fflush(stdout);
}

static struct sockaddr_in6 address(int channel)
{
    struct sockaddr_in6 addr = { .sin6_family = AF_INET6, .sin6_port = htons(31965) };
    if (inet_pton(AF_INET6, channel ? "fd51:47:2::2" : "fd51:47:1::1", &addr.sin6_addr) != 1)
        die("inet_pton");
    return addr;
}

int main(int argc, char **argv)
{
    if (argc != 2) return 2;
    int peer = !strcmp(argv[1], "peer");
    if (!peer && strcmp(argv[1], "client")) return 2;
    int listener[2];
    signal(SIGALRM, SIG_DFL);
    alarm(40);
    if (peer) {
        for (int i = 0; i < 2; ++i) {
            struct sockaddr_in6 addr = address(i);
            listener[i] = socket(AF_INET6, SOCK_STREAM | SOCK_CLOEXEC, 0);
            if (listener[i] < 0 || bind(listener[i], (struct sockaddr *)&addr, sizeof(addr)) ||
                listen(listener[i], 1)) die("listen");
        }
        puts("TCP6-PEER-READY");
        fflush(stdout);
    }
    pid_t child[2];
    for (int i = 0; i < 2; ++i) {
        child[i] = fork();
        if (child[i] < 0) die("fork");
        if (child[i] == 0) {
            alarm(18);
            int fd;
            if (peer) {
                fd = accept(listener[i], NULL, NULL);
                if (fd < 0) die("accept");
                close(listener[0]);
                close(listener[1]);
            } else {
                struct sockaddr_in6 addr = address(i);
                fd = socket(AF_INET6, SOCK_STREAM | SOCK_CLOEXEC, 0);
                if (fd < 0 || connect(fd, (struct sockaddr *)&addr, sizeof(addr))) die("connect");
            }
            exchange(fd, i, peer);
            _exit(0);
        }
    }
    if (peer) { close(listener[0]); close(listener[1]); }
    int failed = 0;
    for (int i = 0; i < 2; ++i) {
        int status;
        if (waitpid(child[i], &status, 0) != child[i] || status != 0) failed = 1;
    }
    return failed;
}
