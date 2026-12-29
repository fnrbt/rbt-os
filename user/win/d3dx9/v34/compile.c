// D3DXCompileShader of d3dx9_34.dll. vkd3d-shader 2.2 (LGPL 2.1 or later), linked statically, compiles the
// HLSL; this file is the Win64 ABI, the include handler's adapter and the ownership of the results.
//
// References, for behavior only:
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/d3dxcompileshader
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/d3dxshader-flags
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/id3dxinclude
//   vkd3d_shader.h, the documentation of the compiler's interface.
//   Wine 9, as observed: errors in the source, a missing entry point and a failed include are E_FAIL, and an
//   unknown profile is E_NOTIMPL. Both buffers are null first, but the constant table is only written after
//   the compiler succeeds, and is null if it cannot be extracted then. The messages have no NUL at the end.
//
// Limitations:
//   - Only the vs and ps profiles of shader models 1 to 3, spelled vs_2_0 or vs.2.0. Others, among them those
//     of effects and texture shaders, are E_NOTIMPL. So is whatever vkd3d-shader does not implement.
//   - The limitations of D3DXGetShaderConstantTable in constants.c apply if a table is requested: that fails
//     for shader model 1 and the software profiles, and then there is no shader either.
//   - Of the flags, only DEBUG and the two for matrix packing matter; row major wins if both are set. Others
//     are ignored. In particular, ENABLE_BACKWARDS_COMPATIBILITY makes no difference, as the older syntax is
//     always accepted: double as float, half globals, overlapping packoffsets and assignments to uniforms.
//   - Without an include handler, any #include is an error. Files are never opened here.
//   - A null entry point is "main".
#define CONST_VTABLE
#define WIN32_LEAN_AND_MEAN
#include <limits.h>
#include <stddef.h>
#include <stdint.h>
#include <windows.h>
#include <d3dx9.h>

// The header assumes a DLL.
#include <vkd3d_types.h>
#undef VKD3D_IMPORT
#define VKD3D_IMPORT
#include <vkd3d_shader.h>

_Static_assert(sizeof(D3DXMACRO) == sizeof(struct vkd3d_shader_macro) &&
               offsetof(D3DXMACRO, Name) == offsetof(struct vkd3d_shader_macro, name) &&
               offsetof(D3DXMACRO, Definition) == offsetof(struct vkd3d_shader_macro, value),
               "macros are passed on as they are");
_Static_assert(sizeof(ID3DXIncludeVtbl) == 2 * sizeof(void *), "ID3DXInclude has two methods and no IUnknown");

// The scanner has int sizes and appends two NULs.
enum { MaxSource = INT_MAX - 2 };

// Surfaces.fs
void DxCopyRows(void *target, int64_t targetPitch, const void *source, int64_t sourcePitch, int64_t rowBytes,
                int64_t rows);

// Whether this is a vertex or pixel profile of shader models 1 to 3
static BOOL legacy_profile(const char *profile)
{
    static const char versions[][5] = {
        "1_2", "1_3", "1_4", "2_b", // only pixel shaders
        "1_0", "1_1", "2_0", "2_a", "2_sw", "3_0", "3_sw"
    };
    if ((profile[0] != 'v' && profile[0] != 'p') || profile[1] != 's') return FALSE;
    const char separator = profile[2];
    if (separator != '_' && separator != '.') return FALSE;
    for (size_t i = profile[0] == 'v' ? 4 : 0; i < sizeof versions / sizeof versions[0]; ++i) {
        const char *version = versions[i], *at = profile + 3;
        while (*version && *at == (*version == '_' ? separator : *version)) {
            ++version;
            ++at;
        }
        if (!*version && !*at) return TRUE;
    }
    return FALSE;
}

// `context` is the application's handler, or null. vkd3d-shader closes only what this opens successfully.
static int open_include(const char *name, bool local, const char *parent, void *context, struct vkd3d_shader_code *out)
{
    ID3DXInclude *const include = context;
    const void *data = NULL;
    UINT size = 0;
    if (!include) return VKD3D_ERROR;
    if (FAILED(include->lpVtbl->Open(include, local ? D3DXINC_LOCAL : D3DXINC_SYSTEM, name, parent, &data, &size)))
        return VKD3D_ERROR;
    if (size > MaxSource || (size && !data)) {
        include->lpVtbl->Close(include, data);
        return VKD3D_ERROR;
    }
    out->code = data;
    out->size = size;
    return VKD3D_OK;
}

static void close_include(const struct vkd3d_shader_code *code, void *context)
{
    ID3DXInclude *const include = context;
    include->lpVtbl->Close(include, code->code);
}

static HRESULT result_of(int result)
{
    if (result >= 0) return D3D_OK;
    switch (result) {
    case VKD3D_ERROR_OUT_OF_MEMORY: return E_OUTOFMEMORY;
    case VKD3D_ERROR_INVALID_ARGUMENT: // a profile that it does not know; the rest has been checked
    case VKD3D_ERROR_NOT_IMPLEMENTED: return E_NOTIMPL;
    default: return E_FAIL;
    }
}

