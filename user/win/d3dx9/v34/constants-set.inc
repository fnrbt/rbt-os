// The setters of ID3DXConstantTable. Included after struct Constant, struct Table and resolve().
//
// A unit is one array element, or all of a constant that is no array. Only complete units are set, and
// arguments beyond the last unit are ignored. Arguments that do not fill one unit are D3DERR_INVALIDCALL.

enum CtabSetShape { CtabSetScalars, CtabSetVectors, CtabSetMatrices };

// The arguments of a setter
struct CtabSetSource {
    const void *data;        // with `pointers`, an array of pointers to matrices
    UINT count;              // of scalars, vectors or matrices
    enum CtabSetShape shape;
    D3DXPARAMETER_TYPE type; // D3DXPT_VOID stands for the declared types.
    BOOL pointers, transpose;
};

struct CtabSetTarget {
    IDirect3DDevice9 *device;
    BOOL pixel;
};

// Where a unit's numbers are. They may be unaligned.
struct CtabSetView {
    const BYTE *next;
    D3DXPARAMETER_TYPE type;       // as in CtabSetSource
    UINT rowStride, columnStride;  // in numbers. A row stride of 0 means packed rows, and then `next` advances.
};

struct CtabSetNumber {
    D3DXPARAMETER_TYPE type; // D3DXPT_BOOL, D3DXPT_INT or D3DXPT_FLOAT
    union {
        INT i; // also for D3DXPT_BOOL
        FLOAT f;
    };
};

_Static_assert(sizeof(BOOL) == 4 && sizeof(INT) == 4 && sizeof(FLOAT) == 4, "numbers have 4 bytes");
_Static_assert(sizeof(D3DXVECTOR4) == 16 && sizeof(D3DXMATRIX) == 64, "vectors and matrices are packed");

// --- numbers --------------------------------------------------------------------------

static struct CtabSetNumber ctab_set_load(const BYTE *from, D3DXPARAMETER_TYPE type)
{
    struct CtabSetNumber number = {.type = type};
    if (type == D3DXPT_FLOAT) __builtin_memcpy(&number.f, from, 4);
    else __builtin_memcpy(&number.i, from, 4);
    return number;
}

static BOOL ctab_set_bool(struct CtabSetNumber number)
{
    return number.type == D3DXPT_FLOAT ? number.f != 0.f : number.i != 0;
}

static INT ctab_set_int(struct CtabSetNumber number)
{
    if (number.type == D3DXPT_BOOL) return number.i != 0;
    if (number.type == D3DXPT_INT) return number.i;
    // The comparisons are false for a NaN.
    return number.f >= -2147483648.f && number.f < 2147483648.f ? (INT)number.f : INT32_MIN;
}

static FLOAT ctab_set_float(struct CtabSetNumber number)
{
    if (number.type == D3DXPT_BOOL) return number.i != 0 ? 1.f : 0.f;
    return number.type == D3DXPT_INT ? (FLOAT)number.i : number.f;
}

static struct CtabSetNumber ctab_set_convert(struct CtabSetNumber number, D3DXPARAMETER_TYPE type)
{
    struct CtabSetNumber result = {.type = type};
    if (type == D3DXPT_BOOL) result.i = ctab_set_bool(number);
    else if (type == D3DXPT_INT) result.i = ctab_set_int(number);
    else result.f = ctab_set_float(number);
    return result;
}

// --- device ---------------------------------------------------------------------------

static HRESULT ctab_set_target(const struct Table *table, IDirect3DDevice9 *device, struct CtabSetTarget *target)
{
    const DWORD kind = table->desc.Version >> 16;
    if (!device || (kind != 0xfffe && kind != 0xffff)) return D3DERR_INVALIDCALL;
    target->device = device;
    target->pixel = kind == 0xffff;
    return D3D_OK;
}

static HRESULT ctab_set_floats(const struct CtabSetTarget *target, UINT index, const FLOAT *data, UINT count)
{
    return target->pixel ? IDirect3DDevice9_SetPixelShaderConstantF(target->device, index, data, count)
                         : IDirect3DDevice9_SetVertexShaderConstantF(target->device, index, data, count);
}

