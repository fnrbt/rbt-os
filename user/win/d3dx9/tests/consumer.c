// An SDK consumer of D3DX9: only d3dx9.h declares what is called here. Textures are
// created by the real methods of ../../d3d9/textures.c and read back with LockRect.
// check.sh runs this image with ../../d3d9/tests/texture-host.c.
//
// TestMain returns 0 or the failing line. When a table of cases is involved, the
// line alone does not name the case.
#define CONST_VTABLE
#define INITGUID
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3dx9.h>
#include <stdint.h>
#include "../../d3d9/textures.h"

// The same layout as in texture-host.c.
struct Callbacks {
    void *(WINAPI *alloc)(void *, SIZE_T, DWORD, DWORD);
    BOOL (WINAPI *release)(void *, SIZE_T, DWORD);
    BOOL (WINAPI *write)(const void *, UINT);
};
_Static_assert(sizeof(struct Callbacks) == 24, "callbacks");

// Weak, because the library may define it too.
__attribute__((weak)) int _fltused;

#define CHECK(condition) do { if (!(condition)) return __LINE__; } while (0)
#define RUN(call) do { const int line = (call); if (line) return line; } while (0)
#define CALL(object, method, ...) ((object)->lpVtbl->method((object) __VA_OPT__(,) __VA_ARGS__))
#define COUNT(array) (sizeof(array) / sizeof *(array))
#define INVALID_DATA ((HRESULT)D3DXERR_INVALIDDATA)

static const struct Callbacks *host;
static BOOL badCall; // The code under test misused KERNEL32 or the device.

// --- KERNEL32 -------------------------------------------------------------------

static UINT live;      // allocations not yet freed
static UINT failAfter; // if not 0, the allocation with this number fails, as do all later ones

static void *WINAPI fakeAlloc(void *address, SIZE_T size, DWORD type, DWORD protect)
{
    if (failAfter && failAfter-- == 1) {
        failAfter = 1;
        return NULL;
    }
    if (size > 256u << 20) return NULL;
    void *result = host->alloc(address, size, type, protect);
    if (result) ++live;
    return result;
}

static BOOL WINAPI fakeFree(void *address, SIZE_T size, DWORD type)
{
    if (!host->release(address, size, type)) {
        badCall = TRUE;
        return FALSE;
    }
    --live;
    return TRUE;
}

// Every path but the denied one opens fileData.
enum FileKind { Good, Huge, Short, Unreadable, Denied, FileKinds };
static const char *const pathsA[FileKinds] = {
    "media\\crate.dds", "media\\huge.dds", "media\\short.dds", "media\\unreadable.dds", "media\\denied.dds"
};
static const WCHAR *const pathsW[FileKinds] = {
    L"media\\crate.dds", L"media\\huge.dds", L"media\\short.dds", L"media\\unreadable.dds", L"media\\denied.dds"
};
#define FILE_HANDLE ((HANDLE)(ULONG_PTR)0x1230)

static BYTE fileData[4096];
static UINT fileSize, filePosition, fileOpens;
static enum FileKind fileKind;
static BOOL fileOpen;
static DWORD lastError;

static DWORD WINAPI fakeLastError(void) { return lastError; }
static BOOL WINAPI fakeDisable(HMODULE) { return TRUE; } // Only DllMain uses this, which does not run.

static HANDLE openPath(UINT kind, DWORD access, DWORD disposition)
{
    ++fileOpens;
    if (fileOpen || (access & (GENERIC_WRITE | GENERIC_ALL)) || disposition != OPEN_EXISTING) badCall = TRUE;
    if (kind >= Denied || badCall) {
        lastError = kind == Denied ? ERROR_ACCESS_DENIED : ERROR_FILE_NOT_FOUND;
        return INVALID_HANDLE_VALUE;
    }
    fileKind = (enum FileKind)kind;
    filePosition = 0;
    fileOpen = TRUE;
    return FILE_HANDLE;
}

static HANDLE WINAPI fakeCreateA(LPCSTR path, DWORD access, DWORD, LPSECURITY_ATTRIBUTES, DWORD disposition, DWORD, HANDLE)
{
    UINT kind = 0;
    for (; kind < FileKinds; ++kind) {
        UINT i = 0;
        while (path[i] && path[i] == pathsA[kind][i]) ++i;
        if (path[i] == pathsA[kind][i]) break;
    }
    return openPath(kind, access, disposition);
}

static HANDLE WINAPI fakeCreateW(LPCWSTR path, DWORD access, DWORD, LPSECURITY_ATTRIBUTES, DWORD disposition, DWORD, HANDLE)
{
    UINT kind = 0;
    for (; kind < FileKinds; ++kind) {
        UINT i = 0;
        while (path[i] && path[i] == pathsW[kind][i]) ++i;
        if (path[i] == pathsW[kind][i]) break;
    }
    return openPath(kind, access, disposition);
}

static DWORD WINAPI fakeSize(HANDLE file, DWORD *high)
{
    if (high) *high = 0;
    if (file != FILE_HANDLE || !fileOpen) {
        badCall = TRUE;
        return INVALID_FILE_SIZE;
    }
    return fileKind == Huge ? 0xf0000000u : fileSize;
}

static BOOL WINAPI fakeRead(HANDLE file, void *out, DWORD wanted, DWORD *got, OVERLAPPED *overlapped)
{
    if (got) *got = 0;
    if (file != FILE_HANDLE || !fileOpen || !out || !got || overlapped) {
        badCall = TRUE;
        return FALSE;
    }
    if (fileKind == Unreadable) {
        lastError = ERROR_CRC;
        return FALSE;
    }
    // The short file ends before the size it reported.
    const UINT end = fileKind == Short ? fileSize - 16 : fileSize;
    const UINT left = filePosition < end ? end - filePosition : 0, count = wanted < left ? wanted : left;
    for (UINT i = 0; i < count; ++i) ((BYTE *)out)[i] = fileData[filePosition + i];
    filePosition += count;
    *got = count;
    return TRUE;
}

static BOOL WINAPI fakeClose(HANDLE file)
{
    if (file != FILE_HANDLE || !fileOpen) {
        badCall = TRUE;
        return FALSE;
    }
    fileOpen = FALSE;
    return TRUE;
}

