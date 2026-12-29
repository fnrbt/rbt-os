// d3dx9_34.dll: only the two exports in d3dx9_34.def. D3dx934.fs implements them; this file is the
// Win64 ABI. The DLL has no entry point, imports or state.
//
// References, for behavior only:
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/d3dxgetshaderinputsemantics
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/d3dxfloat32to16array
//   Wine's public tests, dlls/d3dx9_36/tests/shader.c and math.c: a null count is accepted, and
//   halves have finite values with exponent 31 (80000 is 0x7ce2) instead of infinities. NaN is
//   0x7fff with its sign, and subnormals are cut to 13 fractional bits before rounding.
//
// Limitations:
//   - Shader models other than vs and ps 2_0, 2_x and 3_0 are D3DXERR_INVALIDDATA. So are the
//     software profiles.
//   - The API passes no length. The code must be readable up to its END token, or for 64 KiB, the
//     most that is examined.
//   - This is no validator. Tokens are checked as far as walking them and naming the inputs needs;
//     a register that is declared twice, for example, is reported twice.
#define WIN32_LEAN_AND_MEAN
#include <stddef.h>
#include <stdint.h>
#include <windows.h>
#include <d3dx9.h>

_Static_assert(sizeof(D3DXSEMANTIC) == 8 && offsetof(D3DXSEMANTIC, UsageIndex) == 4, "D3dx934.fs semantics");
_Static_assert(MAXD3DDECLLENGTH == 64, "D3dx934.fs MaxSemantics");
_Static_assert(sizeof(D3DXFLOAT16) == 2, "D3dx934.fs halves");

// D3dx934.fs
int64_t DxInputSemantics(const DWORD *code, D3DXSEMANTIC *out);
void DxSingleToHalf(D3DXFLOAT16 *out, const FLOAT *source, int64_t count);

// `semantics`, if not null, has room for MAXD3DDECLLENGTH elements. Failure writes nothing.
HRESULT WINAPI D3DXGetShaderInputSemantics(const DWORD *code, D3DXSEMANTIC *semantics, UINT *count)
{
    D3DXSEMANTIC found[MAXD3DDECLLENGTH];
    if (!code) return D3DERR_INVALIDCALL;
    const int64_t total = DxInputSemantics(code, found);
    if (total < 0) return D3DXERR_INVALIDDATA;
    if (semantics)
        for (int64_t i = 0; i < total; ++i) semantics[i] = found[i];
    if (count) *count = (UINT)total;
    return D3D_OK;
}

D3DXFLOAT16 *WINAPI D3DXFloat32To16Array(D3DXFLOAT16 *out, const FLOAT *source, UINT count)
{
    DxSingleToHalf(out, source, count);
    return out;
}
