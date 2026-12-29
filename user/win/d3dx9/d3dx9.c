// d3dx9_43.dll: the exports in d3dx9_43.def, over any IDirect3DDevice9.
//
// D3dx9.fs does the math and validates and filters images. This file is the Win64 ABI, the calls
// to Direct3D and the file access.
#define WIN32_LEAN_AND_MEAN
#include <stddef.h>
#include <stdint.h>
#include <windows.h>
#include <d3dx9.h>

// Larger than any file whose levels ../d3d9/textures.c would store (16 MiB each).
enum { MaxFileBytes = 32 << 20 };

struct Layout {
    int64_t pitch, rows, bytes;
};
struct Image {
    int64_t format, width, height, levels, offset, pitch;
    struct Layout layout; // Scratch
};
_Static_assert(offsetof(struct Image, format) == 0 && offsetof(struct Image, width) == 8 &&
               offsetof(struct Image, height) == 16 && offsetof(struct Image, levels) == 24 &&
               offsetof(struct Image, offset) == 32 && offsetof(struct Image, pitch) == 40 &&
               offsetof(struct Image, layout) == 48, "D3dx9.fs image layout");

// D3dx9.fs
void DxNormalize(double *v);
void DxTransformCoord(double *out, const double *v, const double *m);
void DxMultiply(double *out, const double *a, const double *b);
void DxRotationX(double *out, const double *parameters);
void DxPerspectiveFovLH(double *out, const double *parameters);
void DxLookAtLH(double *out, double *vectors);
int64_t DxParse(const BYTE *data, int64_t size, struct Image *);
void DxExpand(BYTE *dst, int64_t dstPitch, const BYTE *src, int64_t srcPitch, int64_t width, int64_t height);
void DxHalve(BYTE *dst, int64_t dstPitch, const BYTE *src, int64_t srcPitch, int64_t width, int64_t height);
// ../d3d9/Textures.fs
int64_t TexLayout(int64_t format, int64_t width, int64_t height, struct Layout *);
void TexCopyRows(BYTE *dst, int64_t dstPitch, const BYTE *src, int64_t srcPitch, int64_t rowBytes, int64_t rows);

// --- math ---------------------------------------------------------------------

// Inputs are copied before any output is written, so an output may be one of the inputs.
static void load(double *to, const FLOAT *from, int count)
{
    for (int i = 0; i < count; ++i) to[i] = from[i];
}

static void store(FLOAT *to, const double *from, int count)
{
    for (int i = 0; i < count; ++i) to[i] = (FLOAT)from[i];
}

// The F# compiler takes these from a math library, which this DLL does not have.
static void sine_cosine(double out[2], double angle)
{
    long double sine, cosine;
    __asm__("fsincos" : "=t"(cosine), "=u"(sine) : "0"((long double)angle));
    out[0] = (double)sine;
    out[1] = (double)cosine;
}

D3DXMATRIX *WINAPI D3DXMatrixMultiply(D3DXMATRIX *out, const D3DXMATRIX *a, const D3DXMATRIX *b)
{
    double left[16], right[16], result[16];
    load(left, &a->m[0][0], 16);
    load(right, &b->m[0][0], 16);
    DxMultiply(result, left, right);
    store(&out->m[0][0], result, 16);
    return out;
}

D3DXMATRIX *WINAPI D3DXMatrixRotationX(D3DXMATRIX *out, FLOAT angle)
{
    double parameters[2], result[16];
    sine_cosine(parameters, angle);
    DxRotationX(result, parameters);
    store(&out->m[0][0], result, 16);
    return out;
}

D3DXMATRIX *WINAPI D3DXMatrixPerspectiveFovLH(D3DXMATRIX *out, FLOAT fovy, FLOAT aspect, FLOAT zn, FLOAT zf)
{
    double parameters[5] = {0, 0, aspect, zn, zf}, result[16];
    sine_cosine(parameters, fovy / 2.0);
    DxPerspectiveFovLH(result, parameters);
    store(&out->m[0][0], result, 16);
    return out;
}

