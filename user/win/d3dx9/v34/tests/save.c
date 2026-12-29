// D3DXSaveSurfaceToFileA and D3DXSaveTextureToFileA on synthetic images, as part of the consumer in
// consumer.c, which owns the process heap. testSave returns 0 or the failing line. When a table of cases is
// involved, the line alone does not name the case.
//
// The file is a fake in static storage behind the import slots of KERNEL32. What is checked is the file, not
// how it was written: any number of writes will do, as will either way to reach the levels of a texture.
#define CONST_VTABLE
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3dx9.h>

#define CHECK(condition) do { if (!(condition)) return __LINE__; } while (0)
#define RUN(call) do { const int line = (call); if (line) return line; } while (0)
#define COUNT(array) (sizeof(array) / sizeof *(array))
#define FAILURE D3DERR_DRIVERINTERNALERROR // what a failing method returns

int testSave(void);

static BOOL misused; // a wrong argument, or a call that does not fit the state

// --- the heap ---------------------------------------------------------------------------

// consumer.c defines these slots. testSave puts its own functions in front of those.
extern void *(WINAPI *importHeapAlloc)(HANDLE, DWORD, SIZE_T) __asm__("__imp_HeapAlloc");
extern BOOL (WINAPI *importHeapFree)(HANDLE, DWORD, void *) __asm__("__imp_HeapFree");
static void *(WINAPI *nextAlloc)(HANDLE, DWORD, SIZE_T);
static BOOL (WINAPI *nextFree)(HANDLE, DWORD, void *);
static UINT heapLive, heapRequests, heapFailing; // heapFailing: the number of the request that fails, or 0

static void *WINAPI countedAlloc(HANDLE heap, DWORD flags, SIZE_T size)
{
    if (++heapRequests == heapFailing) return NULL;
    void *const memory = nextAlloc(heap, flags, size);
    if (memory) ++heapLive;
    return memory;
}

static BOOL WINAPI countedFree(HANDLE heap, DWORD flags, void *memory)
{
    const BOOL freed = nextFree(heap, flags, memory);
    if (freed && memory) --heapLive;
    return freed;
}

// --- the file ---------------------------------------------------------------------------

enum { FileBytes = 4096 };
#define FILE_HANDLE ((HANDLE)(ULONG_PTR)0x7890)
static const char path[] = "save.out";

static struct {
    // Set by the tests
    BOOL refused;  // It cannot be opened.
    UINT capacity; // Writes past it fail,
    BOOL shortens; // but the first of them succeeds with fewer bytes.
    // Recorded
    BOOL open;
    UINT opened, size;
    DWORD error;
    BYTE bytes[FileBytes];
} file;

static HANDLE WINAPI fakeCreate(const char *name, DWORD access, DWORD, SECURITY_ATTRIBUTES *, DWORD disposition,
                                DWORD, HANDLE)
{
    for (UINT i = 0; i < sizeof path; ++i)
        if (name[i] != path[i]) {
            misused = TRUE;
            break;
        }
    // An existing file is replaced.
    if (file.open || !(access & GENERIC_WRITE) || disposition != CREATE_ALWAYS) misused = TRUE;
    ++file.opened;
    if (file.refused) {
        file.error = ERROR_ACCESS_DENIED;
        return INVALID_HANDLE_VALUE;
    }
    file.open = TRUE;
    file.size = 0;
    return FILE_HANDLE;
}

static BOOL WINAPI fakeWrite(HANDLE handle, const void *bytes, DWORD count, DWORD *written, OVERLAPPED *overlapped)
{
    if (handle != FILE_HANDLE || !file.open || !written || overlapped) {
        misused = TRUE;
        file.error = ERROR_INVALID_PARAMETER;
        return FALSE;
    }
    *written = 0;
    if (count > file.capacity - file.size) {
        if (!file.shortens) {
            file.error = ERROR_DISK_FULL;
            return FALSE;
        }
        file.shortens = FALSE;
        count = file.capacity - file.size;
    }
    for (DWORD i = 0; i < count; ++i) file.bytes[file.size++] = ((const BYTE *)bytes)[i];
    *written = count;
    return TRUE;
}

// It changes the last error, which must have been read before.
static BOOL WINAPI fakeClose(HANDLE handle)
{
    if (handle != FILE_HANDLE || !file.open) misused = TRUE;
    file.open = FALSE;
    file.error = ERROR_INVALID_HANDLE;
    return TRUE;
}

static DWORD WINAPI fakeLastError(void) { return file.error; }

// The library's objects call through these import slots. The DLL has its own.
HANDLE (WINAPI *importCreateFile)(const char *, DWORD, DWORD, SECURITY_ATTRIBUTES *, DWORD, DWORD, HANDLE)
    __asm__("__imp_CreateFileA") = fakeCreate;
BOOL (WINAPI *importWriteFile)(HANDLE, const void *, DWORD, DWORD *, OVERLAPPED *)
    __asm__("__imp_WriteFile") = fakeWrite;
BOOL (WINAPI *importCloseHandle)(HANDLE) __asm__("__imp_CloseHandle") = fakeClose;
DWORD (WINAPI *importGetLastError)(void) __asm__("__imp_GetLastError") = fakeLastError;

static DWORD word(UINT at)
{
    return file.bytes[at] | (DWORD)file.bytes[at + 1] << 8 | (DWORD)file.bytes[at + 2] << 16 |
           (DWORD)file.bytes[at + 3] << 24;
}

// --- images -----------------------------------------------------------------------------

