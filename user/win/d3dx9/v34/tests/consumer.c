// An SDK consumer of d3dx9_34: only d3dx9.h declares what is called here. check.sh runs this image
// with ../../../d3d9/tests/texture-host.c.
//
// TestMain returns 0 or the failing line. When a table of cases is involved, the line alone does
// not name the case. All expected values were worked out by hand from the token and number formats.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3dx9.h>

#define CHECK(condition) do { if (!(condition)) return __LINE__; } while (0)
#define RUN(call) do { const int line = (call); if (line) return line; } while (0)
#define COUNT(array) (sizeof(array) / sizeof *(array))
#define INVALID_DATA ((HRESULT)D3DXERR_INVALIDDATA)

enum { Untouched = 0x5a5a5a5a };

// --- shader inputs ----------------------------------------------------------------

#define VS(major, minor) (0xfffe0000u | (major) << 8 | (minor))
#define PS(major, minor) (0xffff0000u | (major) << 8 | (minor))
#define END 0x0000ffffu
#define DCL 0x0200001fu
#define USAGE(usage, index) (0x80000000u | (index) << 16 | (usage))
#define NO_USAGE 0x80000000u
// Registers with a full write mask
#define V(n) (0x900f0000u | (n))
#define T(n) (0xb00f0000u | (n))
#define O(n) (0xe00f0000u | (n))
#define SAMPLER(n) (0xa00f0800u | (n))
#define TEXTURE_2D 0x90000000u
#define TEXTURE_CUBE 0x98000000u
#define TEXTURE_VOLUME 0xa0000000u
#define VPOS 0x90031000u  // .xy
#define VFACE 0x90081001u // .w

static const DWORD vertex3[] = {
    VS(3, 0),
    0x0004fffe, END, DCL, USAGE(D3DDECLUSAGE_FOG, 0), V(5),     // a comment
    0x05000051, 0xa00f0000, END, DCL, 0x0004fffe, 0x3f800000,   // def c0
    0x05000030, 0xf00f0000, END, 1, 0xffffffff, 0,              // defi i0
    0x0200002f, 0xe00f0800, 1,                                  // defb b0
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 0), V(2),
    DCL, TEXTURE_2D, SAMPLER(0),
    DCL, USAGE(D3DDECLUSAGE_POSITION, 0), V(0),
    DCL, USAGE(D3DDECLUSAGE_POSITION, 0), O(0),
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 3), O(11),
    0x0000fffe,                                                 // an empty comment
    DCL, USAGE(D3DDECLUSAGE_BLENDWEIGHT, 15), V(15),
    0x0300005f, 0x800f0000, 0x90e40002, 0xa0e40800,             // texldl r0, v2, s0
    0x02000001, 0xe00f0000, 0x90e40000,                         // mov o0, v0
    0x02000001, 0xe00f000b, 0x80e40000,                         // mov o11, r0
    END,
    DCL, USAGE(D3DDECLUSAGE_NORMAL, 0), V(3), END               // not part of the shader
};
static const D3DXSEMANTIC vertex3Inputs[] = {
    {D3DDECLUSAGE_TEXCOORD, 0}, {D3DDECLUSAGE_POSITION, 0}, {D3DDECLUSAGE_BLENDWEIGHT, 15}
};

static const DWORD vertex2[] = {
    VS(2, 0),
    DCL, USAGE(D3DDECLUSAGE_POSITION, 0), V(0),
    DCL, USAGE(D3DDECLUSAGE_NORMAL, 0), V(1),
    DCL, USAGE(D3DDECLUSAGE_COLOR, 1), V(3),
    0x0200002e, 0xb0010000, 0x90000001,                         // mova a0.x, v1.x
    0x03000001, 0x800f0000, 0xa0e42000, 0xb0000000,             // mov r0, c0[a0.x]
    0x03000014, 0xc00f0000, 0x90e40000, 0xa0e40000,             // m4x4 oPos, v0, c0
    0x02000001, 0xd00f0000, 0x90e40003,                         // mov oD0, v3
    END
};
static const D3DXSEMANTIC vertex2Inputs[] = {
    {D3DDECLUSAGE_POSITION, 0}, {D3DDECLUSAGE_NORMAL, 0}, {D3DDECLUSAGE_COLOR, 1}
};

