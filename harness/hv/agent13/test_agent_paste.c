// Drives the agent's parser and paste tokens with synthetic requests. It opens
// no console and no display. Build it with the same flags as either agent:
//   cc -O2 -Wall -Wextra -Werror test_agent_paste.c
//   cc -O2 -Wall -Wextra -Werror -DAGENT13_X11 test_agent_paste.c -lX11 -l:libXfixes.so.3
#undef NDEBUG
#define main agent13_main
#include "agent.c"
#undef main
#include <assert.h>
#include <sys/socket.h>

#ifdef AGENT13_X11
static unsigned char reply[HEADER + REPLY + MAX_BYTES + 1];

// Returns the reply's payload size after checking its frame and status.
static size_t call(struct agent *a, unsigned op, uint32_t id, const void *body, size_t n, int code)
{
    unsigned char request[REQUEST + MAX_FRAME] = { (unsigned char)op };
    put32(request + 1, id);
    if (n) memcpy(request + REQUEST, body, n);
    size_t len = command(a, request, REQUEST + n, reply);
    assert(get32(reply) == len - HEADER && reply[HEADER] == (op | 0x80));
    assert(get32(reply + HEADER + 1) == id && reply[HEADER + REQUEST] == code);
    return len - HEADER - REPLY;
}

static int waits(struct agent *a, unsigned op, const void *body, size_t n)
{
    unsigned char request[REQUEST + MAX_FRAME] = { (unsigned char)op };
    put32(request + 1, 100);
    if (n) memcpy(request + REQUEST, body, n);
    return defers(a, request, REQUEST + n);
}

// The opcode is answered at once, and only with INVALID.
static void refuse(struct agent *a, unsigned op, const void *body, size_t n)
{
    assert(!waits(a, op, body, n));
    assert(call(a, op, 100, body, n, INVALID) == 0);
}

static void test_scoped_refuses_legacy(void)
{
    static struct agent a = { .shared = { -1, -1 }, .changes = -1, .dirty = 1, .null_fd = -1,
                              .paste = 1, .job = { .progress_fd = -1 } };
    static const unsigned char launch_body[] = { 1 }, count[4] = { 0 };
    static const unsigned char clip[] = { 9, 0, 0, 0, CLIPBOARD, IN, 32, 0 };
    static const unsigned char file[] = { 9, 0, 0, 0, EXCHANGE, OUT, 32, 0 };
    static const unsigned char put[] = { 1, 0, 0, 0, 'x' }, get[] = { 2, 0, 0, 0 };
    // Even grants that somehow existed could not be used.
    a.grants[CLIPBOARD - 1][IN - 1] = (struct grant){ .token = 1, .bound = 32 };
    a.grants[EXCHANGE - 1][OUT - 1] = (struct grant){ .token = 2, .bound = 32 };

    refuse(&a, LAUNCH, launch_body, sizeof launch_body);
    refuse(&a, STATUS, NULL, 0);
    refuse(&a, STOP, NULL, 0);
    refuse(&a, GRANT, clip, sizeof clip);
    refuse(&a, GRANT, file, sizeof file);
    refuse(&a, PUT, put, sizeof put);
    refuse(&a, GET, get, sizeof get);
    refuse(&a, REVOKE, get, sizeof get);
    refuse(&a, WATCH, NULL, 0);
    refuse(&a, WAIT_PROGRESS, count, sizeof count);
    refuse(&a, 0, NULL, 0);
    refuse(&a, DELIVER + 1, NULL, 0);
    assert(!a.job.pid && !a.job.reaped && !a.last_token && !a.clipboard_size && a.dirty);
    assert(a.grants[CLIPBOARD - 1][IN - 1].token == 1 && a.grants[EXCHANGE - 1][OUT - 1].token == 2);

    a.x.grabbed = 1;
    assert(waits(&a, WATCH_DESKTOP, NULL, 0));
}

static void test_legacy_refuses_desktop(void)
{
    // There is no display, so starting a watch here would crash.
    static struct agent a = { .shared = { -1, -1 }, .changes = -1, .dirty = 1, .null_fd = -1,
                              .job = { .progress_fd = -1 } };
    static const unsigned char grant[] = { 1, 0, 0, 0, CLIPBOARD, IN, 32, 0 };
    static const unsigned char deliver[] = { 4, 0, 0, 0, 'x' };
    refuse(&a, WATCH_DESKTOP, NULL, 0);
    refuse(&a, DELIVER, deliver, sizeof deliver);
    assert(!a.x.grabbed);

    // Nor does state left by a watch make either opcode work.
    a.x.grabbed = 1;
    a.x.phase = PASTE;
    refuse(&a, WATCH_DESKTOP, NULL, 0);
    assert(a.x.phase == PASTE && !a.x.token);
    a.x.phase = ASKED;
    a.x.token = 4;
    refuse(&a, DELIVER, deliver, sizeof deliver);
    refuse(&a, DELIVER, deliver, 4);
    assert(a.x.phase == ASKED && a.x.token == 4 && !a.x.size && a.dirty);

    assert(call(&a, GRANT, 1, grant, sizeof grant, OK) == 0);
    assert(call(&a, REVOKE, 2, grant, 4, OK) == 0);
    assert(call(&a, STATUS, 3, NULL, 0, OK) == 7);
    assert(waits(&a, WATCH, NULL, 0) && call(&a, WATCH, 4, NULL, 0, OK) == 0 && !a.dirty);
}

