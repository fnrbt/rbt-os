/* Native proof of the GPU grant policy that rootless.c runs inside win32k.
 *
 *   cc -std=c11 -Wall -Wextra -Werror rootless_gpu_test.c -o rootless_gpu_test
 *
 * This covers the decisions only. RbtRootlessSelfTest covers, in the guest, how
 * win32k collects the facts and applies the decisions. */
#include <stdio.h>

#define RBT_ROOTLESS_POLICY_ONLY
#include "rootless.h"

#define ROOT 7U
#define SLOT 3U

/* Only the addresses matter. Neighbours catch any inexact comparison. */
static const char owners[2];
static const char windows[2];
#define OWNER    (&owners[0])
#define STRANGER (&owners[1])
#define HWND_A   (&windows[0])
#define HWND_B   (&windows[1])

static int failures;

#define CHECK(condition) \
    do { \
        if (!(condition)) { \
            fprintf(stderr, "%s:%d: %s\n", __FILE__, __LINE__, #condition); \
            failures++; \
        } \
    } while (0)

/* A healthy synced 64x48 window with a 60x40 client area and no grant yet. */
static RBT_ROOTLESS_GPU_VIEW healthy(void)
{
    RBT_ROOTLESS_GPU_VIEW view = {
        .EntryHwnd = HWND_A, .EntryOwner = OWNER, .EntryVisible = 1,
        .EntryWidth = 64, .EntryHeight = 48,
        .LiveHwnd = HWND_A, .LiveOwner = OWNER, .LiveVisible = 1,
        .WindowWidth = 64, .WindowHeight = 48,
        .ClientWidth = 60, .ClientHeight = 40,
        .Intact = 1, .Settled = 1,
    };
    return view;
}

static RBT_ROOTLESS_GPU_VIEW granted(void)
{
    RBT_ROOTLESS_GPU_VIEW view = healthy();
    view.GrantId = RbtRootlessNextIdentity(0, SLOT);
    view.GrantRoot = ROOT;
    return view;
}

static RBT_ROOTLESS_GPU_ACTION ask(const RBT_ROOTLESS_GPU_VIEW *view)
{
    return RbtRootlessGpuDecide(view, HWND_A, OWNER, ROOT);
}

static void test_grant(void)
{
    RBT_ROOTLESS_GPU_VIEW view = healthy();

    CHECK(ask(&view) == RbtRootlessGpuRefresh);
    view = granted();
    CHECK(view.GrantId != 0);
    CHECK(ask(&view) == RbtRootlessGpuKeep);

    /* An unsynced move is refused, but does not cost the grant. */
    view.Settled = 0;
    CHECK(ask(&view) == RbtRootlessGpuDeny);
}

static void test_owner(void)
{
    RBT_ROOTLESS_GPU_VIEW view = granted();

    /* Strangers and malformed requests leave the owner's grant alone. */
    CHECK(RbtRootlessGpuDecide(&view, HWND_A, STRANGER, ROOT) == RbtRootlessGpuDeny);
    CHECK(RbtRootlessGpuDecide(&view, HWND_A, NULL, ROOT) == RbtRootlessGpuDeny);
    CHECK(RbtRootlessGpuDecide(&view, HWND_B, OWNER, ROOT) == RbtRootlessGpuDeny);
    CHECK(RbtRootlessGpuDecide(&view, NULL, OWNER, ROOT) == RbtRootlessGpuDeny);

    /* One mismatched identity is stale for both parties. */
    view.LiveOwner = STRANGER;
    CHECK(ask(&view) == RbtRootlessGpuRevoke);
    CHECK(RbtRootlessGpuDecide(&view, HWND_A, STRANGER, ROOT) == RbtRootlessGpuRevoke);
    view = granted();
    view.EntryOwner = STRANGER;
    CHECK(ask(&view) == RbtRootlessGpuRevoke);
    CHECK(RbtRootlessGpuDecide(&view, HWND_A, STRANGER, ROOT) == RbtRootlessGpuRevoke);

    /* Two missing owners match each other, but own nothing. */
    view.EntryOwner = view.LiveOwner = NULL;
    CHECK(ask(&view) == RbtRootlessGpuRevoke);
}

static void test_reuse(void)
{
    RBT_ROOTLESS_GPU_VIEW view = granted();
    unsigned int old = view.GrantId;

    /* The entry still names the old window. */
    view.EntryHwnd = HWND_B;
    CHECK(ask(&view) == RbtRootlessGpuRevoke);

    /* Destroyed, then recreated with the same handle, owner and slot. */
    view = granted();
    view.Intact = 0;
    CHECK(ask(&view) == RbtRootlessGpuRevoke);
    view = healthy();
    CHECK(ask(&view) == RbtRootlessGpuRefresh);
    CHECK(RbtRootlessNextIdentity(1, SLOT) != old);
}

static void test_root(void)
{
    RBT_ROOTLESS_GPU_VIEW view = granted();

    /* Another root cannot take a live grant, even with an equal owner pointer. */
    CHECK(RbtRootlessGpuDecide(&view, HWND_A, OWNER, ROOT - 1) == RbtRootlessGpuDeny);
    CHECK(RbtRootlessGpuDecide(&view, HWND_A, OWNER, ROOT + 1) == RbtRootlessGpuDeny);
    CHECK(RbtRootlessGpuDecide(&view, HWND_A, OWNER, RBT_ROOTLESS_MAX_ROOT) == RbtRootlessGpuDeny);
    CHECK(RbtRootlessGpuDecide(&view, HWND_A, OWNER, 0) == RbtRootlessGpuDeny);
    CHECK(RbtRootlessGpuDecide(&view, HWND_A, OWNER, RBT_ROOTLESS_MAX_ROOT + 1) == RbtRootlessGpuDeny);

    /* Once the grant is gone, another root may bind the window. */
    view = healthy();
    CHECK(RbtRootlessGpuDecide(&view, HWND_A, OWNER, ROOT + 1) == RbtRootlessGpuRefresh);
}

static RBT_ROOTLESS_GPU_ACTION ask_client(int width, int height)
{
    RBT_ROOTLESS_GPU_VIEW view = granted();
    view.EntryWidth = view.WindowWidth = view.ClientWidth = width;
    view.EntryHeight = view.WindowHeight = view.ClientHeight = height;
    return ask(&view);
}

static void test_extents(void)
{
    const int width = RBT_ROOTLESS_GPU_MAX_WIDTH, height = RBT_ROOTLESS_GPU_MAX_HEIGHT;
    RBT_ROOTLESS_GPU_VIEW view = granted();

    /* The live window has the entry's dimensions, swapped. */
    view.WindowWidth = view.EntryHeight;
    view.WindowHeight = view.EntryWidth;
    CHECK(ask(&view) == RbtRootlessGpuRevoke);

    CHECK(ask_client(1, 1) == RbtRootlessGpuKeep);
    CHECK(ask_client(width, height) == RbtRootlessGpuKeep);
    CHECK(ask_client(height, width) == RbtRootlessGpuRevoke);
    CHECK(ask_client(width + 1, height) == RbtRootlessGpuRevoke);
    CHECK(ask_client(width, height + 1) == RbtRootlessGpuRevoke);
    CHECK(ask_client(0, height) == RbtRootlessGpuRevoke);
    CHECK(ask_client(width, 0) == RbtRootlessGpuRevoke);
    CHECK(ask_client(-1, height) == RbtRootlessGpuRevoke);
    CHECK(ask_client(width, -1) == RbtRootlessGpuRevoke);
}

static void test_hidden(void)
{
    RBT_ROOTLESS_GPU_VIEW view = granted();

    view.LiveVisible = 0;
    CHECK(ask(&view) == RbtRootlessGpuRevoke);
    view = granted();
    view.EntryVisible = 0;
    CHECK(ask(&view) == RbtRootlessGpuRevoke);
}

static void test_exhaustion(void)
{
    const unsigned int max = RBT_ROOTLESS_MAX_GENERATION;

    CHECK(RbtRootlessNextIdentity(0, SLOT) == (0x100U | SLOT));
    CHECK(RbtRootlessNextIdentity(max - 1, SLOT) == (0xFFFFFF00U | SLOT));
    CHECK(RbtRootlessNextIdentity(max, SLOT) == 0);
    CHECK(RbtRootlessNextIdentity(max + 1, SLOT) == 0);
    CHECK(RbtRootlessNextIdentity(~0U, SLOT) == 0);
}

int main(void)
{
    test_grant();
    test_owner();
    test_reuse();
    test_root();
    test_extents();
    test_hidden();
    test_exhaustion();
    if (failures) {
        fprintf(stderr, "rootless GPU policy: %d FAILED\n", failures);
        return 1;
    }
    puts("rootless GPU policy: PASS");
    return 0;
}
