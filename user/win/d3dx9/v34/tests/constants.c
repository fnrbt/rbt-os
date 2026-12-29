// D3DXGetShaderConstantTable and ID3DXConstantTable on synthetic shaders, as part of the consumer in
// consumer.c, which owns the process heap and checks it for leaks. testConstants returns 0 or the failing
// line. When a table of cases is involved, the line alone does not name the case. The expected
// descriptors and registers were worked out by hand.
//
// The device is a fake that records registers. Slots of methods that D3DX has no reason to call are null.
#define CONST_VTABLE
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3dx9.h>

#define CHECK(condition) do { if (!(condition)) return __LINE__; } while (0)
#define RUN(call) do { const int line = (call); if (line) return line; } while (0)
#define COUNT(array) (sizeof(array) / sizeof *(array))
#define CALL(object, method, ...) ((object)->lpVtbl->method((object) __VA_OPT__(,) __VA_ARGS__))
#define INVALID_DATA ((HRESULT)D3DXERR_INVALIDDATA)
#define FAILURE D3DERR_DRIVERINTERNALERROR // what a failing method returns

int testConstants(void);

_Static_assert(sizeof(D3DXMATRIX) == 64 && sizeof(D3DXVECTOR4) == 16, "packed floats");

// --- a fake device ------------------------------------------------------------------

enum { Vertex, Pixel, Stages };
enum { Floats, Ints, Bools, Files, Registers = 40 };

union Cell { DWORD bits; FLOAT f; INT i; };

static struct {
    IDirect3DDevice9 iface;
    UINT failing; // the number of the call that fails, or 0
    // Recorded
    UINT calls;
    BOOL misused;
    BOOL written[Stages][Files][Registers];
    union Cell cells[Stages][Files][Registers][4]; // a bool is only the first cell
} device;

static void forget(void)
{
    device.failing = device.calls = 0;
    device.misused = FALSE;
    for (UINT s = 0; s < Stages; ++s)
        for (UINT f = 0; f < Files; ++f)
            for (UINT r = 0; r < Registers; ++r) device.written[s][f][r] = FALSE;
}

static HRESULT record(const IDirect3DDevice9 *self, UINT stage, UINT file, UINT first, const void *data, UINT count)
{
    const UINT width = file == Bools ? 1 : 4;
    const BYTE *bytes = data;
    if (self != &device.iface || !data || !count || first >= Registers || count > Registers - first) {
        device.misused = TRUE;
        return D3DERR_INVALIDCALL;
    }
    if (++device.calls == device.failing) return FAILURE;
    for (UINT r = first; r < first + count; ++r) {
        device.written[stage][file][r] = TRUE;
        for (UINT i = 0; i < width; ++i, bytes += 4)
            device.cells[stage][file][r][i].bits =
                bytes[0] | (DWORD)bytes[1] << 8 | (DWORD)bytes[2] << 16 | (DWORD)bytes[3] << 24;
    }
    return D3D_OK;
}

static HRESULT WINAPI vertexF(IDirect3DDevice9 *self, UINT first, const float *data, UINT count)
{
    return record(self, Vertex, Floats, first, data, count);
}
static HRESULT WINAPI vertexI(IDirect3DDevice9 *self, UINT first, const int *data, UINT count)
{
    return record(self, Vertex, Ints, first, data, count);
}
static HRESULT WINAPI vertexB(IDirect3DDevice9 *self, UINT first, const BOOL *data, UINT count)
{
    return record(self, Vertex, Bools, first, data, count);
}
static HRESULT WINAPI pixelF(IDirect3DDevice9 *self, UINT first, const float *data, UINT count)
{
    return record(self, Pixel, Floats, first, data, count);
}
static HRESULT WINAPI pixelI(IDirect3DDevice9 *self, UINT first, const int *data, UINT count)
{
    return record(self, Pixel, Ints, first, data, count);
}
static HRESULT WINAPI pixelB(IDirect3DDevice9 *self, UINT first, const BOOL *data, UINT count)
{
    return record(self, Pixel, Bools, first, data, count);
}

static const IDirect3DDevice9Vtbl deviceMethods = {
    .SetVertexShaderConstantF = vertexF, .SetVertexShaderConstantI = vertexI, .SetVertexShaderConstantB = vertexB,
    .SetPixelShaderConstantF = pixelF, .SetPixelShaderConstantI = pixelI, .SetPixelShaderConstantB = pixelB
};

// These registers were written as expected. Forget them, so that clean() finds any others.
static BOOL tookFloats(UINT stage, UINT first, UINT count, const FLOAT *expected)
{
    for (UINT r = first; r < first + count; ++r) {
        if (!device.written[stage][Floats][r]) return FALSE;
        for (UINT i = 0; i < 4; ++i)
            if (device.cells[stage][Floats][r][i].f != *expected++) return FALSE;
        device.written[stage][Floats][r] = FALSE;
    }
    return TRUE;
}

static BOOL tookInts(UINT stage, UINT file, UINT first, UINT count, const INT *expected)
{
    for (UINT r = first; r < first + count; ++r) {
        if (!device.written[stage][file][r]) return FALSE;
        for (UINT i = 0; i < (file == Bools ? 1u : 4u); ++i)
            if (device.cells[stage][file][r][i].i != *expected++) return FALSE;
        device.written[stage][file][r] = FALSE;
    }
    return TRUE;
}

static BOOL clean(void)
{
    for (UINT s = 0; s < Stages; ++s)
        for (UINT f = 0; f < Files; ++f)
            for (UINT r = 0; r < Registers; ++r)
                if (device.written[s][f][r]) return FALSE;
    return !device.misused;
}

// --- shaders ------------------------------------------------------------------------

#define VS3 0xfffe0300u
#define PS3 0xffff0300u
#define END 0x0000ffffu
#define CTAB 0x42415443u
#define COMMENT(length) ((DWORD)(length) << 16 | 0xfffeu)

enum { HeaderWords = 7, InfoWords = 5, PayloadWords = 768, CodeWords = PayloadWords + 32 };

// The table under construction: what follows CTAB in the comment. Offsets are in bytes from its start.
static struct {
    DWORD words[PayloadWords];
    UINT length; // in words
    UINT added;  // constants
} payload;

static DWORD code[CodeWords];

static DWORD put(DWORD word)
{
    const UINT at = payload.length;
    if (at < PayloadWords) payload.words[payload.length++] = word;
    return at * 4;
}

static DWORD putText(const char *text)
{
    const DWORD at = payload.length * 4;
    for (BOOL more = TRUE; more;) {
        DWORD word = 0;
        for (UINT i = 0; i < 4 && more; ++i) {
            word |= (DWORD)(BYTE)*text << 8 * i;
            more = *text++ != 0;
        }
        put(word);
    }
    return at;
}