enum { Faces = 6, MaxLevels = 4, MaxImages = Faces * MaxLevels, Margin = 32, Padding = 12, ImageBytes = 512 };
enum Step { GetDesc, Lock, Unlock, GetLevel, Steps, Never = Steps };

struct Format {
    DWORD format;
    LONG unit, block; // bytes per pixel or block, and the side of a block in pixels
    // As in a DDS file
    DWORD flags, code, bits, red, green, blue, alpha;
};

static const struct Format formats[] = {
    {D3DFMT_A8R8G8B8, 4, 1, 0x41, 0, 32, 0xff0000, 0xff00, 0xff, 0xff000000},
    {D3DFMT_X8R8G8B8, 4, 1, 0x40, 0, 32, 0xff0000, 0xff00, 0xff, 0},
    {D3DFMT_A8B8G8R8, 4, 1, 0x41, 0, 32, 0xff, 0xff00, 0xff0000, 0xff000000},
    {D3DFMT_R8G8B8, 3, 1, 0x40, 0, 24, 0xff0000, 0xff00, 0xff, 0},
    {D3DFMT_R5G6B5, 2, 1, 0x40, 0, 16, 0xf800, 0x07e0, 0x001f, 0},
    {D3DFMT_A1R5G5B5, 2, 1, 0x41, 0, 16, 0x7c00, 0x03e0, 0x001f, 0x8000},
    {D3DFMT_A4R4G4B4, 2, 1, 0x41, 0, 16, 0x0f00, 0x00f0, 0x000f, 0xf000},
    {D3DFMT_DXT1, 8, 4, 0x04, D3DFMT_DXT1, 0, 0, 0, 0, 0},
    {D3DFMT_DXT3, 16, 4, 0x04, D3DFMT_DXT3, 0, 0, 0, 0, 0},
    {D3DFMT_DXT5, 16, 4, 0x04, D3DFMT_DXT5, 0, 0, 0, 0, 0}
};

// The levels of the texture, or those of each face of the cube in turn. The first is also the surface that is
// saved by itself.
static struct Image {
    IDirect3DSurface9 iface; // first, so that a pointer to it is one to the Image
    const struct Format *format;
    LONG width, height, pitch, references;
    LONG origin; // of the first pixel in `bytes`
    BOOL locked;
    BYTE bytes[ImageBytes];
} images[MaxImages];
static UINT levels, mips; // all images, and those of one face
static IDirect3DTexture9 texture;
static IDirect3DCubeTexture9 cube;

// The levels of the volume texture. The first pixel is at Margin.
static struct Volume {
    IDirect3DVolume9 iface; // first, as above
    const struct Format *format;
    LONG width, height, depth, rowPitch, slicePitch, references;
    BOOL locked;
    BYTE bytes[ImageBytes];
} volumes[MaxLevels];
static UINT volumeLevels;
static IDirect3DVolumeTexture9 volumeTexture;

static enum Step failing;
static UINT failingLevel, failures; // failures: how often it failed

static HRESULT step(enum Step which, UINT level)
{
    if (which != failing || level != failingLevel) return D3D_OK;
    ++failures;
    return FAILURE;
}

static HRESULT describe(UINT level, D3DSURFACE_DESC *out)
{
    if (level >= levels) {
        misused = TRUE;
        return D3DERR_INVALIDCALL;
    }
    const HRESULT hr = step(GetDesc, level);
    if (FAILED(hr)) return hr;
    out->Format = (D3DFORMAT)images[level].format->format;
    out->Type = D3DRTYPE_SURFACE;
    out->Usage = 0;
    out->Pool = D3DPOOL_MANAGED;
    out->MultiSampleType = D3DMULTISAMPLE_NONE;
    out->MultiSampleQuality = 0;
    out->Width = (UINT)images[level].width;
    out->Height = (UINT)images[level].height;
    return hr;
}

static HRESULT lock(UINT level, D3DLOCKED_RECT *out, const RECT *r, DWORD flags)
{
    out->pBits = NULL;
    out->Pitch = 0;
    if (level >= levels || images[level].locked || !(flags & D3DLOCK_READONLY)) {
        misused = TRUE;
        return D3DERR_INVALIDCALL;
    }
    struct Image *const s = &images[level];
    const LONG block = s->format->block;
    if (r && (r->left < 0 || r->top < 0 || r->left >= r->right || r->top >= r->bottom || r->right > s->width ||
              r->bottom > s->height || r->left % block || r->top % block ||
              (r->right % block && r->right != s->width) || (r->bottom % block && r->bottom != s->height))) {
        misused = TRUE;
        return D3DERR_INVALIDCALL;
    }
    const HRESULT hr = step(Lock, level);
    if (FAILED(hr)) return hr;
    s->locked = TRUE;
    out->Pitch = s->pitch;
    out->pBits = s->bytes + s->origin + (r ? r->top / block * s->pitch + r->left / block * s->format->unit : 0);
    return hr;
}

// It ends the lock even if it fails.
static HRESULT unlock(UINT level)
{
    if (level >= levels || !images[level].locked) {
        misused = TRUE;
        return D3DERR_INVALIDCALL;
    }
    images[level].locked = FALSE;
    return step(Unlock, level);
}

static UINT levelOf(IDirect3DSurface9 *iface) { return (UINT)((struct Image *)iface - images); }

static ULONG WINAPI surfaceAddRef(IDirect3DSurface9 *iface) { return (ULONG)++images[levelOf(iface)].references; }

static ULONG WINAPI surfaceRelease(IDirect3DSurface9 *iface)
{
    struct Image *const s = &images[levelOf(iface)];
    if (s->references <= 1 || s->locked) misused = TRUE;
    return (ULONG)--s->references;
}