// The library and textures.c call through these import slots.
void *(WINAPI *importAlloc)(void *, SIZE_T, DWORD, DWORD) __asm__("__imp_VirtualAlloc") = fakeAlloc;
BOOL (WINAPI *importFree)(void *, SIZE_T, DWORD) __asm__("__imp_VirtualFree") = fakeFree;
HANDLE (WINAPI *importCreateA)(LPCSTR, DWORD, DWORD, LPSECURITY_ATTRIBUTES, DWORD, DWORD, HANDLE)
    __asm__("__imp_CreateFileA") = fakeCreateA;
HANDLE (WINAPI *importCreateW)(LPCWSTR, DWORD, DWORD, LPSECURITY_ATTRIBUTES, DWORD, DWORD, HANDLE)
    __asm__("__imp_CreateFileW") = fakeCreateW;
DWORD (WINAPI *importSize)(HANDLE, DWORD *) __asm__("__imp_GetFileSize") = fakeSize;
BOOL (WINAPI *importRead)(HANDLE, void *, DWORD, DWORD *, OVERLAPPED *) __asm__("__imp_ReadFile") = fakeRead;
BOOL (WINAPI *importClose)(HANDLE) __asm__("__imp_CloseHandle") = fakeClose;
DWORD (WINAPI *importLastError)(void) __asm__("__imp_GetLastError") = fakeLastError;
BOOL (WINAPI *importDisable)(HMODULE) __asm__("__imp_DisableThreadLibraryCalls") = fakeDisable;

// --- device ---------------------------------------------------------------------

static UINT64 lastHandle;
static ULONG deviceRefs = 1;

UINT64 D3d9NextHandle(void) { return ++lastHandle; }

// Nothing is drawn, so nothing may be uploaded.
HRESULT D3d9Send(const UINT *, UINT)
{
    badCall = TRUE;
    return E_FAIL;
}

ULONG D3d9DeviceRef(BOOL add)
{
    if (add) return ++deviceRefs;
    if (!deviceRefs) {
        badCall = TRUE;
        return 0;
    }
    return --deviceRefs;
}

void D3d9TargetChanged(UINT, UINT) {}

// This device is not pure, and has no state blocks that could record a change.
BOOL D3d9Pure(void) { return FALSE; }
BOOL D3d9RecordSampler(DWORD, D3DSAMPLERSTATETYPE, DWORD) { return FALSE; }

static HRESULT WINAPI deviceQuery(IDirect3DDevice9 *, REFIID, void **out)
{
    *out = NULL;
    return E_NOINTERFACE;
}
static ULONG WINAPI deviceAddRef(IDirect3DDevice9 *) { return D3d9DeviceRef(TRUE); }
static ULONG WINAPI deviceRelease(IDirect3DDevice9 *) { return D3d9DeviceRef(FALSE); }

// The texture limits that d3d9.c reports.
static HRESULT WINAPI deviceCaps(IDirect3DDevice9 *, D3DCAPS9 *caps)
{
    for (UINT i = 0; i < sizeof *caps; ++i) ((BYTE *)caps)[i] = 0;
    caps->DeviceType = D3DDEVTYPE_HAL;
    caps->TextureCaps = D3DPTEXTURECAPS_PERSPECTIVE | D3DPTEXTURECAPS_ALPHA;
    caps->MaxTextureWidth = caps->MaxTextureHeight = caps->MaxTextureAspectRatio = 4096;
    return S_OK;
}

static const IDirect3DDevice9Vtbl methods = {
    .QueryInterface = deviceQuery, .AddRef = deviceAddRef, .Release = deviceRelease, .GetDeviceCaps = deviceCaps,
    .SetTexture = TexDeviceSetTexture, .GetTexture = TexDeviceGetTexture,
    .CreateTexture = TexDeviceCreateTexture, .CreateCubeTexture = TexDeviceCreateCubeTexture,
    .GetBackBuffer = TexDeviceGetBackBuffer, .CreateRenderTarget = TexDeviceCreateRenderTarget,
    .CreateDepthStencilSurface = TexDeviceCreateDepthStencilSurface,
    .CreateOffscreenPlainSurface = TexDeviceCreateOffscreenPlainSurface,
    .SetRenderTarget = TexDeviceSetRenderTarget, .GetRenderTarget = TexDeviceGetRenderTarget,
    .SetDepthStencilSurface = TexDeviceSetDepthStencilSurface,
    .GetDepthStencilSurface = TexDeviceGetDepthStencilSurface,
    .UpdateTexture = TexDeviceUpdateTexture, .UpdateSurface = TexDeviceUpdateSurface,
    .SetSamplerState = TexDeviceSetSamplerState, .GetSamplerState = TexDeviceGetSamplerState,
    .EvictManagedResources = TexDeviceEvictManagedResources,
};
static IDirect3DDevice9 device = {&methods};

// --- math -----------------------------------------------------------------------

// False for NaN as well.
static BOOL nearly(const FLOAT *actual, const FLOAT *expected, UINT count)
{
    for (UINT i = 0; i < count; ++i) {
        const FLOAT difference = actual[i] - expected[i];
        if (!(difference >= -2e-5f && difference <= 2e-5f)) return FALSE;
    }
    return TRUE;
}
#define MATRIX_IS(matrix, expected) nearly(&(matrix)->m[0][0], &(expected).m[0][0], 16)
#define VECTOR_IS(vector, a, b, c) nearly(&(vector).x, (const FLOAT[3]){a, b, c}, 3)

static const D3DXMATRIX left = {.m = {{1, 2, 3, 4}, {5, 6, 7, 8}, {-1, 0, 2, 1}, {3, -2, 1, 5}}};
static const D3DXMATRIX right = {.m = {{2, 0, 1, -1}, {1, 3, -2, 4}, {0, 5, 1, 2}, {-3, 1, 2, 1}}};
static const D3DXMATRIX product = {.m = {{-8, 25, 8, 17}, {-8, 61, 16, 41}, {-5, 11, 3, 6}, {-11, 4, 18, -4}}};
static const D3DXMATRIX square = {.m = {{20, 6, 27, 43}, {52, 30, 79, 115}, {0, -4, 2, 3}, {7, -16, 2, 22}}};

