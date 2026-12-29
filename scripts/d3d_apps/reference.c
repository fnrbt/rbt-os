// Stock D3D9 oracle capture. ReferenceCreate9 wraps the system Direct3DCreate9
// and saves the back buffer immediately before every IDirect3DDevice9::Present.
// Nothing here changes device state, draw calls, or Present arguments.
//
// Output, in the current directory:
//   <n>.bgra    tightly packed, top-down, 4 bytes per pixel
//   index.tsv   frame, width, height, D3DFORMAT (decimal); one line per
//               successful Present
//
// Freestanding: links kernel32, user32, msvcrt and d3d9 only. The entry point
// lives in another file.

#define WIN32_LEAN_AND_MEAN
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>
#include <string.h>
#ifdef REFERENCE_TEXTURES
#include "transform-audit.h"
#endif

IDirect3D9*WINAPI ReferenceCreate9(UINT sdk);
UINT ReferenceFrames(void);
[[noreturn]] void ReferenceFail(const char *operation, HRESULT hr);

// Wine backs plain IDirect3D9/IDirect3DDevice9 objects with the longer Ex
// tables. Copy the whole Ex table so any Ex slot remains valid in the copy.
typedef union {
    IDirect3D9Vtbl base;
    IDirect3D9ExVtbl ex;
} FactoryTable;

typedef union {
    IDirect3DDevice9Vtbl base;
    IDirect3DDevice9ExVtbl ex;
} DeviceTable;

static const IDirect3D9Vtbl *factory_original;
static const IDirect3DDevice9Vtbl *device_original;
static FactoryTable factory_table;
static DeviceTable device_table;
static HANDLE index_file = INVALID_HANDLE_VALUE;
static UINT frames_saved;

[[noreturn]] void ReferenceFail(const char *operation, HRESULT hr)
{
    char suffix[48];
    DWORD written;
    HANDLE err = GetStdHandle(STD_ERROR_HANDLE);
    int length = wsprintfA(suffix, ": HRESULT 0x%08lX\r\n", (unsigned long)hr);

    // Best effort: the process exits nonzero even if stderr is unavailable.
    WriteFile(err, "reference: ", 11, &written, nullptr);
    WriteFile(err, operation, (DWORD)lstrlenA(operation), &written, nullptr);
    WriteFile(err, suffix, (DWORD)length, &written, nullptr);
    ExitProcess(1);
}

UINT ReferenceFrames(void)
{
    return frames_saved;
}

[[noreturn]] static void fail_win32(const char *operation)
{
    DWORD error = GetLastError();
    ReferenceFail(operation, error ? HRESULT_FROM_WIN32(error) : E_FAIL);
}

static void check(const char *operation, HRESULT hr)
{
    if (FAILED(hr))
        ReferenceFail(operation, hr);
}

static void write_all(HANDLE file, const void *data, DWORD size,
                      const char *operation)
{
    const BYTE *cursor = data;

    while (size) {
        DWORD written = 0;
        if (!WriteFile(file, cursor, size, &written, nullptr))
            fail_win32(operation);
        if (!written || written > size)
            ReferenceFail(operation, HRESULT_FROM_WIN32(ERROR_WRITE_FAULT));
        cursor += written;
        size -= written;
    }
}

static HANDLE create_file(const char *name, const char *operation)
{
    HANDLE file = CreateFileA(name, GENERIC_WRITE, FILE_SHARE_READ, nullptr,
                              CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE)
        fail_win32(operation);
    return file;
}

static void save_pixels(UINT frame, const D3DSURFACE_DESC *desc,
                        const D3DLOCKED_RECT *lock)
{
    ULONGLONG row = (ULONGLONG)desc->Width * 4;
    ULONGLONG size;

    if (!desc->Width || !desc->Height || row > MAXLONG ||
        desc->Height > MAXDWORD / row)
        ReferenceFail("back buffer dimensions", E_INVALIDARG);
    size = row * desc->Height;
    if (!lock->pBits || lock->Pitch < (LONGLONG)row)
        ReferenceFail("LockRect returned invalid layout", E_UNEXPECTED);

    BYTE *pixels = HeapAlloc(GetProcessHeap(), 0, (SIZE_T)size);
    if (!pixels)
        ReferenceFail("HeapAlloc frame", E_OUTOFMEMORY);

    for (UINT y = 0; y < desc->Height; ++y) {
        BYTE *out = pixels + (SIZE_T)y * (SIZE_T)row;
        const BYTE *in =
            (const BYTE *)lock->pBits + (SIZE_T)y * (SIZE_T)lock->Pitch;

        memcpy(out, in, (SIZE_T)row);
        // X is undefined in X8R8G8B8; A8R8G8B8 alpha is kept as rendered.
        if (desc->Format == D3DFMT_X8R8G8B8)
            for (UINT x = 0; x < desc->Width; ++x)
                out[(SIZE_T)x * 4 + 3] = 255;
    }

    char name[32];
    wsprintfA(name, "%u.bgra", frame);
    HANDLE file = create_file(name, "CreateFile frame");
    write_all(file, pixels, (DWORD)size, "WriteFile frame");
    if (!CloseHandle(file))
        fail_win32("CloseHandle frame");
    if (!HeapFree(GetProcessHeap(), 0, pixels))
        fail_win32("HeapFree frame");
}

