// D3DXGetShaderConstantTable and ID3DXConstantTable of d3dx9_34.dll. Constants.fs decodes the table; this
// file is the Win64 ABI, the object and the lookup of names. The setters are in constants-set.inc.
//
// References, for behavior only:
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/d3dxgetshaderconstanttable
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/id3dxconstanttable
//
// A table is one heap allocation: the object, its constants, and a copy of the CTAB comment without the
// FourCC, which is the contents of the buffer. Names and default values point into that copy, so that they
// live as long as the table. Nothing but the reference count changes after creation.
//
// A handle is the address of a struct Constant, or a string such as "lights[1].color". Both are accepted
// wherever a handle is.
//
// Limitations:
//   - The limitations of D3DXGetShaderInputSemantics in d3dx934.c on shader models and on the size of the
//     code apply here, too.
//   - If there are several tables, the first is used.
//   - D3DXERR_INVALIDDATA, instead of a guess: textures, strings and shaders as constants; samplers and
//     numbers in one struct; default values of samplers; more than 8192 constants, elements and members in
//     all; structs nested more than 16 deep; and offsets that are not multiples of 4, except for names.
//   - The version is reported as the table has it, and not compared with the shader's. Neither is the size of
//     a struct with that of its members.
//   - GetConstant has no members for an array of structs, only for its elements.
//   - GetConstantDesc describes one constant. If a name is in several register sets, it is the first one.
//   - A sampler that the shader does not use has no index.
#define COBJMACROS
#define CONST_VTABLE
#define WIN32_LEAN_AND_MEAN
#include <stddef.h>
#include <stdint.h>
#include <windows.h>
#include <d3dx9.h>

struct Constant {
    D3DXCONSTANT_DESC desc;
    struct Constant *children; // the elements if there are several, or else the members, or null
    uint32_t type, footprint;  // for Constants.fs
};
_Static_assert(sizeof(struct Constant) == 72 && offsetof(struct Constant, desc.Name) == 0 &&
               offsetof(struct Constant, desc.RegisterSet) == 8 && offsetof(struct Constant, desc.RegisterIndex) == 12 &&
               offsetof(struct Constant, desc.RegisterCount) == 16 && offsetof(struct Constant, desc.Class) == 20 &&
               offsetof(struct Constant, desc.Type) == 24 && offsetof(struct Constant, desc.Rows) == 28 &&
               offsetof(struct Constant, desc.Columns) == 32 && offsetof(struct Constant, desc.Elements) == 36 &&
               offsetof(struct Constant, desc.StructMembers) == 40 && offsetof(struct Constant, desc.Bytes) == 44 &&
               offsetof(struct Constant, desc.DefaultValue) == 48 && offsetof(struct Constant, children) == 56 &&
               offsetof(struct Constant, type) == 64 && offsetof(struct Constant, footprint) == 68,
               "Constants.fs nodes");
_Static_assert(D3DXRS_BOOL == 0 && D3DXRS_INT4 == 1 && D3DXRS_FLOAT4 == 2 && D3DXRS_SAMPLER == 3 &&
               D3DXPC_SCALAR == 0 && D3DXPC_VECTOR == 1 && D3DXPC_MATRIX_ROWS == 2 && D3DXPC_MATRIX_COLUMNS == 3 &&
               D3DXPC_OBJECT == 4 && D3DXPC_STRUCT == 5 && D3DXPT_VOID == 0 && D3DXPT_BOOL == 1 &&
               D3DXPT_INT == 2 && D3DXPT_FLOAT == 3 && D3DXPT_SAMPLER == 10 && D3DXPT_SAMPLERCUBE == 14,
               "Constants.fs values");

struct Table {
    ID3DXConstantTable iface; // first, so that a pointer to it is one to the Table
    D3DXCONSTANTTABLE_DESC desc;
    struct Constant *roots; // desc.Constants of them, followed by all others
    uint8_t *raw;
    size_t count; // of all constants
    DWORD size;   // of `raw`
    LONG references; // atomic
    struct Constant constants[];
};
_Static_assert(offsetof(struct Table, iface) == 0, "a table's interface");

enum { MaxNesting = 16 };

// Constants.fs initializes what follows `capacity`.
struct Build {
    const uint8_t *raw;
    int64_t size;
    struct Constant *nodes;
    int64_t capacity;
    int64_t count, lastNul, nesting;
    int64_t stack[MaxNesting][3];
};
_Static_assert(offsetof(struct Build, size) == 1 * 8 && offsetof(struct Build, nodes) == 2 * 8 &&
               offsetof(struct Build, capacity) == 3 * 8 && offsetof(struct Build, count) == 4 * 8 &&
               offsetof(struct Build, lastNul) == 5 * 8 && offsetof(struct Build, nesting) == 6 * 8 &&
               offsetof(struct Build, stack) == 7 * 8, "Constants.fs Build");

// Constants.fs
int64_t DxFindConstants(struct Build *, const DWORD *code);
int64_t DxCountConstants(struct Build *);
int64_t DxBuildConstants(struct Build *);
// Surfaces.fs
void DxCopyRows(void *target, int64_t targetPitch, const void *source, int64_t sourcePitch, int64_t rowBytes,
                int64_t rows);