static int testMultiply(void)
{
    D3DXMATRIX out, a = left, b = right;
    CHECK(D3DXMatrixMultiply(&out, &left, &right) == &out && MATRIX_IS(&out, product));
    CHECK(D3DXMatrixMultiply(&a, &a, &right) == &a && MATRIX_IS(&a, product));
    CHECK(D3DXMatrixMultiply(&b, &left, &b) == &b && MATRIX_IS(&b, product));
    a = left;
    CHECK(D3DXMatrixMultiply(&a, &a, &a) == &a && MATRIX_IS(&a, square));

    // Matrices need only the alignment of a FLOAT.
    _Alignas(16) FLOAT storage[17];
    D3DXMATRIX *unaligned = (D3DXMATRIX *)(storage + 1);
    for (UINT i = 0; i < 16; ++i) storage[1 + i] = left.m[i / 4][i % 4];
    CHECK(D3DXMatrixMultiply(unaligned, unaligned, &right) == unaligned && MATRIX_IS(unaligned, product));
    return 0;
}

static int testRotation(void)
{
    // atan(3/4); the same less pi, for another quadrant; and the same after ten turns.
    static const struct { FLOAT angle, sine, cosine; } cases[] = {
        {0.643501109f, 0.6f, 0.8f}, {-0.643501109f, -0.6f, 0.8f},
        {-2.49809154f, -0.6f, -0.8f}, {63.4753542f, 0.6f, 0.8f}, {0, 0, 1}
    };
    for (UINT i = 0; i < COUNT(cases); ++i) {
        const FLOAT s = cases[i].sine, c = cases[i].cosine;
        const D3DXMATRIX expected = {.m = {{1, 0, 0, 0}, {0, c, s, 0}, {0, -s, c, 0}, {0, 0, 0, 1}}};
        D3DXMATRIX out = left;
        CHECK(D3DXMatrixRotationX(&out, cases[i].angle) == &out && MATRIX_IS(&out, expected));
    }
    return 0;
}

static int testCamera(void)
{
    // The view direction is (3, 12, 4) / 13, and up is neither a unit vector nor
    // perpendicular to it.
    const D3DXVECTOR3 eye = {1, 2, 3}, at = {4, 14, 7}, up = {0, 2, 0};
    const D3DXMATRIX view = {.m = {
        {4 / 5.0f, -36 / 65.0f, 3 / 13.0f, 0}, {0, 25 / 65.0f, 12 / 13.0f, 0},
        {-3 / 5.0f, -48 / 65.0f, 4 / 13.0f, 0}, {1, 2, -3, 1}
    }};
    D3DXMATRIX out = left;
    CHECK(D3DXMatrixLookAtLH(&out, &eye, &at, &up) == &out && MATRIX_IS(&out, view));
    D3DXVECTOR3 point;
    CHECK(D3DXVec3TransformCoord(&point, &at, &out) == &point && VECTOR_IS(point, 0, 0, 13));

    // The tangent of half the field of view is 3/4.
    const D3DXMATRIX projection = {.m = {
        {8 / 9.0f, 0, 0, 0}, {0, 4 / 3.0f, 0, 0}, {0, 0, 1.005f, 1}, {0, 0, -0.5025f, 0}
    }};
    out = left;
    CHECK(D3DXMatrixPerspectiveFovLH(&out, 1.28700222f, 1.5f, 0.5f, 100.5f) == &out && MATRIX_IS(&out, projection));
    return 0;
}

static int testVectors(void)
{
    const D3DXVECTOR3 v = {2, -3, 6}, zero = {0, 0, 0}, point = {1, -2, 3};
    D3DXVECTOR3 out, same = v;
    CHECK(D3DXVec3Normalize(&out, &v) == &out && VECTOR_IS(out, 2 / 7.0f, -3 / 7.0f, 6 / 7.0f));
    CHECK(D3DXVec3Normalize(&same, &same) == &same && VECTOR_IS(same, 2 / 7.0f, -3 / 7.0f, 6 / 7.0f));
    CHECK(D3DXVec3Normalize(&out, &zero) == &out && VECTOR_IS(out, 0, 0, 0));

    // (-3, 10, 10, -2) before the division by w.
    CHECK(D3DXVec3TransformCoord(&out, &point, &right) == &out && VECTOR_IS(out, 1.5f, -5, -5));
    same = point;
    CHECK(D3DXVec3TransformCoord(&same, &same, &right) == &same && VECTOR_IS(same, 1.5f, -5, -5));
    return 0;
}

// --- exact math -------------------------------------------------------------------

// Wine's formulas in the binary32 arithmetic of the CPU, which the library does not use.
// x86-64 has no excess precision, and without -mfma nothing is fused.
_Static_assert(__FLT_EVAL_METHOD__ == 0, "binary32 arithmetic");

static FLOAT wineDot(const D3DXVECTOR3 *a, const D3DXVECTOR3 *b)
{
    return a->x * b->x + a->y * b->y + a->z * b->z;
}

static D3DXVECTOR3 wineCross(const D3DXVECTOR3 *a, const D3DXVECTOR3 *b)
{
    return (D3DXVECTOR3){a->y * b->z - a->z * b->y, a->z * b->x - a->x * b->z, a->x * b->y - a->y * b->x};
}

static D3DXVECTOR3 wineNormalize(const D3DXVECTOR3 *v)
{
    const FLOAT squared = wineDot(v, v);
    FLOAT length;
    __asm__("sqrtss %1, %0" : "=x"(length) : "x"(squared));
    if (!length) return (D3DXVECTOR3){0, 0, 0};
    return (D3DXVECTOR3){v->x / length, v->y / length, v->z / length};
}

static D3DXVECTOR3 wineTransform(const D3DXVECTOR3 *v, const D3DXMATRIX *m)
{
    FLOAT r[4];
    for (UINT i = 0; i < 4; ++i) r[i] = m->m[0][i] * v->x + m->m[1][i] * v->y + m->m[2][i] * v->z + m->m[3][i];
    return (D3DXVECTOR3){r[0] / r[3], r[1] / r[3], r[2] / r[3]};
}

static D3DXMATRIX wineMultiply(const D3DXMATRIX *a, const D3DXMATRIX *b)
{
    D3DXMATRIX out;
    for (UINT i = 0; i < 4; ++i)
        for (UINT j = 0; j < 4; ++j)
            out.m[i][j] = a->m[i][0] * b->m[0][j] + a->m[i][1] * b->m[1][j] + a->m[i][2] * b->m[2][j] +
                          a->m[i][3] * b->m[3][j];
    return out;
}