// `*out` is null after a failure.
static HRESULT copy_to_buffer(const void *data, size_t size, ID3DXBuffer **out)
{
    if (size > UINT32_MAX) return E_OUTOFMEMORY;
    const HRESULT hr = D3DXCreateBuffer((DWORD)size, out);
    if (SUCCEEDED(hr)) DxCopyRows((*out)->lpVtbl->GetBufferPointer(*out), 0, data, 0, (int64_t)size, 1);
    return hr;
}

// `defines`, `include`, `entry` and the three outputs may be null. `*messages` may be set after success.
HRESULT WINAPI D3DXCompileShader(const char *source, UINT size, const D3DXMACRO *defines, ID3DXInclude *include,
                                 const char *entry, const char *profile, DWORD flags, ID3DXBuffer **shader,
                                 ID3DXBuffer **messages, ID3DXConstantTable **table)
{
    if (shader) *shader = NULL;
    if (messages) *messages = NULL;
    if (!source || size > MaxSource || !profile) return D3DERR_INVALIDCALL;
    if (!legacy_profile(profile)) return E_NOTIMPL;

    UINT macros = 0;
    BOOL undefined = FALSE;
    if (defines)
        for (; defines[macros].Name; ++macros) undefined |= !defines[macros].Definition;

    // vkd3d-shader 2.2 prints a null definition with %s, although its header allows it.
    D3DXMACRO *normalized = NULL;
    if (undefined) {
        normalized = HeapAlloc(GetProcessHeap(), 0, macros * sizeof *normalized);
        if (!normalized) return E_OUTOFMEMORY;
        for (UINT i = 0; i < macros; ++i) {
            normalized[i].Name = defines[i].Name;
            normalized[i].Definition = defines[i].Definition ? defines[i].Definition : "";
        }
    }

    // Column major is the default of HLSL.
    const struct vkd3d_shader_compile_option options[] = {
        {VKD3D_SHADER_COMPILE_OPTION_API_VERSION, VKD3D_SHADER_API_VERSION_2_2},
        {VKD3D_SHADER_COMPILE_OPTION_STRIP_DEBUG, !(flags & D3DXSHADER_DEBUG)},
        {VKD3D_SHADER_COMPILE_OPTION_PACK_MATRIX_ORDER,
         flags & D3DXSHADER_PACKMATRIX_ROWMAJOR ? VKD3D_SHADER_COMPILE_OPTION_PACK_MATRIX_ROW_MAJOR
                                                : VKD3D_SHADER_COMPILE_OPTION_PACK_MATRIX_COLUMN_MAJOR},
        {VKD3D_SHADER_COMPILE_OPTION_BACKWARD_COMPATIBILITY,
         VKD3D_SHADER_COMPILE_OPTION_DOUBLE_AS_FLOAT_ALIAS | VKD3D_SHADER_COMPILE_OPTION_BACKCOMPAT_ALLOW_HALF_GLOBALS |
         VKD3D_SHADER_COMPILE_OPTION_BACKCOMPAT_ALLOW_PACKOFFSET_OVERLAP}
    };
    // Both callbacks are always there, as vkd3d-shader would open files itself without them.
    const struct vkd3d_shader_preprocess_info preprocess = {
        .type = VKD3D_SHADER_STRUCTURE_TYPE_PREPROCESS_INFO,
        .macros = (const struct vkd3d_shader_macro *)(normalized ? normalized : defines),
        .macro_count = macros,
        .pfn_open_include = open_include,
        .pfn_close_include = close_include,
        .include_context = include
    };
    const struct vkd3d_shader_hlsl_source_info hlsl = {
        .type = VKD3D_SHADER_STRUCTURE_TYPE_HLSL_SOURCE_INFO,
        .next = &preprocess,
        .entry_point = entry,
        .profile = profile
    };
    const struct vkd3d_shader_compile_info info = {
        .type = VKD3D_SHADER_STRUCTURE_TYPE_COMPILE_INFO,
        .next = &hlsl,
        .source = {source, size},
        .source_type = VKD3D_SHADER_SOURCE_HLSL,
        .target_type = VKD3D_SHADER_TARGET_D3D_BYTECODE,
        .options = options,
        .option_count = sizeof options / sizeof options[0],
        .log_level = VKD3D_SHADER_LOG_INFO
    };

    struct vkd3d_shader_code code = {NULL, 0};
    char *text = NULL;
    const int result = vkd3d_shader_compile(&info, &code, &text);
    if (normalized) HeapFree(GetProcessHeap(), 0, normalized);
    HRESULT hr = result_of(result);

    if (messages && text && *text) {
        size_t length = 0;
        while (text[length]) ++length;
        const HRESULT copied = copy_to_buffer(text, length, messages);
        if (FAILED(copied)) hr = copied;
    }
    vkd3d_shader_free_messages(text);

    ID3DXBuffer *buffer = NULL;
    if (SUCCEEDED(hr) && shader) hr = copy_to_buffer(code.code, code.size, &buffer);
    if (SUCCEEDED(hr) && table) hr = D3DXGetShaderConstantTable(code.code, table); // null after a failure
    if (result >= 0) vkd3d_shader_free_shader_code(&code);
    if (FAILED(hr)) {
        if (buffer) buffer->lpVtbl->Release(buffer);
        return hr;
    }
    if (shader) *shader = buffer;
    return D3D_OK;
}
