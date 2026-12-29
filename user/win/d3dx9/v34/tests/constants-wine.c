// Compare D3DXGetShaderConstantTable of this project's d3dx9_34 with that of Wine's builtin one. wine.c
// proves which modules these are and calls compareConstantTables. wine.sh compiles this file.
//
// The shaders are synthetic: `constants` describes a constant table (CTAB), and `build` encodes it. All
// calls are valid, or have a null argument that is checked. Setters write to a recording device, which
// has only the six Set*ShaderConstant* methods. After each call the final registers must be bitwise the
// same for both providers, and exactly the expected ones must have changed.
//
// The only known difference is SetValue of the four structs in `structWrites`, which Wine 9 gets wrong. Ours
// must match the right registers there, and Wine must match either those or all that Wine 9 writes.
// Whatever else differs is a failure.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3dx9.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define COUNT(array) (sizeof(array) / sizeof *(array))

typedef __typeof__(&D3DXGetShaderConstantTable) GetTable;

UINT compareConstantTables(HMODULE wine, HMODULE ours);

enum { Wine, Ours, Providers };
static const char *const names[Providers] = {"wine", "ours"};

enum { MaxReports = 60 };
static UINT reports;

// Whether to print one more detail
static BOOL report(void)
{
    if (reports++ == MaxReports) printf("constants: more details are not shown\n");
    return reports <= MaxReports;
}

// --- description of the shaders ---------------------------------------------------------

struct Type {
    WORD class, type, rows, columns, elements, members;
    const struct Member *member;
};
struct Member { const char *name; const struct Type *type; };

#define OF_SCALAR(type, elements) {D3DXPC_SCALAR, type, 1, 1, elements, 0, NULL}
#define OF_VECTOR(type, columns, elements) {D3DXPC_VECTOR, type, 1, columns, elements, 0, NULL}
#define OF_ROWS(rows, columns, elements) {D3DXPC_MATRIX_ROWS, D3DXPT_FLOAT, rows, columns, elements, 0, NULL}
#define OF_COLUMNS(rows, columns, elements) {D3DXPC_MATRIX_COLUMNS, D3DXPT_FLOAT, rows, columns, elements, 0, NULL}
#define OF_SAMPLER(type, elements) {D3DXPC_OBJECT, type, 1, 1, elements, 0, NULL}
// The columns of a struct are the number of its components.
#define OF_STRUCT(member, components, elements) \
    {D3DXPC_STRUCT, D3DXPT_VOID, 1, components, elements, COUNT(member), member}

static const struct Type
    float1 = OF_SCALAR(D3DXPT_FLOAT, 1), float1x2 = OF_SCALAR(D3DXPT_FLOAT, 2),
    float2x2 = OF_VECTOR(D3DXPT_FLOAT, 2, 2), float3 = OF_VECTOR(D3DXPT_FLOAT, 3, 1),
    float4 = OF_VECTOR(D3DXPT_FLOAT, 4, 1), float4x3 = OF_VECTOR(D3DXPT_FLOAT, 4, 3),
    float4x4 = OF_VECTOR(D3DXPT_FLOAT, 4, 4),
    rows44 = OF_ROWS(4, 4, 1), rows23 = OF_ROWS(2, 3, 1), rows43x2 = OF_ROWS(4, 3, 2),
    columns44 = OF_COLUMNS(4, 4, 1), columns23 = OF_COLUMNS(2, 3, 1), columns22 = OF_COLUMNS(2, 2, 1),
    columns34x2 = OF_COLUMNS(3, 4, 2), columns44x2 = OF_COLUMNS(4, 4, 2),
    int1 = OF_SCALAR(D3DXPT_INT, 1), int4 = OF_VECTOR(D3DXPT_INT, 4, 1), int3x2 = OF_VECTOR(D3DXPT_INT, 3, 2),
    bool1 = OF_SCALAR(D3DXPT_BOOL, 1), bool4 = OF_VECTOR(D3DXPT_BOOL, 4, 1),
    bool1x3 = OF_SCALAR(D3DXPT_BOOL, 3), bool1x4 = OF_SCALAR(D3DXPT_BOOL, 4),
    sampler2D = OF_SAMPLER(D3DXPT_SAMPLER2D, 1), samplerCubex2 = OF_SAMPLER(D3DXPT_SAMPLERCUBE, 2);

static const struct Member innerMembers[] = {{"m", &columns22}, {"v", &float2x2}};
static const struct Type inner = OF_STRUCT(innerMembers, 8, 1), innerx2 = OF_STRUCT(innerMembers, 8, 2);
static const struct Member outerMembers[] = {{"a", &float1}, {"b", &float3}, {"in", &inner}, {"tail", &float4}};
static const struct Type outer = OF_STRUCT(outerMembers, 16, 1);
static const struct Member pairMembers[] = {{"p", &float4}, {"q", &float1x2}};
static const struct Type pairx2 = OF_STRUCT(pairMembers, 6, 2);

// `registers` is less than the type needs where the name starts with "clip".
static const struct Constant {
    const char *name;
    WORD set, index, registers;
    const struct Type *type;
    BOOL hasDefault;
} constants[] = {
    {"f1", D3DXRS_FLOAT4, 0, 1, &float1, TRUE},
    {"f3", D3DXRS_FLOAT4, 1, 1, &float3, FALSE},
    {"f4a", D3DXRS_FLOAT4, 2, 3, &float4x3, TRUE},
    {"row", D3DXRS_FLOAT4, 5, 4, &rows44, TRUE},
    {"col", D3DXRS_FLOAT4, 9, 4, &columns44, FALSE},
    {"row23", D3DXRS_FLOAT4, 13, 2, &rows23, FALSE},
    {"col23", D3DXRS_FLOAT4, 15, 3, &columns23, TRUE},
    {"row43a", D3DXRS_FLOAT4, 18, 8, &rows43x2, FALSE},
    {"col34a", D3DXRS_FLOAT4, 26, 8, &columns34x2, TRUE},
    {"clipRow", D3DXRS_FLOAT4, 34, 3, &rows44, TRUE},
    {"clipArr", D3DXRS_FLOAT4, 37, 2, &float4x4, TRUE},
    {"clipColA", D3DXRS_FLOAT4, 39, 6, &columns44x2, FALSE},
    {"s", D3DXRS_FLOAT4, 45, 7, &outer, TRUE},
    {"sa", D3DXRS_FLOAT4, 52, 6, &pairx2, TRUE},
    {"clipStruct", D3DXRS_FLOAT4, 58, 5, &innerx2, FALSE},
    {"fi", D3DXRS_FLOAT4, 63, 1, &int1, TRUE},
    {"fb", D3DXRS_FLOAT4, 64, 1, &bool4, FALSE},
    {"fia", D3DXRS_FLOAT4, 65, 2, &int3x2, FALSE},
    {"i4", D3DXRS_INT4, 0, 1, &int4, TRUE},
    {"i3a", D3DXRS_INT4, 1, 2, &int3x2, TRUE},
    {"i1", D3DXRS_INT4, 3, 1, &int1, FALSE},
    {"b1", D3DXRS_BOOL, 0, 1, &bool1, TRUE},
    {"b4", D3DXRS_BOOL, 1, 4, &bool4, TRUE},
    {"ba", D3DXRS_BOOL, 5, 3, &bool1x3, FALSE},
    {"clipB", D3DXRS_BOOL, 8, 2, &bool1x4, TRUE},
    {"tex", D3DXRS_SAMPLER, 2, 1, &sampler2D, FALSE},
    {"texa", D3DXRS_SAMPLER, 4, 2, &samplerCubex2, FALSE}
};