static void test(void)
{
    // Each of these returns before the agent opens anything.
    char *unknown[] = { "agent13", "0", "--other", NULL };
    char *guest[] = { "agent13", "2", "--paste", NULL };
    char *extra[] = { "agent13", "0", "--paste", "--paste", NULL };
    assert(agent13_main(3, unknown) == 2 && agent13_main(3, guest) == 2 && agent13_main(4, extra) == 2);
    test_scoped_refuses_legacy();
    test_legacy_refuses_desktop();

    static struct agent a = { .shared = { -1, -1 }, .changes = -1, .null_fd = -1,
                              .paste = 1, .job = { .progress_fd = -1 } };
    static const unsigned char zero[MAX_BYTES];
    const unsigned char *data = reply + HEADER + REPLY;
    unsigned char body[4 + MAX_BYTES + 1] = { 0 };

    assert(call(&a, WATCH_DESKTOP, 1, NULL, 0, IO) == 0);   // No grabs, no events.
    a.x.grabbed = a.dirty = 1;
    assert(call(&a, WATCH_DESKTOP, 2, body, 1, INVALID) == 0);
    assert(call(&a, WATCH_DESKTOP, 0, NULL, 0, INVALID) == 0 && a.dirty);

    // A full-size copy is reported before the paste typed after it, then wiped.
    memset(a.x.text, 'x', MAX_BYTES);
    a.x.size = MAX_BYTES;
    a.x.kind = EVENT_SECRET;
    a.x.phase = PASTE;
    assert(call(&a, WATCH_DESKTOP, 3, NULL, 0, OK) == 1 + MAX_BYTES);
    assert(data[0] == 2 && data[1] == 'x' && data[MAX_BYTES] == 'x');
    assert(!a.x.kind && !a.x.size && !memcmp(a.x.text, zero, MAX_BYTES) && a.x.phase == PASTE);
    assert(call(&a, WATCH_DESKTOP, 4, NULL, 0, OK) == 1 && data[0] == 3);
    assert(a.x.phase == ASKED && a.x.token == 4 && a.dirty);

    // Stale, foreign and malformed answers leave the live request alone.
    put32(body, 3);
    call(&a, DELIVER, 5, body, 4, DENIED);
    body[4] = 'y';
    call(&a, DELIVER, 6, body, 5, DENIED);
    put32(body, 4);
    call(&a, DELIVER, 7, body, 3, INVALID);
    call(&a, DELIVER, 8, body, sizeof body, INVALID);
    assert(a.x.phase == ASKED && a.x.token == 4 && !a.x.size);

    // Without a request outstanding, no token is accepted.
    a.x.phase = IDLE;
    call(&a, DELIVER, 9, body, 5, DENIED);
    put32(body, 0);
    call(&a, DELIVER, 10, body, 4, DENIED);

    // A changed exchange file is not a desktop event.
    assert(call(&a, WATCH_DESKTOP, 11, NULL, 0, IO) == 0 && a.dirty);

    assert(text_valid((const unsigned char *)"\xce\xbb", 2));
    assert(!text_valid((const unsigned char *)"", 0));
    assert(!text_valid((const unsigned char *)"a\0b", 3));
    assert(!text_valid((const unsigned char *)"\xce", 1));
    assert(!text_valid((const unsigned char *)"\xed\xa0\x80", 3));
    assert(!text_valid(body, sizeof body));
}
#else
static void send_frame(int fd, unsigned op, uint32_t id, const void *body, size_t n)
{
    unsigned char frame[HEADER + MAX_FRAME];
    put32(frame, (uint32_t)(REQUEST + n));
    frame[HEADER] = (unsigned char)op;
    put32(frame + HEADER + 1, id);
    if (n) memcpy(frame + HEADER + REQUEST, body, n);
    assert(write(fd, frame, HEADER + REQUEST + n) == (ssize_t)(HEADER + REQUEST + n));
}

static void expect(int fd, unsigned op, uint32_t id, int code, const void *body, size_t n)
{
    unsigned char frame[HEADER + MAX_FRAME];
    assert(recv(fd, frame, HEADER + REPLY + n, MSG_WAITALL) == (ssize_t)(HEADER + REPLY + n));
    assert(get32(frame) == REPLY + n && frame[HEADER] == (op | 0x80));
    assert(get32(frame + HEADER + 1) == id && frame[HEADER + REQUEST] == code);
    assert(!n || !memcmp(frame + HEADER + REPLY, body, n));
}