// --- names --------------------------------------------------------------------------------

// Find the constant whose name `*text` starts with, and advance past it. The end, a dot or a bracket
// must follow.
static struct Constant *find_name(struct Constant *constants, UINT count, const char **text)
{
    const char *const start = *text;
    if (!*start || *start == '.' || *start == '[') return NULL;
    for (UINT i = 0; i < count; ++i) {
        const char *name = constants[i].desc.Name, *at = start;
        while (*name && *name == *at) {
            ++name;
            ++at;
        }
        if (*name || (*at && *at != '.' && *at != '[')) continue;
        *text = at;
        return &constants[i];
    }
    return NULL;
}

static struct Constant *find_member(struct Constant *parent, const char **text)
{
    if (parent->desc.Elements > 1) return NULL;
    return find_name(parent->children, parent->desc.StructMembers, text);
}

// What is not an array is its own only element.
static struct Constant *element(struct Constant *constant, UINT index)
{
    if (index >= constant->desc.Elements) return NULL;
    return constant->desc.Elements > 1 ? &constant->children[index] : constant;
}

// Find the element for the index in brackets that `*text` starts with, and advance past it.
static struct Constant *find_element(struct Constant *constant, const char **text)
{
    const char *at = *text + 1;
    UINT index = 0;
    if (*at < '0' || *at > '9') return NULL;
    for (; *at >= '0' && *at <= '9'; ++at) {
        index = index * 10 + (UINT)(*at - '0');
        if (index > UINT16_MAX) return NULL; // more than any array has
    }
    if (*at != ']') return NULL;
    *text = at + 1;
    return element(constant, index);
}

// Find a constant by its path from `parent`, or from the table if that is null.
static struct Constant *find_path(struct Table *table, struct Constant *parent, const char *text)
{
    struct Constant *constant = parent;
    if (!parent) constant = find_name(table->roots, table->desc.Constants, &text);
    else if (*text != '[') constant = find_member(parent, &text);
    while (constant) {
        if (*text == '[') constant = find_element(constant, &text);
        if (!constant || !*text) break;
        if (*text++ != '.') return NULL;
        constant = find_member(constant, &text);
    }
    return constant;
}

// The constant of a handle, or null if it is invalid
static struct Constant *resolve(struct Table *table, D3DXHANDLE handle)
{
    if (!handle) return NULL;
    const uintptr_t at = (uintptr_t)handle, first = (uintptr_t)table->roots;
    if (at >= first && at - first < table->count * sizeof(struct Constant))
        return (at - first) % sizeof(struct Constant) ? NULL : (struct Constant *)at;
    return find_path(table, NULL, handle);
}

static D3DXHANDLE handle_of(const struct Constant *constant) { return (D3DXHANDLE)constant; }

#include "constants-set.inc"

// --- IUnknown and ID3DXBuffer ----------------------------------------------------------------

static const GUID unknown_iid = {0x00000000, 0x0000, 0x0000, {0xc0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46}};
static const GUID buffer_iid = {0x8ba5fb08, 0x5195, 0x40e2, {0xac, 0x58, 0x0d, 0x98, 0x9c, 0x3a, 0x01, 0x02}};
// That of this version. Headers of later ones have another.
static const GUID table_iid = {0x9dca3190, 0x38b9, 0x4fc3, {0x92, 0xe3, 0x39, 0xc6, 0xdd, 0xfb, 0x35, 0x8b}};

// IsEqualGUID needs memcmp.
static BOOL same_iid(const GUID *a, const GUID *b)
{
    uint64_t left[2], right[2];
    __builtin_memcpy(left, a, sizeof left);
    __builtin_memcpy(right, b, sizeof right);
    return left[0] == right[0] && left[1] == right[1];
}

static ULONG WINAPI table_add_ref(ID3DXConstantTable *iface)
{
    struct Table *const table = (struct Table *)iface;
    return (ULONG)__atomic_add_fetch(&table->references, 1, __ATOMIC_RELAXED);
}

static ULONG WINAPI table_release(ID3DXConstantTable *iface)
{
    struct Table *const table = (struct Table *)iface;
    const LONG left = __atomic_sub_fetch(&table->references, 1, __ATOMIC_ACQ_REL);
    if (!left) HeapFree(GetProcessHeap(), 0, table);
    return (ULONG)left;
}

static HRESULT WINAPI table_query(ID3DXConstantTable *iface, REFIID iid, void **out)
{
    if (!out) return E_POINTER;
    *out = NULL;
    if (!iid) return E_POINTER;
    if (!same_iid(iid, &unknown_iid) && !same_iid(iid, &buffer_iid) && !same_iid(iid, &table_iid)) return E_NOINTERFACE;
    table_add_ref(iface);
    *out = iface;
    return S_OK;
}

static void *WINAPI table_pointer(ID3DXConstantTable *iface) { return ((struct Table *)iface)->raw; }
static DWORD WINAPI table_size(ID3DXConstantTable *iface) { return ((struct Table *)iface)->size; }

// --- reflection ---------------------------------------------------------------------------------

