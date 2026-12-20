#include "caps.h"

static void print(const char *s) {
    int64_t n = 0;
    while (s[n]) ++n;
    /* The host may stop a write at the next page boundary. */
    while (n) {
        int64_t written = 1;
        __asm__ volatile("syscall" : "+a"(written) : "D"(1L), "S"(s), "d"(n)
                         : "rcx", "r11", "cc", "memory");
        if (written <= 0) break;
        s += written;
        n -= written;
    }
}

static _Noreturn void quit(int64_t status) {
    __asm__ volatile("syscall" : : "a"(60L), "D"(status) : "rcx", "r11", "cc", "memory");
    __builtin_trap();
}

static void require(int ok, const char *what) {
    if (ok) return;
    print("[C-CAPS] FAIL: ");
    print(what);
    print("\n");
    quit(1);
}

static int64_t checked(cap_result r, const char *what) {
    require(r.status == CAP_OK, what);
    return r.value;
}

static uint16_t lookup(cap_handle target, const char *name, uint8_t input, uint8_t output) {
    return checked(cap_lookup(target, name, input, output), name);
}

static void release(cap_handle target) {
    require(checked(cap_release(target), "release") == 0, "release result");
}

static void blend(cap_handle image, uint16_t call, cap_handle worker, uint16_t render,
                  int64_t pair, int64_t expected) {
    int64_t local = checked(cap_word(image, call, pair), "image call");
    int64_t remote = checked(cap_word(worker, render, pair), "worker blend");
    require(local == expected && remote == expected, "source over destination");
}

void _start(void) {
    static const cap_name registry = { "modules" };
    static const cap_name counter = { "counter" };
    static const cap_name renderer = { "rbt.renderer" };
    uint16_t resolve = lookup(CAP_ROOT, "resolve", CAP_TEXT, CAP_OBJECT);
    cap_handle modules = checked(cap_text(CAP_ROOT, resolve, &registry), "modules");
    uint16_t open = lookup(modules, "open", CAP_TEXT, CAP_OBJECT);
    uint16_t load = lookup(modules, "load", CAP_TEXT, CAP_MODULE);
    require(cap_text(modules, load, &counter).status == CAP_DENIED, "managed image denied");

    cap_handle first = checked(cap_text(modules, open, &counter), "counter");
    uint16_t add = lookup(first, "add", CAP_WORD, CAP_WORD);
    require(checked(cap_word(first, add, -1), "signed add") == -1, "-1 is a value");
    require(checked(cap_word(first, add, INT64_MIN + 1), "wide add") == INT64_MIN,
            "full-width counter");
    release(first);
    cap_handle fresh = checked(cap_text(modules, open, &counter), "fresh counter");
    require(cap_word(first, add, 1).status == CAP_CLOSED, "stale counter after slot reuse");
    require(checked(cap_word(fresh, add, 42), "fresh add") == 42, "counter isolation");
    cap_handle discarded = checked(cap_invoke(fresh, add | CAP_QUEUE, 7, 0), "queue mutation");
    require(cap_cancel(fresh).status == CAP_CLOSED, "not an answer ticket");
    require(checked(cap_cancel(discarded), "cancel") == 0, "cancel acknowledgement");
    require(checked(cap_word(fresh, add, 0), "after cancel") == 49, "cancel rolled back add");
    require(cap_cancel(discarded).status == CAP_CLOSED, "duplicate cancel");
    release(fresh);

    cap_handle promised = checked(cap_text(modules, open | CAP_QUEUE, &counter), "queue counter");
    require(promised < 0 && cap_release(modules).status == CAP_DENIED, "pending route");
    require(cap_cancel(discarded).status == CAP_CLOSED, "stale cancel crossed batches");
    require(cap_invoke(discarded, CAP_FINISH, 0, 0).status == CAP_CLOSED, "cancelled answer");
    require(cap_invoke(discarded, add | CAP_QUEUE, 1, 0).status == CAP_CLOSED,
            "cancelled receiver");
    require(cap_invoke(promised, CAP_CANCEL | CAP_QUEUE, 0, 0).status == CAP_BAD_TYPE,
            "mixed control flags");
    cap_handle answer = 0;
    for (int i = 0; i < 6; ++i)
        answer = checked(cap_invoke(promised, add | CAP_QUEUE, 7, 0), "queue add");
    require(cap_invoke(promised, add | CAP_QUEUE, 1, 0).status == CAP_EXHAUSTED, "pipeline bound");
    require(checked(cap_invoke(answer, CAP_FINISH, 0, 0), "finish") == 42, "ordered fork");
    require(cap_invoke(answer, CAP_FINISH, 0, 0).status == CAP_CLOSED, "expired answer");

    cap_handle image = checked(cap_text(modules, load, &renderer), "load renderer");
    cap_handle worker = checked(cap_text(modules, open, &renderer), "open renderer");
    release(modules);
    uint16_t call = lookup(image, "call", CAP_WORD, CAP_WORD);
    uint16_t render = lookup(worker, "blend", CAP_WORD, CAP_WORD);
    blend(image, call, worker, render, 0x20001020ff000000, 0xff001020);
    /* Alpha 128 sets bit 63; destination RGB is scaled by 127/255. */
    blend(image, call, worker, render, (int64_t)UINT64_C(0x80402010ff204080), 0xff504050);
    release(image);
    require(cap_word(image, call, 0).status == CAP_CLOSED, "stale image");
    require(checked(cap_word(worker, render, 0xff123456), "worker after image release")
            == 0xff123456, "transparent source");
    release(worker);
    print("[C-CAPS] PASS\n");
    quit(0);
}