D3DXMATRIX *WINAPI D3DXMatrixLookAtLH(D3DXMATRIX *out, const D3DXVECTOR3 *eye, const D3DXVECTOR3 *at,
                                      const D3DXVECTOR3 *up)
{
    double vectors[18], result[16]; // The last three vectors are scratch.
    load(vectors, &eye->x, 3);
    load(vectors + 3, &at->x, 3);
    load(vectors + 6, &up->x, 3);
    DxLookAtLH(result, vectors);
    store(&out->m[0][0], result, 16);
    return out;
}

D3DXVECTOR3 *WINAPI D3DXVec3Normalize(D3DXVECTOR3 *out, const D3DXVECTOR3 *v)
{
    double vector[3];
    load(vector, &v->x, 3);
    DxNormalize(vector);
    store(&out->x, vector, 3);
    return out;
}

D3DXVECTOR3 *WINAPI D3DXVec3TransformCoord(D3DXVECTOR3 *out, const D3DXVECTOR3 *v, const D3DXMATRIX *m)
{
    double vector[3], matrix[16], result[3];
    load(vector, &v->x, 3);
    load(matrix, &m->m[0][0], 16);
    DxTransformCoord(result, vector, matrix);
    store(&out->x, result, 3);
    return out;
}

// --- images -------------------------------------------------------------------

static UINT half(UINT size)
{
    return size > 1 ? size / 2 : 1;
}

static HRESULT copy_levels(IDirect3DTexture9 *texture, const struct Image *image, const BYTE *data)
{
    const BYTE *source = data + image->offset;
    UINT width = (UINT)image->width, height = (UINT)image->height;
    for (UINT level = 0; level < (UINT)image->levels; ++level) {
        struct Layout layout;
        D3DLOCKED_RECT rect;
        TexLayout(image->format, width, height, &layout);
        HRESULT hr = texture->lpVtbl->LockRect(texture, level, &rect, NULL, 0);
        if (FAILED(hr)) return hr;
        TexCopyRows(rect.pBits, rect.Pitch, source, layout.pitch, layout.pitch, layout.rows);
        hr = texture->lpVtbl->UnlockRect(texture, level);
        if (FAILED(hr)) return hr;
        source += layout.bytes;
        width = half(width);
        height = half(height);
    }
    return S_OK;
}

// Each level stays locked until the next one has been filtered from it.
static HRESULT filter_levels(IDirect3DTexture9 *texture, const struct Image *image, const BYTE *data)
{
    const DWORD levels = texture->lpVtbl->GetLevelCount(texture);
    UINT width = (UINT)image->width, height = (UINT)image->height;
    D3DLOCKED_RECT rect;
    HRESULT hr = texture->lpVtbl->LockRect(texture, 0, &rect, NULL, 0);
    if (FAILED(hr)) return hr;
    DxExpand(rect.pBits, rect.Pitch, data + image->offset, image->pitch, width, height);
    for (DWORD level = 1; level < levels; ++level) {
        D3DLOCKED_RECT next;
        hr = texture->lpVtbl->LockRect(texture, level, &next, NULL, 0);
        if (SUCCEEDED(hr)) DxHalve(next.pBits, next.Pitch, rect.pBits, rect.Pitch, width, height);
        const HRESULT unlocked = texture->lpVtbl->UnlockRect(texture, level - 1);
        if (FAILED(hr)) return hr;
        if (FAILED(unlocked)) {
            texture->lpVtbl->UnlockRect(texture, level);
            return unlocked;
        }
        rect = next;
        width = half(width);
        height = half(height);
    }
    return texture->lpVtbl->UnlockRect(texture, levels - 1);
}

static HRESULT create_texture(IDirect3DDevice9 *device, const BYTE *data, UINT size, IDirect3DTexture9 **out)
{
    struct Image image;
    if (!DxParse(data, size, &image)) return D3DXERR_INVALIDDATA;
    const BOOL bitmap = image.format == D3DFMT_R8G8B8;
    IDirect3DTexture9 *texture = NULL;
    HRESULT hr = device->lpVtbl->CreateTexture(device, (UINT)image.width, (UINT)image.height,
                                               bitmap ? 0 : (UINT)image.levels, 0,
                                               bitmap ? D3DFMT_X8R8G8B8 : (D3DFORMAT)image.format,
                                               D3DPOOL_MANAGED, &texture, NULL);
    if (FAILED(hr)) return hr;
    hr = bitmap ? filter_levels(texture, &image, data) : copy_levels(texture, &image, data);
    if (FAILED(hr)) {
        texture->lpVtbl->Release(texture);
        return hr;
    }
    *out = texture;
    return S_OK;
}