static D3DXMATRIX wineLookAt(const D3DXVECTOR3 *eye, const D3DXVECTOR3 *at, const D3DXVECTOR3 *up)
{
    D3DXVECTOR3 z = {at->x - eye->x, at->y - eye->y, at->z - eye->z};
    z = wineNormalize(&z);
    D3DXVECTOR3 x = wineCross(up, &z), y = wineCross(&z, &x);
    x = wineNormalize(&x);
    y = wineNormalize(&y);
    return (D3DXMATRIX){.m = {
        {x.x, y.x, z.x, 0}, {x.y, y.y, z.y, 0}, {x.z, y.z, z.z, 0},
        {-wineDot(&x, eye), -wineDot(&y, eye), -wineDot(&z, eye), 1}
    }};
}

static D3DXMATRIX winePerspective(FLOAT tangent, FLOAT aspect, FLOAT zn, FLOAT zf)
{
    return (D3DXMATRIX){.m = {
        {1.0f / (aspect * tangent), 0, 0, 0}, {0, 1.0f / tangent, 0, 0},
        {0, 0, zf / (zf - zn), 1}, {0, 0, (zf * zn) / (zn - zf), 0}
    }};
}

// The same bits, so 0 is not -0. Any NaN matches any other.
static BOOL exactly(const FLOAT *actual, const FLOAT *expected, UINT count)
{
    for (UINT i = 0; i < count; ++i) {
        const FLOAT a = actual[i], b = expected[i];
        UINT aBits, bBits;
        __builtin_memcpy(&aBits, &a, sizeof aBits);
        __builtin_memcpy(&bBits, &b, sizeof bBits);
        if (aBits != bBits && !(a != a && b != b)) return FALSE;
    }
    return TRUE;
}
#define SAME_MATRIX(matrix, expected) exactly(&(matrix)->m[0][0], &(expected)->m[0][0], 16)
#define SAME_VECTOR(vector, expected) exactly(&(vector)->x, &(expected)->x, 3)

// Any finite value if wild, otherwise a magnitude from 2^-7 to 2^9.
static FLOAT randomFloat(UINT *state, BOOL wild)
{
    UINT bits = *state;
    bits ^= bits << 13;
    bits ^= bits >> 17;
    bits ^= bits << 5;
    *state = bits;
    if (!wild) bits = (bits & 0x807fffffu) | (120 + (bits >> 23 & 15)) << 23;
    else if ((bits & 0x7f800000u) == 0x7f800000u) bits &= ~0x40000000u;
    FLOAT value;
    __builtin_memcpy(&value, &bits, sizeof value);
    return value;
}
static D3DXVECTOR3 randomVector(UINT *state, BOOL wild)
{
    D3DXVECTOR3 v;
    v.x = randomFloat(state, wild);
    v.y = randomFloat(state, wild);
    v.z = randomFloat(state, wild);
    return v;
}
static D3DXMATRIX randomMatrix(UINT *state, BOOL wild)
{
    D3DXMATRIX m;
    for (UINT i = 0; i < 16; ++i) m.m[i / 4][i % 4] = randomFloat(state, wild);
    return m;
}

// Matrices that stock Wine passed to SetTransform in Microsoft's Tutorial 5, from its
// +d3d trace. Nine digits identify a binary32 value.
static int testTrace(void)
{
    static const D3DXMATRIX world = {.m = {
        {1, 0, 0, 0}, {0, 5.40302277e-01f, 8.41470957e-01f, 0}, {0, -8.41470957e-01f, 5.40302277e-01f, 0}, {0, 0, 0, 1}
    }}, view = {.m = {
        {1, 0, 0, 0}, {0, 8.57492924e-01f, -5.14495790e-01f, 0}, {-0.0f, 5.14495730e-01f, 8.57492983e-01f, 0},
        {-0.0f, -0.0f, 5.83095264e+00f, 1}
    }}, projection = {.m = {
        {2.41421342e+00f, 0, 0, 0}, {0, 2.41421342e+00f, 0, 0}, {0, 0, 1.01010096e+00f, 1}, {0, 0, -1.01010096e+00f, 0}
    }};
    const D3DXVECTOR3 eye = {0, 3, -5}, at = {0, 0, 0}, up = {0, 1, 0};
    D3DXMATRIX out;
    CHECK(D3DXMatrixRotationX(&out, 1) == &out && SAME_MATRIX(&out, &world));
    CHECK(D3DXMatrixLookAtLH(&out, &eye, &at, &up) == &out && SAME_MATRIX(&out, &view));
    CHECK(D3DXMatrixPerspectiveFovLH(&out, D3DX_PI / 4, 1, 1, 100) == &out && SAME_MATRIX(&out, &projection));
    return 0;
}

// Results worked out by hand, which also check the formulas above.
static int testRounding(void)
{
    // Every sum and product is rounded, to nearest and ties to even.
    static const D3DXMATRIX a = {.m = {
        {0x1p24f, 1, 1, -0x1p24f},                // 2^24 + 1 is a tie, down to 2^24
        {0x1p24f, 3, 0, 0},                       // 2^24 + 3 is a tie, up to 2^24 + 4
        {3e38f, 3e38f, -3e38f, 0},                // overflows before the last term
        {0x1p-149f, 0x1p-149f, 0x1p-149f, 0}      // subnormal
    }}, ones = {.m = {{1, 0.5f, 0, 0}, {1, 0, 0.75f, 0}, {1, 0, 0, 1.5f}, {1, 0, 0, 0}}};
    D3DXMATRIX out;
    CHECK(D3DXMatrixMultiply(&out, &a, &ones) == &out);
    CHECK(out.m[0][0] == 0 && out.m[1][0] == 0x1.000004p24f);
    CHECK(out.m[2][0] == __builtin_inff() && out.m[3][0] == 0x1.8p-148f);
    // Of the unit 2^-149: a half is a tie, down to 0; three quarters round up to 1; and
    // one and a half is a tie, up to 2.
    CHECK(out.m[3][1] == 0 && out.m[3][2] == 0x1p-149f && out.m[3][3] == 0x1p-148f);

    // The squares underflow, so the length is zero, and the result is +0 whatever the signs.
    const D3DXVECTOR3 tiny = {-1e-30f, 1e-30f, -0.0f}, zero = {0, 0, 0};
    D3DXVECTOR3 v;
    CHECK(D3DXVec3Normalize(&v, &tiny) == &v && SAME_VECTOR(&v, &zero));
    // They overflow, so the length is infinite.
    const D3DXVECTOR3 huge = {-1e30f, 1e30f, 0}, signedZero = {-0.0f, 0, 0};
    CHECK(D3DXVec3Normalize(&v, &huge) == &v && SAME_VECTOR(&v, &signedZero));

    // w is zero.
    static const D3DXMATRIX flat = {.m = {{0}, {0}, {0}, {1, -1, 0, 0}}};
    const D3DXVECTOR3 point = {1, 2, 3}, infinite = {__builtin_inff(), -__builtin_inff(), __builtin_nanf("")};
    CHECK(D3DXVec3TransformCoord(&v, &point, &flat) == &v && SAME_VECTOR(&v, &infinite));
    return 0;
}

