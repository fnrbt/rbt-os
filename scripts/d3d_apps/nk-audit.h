/* Logs the D3D9 inputs of Nuklear's backend, so that the stream issued on the
 * host can be compared with the one issued on Wine. Include once, after
 * nuklear-host.h and the Nuklear implementation, before nuklear_d3d9.h. Needs
 * COBJMACROS.
 *
 * Each command is logged before it is issued, then passed through unchanged:
 *     NKINPUT <name>[ <hex>]
 * The hex is the bytes of little-endian DWORDs in argument order, floats as
 * their bits, followed by any array contents. Pointers never appear: textures
 * and state blocks are numbered from 1 in creation order, with 0 for NULL
 * textures and for blocks that did not come from EndStateBlock.
 *
 * Only what the one-frame demo does is supported; anything else that could not
 * be logged exactly is fatal. */
#ifndef NK_AUDIT_H
#define NK_AUDIT_H

_Static_assert(sizeof(DWORD) == 4 && sizeof(float) == 4, "values are logged as DWORDs");
_Static_assert(sizeof(D3DMATRIX) == 64, "matrices are logged as 16 packed floats");
_Static_assert(sizeof(D3DRECT) == 16, "rectangles are logged as 4 packed LONGs");

static char audit_line[(size_t)2 << 20];
static size_t audit_size;

static IDirect3DTexture9 *audit_texture; /* The font atlas. */
static UINT audit_width, audit_height;
static D3DLOCKED_RECT audit_locked; /* pBits is NULL unless it is locked. */

static IDirect3DStateBlock9 *audit_blocks[8];
static DWORD audit_block_count;

static void AuditText(const char *text)
{
    for (; *text; ++text) {
        if (audit_size == sizeof audit_line)
            HostFail("audit line too long", E_OUTOFMEMORY);
        audit_line[audit_size++] = *text;
    }
}

static void AuditBytes(const void *data, size_t size)
{
    const unsigned char *bytes = (const unsigned char *)data;
    size_t i;

    if (size > (sizeof audit_line - audit_size) / 2)
        HostFail("audit line too long", E_OUTOFMEMORY);
    for (i = 0; i < size; ++i) {
        audit_line[audit_size++] = "0123456789abcdef"[bytes[i] >> 4];
        audit_line[audit_size++] = "0123456789abcdef"[bytes[i] & 15];
    }
}

static void AuditBegin(const char *name)
{
    audit_size = 0;
    AuditText("NKINPUT ");
    AuditText(name);
    AuditText(" ");
}

/* One write per line, so that Wine's own messages fall between lines. */
static void AuditEnd(void)
{
    if (audit_line[audit_size - 1] == ' ')
        --audit_size; /* No payload. */
    AuditText("\n");
    HostWrite(audit_line, audit_size);
}

static DWORD AuditFloat(float value)
{
    DWORD bits;
    memcpy(&bits, &value, sizeof bits);
    return bits;
}

#define AUDIT_WORDS(...) \
    AuditBytes((const DWORD[]){__VA_ARGS__}, sizeof((const DWORD[]){__VA_ARGS__}))

/* A whole line made of DWORDs. */
#define AUDIT(name, ...) \
    do { \
        AuditBegin(name); \
        AUDIT_WORDS(__VA_ARGS__); \
        AuditEnd(); \
    } while (0)

/* The wrappers below use the original COBJMACROS, which are redefined last. */

static HRESULT AuditSetFVF(IDirect3DDevice9 *d, DWORD fvf)
{
    AUDIT("SetFVF", fvf);
    return IDirect3DDevice9_SetFVF(d, fvf);
}

static HRESULT AuditSetTransform(IDirect3DDevice9 *d, D3DTRANSFORMSTATETYPE state,
                                 const D3DMATRIX *matrix)
{
    AuditBegin("SetTransform");
    AUDIT_WORDS(state);
    AuditBytes(matrix, sizeof *matrix);
    AuditEnd();
    return IDirect3DDevice9_SetTransform(d, state, matrix);
}

static HRESULT AuditSetViewport(IDirect3DDevice9 *d, const D3DVIEWPORT9 *v)
{
    AUDIT("SetViewport", v->X, v->Y, v->Width, v->Height, AuditFloat(v->MinZ),
          AuditFloat(v->MaxZ));
    return IDirect3DDevice9_SetViewport(d, v);
}