#define DCL_POSITION 0x0200001fu, 0x80000000u
static const DWORD vertexBody[] = { // dcl_position v0; dcl_position o0; mov o0, v0
    DCL_POSITION, 0x900f0000, DCL_POSITION, 0xe00f0000, 0x02000001, 0xe00f0000, 0x90e40000, 0x0000ffff
};
static const DWORD pixelBody[] = {0x02000001, 0x800f0800, 0xa0e40000, 0x0000ffff}; // mov oC0, c0

static const struct Shader {
    const char *name;
    DWORD version;
    UINT constants; // how many of `constants`
    const DWORD *body;
    UINT bodyLength;
} shaders[] = {
    {"vs_3_0", 0xfffe0300, COUNT(constants), vertexBody, COUNT(vertexBody)},
    {"ps_3_0", 0xffff0300, COUNT(constants), pixelBody, COUNT(pixelBody)},
    {"vs_3_0", 0xfffe0300, 0, vertexBody, COUNT(vertexBody)} // with an empty table
};

static UINT bytesOf(const struct Type *type)
{
    UINT bytes = 0;
    if (type->class != D3DXPC_STRUCT) return 4u * type->rows * type->columns * type->elements;
    for (UINT i = 0; i < type->members; ++i) bytes += bytesOf(type->member[i].type);
    return bytes * type->elements;
}

// The registers without clipping
static UINT registersOf(const struct Type *type, WORD set)
{
    UINT registers = 0;
    if (type->class == D3DXPC_STRUCT)
        for (UINT i = 0; i < type->members; ++i) registers += registersOf(type->member[i].type, set);
    else if (set == D3DXRS_BOOL) registers = type->rows * type->columns;
    else registers = type->class == D3DXPC_MATRIX_COLUMNS ? type->columns : type->rows;
    return registers * type->elements;
}

// --- encoding ---------------------------------------------------------------------------

struct Header { DWORD size, creator, version, constants, constantInfo, flags, target; };
struct ConstantInfo { DWORD name; WORD set, index, registers, reserved; DWORD type, defaultValue; };
struct TypeInfo { WORD class, type, rows, columns, elements, members; DWORD memberInfo; };
struct MemberInfo { DWORD name, type; };
_Static_assert(sizeof(struct Header) == 28 && sizeof(struct ConstantInfo) == 20 && sizeof(struct TypeInfo) == 16 &&
               sizeof(struct MemberInfo) == 8, "layout of CTAB");

enum { MaxTable = 8192, MaxTokens = MaxTable / 4 + 64, MaxMembers = 8 };

// The shader being compared. Offsets are from the start of `table`, as in the file format.
static DWORD table[MaxTable / 4], tokens[MaxTokens];
static UINT tableSize, tokenCount;
static struct Header header;
static struct ConstantInfo infos[COUNT(constants)];

static UINT put(const void *data, UINT size)
{
    const UINT offset = tableSize;
    if (size > MaxTable - 4 - offset) {
        printf("constants: MaxTable is too small\n");
        exit(2);
    }
    memcpy((BYTE *)table + offset, data, size);
    tableSize += (size + 3) & ~3u;
    return offset;
}

static UINT putString(const char *text)
{
    return put(text, (UINT)strlen(text) + 1);
}

static UINT putType(const struct Type *type)
{
    struct TypeInfo info = {type->class, type->type, type->rows, type->columns, type->elements, type->members, 0};
    struct MemberInfo members[MaxMembers];
    memset(members, 0, sizeof members);
    for (UINT i = 0; i < type->members && i < MaxMembers; ++i) {
        members[i].name = putString(type->member[i].name);
        members[i].type = putType(type->member[i].type);
    }
    if (type->members) info.memberInfo = put(members, type->members * (UINT)sizeof *members);
    return put(&info, sizeof info);
}

// Default values are stored as whole registers.
static UINT putDefault(const struct Constant *constant)
{
    const UINT start = tableSize, registers = registersOf(constant->type, constant->set);
    for (UINT i = 0; i < registers; ++i) {
        const int base = 100 * (constant->index + (int)i + 1);
        const INT flag = i % 3 != 1, integers[4] = {base, -base - 1, base + 2, base + 3};
        const FLOAT floats[4] = {(FLOAT)base + 0.5f, (FLOAT)-base - 1.5f, (FLOAT)base + 2.5f, (FLOAT)base + 3.5f};
        if (constant->set == D3DXRS_BOOL) put(&flag, sizeof flag);
        else if (constant->set == D3DXRS_INT4) put(integers, sizeof integers);
        else put(floats, sizeof floats);
    }
    return start;
}

static void build(const struct Shader *shader)
{
    memset(table, 0, sizeof table);
    memset(infos, 0, sizeof infos);
    tableSize = 0;
    header = (struct Header){sizeof header, 0, shader->version, shader->constants, 0, 0, 0};
    put(&header, sizeof header);
    header.constantInfo = put(infos, shader->constants * (UINT)sizeof *infos);
    for (UINT i = 0; i < shader->constants; ++i) {
        const struct Constant *const constant = &constants[i];
        infos[i].name = putString(constant->name);
        infos[i].set = constant->set;
        infos[i].index = constant->index;
        infos[i].registers = constant->registers;
        infos[i].type = putType(constant->type);
        if (constant->hasDefault) infos[i].defaultValue = putDefault(constant);
    }
    header.target = putString(shader->name);
    header.creator = putString("synthetic constant table");
    memcpy(table, &header, sizeof header);
    memcpy((BYTE *)table + header.constantInfo, infos, shader->constants * sizeof *infos);

    // Another comment comes first.
    tokenCount = 0;
    tokens[tokenCount++] = shader->version;
    tokens[tokenCount++] = 0x0002fffe;
    tokens[tokenCount++] = MAKEFOURCC('T', 'E', 'S', 'T');
    tokens[tokenCount++] = 0x0000ffff;
    tokens[tokenCount++] = (tableSize / 4 + 1) << 16 | 0xfffe;
    tokens[tokenCount++] = MAKEFOURCC('C', 'T', 'A', 'B');
    memcpy(tokens + tokenCount, table, tableSize);
    tokenCount += tableSize / 4;
    memcpy(tokens + tokenCount, shader->body, shader->bodyLength * sizeof(DWORD));
    tokenCount += shader->bodyLength;
}

// --- recording device -------------------------------------------------------------------