static DWORD putFloats(const FLOAT *values, UINT count)
{
    const DWORD at = payload.length * 4;
    for (UINT i = 0; i < count; ++i) {
        const union Cell cell = {.f = values[i]};
        put(cell.bits);
    }
    return at;
}

static DWORD putType(DWORD class, DWORD type, DWORD rows, DWORD columns, DWORD elements, DWORD members, DWORD info)
{
    const DWORD at = put(class | type << 16);
    put(rows | columns << 16);
    put(elements | members << 16);
    put(info);
    return at;
}

// Two members, of which the names are put first
static DWORD putMembers(const char *name0, DWORD type0, const char *name1, DWORD type1)
{
    const DWORD text0 = putText(name0), text1 = putText(name1), at = put(text0);
    put(type0);
    put(text1);
    put(type1);
    return at;
}

static void begin(DWORD version, UINT constants)
{
    for (UINT i = 0; i < PayloadWords; ++i) payload.words[i] = 0;
    payload.length = HeaderWords + constants * InfoWords;
    payload.added = 0;
    const DWORD creator = putText("synthetic"), target = putText(version == VS3 ? "vs_3_0" : "ps_3_0");
    payload.words[0] = HeaderWords * 4;
    payload.words[1] = creator;
    payload.words[2] = version;
    payload.words[3] = constants;
    payload.words[4] = HeaderWords * 4; // the first constant
    payload.words[6] = target;
}

static void constant(const char *name, DWORD set, DWORD index, DWORD count, DWORD type, DWORD defaults)
{
    const DWORD text = putText(name);
    DWORD *const info = payload.words + HeaderWords + payload.added++ * InfoWords;
    info[0] = text;
    info[1] = set | index << 16;
    info[2] = count;
    info[3] = type;
    info[4] = defaults;
}

// A whole shader around the payload. A comment before it has CTAB and END where they mean nothing.
// If `late`, a declaration is before it, too.
static void assemble(DWORD version, BOOL late, BOOL withTable)
{
    static const DWORD comment[] = {COMMENT(3), 0x54584554, CTAB, END};
    static const DWORD input[] = {0x0200001f, 0x80000000, 0x900f0000}; // dcl_position v0
    static const DWORD vertex[] = {0x0200001f, 0x80000000, 0xe00f0000, 0x02000001, 0xe00f0000, 0x90e40000, END};
    static const DWORD pixel[] = {0x02000001, 0x800f0800, 0xa0e40000, END}; // mov oC0, c0
    UINT at = 0;
    code[at++] = version;
    for (UINT i = 0; i < COUNT(comment); ++i) code[at++] = comment[i];
    if (version == VS3 && late)
        for (UINT i = 0; i < COUNT(input); ++i) code[at++] = input[i];
    if (withTable) {
        code[at++] = COMMENT(payload.length + 1);
        code[at++] = CTAB;
        for (UINT i = 0; i < payload.length; ++i) code[at++] = payload.words[i];
    }
    if (version == VS3 && !late)
        for (UINT i = 0; i < COUNT(input); ++i) code[at++] = input[i];
    if (version == VS3)
        for (UINT i = 0; i < COUNT(vertex); ++i) code[at++] = vertex[i];
    else
        for (UINT i = 0; i < COUNT(pixel); ++i) code[at++] = pixel[i];
    while (at < CodeWords) code[at++] = END;
}

// The shader is gone when this returns. `*out` starts as garbage.
static HRESULT open(DWORD version, BOOL late, ID3DXConstantTable **out)
{
    assemble(version, late, TRUE);
    *out = (void *)&device;
    const HRESULT hr = D3DXGetShaderConstantTable(code, out);
    for (UINT i = 0; i < CodeWords; ++i) code[i] = 0xcccccccc;
    return hr;
}

// --- the table of most tests -----------------------------------------------------------

enum { Constants = 16 };

// Registers of the defaults. Those of `path` include one that is clipped.
static const FLOAT gainDefault[] = {1.5f, 0, 0, 0};
static const FLOAT pathDefault[] = {1, 2, 3, 0, 4, 5, 6, 0, 7, 8, 9, 0, 10, 11, 12, 0};
static const FLOAT lightsDefault[] = {
    20, 21, 22, 0, 23, 0, 0, 0, 24, 25, 0, 0, 26, 27, 0, 0,
    30, 31, 32, 0, 33, 0, 0, 0, 34, 35, 0, 0, 36, 37, 0, 0
};
static const INT loopDefault[] = {5, 0, 1, 0}, flagsDefault[] = {1, 0, 1};

// struct { float3 pos; struct { float range; float2 cone[2]; } shape; } lights[2];
static DWORD putLights(void)
{
    const DWORD range = putType(D3DXPC_SCALAR, D3DXPT_FLOAT, 1, 1, 1, 0, 0);
    const DWORD cone = putType(D3DXPC_VECTOR, D3DXPT_FLOAT, 1, 2, 2, 0, 0);
    const DWORD pos = putType(D3DXPC_VECTOR, D3DXPT_FLOAT, 1, 3, 1, 0, 0);
    const DWORD inner = putMembers("range", range, "cone", cone);
    const DWORD shape = putType(D3DXPC_STRUCT, D3DXPT_VOID, 1, 5, 1, 2, inner);
    const DWORD outer = putMembers("pos", pos, "shape", shape);
    return putType(D3DXPC_STRUCT, D3DXPT_VOID, 1, 8, 2, 2, outer);
}