static HRESULT AuditSetRenderState(IDirect3DDevice9 *d, D3DRENDERSTATETYPE state, DWORD value)
{
    AUDIT("SetRenderState", state, value);
    return IDirect3DDevice9_SetRenderState(d, state, value);
}

static HRESULT AuditSetSamplerState(IDirect3DDevice9 *d, DWORD sampler,
                                    D3DSAMPLERSTATETYPE type, DWORD value)
{
    AUDIT("SetSamplerState", sampler, type, value);
    return IDirect3DDevice9_SetSamplerState(d, sampler, type, value);
}

static HRESULT AuditSetTextureStageState(IDirect3DDevice9 *d, DWORD stage,
                                         D3DTEXTURESTAGESTATETYPE type, DWORD value)
{
    AUDIT("SetTextureStageState", stage, type, value);
    return IDirect3DDevice9_SetTextureStageState(d, stage, type, value);
}

static HRESULT AuditSetScissorRect(IDirect3DDevice9 *d, const RECT *r)
{
    AUDIT("SetScissorRect", r->left, r->top, r->right, r->bottom);
    return IDirect3DDevice9_SetScissorRect(d, r);
}

static HRESULT AuditSetTexture(IDirect3DDevice9 *d, DWORD stage, IDirect3DBaseTexture9 *texture)
{
    if (texture && (void *)texture != (void *)audit_texture)
        HostFail("audit: SetTexture with an unknown texture", E_FAIL);
    AUDIT("SetTexture", stage, texture ? 1 : 0);
    return IDirect3DDevice9_SetTexture(d, stage, texture);
}

static HRESULT AuditBeginStateBlock(IDirect3DDevice9 *d)
{
    AuditBegin("BeginStateBlock");
    AuditEnd();
    return IDirect3DDevice9_BeginStateBlock(d);
}

static HRESULT AuditEndStateBlock(IDirect3DDevice9 *d, IDirect3DStateBlock9 **block)
{
    HRESULT result;

    AuditBegin("EndStateBlock");
    AuditEnd();
    result = IDirect3DDevice9_EndStateBlock(d, block);
    if (SUCCEEDED(result)) {
        if (audit_block_count == ARRAYSIZE(audit_blocks))
            HostFail("audit: too many state blocks", E_OUTOFMEMORY);
        audit_blocks[audit_block_count++] = *block;
    }
    return result;
}

static HRESULT AuditApply(IDirect3DStateBlock9 *block)
{
    /* Newest first, in case a released block's address was reused. */
    DWORD id = audit_block_count;
    while (id && audit_blocks[id - 1] != block)
        --id;
    AUDIT("Apply", id);
    return IDirect3DStateBlock9_Apply(block);
}

/* Logs type, min_vertex, vertex_count, count, index_format and stride, then the
 * indices, then the vertex_count vertices starting at min_vertex. */
static HRESULT AuditDrawIndexedPrimitiveUP(IDirect3DDevice9 *d, D3DPRIMITIVETYPE type,
                                           UINT min_vertex, UINT vertex_count, UINT count,
                                           const void *indices, D3DFORMAT index_format,
                                           const void *vertices, UINT stride)
{
    if (type != D3DPT_TRIANGLELIST || index_format != D3DFMT_INDEX16 || stride != 24)
        HostFail("audit: unsupported DrawIndexedPrimitiveUP layout", E_FAIL);
    AuditBegin("DrawIndexedPrimitiveUP");
    AUDIT_WORDS(type, min_vertex, vertex_count, count, index_format, stride);
    AuditBytes(indices, (size_t)count * 3 * sizeof(WORD));
    AuditBytes((const char *)vertices + (size_t)min_vertex * stride,
               (size_t)vertex_count * stride);
    AuditEnd();
    return IDirect3DDevice9_DrawIndexedPrimitiveUP(d, type, min_vertex, vertex_count, count,
                                                   indices, index_format, vertices, stride);
}

static HRESULT AuditClear(IDirect3DDevice9 *d, DWORD count, const D3DRECT *rects, DWORD flags,
                          D3DCOLOR color, float z, DWORD stencil)
{
    AuditBegin("Clear");
    AUDIT_WORDS(count, flags, color, AuditFloat(z), stencil);
    if (rects)
        AuditBytes(rects, (size_t)count * sizeof *rects);
    AuditEnd();
    return IDirect3DDevice9_Clear(d, count, rects, flags, color, z, stencil);
}