enum { Vertex, Pixel, Stages };
enum { Bools, Ints, Floats, Sets }; // as D3DXREGISTER_SET
_Static_assert(Bools == (int)D3DXRS_BOOL && Ints == (int)D3DXRS_INT4 && Floats == (int)D3DXRS_FLOAT4, "sets");
enum { FirstBool = 0, FirstInt = 16, FirstFloat = 32, Registers = 32 + 256 };
static const UINT firstOf[Sets] = {FirstBool, FirstInt, FirstFloat}, sizeOf[Sets] = {16, 16, 256};
static const char setLetters[Sets] = {'b', 'i', 'c'};

#define UNTOUCHED 0x5a5a5a5au // not in any input

typedef DWORD Image[Stages][Registers][4]; // of a bool register only the first DWORD is used

static struct Recorder {
    IDirect3DDevice9 device; // first, so that `this` is the recorder
    Image image;
    UINT faults;     // calls of other methods, or out of range
    LONG references; // more than at first
} recorder;
static UINT slotCalls[Providers][Stages][Sets], currentProvider;

static HRESULT record(IDirect3DDevice9 *this, UINT stage, UINT set, UINT first, const void *data, UINT count)
{
    const UINT width = set == Bools ? 1 : 4;
    ++slotCalls[currentProvider][stage][set];
    if (this != &recorder.device || !data || first > sizeOf[set] || count > sizeOf[set] - first) {
        ++recorder.faults;
        if (report()) printf("%s: bad write of %u registers at %c%u\n", names[currentProvider], count,
                             setLetters[set], first);
        return D3DERR_INVALIDCALL;
    }
    for (UINT i = 0; i < count; ++i)
        memcpy(recorder.image[stage][firstOf[set] + first + i], (const DWORD *)data + i * width, width * sizeof(DWORD));
    return D3D_OK;
}

#define RECORD(name, stage, set, type) \
    static HRESULT WINAPI name(IDirect3DDevice9 *this, UINT first, const type *data, UINT count) \
    { \
        return record(this, stage, set, first, data, count); \
    }
RECORD(vertexF, Vertex, Floats, float)
RECORD(vertexI, Vertex, Ints, int)
RECORD(vertexB, Vertex, Bools, BOOL)
RECORD(pixelF, Pixel, Floats, float)
RECORD(pixelI, Pixel, Ints, int)
RECORD(pixelB, Pixel, Bools, BOOL)

static ULONG WINAPI addRef(IDirect3DDevice9 *this)
{
    (void)this;
    return (ULONG)(1 + ++recorder.references);
}

static ULONG WINAPI release(IDirect3DDevice9 *this)
{
    (void)this;
    return (ULONG)(1 + --recorder.references);
}

// Any other method. On Win64 the caller removes the arguments, so their number does not matter.
static HRESULT WINAPI unexpectedMethod(void)
{
    ++recorder.faults;
    return E_NOTIMPL;
}

static void initializeDevice(void)
{
    static union {
        IDirect3DDevice9Vtbl methods;
        void *slots[sizeof(IDirect3DDevice9Vtbl) / sizeof(void *)];
    } vtable;
    for (UINT i = 0; i < COUNT(vtable.slots); ++i) vtable.slots[i] = (void *)unexpectedMethod;
    vtable.methods.AddRef = (void *)addRef;
    vtable.methods.Release = (void *)release;
    vtable.methods.SetVertexShaderConstantF = (void *)vertexF;
    vtable.methods.SetVertexShaderConstantI = (void *)vertexI;
    vtable.methods.SetVertexShaderConstantB = (void *)vertexB;
    vtable.methods.SetPixelShaderConstantF = (void *)pixelF;
    vtable.methods.SetPixelShaderConstantI = (void *)pixelI;
    vtable.methods.SetPixelShaderConstantB = (void *)pixelB;
    recorder.device.lpVtbl = &vtable.methods;
}

// --- reflection -------------------------------------------------------------------------

// What is observed of a constant, an element or a member. Offsets are from GetBufferPointer.
enum Field {
    DescResult, DescCount, NameOffset, RegisterSet, RegisterIndex, RegisterCount, Class, ValueType, Rows, Columns,
    Elements, StructMembers, Bytes, DefaultOffset, SamplerIndex, SameByPath, SameDescByPath, SameByParent,
    ElementZero, NullPastElements, NullPastMembers, Fields
};
static const char *const fieldNames[Fields] = {
    "GetConstantDesc", "count", "offset of Name", "RegisterSet", "RegisterIndex", "RegisterCount", "Class", "Type",
    "Rows", "Columns", "Elements", "StructMembers", "Bytes", "offset of DefaultValue", "GetSamplerIndex",
    "GetConstantByName(path) is the handle", "GetConstantDesc(path) is the same",
    "GetConstantByName(parent, name) is the handle", "GetConstantElement(0): 0 null, 1 itself, 2 other",
    "GetConstantElement past the end is null", "GetConstant past the members is null"
};
enum { Unknown = 0x7ffffff1, NoOffset = -1, MaxRecords = 160, MaxPath = 64 };

struct Record { char path[MaxPath]; int found[Fields], expected[Fields]; };
struct Reflection { ID3DXConstantTable *table; const char *data; UINT count; struct Record records[MaxRecords]; };
static struct Reflection reflections[Providers];

static int offsetIn(const struct Reflection *reflection, const void *pointer)
{
    return pointer ? (int)((INT_PTR)pointer - (INT_PTR)reflection->data) : NoOffset;
}

static UINT recordsOf(const struct Type *type, BOOL isElement)
{
    if (type->elements > 1 && !isElement) return 1 + type->elements * recordsOf(type, TRUE);
    UINT count = 1;
    for (UINT i = 0; i < type->members; ++i) count += recordsOf(type->member[i].type, FALSE);
    return count;
}