static int testDegenerate(void)
{
    D3DXMATRIX out;
    static const D3DXMATRIX still = {.m = {{1, 0, 0, 0}, {0, 1, 0, 0}, {0, -0.0f, 1, 0}, {0, 0, 0, 1}}},
                            minus = {.m = {{1, 0, 0, 0}, {0, 1, -0.0f, 0}, {0, 0, 1, 0}, {0, 0, 0, 1}}};
    CHECK(D3DXMatrixRotationX(&out, 0) == &out && SAME_MATRIX(&out, &still));
    CHECK(D3DXMatrixRotationX(&out, -0.0f) == &out && SAME_MATRIX(&out, &minus));

    // Without a direction every axis is zero, and so is each dot product, which is negated.
    const D3DXVECTOR3 eye = {1, 2, 3}, up = {0, 1, 0}, above = {1, 7, 3}, zero = {0, 0, 0};
    static const D3DXMATRIX nowhere = {.m = {{0}, {0}, {0}, {-0.0f, -0.0f, -0.0f, 1}}};
    CHECK(D3DXMatrixLookAtLH(&out, &eye, &eye, &up) == &out && SAME_MATRIX(&out, &nowhere));
    // Looking along up, and no up at all: only the z axis is left.
    static const D3DXMATRIX upward = {.m = {{0}, {0, 0, 1, 0}, {0}, {-0.0f, -0.0f, -2, 1}}};
    CHECK(D3DXMatrixLookAtLH(&out, &eye, &above, &up) == &out && SAME_MATRIX(&out, &upward));
    CHECK(D3DXMatrixLookAtLH(&out, &eye, &above, &zero) == &out && SAME_MATRIX(&out, &upward));

    // No field of view and no depth. Both divisors of the depth are +0.
    const FLOAT infinity = __builtin_inff();
    const D3DXMATRIX empty = {.m = {{infinity, 0, 0, 0}, {0, infinity, 0, 0}, {0, 0, infinity, 1}, {0, 0, infinity, 0}}};
    CHECK(D3DXMatrixPerspectiveFovLH(&out, 0, 1, 2, 2) == &out && SAME_MATRIX(&out, &empty));
    return 0;
}

static int testExact(void)
{
    static const struct { FLOAT angle, sine, cosine; } angles[] = {
        {0.5f, 0.479425538604203f, 0.877582561890373f}, {2, 0.909297426825682f, -0.416146836547142f},
        {-2, -0.909297426825682f, -0.416146836547142f}
    };
    for (UINT i = 0; i < COUNT(angles); ++i) {
        const FLOAT s = angles[i].sine, c = angles[i].cosine;
        const D3DXMATRIX expected = {.m = {{1, 0, 0, 0}, {0, c, s, 0}, {0, -s, c, 0}, {0, 0, 0, 1}}};
        D3DXMATRIX out;
        CHECK(D3DXMatrixRotationX(&out, angles[i].angle) == &out && SAME_MATRIX(&out, &expected));
    }

    // Enough random cases that a wrong order of operations or a missing rounding shows.
    UINT state = 0x2545f491;
    for (UINT i = 0; i < 4096; ++i) {
        const BOOL wild = i % 4 == 3;
        const D3DXMATRIX a = randomMatrix(&state, wild), b = randomMatrix(&state, wild);
        const D3DXVECTOR3 eye = randomVector(&state, wild), at = randomVector(&state, wild),
                          up = randomVector(&state, wild);
        D3DXMATRIX out, expected = wineMultiply(&a, &b);
        CHECK(D3DXMatrixMultiply(&out, &a, &b) == &out && SAME_MATRIX(&out, &expected));
        out = a;
        CHECK(D3DXMatrixMultiply(&out, &out, &b) == &out && SAME_MATRIX(&out, &expected));
        out = b;
        CHECK(D3DXMatrixMultiply(&out, &a, &out) == &out && SAME_MATRIX(&out, &expected));

        // Normalize and transform in place, too.
        D3DXVECTOR3 v, wanted = wineNormalize(&eye);
        CHECK(D3DXVec3Normalize(&v, &eye) == &v && SAME_VECTOR(&v, &wanted));
        v = eye;
        CHECK(D3DXVec3Normalize(&v, &v) == &v && SAME_VECTOR(&v, &wanted));
        wanted = wineTransform(&eye, &a);
        CHECK(D3DXVec3TransformCoord(&v, &eye, &a) == &v && SAME_VECTOR(&v, &wanted));
        v = eye;
        CHECK(D3DXVec3TransformCoord(&v, &v, &a) == &v && SAME_VECTOR(&v, &wanted));

        expected = wineLookAt(&eye, &at, &up);
        CHECK(D3DXMatrixLookAtLH(&out, &eye, &at, &up) == &out && SAME_MATRIX(&out, &expected));
        // The vectors may lie in the output.
        D3DXVECTOR3 *inside = (D3DXVECTOR3 *)&out;
        inside[0] = eye;
        inside[1] = at;
        inside[2] = up;
        CHECK(D3DXMatrixLookAtLH(&out, &inside[0], &inside[1], &inside[2]) == &out && SAME_MATRIX(&out, &expected));

        // tan(1/2) and tan(1)
        const FLOAT aspect = eye.x, zn = eye.y, zf = eye.z;
        expected = winePerspective(0.546302489843790f, aspect, zn, zf);
        CHECK(D3DXMatrixPerspectiveFovLH(&out, 1, aspect, zn, zf) == &out && SAME_MATRIX(&out, &expected));
        expected = winePerspective(1.557407724654902f, aspect, zn, zf);
        CHECK(D3DXMatrixPerspectiveFovLH(&out, 2, aspect, zn, zf) == &out && SAME_MATRIX(&out, &expected));
    }
    return 0;
}

// --- image files ------------------------------------------------------------------

static void put16(UINT at, UINT value)
{
    fileData[at] = (BYTE)value;
    fileData[at + 1] = (BYTE)(value >> 8);
}
static void put32(UINT at, UINT value)
{
    put16(at, value);
    put16(at + 2, value >> 16);
}