static const DWORD pixel3[] = {
    PS(3, 0),
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 3), 0x90030000,           // v0.xy
    DCL, NO_USAGE, VPOS,
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 4), 0x900c0000,           // v0.zw
    DCL, NO_USAGE, VFACE,
    DCL, TEXTURE_VOLUME, SAMPLER(15),
    DCL, USAGE(D3DDECLUSAGE_COLOR, 0), V(9),
    0x13000001, 0x800f0000, 0xb0e41000, 0x90e40000,             // (p0) mov r0, v0
    0x02000001, 0x800f0800, 0x90e40009,                         // mov oC0, v9
    END
};
static const D3DXSEMANTIC pixel3Inputs[] = {
    {D3DDECLUSAGE_TEXCOORD, 3}, {D3DDECLUSAGE_TEXCOORD, 4}, {D3DDECLUSAGE_COLOR, 0}
};

static const DWORD pixel2[] = {
    PS(2, 0),
    0x0002fffe, DCL, END,
    DCL, NO_USAGE, 0xb0030000,                                  // t0.xy
    DCL, NO_USAGE, V(0),
    DCL, TEXTURE_2D, SAMPLER(0),
    DCL, NO_USAGE, T(7),
    DCL, TEXTURE_CUBE, SAMPLER(15),
    DCL, NO_USAGE, V(1),
    0x03000042, 0x800f0000, 0xb0e40000, 0xa0e40800,             // texld r0, t0, s0
    0x03000005, 0x800f0000, 0x80e40000, 0x90e40000,             // mul r0, r0, v0
    0x02000001, 0x800f0800, 0x80e40000,                         // mov oC0, r0
    END
};
static const DWORD pixel2x[] = {
    PS(2, 1), DCL, NO_USAGE, T(0), DCL, NO_USAGE, V(0), DCL, NO_USAGE, T(7), DCL, NO_USAGE, V(1), END
};
static const D3DXSEMANTIC pixel2Inputs[] = {
    {D3DDECLUSAGE_TEXCOORD, 0}, {D3DDECLUSAGE_COLOR, 0}, {D3DDECLUSAGE_TEXCOORD, 7}, {D3DDECLUSAGE_COLOR, 1}
};

static const DWORD noInput3[] = {
    PS(3, 0), 0x05000051, 0xa00f0000, 0, 0, 0, END, DCL, NO_USAGE, VPOS, DCL, TEXTURE_2D, SAMPLER(0),
    0x02000001, 0x800f0800, 0xa0e40000, END
};
static const DWORD noInput2[] = {VS(2, 0), 0x02000001, 0xc00f0000, 0xa0e40000, END};
static const DWORD empty[] = {PS(2, 0), END};

static D3DXSEMANTIC semantics[MAXD3DDECLLENGTH + 1];

static void clear(void)
{
    for (UINT i = 0; i < COUNT(semantics); ++i) semantics[i].Usage = semantics[i].UsageIndex = Untouched;
}

// The first `count` semantics are as expected, and the others were not written.
static BOOL written(const D3DXSEMANTIC *expected, UINT count)
{
    for (UINT i = 0; i < COUNT(semantics); ++i) {
        const UINT usage = i < count ? expected[i].Usage : Untouched;
        const UINT index = i < count ? expected[i].UsageIndex : Untouched;
        if (semantics[i].Usage != usage || semantics[i].UsageIndex != index) return FALSE;
    }
    return TRUE;
}

// Both outputs are optional.
static int accepts(const DWORD *code, const D3DXSEMANTIC *expected, UINT expectedCount)
{
    UINT count = Untouched;
    clear();
    CHECK(D3DXGetShaderInputSemantics(code, NULL, NULL) == D3D_OK);
    CHECK(D3DXGetShaderInputSemantics(code, NULL, &count) == D3D_OK && count == expectedCount);
    CHECK(D3DXGetShaderInputSemantics(code, semantics, NULL) == D3D_OK && written(expected, expectedCount));
    clear();
    count = Untouched;
    CHECK(D3DXGetShaderInputSemantics(code, semantics, &count) == D3D_OK);
    CHECK(count == expectedCount && written(expected, expectedCount));
    return 0;
}