static HRESULT ctab_set_ints(const struct CtabSetTarget *target, UINT index, const INT *data, UINT count)
{
    return target->pixel ? IDirect3DDevice9_SetPixelShaderConstantI(target->device, index, data, count)
                         : IDirect3DDevice9_SetVertexShaderConstantI(target->device, index, data, count);
}

static HRESULT ctab_set_bools(const struct CtabSetTarget *target, UINT index, const BOOL *data, UINT count)
{
    return target->pixel ? IDirect3DDevice9_SetPixelShaderConstantB(target->device, index, data, count)
                         : IDirect3DDevice9_SetVertexShaderConstantB(target->device, index, data, count);
}

// --- constants ------------------------------------------------------------------------

static UINT ctab_set_children(const struct Constant *constant)
{
    return constant->desc.Elements > 1 ? constant->desc.Elements : constant->desc.StructMembers;
}

// How many numbers the constant has, or 0 if any part of it cannot be set. Array elements share one type.
static uint64_t ctab_set_measure(const struct Constant *constant)
{
    const D3DXCONSTANT_DESC *const desc = &constant->desc;
    if (ctab_set_children(constant)) {
        if (!constant->children) return 0;
        if (desc->Elements > 1) return ctab_set_measure(&constant->children[0]) * desc->Elements;
        uint64_t numbers = 0;
        for (UINT i = 0; i < desc->StructMembers; ++i) {
            const uint64_t member = ctab_set_measure(&constant->children[i]);
            if (!member) return 0;
            numbers += member;
        }
        return numbers;
    }
    if (desc->Type != D3DXPT_BOOL && desc->Type != D3DXPT_INT && desc->Type != D3DXPT_FLOAT) return 0;
    if (desc->RegisterSet != D3DXRS_BOOL && desc->RegisterSet != D3DXRS_INT4 && desc->RegisterSet != D3DXRS_FLOAT4)
        return 0;
    if (desc->Rows < 1 || desc->Rows > 4 || desc->Columns < 1 || desc->Columns > 4) return 0;
    switch (desc->Class) {
    case D3DXPC_SCALAR:
        return desc->Rows == 1 && desc->Columns == 1 ? 1 : 0;
    case D3DXPC_VECTOR:
        return desc->Rows == 1 ? desc->Columns : 0;
    case D3DXPC_MATRIX_ROWS:
    case D3DXPC_MATRIX_COLUMNS:
        return desc->Rows * desc->Columns;
    default:
        return 0;
    }
}

static uint64_t ctab_set_end(const struct Constant *constant)
{
    return (uint64_t)constant->desc.RegisterIndex + constant->desc.RegisterCount;
}

// Write a scalar, vector or matrix that ctab_set_measure accepts, to registers before `end`.
static HRESULT ctab_set_leaf(const struct CtabSetTarget *target, const D3DXCONSTANT_DESC *desc, uint64_t end,
                             struct CtabSetView *view)
{
    const BOOL byColumn = desc->Class == D3DXPC_MATRIX_COLUMNS;
    const UINT majors = byColumn ? desc->Columns : desc->Rows, minors = byColumn ? desc->Rows : desc->Columns;
    const UINT rowStride = view->rowStride ? view->rowStride : desc->Columns;
    const D3DXPARAMETER_TYPE type = view->type == D3DXPT_VOID ? desc->Type : view->type;
    const BYTE *const data = view->next;
    if (!view->rowStride) view->next += (size_t)4 * desc->Rows * desc->Columns;

    const UINT index = desc->RegisterIndex;
    const uint64_t available = end > index ? end - index : 0;
    const UINT wanted = desc->RegisterSet == D3DXRS_BOOL ? majors * minors : majors;
    const UINT count = available < wanted ? (UINT)available : wanted;
    if (!count) return D3D_OK;