HRESULT WINAPI D3DXCreateTextureFromFileInMemory(IDirect3DDevice9 *device, const void *data, UINT size,
                                                 IDirect3DTexture9 **out)
{
    if (out) *out = NULL;
    if (!device || !data || !size || !out) return D3DERR_INVALIDCALL;
    return create_texture(device, data, size, out);
}

HRESULT WINAPI D3DXGetImageInfoFromFileInMemory(const void *data, UINT size, D3DXIMAGE_INFO *info)
{
    struct Image image;
    if (!data || !size) return D3DERR_INVALIDCALL;
    if (!DxParse(data, size, &image)) return D3DXERR_INVALIDDATA;
    if (!info) return S_OK;
    info->Width = (UINT)image.width;
    info->Height = (UINT)image.height;
    info->Depth = 1;
    info->MipLevels = (UINT)image.levels;
    info->Format = (D3DFORMAT)image.format;
    info->ResourceType = D3DRTYPE_TEXTURE;
    info->ImageFileFormat = image.format == D3DFMT_R8G8B8 ? D3DXIFF_BMP : D3DXIFF_DDS;
    return S_OK;
}

// --- files --------------------------------------------------------------------

static HRESULT last_error(void)
{
    const DWORD error = GetLastError();
    return error ? HRESULT_FROM_WIN32(error) : E_FAIL;
}

static HRESULT read_all(HANDLE file, BYTE *data, DWORD size)
{
    for (DWORD done = 0; done < size;) {
        DWORD count = 0;
        if (!ReadFile(file, data + done, size - done, &count, NULL)) return last_error();
        if (!count) return HRESULT_FROM_WIN32(ERROR_HANDLE_EOF);
        done += count;
    }
    return S_OK;
}

// Takes ownership of the file, which may be INVALID_HANDLE_VALUE with the last error set.
static HRESULT create_from_file(IDirect3DDevice9 *device, HANDLE file, IDirect3DTexture9 **out)
{
    if (file == INVALID_HANDLE_VALUE) return last_error();
    HRESULT hr;
    BYTE *data = NULL;
    DWORD high = 0;
    const DWORD size = GetFileSize(file, &high);
    if (size == INVALID_FILE_SIZE && !high) hr = last_error();
    else if (high || size > MaxFileBytes) hr = HRESULT_FROM_WIN32(ERROR_FILE_TOO_LARGE);
    else if (!size) hr = D3DXERR_INVALIDDATA;
    else {
        data = VirtualAlloc(NULL, size, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        hr = data ? read_all(file, data, size) : E_OUTOFMEMORY;
    }
    CloseHandle(file);
    if (SUCCEEDED(hr)) hr = create_texture(device, data, size, out);
    if (data) VirtualFree(data, 0, MEM_RELEASE);
    return hr;
}

HRESULT WINAPI D3DXCreateTextureFromFileW(IDirect3DDevice9 *device, const WCHAR *path, IDirect3DTexture9 **out)
{
    if (out) *out = NULL;
    if (!device || !path || !out) return D3DERR_INVALIDCALL;
    return create_from_file(device, CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING,
                                                FILE_ATTRIBUTE_NORMAL, NULL), out);
}

HRESULT WINAPI D3DXCreateTextureFromFileA(IDirect3DDevice9 *device, const char *path, IDirect3DTexture9 **out)
{
    if (out) *out = NULL;
    if (!device || !path || !out) return D3DERR_INVALIDCALL;
    return create_from_file(device, CreateFileA(path, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING,
                                                FILE_ATTRIBUTE_NORMAL, NULL), out);
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID reserved)
{
    (void)reserved;
    if (reason == DLL_PROCESS_ATTACH) DisableThreadLibraryCalls(instance);
    return TRUE;
}