// Failure writes nothing, even if inputs precede the error.
static int refuses(const DWORD *code, HRESULT error)
{
    UINT count = Untouched;
    clear();
    CHECK(D3DXGetShaderInputSemantics(code, semantics, &count) == error);
    CHECK(count == Untouched && written(NULL, 0));
    CHECK(D3DXGetShaderInputSemantics(code, NULL, &count) == error && count == Untouched);
    CHECK(D3DXGetShaderInputSemantics(code, NULL, NULL) == error);
    return 0;
}

static int testShaders(void)
{
    RUN(accepts(vertex3, vertex3Inputs, COUNT(vertex3Inputs)));
    RUN(accepts(vertex2, vertex2Inputs, COUNT(vertex2Inputs)));
    RUN(accepts(pixel3, pixel3Inputs, COUNT(pixel3Inputs)));
    RUN(accepts(pixel2, pixel2Inputs, COUNT(pixel2Inputs)));
    RUN(accepts(pixel2x, pixel2Inputs, COUNT(pixel2Inputs)));
    RUN(accepts(noInput3, NULL, 0));
    RUN(accepts(noInput2, NULL, 0));
    RUN(accepts(empty, NULL, 0));
    return 0;
}

static int testMalformed(void)
{
    // Each follows a valid declaration of v0.
    static const struct { DWORD version; UINT length; DWORD tokens[6]; } cases[] = {
        {PS(3, 0), 1, {DCL}},                                              // truncated
        {PS(3, 0), 2, {DCL, USAGE(5, 1)}},
        {PS(3, 0), 2, {0x02000001, 0x800f0000}},
        {PS(3, 0), 1, {0x05000051}},
        {PS(3, 0), 4, {0x0300001f, USAGE(5, 1), V(1), NO_USAGE}},          // wrong length
        {PS(3, 0), 5, {0x04000051, 0xa00f0000, 0, 0, 0}},
        {PS(3, 0), 3, {0x1200001f, USAGE(5, 1), V(1)}},                    // a predicated declaration
        {PS(3, 0), 3, {0x82000001, 0x800f0000, 0x90e40000}},               // reserved bit
        {PS(3, 0), 2, {0x8001fffe, 0}},
        {PS(3, 0), 1, {0x0001ffff}},                                       // not quite END
        {PS(3, 0), 1, {0x0000fffd}},                                       // PHASE
        {PS(3, 0), 1, {0x00000061}},                                       // no such opcode
        {PS(3, 0), 3, {DCL, USAGE(14, 0), V(1)}},                          // no such usage
        {PS(3, 0), 3, {DCL, USAGE(5, 1), V(10)}},                          // no such register
        {PS(3, 0), 3, {DCL, USAGE(5, 1), V(1) | 0x2000}},                  // relative
        {PS(3, 0), 3, {DCL, NO_USAGE, VPOS + 2}},
        {PS(3, 0), 3, {DCL, NO_USAGE, T(0)}},
        {PS(3, 0), 3, {DCL, USAGE(5, 1), O(0)}},
        {PS(3, 0), 3, {DCL, TEXTURE_2D, SAMPLER(16)}},
        {PS(2, 0), 3, {DCL, NO_USAGE, V(2)}},
        {PS(2, 0), 3, {DCL, NO_USAGE, T(8)}},
        {PS(2, 0), 3, {DCL, NO_USAGE, VPOS}},
        {VS(3, 0), 3, {DCL, USAGE(5, 1), V(16)}},
        {VS(3, 0), 3, {DCL, USAGE(5, 1), O(12)}},
        {VS(3, 0), 3, {DCL, NO_USAGE, VPOS}},
        {VS(3, 0), 3, {DCL, TEXTURE_2D, SAMPLER(4)}},
        {VS(2, 0), 3, {DCL, USAGE(5, 1), O(0)}},
        {VS(2, 0), 3, {DCL, TEXTURE_2D, SAMPLER(0)}}
    };
    static const DWORD versions[] = {
        0, VS(1, 1), PS(1, 4), VS(2, 0xff), PS(3, 0xff), PS(2, 2), VS(3, 1), VS(4, 0), 0xfffd0300, 0x43425844 // "DXBC"
    };
    static DWORD code[32];
    for (UINT i = 0; i < COUNT(cases); ++i) {
        UINT at = 0;
        code[at++] = cases[i].version;
        code[at++] = DCL;
        code[at++] = USAGE(D3DDECLUSAGE_TEXCOORD, 0);
        code[at++] = V(0);
        for (UINT j = 0; j < cases[i].length; ++j) code[at++] = cases[i].tokens[j];
        code[at++] = END;
        // Skipping that END does not find another.
        while (at < COUNT(code)) code[at++] = 0xffffffff;
        RUN(refuses(code, INVALID_DATA));
    }
    for (UINT i = 0; i < COUNT(versions); ++i) {
        code[0] = versions[i];
        code[1] = END;
        RUN(refuses(code, INVALID_DATA));
    }
    RUN(refuses(NULL, D3DERR_INVALIDCALL));
    return 0;
}