    FLOAT floats[4][4] = {{0.f}};
    INT ints[4][4] = {{0, 0, 1, 0}, {0, 0, 1, 0}, {0, 0, 1, 0}, {0, 0, 1, 0}};
    BOOL bools[16] = {FALSE};
    for (UINT major = 0; major < majors; ++major)
        for (UINT minor = 0; minor < minors; ++minor) {
            const UINT row = byColumn ? minor : major, column = byColumn ? major : minor;
            const size_t at = (size_t)row * rowStride + (size_t)column * view->columnStride;
            const struct CtabSetNumber number = ctab_set_convert(ctab_set_load(data + 4 * at, type), desc->Type);
            if (desc->RegisterSet == D3DXRS_BOOL) bools[major * minors + minor] = ctab_set_bool(number);
            else if (desc->RegisterSet == D3DXRS_INT4) ints[major][minor] = ctab_set_int(number);
            else floats[major][minor] = ctab_set_float(number);
        }
    if (desc->RegisterSet == D3DXRS_BOOL) return ctab_set_bools(target, index, bools, count);
    if (desc->RegisterSet == D3DXRS_INT4) return ctab_set_ints(target, index, &ints[0][0], count);
    return ctab_set_floats(target, index, &floats[0][0], count);
}

// The same for any constant. A member or an element stays within the registers of what contains it.
static HRESULT ctab_set_tree(const struct CtabSetTarget *target, const struct Constant *constant, uint64_t end,
                             struct CtabSetView *view)
{
    const uint64_t own = ctab_set_end(constant);
    if (own < end) end = own;
    const UINT children = ctab_set_children(constant);
    if (!children) return ctab_set_leaf(target, &constant->desc, end, view);
    for (UINT i = 0; i < children; ++i) {
        const HRESULT hr = ctab_set_tree(target, &constant->children[i], end, view);
        if (FAILED(hr)) return hr;
    }
    return D3D_OK;
}

// `needed` arguments fill one unit, or one argument fills `parts` array elements. One of the two is 1.
static HRESULT ctab_set_constant(const struct CtabSetTarget *target, const struct Constant *constant,
                                 const struct CtabSetSource *source)
{
    const BOOL array = constant->desc.Elements > 1;
    const UINT elements = array ? constant->desc.Elements : 1;
    const struct Constant *const units = array ? constant->children : constant;
    if (!units) return D3DERR_INVALIDCALL;
    const D3DXCONSTANT_DESC *const unit = &units[0].desc;
    const uint64_t numbers = ctab_set_measure(&units[0]);
    if (!numbers || (unit->StructMembers && source->type != D3DXPT_VOID)) return D3DERR_INVALIDCALL;
    if (!source->count) return D3D_OK;

    const BOOL scalar = unit->Class == D3DXPC_SCALAR;
    uint64_t needed = 1;
    UINT width = 1, parts = 1;
    switch (source->shape) {
    case CtabSetScalars:
        needed = numbers;
        break;
    case CtabSetVectors:
        width = 4;
        needed = unit->Rows;
        if (array && scalar) parts = 4;
        break;
    case CtabSetMatrices:
        width = 16;
        // Transposed, only the first column of a matrix goes to scalars.
        if (array && scalar) parts = source->transpose ? 4 : 16;
        else if (array && unit->Class == D3DXPC_VECTOR) parts = 4;
        break;
    }
    const uint64_t filled = (uint64_t)source->count * parts / needed;
    if (!filled) return D3DERR_INVALIDCALL;
    const UINT count = filled < elements ? (UINT)filled : elements;
    const D3DXMATRIX *const *const matrices = source->pointers ? source->data : NULL;
    if (matrices)
        for (UINT i = 0; i <= (count - 1) / parts; ++i)
            if (!matrices[i]) return D3DERR_INVALIDCALL;

    const UINT rowStride = source->transpose ? 1 : 4, columnStride = source->transpose ? 4 : 1;
    const uint64_t end = ctab_set_end(constant);
    for (UINT i = 0; i < count; ++i) {
        const BYTE *const data = matrices ? (const BYTE *)matrices[i / parts]
                                          : (const BYTE *)source->data + 4 * width * needed * (i / parts);
        struct CtabSetView view = {
            .next = data + 4 * (i % parts) * (scalar ? columnStride : rowStride),
            .type = source->type,
            .rowStride = source->shape == CtabSetScalars ? 0 : rowStride,
            .columnStride = columnStride
        };
        const HRESULT hr = ctab_set_tree(target, &units[i], end, &view);
        if (FAILED(hr)) return hr;
    }
    return D3D_OK;
}