static void build(DWORD version)
{
    begin(version, Constants);
    const DWORD real = putType(D3DXPC_SCALAR, D3DXPT_FLOAT, 1, 1, 1, 0, 0);
    const DWORD whole = putType(D3DXPC_SCALAR, D3DXPT_INT, 1, 1, 1, 0, 0);
    const DWORD truth = putType(D3DXPC_SCALAR, D3DXPT_BOOL, 1, 1, 1, 0, 0);
    const DWORD gain = putFloats(gainDefault, COUNT(gainDefault));
    const DWORD path = putFloats(pathDefault, COUNT(pathDefault));
    const DWORD lights = putFloats(lightsDefault, COUNT(lightsDefault));
    const DWORD loop = payload.length * 4;
    for (UINT i = 0; i < COUNT(loopDefault); ++i) put((DWORD)loopDefault[i]);
    const DWORD flags = payload.length * 4;
    for (UINT i = 0; i < COUNT(flagsDefault); ++i) put((DWORD)flagsDefault[i]);

    constant("gain", D3DXRS_FLOAT4, 0, 1, real, gain);
    constant("tint", D3DXRS_FLOAT4, 1, 1, putType(D3DXPC_VECTOR, D3DXPT_FLOAT, 1, 3, 1, 0, 0), 0);
    constant("path", D3DXRS_FLOAT4, 2, 3, putType(D3DXPC_VECTOR, D3DXPT_FLOAT, 1, 3, 4, 0, 0), path);
    constant("rowm", D3DXRS_FLOAT4, 5, 3, putType(D3DXPC_MATRIX_ROWS, D3DXPT_FLOAT, 3, 2, 1, 0, 0), 0);
    constant("colm", D3DXRS_FLOAT4, 8, 2, putType(D3DXPC_MATRIX_COLUMNS, D3DXPT_FLOAT, 3, 2, 1, 0, 0), 0);
    constant("clip", D3DXRS_FLOAT4, 10, 3, putType(D3DXPC_MATRIX_COLUMNS, D3DXPT_FLOAT, 4, 4, 1, 0, 0), 0);
    constant("cols", D3DXRS_FLOAT4, 13, 6, putType(D3DXPC_MATRIX_COLUMNS, D3DXPT_FLOAT, 2, 3, 2, 0, 0), 0);
    constant("lights", D3DXRS_FLOAT4, 19, 8, putLights(), lights);
    constant("loop", D3DXRS_INT4, 0, 1, whole, loop);
    constant("steps", D3DXRS_INT4, 1, 1, putType(D3DXPC_VECTOR, D3DXPT_INT, 1, 3, 1, 0, 0), 0);
    constant("flags", D3DXRS_BOOL, 2, 3, putType(D3DXPC_SCALAR, D3DXPT_BOOL, 1, 1, 3, 0, 0), flags);
    constant("on", D3DXRS_BOOL, 0, 1, truth, 0);
    constant("tex", D3DXRS_SAMPLER, 3, 1, putType(D3DXPC_OBJECT, D3DXPT_SAMPLER2D, 1, 1, 1, 0, 0), 0);
    constant("whole", D3DXRS_FLOAT4, 27, 1, whole, 0);
    constant("truth", D3DXRS_FLOAT4, 28, 1, truth, 0);
    constant("rows", D3DXRS_FLOAT4, 29, 4, putType(D3DXPC_MATRIX_ROWS, D3DXPT_FLOAT, 2, 3, 2, 0, 0), 0);
}

// --- the object -----------------------------------------------------------------------

static BOOL sameText(const char *a, const char *b)
{
    if (!a || !b) return FALSE;
    while (*a && *a == *b) ++a, ++b;
    return *a == *b;
}

static BOOL holdsPayload(ID3DXConstantTable *table)
{
    const BYTE *const copy = CALL(table, GetBufferPointer), *const original = (const BYTE *)payload.words;
    if (!copy || copy == original || CALL(table, GetBufferSize) != payload.length * 4) return FALSE;
    for (UINT i = 0; i < payload.length * 4; ++i)
        if (copy[i] != original[i]) return FALSE;
    return TRUE;
}

static int testObject(void)
{
    static const GUID iids[] = {
        {0x00000000, 0x0000, 0x0000, {0xc0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46}}, // IUnknown
        {0x8ba5fb08, 0x5195, 0x40e2, {0xac, 0x58, 0x0d, 0x98, 0x9c, 0x3a, 0x01, 0x02}}, // ID3DXBuffer
        {0x9dca3190, 0x38b9, 0x4fc3, {0x92, 0xe3, 0x39, 0xc6, 0xdd, 0xfb, 0x35, 0x8b}}  // ID3DXConstantTable
    };
    static const GUID other = {0x9dca3190, 0x38b9, 0x4fc3, {0x92, 0xe3, 0x39, 0xc6, 0xdd, 0xfb, 0x35, 0x8c}};
    for (UINT i = 0; i < 4; ++i) {
        const DWORD version = i & 1 ? PS3 : VS3;
        ID3DXConstantTable *table;
        D3DXCONSTANTTABLE_DESC desc;
        build(version);
        CHECK(payload.length < PayloadWords && payload.added == Constants);
        CHECK(open(version, i >= 2, &table) == D3D_OK && table && table != (void *)&device);
        CHECK(holdsPayload(table));
        CHECK(CALL(table, GetDesc, &desc) == D3D_OK);
        CHECK(sameText(desc.Creator, "synthetic") && desc.Version == version && desc.Constants == Constants);
        CHECK(CALL(table, GetDesc, NULL) == D3DERR_INVALIDCALL);

        CHECK(CALL(table, AddRef) == 2 && CALL(table, Release) == 1);
        for (UINT j = 0; j < COUNT(iids); ++j) {
            void *same = NULL;
            CHECK(CALL(table, QueryInterface, &iids[j], &same) == S_OK && same == table);
            CHECK(CALL(table, AddRef) == 3 && CALL(table, Release) == 2 && CALL(table, Release) == 1);
        }
        void *none = table;
        CHECK(CALL(table, QueryInterface, &other, &none) == E_NOINTERFACE && !none);
        // It lives until its last reference.
        CHECK(CALL(table, AddRef) == 2 && CALL(table, Release) == 1 && holdsPayload(table));
        CHECK(CALL(table, Release) == 0);
    }
    return 0;
}

// --- descriptors and handles ------------------------------------------------------------