// The opcode filter does not depend on X11, so the serve loop can show here
// that a scoped agent answers old waits at once and keeps reading.
static void test_scoped_refuses_legacy(void)
{
    static const struct {
        unsigned op;
        size_t n;
        unsigned char body[8];
    } frames[] = {
        { WATCH, 0, { 0 } },
        { WAIT_PROGRESS, 4, { 0 } },
        { LAUNCH, 1, { 1 } },
        { STATUS, 0, { 0 } },
        { STOP, 0, { 0 } },
        { GRANT, 8, { 1, 0, 0, 0, EXCHANGE, IN, 32, 0 } },
        { PUT, 5, { 1, 0, 0, 0, 'x' } },
        { GET, 4, { 1, 0, 0, 0 } },
        { REVOKE, 4, { 1, 0, 0, 0 } },
    };
    enum { COUNT = sizeof frames / sizeof frames[0] };
    struct agent a = { .shared = { -1, -1 }, .changes = -1, .null_fd = -1,
                       .paste = 1, .job = { .progress_fd = -1 } };
    int fd[2];
    assert(socketpair(AF_UNIX, SOCK_STREAM, 0, fd) == 0);
    for (uint32_t i = 0; i < COUNT; i++) send_frame(fd[0], frames[i].op, i + 1, frames[i].body, frames[i].n);
    assert(shutdown(fd[0], SHUT_WR) == 0);
    assert(serve(&a, fd[1], -1) == -1);     // Ends at the closed stream.

    unsigned char ready[HEADER + REQUEST];
    assert(recv(fd[0], ready, sizeof ready, MSG_WAITALL) == sizeof ready);
    for (uint32_t i = 0; i < COUNT; i++) expect(fd[0], frames[i].op, i + 1, INVALID, NULL, 0);
    assert(!a.job.pid && !a.job.reaped && !a.last_token);
    close(fd[0]);
    close(fd[1]);
}

static void test(void)
{
    // A build without X11 has no paste mode. This returns before opening anything.
    char *scoped[] = { "agent13", "0", "--paste", NULL };
    assert(agent13_main(3, scoped) == 2);
    test_scoped_refuses_legacy();

    static const unsigned char in[] = { 1, 0, 0, 0, CLIPBOARD, IN, 32, 0 };
    static const unsigned char out[] = { 2, 0, 0, 0, CLIPBOARD, OUT, 32, 0 };
    static const unsigned char put[] = { 1, 0, 0, 0, 0, 0xff, '\n' };
    static const unsigned char deliver[] = { 1, 0, 0, 0, 'x' };
    struct agent a = { .job = { .progress_fd = -1 }, .changes = -1, .dirty = 1 };
    int fd[2];
    assert(socketpair(AF_UNIX, SOCK_STREAM, 0, fd) == 0);
    send_frame(fd[0], WATCH_DESKTOP, 1, NULL, 0);
    send_frame(fd[0], DELIVER, 2, deliver, sizeof deliver);
    send_frame(fd[0], WATCH, 3, NULL, 0);
    send_frame(fd[0], GRANT, 4, in, sizeof in);
    send_frame(fd[0], PUT, 5, put, sizeof put);
    send_frame(fd[0], GRANT, 6, out, sizeof out);
    send_frame(fd[0], GET, 7, out, 4);
    send_frame(fd[0], GET, 8, out, 4);
    assert(shutdown(fd[0], SHUT_WR) == 0);
    assert(serve(&a, fd[1], -1) == -1);     // Ends at the closed stream.

    unsigned char ready[HEADER + REQUEST];
    assert(recv(fd[0], ready, sizeof ready, MSG_WAITALL) == sizeof ready);
    assert(get32(ready) == REQUEST && !ready[HEADER] && !get32(ready + HEADER + 1));
    expect(fd[0], WATCH_DESKTOP, 1, INVALID, NULL, 0);
    expect(fd[0], DELIVER, 2, INVALID, NULL, 0);
    expect(fd[0], WATCH, 3, OK, NULL, 0);
    expect(fd[0], GRANT, 4, OK, NULL, 0);
    expect(fd[0], PUT, 5, OK, NULL, 0);
    expect(fd[0], GRANT, 6, OK, NULL, 0);
    expect(fd[0], GET, 7, OK, put + 4, sizeof put - 4);
    expect(fd[0], GET, 8, DENIED, NULL, 0);
    assert(!a.dirty);
    close(fd[0]);
    close(fd[1]);
}
#endif

int main(void)
{
    test();
    puts("agent paste: PASS");
    return 0;
}
