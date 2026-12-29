/* Renders one frame of upstream Nuklear's D3D9 "Demo" window on the host.
 *
 * demo/d3d9/main.c is included unmodified, and the window's widget code is
 * extracted verbatim from it into demo.inc by nuklear.sh. RunSample replaces
 * upstream main(), which needs user32, more of kernel32 and the CRT; it is
 * unreachable here and discarded. nuklear-host.h has the CRT services that the
 * reachable code needs. The loader lookups in create_d3d9_device() use the
 * stand-ins below, which offer no Direct3DCreate9Ex, so it takes the plain
 * Direct3DCreate9 path.
 *
 * Limitations: this is one frame with no input, message loop, clipboard or
 * device-reset handling, and upstream's separate Overview window is omitted. It
 * is compiled apart from the guest executable, so it tests the renderer's D3D9
 * calls, not the guest binary.
 */
#define COBJMACROS
#define WIN32_LEAN_AND_MEAN
#define _KERNEL32_ /* The host links VirtualAlloc and VirtualFree directly. */
#include <windows.h>
#include <d3d9.h>

extern void Failure(const char *what, HRESULT hr);

/* The host runs as a Linux x86-64 process under seccomp. REFERENCE_DEMO builds
 * run as an ordinary Win64 process instead. */
static __attribute__((noreturn)) void HostExit(int code)
{
#ifdef REFERENCE_DEMO
    ExitProcess((UINT)code);
#else
    for (;;) {
        long long result = 60; /* SYS_exit */
        __asm__ volatile("syscall"
                         : "+a"(result)
                         : "D"((long long)code)
                         : "rcx", "r11", "memory");
    }
#endif
}

static __attribute__((noreturn)) void HostFail(const char *what, HRESULT code)
{
    Failure(what, code);
    HostExit(1);
}

/* Upstream asserts on a local named hr. Those locals shadow this one, so the
 * assertion below reports the real HRESULT; elsewhere it reports S_OK. */
static const HRESULT hr = S_OK;

#define HOST_STRING2(x) #x
#define HOST_STRING(x) HOST_STRING2(x)
#define NK_ASSERT(expr) \
    ((expr) ? (void)0 \
            : HostFail(__FILE__ ":" HOST_STRING(__LINE__) ": " #expr, hr))

/* Upstream dereferences this result unchecked, so report NULL here. */
static IDirect3D9 *HostDirect3DCreate9(UINT version)
{
    IDirect3D9 *object = Direct3DCreate9(version);
    if (!object)
        HostFail("Direct3DCreate9 returned NULL", E_FAIL);
    return object;
}

static int HostEqual(const char *a, const char *b)
{
    while (*a && *a == *b) {
        ++a;
        ++b;
    }
    return *a == *b;
}

/* The host has no loader API. These describe the one linked module, d3d9.dll,
 * whose only export is Direct3DCreate9. The handle is an opaque token. */
static HMODULE HostGetModuleHandleA(const char *name)
{
    if (name && HostEqual(name, "d3d9.dll"))
        return (HMODULE)(void *)&Direct3DCreate9;
    return NULL;
}

static FARPROC HostGetProcAddress(HMODULE module, const char *name)
{
    if (module && module == HostGetModuleHandleA("d3d9.dll") &&
        HostEqual(name, "Direct3DCreate9"))
        return (FARPROC)(void *)&Direct3DCreate9;
    return NULL;
}

#define Direct3DCreate9 HostDirect3DCreate9
#define GetModuleHandleA HostGetModuleHandleA
#define GetProcAddress HostGetProcAddress

/* Internal linkage lets the compiler drop everything RunSample does not reach.
 * That must happen before linking: lld resolves symbols before /opt:ref. The
 * declaration gives upstream's later non-static definition internal linkage. */
#define NK_PRIVATE
#define STBTT_STATIC
#define STBRP_STATIC
#define main UpstreamMain
static int UpstreamMain();

#include "nuklear-host.h"
#include "demo/d3d9/main.c"

static void HostCheck(const char *what, HRESULT result)
{
    if (FAILED(result))
        HostFail(what, result);
}

int RunSample(HWND window)
{
    struct nk_context *ctx = &d3d9.ctx;
    struct nk_font_atlas *atlas;
    struct nk_colorf bg = {0.10f, 0.18f, 0.24f, 1.0f};

    create_d3d9_device(window);
    if (!device)
        HostFail("create_d3d9_device produced no device", E_FAIL);

    /* nk_d3d9_init() without its clipboard callbacks, which need user32.
     * nk_d3d9_shutdown() does not drop the reference added here; the cleanup
     * below does. */
    d3d9.device = device;
    IDirect3DDevice9_AddRef(device);
    if (!nk_init_default(ctx, 0))
        HostFail("nk_init_default", E_FAIL);
    nk_buffer_init_default(&d3d9.cmds);
    d3d9.viewport.MaxZ = 1.0f;
    nk_d3d9_resize(WINDOW_WIDTH, WINDOW_HEIGHT);
    if (!d3d9.state)
        HostFail("nk_d3d9_resize produced no state block", E_FAIL);
    /* nk_d3d9_render() overwrites d3d9.state with a fresh block and releases
     * only that one, so keep this one to release below. */
    IDirect3DStateBlock9 *initial = d3d9.state;

    /* No fonts are added, so this bakes Nuklear's built-in default. */
    nk_d3d9_font_stash_begin(&atlas);
    nk_d3d9_font_stash_end();

    nk_input_begin(ctx);
    nk_input_end(ctx);

    /* The block's only CRT call prints a literal when its button is pressed. */
#define fprintf(stream, text) HostWrite(text, sizeof(text) - 1)
#include "demo.inc"
#undef fprintf

    /* Same calls and arguments as upstream's draw block. */
    HostCheck("Clear",
              IDirect3DDevice9_Clear(device, 0, NULL,
                                     D3DCLEAR_TARGET | D3DCLEAR_ZBUFFER | D3DCLEAR_STENCIL,
                                     D3DCOLOR_COLORVALUE(bg.r, bg.g, bg.b, bg.a), 0.0f, 0));
    HostCheck("BeginScene", IDirect3DDevice9_BeginScene(device));
    nk_d3d9_render(NK_ANTI_ALIASING_ON);
    HostCheck("EndScene", IDirect3DDevice9_EndScene(device));
    HostCheck("Present", IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));

    /* Of the D3D9 objects, upstream's shutdown releases only the font texture. */
    nk_d3d9_shutdown();
    IDirect3DStateBlock9_Release(initial);
    IDirect3DDevice9_Release(d3d9.device); /* The reference added above. */
    d3d9.device = NULL;
    IDirect3DDevice9_Release(device); /* The original reference. */
    device = NULL;
    HostHeapRelease();
    return 0;
}
