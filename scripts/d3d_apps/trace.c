// Host capture shim: runs a sample and reports every failed D3D9 call, even
// ones the sample ignores. Results are always passed through unchanged.
// With GUEST_TRACE it instead runs inside the Win64 guest and logs startup calls,
// successful or not, through DbgPrint.
#define CINTERFACE
#define COBJMACROS
#include <stdint.h>
#include <windows.h>
#include <d3d9.h>

#ifdef GUEST_TRACE
ULONG __cdecl DbgPrint(const char *, ...); // ntdll.dll
#else
#include "transform-audit.h"
int PipelineTest(HWND window);
extern int RunSample(HWND window);
#endif
void Failure(const char *what, HRESULT result);
IDirect3D9 *WINAPI TraceDirect3DCreate9(UINT version);

static int failures;
static int presents;
static int draws; // Successful draws of at least one primitive.
static HRESULT declined; // Last CreateDevice failure not followed by a success.

// Single-device: one saved vtable of each kind.
static IDirect3D9Vtbl d3d_table, *d3d_original;
static IDirect3DDevice9Vtbl device_table, *device_original;

#ifdef GUEST_TRACE
static int messages;      // Lines logged so far, over the whole run.
static BOOL present_seen; // Successes are only logged up to the first Present.

// Logs one line, up to 48 in total, and keeps the app's LastError intact.
#define TRACE(...) \
    do { \
        if (messages < 48) { \
            DWORD trace_saved_error = GetLastError(); \
            messages++; \
            DbgPrint("RBT-TUT " __VA_ARGS__); \
            SetLastError(trace_saved_error); \
        } \
    } while (0)

static void Report(const char *kind, const char *what, HRESULT result)
{
    TRACE("%s%s 0x%08lX\n", kind, what, (ULONG)result);
}
#else
// Linux x86-64 syscalls; only write and exit are available here.
static long long Syscall(long long number, long long a, const void *b, long long c)
{
    long long result;
    __asm__ volatile("syscall" : "=a"(result)
                     : "a"(number), "D"(a), "S"(b), "d"(c)
                     : "rcx", "r11", "memory");
    return result;
}

static void Report(const char *kind, const char *what, HRESULT result)
{
    char line[160];
    int n = 0;
    const char *parts[] = {"trace: ", kind, what, " 0x"};
    for (int i = 0; i < 4; i++)
        for (const char *s = parts[i]; *s && n < 150; s++)
            line[n++] = *s;
    for (int shift = 28; shift >= 0; shift -= 4)
        line[n++] = "0123456789ABCDEF"[((unsigned)result >> shift) & 15];
    line[n++] = '\n';
    Syscall(1, 2, line, n);
}
#endif

void Failure(const char *what, HRESULT result)
{
    failures++;
    Report("failed: ", what, result);
}

static HRESULT Check(const char *what, HRESULT result)
{
#ifdef GUEST_TRACE
    if (FAILED(result))
        TRACE("%s result=0x%08lX GetLastError=%lu\n", what, (ULONG)result, GetLastError());
    else if (!present_seen)
        TRACE("%s result=0x%08lX\n", what, (ULONG)result);
#else
    if (FAILED(result))
        Failure(what, result);
#endif
    return result;
}

static HRESULT CheckDraw(const char *what, UINT count, HRESULT result)
{
    if (SUCCEEDED(result) && count)
        draws++;
    return Check(what, result);
}