// The most tokens that are examined: 64 KiB
enum { MaxTokens = 16384 };

static int testBounds(void)
{
    static DWORD code[MaxTokens + 16];
    static D3DXSEMANTIC expected[MAXD3DDECLLENGTH];
    UINT at = 0;
    code[at++] = PS(3, 0);
    for (UINT i = 0; i < MAXD3DDECLLENGTH; ++i) {
        expected[i].Usage = i % 14;
        expected[i].UsageIndex = i % 16;
        code[at++] = DCL;
        code[at++] = USAGE(i % 14, i % 16);
        code[at++] = V(i % 10);
    }
    code[at] = END;
    RUN(accepts(code, expected, MAXD3DDECLLENGTH));
    // One input too many
    code[at++] = DCL;
    code[at++] = USAGE(D3DDECLUSAGE_COLOR, 0);
    code[at++] = V(0);
    code[at] = END;
    RUN(refuses(code, INVALID_DATA));

    // Fill up with a comment after one input. END is the last token within the limit.
    for (UINT i = 4; i < COUNT(code); ++i) code[i] = END;
    code[4] = (DWORD)(MaxTokens - 6) << 16 | 0xfffe;
    RUN(accepts(code, expected, 1));
    // END is the first token past it.
    code[4] = (DWORD)(MaxTokens - 5) << 16 | 0xfffe;
    RUN(refuses(code, INVALID_DATA));
    // The comment ends far past it.
    code[4] = 0x7ffffffe;
    RUN(refuses(code, INVALID_DATA));
    // The last instruction crosses it.
    code[4] = (DWORD)(MaxTokens - 9) << 16 | 0xfffe;
    code[MaxTokens - 4] = 0x05000051; // def c0
    code[MaxTokens - 3] = 0xa00f0000;
    RUN(refuses(code, INVALID_DATA));
    return 0;
}

// --- halves -------------------------------------------------------------------------

union Single { UINT bits; FLOAT value; };
union Half { WORD bits; D3DXFLOAT16 value; };
_Static_assert(sizeof(union Half) == 2, "an array of halves");