// Observe `handle` and what is below it. The source type leads, so that nothing invalid is asked for
// even if a description is wrong. `top` is the index of a constant, or -1.
static void reflect(struct Reflection *reflection, D3DXHANDLE handle, const char *path, const struct Type *type,
                    BOOL isElement, WORD set, int top, int sameByParent)
{
    ID3DXConstantTable *const from = reflection->table;
    const BOOL isArray = type->elements > 1 && !isElement;
    if (reflection->count == MaxRecords) return; // The wrong count is reported.
    struct Record *const record = &reflection->records[reflection->count++];
    for (UINT i = 0; i < Fields; ++i) record->found[i] = record->expected[i] = Unknown;
    strcpy(record->path, path);

    int *const expected = record->expected, *const found = record->found;
    expected[DescResult] = D3D_OK;
    expected[DescCount] = 1;
    expected[RegisterSet] = set;
    expected[Class] = type->class;
    expected[ValueType] = type->type;
    expected[Rows] = type->rows;
    expected[Columns] = type->columns;
    expected[Elements] = isElement ? 1 : type->elements;
    expected[StructMembers] = type->members;
    if (set != D3DXRS_SAMPLER) {
        expected[Bytes] = (int)(bytesOf(type) / (isElement ? type->elements : 1));
        expected[SamplerIndex] = -1;
    }
    expected[SameByPath] = expected[SameDescByPath] = expected[SameByParent] = TRUE;
    expected[NullPastElements] = TRUE;
    if (!isArray) expected[NullPastMembers] = TRUE;
    if (top >= 0) {
        expected[NameOffset] = (int)infos[top].name;
        expected[RegisterIndex] = infos[top].index;
        expected[RegisterCount] = infos[top].registers;
        expected[DefaultOffset] = constants[top].hasDefault ? (int)infos[top].defaultValue : NoOffset;
        if (set == D3DXRS_SAMPLER) expected[SamplerIndex] = infos[top].index;
    }
    if (!handle) return; // The fields that are left Unknown are reported.

    D3DXCONSTANT_DESC desc, same;
    UINT count = 1, sameCount = 1;
    memset(&desc, 0, sizeof desc);
    memset(&same, 0, sizeof same);
    found[DescResult] = from->lpVtbl->GetConstantDesc(from, handle, &desc, &count);
    found[DescCount] = (int)count;
    found[NameOffset] = offsetIn(reflection, desc.Name);
    found[RegisterSet] = (int)desc.RegisterSet;
    found[RegisterIndex] = (int)desc.RegisterIndex;
    found[RegisterCount] = (int)desc.RegisterCount;
    found[Class] = (int)desc.Class;
    found[ValueType] = (int)desc.Type;
    found[Rows] = (int)desc.Rows;
    found[Columns] = (int)desc.Columns;
    found[Elements] = (int)desc.Elements;
    found[StructMembers] = (int)desc.StructMembers;
    found[Bytes] = (int)desc.Bytes;
    found[DefaultOffset] = offsetIn(reflection, desc.DefaultValue);
    found[SamplerIndex] = (int)from->lpVtbl->GetSamplerIndex(from, handle);
    found[SameByPath] = from->lpVtbl->GetConstantByName(from, NULL, path) == handle;
    // A path is a handle too.
    found[SameDescByPath] = from->lpVtbl->GetConstantDesc(from, path, &same, &sameCount) == found[DescResult] &&
                            sameCount == count && !memcmp(&same, &desc, sizeof desc);
    found[SameByParent] = sameByParent;
    const D3DXHANDLE zero = from->lpVtbl->GetConstantElement(from, handle, 0);
    found[ElementZero] = !zero ? 0 : zero == handle ? 1 : 2;
    found[NullPastElements] = !from->lpVtbl->GetConstantElement(from, handle, isElement ? 1 : type->elements);
    // It is not clear what the members of an array are, so they are not asked for.
    if (!isArray) found[NullPastMembers] = !from->lpVtbl->GetConstant(from, handle, type->members);

    char below[MaxPath];
    for (UINT i = 0; isArray && i < type->elements; ++i) {
        if (snprintf(below, sizeof below, "%s[%u]", path, i) >= (int)sizeof below) return;
        reflect(reflection, from->lpVtbl->GetConstantElement(from, handle, i), below, type, TRUE, set, -1, TRUE);
    }
    for (UINT i = 0; !isArray && i < type->members; ++i) {
        const struct Member *const member = &type->member[i];
        const D3DXHANDLE child = from->lpVtbl->GetConstant(from, handle, i);
        if (snprintf(below, sizeof below, "%s.%s", path, member->name) >= (int)sizeof below) return;
        reflect(reflection, child, below, member->type, FALSE, set, -1,
                from->lpVtbl->GetConstantByName(from, handle, member->name) == child);
    }
}

static UINT compareReflections(const struct Shader *shader, UINT *compared)
{
    UINT wanted = 0, different = 0;
    for (UINT i = 0; i < shader->constants; ++i) wanted += recordsOf(constants[i].type, FALSE);
    for (int i = 0; i < Providers; ++i) {
        struct Reflection *const reflection = &reflections[i];
        ID3DXConstantTable *const from = reflection->table;
        reflection->count = 0;
        for (UINT j = 0; j < shader->constants; ++j)
            reflect(reflection, from->lpVtbl->GetConstant(from, NULL, j), constants[j].name, constants[j].type, FALSE,
                    constants[j].set, (int)j, TRUE);
        if (reflection->count != wanted) {
            ++different;
            printf("%s, %s: %u descriptions, expected %u\n", shader->name, names[i], reflection->count, wanted);
        }
        if (from->lpVtbl->GetConstant(from, NULL, shader->constants) ||
            from->lpVtbl->GetConstantByName(from, NULL, "missing")) {
            ++different;
            printf("%s, %s: a handle of a constant that does not exist\n", shader->name, names[i]);
        }
    }
    if (reflections[Wine].count != reflections[Ours].count) return different;

    for (UINT i = 0; i < reflections[Wine].count; ++i) {
        const struct Record *const wine = &reflections[Wine].records[i], *const ours = &reflections[Ours].records[i];
        BOOL same = !strcmp(wine->path, ours->path);
        if (!same && report()) printf("%s: path %s is not %s\n", shader->name, wine->path, ours->path);
        for (UINT j = 0; j < Fields; ++j) {
            const int expected = wine->expected[j]; // the same for ours
            if (wine->found[j] == ours->found[j] && (expected == Unknown || wine->found[j] == expected)) continue;
            same = FALSE;
            if (!report()) continue;
            printf("%s, %s, %s: wine %d, ours %d", shader->name, wine->path, fieldNames[j], wine->found[j],
                   ours->found[j]);
            if (expected != Unknown) printf(", expected %d", expected);
            printf("\n");
        }
        different += !same;
        ++*compared;
    }
    return different;
}

// --- table objects ----------------------------------------------------------------------

// Local, so that no GUID library is needed
static const GUID unknownId = {0x00000000, 0x0000, 0x0000, {0xc0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46}};
static const GUID bufferId = {0x8ba5fb08, 0x5195, 0x40e2, {0xac, 0x58, 0x0d, 0x98, 0x9c, 0x3a, 0x01, 0x02}};
static const GUID tableId = {0x9dca3190, 0x38b9, 0x4fc3, {0x92, 0xe3, 0x39, 0xc6, 0xdd, 0xfb, 0x35, 0x8b}};
static const GUID unsupportedId = {0x5d0f3c11, 0x27a4, 0x4b6e, {0x91, 0x3a, 0x68, 0xe2, 0x0b, 0x7c, 0xd4, 0x5f}};

enum ObjectField {
    UnknownResult, UnknownSame, BufferResult, BufferSame, TableResult, TableSame, UnsupportedResult, UnsupportedNull,
    AfterAddRef, AfterRelease, BufferSize, OwnCopy, SameBytes, TableDescResult, CreatorOffset, Version, Constants,
    ObjectFields
};
static const char *const objectFieldNames[ObjectFields] = {
    "QueryInterface(IUnknown)", "IUnknown is the same object", "QueryInterface(ID3DXBuffer)",
    "ID3DXBuffer is the same object", "QueryInterface(ID3DXConstantTable)", "ID3DXConstantTable is the same object",
    "QueryInterface(unsupported)", "unsupported interface is null", "references after AddRef",
    "references after Release", "GetBufferSize", "the data is not the caller's", "the data is that of the shader",
    "GetDesc", "offset of Creator", "Version", "Constants"
};