struct Image { D3DFORMAT format; UINT width, height, levels, unit; };
// Complete mip chains with sides that are powers of two, so D3DX neither scales nor
// filters anything.
static const struct Image images[] = {
    {D3DFMT_DXT1, 16, 8, 5, 8}, {D3DFMT_DXT3, 16, 8, 5, 16}, {D3DFMT_DXT5, 16, 8, 5, 16},
    {D3DFMT_A8R8G8B8, 8, 4, 4, 4}
};

static UINT mip(UINT side, UINT level) { return side >> level ? side >> level : 1; }

// Tightly packed bytes per row, and rows, of a level. Rows are block rows if compressed.
static UINT rowBytes(const struct Image *image, UINT level)
{
    const UINT width = mip(image->width, level);
    return (image->format == D3DFMT_A8R8G8B8 ? width : (width + 3) / 4) * image->unit;
}
static UINT rowCount(const struct Image *image, UINT level)
{
    const UINT height = mip(image->height, level);
    return image->format == D3DFMT_A8R8G8B8 ? height : (height + 3) / 4;
}

enum { DdsHeader = 128, BmpHeader = 54 };

static void makeDds(const struct Image *image)
{
    const BOOL rgb = image->format == D3DFMT_A8R8G8B8;
    for (UINT i = 0; i < DdsHeader; ++i) fileData[i] = 0;
    put32(0, 0x20534444);                         // "DDS "
    put32(4, 124);
    put32(8, 0x21007 | (rgb ? 0x8 : 0x80000));    // caps, sides, format, mip count; pitch or linear size
    put32(12, image->height);
    put32(16, image->width);
    put32(20, rgb ? rowBytes(image, 0) : rowBytes(image, 0) * rowCount(image, 0));
    put32(28, image->levels);
    put32(76, 32);
    put32(80, rgb ? 0x41 : 0x4);                  // RGB with alpha, or FourCC
    if (rgb) {
        put32(88, 32);
        put32(92, 0x00ff0000);
        put32(96, 0x0000ff00);
        put32(100, 0x000000ff);
        put32(104, 0xff000000);
    } else {
        put32(84, (UINT)image->format);
    }
    put32(108, 0x401008);                         // texture, complex, mipmap
    fileSize = DdsHeader;
    for (UINT level = 0; level < image->levels; ++level) fileSize += rowBytes(image, level) * rowCount(image, level);
    for (UINT i = DdsHeader; i < fileSize; ++i) fileData[i] = (BYTE)(i * 37 + (i >> 3) + 11);
}

// A 24-bit BI_RGB bitmap of 0xRRGGBB texels, given from the top. Padding is not zero.
static void makeBmp(UINT width, UINT height, BOOL topDown, const UINT *texels)
{
    const UINT stride = (width * 3 + 3) & ~3u;
    for (UINT i = 0; i < BmpHeader; ++i) fileData[i] = 0;
    fileSize = BmpHeader + stride * height;
    put16(0, 0x4d42);                             // "BM"
    put32(2, fileSize);
    put32(10, BmpHeader);
    put32(14, 40);
    put32(18, width);
    put32(22, topDown ? 0u - height : height);
    put16(26, 1);
    put16(28, 24);
    put32(34, stride * height);
    for (UINT y = 0; y < height; ++y) {
        const UINT row = BmpHeader + stride * (topDown ? y : height - 1 - y);
        for (UINT i = width * 3; i < stride; ++i) fileData[row + i] = 0xee;
        for (UINT x = 0; x < width; ++x) {
            const UINT texel = texels[y * width + x];
            fileData[row + x * 3] = (BYTE)texel;
            fileData[row + x * 3 + 1] = (BYTE)(texel >> 8);
            fileData[row + x * 3 + 2] = (BYTE)(texel >> 16);
        }
    }
}

// --- textures ---------------------------------------------------------------------

static int checkDds(IDirect3DTexture9 *texture, const struct Image *image)
{
    UINT at = DdsHeader;
    CHECK(texture && CALL(texture, GetLevelCount) == image->levels);
    for (UINT level = 0; level < image->levels; ++level) {
        const UINT bytes = rowBytes(image, level), rows = rowCount(image, level);
        D3DSURFACE_DESC desc = {0};
        D3DLOCKED_RECT locked = {0};
        CHECK(CALL(texture, GetLevelDesc, level, &desc) == S_OK);
        CHECK(desc.Format == image->format && desc.Pool == D3DPOOL_MANAGED && desc.Usage == 0);
        CHECK(desc.Width == mip(image->width, level) && desc.Height == mip(image->height, level));
        CHECK(CALL(texture, LockRect, level, &locked, NULL, D3DLOCK_READONLY) == S_OK && locked.pBits);
        for (UINT y = 0; y < rows; ++y)
            for (UINT i = 0; i < bytes; ++i)
                CHECK(((const BYTE *)locked.pBits)[y * (UINT)locked.Pitch + i] == fileData[at++]);
        CHECK(CALL(texture, UnlockRect, level) == S_OK);
    }
    CHECK(at == fileSize);
    return 0;
}

static int testDds(void)
{
    for (UINT i = 0; i < COUNT(images); ++i) {
        const UINT before = live;
        const ULONG refs = deviceRefs;
        IDirect3DTexture9 *texture = NULL;
        D3DXIMAGE_INFO info = {0};
        makeDds(&images[i]);
        CHECK(D3DXGetImageInfoFromFileInMemory(fileData, fileSize, &info) == S_OK);
        CHECK(info.Width == images[i].width && info.Height == images[i].height && info.Depth == 1);
        CHECK(info.MipLevels == images[i].levels && info.Format == images[i].format);
        CHECK(info.ResourceType == D3DRTYPE_TEXTURE && info.ImageFileFormat == D3DXIFF_DDS);
        CHECK(D3DXCreateTextureFromFileInMemory(&device, fileData, fileSize, &texture) == S_OK);
        RUN(checkDds(texture, &images[i]));
        CHECK(CALL(texture, Release) == 0 && live == before && deviceRefs == refs);
    }
    return 0;
}