static HRESULT WINAPI surfaceDesc(IDirect3DSurface9 *iface, D3DSURFACE_DESC *out)
{
    return describe(levelOf(iface), out);
}

static HRESULT WINAPI surfaceLock(IDirect3DSurface9 *iface, D3DLOCKED_RECT *out, const RECT *rect, DWORD flags)
{
    return lock(levelOf(iface), out, rect, flags);
}

static HRESULT WINAPI surfaceUnlock(IDirect3DSurface9 *iface) { return unlock(levelOf(iface)); }

static D3DRESOURCETYPE WINAPI textureType(IDirect3DTexture9 *) { return D3DRTYPE_TEXTURE; }
static DWORD WINAPI textureLevels(IDirect3DTexture9 *) { return levels; }
static HRESULT WINAPI textureDesc(IDirect3DTexture9 *, UINT level, D3DSURFACE_DESC *out) { return describe(level, out); }

static HRESULT WINAPI textureSurface(IDirect3DTexture9 *, UINT level, IDirect3DSurface9 **out)
{
    *out = NULL;
    if (level >= levels) {
        misused = TRUE;
        return D3DERR_INVALIDCALL;
    }
    const HRESULT hr = step(GetLevel, level);
    if (FAILED(hr)) return hr;
    ++images[level].references;
    *out = &images[level].iface;
    return hr;
}

static HRESULT WINAPI textureLock(IDirect3DTexture9 *, UINT level, D3DLOCKED_RECT *out, const RECT *rect, DWORD flags)
{
    return lock(level, out, rect, flags);
}

static HRESULT WINAPI textureUnlock(IDirect3DTexture9 *, UINT level) { return unlock(level); }

static const IDirect3DSurface9Vtbl surfaceMethods = {
    .AddRef = surfaceAddRef, .Release = surfaceRelease, .GetDesc = surfaceDesc, .LockRect = surfaceLock,
    .UnlockRect = surfaceUnlock
};
static const IDirect3DTexture9Vtbl textureMethods = {
    .GetType = textureType, .GetLevelCount = textureLevels, .GetLevelDesc = textureDesc,
    .GetSurfaceLevel = textureSurface, .LockRect = textureLock, .UnlockRect = textureUnlock
};

// The index in `images`, or an invalid one
static UINT cubeImage(D3DCUBEMAP_FACES face, UINT level)
{
    return (UINT)face < Faces && level < mips ? (UINT)face * mips + level : levels;
}

static D3DRESOURCETYPE WINAPI cubeType(IDirect3DCubeTexture9 *) { return D3DRTYPE_CUBETEXTURE; }
static DWORD WINAPI cubeLevels(IDirect3DCubeTexture9 *) { return mips; }

static HRESULT WINAPI cubeDesc(IDirect3DCubeTexture9 *, UINT level, D3DSURFACE_DESC *out)
{
    return describe(cubeImage(D3DCUBEMAP_FACE_POSITIVE_X, level), out);
}

static HRESULT WINAPI cubeSurface(IDirect3DCubeTexture9 *, D3DCUBEMAP_FACES face, UINT level, IDirect3DSurface9 **out)
{
    return textureSurface(&texture, cubeImage(face, level), out);
}

static HRESULT WINAPI cubeLock(IDirect3DCubeTexture9 *, D3DCUBEMAP_FACES face, UINT level, D3DLOCKED_RECT *out,
                               const RECT *rect, DWORD flags)
{
    return lock(cubeImage(face, level), out, rect, flags);
}

static HRESULT WINAPI cubeUnlock(IDirect3DCubeTexture9 *, D3DCUBEMAP_FACES face, UINT level)
{
    return unlock(cubeImage(face, level));
}

static HRESULT WINAPI volumeTextureDesc(IDirect3DVolumeTexture9 *, UINT level, D3DVOLUME_DESC *out)
{
    if (level >= volumeLevels) {
        misused = TRUE;
        return D3DERR_INVALIDCALL;
    }
    const HRESULT hr = step(GetDesc, level);
    if (FAILED(hr)) return hr;
    out->Format = (D3DFORMAT)volumes[level].format->format;
    out->Type = D3DRTYPE_VOLUME;
    out->Usage = 0;
    out->Pool = D3DPOOL_MANAGED;
    out->Width = (UINT)volumes[level].width;
    out->Height = (UINT)volumes[level].height;
    out->Depth = (UINT)volumes[level].depth;
    return hr;
}

// Only whole levels can be locked.
static HRESULT WINAPI volumeTextureLock(IDirect3DVolumeTexture9 *, UINT level, D3DLOCKED_BOX *out, const D3DBOX *box,
                                        DWORD flags)
{
    out->pBits = NULL;
    out->RowPitch = out->SlicePitch = 0;
    if (level >= volumeLevels || volumes[level].locked || !(flags & D3DLOCK_READONLY) ||
        (box && (box->Left || box->Top || box->Front || box->Right != (UINT)volumes[level].width ||
                 box->Bottom != (UINT)volumes[level].height || box->Back != (UINT)volumes[level].depth))) {
        misused = TRUE;
        return D3DERR_INVALIDCALL;
    }
    const HRESULT hr = step(Lock, level);
    if (FAILED(hr)) return hr;
    volumes[level].locked = TRUE;
    out->RowPitch = volumes[level].rowPitch;
    out->SlicePitch = volumes[level].slicePitch;
    out->pBits = volumes[level].bytes + Margin;
    return hr;
}