// The default value is `offset` bytes after that of the constant `root`, or null without one.
static const struct {
    const char *path, *name;
    UINT set, index, count, class, type, rows, columns, elements, members, bytes;
    const char *root;
    UINT offset;
} descriptors[] = {
#define F D3DXRS_FLOAT4
#define REAL D3DXPT_FLOAT
    {"gain", "gain", F, 0, 1, D3DXPC_SCALAR, REAL, 1, 1, 1, 0, 4, "gain", 0},
    {"tint", "tint", F, 1, 1, D3DXPC_VECTOR, REAL, 1, 3, 1, 0, 12, NULL, 0},
    {"path", "path", F, 2, 3, D3DXPC_VECTOR, REAL, 1, 3, 4, 0, 48, "path", 0},
    {"path[2]", "path", F, 4, 1, D3DXPC_VECTOR, REAL, 1, 3, 1, 0, 12, "path", 32},
    {"rowm", "rowm", F, 5, 3, D3DXPC_MATRIX_ROWS, REAL, 3, 2, 1, 0, 24, NULL, 0},
    {"colm", "colm", F, 8, 2, D3DXPC_MATRIX_COLUMNS, REAL, 3, 2, 1, 0, 24, NULL, 0},
    {"clip", "clip", F, 10, 3, D3DXPC_MATRIX_COLUMNS, REAL, 4, 4, 1, 0, 64, NULL, 0},
    {"cols", "cols", F, 13, 6, D3DXPC_MATRIX_COLUMNS, REAL, 2, 3, 2, 0, 48, NULL, 0},
    {"cols[1]", "cols", F, 16, 3, D3DXPC_MATRIX_COLUMNS, REAL, 2, 3, 1, 0, 24, NULL, 0},
    {"lights", "lights", F, 19, 8, D3DXPC_STRUCT, D3DXPT_VOID, 1, 8, 2, 2, 64, "lights", 0},
    {"lights[0].shape", "shape", F, 20, 3, D3DXPC_STRUCT, D3DXPT_VOID, 1, 5, 1, 2, 20, "lights", 16},
    {"lights[1]", "lights", F, 23, 4, D3DXPC_STRUCT, D3DXPT_VOID, 1, 8, 1, 2, 32, "lights", 64},
    {"lights[1].pos", "pos", F, 23, 1, D3DXPC_VECTOR, REAL, 1, 3, 1, 0, 12, "lights", 64},
    {"lights[1].shape", "shape", F, 24, 3, D3DXPC_STRUCT, D3DXPT_VOID, 1, 5, 1, 2, 20, "lights", 80},
    {"lights[1].shape.range", "range", F, 24, 1, D3DXPC_SCALAR, REAL, 1, 1, 1, 0, 4, "lights", 80},
    {"lights[1].shape.cone", "cone", F, 25, 2, D3DXPC_VECTOR, REAL, 1, 2, 2, 0, 16, "lights", 96},
    {"lights[1].shape.cone[1]", "cone", F, 26, 1, D3DXPC_VECTOR, REAL, 1, 2, 1, 0, 8, "lights", 112},
    {"loop", "loop", D3DXRS_INT4, 0, 1, D3DXPC_SCALAR, D3DXPT_INT, 1, 1, 1, 0, 4, "loop", 0},
    {"steps", "steps", D3DXRS_INT4, 1, 1, D3DXPC_VECTOR, D3DXPT_INT, 1, 3, 1, 0, 12, NULL, 0},
    {"flags", "flags", D3DXRS_BOOL, 2, 3, D3DXPC_SCALAR, D3DXPT_BOOL, 1, 1, 3, 0, 12, "flags", 0},
    {"flags[2]", "flags", D3DXRS_BOOL, 4, 1, D3DXPC_SCALAR, D3DXPT_BOOL, 1, 1, 1, 0, 4, "flags", 8},
    {"on", "on", D3DXRS_BOOL, 0, 1, D3DXPC_SCALAR, D3DXPT_BOOL, 1, 1, 1, 0, 4, NULL, 0},
    {"tex", "tex", D3DXRS_SAMPLER, 3, 1, D3DXPC_OBJECT, D3DXPT_SAMPLER2D, 1, 1, 1, 0, 4, NULL, 0},
    {"whole", "whole", F, 27, 1, D3DXPC_SCALAR, D3DXPT_INT, 1, 1, 1, 0, 4, NULL, 0},
    {"truth", "truth", F, 28, 1, D3DXPC_SCALAR, D3DXPT_BOOL, 1, 1, 1, 0, 4, NULL, 0},
    {"rows", "rows", F, 29, 4, D3DXPC_MATRIX_ROWS, REAL, 2, 3, 2, 0, 48, NULL, 0},
    {"rows[1]", "rows", F, 31, 2, D3DXPC_MATRIX_ROWS, REAL, 2, 3, 1, 0, 24, NULL, 0}
#undef F
#undef REAL
};

static int testDescriptors(ID3DXConstantTable *table)
{
    D3DXCONSTANT_DESC desc, root;
    UINT count;
    for (UINT i = 0; i < COUNT(descriptors); ++i) {
        const D3DXHANDLE handle = CALL(table, GetConstantByName, NULL, descriptors[i].path);
        CHECK(handle && CALL(table, GetConstantByName, NULL, descriptors[i].path) == handle);
        // A name is as good as a handle.
        for (UINT j = 0; j < 2; ++j) {
            count = 1;
            CHECK(CALL(table, GetConstantDesc, j ? descriptors[i].path : handle, &desc, &count) == D3D_OK);
            CHECK(count == 1 && sameText(desc.Name, descriptors[i].name));
            CHECK((UINT)desc.RegisterSet == descriptors[i].set && desc.RegisterIndex == descriptors[i].index);
            CHECK(desc.RegisterCount == descriptors[i].count);
            CHECK((UINT)desc.Class == descriptors[i].class && (UINT)desc.Type == descriptors[i].type);
            CHECK(desc.Rows == descriptors[i].rows && desc.Columns == descriptors[i].columns);
            CHECK(desc.Elements == descriptors[i].elements && desc.StructMembers == descriptors[i].members);
            CHECK(desc.Bytes == descriptors[i].bytes);
            if (!descriptors[i].root) {
                CHECK(!desc.DefaultValue);
                continue;
            }
            count = 1;
            CHECK(CALL(table, GetConstantDesc, descriptors[i].root, &root, &count) == D3D_OK && root.DefaultValue);
            CHECK(desc.DefaultValue == (const BYTE *)root.DefaultValue + descriptors[i].offset);
        }
    }
    // An element without any register left
    count = 1;
    CHECK(CALL(table, GetConstantDesc, "path[3]", &desc, &count) == D3D_OK && desc.RegisterCount == 0);
    CHECK(CALL(table, GetConstantDesc, NULL, &desc, &count) == D3DERR_INVALIDCALL);
    CHECK(CALL(table, GetConstantDesc, "none", &desc, &count) == D3DERR_INVALIDCALL);

    CHECK(CALL(table, GetSamplerIndex, "tex") == 3);
    CHECK(CALL(table, GetSamplerIndex, CALL(table, GetConstantByName, NULL, "tex")) == 3);
    CHECK(CALL(table, GetSamplerIndex, "gain") == (UINT)-1 && CALL(table, GetSamplerIndex, "none") == (UINT)-1);
    return 0;
}