// Read a texel as 0xRRGGBB. The device takes R8G8B8, but D3DX may also widen it.
static BOOL readTexel(const D3DLOCKED_RECT *locked, D3DFORMAT format, UINT x, UINT y, UINT *out)
{
    const UINT unit = format == D3DFMT_R8G8B8 ? 3 : 4;
    const BYTE *at = (const BYTE *)locked->pBits + y * (UINT)locked->Pitch + x * unit;
    if (format != D3DFMT_R8G8B8 && format != D3DFMT_X8R8G8B8 && format != D3DFMT_A8R8G8B8) return FALSE;
    if (format == D3DFMT_A8R8G8B8 && at[3] != 0xff) return FALSE;
    *out = at[0] | (UINT)at[1] << 8 | (UINT)at[2] << 16;
    return TRUE;
}

// Create a texture from the bitmap in fileData and compare its first level. D3DX
// documents that sides are rounded up to a power of two. Keeping an odd width is
// accepted too: rows of a single color look the same either way.
static int checkBmp(UINT width, UINT height, const UINT *texels, BOOL plainRows)
{
    const UINT before = live;
    IDirect3DTexture9 *texture = NULL;
    D3DXIMAGE_INFO info = {0};
    D3DSURFACE_DESC desc = {0};
    D3DLOCKED_RECT locked = {0};
    CHECK(D3DXGetImageInfoFromFileInMemory(fileData, fileSize, &info) == S_OK);
    CHECK(info.Width == width && info.Height == height && info.Depth == 1 && info.MipLevels == 1);
    CHECK(info.Format == D3DFMT_R8G8B8 && info.ResourceType == D3DRTYPE_TEXTURE);
    CHECK(info.ImageFileFormat == D3DXIFF_BMP);

    CHECK(D3DXCreateTextureFromFileInMemory(&device, fileData, fileSize, &texture) == S_OK && texture);
    CHECK(CALL(texture, GetLevelDesc, 0, &desc) == S_OK && desc.Pool == D3DPOOL_MANAGED);
    CHECK(desc.Height == height && (desc.Width == width || (plainRows && desc.Width == width + 1)));
    // By default, D3DX creates every mip level.
    UINT levels = 1;
    while (desc.Width >> levels || desc.Height >> levels) ++levels;
    CHECK(CALL(texture, GetLevelCount) == levels);

    CHECK(CALL(texture, LockRect, 0, &locked, NULL, D3DLOCK_READONLY) == S_OK && locked.pBits);
    for (UINT y = 0; y < height; ++y) {
        for (UINT x = 0; x < desc.Width; ++x) {
            UINT texel = 0;
            CHECK(readTexel(&locked, desc.Format, x, y, &texel));
            CHECK(texel == texels[y * width + (plainRows ? 0 : x)]);
        }
    }
    CHECK(CALL(texture, UnlockRect, 0) == S_OK);
    CHECK(CALL(texture, Release) == 0 && live == before);
    return 0;
}

static const UINT rows3x2[] = {0x123456, 0x123456, 0x123456, 0xfedc0a, 0xfedc0a, 0xfedc0a};

static int testBmp(void)
{
    static const UINT column[] = {0x102030, 0x405060, 0x708090, 0xa0b0c0}, // 1 byte of padding
                      corners[] = {0xff0102, 0x03fe04, 0x0506fd, 0x7b8c9d}, // 2 bytes
                      plain[] = {0x3c69a5, 0x3c69a5, 0x3c69a5, 0x3c69a5};
    makeBmp(1, 4, FALSE, column);
    RUN(checkBmp(1, 4, column, FALSE));
    makeBmp(2, 2, FALSE, corners);
    RUN(checkBmp(2, 2, corners, FALSE));
    makeBmp(3, 2, FALSE, rows3x2); // 3 bytes
    RUN(checkBmp(3, 2, rows3x2, TRUE));

    // banana.bmp of Microsoft's Tutorial 5 has biSizeImage in bfSize, without the headers.
    makeBmp(2, 2, FALSE, corners);
    put32(2, fileSize - BmpHeader);
    RUN(checkBmp(2, 2, corners, FALSE));

    // Refusing a top-down bitmap is tolerated, but turning it over is not.
    IDirect3DTexture9 *texture = NULL;
    makeBmp(2, 2, TRUE, corners);
    if (SUCCEEDED(D3DXCreateTextureFromFileInMemory(&device, fileData, fileSize, &texture))) {
        CHECK(texture && CALL(texture, Release) == 0);
        RUN(checkBmp(2, 2, corners, FALSE));
    }

    // Whatever the mip filter, a single color stays what it is.
    D3DSURFACE_DESC desc = {0};
    D3DLOCKED_RECT locked = {0};
    UINT texel = 0;
    makeBmp(2, 2, FALSE, plain);
    texture = NULL;
    CHECK(D3DXCreateTextureFromFileInMemory(&device, fileData, fileSize, &texture) == S_OK && texture);
    CHECK(CALL(texture, GetLevelDesc, 1, &desc) == S_OK);
    CHECK(CALL(texture, LockRect, 1, &locked, NULL, D3DLOCK_READONLY) == S_OK && locked.pBits);
    CHECK(readTexel(&locked, desc.Format, 0, 0, &texel) && texel == plain[0]);
    CHECK(CALL(texture, UnlockRect, 1) == S_OK && CALL(texture, Release) == 0);
    return 0;
}

// --- refusals ---------------------------------------------------------------------

// No texture, and nothing left behind.
static BOOL refused(UINT size)
{
    const UINT before = live;
    const ULONG refs = deviceRefs;
    IDirect3DTexture9 *texture = NULL;
    const HRESULT hr = D3DXCreateTextureFromFileInMemory(&device, fileData, size, &texture);
    return FAILED(hr) && !texture && live == before && deviceRefs == refs;
}