static HRESULT WINAPI volumeTextureUnlock(IDirect3DVolumeTexture9 *, UINT level)
{
    if (level >= volumeLevels || !volumes[level].locked) {
        misused = TRUE;
        return D3DERR_INVALIDCALL;
    }
    volumes[level].locked = FALSE;
    return step(Unlock, level);
}

static HRESULT WINAPI volumeTextureLevel(IDirect3DVolumeTexture9 *, UINT level, IDirect3DVolume9 **out)
{
    *out = NULL;
    if (level >= volumeLevels) {
        misused = TRUE;
        return D3DERR_INVALIDCALL;
    }
    const HRESULT hr = step(GetLevel, level);
    if (FAILED(hr)) return hr;
    ++volumes[level].references;
    *out = &volumes[level].iface;
    return hr;
}

static D3DRESOURCETYPE WINAPI volumeTextureType(IDirect3DVolumeTexture9 *) { return D3DRTYPE_VOLUMETEXTURE; }
static DWORD WINAPI volumeTextureLevels(IDirect3DVolumeTexture9 *) { return volumeLevels; }

static UINT volumeOf(IDirect3DVolume9 *iface) { return (UINT)((struct Volume *)iface - volumes); }
static ULONG WINAPI volumeAddRef(IDirect3DVolume9 *iface) { return (ULONG)++volumes[volumeOf(iface)].references; }

static ULONG WINAPI volumeRelease(IDirect3DVolume9 *iface)
{
    struct Volume *const v = &volumes[volumeOf(iface)];
    if (v->references <= 1 || v->locked) misused = TRUE;
    return (ULONG)--v->references;
}

static HRESULT WINAPI volumeDesc(IDirect3DVolume9 *iface, D3DVOLUME_DESC *out)
{
    return volumeTextureDesc(&volumeTexture, volumeOf(iface), out);
}

static HRESULT WINAPI volumeLock(IDirect3DVolume9 *iface, D3DLOCKED_BOX *out, const D3DBOX *box, DWORD flags)
{
    return volumeTextureLock(&volumeTexture, volumeOf(iface), out, box, flags);
}

static HRESULT WINAPI volumeUnlock(IDirect3DVolume9 *iface)
{
    return volumeTextureUnlock(&volumeTexture, volumeOf(iface));
}

static const IDirect3DCubeTexture9Vtbl cubeMethods = {
    .GetType = cubeType, .GetLevelCount = cubeLevels, .GetLevelDesc = cubeDesc, .GetCubeMapSurface = cubeSurface,
    .LockRect = cubeLock, .UnlockRect = cubeUnlock
};
static const IDirect3DVolume9Vtbl volumeMethods = {
    .AddRef = volumeAddRef, .Release = volumeRelease, .GetDesc = volumeDesc, .LockBox = volumeLock,
    .UnlockBox = volumeUnlock
};
static const IDirect3DVolumeTexture9Vtbl volumeTextureMethods = {
    .GetType = volumeTextureType, .GetLevelCount = volumeTextureLevels, .GetLevelDesc = volumeTextureDesc,
    .GetVolumeLevel = volumeTextureLevel, .LockBox = volumeTextureLock, .UnlockBox = volumeTextureUnlock
};

static LONG mip(LONG size, UINT level) { return size >> level ? size >> level : 1; }

// Arbitrary pixels in padded rows, which differ between levels and faces. Nothing fails yet.
static void setupFaces(const struct Format *format, LONG width, LONG height, UINT count, UINT faces)
{
    mips = count;
    levels = count * faces;
    volumeLevels = 0;
    texture.lpVtbl = &textureMethods;
    cube.lpVtbl = &cubeMethods;
    for (UINT image = 0; image < levels; ++image) {
        struct Image *const s = &images[image];
        s->iface.lpVtbl = &surfaceMethods;
        s->format = format;
        s->width = mip(width, image % count);
        s->height = mip(height, image % count);
        s->pitch = (s->width + format->block - 1) / format->block * format->unit + Padding;
        s->origin = Margin;
        s->references = 1;
        s->locked = FALSE;
        for (UINT i = 0; i < ImageBytes; ++i) s->bytes[i] = (BYTE)(i * 37 + image * 89 + 11);
    }
    failing = Never;
    failingLevel = failures = 0;
    heapRequests = heapFailing = 0;
    file.refused = file.shortens = file.open = misused = FALSE;
    file.capacity = FileBytes;
    file.opened = file.size = 0;
    file.error = ERROR_SUCCESS;
}

static void setup(const struct Format *format, LONG width, LONG height, UINT count)
{
    setupFaces(format, width, height, count, 1);
}

// The same for a volume texture, with padded slices as well
static void setupVolume(const struct Format *format, LONG width, LONG height, LONG depth, UINT count)
{
    setup(format, 1, 1, 0);
    volumeLevels = count;
    volumeTexture.lpVtbl = &volumeTextureMethods;
    for (UINT level = 0; level < count; ++level) {
        struct Volume *const v = &volumes[level];
        v->iface.lpVtbl = &volumeMethods;
        v->format = format;
        v->width = mip(width, level);
        v->height = mip(height, level);
        v->depth = mip(depth, level);
        v->rowPitch = (v->width + format->block - 1) / format->block * format->unit + Padding;
        v->slicePitch = (v->height + format->block - 1) / format->block * v->rowPitch + Padding + 8;
        v->references = 1;
        v->locked = FALSE;
        for (UINT i = 0; i < ImageBytes; ++i) v->bytes[i] = (BYTE)(i * 37 + level * 89 + 11);
    }
}

// Store the rows of the first image from the bottom up.
static void flip(void)
{
    images[0].origin += (images[0].height - 1) * images[0].pitch;
    images[0].pitch = -images[0].pitch;
}