static void observeObject(struct Reflection *reflection, const DWORD *source, int found[ObjectFields])
{
    static const GUID *const ids[] = {&unknownId, &bufferId, &tableId};
    ID3DXConstantTable *const from = reflection->table;
    for (UINT i = 0; i < COUNT(ids); ++i) {
        void *same = NULL;
        const HRESULT result = from->lpVtbl->QueryInterface(from, ids[i], &same);
        found[UnknownResult + 2 * i] = result;
        found[UnknownSame + 2 * i] = same == from;
        if (result == D3D_OK && same == from) from->lpVtbl->Release(from);
    }
    void *unsupported = NULL;
    found[UnsupportedResult] = from->lpVtbl->QueryInterface(from, &unsupportedId, &unsupported);
    found[UnsupportedNull] = !unsupported;
    found[AfterAddRef] = (int)from->lpVtbl->AddRef(from);
    found[AfterRelease] = (int)from->lpVtbl->Release(from);

    const char *const data = reflection->data = from->lpVtbl->GetBufferPointer(from);
    const UINT size = from->lpVtbl->GetBufferSize(from);
    found[BufferSize] = (int)size;
    found[OwnCopy] = (UINT_PTR)data + size <= (UINT_PTR)source || (UINT_PTR)data >= (UINT_PTR)(source + MaxTokens);
    found[SameBytes] = data && size == tableSize && !memcmp(data, table, size);

    D3DXCONSTANTTABLE_DESC desc;
    memset(&desc, 0, sizeof desc);
    found[TableDescResult] = from->lpVtbl->GetDesc(from, &desc);
    found[CreatorOffset] = offsetIn(reflection, desc.Creator);
    found[Version] = (int)desc.Version;
    found[Constants] = (int)desc.Constants;
}

static UINT compareObjects(const struct Shader *shader, const DWORD *const sources[Providers])
{
    const int expected[ObjectFields] = {
        [UnknownResult] = D3D_OK, [UnknownSame] = TRUE, [BufferResult] = D3D_OK, [BufferSame] = TRUE,
        [TableResult] = D3D_OK, [TableSame] = TRUE, [UnsupportedResult] = E_NOINTERFACE, [UnsupportedNull] = TRUE,
        [AfterAddRef] = 2, [AfterRelease] = 1, [BufferSize] = (int)tableSize, [OwnCopy] = TRUE, [SameBytes] = TRUE,
        [TableDescResult] = D3D_OK, [CreatorOffset] = (int)header.creator, [Version] = (int)shader->version,
        [Constants] = (int)shader->constants
    };
    int found[Providers][ObjectFields];
    UINT different = 0;
    for (int i = 0; i < Providers; ++i) observeObject(&reflections[i], sources[i], found[i]);
    for (UINT i = 0; i < ObjectFields; ++i) {
        if (found[Wine][i] == expected[i] && found[Ours][i] == expected[i]) continue;
        ++different;
        if (report()) printf("%s, %s: expected %#x, wine %#x, ours %#x\n", shader->name, objectFieldNames[i],
                             (UINT)expected[i], (UINT)found[Wine][i], (UINT)found[Ours][i]);
    }
    return different;
}

// --- setters ----------------------------------------------------------------------------

enum Operation {
    SetDefaults, SetValue, SetBool, SetBoolArray, SetInt, SetIntArray, SetFloat, SetFloatArray, SetVector,
    SetVectorArray, SetMatrix, SetMatrixArray, SetMatrixPointerArray, SetMatrixTranspose, SetMatrixTransposeArray,
    SetMatrixTransposePointerArray, Operations
};
static const char *const operationNames[Operations] = {
    "SetDefaults", "SetValue", "SetBool", "SetBoolArray", "SetInt", "SetIntArray", "SetFloat", "SetFloatArray",
    "SetVector", "SetVectorArray", "SetMatrix", "SetMatrixArray", "SetMatrixPointerArray", "SetMatrixTranspose",
    "SetMatrixTransposeArray", "SetMatrixTransposePointerArray"
};

// `count` is that of the call, in bytes for SetValue, and unused if it takes none. Exactly the given
// registers must change. SetValue of every whole constant and SetDefaults are not listed here.
static const struct Write {
    enum Operation operation;
    const char *path;
    UINT count, set, first, registers;
} writes[] = {
    {SetValue, "f4a", 32, Floats, 2, 2},
    {SetValue, "s.in", 32, Floats, 47, 4},
    {SetValue, "sa[1]", 24, Floats, 55, 3},
    {SetBool, "b1", 0, Bools, 0, 1},
    {SetBool, "ba[1]", 0, Bools, 6, 1},
    {SetBool, "f1", 0, Floats, 0, 1},
    {SetBool, "i1", 0, Ints, 3, 1},
    {SetBoolArray, "b4", 4, Bools, 1, 4},
    {SetBoolArray, "ba", 3, Bools, 5, 3},
    {SetBoolArray, "clipB", 4, Bools, 8, 2},
    {SetBoolArray, "fb", 4, Floats, 64, 1},
    {SetInt, "i1", 0, Ints, 3, 1},
    {SetInt, "fi", 0, Floats, 63, 1},
    {SetInt, "f1", 0, Floats, 0, 1},
    {SetInt, "b1", 0, Bools, 0, 1},
    {SetIntArray, "i4", 4, Ints, 0, 1},
    {SetIntArray, "i3a", 6, Ints, 1, 2},
    {SetIntArray, "i3a[1]", 3, Ints, 2, 1},
    {SetIntArray, "fia", 6, Floats, 65, 2},
    {SetFloat, "f1", 0, Floats, 0, 1},
    {SetFloat, "s.a", 0, Floats, 45, 1},
    {SetFloat, "sa[1].q[1]", 0, Floats, 57, 1},
    {SetFloat, "fi", 0, Floats, 63, 1},
    {SetFloat, "i1", 0, Ints, 3, 1},
    {SetFloat, "b1", 0, Bools, 0, 1},
    {SetFloatArray, "f3", 3, Floats, 1, 1},
    {SetFloatArray, "f4a", 12, Floats, 2, 3},
    {SetFloatArray, "row", 16, Floats, 5, 4},
    {SetFloatArray, "col", 16, Floats, 9, 4},
    {SetFloatArray, "row23", 6, Floats, 13, 2},
    {SetFloatArray, "col23", 6, Floats, 15, 3},
    {SetFloatArray, "sa[0].q", 2, Floats, 53, 2},
    {SetFloatArray, "clipArr", 16, Floats, 37, 2},
    {SetVector, "f1", 0, Floats, 0, 1},
    {SetVector, "f3", 0, Floats, 1, 1},
    {SetVector, "s.tail", 0, Floats, 51, 1},
    {SetVector, "s.in.v[1]", 0, Floats, 50, 1},
    {SetVector, "f4a[2]", 0, Floats, 4, 1},
    {SetVector, "i4", 0, Ints, 0, 1},
    {SetVectorArray, "f4a", 3, Floats, 2, 3},
    {SetVectorArray, "f4a", 5, Floats, 2, 3}, // more than there are
    {SetVectorArray, "clipArr", 4, Floats, 37, 2},
    {SetVectorArray, "s.in.v", 2, Floats, 49, 2},
#define MATRICES(one, many, pointers) \
    {one, "row", 0, Floats, 5, 4}, {one, "col", 0, Floats, 9, 4}, \
    {one, "row23", 0, Floats, 13, 2}, {one, "col23", 0, Floats, 15, 3}, \
    {one, "clipRow", 0, Floats, 34, 3}, {one, "col34a[1]", 0, Floats, 30, 4}, \
    {one, "s.in.m", 0, Floats, 47, 2}, {one, "clipStruct[1].m", 0, Floats, 62, 1}, \
    {many, "row43a", 2, Floats, 18, 8}, {many, "col34a", 2, Floats, 26, 8}, {many, "clipColA", 2, Floats, 39, 6}, \
    {pointers, "row43a", 2, Floats, 18, 8}, {pointers, "col34a", 2, Floats, 26, 8}, \
    {pointers, "clipColA", 2, Floats, 39, 6}
    MATRICES(SetMatrix, SetMatrixArray, SetMatrixPointerArray),
    MATRICES(SetMatrixTranspose, SetMatrixTransposeArray, SetMatrixTransposePointerArray)
};