// Every reference taken here is released before returning.
static void capture(IDirect3DDevice9 *device, UINT frame, D3DSURFACE_DESC *desc)
{
    IDirect3DSurface9 *back = nullptr;
    IDirect3DSurface9 *copy = nullptr;
    D3DLOCKED_RECT lock = {0};

    check("GetBackBuffer",
          IDirect3DDevice9_GetBackBuffer(device, 0, 0, D3DBACKBUFFER_TYPE_MONO,
                                         &back));
    if (!back)
        ReferenceFail("GetBackBuffer returned null", E_POINTER);

    check("GetDesc", IDirect3DSurface9_GetDesc(back, desc));
    if (desc->Format != D3DFMT_X8R8G8B8 && desc->Format != D3DFMT_A8R8G8B8)
        ReferenceFail("unsupported back buffer format", D3DERR_NOTAVAILABLE);
    if (desc->MultiSampleType != D3DMULTISAMPLE_NONE)
        ReferenceFail("multisampled back buffer", D3DERR_NOTAVAILABLE);

    check("CreateOffscreenPlainSurface",
          IDirect3DDevice9_CreateOffscreenPlainSurface(
              device, desc->Width, desc->Height, desc->Format,
              D3DPOOL_SYSTEMMEM, &copy, nullptr));
    if (!copy)
        ReferenceFail("CreateOffscreenPlainSurface returned null", E_POINTER);

    check("GetRenderTargetData",
          IDirect3DDevice9_GetRenderTargetData(device, back, copy));
    check("LockRect",
          IDirect3DSurface9_LockRect(copy, &lock, nullptr, D3DLOCK_READONLY));
    save_pixels(frame, desc, &lock);
    check("UnlockRect", IDirect3DSurface9_UnlockRect(copy));

    IDirect3DSurface9_Release(copy);
    IDirect3DSurface9_Release(back);
}

#ifdef REFERENCE_FULL_GUI
// WineD3D executes Present on its command stream thread. Exiting while that is
// in progress can deadlock process termination, so wait for an event queued
// behind Present to signal first.
static void drain_present(IDirect3DDevice9 *device)
{
    IDirect3DQuery9 *query = nullptr;

    check("CreateQuery event",
          IDirect3DDevice9_CreateQuery(device, D3DQUERYTYPE_EVENT, &query));
    if (!query)
        ReferenceFail("CreateQuery event returned null", E_POINTER);
    check("Issue event", IDirect3DQuery9_Issue(query, D3DISSUE_END));

    DWORD start = GetTickCount();
    for (;;) {
        BOOL signaled = FALSE;
        HRESULT hr = IDirect3DQuery9_GetData(query, &signaled, sizeof(signaled),
                                             D3DGETDATA_FLUSH);
        check("GetData event", hr);
        if (hr == S_OK) {
            if (!signaled)
                ReferenceFail("GetData event returned false", E_UNEXPECTED);
            break;
        }
        if (hr != S_FALSE)
            ReferenceFail("GetData event returned unexpected status", hr);
        // Unsigned subtraction stays correct across tick count wraparound.
        if (GetTickCount() - start >= 5000)
            ReferenceFail("GetData event timed out",
                          HRESULT_FROM_WIN32(ERROR_TIMEOUT));
        Sleep(1);
    }
    IDirect3DQuery9_Release(query);
}
#endif

static HRESULT WINAPI reference_present(IDirect3DDevice9 *device,
                                        const RECT *source,
                                        const RECT *destination, HWND window,
                                        const RGNDATA *dirty)
{
    UINT frame = frames_saved;
    D3DSURFACE_DESC desc = {0};
    char line[64];

    capture(device, frame, &desc);

    HRESULT hr =
        device_original->Present(device, source, destination, window, dirty);
    check("Present", hr);

    int length = wsprintfA(line, "%u\t%u\t%u\t%u\n", frame, desc.Width,
                           desc.Height, (UINT)desc.Format);
    write_all(index_file, line, (DWORD)length, "WriteFile index.tsv");
    frames_saved = frame + 1;

#ifdef REFERENCE_FULL_GUI
    drain_present(device);
    ExitProcess(0);
#else
    return hr;
#endif
}