// Nothing is left open, locked, referenced or allocated.
static BOOL settled(void)
{
    for (UINT level = 0; level < volumeLevels; ++level)
        if (volumes[level].locked || volumes[level].references != 1) return FALSE;
    for (UINT level = 0; level < levels; ++level)
        if (images[level].locked || images[level].references != 1) return FALSE;
    return !misused && !file.open && !heapLive;
}

static HRESULT saveSurface(D3DXIMAGE_FILEFORMAT type, const RECT *rect)
{
    return D3DXSaveSurfaceToFileA(path, type, &images[0].iface, NULL, rect);
}

static HRESULT saveTexture(D3DXIMAGE_FILEFORMAT type)
{
    return D3DXSaveTextureToFileA(path, type, (IDirect3DBaseTexture9 *)&texture, NULL);
}

// --- DDS --------------------------------------------------------------------------------

enum { DdsData = 128 };

enum { CubeCaps = 0xfe00, VolumeCaps = 0x200000 }; // a cube with all of its faces

// `depth` is 0 unless it is a volume.
static int ddsHeader(const struct Format *f, LONG width, LONG height, LONG depth, UINT count, DWORD caps2)
{
    CHECK(file.size >= DdsData && word(0) == 0x20534444 && word(4) == 124 && word(76) == 32);
    const DWORD flags = word(8), caps = word(108);
    CHECK((flags & 0x1007) == 0x1007); // caps, height, width and pixel format
    CHECK(word(12) == (DWORD)height && word(16) == (DWORD)width);
    // The pitch or size is optional, but not wrong.
    const DWORD row = (DWORD)((width + f->block - 1) / f->block * f->unit);
    const DWORD rows = (DWORD)((height + f->block - 1) / f->block);
    if (flags & 0x8) CHECK(word(20) == row);
    if (flags & 0x80000) CHECK(word(20) == row * rows || (depth && word(20) == row * rows * (DWORD)depth));
    CHECK((caps & 0x1000) && word(112) == caps2);
    if (caps2) CHECK(caps & 0x8); // complex
    CHECK(!(flags & 0x800000) == !depth);
    if (depth) CHECK(word(24) == (DWORD)depth);
    if (count > 1) CHECK((flags & 0x20000) && word(28) == count && (caps & 0x400008) == 0x400008);
    else CHECK(word(28) <= 1);
    CHECK((word(80) & 0x45) == f->flags);
    if (f->code) CHECK(word(84) == f->code);
    else CHECK(word(88) == f->bits && word(92) == f->red && word(96) == f->green && word(100) == f->blue &&
               word(104) == f->alpha);
    return 0;
}

// The file has the packed rows of `r` at `*at`, which is moved past them.
static BOOL packed(const struct Image *s, const RECT *r, UINT *at)
{
    const LONG block = s->format->block, unit = s->format->unit;
    for (LONG y = r->top / block; y < (r->bottom + block - 1) / block; ++y)
        for (LONG x = r->left / block * unit; x < (r->right + block - 1) / block * unit; ++x, ++*at)
            if (*at >= file.size || file.bytes[*at] != s->bytes[s->origin + y * s->pitch + x]) return FALSE;
    return TRUE;
}

// The same for all slices of `v`
static BOOL packedVolume(const struct Volume *v, UINT *at)
{
    const LONG block = v->format->block, row = (v->width + block - 1) / block * v->format->unit;
    for (LONG z = 0; z < v->depth; ++z)
        for (LONG y = 0; y < (v->height + block - 1) / block; ++y)
            for (LONG x = 0; x < row; ++x, ++*at)
                if (*at >= file.size ||
                    file.bytes[*at] != v->bytes[Margin + z * v->slicePitch + y * v->rowPitch + x]) return FALSE;
    return TRUE;
}

static int testDdsSurfaces(void)
{
    static const RECT whole = {0, 0, 10, 8}, pixels = {1, 2, 4, 7}, blocks = {4, 4, 8, 8};
    for (UINT i = 0; i < COUNT(formats); ++i)
        for (UINT crops = 0; crops < 2; ++crops) {
            const RECT *const r = !crops ? &whole : formats[i].block > 1 ? &blocks : &pixels;
            UINT at = DdsData;
            setup(&formats[i], 10, 8, 1);
            CHECK(saveSurface(D3DXIFF_DDS, crops ? r : NULL) == D3D_OK && settled() && file.opened == 1);
            RUN(ddsHeader(&formats[i], r->right - r->left, r->bottom - r->top, 0, 1, 0));
            CHECK(packed(&images[0], r, &at) && at == file.size);
        }
    return 0;
}

static int testDdsTextures(void)
{
    // The last levels of the second are smaller than a block.
    static const struct { LONG width, height; UINT levels; } sizes[] = {{5, 3, 3}, {12, 8, 4}, {12, 8, 2}, {8, 8, 1}};
    for (UINT i = 0; i < COUNT(formats); ++i)
        for (UINT j = formats[i].block > 1; j < COUNT(sizes); ++j) {
            UINT at = DdsData;
            setup(&formats[i], sizes[j].width, sizes[j].height, sizes[j].levels);
            CHECK(saveTexture(D3DXIFF_DDS) == D3D_OK && settled() && file.opened == 1);
            RUN(ddsHeader(&formats[i], sizes[j].width, sizes[j].height, 0, sizes[j].levels, 0));
            for (UINT level = 0; level < levels; ++level) {
                const RECT all = {0, 0, images[level].width, images[level].height};
                CHECK(packed(&images[level], &all, &at));
            }
            CHECK(at == file.size);
        }
    return 0;
}