#define DEVICE(name, params, args) \
    static HRESULT WINAPI Trace##name params \
    { \
        return Check(#name, device_original->name args); \
    }
// State setters touch no resources; label them so probes stand out.
#define STATE(name, params, args) \
    static HRESULT WINAPI Trace##name params \
    { \
        return Check("state " #name, device_original->name args); \
    }
// Draws take their primitive count from a parameter named count.
#define DRAW(name, params, args) \
    static HRESULT WINAPI Trace##name params \
    { \
        return CheckDraw(#name, count, device_original->name args); \
    }

STATE(BeginStateBlock, (IDirect3DDevice9 *d), (d))
STATE(EndStateBlock, (IDirect3DDevice9 *d, IDirect3DStateBlock9 **block), (d, block))
STATE(SetRenderState, (IDirect3DDevice9 *d, D3DRENDERSTATETYPE state, DWORD value),
      (d, state, value))
STATE(SetSamplerState,
      (IDirect3DDevice9 *d, DWORD sampler, D3DSAMPLERSTATETYPE type, DWORD value),
      (d, sampler, type, value))
STATE(SetTextureStageState,
      (IDirect3DDevice9 *d, DWORD stage, D3DTEXTURESTAGESTATETYPE type, DWORD value),
      (d, stage, type, value))

static HRESULT WINAPI TraceSetTransform(IDirect3DDevice9 *d, D3DTRANSFORMSTATETYPE state,
                                        const D3DMATRIX *matrix)
{
#ifndef GUEST_TRACE
    if (matrix) {
        char line[TRANSFORM_AUDIT_LENGTH];
        TransformAuditFormat(line, (DWORD)state, matrix);
        // A lost line would make the audit incomplete, so it fails the capture.
        if (Syscall(1, 2, line, sizeof line) != (long long)sizeof line)
            Failure("TRANSFORM write", E_FAIL);
    }
#endif
    return Check("state SetTransform", device_original->SetTransform(d, state, matrix));
}

STATE(SetFVF, (IDirect3DDevice9 *d, DWORD fvf), (d, fvf))
STATE(SetViewport, (IDirect3DDevice9 *d, const D3DVIEWPORT9 *viewport), (d, viewport))

static HRESULT WINAPI TraceSetScissorRect(IDirect3DDevice9 *d, const RECT *rect)
{
    HRESULT result = Check("state SetScissorRect", device_original->SetScissorRect(d, rect));
    if (FAILED(result) && rect) {
        Report("scissor ", "left", rect->left);
        Report("scissor ", "top", rect->top);
        Report("scissor ", "right", rect->right);
        Report("scissor ", "bottom", rect->bottom);
    }
    return result;
}

DEVICE(SetTexture, (IDirect3DDevice9 *d, DWORD stage, IDirect3DBaseTexture9 *texture),
       (d, stage, texture))
DEVICE(SetStreamSource,
       (IDirect3DDevice9 *d, UINT stream, IDirect3DVertexBuffer9 *buffer, UINT offset,
        UINT stride),
       (d, stream, buffer, offset, stride))
DEVICE(CreateTexture,
       (IDirect3DDevice9 *d, UINT width, UINT height, UINT levels, DWORD usage,
        D3DFORMAT format, D3DPOOL pool, IDirect3DTexture9 **texture, HANDLE *shared),
       (d, width, height, levels, usage, format, pool, texture, shared))
DEVICE(CreateVertexBuffer,
       (IDirect3DDevice9 *d, UINT length, DWORD usage, DWORD fvf, D3DPOOL pool,
        IDirect3DVertexBuffer9 **buffer, HANDLE *shared),
       (d, length, usage, fvf, pool, buffer, shared))
DEVICE(Clear,
       (IDirect3DDevice9 *d, DWORD count, const D3DRECT *rects, DWORD flags,
        D3DCOLOR color, float z, DWORD stencil),
       (d, count, rects, flags, color, z, stencil))
DEVICE(BeginScene, (IDirect3DDevice9 *d), (d))
DRAW(DrawPrimitive,
     (IDirect3DDevice9 *d, D3DPRIMITIVETYPE type, UINT start, UINT count),
     (d, type, start, count))

static HRESULT WINAPI TraceDrawIndexedPrimitiveUP(
    IDirect3DDevice9 *d, D3DPRIMITIVETYPE type, UINT min_vertex, UINT vertex_count,
    UINT count, const void *indices, D3DFORMAT index_format, const void *vertices,
    UINT stride)
{
    static unsigned calls; // Every call to this method, successful or not; first is 1.
    calls++;
    HRESULT result = CheckDraw(
        "DrawIndexedPrimitiveUP", count,
        device_original->DrawIndexedPrimitiveUP(d, type, min_vertex, vertex_count, count,
                                                indices, index_format, vertices, stride));
    if (SUCCEEDED(result))
        return result;

    Report("indexed UP ", "call", (HRESULT)calls);
    Report("indexed UP ", "minVertex", (HRESULT)min_vertex);
    Report("indexed UP ", "numVertices", (HRESULT)vertex_count);
    Report("indexed UP ", "primitiveCount", (HRESULT)count);
    Report("indexed UP ", "stride", (HRESULT)stride);
    Report("indexed UP ", "format", (HRESULT)index_format);
    Report("indexed UP ", "indices & 3", (HRESULT)((uintptr_t)indices & 3));
    // The app owns both arrays; only null can be ruled out here.
    if (indices && count && index_format == D3DFMT_INDEX16 && type == D3DPT_TRIANGLELIST) {
        const unsigned char *bytes = indices;
        WORD largest = 0;
        // The samples' 24-byte FVF starts with position x, y, z.
        BOOL check_positions = vertices && stride == 24;
        for (size_t i = 0; i < (size_t)count * 3; i++) {
            WORD index;
            __builtin_memcpy_inline(&index, bytes + i * sizeof index, sizeof index);
            if (index > largest)
                largest = index;
            // Only read vertices inside the range the app declared.
            if (!check_positions || index < min_vertex || index - min_vertex >= vertex_count)
                continue;
            DWORD xyz[3];
            __builtin_memcpy_inline(xyz, (const unsigned char *)vertices + (size_t)index * stride,
                                    sizeof xyz);
            // An all-ones exponent is an infinity or NaN; report only the first.
            const DWORD exponent = 0x7f800000;
            if ((xyz[0] & exponent) == exponent || (xyz[1] & exponent) == exponent ||
                (xyz[2] & exponent) == exponent) {
                check_positions = FALSE;
                Report("indexed UP ", "non-finite vertex index", index);
                Report("indexed UP ", "non-finite x bits", (HRESULT)xyz[0]);
                Report("indexed UP ", "non-finite y bits", (HRESULT)xyz[1]);
                Report("indexed UP ", "non-finite z bits", (HRESULT)xyz[2]);
            }
        }
        Report("indexed UP ", "largest index", largest);
    }
    return result;
}

DEVICE(EndScene, (IDirect3DDevice9 *d), (d))

static HRESULT WINAPI TracePresent(IDirect3DDevice9 *d, const RECT *source,
                                   const RECT *target, HWND window, const RGNDATA *dirty)
{
    HRESULT result = Check("Present", device_original->Present(d, source, target, window, dirty));
    if (SUCCEEDED(result))
        presents++;
#ifdef GUEST_TRACE
    present_seen = TRUE;
#endif
    return result;
}

static void HookDevice(IDirect3DDevice9 *device)
{
    if (device->lpVtbl == &device_table)
        return;
    device_original = device->lpVtbl;
    // The inline builtin never becomes a call to memcpy, which may not be linked.
    __builtin_memcpy_inline(&device_table, device_original, sizeof device_table);
#define HOOK(name) device_table.name = Trace##name
    HOOK(BeginStateBlock);
    HOOK(EndStateBlock);
    HOOK(SetRenderState);
    HOOK(SetSamplerState);
    HOOK(SetTextureStageState);
    HOOK(SetTransform);
    HOOK(SetFVF);
    HOOK(SetViewport);
    HOOK(SetScissorRect);
    HOOK(SetTexture);
    HOOK(SetStreamSource);
    HOOK(CreateTexture);
    HOOK(CreateVertexBuffer);
    HOOK(Clear);
    HOOK(BeginScene);
    HOOK(DrawPrimitive);
    HOOK(DrawIndexedPrimitiveUP);
    HOOK(EndScene);
    HOOK(Present);
#undef HOOK
    device->lpVtbl = &device_table;
}

#ifdef GUEST_TRACE
// Logs CreateDevice's inputs before the call, which may rewrite the parameters.
static void TraceCreateDeviceInput(UINT adapter, D3DDEVTYPE type, HWND focus, DWORD flags,
                                   const D3DPRESENT_PARAMETERS *p)
{
    DWORD saved_error = GetLastError();
    RECT client = {0, 0, 0, 0};
    BOOL is_window = IsWindow(focus);
    BOOL have_client = GetClientRect(focus, &client);

    TRACE("CreateDevice adapter=%u type=%u focus=%p flags=0x%08lX\n", adapter,
          (unsigned)type, (void *)focus, flags);
    TRACE("CreateDevice IsWindow=%d GetClientRect=%d size=%ldx%ld\n", is_window, have_client,
          client.right - client.left, client.bottom - client.top);
    if (!p) {
        TRACE("CreateDevice parameters=NULL\n");
    } else {
        TRACE("BackBufferWidth=%u BackBufferHeight=%u BackBufferFormat=%u "
              "BackBufferCount=%u MultiSampleType=%u MultiSampleQuality=%lu SwapEffect=%u\n",
              p->BackBufferWidth, p->BackBufferHeight, (unsigned)p->BackBufferFormat,
              p->BackBufferCount, (unsigned)p->MultiSampleType, p->MultiSampleQuality,
              (unsigned)p->SwapEffect);
        TRACE("hDeviceWindow=%p Windowed=%d EnableAutoDepthStencil=%d "
              "AutoDepthStencilFormat=%u Flags=0x%08lX FullScreen_RefreshRateInHz=%u "
              "PresentationInterval=0x%08X\n",
              (void *)p->hDeviceWindow, p->Windowed, p->EnableAutoDepthStencil,
              (unsigned)p->AutoDepthStencilFormat, p->Flags, p->FullScreen_RefreshRateInHz,
              p->PresentationInterval);
    }
    SetLastError(saved_error);
}
#endif

// Samples may retry CreateDevice with weaker flags, so a decline only fails the
// capture if no later attempt succeeds.
static HRESULT WINAPI TraceCreateDevice(IDirect3D9 *d3d, UINT adapter, D3DDEVTYPE type,
                                        HWND focus, DWORD flags,
                                        D3DPRESENT_PARAMETERS *parameters,
                                        IDirect3DDevice9 **device)
{
#ifdef GUEST_TRACE
    TraceCreateDeviceInput(adapter, type, focus, flags, parameters);
#endif
    HRESULT result = d3d_original->CreateDevice(d3d, adapter, type, focus, flags,
                                                parameters, device);
#ifdef GUEST_TRACE
    Check("CreateDevice", result);
#endif
    if (FAILED(result)) {
        declined = result;
#ifndef GUEST_TRACE
        Report("declined: ", "CreateDevice", result);
#endif
    } else {
        declined = S_OK;
        HookDevice(*device);
    }
    return result;
}

// common.sh redirects the sample's Direct3DCreate9 calls here.
IDirect3D9 *WINAPI TraceDirect3DCreate9(UINT version)
{
    IDirect3D9 *d3d = Direct3DCreate9(version);
#ifdef GUEST_TRACE
    if (d3d)
        TRACE("Direct3DCreate9 version=%u result=%p\n", version, (void *)d3d);
    else
        TRACE("Direct3DCreate9 version=%u result=NULL GetLastError=%lu\n", version,
              GetLastError());
#endif
    if (!d3d) {
#ifndef GUEST_TRACE
        Failure("Direct3DCreate9", E_FAIL);
#endif
    } else if (d3d->lpVtbl != &d3d_table) {
        d3d_original = d3d->lpVtbl;
        __builtin_memcpy_inline(&d3d_table, d3d_original, sizeof d3d_table);
        d3d_table.CreateDevice = TraceCreateDevice;
        d3d->lpVtbl = &d3d_table;
    }
    return d3d;
}

#ifndef GUEST_TRACE
int PipelineTest(HWND window)
{
    int result = RunSample(window);
    if (FAILED(declined))
        Failure("CreateDevice (no fallback succeeded)", declined);
    if (!draws)
        Failure("no successful nonempty draw", E_FAIL);
    if (!presents)
        Failure("no successful Present", E_FAIL);
    if (failures) {
        // Exit nonzero so an ignored failure cannot look like a good capture.
        Syscall(60, 1, NULL, 0);
        __builtin_trap();
    }
    return result;
}
#endif