static HRESULT AuditCreateTexture(IDirect3DDevice9 *d, UINT width, UINT height, UINT levels,
                                  DWORD usage, D3DFORMAT format, D3DPOOL pool,
                                  IDirect3DTexture9 **texture, HANDLE *shared)
{
    HRESULT result;

    if (audit_texture || format != D3DFMT_A8R8G8B8 || shared)
        HostFail("audit: expected a single unshared A8R8G8B8 texture", E_FAIL);
    AUDIT("CreateTexture", width, height, levels, usage, format, pool);
    result = IDirect3DDevice9_CreateTexture(d, width, height, levels, usage, format, pool,
                                            texture, shared);
    if (SUCCEEDED(result)) {
        audit_texture = *texture;
        audit_width = width;
        audit_height = height;
    }
    return result;
}

static HRESULT AuditLockRect(IDirect3DTexture9 *texture, UINT level, D3DLOCKED_RECT *locked,
                             const RECT *rect, DWORD flags)
{
    HRESULT result;

    if (texture != audit_texture || level || rect)
        HostFail("audit: expected a lock of the whole font texture", E_FAIL);
    AUDIT("LockRect", level, flags);
    result = IDirect3DTexture9_LockRect(texture, level, locked, rect, flags);
    if (SUCCEEDED(result))
        audit_locked = *locked;
    return result;
}

/* First logs the finished texels as TextureRow lines: y, then width * 4 bytes. */
static HRESULT AuditUnlockRect(IDirect3DTexture9 *texture, UINT level)
{
    UINT y;

    if (texture != audit_texture || level || !audit_locked.pBits)
        HostFail("audit: UnlockRect without a logged lock", E_FAIL);
    for (y = 0; y < audit_height; ++y) {
        AuditBegin("TextureRow");
        AUDIT_WORDS(y);
        AuditBytes((const char *)audit_locked.pBits + (ptrdiff_t)y * audit_locked.Pitch,
                   (size_t)audit_width * 4);
        AuditEnd();
    }
    audit_locked.pBits = NULL;
    AUDIT("UnlockRect", level);
    return IDirect3DTexture9_UnlockRect(texture, level);
}

#undef AUDIT
#undef AUDIT_WORDS

#undef IDirect3DDevice9_SetFVF
#undef IDirect3DDevice9_SetTransform
#undef IDirect3DDevice9_SetViewport
#undef IDirect3DDevice9_SetRenderState
#undef IDirect3DDevice9_SetSamplerState
#undef IDirect3DDevice9_SetTextureStageState
#undef IDirect3DDevice9_SetScissorRect
#undef IDirect3DDevice9_SetTexture
#undef IDirect3DDevice9_BeginStateBlock
#undef IDirect3DDevice9_EndStateBlock
#undef IDirect3DStateBlock9_Apply
#undef IDirect3DDevice9_DrawIndexedPrimitiveUP
#undef IDirect3DDevice9_Clear
#undef IDirect3DDevice9_CreateTexture
#undef IDirect3DTexture9_LockRect
#undef IDirect3DTexture9_UnlockRect

#define IDirect3DDevice9_SetFVF AuditSetFVF
#define IDirect3DDevice9_SetTransform AuditSetTransform
#define IDirect3DDevice9_SetViewport AuditSetViewport
#define IDirect3DDevice9_SetRenderState AuditSetRenderState
#define IDirect3DDevice9_SetSamplerState AuditSetSamplerState
#define IDirect3DDevice9_SetTextureStageState AuditSetTextureStageState
#define IDirect3DDevice9_SetScissorRect AuditSetScissorRect
#define IDirect3DDevice9_SetTexture AuditSetTexture
#define IDirect3DDevice9_BeginStateBlock AuditBeginStateBlock
#define IDirect3DDevice9_EndStateBlock AuditEndStateBlock
#define IDirect3DStateBlock9_Apply AuditApply
#define IDirect3DDevice9_DrawIndexedPrimitiveUP AuditDrawIndexedPrimitiveUP
#define IDirect3DDevice9_Clear AuditClear
#define IDirect3DDevice9_CreateTexture AuditCreateTexture
#define IDirect3DTexture9_LockRect AuditLockRect
#define IDirect3DTexture9_UnlockRect AuditUnlockRect

#endif