static HRESULT saveCube(void)
{
    return D3DXSaveTextureToFileA(path, D3DXIFF_DDS, (IDirect3DBaseTexture9 *)&cube, NULL);
}

static HRESULT saveVolume(void)
{
    return D3DXSaveTextureToFileA(path, D3DXIFF_DDS, (IDirect3DBaseTexture9 *)&volumeTexture, NULL);
}

// All levels of a face precede the next face, in the order of D3DCUBEMAP_FACES.
static int testDdsCubes(void)
{
    static const UINT sources[] = {0, 7}; // A8R8G8B8 and DXT1
    for (UINT i = 0; i < COUNT(sources); ++i)
        for (UINT count = 1; count <= 3; count += 2) {
            const struct Format *const format = &formats[sources[i]];
            UINT at = DdsData;
            setupFaces(format, 8, 8, count, Faces);
            CHECK(saveCube() == D3D_OK && settled() && file.opened == 1);
            RUN(ddsHeader(format, 8, 8, 0, count, CubeCaps));
            for (UINT image = 0; image < levels; ++image) {
                const RECT all = {0, 0, images[image].width, images[image].height};
                CHECK(packed(&images[image], &all, &at));
            }
            CHECK(at == file.size);
        }
    return 0;
}

static int testDdsVolumes(void)
{
    static const struct { UINT format; LONG width, height; } cases[] = {{0, 5, 3}, {7, 8, 8}}; // as above
    for (UINT i = 0; i < COUNT(cases); ++i)
        for (UINT count = 1; count <= 3; count += 2) {
            const struct Format *const format = &formats[cases[i].format];
            UINT at = DdsData;
            setupVolume(format, cases[i].width, cases[i].height, 4, count);
            CHECK(saveVolume() == D3D_OK && settled() && file.opened == 1);
            RUN(ddsHeader(format, cases[i].width, cases[i].height, 4, count, VolumeCaps));
            for (UINT level = 0; level < count; ++level) CHECK(packedVolume(&volumes[level], &at));
            CHECK(at == file.size);
        }
    return 0;
}

// --- BMP --------------------------------------------------------------------------------

// Either depth and direction will do, if the header says so. The image has blue, green and red bytes.
static int bmpHolds(const struct Image *s, const RECT *r)
{
    CHECK(file.size >= 54 && file.bytes[0] == 'B' && file.bytes[1] == 'M' && word(2) == file.size);
    const LONG width = r->right - r->left, height = r->bottom - r->top, stored = (LONG)word(22);
    const DWORD data = word(10), header = word(14), bits = word(28) & 0xffff, compression = word(30);
    CHECK(header >= 40 && header <= 124 && (word(26) & 0xffff) == 1);
    CHECK(word(18) == (DWORD)width && (stored == height || stored == -height));
    CHECK((bits == 24 || bits == 32) && (compression == BI_RGB || (bits == 32 && compression == BI_BITFIELDS)));
    if (compression == BI_BITFIELDS)
        CHECK(file.size >= 66 && word(54) == 0xff0000 && word(58) == 0xff00 && word(62) == 0xff);
    const UINT unit = bits / 8, row = (UINT)width * unit, stride = (row + 3) & ~3u, size = stride * (UINT)height;
    CHECK(data >= 14 + header && data <= file.size && file.size - data == size);
    CHECK(word(34) == size || (!word(34) && compression == BI_RGB));
    for (LONG y = 0; y < height; ++y) {
        const BYTE *const out = file.bytes + data + (UINT)(stored < 0 ? y : height - 1 - y) * stride;
        const BYTE *const in = s->bytes + s->origin + (r->top + y) * s->pitch + r->left * s->format->unit;
        for (LONG x = 0; x < width; ++x)
            for (LONG j = 0; j < 3; ++j) CHECK(out[x * (LONG)unit + j] == in[x * s->format->unit + j]);
        for (UINT x = row; x < stride; ++x) CHECK(!out[x]);
    }
    return 0;
}

static int testBmp(void)
{
    static const UINT sources[] = {0, 1, 3}; // A8R8G8B8, X8R8G8B8 and R8G8B8
    static const RECT whole = {0, 0, 5, 4}, part = {1, 1, 4, 3};
    for (UINT i = 0; i < COUNT(sources); ++i) {
        const struct Format *const format = &formats[sources[i]];
        setup(format, 5, 4, 1);
        CHECK(saveSurface(D3DXIFF_BMP, NULL) == D3D_OK && settled());
        RUN(bmpHolds(&images[0], &whole));
        setup(format, 5, 4, 1);
        CHECK(saveSurface(D3DXIFF_BMP, &part) == D3D_OK && settled());
        RUN(bmpHolds(&images[0], &part));
        // Only the first level fits in the file.
        setup(format, 5, 4, 3);
        CHECK(saveTexture(D3DXIFF_BMP) == D3D_OK && settled());
        RUN(bmpHolds(&images[0], &whole));
    }
    return 0;
}