static int testRefusals(void)
{
    static const struct { UINT at, value; } dds[] = {
        {0, 0x21534444}, {76, 31}, {84, 0x5a395844}, // magic, format size, FourCC "DX9Z"
        {12, 0}, {16, 0}, {16, 0x10010}, {12, 0xfffffff8}, {16, 0x80000010},
        {28, 33}, {28, UINT_MAX}
    }, bmp[] = {
        {10, 0x7fffffff}, {10, UINT_MAX}, {14, 7},   // offset of the texels, header size
        {18, 0}, {18, 0x40000001}, {18, 0x80000000}, // width
        {22, 0}, {22, 0x7fffffff}, {22, 0x80000000}, // height
        {28, 5}, {30, 1}                             // bits per texel, RLE8 with 24 bits
    };
    static const UINT ddsSizes[] = {1, 4, 127, DdsHeader, DdsHeader + 1};
    static const UINT bmpSizes[] = {1, 2, 14, 53, BmpHeader, BmpHeader + 12};

    for (UINT i = 0; i < COUNT(images); ++i) {
        makeDds(&images[i]);
        CHECK(refused(fileSize - 1));
        for (UINT j = 0; j < COUNT(ddsSizes); ++j) CHECK(refused(ddsSizes[j]));
    }
    for (UINT i = 0; i < COUNT(dds); ++i) {
        makeDds(&images[0]);
        put32(dds[i].at, dds[i].value);
        CHECK(refused(fileSize));
    }
    // The texels are complete, but the pitch or linear size is not that of a tight level 0.
    static const struct { UINT image, value; } ddsPitches[] = {
        {3, 8 * 4 - 4}, {3, 8 * 4 + 4}, // A8R8G8B8, 8 texels wide
        {0, 4 * 2 * 8 - 8}              // DXT1, one block less than 4x2
    };
    for (UINT i = 0; i < COUNT(ddsPitches); ++i) {
        makeDds(&images[ddsPitches[i].image]);
        put32(20, ddsPitches[i].value);
        CHECK(refused(fileSize));
    }
    makeBmp(3, 2, FALSE, rows3x2);
    CHECK(refused(fileSize - 4)); // Part of a texel, not just padding.
    for (UINT i = 0; i < COUNT(bmpSizes); ++i) CHECK(refused(bmpSizes[i]));
    put32(2, fileSize - BmpHeader); // As in banana.bmp, which does not excuse missing texels.
    CHECK(refused(fileSize - 4));
    for (UINT i = 0; i < COUNT(bmp); ++i) {
        makeBmp(3, 2, FALSE, rows3x2);
        put32(bmp[i].at, bmp[i].value);
        CHECK(refused(fileSize));
    }

    IDirect3DTexture9 *texture = NULL;
    D3DXIMAGE_INFO info = {0};
    for (UINT i = 0; i < 256; ++i) fileData[i] = (BYTE)(i * 7 + 1);
    CHECK(D3DXCreateTextureFromFileInMemory(&device, fileData, 256, &texture) == INVALID_DATA && !texture);
    CHECK(D3DXGetImageInfoFromFileInMemory(fileData, 256, &info) == INVALID_DATA);

    makeDds(&images[0]);
    CHECK(FAILED(D3DXGetImageInfoFromFileInMemory(fileData, 127, &info)));
    CHECK(D3DXGetImageInfoFromFileInMemory(NULL, fileSize, &info) == D3DERR_INVALIDCALL);
    CHECK(D3DXGetImageInfoFromFileInMemory(fileData, 0, &info) == D3DERR_INVALIDCALL);
    CHECK(D3DXCreateTextureFromFileInMemory(NULL, fileData, fileSize, &texture) == D3DERR_INVALIDCALL);
    CHECK(D3DXCreateTextureFromFileInMemory(&device, NULL, fileSize, &texture) == D3DERR_INVALIDCALL);
    CHECK(D3DXCreateTextureFromFileInMemory(&device, fileData, 0, &texture) == D3DERR_INVALIDCALL);
    CHECK(D3DXCreateTextureFromFileInMemory(&device, fileData, fileSize, NULL) == D3DERR_INVALIDCALL);
    CHECK(!texture);
    return 0;
}

// --- files ------------------------------------------------------------------------

static HRESULT createFromFile(BOOL wide, enum FileKind kind, IDirect3DTexture9 **texture)
{
    return wide ? D3DXCreateTextureFromFileW(&device, pathsW[kind], texture)
                : D3DXCreateTextureFromFileA(&device, pathsA[kind], texture);
}

static int testFiles(void)
{
    const UINT before = live;
    const ULONG refs = deviceRefs;
    makeDds(&images[2]);
    for (UINT wide = 0; wide < 2; ++wide) {
        for (UINT kind = 0; kind < FileKinds; ++kind) {
            const UINT opens = fileOpens;
            IDirect3DTexture9 *texture = NULL;
            const HRESULT hr = createFromFile((BOOL)wide, (enum FileKind)kind, &texture);
            CHECK(fileOpens == opens + 1 && !fileOpen);
            if (kind == Good) {
                CHECK(hr == S_OK);
                RUN(checkDds(texture, &images[2]));
                CHECK(CALL(texture, Release) == 0);
            } else {
                CHECK(FAILED(hr) && !texture);
            }
            CHECK(live == before && deviceRefs == refs);
        }
    }
    IDirect3DTexture9 *texture = NULL;
    const UINT opens = fileOpens;
    CHECK(D3DXCreateTextureFromFileW(&device, NULL, &texture) == D3DERR_INVALIDCALL);
    CHECK(D3DXCreateTextureFromFileA(&device, NULL, &texture) == D3DERR_INVALIDCALL);
    CHECK(!texture && fileOpens == opens);
    return 0;
}

// Load fileData, letting each allocation in turn be the first that fails, until none does.
static int testExhaustion(void)
{
    enum { Most = 64 };
    const UINT before = live;
    const ULONG refs = deviceRefs;
    UINT count = 1;
    for (; count <= Most; ++count) {
        IDirect3DTexture9 *texture = NULL;
        failAfter = count;
        const HRESULT hr = createFromFile(TRUE, Good, &texture);
        failAfter = 0;
        CHECK(!fileOpen);
        if (SUCCEEDED(hr)) {
            CHECK(texture && CALL(texture, Release) == 0);
        }
        CHECK(live == before && deviceRefs == refs);
        if (SUCCEEDED(hr)) break;
        CHECK(!texture);
    }
    CHECK(count > 1 && count <= Most);
    return 0;
}

int WINAPI TestMain(const struct Callbacks *callbacks)
{
    host = callbacks;
    RUN(testMultiply());
    RUN(testRotation());
    RUN(testCamera());
    RUN(testVectors());
    RUN(testTrace());
    RUN(testRounding());
    RUN(testDegenerate());
    RUN(testExact());

    CHECK(TexReset(&device, 320, 200, D3DFMT_X8R8G8B8, D3DFMT_UNKNOWN) == S_OK);
    RUN(testDds());
    RUN(testBmp());
    RUN(testRefusals());
    RUN(testFiles());
    makeDds(&images[0]);
    RUN(testExhaustion());
    makeBmp(3, 2, FALSE, rows3x2);
    RUN(testExhaustion());
    TexShutdown();
    CHECK(live == 0 && deviceRefs == 1);
    CHECK(!badCall);
    return 0;
}