static HRESULT ctab_set(ID3DXConstantTable *iface, IDirect3DDevice9 *device, D3DXHANDLE handle,
                        const struct CtabSetSource *source)
{
    struct Table *const table = (struct Table *)iface;
    struct CtabSetTarget target;
    if (!handle || !source->data) return D3DERR_INVALIDCALL;
    HRESULT hr = ctab_set_target(table, device, &target);
    if (FAILED(hr)) return hr;
    const struct Constant *const constant = resolve(table, handle);
    return constant ? ctab_set_constant(&target, constant, source) : D3DERR_INVALIDCALL;
}

// --- methods --------------------------------------------------------------------------

// Defaults are stored as registers: four numbers for each float or int one, one for each bool one. Entries
// without defaults are skipped, and so are samplers, which have no constant registers.
static HRESULT WINAPI ctab_set_defaults(ID3DXConstantTable *iface, IDirect3DDevice9 *device)
{
    const struct Table *const table = (const struct Table *)iface;
    struct CtabSetTarget target;
    HRESULT hr = ctab_set_target(table, device, &target);
    if (FAILED(hr)) return hr;
    for (UINT i = 0; i < table->desc.Constants; ++i) {
        const D3DXCONSTANT_DESC *const desc = &table->roots[i].desc;
        if (!desc->DefaultValue || !desc->RegisterCount) continue;
        if (desc->RegisterSet == D3DXRS_FLOAT4)
            hr = ctab_set_floats(&target, desc->RegisterIndex, desc->DefaultValue, desc->RegisterCount);
        else if (desc->RegisterSet == D3DXRS_INT4)
            hr = ctab_set_ints(&target, desc->RegisterIndex, desc->DefaultValue, desc->RegisterCount);
        else if (desc->RegisterSet == D3DXRS_BOOL)
            hr = ctab_set_bools(&target, desc->RegisterIndex, desc->DefaultValue, desc->RegisterCount);
        if (FAILED(hr)) return hr;
    }
    return D3D_OK;
}

static HRESULT WINAPI ctab_set_value(ID3DXConstantTable *iface, IDirect3DDevice9 *device, D3DXHANDLE handle,
                                     const void *data, UINT bytes)
{
    // One to three bytes are not a count of 0, but too few.
    if (bytes && bytes < 4) return D3DERR_INVALIDCALL;
    const struct CtabSetSource source = {
        .data = data, .count = bytes / 4, .shape = CtabSetScalars, .type = D3DXPT_VOID
    };
    return ctab_set(iface, device, handle, &source);
}

static HRESULT WINAPI ctab_set_bool_array(ID3DXConstantTable *iface, IDirect3DDevice9 *device, D3DXHANDLE handle,
                                          const BOOL *data, UINT count)
{
    const struct CtabSetSource source = {
        .data = data, .count = count, .shape = CtabSetScalars, .type = D3DXPT_BOOL
    };
    return ctab_set(iface, device, handle, &source);
}

static HRESULT WINAPI ctab_set_one_bool(ID3DXConstantTable *iface, IDirect3DDevice9 *device, D3DXHANDLE handle,
                                        BOOL value)
{
    return ctab_set_bool_array(iface, device, handle, &value, 1);
}

static HRESULT WINAPI ctab_set_int_array(ID3DXConstantTable *iface, IDirect3DDevice9 *device, D3DXHANDLE handle,
                                         const INT *data, UINT count)
{
    const struct CtabSetSource source = {
        .data = data, .count = count, .shape = CtabSetScalars, .type = D3DXPT_INT
    };
    return ctab_set(iface, device, handle, &source);
}

static HRESULT WINAPI ctab_set_one_int(ID3DXConstantTable *iface, IDirect3DDevice9 *device, D3DXHANDLE handle,
                                       INT value)
{
    return ctab_set_int_array(iface, device, handle, &value, 1);
}

static HRESULT WINAPI ctab_set_float_array(ID3DXConstantTable *iface, IDirect3DDevice9 *device, D3DXHANDLE handle,
                                           const FLOAT *data, UINT count)
{
    const struct CtabSetSource source = {
        .data = data, .count = count, .shape = CtabSetScalars, .type = D3DXPT_FLOAT
    };
    return ctab_set(iface, device, handle, &source);
}