// Longer than any call reads
enum { Matrices = 8, Values = Matrices * 16 };
static FLOAT floatValues[Values];
static INT intValues[Values];
static BOOL boolValues[Values];

static void initializeValues(void)
{
    for (int i = 0; i < Values; ++i) {
        floatValues[i] = (i % 5 == 3 ? -1.0f : 1.0f) * ((FLOAT)i + 1.25f);
        intValues[i] = i % 5 == 3 ? -i - 1 : i + 1;
        boolValues[i] = i % 3 != 1;
    }
}

// SetValue of structs, by the declared layout and not by what either provider does. A source is an index into
// floatValues, or Pad for +0. Registers that are not listed must stay untouched.
//
// `wine9` is what Wine 9.0 writes. It has two bugs, which ours must never reproduce:
// - In a column-major matrix inside a struct, it steps from row to row by the columns of the struct that
//   was set instead of those of the matrix. So it takes numbers of other members, and even reads beyond the
//   byte count of the caller, whose memory may end there.
// - Of an array of structs, it writes only the last element, and that to the registers of the first. So the
//   caller's first element is lost, and the registers of the last one keep old values.
enum { Pad = -1, MaxStructRegisters = 7, LastWineSource = 21 };
_Static_assert((int)LastWineSource < (int)Values, "floatValues has all that Wine 9 reads beyond the byte count");

struct RegisterSource { UINT index; int from[4]; };
static const struct StructWrite {
    const char *path;
    UINT bytes, rightCount, wine9Count;
    struct RegisterSource right[MaxStructRegisters], wine9[MaxStructRegisters];
} structWrites[] = {
    {"s", 64, 7, 7,
     {{45, {0, Pad, Pad, Pad}}, {46, {1, 2, 3, Pad}}, {47, {4, 6, Pad, Pad}}, {48, {5, 7, Pad, Pad}},
      {49, {8, 9, Pad, Pad}}, {50, {10, 11, Pad, Pad}}, {51, {12, 13, 14, 15}}},
     {{45, {0, Pad, Pad, Pad}}, {46, {1, 2, 3, Pad}}, {47, {4, 20, Pad, Pad}}, {48, {5, 21, Pad, Pad}},
      {49, {8, 9, Pad, Pad}}, {50, {10, 11, Pad, Pad}}, {51, {12, 13, 14, 15}}}},
    {"s.in", 32, 4, 4,
     {{47, {0, 2, Pad, Pad}}, {48, {1, 3, Pad, Pad}}, {49, {4, 5, Pad, Pad}}, {50, {6, 7, Pad, Pad}}},
     {{47, {0, 8, Pad, Pad}}, {48, {1, 9, Pad, Pad}}, {49, {4, 5, Pad, Pad}}, {50, {6, 7, Pad, Pad}}}},
    {"sa", 48, 6, 3,
     {{52, {0, 1, 2, 3}}, {53, {4, Pad, Pad, Pad}}, {54, {5, Pad, Pad, Pad}},
      {55, {6, 7, 8, 9}}, {56, {10, Pad, Pad, Pad}}, {57, {11, Pad, Pad, Pad}}},
     {{52, {6, 7, 8, 9}}, {53, {10, Pad, Pad, Pad}}, {54, {11, Pad, Pad, Pad}}}}, // 55 to 57 stay untouched
    {"clipStruct", 64, 5, 4,
     {{58, {0, 2, Pad, Pad}}, {59, {1, 3, Pad, Pad}}, {60, {4, 5, Pad, Pad}}, {61, {6, 7, Pad, Pad}},
      {62, {8, 10, Pad, Pad}}},
     {{58, {8, 16, Pad, Pad}}, {59, {9, 17, Pad, Pad}}, {60, {12, 13, Pad, Pad}},
      {61, {14, 15, Pad, Pad}}}} // 62 stays untouched
};

// By stage, and by handle or by path
static struct StructCounts { UINT compared, right, wine9; } structCounts[Stages][2];

static const struct StructWrite *findStructWrite(enum Operation operation, const char *path)
{
    for (UINT i = 0; operation == SetValue && i < COUNT(structWrites); ++i)
        if (!strcmp(structWrites[i].path, path)) return &structWrites[i];
    return NULL;
}

// All registers of both stages. Returns FALSE if a source is not below `limit`.
static BOOL makeImage(Image image, UINT stage, const struct RegisterSource *sources, UINT count, UINT limit)
{
    memset(image, 0x5a, sizeof(Image));
    for (UINT i = 0; i < count; ++i)
        for (UINT j = 0; j < 4; ++j) {
            const int from = sources[i].from[j];
            DWORD *const to = &image[stage][FirstFloat + sources[i].index][j];
            if (from == Pad) *to = 0;
            else if (from < 0 || (UINT)from >= limit) return FALSE;
            else memcpy(to, &floatValues[from], sizeof *to);
        }
    return TRUE;
}

