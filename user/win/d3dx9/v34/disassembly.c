// D3DXDisassembleShader of d3dx9_34.dll. Disassembly.fs decodes the tokens; this file is the Win64 ABI
// and the spelling.
//
// References, for behavior only:
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/d3dxdisassembleshader
//   https://learn.microsoft.com/en-us/windows/win32/direct3dhlsl/dx9-graphics-reference-asm
//
// The text has a line for the profile and one for each instruction, indented by four spaces and two
// more per flow control block, and ends with a NUL that the buffer's size includes. Lines end with LF.
// Constants have the nine digits that identify a binary32. Each line of the caller's comments comes
// first, after "//". Comments in the shader are skipped.
//
// Limitations:
//   - The limitations of D3DXGetShaderInputSemantics in d3dx934.c on shader models and on the size of
//     the code apply here, too.
//   - HTML is not supported: a true `color` is D3DXERR_INVALIDDATA.
//   - So is any instruction, register, modifier or addressing that the profile does not have, instead
//     of a guess. The 2_x profiles are taken to have all of their optional capabilities.
//   - It is still no validator. Whether registers are declared, for example, is not checked.
//   - There is no count of instruction slots at the end.
//   - Infinity is 1.#INF and any NaN 1.#QNAN, with their signs.
#define WIN32_LEAN_AND_MEAN
#include <stddef.h>
#include <stdint.h>
#include <windows.h>
#include <d3dx9.h>

typedef char Name[16];

static const struct Names {
    Name opcodes[97];    // by D3DSHADER_INSTRUCTION_OPCODE_TYPE, only those that Disassembly.fs accepts
    Name registers[27];  // by D3DSHADER_PARAM_REGISTER_TYPE, then others
    Name usages[14];     // by D3DDECLUSAGE
    Name textures[3];    // from D3DSTT_2D
    Name comparisons[6]; // from D3DSPC_GT
    Name modifiers[3];   // by bit of D3DSPDM
    Name absolute, yes, no, infinity, nan;
    Name profiles[6];
} names = {
    .opcodes = {
        [0] = "nop", [1] = "mov", [2] = "add", [3] = "sub", [4] = "mad", [5] = "mul", [6] = "rcp", [7] = "rsq",
        [8] = "dp3", [9] = "dp4", [10] = "min", [11] = "max", [12] = "slt", [13] = "sge", [14] = "exp",
        [15] = "log", [16] = "lit", [17] = "dst", [18] = "lrp", [19] = "frc", [20] = "m4x4", [21] = "m4x3",
        [22] = "m3x4", [23] = "m3x3", [24] = "m3x2", [25] = "call", [26] = "callnz", [27] = "loop",
        [28] = "ret", [29] = "endloop", [30] = "label", [31] = "dcl", [32] = "pow", [33] = "crs", [34] = "sgn",
        [35] = "abs", [36] = "nrm", [37] = "sincos", [38] = "rep", [39] = "endrep", [40] = "if", [41] = "if",
        [42] = "else", [43] = "endif", [44] = "break", [45] = "break", [46] = "mova", [47] = "defb",
        [48] = "defi", [65] = "texkill", [66] = "texld", [78] = "expp", [79] = "logp", [81] = "def",
        [88] = "cmp", [90] = "dp2add", [91] = "dsx", [92] = "dsy", [93] = "texldd", [94] = "setp",
        [95] = "texldl", [96] = "breakp"
    },
    .registers = {
        [0] = "r", [1] = "v", [2] = "c", [3] = "a", [5] = "oD", [6] = "oT", [7] = "i", [8] = "oC",
        [9] = "oDepth", [10] = "s", [14] = "b", [15] = "aL", [18] = "l", [19] = "p",
        [20] = "t", [21] = "o", [22] = "oPos", [23] = "oFog", [24] = "oPts", [25] = "vPos", [26] = "vFace"
    },
    .usages = {
        "position", "blendweight", "blendindices", "normal", "psize", "texcoord", "tangent", "binormal",
        "tessfactor", "positiont", "color", "fog", "depth", "sample"
    },
    .textures = {"2d", "cube", "volume"},
    .comparisons = {"gt", "eq", "ge", "lt", "ne", "le"},
    .modifiers = {"_sat", "_pp", "_centroid"},
    .absolute = "_abs", .yes = "true", .no = "false", .infinity = "1.#INF", .nan = "1.#QNAN",
    .profiles = {"vs_2_0", "vs_2_x", "vs_3_0", "ps_2_0", "ps_2_x", "ps_3_0"}
};
#define NAME_AT(member, index) (offsetof(struct Names, member) == (index) * sizeof(Name))
_Static_assert(NAME_AT(registers, 97) && NAME_AT(usages, 124) && NAME_AT(textures, 138) &&
               NAME_AT(comparisons, 141) && NAME_AT(modifiers, 147) && NAME_AT(absolute, 150) && NAME_AT(yes, 151) &&
               NAME_AT(no, 152) && NAME_AT(infinity, 153) && NAME_AT(nan, 154) && NAME_AT(profiles, 155),
               "Disassembly.fs names");

struct Text {
    char *out;
    int64_t capacity;
    // Disassembly.fs initializes the rest, except for the names.
    int64_t length;
    const struct Names *names;
    int64_t depth, stack;
    int64_t limbs[22];
};
_Static_assert(offsetof(struct Text, capacity) == 1 * 8 && offsetof(struct Text, length) == 2 * 8 &&
               offsetof(struct Text, names) == 3 * 8 && offsetof(struct Text, stack) == 5 * 8 &&
               offsetof(struct Text, limbs) == 6 * 8, "Disassembly.fs Text");

int64_t DxDisassemble(struct Text *, const DWORD *code, const char *comments); // Disassembly.fs

// `*out` is null after a failure.
HRESULT WINAPI D3DXDisassembleShader(const DWORD *code, BOOL color, const char *comments, ID3DXBuffer **out)
{
    if (out) *out = NULL;
    if (!code || !out) return D3DERR_INVALIDCALL;
    if (color) return D3DXERR_INVALIDDATA;

    // An initializer would clear the scratch space with memset.
    struct Text text;
    text.names = &names;
    text.out = NULL;
    text.capacity = 0;
    const int64_t size = DxDisassemble(&text, code, comments);
    if (size < 0) return D3DXERR_INVALIDDATA;
    if (size > UINT32_MAX) return E_OUTOFMEMORY; // because of the comments

    ID3DXBuffer *buffer = NULL;
    const HRESULT hr = D3DXCreateBuffer((DWORD)size, &buffer);
    if (FAILED(hr)) return hr;
    text.out = buffer->lpVtbl->GetBufferPointer(buffer);
    text.capacity = size;
    if (DxDisassemble(&text, code, comments) != size) {
        // The application changed its data meanwhile. Nothing was written past the end.
        buffer->lpVtbl->Release(buffer);
        return D3DXERR_INVALIDDATA;
    }
    *out = buffer;
    return D3D_OK;
}