static HRESULT WINAPI table_desc(ID3DXConstantTable *iface, D3DXCONSTANTTABLE_DESC *desc)
{
    if (!desc) return D3DERR_INVALIDCALL;
    *desc = ((struct Table *)iface)->desc;
    return D3D_OK;
}

// `desc` and `count` may be null. `*count` is only written.
static HRESULT WINAPI table_constant_desc(ID3DXConstantTable *iface, D3DXHANDLE handle, D3DXCONSTANT_DESC *desc,
                                          UINT *count)
{
    const struct Constant *const constant = resolve((struct Table *)iface, handle);
    if (!constant) return D3DERR_INVALIDCALL;
    if (desc) *desc = constant->desc;
    if (count) *count = 1;
    return D3D_OK;
}

static UINT WINAPI table_sampler_index(ID3DXConstantTable *iface, D3DXHANDLE handle)
{
    const struct Constant *const constant = resolve((struct Table *)iface, handle);
    if (!constant || constant->desc.RegisterSet != D3DXRS_SAMPLER || !constant->desc.RegisterCount) return ~0u;
    return constant->desc.RegisterIndex;
}

// A constant of the table if `handle` is null, or else a member of a struct
static D3DXHANDLE WINAPI table_constant(ID3DXConstantTable *iface, D3DXHANDLE handle, UINT index)
{
    struct Table *const table = (struct Table *)iface;
    if (!handle) return index < table->desc.Constants ? handle_of(&table->roots[index]) : NULL;
    const struct Constant *const parent = resolve(table, handle);
    if (!parent || parent->desc.Elements > 1 || index >= parent->desc.StructMembers) return NULL;
    return handle_of(&parent->children[index]);
}

static D3DXHANDLE WINAPI table_constant_by_name(ID3DXConstantTable *iface, D3DXHANDLE handle, const char *name)
{
    struct Table *const table = (struct Table *)iface;
    struct Constant *const parent = resolve(table, handle);
    if (!name || (handle && !parent)) return NULL;
    return handle_of(find_path(table, parent, name));
}

static D3DXHANDLE WINAPI table_constant_element(ID3DXConstantTable *iface, D3DXHANDLE handle, UINT index)
{
    struct Constant *const constant = resolve((struct Table *)iface, handle);
    return constant ? handle_of(element(constant, index)) : NULL;
}

static const ID3DXConstantTableVtbl table_methods = {
    .QueryInterface = table_query, .AddRef = table_add_ref, .Release = table_release,
    .GetBufferPointer = table_pointer, .GetBufferSize = table_size,
    .GetDesc = table_desc, .GetConstantDesc = table_constant_desc, .GetSamplerIndex = table_sampler_index,
    .GetConstant = table_constant, .GetConstantByName = table_constant_by_name,
    .GetConstantElement = table_constant_element,
    CTAB_SETTERS
};
_Static_assert(sizeof table_methods == 27 * sizeof(void *), "ID3DXConstantTable has 27 methods");

// --- creation --------------------------------------------------------------------------------------

// `*out` is null after a failure. The caller owns the only reference.
HRESULT WINAPI D3DXGetShaderConstantTable(const DWORD *code, ID3DXConstantTable **out)
{
    if (out) *out = NULL;
    if (!code || !out) return D3DERR_INVALIDCALL;

    // An initializer would clear the stack with memset.
    struct Build build;
    if (!DxFindConstants(&build, code)) return D3DXERR_INVALIDDATA;
    const int64_t count = DxCountConstants(&build);
    if (count < 0) return D3DXERR_INVALIDDATA;

    // At most 8192 constants and 64 KiB, so that nothing overflows. The heap aligns to 16 bytes on Win64,
    // and so the copy is aligned too. A NUL after it terminates the names even if the application overwrites
    // the buffer.
    const size_t rawAt = (sizeof(struct Table) + (size_t)count * sizeof(struct Constant) + 15) & ~(size_t)15;
    struct Table *const table = HeapAlloc(GetProcessHeap(), 0, rawAt + (size_t)build.size + 1);
    if (!table) return E_OUTOFMEMORY;
    uint8_t *const raw = (uint8_t *)table + rawAt;
    DxCopyRows(raw, 0, build.raw, 0, build.size, 1);
    raw[build.size] = 0;

    build.raw = raw;
    build.nodes = table->constants;
    build.capacity = count;
    // This checks the copy again, as the application may have changed its data meanwhile.
    if (!DxBuildConstants(&build)) {
        HeapFree(GetProcessHeap(), 0, table);
        return D3DXERR_INVALIDDATA;
    }

    const DWORD *const header = (const DWORD *)raw; // D3DXSHADER_CONSTANTTABLE
    table->iface.lpVtbl = &table_methods;
    table->desc.Creator = header[1] ? (const char *)raw + header[1] : NULL;
    table->desc.Version = header[2];
    table->desc.Constants = header[3];
    table->roots = table->constants;
    table->raw = raw;
    table->count = (size_t)build.count;
    table->size = (DWORD)build.size;
    table->references = 1;
    *out = &table->iface;
    return D3D_OK;
}