static HRESULT apply(ID3DXConstantTable *to, D3DXHANDLE handle, enum Operation operation, UINT count,
                     const void *value)
{
    IDirect3DDevice9 *const device = &recorder.device;
    const D3DXVECTOR4 *const vectors = (const D3DXVECTOR4 *)floatValues;
    const D3DXMATRIX *const matrices = (const D3DXMATRIX *)floatValues;
    const D3DXMATRIX *pointers[Matrices]; // neither adjacent nor in the order of memory
    for (UINT i = 0; i < Matrices; ++i) pointers[i] = &matrices[(Matrices - 1 - i) * 3 % Matrices];

    switch (operation) {
    case SetDefaults: return to->lpVtbl->SetDefaults(to, device);
    case SetValue: return to->lpVtbl->SetValue(to, device, handle, value, count);
    case SetBool: return to->lpVtbl->SetBool(to, device, handle, TRUE);
    case SetBoolArray: return to->lpVtbl->SetBoolArray(to, device, handle, boolValues, count);
    case SetInt: return to->lpVtbl->SetInt(to, device, handle, -7);
    case SetIntArray: return to->lpVtbl->SetIntArray(to, device, handle, intValues, count);
    case SetFloat: return to->lpVtbl->SetFloat(to, device, handle, 6.0f);
    case SetFloatArray: return to->lpVtbl->SetFloatArray(to, device, handle, floatValues, count);
    case SetVector: return to->lpVtbl->SetVector(to, device, handle, vectors);
    case SetVectorArray: return to->lpVtbl->SetVectorArray(to, device, handle, vectors, count);
    case SetMatrix: return to->lpVtbl->SetMatrix(to, device, handle, matrices);
    case SetMatrixArray: return to->lpVtbl->SetMatrixArray(to, device, handle, matrices, count);
    case SetMatrixPointerArray: return to->lpVtbl->SetMatrixPointerArray(to, device, handle, pointers, count);
    case SetMatrixTranspose: return to->lpVtbl->SetMatrixTranspose(to, device, handle, matrices);
    case SetMatrixTransposeArray: return to->lpVtbl->SetMatrixTransposeArray(to, device, handle, matrices, count);
    case SetMatrixTransposePointerArray:
        return to->lpVtbl->SetMatrixTransposePointerArray(to, device, handle, pointers, count);
    default: return E_UNEXPECTED;
    }
}

static void want(BYTE wanted[Registers], UINT set, UINT first, UINT count)
{
    memset(wanted + firstOf[set] + first, TRUE, count);
}

static BOOL isChanged(const DWORD value[4])
{
    for (UINT i = 0; i < 4; ++i)
        if (value[i] != UNTOUCHED) return TRUE;
    return FALSE;
}

// Do it with both providers, on new registers. `wanted` tells which must change. Returns whether all is well.
static BOOL compareWrite(const struct Shader *shader, enum Operation operation, const char *path, BOOL byPath,
                         UINT count, const void *value, const BYTE wanted[Registers])
{
    static Image images[Providers], right, wine9;
    const struct StructWrite *const structWrite = findStructWrite(operation, path);
    const UINT stage = shader->version >> 16 == 0xfffe ? Vertex : Pixel;
    HRESULT results[Providers];
    BOOL valid = TRUE;
    char what[128];
    if (snprintf(what, sizeof what, "%s, %s(%s%s, %u)", shader->name, operationNames[operation], path,
                 byPath ? " as a string" : "", count) >= (int)sizeof what)
        return FALSE;

    // What is right comes only from the bytes that the call passes. Wine 9 may take any of floatValues.
    if (structWrite && (value != floatValues || count != structWrite->bytes ||
                        !makeImage(right, stage, structWrite->right, structWrite->rightCount, count / 4) ||
                        !makeImage(wine9, stage, structWrite->wine9, structWrite->wine9Count, Values))) {
        printf("%s: structWrites does not fit this call\n", what);
        return FALSE;
    }

    for (int i = 0; i < Providers; ++i) {
        ID3DXConstantTable *const to = reflections[i].table;
        currentProvider = (UINT)i;
        memset(recorder.image, 0x5a, sizeof recorder.image);
        recorder.faults = 0;
        recorder.references = 0;
        const D3DXHANDLE handle = byPath || operation == SetDefaults ? path : to->lpVtbl->GetConstantByName(to, NULL, path);
        results[i] = handle ? apply(to, handle, operation, count, value) : E_HANDLE;
        memcpy(images[i], recorder.image, sizeof images[i]);
        if (results[i] == D3D_OK && !recorder.faults && !recorder.references) continue;
        valid = FALSE;
        if (report()) printf("%s, %s: result %08lx, %u bad device calls, %ld device references left\n", what, names[i],
                             (unsigned long)results[i], recorder.faults, recorder.references);
    }
    if (results[Wine] != results[Ours]) valid = FALSE; // printed above, as one is not D3D_OK

    // This is decided once, for all registers of both stages: a mixture is compared with what is right, and fails.
    const BOOL isWine9 = structWrite && !memcmp(images[Wine], wine9, sizeof wine9);
    for (UINT i = 0; i < Stages; ++i)
        for (UINT j = 0; j < Registers; ++j) {
            const DWORD *const wine = images[Wine][i][j], *const ours = images[Ours][i][j];
            const BOOL expected = i == stage && wanted[j];
            BOOL same;
            if (structWrite)
                same = !memcmp(ours, right[i][j], sizeof right[i][j]) && isChanged(ours) == expected &&
                       !memcmp(wine, isWine9 ? wine9[i][j] : right[i][j], sizeof right[i][j]);
            else same = !memcmp(wine, ours, sizeof images[Wine][i][j]) && isChanged(wine) == expected;
            if (same) continue;
            valid = FALSE;
            if (!report()) continue;
            const UINT set = j >= FirstFloat ? Floats : j >= FirstInt ? Ints : Bools;
            printf("%s, %s %c%u, %s:", what, i == Vertex ? "vertex" : "pixel", setLetters[set], j - firstOf[set],
                   expected ? "must change" : "must not change");
            for (int k = 0; k < Providers; ++k) {
                const DWORD *const found = images[k][i][j];
                printf(" %s", names[k]);
                if (!isChanged(found)) printf(" unchanged");
                else for (UINT l = 0; l < (set == Bools ? 1u : 4u); ++l) printf(" %08lx", (unsigned long)found[l]);
            }
            if (structWrite) {
                printf(" right");
                if (!isChanged(right[i][j])) printf(" unchanged");
                else for (UINT l = 0; l < 4; ++l) printf(" %08lx", (unsigned long)right[i][j][l]);
            }
            printf("\n");
        }
    if (structWrite) {
        struct StructCounts *const counts = &structCounts[stage][!!byPath];
        ++counts->compared;
        if (valid) ++*(isWine9 ? &counts->wine9 : &counts->right);
    }
    return valid;
}

static UINT compareWrites(const struct Shader *shader, UINT *compared)
{
    BYTE wanted[Registers];
    UINT different = 0;

    memset(wanted, FALSE, sizeof wanted);
    for (UINT i = 0; i < shader->constants; ++i)
        if (constants[i].hasDefault) want(wanted, constants[i].set, constants[i].index, constants[i].registers);
    different += !compareWrite(shader, SetDefaults, "", FALSE, 0, NULL, wanted);
    ++*compared;
    if (!shader->constants) return different;

    for (int byPath = 0; byPath < 2; ++byPath) {
        for (UINT i = 0; i < COUNT(constants); ++i) {
            const struct Constant *const constant = &constants[i];
            if (constant->set == D3DXRS_SAMPLER) continue;
            const void *const value = constant->type->type == D3DXPT_INT ? (const void *)intValues
                                      : constant->type->type == D3DXPT_BOOL ? (const void *)boolValues
                                                                            : (const void *)floatValues;
            memset(wanted, FALSE, sizeof wanted);
            want(wanted, constant->set, constant->index, constant->registers);
            different += !compareWrite(shader, SetValue, constant->name, byPath, bytesOf(constant->type), value, wanted);
            ++*compared;
        }
        for (UINT i = 0; i < COUNT(writes); ++i) {
            const struct Write *const write = &writes[i];
            memset(wanted, FALSE, sizeof wanted);
            want(wanted, write->set, write->first, write->registers);
            different += !compareWrite(shader, write->operation, write->path, byPath, write->count, floatValues, wanted);
            ++*compared;
        }
    }
    return different;
}