static int testHandles(ID3DXConstantTable *table)
{
    static const char *const names[Constants] = {
        "gain", "tint", "path", "rowm", "colm", "clip", "cols", "lights",
        "loop", "steps", "flags", "on", "tex", "whole", "truth", "rows"
    };
    static const char *const wrong[] = {
        "", "light", "lightsx", "Lights", "none", "pos", "lights[2]", "lights[1].none", "lights[1].shape.pos",
        "lights[1].shape.cone[2]", "path[4]", "tint.x"
    };
    for (UINT i = 0; i < Constants; ++i) {
        const D3DXHANDLE handle = CALL(table, GetConstant, NULL, i);
        CHECK(handle && handle == CALL(table, GetConstantByName, NULL, names[i]));
        for (UINT j = 0; j < i; ++j) CHECK(handle != CALL(table, GetConstant, NULL, j));
    }
    CHECK(!CALL(table, GetConstant, NULL, Constants) && !CALL(table, GetConstant, NULL, MAXDWORD));
    for (UINT i = 0; i < COUNT(wrong); ++i) CHECK(!CALL(table, GetConstantByName, NULL, wrong[i]));
    CHECK(!CALL(table, GetConstantByName, NULL, NULL));

    // Every way to a part gives the same handle.
    const D3DXHANDLE lights = CALL(table, GetConstantByName, NULL, "lights");
    const D3DXHANDLE first = CALL(table, GetConstantElement, lights, 0);
    const D3DXHANDLE second = CALL(table, GetConstantElement, lights, 1);
    CHECK(first && second && first != second && second != lights);
    CHECK(second == CALL(table, GetConstantByName, NULL, "lights[1]"));
    CHECK(!CALL(table, GetConstantElement, lights, 2) && !CALL(table, GetConstantElement, lights, MAXDWORD));
    CHECK(!CALL(table, GetConstantElement, NULL, 0));

    const D3DXHANDLE shape = CALL(table, GetConstant, second, 1);
    CHECK(shape && shape != CALL(table, GetConstant, first, 1) && !CALL(table, GetConstant, second, 2));
    CHECK(shape == CALL(table, GetConstantByName, second, "shape"));
    CHECK(shape == CALL(table, GetConstantByName, NULL, "lights[1].shape"));
    CHECK(!CALL(table, GetConstantByName, second, "range") && !CALL(table, GetConstantByName, second, "gain"));
    const D3DXHANDLE cone = CALL(table, GetConstantByName, shape, "cone");
    CHECK(cone && cone == CALL(table, GetConstant, shape, 1));
    CHECK(CALL(table, GetConstantElement, cone, 1) == CALL(table, GetConstantByName, second, "shape.cone[1]"));
    CHECK(CALL(table, GetConstantElement, cone, 1) == CALL(table, GetConstantByName, NULL, "lights[1].shape.cone[1]"));

    // What is not an array is its own only element.
    const D3DXHANDLE tint = CALL(table, GetConstantByName, NULL, "tint");
    CHECK(CALL(table, GetConstantElement, tint, 0) == tint && !CALL(table, GetConstantElement, tint, 1));
    return 0;
}

// --- setters --------------------------------------------------------------------------

#define SET(method, ...) CALL(table, method, &device.iface, __VA_ARGS__)

// The call succeeds and writes these registers of the shader's stage and no others.
#define FLOATS(call, first, count, ...) do { \
    static const FLOAT expected[] = {__VA_ARGS__}; \
    _Static_assert(COUNT(expected) == (count) * 4, "whole registers"); \
    forget(); \
    CHECK((call) == D3D_OK && tookFloats(stage, first, count, expected) && clean()); \
} while (0)
#define INTS(call, first, ...) do { \
    static const INT expected[] = {__VA_ARGS__}; \
    _Static_assert(COUNT(expected) == 4, "one register"); \
    forget(); \
    CHECK((call) == D3D_OK && tookInts(stage, Ints, first, 1, expected) && clean()); \
} while (0)
#define BOOLS(call, first, ...) do { \
    static const INT expected[] = {__VA_ARGS__}; \
    forget(); \
    CHECK((call) == D3D_OK && tookInts(stage, Bools, first, COUNT(expected), expected) && clean()); \
} while (0)

static const FLOAT ramp[] = {1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12};
static const INT counting[] = {1, 2, 3, 4, 5, 6};
static const D3DXVECTOR4 vectors[] = {{1, 2, 3, 4}, {5, 6, 7, 8}, {9, 10, 11, 12}, {13, 14, 15, 16}};
// Row r and column c of the first are the digits of its value. The second has 100 more.
static D3DXMATRIX matrices[2];
static const D3DXMATRIX *const reversed[] = {&matrices[1], &matrices[0]};

static void setupMatrices(void)
{
    FLOAT *const cells = (FLOAT *)matrices;
    for (UINT i = 0; i < 32; ++i) cells[i] = (FLOAT)(i / 16 * 100 + (i / 4 % 4 + 1) * 10 + i % 4 + 1);
}

static int testDefaults(ID3DXConstantTable *table, UINT stage)
{
    forget();
    CHECK(CALL(table, SetDefaults, &device.iface) == D3D_OK);
    CHECK(tookFloats(stage, 0, 1, gainDefault));
    CHECK(tookFloats(stage, 2, 3, pathDefault)); // the fourth is clipped
    CHECK(tookFloats(stage, 19, 8, lightsDefault));
    CHECK(tookInts(stage, Ints, 0, 1, loopDefault));
    CHECK(tookInts(stage, Bools, 2, 3, flagsDefault));
    CHECK(clean());
    return 0;
}

static int testScalars(ID3DXConstantTable *table, UINT stage)
{
    // The constant's type decides on the value, and the register set on its form.
    FLOATS(SET(SetFloat, "gain", 2.5f), 0, 1, 2.5f, 0, 0, 0);
    FLOATS(SET(SetInt, "gain", -3), 0, 1, -3, 0, 0, 0);
    FLOATS(SET(SetBool, "gain", TRUE), 0, 1, 1, 0, 0, 0);
    FLOATS(SET(SetFloat, "whole", 3.75f), 27, 1, 3, 0, 0, 0);
    FLOATS(SET(SetFloat, "whole", -3.75f), 27, 1, -3, 0, 0, 0);
    FLOATS(SET(SetInt, "whole", 1000), 27, 1, 1000, 0, 0, 0);
    FLOATS(SET(SetFloat, "truth", 0.5f), 28, 1, 1, 0, 0, 0);
    FLOATS(SET(SetInt, "truth", 7), 28, 1, 1, 0, 0, 0);
    FLOATS(SET(SetInt, "truth", 0), 28, 1, 0, 0, 0, 0);
    // The rest of a loop is a start of 0 and a step of 1.
    INTS(SET(SetInt, "loop", 9), 0, 9, 0, 1, 0);
    INTS(SET(SetFloat, "loop", 6.5f), 0, 6, 0, 1, 0);
    INTS(SET(SetBool, "loop", TRUE), 0, 1, 0, 1, 0);
    BOOLS(SET(SetBool, "on", TRUE), 0, 1);
    BOOLS(SET(SetBool, "on", 7), 0, 1);
    BOOLS(SET(SetFloat, "on", 0.5f), 0, 1);
    BOOLS(SET(SetInt, "on", 0), 0, 0);
    // By handle, deep in a structure
    const D3DXHANDLE range = CALL(table, GetConstantByName, NULL, "lights[1].shape.range");
    FLOATS(SET(SetFloat, range, 8.25f), 24, 1, 8.25f, 0, 0, 0);
    return 0;
}