#if defined(REFERENCE_FULL_GUI) || defined(REFERENCE_DEMO)
// Read-only: dumps the first Nuklear draw's vertices (XYZ, DIFFUSE, TEX1) to
// vertices.bin and reports suspicious input Z. Every argument is forwarded
// untouched.
static HRESULT WINAPI reference_draw_indexed_up(
    IDirect3DDevice9 *device, D3DPRIMITIVETYPE type, UINT minimum, UINT count,
    UINT primitives, const void *indices, D3DFORMAT index_format,
    const void *vertices, UINT stride)
{
    static bool dumped;

    if (!dumped && type == D3DPT_TRIANGLELIST &&
        index_format == D3DFMT_INDEX16 && stride == 24 && vertices && count &&
        count <= MAXDWORD / stride) {
        const BYTE *first = (const BYTE *)vertices + (SIZE_T)minimum * stride;
        UINT nonfinite = 0, nonzero = 0;
        char line[96];
        DWORD written;

        dumped = true;
        // Test bits, not floats, so NaN payloads are never touched by the FPU.
        for (UINT i = 0; i < count; ++i) {
            UINT z;
            memcpy(&z, first + (SIZE_T)i * stride + 8, sizeof(z));
            nonfinite += (z & 0x7F800000u) == 0x7F800000u;
            nonzero += (z & 0x7FFFFFFFu) != 0;
        }

        HANDLE file = create_file("vertices.bin", "CreateFile vertices.bin");
        write_all(file, first, count * stride, "WriteFile vertices.bin");
        if (!CloseHandle(file))
            fail_win32("CloseHandle vertices.bin");

        int length = wsprintfA(
            line, "reference: vertices %u, nonfinite Z %u, nonzero Z %u\r\n",
            count, nonfinite, nonzero);
        WriteFile(GetStdHandle(STD_ERROR_HANDLE), line, (DWORD)length, &written,
                  nullptr);
    }
    return device_original->DrawIndexedPrimitiveUP(
        device, type, minimum, count, primitives, indices, index_format,
        vertices, stride);
}
#endif

#ifdef REFERENCE_TEXTURES
// Read-only: logs the raw matrix, then forwards the call untouched.
static HRESULT WINAPI reference_set_transform(IDirect3DDevice9 *device,
                                              D3DTRANSFORMSTATETYPE state,
                                              const D3DMATRIX *matrix)
{
    if (matrix) {
        char line[TRANSFORM_AUDIT_LENGTH];
        TransformAuditFormat(line, (DWORD)state, matrix);
        write_all(GetStdHandle(STD_ERROR_HANDLE), line, sizeof(line),
                  "WriteFile TRANSFORM");
    }
    return device_original->SetTransform(device, state, matrix);
}
#endif

static HRESULT WINAPI reference_create_device(
    IDirect3D9 *factory, UINT adapter, D3DDEVTYPE type, HWND focus,
    DWORD behavior, D3DPRESENT_PARAMETERS *parameters,
    IDirect3DDevice9 **result)
{
    HRESULT hr = factory_original->CreateDevice(
        factory, adapter, type, focus, behavior, parameters, result);
    check("CreateDevice", hr);
    if (!result || !*result)
        ReferenceFail("CreateDevice returned null", E_POINTER);

    IDirect3DDevice9 *device = *result;
    if (!device_original) {
        device_original = device->lpVtbl;
        memcpy(&device_table, device_original, sizeof(device_table));
        device_table.base.Present = reference_present;
#if defined(REFERENCE_FULL_GUI) || defined(REFERENCE_DEMO)
        device_table.base.DrawIndexedPrimitiveUP = reference_draw_indexed_up;
#endif
#ifdef REFERENCE_TEXTURES
        device_table.base.SetTransform = reference_set_transform;
#endif
    } else if (device->lpVtbl != device_original) {
        ReferenceFail("CreateDevice returned a different vtable", E_UNEXPECTED);
    }
    device->lpVtbl = &device_table.base;
    return hr;
}

IDirect3D9 *WINAPI ReferenceCreate9(UINT sdk)
{
    // Truncated once per process so an earlier run cannot leave stale entries.
    if (index_file == INVALID_HANDLE_VALUE)
        index_file = create_file("index.tsv", "CreateFile index.tsv");

    IDirect3D9 *factory = Direct3DCreate9(sdk);
    if (!factory)
        ReferenceFail("Direct3DCreate9", E_FAIL);

    if (!factory_original) {
        factory_original = factory->lpVtbl;
        memcpy(&factory_table, factory_original, sizeof(factory_table));
        factory_table.base.CreateDevice = reference_create_device;
    } else if (factory->lpVtbl != factory_original) {
        ReferenceFail("Direct3DCreate9 returned a different vtable",
                      E_UNEXPECTED);
    }
    factory->lpVtbl = &factory_table.base;
    return factory;
}