// --- all --------------------------------------------------------------------------------

// The export, or null if it is missing or some other module's code
static GetTable findExport(HMODULE module, const char *provider)
{
    HMODULE owner = NULL;
    void *const address = (void *)GetProcAddress(module, "D3DXGetShaderConstantTable");
    const DWORD flags = GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT;
    if (address && GetModuleHandleExA(flags, address, &owner) && owner == module) return (GetTable)address;
    printf("constants, %s: D3DXGetShaderConstantTable is %s\n", provider, address ? "forwarded" : "missing");
    return NULL;
}

// Calls that must fail: without a table in the shader, or with null arguments
static UINT compareRefusals(const GetTable getTable[Providers])
{
    static const DWORD vertexCode[] = {0xfffe0300, 0x0001fffe, MAKEFOURCC('T', 'E', 'S', 'T'), DCL_POSITION, 0x900f0000,
                                       DCL_POSITION, 0xe00f0000, 0x02000001, 0xe00f0000, 0x90e40000, 0x0000ffff};
    static const DWORD pixelCode[] = {0xffff0300, 0x02000001, 0x800f0800, 0xa0e40000, 0x0000ffff};
    static const char *const outputs[] = {"null", "not written", "an object"};
    build(&shaders[0]);
    const struct { const char *name; const DWORD *code; BOOL output; } calls[] = {
        {"vs_3_0 without CTAB", vertexCode, TRUE}, {"ps_3_0 without CTAB", pixelCode, TRUE},
        {"null shader", NULL, TRUE}, {"null output", tokens, FALSE}, {"null shader and output", NULL, FALSE}
    };
    UINT different = 0;
    for (UINT i = 0; i < COUNT(calls); ++i) {
        ID3DXConstantTable *const preset = (ID3DXConstantTable *)&recorder; // only compared
        HRESULT results[Providers];
        UINT output[Providers];
        for (int j = 0; j < Providers; ++j) {
            ID3DXConstantTable *out = preset;
            results[j] = getTable[j](calls[i].code, calls[i].output ? &out : NULL);
            output[j] = !out ? 0 : out == preset ? 1 : 2;
        }
        if (FAILED(results[Wine]) && results[Wine] == results[Ours] && output[Wine] == output[Ours] && output[Wine] != 2)
            continue;
        ++different;
        printf("%s: must fail alike, wine %08lx and output %s, ours %08lx and output %s\n", calls[i].name,
               (unsigned long)results[Wine], outputs[output[Wine]], (unsigned long)results[Ours],
               outputs[output[Ours]]);
    }
    printf("constant table refusals: %u calls, %u different\n", (UINT)COUNT(calls), different);
    return different;
}

static UINT compareShader(const GetTable getTable[Providers], const struct Shader *shader)
{
    static DWORD copies[Providers][MaxTokens];
    const DWORD *const sources[Providers] = {copies[Wine], copies[Ours]};
    HRESULT results[Providers];
    UINT described = 0, written = 0, different = 0;
    build(shader);
    for (int i = 0; i < Providers; ++i) {
        memcpy(copies[i], tokens, tokenCount * sizeof *tokens);
        reflections[i].table = NULL;
        results[i] = getTable[i](copies[i], &reflections[i].table);
        memset(copies[i], 0xcc, sizeof copies[i]); // The table must not depend on the shader.
    }
    const BOOL created = results[Wine] == D3D_OK && results[Ours] == D3D_OK && reflections[Wine].table &&
                         reflections[Ours].table;
    if (!created) {
        ++different;
        printf("%s, %u constants: wine %08lx and %p, ours %08lx and %p\n", shader->name, shader->constants,
               (unsigned long)results[Wine], (void *)reflections[Wine].table, (unsigned long)results[Ours],
               (void *)reflections[Ours].table);
    } else {
        different += compareObjects(shader, sources);
        different += compareReflections(shader, &described);
        different += compareWrites(shader, &written);
    }
    for (int i = 0; i < Providers; ++i) {
        ID3DXConstantTable *const from = reflections[i].table;
        const ULONG references = results[i] == D3D_OK && from ? from->lpVtbl->Release(from) : 0;
        reflections[i].table = NULL;
        if (!references) continue;
        ++different;
        printf("%s, %s: %lu references of the table are left\n", shader->name, names[i], references);
    }
    printf("constant table of %s: %u bytes, %u constants, %u descriptions, %u writes, %u different\n", shader->name,
           tableSize, shader->constants, described, written, different);
    return different;
}

// Returns how many comparisons fail. The caller has checked what the modules are.
UINT compareConstantTables(HMODULE wine, HMODULE ours)
{
    const GetTable getTable[Providers] = {findExport(wine, names[Wine]), findExport(ours, names[Ours])};
    UINT different = 0;
    if (!getTable[Wine] || !getTable[Ours]) return 1;
    initializeDevice();
    initializeValues();
    different += compareRefusals(getTable);
    for (UINT i = 0; i < COUNT(shaders); ++i) different += compareShader(getTable, &shaders[i]);

    for (int i = 0; i < Providers; ++i) {
        printf("device calls, %s:", names[i]);
        for (UINT stage = 0; stage < Stages; ++stage)
            for (UINT set = 0; set < Sets; ++set) {
                const UINT calls = slotCalls[i][stage][set];
                printf(" %s %c %u", stage == Vertex ? "vertex" : "pixel", setLetters[set], calls);
                if (calls) continue;
                printf(" (must be called)");
                ++different;
            }
        printf("\n");
    }

    UINT quirks = 0;
    for (UINT stage = 0; stage < Stages; ++stage)
        for (UINT byPath = 0; byPath < 2; ++byPath) {
            const struct StructCounts *const counts = &structCounts[stage][byPath];
            printf("SetValue of structs, %s, by %s: %u compared, %u right in wine, %u exact Wine 9 quirks, %u failed",
                   stage == Vertex ? "vertex" : "pixel", byPath ? "name" : "handle", counts->compared, counts->right,
                   counts->wine9, counts->compared - counts->right - counts->wine9);
            quirks += counts->wine9;
            if (counts->compared != COUNT(structWrites)) {
                printf(" (must compare %u)", (UINT)COUNT(structWrites));
                ++different;
            }
            printf("\n");
        }
    printf("constant tables: %u different, and %u known Wine 9 quirks of SetValue\n", different, quirks);
    return different;
}