static int testArrays(ID3DXConstantTable *table, UINT stage)
{
    static const INT steps[] = {4, 2, 3};
    static const BOOL truths[] = {0, 5, 1};
    static const FLOAT fractions[] = {0, 0.25f, 0};
    INTS(SET(SetIntArray, "steps", steps, 3), 1, 4, 2, 3, 0);
    BOOLS(SET(SetBoolArray, "flags", truths, 3), 2, 0, 1, 1);
    BOOLS(SET(SetFloatArray, "flags", fractions, 3), 2, 0, 1, 0);
    BOOLS(SET(SetBoolArray, "flags", truths, 2), 2, 0, 1);
    FLOATS(SET(SetBoolArray, "tint", truths, 3), 1, 1, 0, 1, 1, 0);
    // Input is packed, registers are not. Neither the constant nor its registers are exceeded.
    FLOATS(SET(SetFloatArray, "path", ramp, 12), 2, 3, 1, 2, 3, 0, 4, 5, 6, 0, 7, 8, 9, 0);
    FLOATS(SET(SetFloatArray, "path", ramp, 6), 2, 2, 1, 2, 3, 0, 4, 5, 6, 0);
    FLOATS(SET(SetFloatArray, "tint", ramp, 12), 1, 1, 1, 2, 3, 0);
    FLOATS(SET(SetIntArray, "path", counting, 6), 2, 2, 1, 2, 3, 0, 4, 5, 6, 0);
    // Matrices are given by rows.
    FLOATS(SET(SetFloatArray, "rowm", ramp, 6), 5, 3, 1, 2, 0, 0, 3, 4, 0, 0, 5, 6, 0, 0);
    FLOATS(SET(SetFloatArray, "colm", ramp, 6), 8, 2, 1, 3, 5, 0, 2, 4, 6, 0);

    // SetValue has input of the constant's type.
    FLOATS(SET(SetValue, "gain", ramp + 6, 4), 0, 1, 7, 0, 0, 0);
    FLOATS(SET(SetValue, "path", ramp, 48), 2, 3, 1, 2, 3, 0, 4, 5, 6, 0, 7, 8, 9, 0);
    FLOATS(SET(SetValue, "rowm", ramp, 24), 5, 3, 1, 2, 0, 0, 3, 4, 0, 0, 5, 6, 0, 0);
    FLOATS(SET(SetValue, "colm", ramp, 24), 8, 2, 1, 3, 5, 0, 2, 4, 6, 0);
    FLOATS(SET(SetValue, "whole", counting + 4, 4), 27, 1, 5, 0, 0, 0);
    INTS(SET(SetValue, "loop", counting + 5, 4), 0, 6, 0, 1, 0);
    INTS(SET(SetValue, "steps", steps, 12), 1, 4, 2, 3, 0);
    BOOLS(SET(SetValue, "flags", truths, 12), 2, 0, 1, 1);
    const D3DXHANDLE cone = CALL(table, GetConstantByName, NULL, "lights[1].shape.cone");
    FLOATS(SET(SetValue, cone, ramp, 16), 25, 2, 1, 2, 0, 0, 3, 4, 0, 0);
    FLOATS(SET(SetValue, CALL(table, GetConstantElement, cone, 1), ramp, 8), 26, 1, 1, 2, 0, 0);

    FLOATS(SET(SetVector, "tint", vectors), 1, 1, 1, 2, 3, 0);
    INTS(SET(SetVector, "steps", vectors), 1, 1, 2, 3, 0);
    FLOATS(SET(SetVectorArray, "path", vectors, 4), 2, 3, 1, 2, 3, 0, 5, 6, 7, 0, 9, 10, 11, 0);
    FLOATS(SET(SetVectorArray, "path", vectors, 2), 2, 2, 1, 2, 3, 0, 5, 6, 7, 0);
    // Each vector is a row of the matrix, of which the registers are columns.
    FLOATS(SET(SetVectorArray, "colm", vectors, 3), 8, 2, 1, 5, 9, 0, 2, 6, 10, 0);

    // A whole array of structures: 16 packed floats, which the vectors are, too
    FLOATS(SET(SetValue, "lights", vectors, 64), 19, 8,
           1, 2, 3, 0, 4, 0, 0, 0, 5, 6, 0, 0, 7, 8, 0, 0,
           9, 10, 11, 0, 12, 0, 0, 0, 13, 14, 0, 0, 15, 16, 0, 0);

    // A sampler has no value, whatever that call returns.
    forget();
    (void)SET(SetFloat, "tex", 1);
    CHECK(clean() && !device.calls);
    return 0;
}