// The exact file of a format whose texels are kept, as in Wine 9. A DIB has no file header.
static int rawBmpHolds(const struct Image *s, const RECT *r, BOOL dib)
{
    const BOOL masks = s->format->format == D3DFMT_R5G6B5;
    const LONG width = r->right - r->left, height = r->bottom - r->top;
    const UINT start = dib ? 0 : 14, data = start + (masks ? 52 : 40);
    const UINT row = (UINT)(width * s->format->unit), stride = (row + 3) & ~3u;
    CHECK(file.size == data + stride * (UINT)height);
    if (!dib) CHECK(file.bytes[0] == 'B' && file.bytes[1] == 'M' && word(2) == file.size && word(10) == data);
    CHECK(word(start) == 40 && word(start + 4) == (DWORD)width && word(start + 8) == (DWORD)height);
    CHECK(word(start + 12) == (1 | s->format->bits << 16)); // planes and bits
    CHECK(word(start + 16) == (masks ? BI_BITFIELDS : BI_RGB) && word(start + 20) == stride * (UINT)height);
    if (masks) CHECK(word(start + 40) == 0xf800 && word(start + 44) == 0x7e0 && word(start + 48) == 0x1f);
    for (LONG y = 0; y < height; ++y) {
        const BYTE *const out = file.bytes + data + (UINT)(height - 1 - y) * stride;
        const BYTE *const in = s->bytes + s->origin + (r->top + y) * s->pitch + r->left * s->format->unit;
        for (UINT x = 0; x < stride; ++x) CHECK(out[x] == (x < row ? in[x] : 0));
    }
    return 0;
}

static int testRawBmp(void)
{
    static const UINT sources[] = {1, 4}; // X8R8G8B8 and R5G6B5
    static const RECT whole = {0, 0, 5, 4}, part = {1, 1, 4, 3}; // odd widths, so that R5G6B5 is padded
    for (UINT i = 0; i < COUNT(sources); ++i)
        for (UINT variant = 0; variant < 8; ++variant) {
            const RECT *const r = variant & 1 ? &part : &whole;
            const BOOL dib = (variant & 2) != 0;
            setup(&formats[sources[i]], 5, 4, 1);
            if (variant & 4) flip();
            CHECK(saveSurface(dib ? D3DXIFF_DIB : D3DXIFF_BMP, r) == D3D_OK && settled());
            RUN(rawBmpHolds(&images[0], r, dib));
        }
    return 0;
}

// PNG has RGBA with opaque alpha for R5G6B5, as in Wine 9. The rows are stored, from byte 60.
static int testPngAlpha(void)
{
    setup(&formats[4], 5, 4, 1);
    CHECK(saveSurface(D3DXIFF_PNG, NULL) == D3D_OK && settled());
    CHECK(file.size == 47 + 4 * (1 + 5 * 4) + 17 + 28 && file.bytes[24] == 8 && file.bytes[25] == 6);
    for (UINT y = 0; y < 4; ++y)
        for (UINT x = 0; x < 5; ++x) CHECK(file.bytes[60 + y * 21 + 1 + x * 4 + 3] == 255);
    return 0;
}

static int testNegativePitch(void)
{
    static const RECT whole = {0, 0, 5, 4}, part = {1, 1, 4, 3};
    for (UINT crops = 0; crops < 2; ++crops) {
        const RECT *const r = crops ? &part : &whole;
        UINT at = DdsData;
        setup(&formats[0], 5, 4, 1);
        flip();
        CHECK(saveSurface(D3DXIFF_DDS, crops ? r : NULL) == D3D_OK && settled());
        RUN(ddsHeader(&formats[0], r->right - r->left, r->bottom - r->top, 0, 1, 0));
        CHECK(packed(&images[0], r, &at) && at == file.size);
        setup(&formats[0], 5, 4, 1);
        flip();
        CHECK(saveSurface(D3DXIFF_BMP, crops ? r : NULL) == D3D_OK && settled());
        RUN(bmpHolds(&images[0], r));
    }
    return 0;
}

// --- failures ---------------------------------------------------------------------------

static const D3DXIMAGE_FILEFORMAT types[] = {D3DXIFF_DDS, D3DXIFF_BMP};

// An existing file must survive these.
static BOOL invalid(HRESULT hr) { return hr == D3DERR_INVALIDCALL && settled() && !file.opened; }

static int testInvalid(void)
{
    static const RECT bad[] = {{-1, 0, 2, 2}, {0, -1, 2, 2}, {3, 0, 1, 2}, {0, 3, 2, 1}, {0, 0, 6, 4}, {0, 0, 5, 5}};
    const D3DXIMAGE_FILEFORMAT unknown = (D3DXIMAGE_FILEFORMAT)0x7fffffff;
    IDirect3DBaseTexture9 *const base = (IDirect3DBaseTexture9 *)&texture;
    setup(&formats[0], 5, 4, 1);
    for (UINT i = 0; i < COUNT(types); ++i) {
        CHECK(invalid(D3DXSaveSurfaceToFileA(NULL, types[i], &images[0].iface, NULL, NULL)));
        CHECK(invalid(D3DXSaveSurfaceToFileA(path, types[i], NULL, NULL, NULL)));
        CHECK(invalid(D3DXSaveTextureToFileA(NULL, types[i], base, NULL)));
        CHECK(invalid(D3DXSaveTextureToFileA(path, types[i], NULL, NULL)));
        for (UINT j = 0; j < COUNT(bad); ++j) CHECK(invalid(saveSurface(types[i], &bad[j])));
    }
    CHECK(invalid(saveSurface(unknown, NULL)));
    CHECK(invalid(saveTexture(unknown)));
    return 0;
}

// As in Wine 9, which has neither these formats nor palettes
static int testUnsupported(void)
{
    static const D3DXIMAGE_FILEFORMAT missing[] = {D3DXIFF_TGA, D3DXIFF_PPM};
    static const PALETTEENTRY palette[256] = {0};
    setup(&formats[0], 5, 4, 1);
    for (UINT i = 0; i < COUNT(missing); ++i) {
        CHECK(saveSurface(missing[i], NULL) == E_NOTIMPL && settled() && !file.opened);
        CHECK(saveTexture(missing[i]) == E_NOTIMPL && settled() && !file.opened);
    }
    for (UINT i = 0; i < COUNT(types); ++i) {
        CHECK(invalid(D3DXSaveSurfaceToFileA(path, types[i], &images[0].iface, palette, NULL)));
        CHECK(invalid(D3DXSaveTextureToFileA(path, types[i], (IDirect3DBaseTexture9 *)&texture, palette)));
    }
    return 0;
}