static HRESULT WINAPI ctab_set_one_float(ID3DXConstantTable *iface, IDirect3DDevice9 *device, D3DXHANDLE handle,
                                         FLOAT value)
{
    return ctab_set_float_array(iface, device, handle, &value, 1);
}

static HRESULT WINAPI ctab_set_vector_array(ID3DXConstantTable *iface, IDirect3DDevice9 *device, D3DXHANDLE handle,
                                            const D3DXVECTOR4 *data, UINT count)
{
    const struct CtabSetSource source = {
        .data = data, .count = count, .shape = CtabSetVectors, .type = D3DXPT_FLOAT
    };
    return ctab_set(iface, device, handle, &source);
}

static HRESULT WINAPI ctab_set_vector(ID3DXConstantTable *iface, IDirect3DDevice9 *device, D3DXHANDLE handle,
                                      const D3DXVECTOR4 *data)
{
    return ctab_set_vector_array(iface, device, handle, data, 1);
}

static HRESULT ctab_set_matrices(ID3DXConstantTable *iface, IDirect3DDevice9 *device, D3DXHANDLE handle,
                                 const void *data, UINT count, BOOL pointers, BOOL transpose)
{
    const struct CtabSetSource source = {
        .data = data, .count = count, .shape = CtabSetMatrices, .type = D3DXPT_FLOAT,
        .pointers = pointers, .transpose = transpose
    };
    return ctab_set(iface, device, handle, &source);
}

static HRESULT WINAPI ctab_set_matrix(ID3DXConstantTable *iface, IDirect3DDevice9 *device, D3DXHANDLE handle,
                                      const D3DXMATRIX *data)
{
    return ctab_set_matrices(iface, device, handle, data, 1, FALSE, FALSE);
}

static HRESULT WINAPI ctab_set_matrix_array(ID3DXConstantTable *iface, IDirect3DDevice9 *device, D3DXHANDLE handle,
                                            const D3DXMATRIX *data, UINT count)
{
    return ctab_set_matrices(iface, device, handle, data, count, FALSE, FALSE);
}

static HRESULT WINAPI ctab_set_matrix_pointers(ID3DXConstantTable *iface, IDirect3DDevice9 *device,
                                               D3DXHANDLE handle, const D3DXMATRIX **data, UINT count)
{
    return ctab_set_matrices(iface, device, handle, data, count, TRUE, FALSE);
}

static HRESULT WINAPI ctab_set_transpose(ID3DXConstantTable *iface, IDirect3DDevice9 *device, D3DXHANDLE handle,
                                         const D3DXMATRIX *data)
{
    return ctab_set_matrices(iface, device, handle, data, 1, FALSE, TRUE);
}

static HRESULT WINAPI ctab_set_transpose_array(ID3DXConstantTable *iface, IDirect3DDevice9 *device,
                                               D3DXHANDLE handle, const D3DXMATRIX *data, UINT count)
{
    return ctab_set_matrices(iface, device, handle, data, count, FALSE, TRUE);
}

static HRESULT WINAPI ctab_set_transpose_pointers(ID3DXConstantTable *iface, IDirect3DDevice9 *device,
                                                  D3DXHANDLE handle, const D3DXMATRIX **data, UINT count)
{
    return ctab_set_matrices(iface, device, handle, data, count, TRUE, TRUE);
}

#define CTAB_SETTERS \
    .SetDefaults = ctab_set_defaults, \
    .SetValue = ctab_set_value, \
    .SetBool = ctab_set_one_bool, \
    .SetBoolArray = ctab_set_bool_array, \
    .SetInt = ctab_set_one_int, \
    .SetIntArray = ctab_set_int_array, \
    .SetFloat = ctab_set_one_float, \
    .SetFloatArray = ctab_set_float_array, \
    .SetVector = ctab_set_vector, \
    .SetVectorArray = ctab_set_vector_array, \
    .SetMatrix = ctab_set_matrix, \
    .SetMatrixArray = ctab_set_matrix_array, \
    .SetMatrixPointerArray = ctab_set_matrix_pointers, \
    .SetMatrixTranspose = ctab_set_transpose, \
    .SetMatrixTransposeArray = ctab_set_transpose_array, \
    .SetMatrixTransposePointerArray = ctab_set_transpose_pointers,