static int testMatrices(ID3DXConstantTable *table, UINT stage)
{
    FLOATS(SET(SetMatrix, "rowm", matrices), 5, 3, 11, 12, 0, 0, 21, 22, 0, 0, 31, 32, 0, 0);
    FLOATS(SET(SetMatrixTranspose, "rowm", matrices), 5, 3, 11, 21, 0, 0, 12, 22, 0, 0, 13, 23, 0, 0);
    FLOATS(SET(SetMatrix, "colm", matrices), 8, 2, 11, 21, 31, 0, 12, 22, 32, 0);
    FLOATS(SET(SetMatrixTranspose, "colm", matrices), 8, 2, 11, 12, 13, 0, 21, 22, 23, 0);
    FLOATS(SET(SetMatrix, "clip", matrices), 10, 3, 11, 21, 31, 41, 12, 22, 32, 42, 13, 23, 33, 43);
    FLOATS(SET(SetMatrixTranspose, "clip", matrices), 10, 3, 11, 12, 13, 14, 21, 22, 23, 24, 31, 32, 33, 34);

    // Two 2x3 matrices each. The pointers are in the opposite order, so that they matter.
    static const struct {
        const char *name;
        UINT first, count; // registers of one matrix
        BOOL transpose;
        FLOAT expected[2][12];
    } cases[] = {
        {"cols", 13, 3, FALSE, {{11, 21, 0, 0, 12, 22, 0, 0, 13, 23, 0, 0},
                                {111, 121, 0, 0, 112, 122, 0, 0, 113, 123, 0, 0}}},
        {"cols", 13, 3, TRUE, {{11, 12, 0, 0, 21, 22, 0, 0, 31, 32, 0, 0},
                               {111, 112, 0, 0, 121, 122, 0, 0, 131, 132, 0, 0}}},
        {"rows", 29, 2, FALSE, {{11, 12, 13, 0, 21, 22, 23, 0}, {111, 112, 113, 0, 121, 122, 123, 0}}},
        {"rows", 29, 2, TRUE, {{11, 21, 31, 0, 12, 22, 32, 0}, {111, 121, 131, 0, 112, 122, 132, 0}}}
    };
    for (UINT i = 0; i < COUNT(cases); ++i)
        for (UINT pointers = 0; pointers < 2; ++pointers)
            for (UINT given = 1; given <= 2; ++given) {
                const char *const name = cases[i].name;
                const D3DXMATRIX **const list = (const D3DXMATRIX **)reversed;
                HRESULT hr;
                forget();
                if (pointers)
                    hr = cases[i].transpose ? SET(SetMatrixTransposePointerArray, name, list, given)
                                            : SET(SetMatrixPointerArray, name, list, given);
                else
                    hr = cases[i].transpose ? SET(SetMatrixTransposeArray, name, matrices, given)
                                            : SET(SetMatrixArray, name, matrices, given);
                CHECK(hr == D3D_OK);
                for (UINT j = 0; j < given; ++j)
                    CHECK(tookFloats(stage, cases[i].first + j * cases[i].count, cases[i].count,
                                     cases[i].expected[pointers ? 1 - j : j]));
                CHECK(clean());
            }

    // Vectors of an array are rows. The fourth is clipped.
    FLOATS(SET(SetMatrixTranspose, "path", matrices), 2, 3, 11, 21, 31, 0, 12, 22, 32, 0, 13, 23, 33, 0);

    // A missing matrix is found before the first is set.
    static const D3DXMATRIX *const missing[] = {&matrices[0], NULL};
    forget();
    CHECK(SET(SetMatrixPointerArray, "cols", (const D3DXMATRIX **)missing, 2) == D3DERR_INVALIDCALL);
    CHECK(SET(SetMatrixTransposePointerArray, "cols", (const D3DXMATRIX **)missing, 2) == D3DERR_INVALIDCALL);
    CHECK(!device.calls && clean());

    // No pointer is read beyond the constant's two elements, whatever the count. A third would be null.
    static const D3DXMATRIX *const bounded[] = {&matrices[1], &matrices[0], NULL};
    FLOATS(SET(SetMatrixPointerArray, "cols", (const D3DXMATRIX **)bounded, MAXDWORD), 13, 6,
           111, 121, 0, 0, 112, 122, 0, 0, 113, 123, 0, 0, 11, 21, 0, 0, 12, 22, 0, 0, 13, 23, 0, 0);
    FLOATS(SET(SetMatrixTransposePointerArray, "rows", (const D3DXMATRIX **)bounded, MAXDWORD), 29, 4,
           111, 121, 131, 0, 112, 122, 132, 0, 11, 21, 31, 0, 12, 22, 32, 0);
    return 0;
}

// The lights again, in a table of their own: without a default, and without a register for the last cone
static int testClippedStructure(DWORD version, UINT stage)
{
    ID3DXConstantTable *table;
    begin(version, 1);
    constant("lights", D3DXRS_FLOAT4, 3, 7, putLights(), 0);
    CHECK(open(version, FALSE, &table) == D3D_OK && table);
    FLOATS(SET(SetValue, "lights", vectors, 64), 3, 7,
           1, 2, 3, 0, 4, 0, 0, 0, 5, 6, 0, 0, 7, 8, 0, 0,
           9, 10, 11, 0, 12, 0, 0, 0, 13, 14, 0, 0);
    CHECK(CALL(table, Release) == 0);
    return 0;
}

// --- failing setters ----------------------------------------------------------------------

enum { Setters = 16, FirstWithHandle = 1 };

// All setters, with a constant that suits each. Those that take a pointer have none if `data` is false.
static const struct { const char *name; BOOL pointer; } setters[Setters] = {
    {NULL, FALSE}, {"gain", TRUE}, {"on", FALSE}, {"flags", TRUE}, {"loop", FALSE}, {"steps", TRUE},
    {"gain", FALSE}, {"path", TRUE}, {"tint", TRUE}, {"path", TRUE}, {"clip", TRUE}, {"cols", TRUE},
    {"cols", TRUE}, {"colm", TRUE}, {"rows", TRUE}, {"rows", TRUE}
};

static HRESULT set(ID3DXConstantTable *table, UINT which, IDirect3DDevice9 *to, D3DXHANDLE handle, BOOL data)
{
    static const BOOL truths[] = {1, 0, 1};
    const FLOAT *const floats = data ? ramp : NULL;
    const D3DXVECTOR4 *const vector = data ? vectors : NULL;
    const D3DXMATRIX *const matrix = data ? matrices : NULL;
    const D3DXMATRIX **const list = data ? (const D3DXMATRIX **)reversed : NULL;
    switch (which) {
    case 0: return CALL(table, SetDefaults, to);
    case 1: return CALL(table, SetValue, to, handle, floats, 4);
    case 2: return CALL(table, SetBool, to, handle, TRUE);
    case 3: return CALL(table, SetBoolArray, to, handle, data ? truths : NULL, 3);
    case 4: return CALL(table, SetInt, to, handle, 2);
    case 5: return CALL(table, SetIntArray, to, handle, data ? counting : NULL, 3);
    case 6: return CALL(table, SetFloat, to, handle, 2);
    case 7: return CALL(table, SetFloatArray, to, handle, floats, 12);
    case 8: return CALL(table, SetVector, to, handle, vector);
    case 9: return CALL(table, SetVectorArray, to, handle, vector, 4);
    case 10: return CALL(table, SetMatrix, to, handle, matrix);
    case 11: return CALL(table, SetMatrixArray, to, handle, matrix, 2);
    case 12: return CALL(table, SetMatrixPointerArray, to, handle, list, 2);
    case 13: return CALL(table, SetMatrixTranspose, to, handle, matrix);
    case 14: return CALL(table, SetMatrixTransposeArray, to, handle, matrix, 2);
    default: return CALL(table, SetMatrixTransposePointerArray, to, handle, list, 2);
    }
}

static int testSetterFailures(ID3DXConstantTable *table)
{
    for (UINT i = 0; i < Setters; ++i) {
        const char *const name = setters[i].name;
        // Each call the setter makes fails in turn. Later ones would succeed, and must not hide it.
        forget();
        CHECK(set(table, i, &device.iface, name, TRUE) == D3D_OK && device.calls && !device.misused);
        const UINT calls = device.calls;
        for (UINT failing = 1; failing <= calls; ++failing) {
            forget();
            device.failing = failing;
            CHECK(set(table, i, &device.iface, name, TRUE) == FAILURE && !device.misused);
        }
        // Invalid arguments never reach the device.
        forget();
        CHECK(set(table, i, NULL, name, TRUE) == D3DERR_INVALIDCALL);
        if (i >= FirstWithHandle) {
            CHECK(set(table, i, &device.iface, NULL, TRUE) == D3DERR_INVALIDCALL);
            CHECK(set(table, i, &device.iface, "none", TRUE) == D3DERR_INVALIDCALL);
        }
        if (setters[i].pointer) CHECK(set(table, i, &device.iface, name, FALSE) == D3DERR_INVALIDCALL);
        CHECK(!device.calls && clean());
    }
    return 0;
}