// Let each method fail for each image of a cube or level of a volume texture.
static int testNestedFailures(void)
{
    for (UINT solid = 0; solid < 2; ++solid)
        for (UINT image = 0; image < (solid ? 2u : 2u * Faces); ++image)
            for (UINT s = GetDesc; s < Steps; ++s) {
                if (solid) setupVolume(&formats[0], 5, 3, 4, 2);
                else setupFaces(&formats[0], 4, 4, 2, Faces);
                failing = (enum Step)s;
                failingLevel = image;
                const HRESULT hr = solid ? saveVolume() : saveCube();
                CHECK(settled() && (hr == FAILURE || (hr == D3D_OK && (!failures || s == Unlock))));
                if (s == Lock) CHECK(failures);
            }
    return 0;
}

static HRESULT saveEither(BOOL whole, D3DXIMAGE_FILEFORMAT type)
{
    return whole ? saveTexture(type) : saveSurface(type, NULL);
}

static int testMethodFailures(void)
{
    for (UINT i = 0; i < COUNT(types); ++i)
        for (UINT whole = 0; whole < 2; ++whole)
            for (UINT level = 0; level < (whole ? 3u : 1u); ++level)
                for (UINT s = GetDesc; s < Steps; ++s) {
                    setup(&formats[0], 5, 4, whole ? 3 : 1);
                    failing = (enum Step)s;
                    failingLevel = level;
                    const HRESULT hr = saveEither((BOOL)whole, types[i]);
                    // Not all methods are needed, and the pixels were already read when unlocking fails.
                    CHECK(settled() && (hr == FAILURE || (hr == D3D_OK && (!failures || s == Unlock))));
                    if (s == Lock && (!level || types[i] == D3DXIFF_DDS)) CHECK(failures);
                }
    return 0;
}

// Rows that overlap cannot be right.
static int testPitch(void)
{
    static const LONG pitches[] = {0, 5 * 4 - 1};
    for (UINT i = 0; i < COUNT(types); ++i)
        for (UINT whole = 0; whole < 2; ++whole)
            for (UINT j = 0; j < COUNT(pitches); ++j) {
                setup(&formats[0], 5, 4, 1);
                images[0].pitch = pitches[j];
                CHECK(FAILED(saveEither((BOOL)whole, types[i])) && settled());
            }
    return 0;
}

static int testFileFailures(void)
{
    for (UINT i = 0; i < COUNT(types); ++i)
        for (UINT whole = 0; whole < 2; ++whole) {
            setup(&formats[0], 5, 4, 1);
            file.refused = TRUE;
            CHECK(saveEither((BOOL)whole, types[i]) == HRESULT_FROM_WIN32(ERROR_ACCESS_DENIED));
            CHECK(settled() && file.opened == 1);

            setup(&formats[0], 5, 4, 1);
            CHECK(saveEither((BOOL)whole, types[i]) == D3D_OK && settled() && file.size > 60);
            // Nothing fits, a part does, or all but the last byte
            const UINT capacities[] = {0, 60, file.size - 1};
            for (UINT j = 0; j < COUNT(capacities); ++j) {
                setup(&formats[0], 5, 4, 1);
                file.capacity = capacities[j];
                CHECK(saveEither((BOOL)whole, types[i]) == HRESULT_FROM_WIN32(ERROR_DISK_FULL) && settled());
                // Writing the rest fails, too, so that it does not matter whether that is tried.
                setup(&formats[0], 5, 4, 1);
                file.capacity = capacities[j];
                file.shortens = TRUE;
                CHECK(FAILED(saveEither((BOOL)whole, types[i])) && settled());
            }
        }
    return 0;
}

// Let each allocation in turn fail, until there are no more. There may be none.
static int testExhaustion(void)
{
    enum { Most = 32 };
    for (UINT i = 0; i < COUNT(types); ++i)
        for (UINT whole = 0; whole < 2; ++whole) {
            UINT request = 1;
            for (; request <= Most; ++request) {
                setup(&formats[0], 5, 4, whole ? 3 : 1);
                heapFailing = request;
                const HRESULT hr = saveEither((BOOL)whole, types[i]);
                CHECK(settled());
                if (heapRequests < request) {
                    CHECK(hr == D3D_OK);
                    break;
                }
                CHECK(hr == E_OUTOFMEMORY);
            }
            CHECK(request <= Most);
        }
    return 0;
}

static int testAll(void)
{
    RUN(testDdsSurfaces());
    RUN(testDdsTextures());
    RUN(testDdsCubes());
    RUN(testDdsVolumes());
    RUN(testBmp());
    RUN(testRawBmp());
    RUN(testPngAlpha());
    RUN(testNegativePitch());
    RUN(testInvalid());
    RUN(testUnsupported());
    RUN(testNestedFailures());
    RUN(testMethodFailures());
    RUN(testPitch());
    RUN(testFileFailures());
    RUN(testExhaustion());
    return 0;
}

int testSave(void)
{
    nextAlloc = importHeapAlloc;
    nextFree = importHeapFree;
    importHeapAlloc = countedAlloc;
    importHeapFree = countedFree;
    const int line = testAll();
    importHeapAlloc = nextAlloc;
    importHeapFree = nextFree;
    return line;
}