static const struct { UINT single; WORD half; } halves[] = {
    {0x00000000, 0x0000}, {0x80000000, 0x8000},
    {0x3f800000, 0x3c00}, {0xc0000000, 0xc000}, // 1, -2
    // Around 1, whose unit is 2^-10
    {0x3f800fff, 0x3c00}, {0x3f801000, 0x3c00}, // a tie, down to even
    {0x3f801001, 0x3c01}, {0x3f802fff, 0x3c01},
    {0x3f803000, 0x3c02}, {0xbf803000, 0xbc02}, // a tie, up to even
    {0x3fffefff, 0x3fff}, {0x3ffff000, 0x4000}, // carries into the exponent
    // Up to exponent 31, which is finite
    {0x477fe000, 0x7bff}, {0x477fef00, 0x7bff}, // 65504, 65519
    {0x477ff000, 0x7c00}, {0x477fff00, 0x7c00}, // 65520, 65535
    {0x47800000, 0x7c00}, {0xc7800000, 0xfc00}, // 65536
    {0x479c4000, 0x7ce2}, {0xc79c4000, 0xfce2}, // 80000
    {0x47ffc000, 0x7ffe}, {0x47ffd000, 0x7ffe}, // 130944, and a tie
    {0x47ffd001, 0x7fff}, {0x47ffe000, 0x7fff}, // 131008, the largest
    // Saturation
    {0x47fff000, 0x7fff}, {0x47ffffff, 0x7fff}, {0x48000000, 0x7fff}, {0xc8000000, 0xffff},
    {0x7f7fffff, 0x7fff}, {0xff7fffff, 0xffff}, {0x7f800000, 0x7fff}, {0xff800000, 0xffff},
    // NaN keeps its sign, quiet or signaling
    {0x7fc00000, 0x7fff}, {0xffc00000, 0xffff}, {0x7f800001, 0x7fff}, {0xff800001, 0xffff},
    {0x7fffffff, 0x7fff}, {0xffffffff, 0xffff},
    // The smallest normal, 2^-14. Normals round with all of their bits.
    {0x38800000, 0x0400}, {0xb8800000, 0x8400}, {0x38801000, 0x0400}, {0x38801001, 0x0401},
    // Subnormals, whose unit is 2^-24. Only 13 fractional bits of a unit count, so that a tie
    // extends up to the next multiple of 2^-13 units.
    {0x387fffff, 0x0400}, {0x387fe000, 0x0400}, {0xb87fe000, 0x8400}, // 1023.5 units, up to the normal
    {0x387fdfff, 0x03ff}, {0x387fc000, 0x03ff},
    {0x387fa000, 0x03fe}, {0x387fa001, 0x03fe}, {0x387fa002, 0x03ff}, // 1022.5 units
    {0x34600000, 0x0004}, {0x345fffff, 0x0003}, // 3.5 units
    {0x34200000, 0x0002}, {0x34200001, 0x0002}, {0x342001ff, 0x0002}, {0x34200200, 0x0003}, // 2.5 units
    {0x33c00000, 0x0002}, {0xb3c00000, 0x8002}, {0x33bfffff, 0x0001}, // 1.5 units
    {0x33800000, 0x0001}, {0x33000800, 0x0001}, {0xb3000800, 0x8001},
    {0x33000000, 0x0000}, {0xb3000000, 0x8000}, // half a unit
    {0x33000001, 0x0000}, {0x330007ff, 0x0000}, {0xb30007ff, 0x8000},
    {0x32ffffff, 0x0000}, {0x007fffff, 0x0000}, {0x00000001, 0x0000}, {0x80000001, 0x8000}
};

static int testHalves(void)
{
    enum { Guard = 0x5a5a };
    static union Single in[COUNT(halves)];
    static union Half out[COUNT(halves) + 2];
    for (UINT i = 0; i < COUNT(out); ++i) out[i].bits = Guard;
    for (UINT i = 0; i < COUNT(in); ++i) in[i].bits = halves[i].single;

    CHECK(D3DXFloat32To16Array(&out[1].value, &in[0].value, 0) == &out[1].value);
    for (UINT i = 0; i < COUNT(out); ++i) CHECK(out[i].bits == Guard);
    CHECK(D3DXFloat32To16Array(NULL, NULL, 0) == NULL);

    CHECK(D3DXFloat32To16Array(&out[1].value, &in[0].value, 1) == &out[1].value);
    CHECK(out[0].bits == Guard && out[1].bits == halves[0].half && out[2].bits == Guard);

    CHECK(D3DXFloat32To16Array(&out[1].value, &in[0].value, COUNT(in)) == &out[1].value);
    for (UINT i = 0; i < COUNT(in); ++i) CHECK(out[1 + i].bits == halves[i].half && in[i].bits == halves[i].single);
    CHECK(out[0].bits == Guard && out[COUNT(out) - 1].bits == Guard);
    return 0;
}

int WINAPI TestMain(const void *callbacks)
{
    (void)callbacks;
    RUN(testShaders());
    RUN(testMalformed());
    RUN(testBounds());
    RUN(testHalves());
    return 0;
}