// --- malformed tables -----------------------------------------------------------------------

static BOOL rejects(void)
{
    ID3DXConstantTable *table;
    return open(VS3, FALSE, &table) == INVALID_DATA && !table;
}

static BOOL accepts(void)
{
    ID3DXConstantTable *table;
    return open(VS3, FALSE, &table) == D3D_OK && table && CALL(table, Release) == 0;
}

// Where the parts of the table that simple() builds start, in words
enum { Header, Info, Type, Member, Parts };
static UINT parts[Parts];

// One constant: struct { float4 v; } s. The last word, which nothing refers to, is text without an end.
static void simple(void)
{
    static const FLOAT defaults[] = {1, 2, 3, 4};
    begin(VS3, 1);
    const DWORD vector = putType(D3DXPC_VECTOR, D3DXPT_FLOAT, 1, 4, 1, 0, 0), name = putText("v"), member = put(name);
    put(vector);
    const DWORD type = putType(D3DXPC_STRUCT, D3DXPT_VOID, 1, 4, 1, 1, member);
    constant("s", D3DXRS_FLOAT4, 0, 1, type, putFloats(defaults, COUNT(defaults)));
    put(0x41414141);
    parts[Header] = 0;
    parts[Info] = HeaderWords;
    parts[Type] = type / 4;
    parts[Member] = member / 4;
}

static int testMalformed(void)
{
    // Stand for the offsets of the last word and of the structure's type
    enum { Tail = 0x7ffffff0, Self = 0x7ffffff4, Outside = 0x00010000 };
    static const struct { UINT part, word; DWORD value; } cases[] = {
        {Header, 0, 0}, {Header, 0, 24},                                              // size
        {Header, 1, Outside}, {Header, 1, 0xffffffff}, {Header, 1, Tail},             // creator
        {Header, 3, 0x1000}, {Header, 3, 0xffffffff}, {Header, 3, 0x0ccccccd},        // count, whose size wraps to 4
        {Header, 4, Outside}, {Header, 4, 0xfffffff0}, {Header, 4, Tail},             // constants
        {Info, 0, Outside}, {Info, 0, 0xffffffff}, {Info, 0, Tail},                   // name
        {Info, 3, Outside}, {Info, 3, 0xfffffff8}, {Info, 3, Tail},                   // type
        {Info, 4, Outside}, {Info, 4, 0xfffffff0}, {Info, 4, Tail},                   // default, of 16 bytes
        {Type, 2, 0xffff0001},                                                        // 65535 members
        {Type, 3, Outside}, {Type, 3, 0xfffffffc}, {Type, 3, Tail},                   // members
        {Member, 0, Outside}, {Member, 0, 0xffffffff}, {Member, 0, Tail},             // name
        {Member, 1, Outside}, {Member, 1, 0xfffffff8}, {Member, 1, Tail},             // type
        {Member, 1, Self}                                                             // a cycle
    };
    simple();
    CHECK(accepts());
    for (UINT i = 0; i < COUNT(cases); ++i) {
        DWORD value = cases[i].value;
        simple();
        if (value == Tail) value = (payload.length - 1) * 4;
        if (value == Self) value = parts[Type] * 4;
        payload.words[parts[cases[i].part] + cases[i].word] = value;
        CHECK(rejects());
    }
    // Truncated headers
    for (UINT length = 0; length < HeaderWords; ++length) {
        simple();
        payload.length = length;
        CHECK(rejects());
    }
    return 0;
}

// Small tables that describe far too many parts
static int testExpansion(void)
{
    enum { ArrayDepth = 5, TreeDepth = 30 };
    for (UINT tree = 0; tree < 2; ++tree) {
        begin(VS3, 1);
        DWORD type = putType(D3DXPC_SCALAR, D3DXPT_FLOAT, 1, 1, 1, 0, 0);
        for (UINT i = 0; i < (tree ? TreeDepth : ArrayDepth); ++i) {
            // Both members are of the same type, which doubles the parts each time.
            const DWORD members = putMembers("a", type, "b", type);
            type = putType(D3DXPC_STRUCT, D3DXPT_VOID, 1, 1, tree ? 1 : 0xffff, tree ? 2 : 1, members);
        }
        constant("s", D3DXRS_FLOAT4, 0, 1, type, 0);
        CHECK(payload.length < PayloadWords);
        CHECK(rejects());
    }
    return 0;
}

static int testArguments(void)
{
    static const DWORD versions[] = {VS3, PS3};
    ID3DXConstantTable *table = (void *)&device;
    CHECK(D3DXGetShaderConstantTable(NULL, &table) == D3DERR_INVALIDCALL && !table);
    CHECK(D3DXGetShaderConstantTable(NULL, NULL) == D3DERR_INVALIDCALL);
    for (UINT i = 0; i < COUNT(versions); ++i) {
        // Without a table. CTAB within the other comment is not one.
        assemble(versions[i], FALSE, FALSE);
        CHECK(D3DXGetShaderConstantTable(code, NULL) == D3DERR_INVALIDCALL);
        table = (void *)&device;
        CHECK(D3DXGetShaderConstantTable(code, &table) == INVALID_DATA && !table);
    }
    return 0;
}

int testConstants(void)
{
    static const DWORD versions[Stages] = {[Vertex] = VS3, [Pixel] = PS3};
    device.iface.lpVtbl = &deviceMethods;
    setupMatrices();
    RUN(testArguments());
    RUN(testObject());
    for (UINT stage = 0; stage < Stages; ++stage) {
        ID3DXConstantTable *table;
        build(versions[stage]);
        CHECK(open(versions[stage], FALSE, &table) == D3D_OK && table);
        RUN(testDescriptors(table));
        RUN(testHandles(table));
        RUN(testDefaults(table, stage));
        RUN(testScalars(table, stage));
        RUN(testArrays(table, stage));
        RUN(testMatrices(table, stage));
        RUN(testSetterFailures(table));
        // Setting changed neither the table nor its handles.
        RUN(testHandles(table));
        CHECK(holdsPayload(table) && CALL(table, Release) == 0);
        RUN(testClippedStructure(versions[stage], stage));
    }
    RUN(testMalformed());
    RUN(testExpansion());
    return 0;
}
