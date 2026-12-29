// D3DXDisassembleShader on synthetic shaders, as part of the consumer in consumer.c, which also tests
// it without memory. testDisassembly returns 0 or the failing line. When a table of cases is involved,
// the line alone does not name the case. The expected text was worked out by hand from the token formats.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3dx9.h>

#define CHECK(condition) do { if (!(condition)) return __LINE__; } while (0)
#define RUN(call) do { const int line = (call); if (line) return line; } while (0)
#define COUNT(array) (sizeof(array) / sizeof *(array))
#define INVALID_DATA ((HRESULT)D3DXERR_INVALIDDATA)

int testDisassembly(void);

#define VS_2_0 0xfffe0200u
#define VS_2_X 0xfffe0201u
#define VS_3_0 0xfffe0300u
#define PS_2_0 0xffff0200u
#define PS_2_X 0xffff0201u
#define PS_3_0 0xffff0300u
#define END 0x0000ffffu
#define DCL 0x0200001fu
#define DEF 0x05000051u
#define MOV 0x02000001u
#define USAGE(usage, index) (0x80000000u | (index) << 16 | (usage))
#define NO_USAGE 0x80000000u
// A comment that looks like the end and a declaration
#define FAKE_COMMENT 0x0004fffeu, END, DCL, USAGE(D3DDECLUSAGE_FOG, 0), 0x900f0005

static const DWORD vertex3[] = {
    VS_3_0, FAKE_COMMENT,
    DEF, 0xa00f0000, 0x3f800000, 0xbf000000, 0x3dcccccd, 0,
    0x05000030, 0xf00f0000, 3, 0, 1, 0xffffffff,
    0x0200002f, 0xe00f0800, 1,
    DCL, USAGE(D3DDECLUSAGE_POSITION, 0), 0x900f0000,
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 2), 0x90030001,
    DCL, 0x90000000, 0xa00f0800,
    DCL, USAGE(D3DDECLUSAGE_POSITION, 0), 0xe00f0000,
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 3), 0xe00f0001,
    0x03000014, 0x800f0000, 0x90e40000, 0xa0e40004,
    0x04000004, 0x80070001, 0x80e40000, 0xa1000000, 0x90ff0001,
    FAKE_COMMENT,
    0x03000008, 0x80110001, 0x80e40001, 0x8bc60000,
    0x0300005f, 0x800f0002, 0x90e40001, 0xa0e40800,
    0x0200002e, 0xb0010000, 0x80000001,
    0x03000001, 0xe00f0001, 0xa0e42005, 0xb0000000,
    MOV, 0xe00f0000, 0x80e40000,
    END, DCL, NO_USAGE, 0x900f0003 // not part of the shader
};
static const char vertex3Text[] =
    "    vs_3_0\n"
    "    def c0, 1, -0.5, 0.100000001, 0\n"
    "    defi i0, 3, 0, 1, -1\n"
    "    defb b0, true\n"
    "    dcl_position v0\n"
    "    dcl_texcoord2 v1.xy\n"
    "    dcl_2d s0\n"
    "    dcl_position o0\n"
    "    dcl_texcoord3 o1\n"
    "    m4x4 r0, v0, c4\n"
    "    mad r1.xyz, r0, -c0.x, v1.w\n"
    "    dp3_sat r1.x, r1, r0_abs.zyxw\n"
    "    texldl r2, v1, s0\n"
    "    mova a0.x, r1.x\n"
    "    mov o1, c5[a0.x]\n"
    "    mov o0, r0\n";

static const DWORD vertex2[] = {
    VS_2_0,
    DCL, USAGE(D3DDECLUSAGE_BLENDINDICES, 0), 0x900f0002,
    0x03000009, 0xc0010000, 0x90e40000, 0xa0e40000,             // dp4 oPos.x
    0x0200001b, 0xf0e40800, 0xf0e40000,
    0x04000002, 0x800f0000, 0x80e40000, 0xa0e42007, 0xf0e40800, // add with c7[aL]
    0x0000001d,
    0x01000028, 0xede40800,
    MOV, 0xc0010001, 0x80000000,
    0x0000002a,
    MOV, 0xc0010002, 0x81550000,
    0x0000002b,
    0x04000022, 0x80070001, 0x80e40000, 0x80e40002, 0x80e40003, // sgn
    MOV, 0xd0070001, 0x80e40001,
    MOV, 0xe0030007, 0x90e40002,
    END
};
static const char vertex2Text[] =
    "    vs_2_0\n"
    "    dcl_blendindices v2\n"
    "    dp4 oPos.x, v0, c0\n"
    "    loop aL, i0\n"
    "      add r0, r0, c7[aL]\n"
    "    endloop\n"
    "    if !b0\n"
    "      mov oFog.x, r0.x\n"
    "    else\n"
    "      mov oPts.x, -r0.y\n"
    "    endif\n"
    "    sgn r1.xyz, r0, r2, r3\n"
    "    mov oD1.xyz, r1\n"
    "    mov oT7.xy, v2\n";

static const DWORD pixel3[] = {
    PS_3_0,
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 0), 0x90030000,
    DCL, USAGE(D3DDECLUSAGE_COLOR, 0), 0x904f0001,
    DCL, NO_USAGE, 0x90031000,
    DCL, NO_USAGE, 0x90081001,
    DCL, 0x98000000, 0xa00f0801,
    0x03000042, 0x802f0000, 0x90e40000, 0xa0e40801,
    0x0301005e, 0xb0011000, 0x80000000, 0xa0550000,             // setp_gt
    0x14000005, 0x80170000, 0xbd001000, 0x80e40000, 0x90e40001, // a predicated mul_sat
    0x02040029, 0x90001001, 0xa0000000,                         // if_lt
    0x01000026, 0xf0e40000,
    0x03000002, 0x800f0000, 0x80e40000, 0xace40000,
    0x0203002d, 0x80ff0000, 0xa0ff0000,                         // break_ge
    0x01000060, 0xb0001000,                                     // breakp
    0x00000027,
    0x0000002a,
    0x01000041, 0x900f0000,
    0x0000002b,
    0x03000001, 0x800f0001, 0x90e42000, 0xf0e40800,             // mov r1, v0[aL]
    MOV, 0x800f0800, 0x80e40000,
    MOV, 0x900f0800, 0x80000000,
    END
};
static const char pixel3Text[] =
    "    ps_3_0\n"
    "    dcl_texcoord v0.xy\n"
    "    dcl_color_centroid v1\n"
    "    dcl vPos.xy\n"
    "    dcl vFace\n"
    "    dcl_cube s1\n"
    "    texld_pp r0, v0, s1\n"
    "    setp_gt p0.x, r0.x, c0.y\n"
    "    (!p0.x) mul_sat r0.xyz, r0, v1\n"
    "    if_lt vFace.x, c0.x\n"
    "      rep i0\n"
    "        add r0, r0, -c0_abs\n"
    "        break_ge r0.w, c0.w\n"
    "        breakp p0.x\n"
    "      endrep\n"
    "    else\n"
    "      texkill v0\n"
    "    endif\n"
    "    mov r1, v0[aL]\n"
    "    mov oC0, r0\n"
    "    mov oDepth, r0.x\n";

static const DWORD pixel2[] = {
    PS_2_0,
    DCL, NO_USAGE, 0xb0030000,
    DCL, NO_USAGE, 0x902f0000,
    DCL, 0xa0000000, 0xa00f080f,
    0x03010042, 0x800f0000, 0xb0e40000, 0xa0e4080f,
    0x03020042, 0x800f0001, 0xb0e40000, 0xa0e4080f,
    0x04000012, 0x800f0000, 0xa0ff0003, 0x80e40000, 0x80e40001,
    0x04000058, 0x80080000, 0x80ff0000, 0xa0000001, 0xa0550001,
    0x0400005a, 0x80010001, 0x80e40000, 0xb01b0000, 0xa0000002,
    0x04000025, 0x80030002, 0x80ff0000, 0xa0e40001, 0xa0e40002,
    MOV, 0x802f0800, 0x80e40000,
    END
};
static const char pixel2Text[] =
    "    ps_2_0\n"
    "    dcl t0.xy\n"
    "    dcl_pp v0\n"
    "    dcl_volume s15\n"
    "    texldp r0, t0, s15\n"
    "    texldb r1, t0, s15\n"
    "    lrp r0, c3.w, r0, r1\n"
    "    cmp r0.w, r0.w, c1.x, c1.y\n"
    "    dp2add r1.x, r0, t0.wzyx, c2.x\n"
    "    sincos r2.xy, r0.w, c1, c2\n"
    "    mov_pp oC0, r0\n";

static const DWORD pixel2x[] = {
    PS_2_X,
    0x0200005b, 0x800f0001, 0xb0e40000,
    0x0500005d, 0x800f0000, 0xb0e40000, 0xa0e40800, 0x80e40001, 0x80e40002, // texldd
    0x0200001a, 0xa0e41000, 0xe0e40803,                                     // callnz
    MOV, 0x800f0800, 0x80e40000,
    0x0000001c,
    0x0100001e, 0xa0e41000,
    0x02000024, 0x80070000, 0x80e40000,
    0x0000001c,
    END
};
static const char pixel2xText[] =
    "    ps_2_x\n"
    "    dsx r1, t0\n"
    "    texldd r0, t0, s0, r1, r2\n"
    "    callnz l0, b3\n"
    "    mov oC0, r0\n"
    "    ret\n"
    "    label l0\n"
    "    nrm r0.xyz, r0\n"
    "    ret\n";

static const DWORD empty2x[] = {VS_2_X, 0x0000fffe, 0, END}; // an empty comment and a nop
static const DWORD empty2[] = {PS_2_0, END};

// `expected` is the whole text. Its size and the buffer's include the NUL.
static int produces(const DWORD *code, const char *comments, const char *expected)
{
    ID3DXBuffer *buffer = (void *)&buffer; // garbage
    CHECK(D3DXDisassembleShader(code, FALSE, comments, &buffer) == D3D_OK);
    CHECK(buffer && buffer != (void *)&buffer);
    const char *const text = buffer->lpVtbl->GetBufferPointer(buffer);
    const DWORD size = buffer->lpVtbl->GetBufferSize(buffer);
    CHECK(text && size);
    DWORD i = 0;
    for (; i < size && expected[i]; ++i) CHECK(text[i] == expected[i]);
    CHECK(i == size - 1 && !expected[i] && !text[i]);
    CHECK(buffer->lpVtbl->Release(buffer) == 0);
    return 0;
}

static int refuses(const DWORD *code)
{
    ID3DXBuffer *buffer = (void *)&buffer;
    CHECK(D3DXDisassembleShader(code, FALSE, "comment", &buffer) == INVALID_DATA && !buffer);
    return 0;
}

static int testShaders(void)
{
    RUN(produces(vertex3, NULL, vertex3Text));
    RUN(produces(vertex2, NULL, vertex2Text));
    RUN(produces(pixel3, NULL, pixel3Text));
    RUN(produces(pixel2, NULL, pixel2Text));
    RUN(produces(pixel2x, NULL, pixel2xText));
    RUN(produces(empty2x, NULL, "    vs_2_x\n    nop\n"));
    RUN(produces(empty2, NULL, "    ps_2_0\n"));
    return 0;
}

static int testComments(void)
{
    RUN(produces(empty2, "", "    ps_2_0\n"));
    RUN(produces(empty2, "one", "// one\n    ps_2_0\n"));
    // No line of a comment becomes an instruction.
    RUN(produces(empty2, "one\r\n\ttwo\n\nmov r0, r1\rlast\n",
                 "// one\n// \ttwo\n//\n// mov r0, r1\n// last\n    ps_2_0\n"));
    return 0;
}

static int testFloats(void)
{
    static const struct { DWORD values[4]; const char *text; } cases[] = {
        {{0x3f800000, 0xbf800000, 0x80000000, 0x3e800000}, "    ps_3_0\n    def c223, 1, -1, -0, 0.25\n"},
        {{0x40490fdb, 0x3eaaaaab, 0x42c80000, 0x3a83126f},
         "    ps_3_0\n    def c223, 3.14159274, 0.333333343, 100, 0.00100000005\n"},
        // The extremes: the largest, the smallest normal and the smallest
        {{0x7f7fffff, 0x00800000, 0x00000001, 0x80000001},
         "    ps_3_0\n    def c223, 3.40282347e+38, 1.17549435e-38, 1.40129846e-45, -1.40129846e-45\n"},
        // Where the notation changes: 2^24, 10^9 - 64, 10^9, 0.0001
        {{0x4b800000, 0x4e6e6b27, 0x4e6e6b28, 0x38d1b717},
         "    ps_3_0\n    def c223, 16777216, 999999936, 1e+09, 9.99999975e-05\n"},
        // Ties: 1048576.125 and 1048576.375
        {{0x49800001, 0x49800003, 0, 0}, "    ps_3_0\n    def c223, 1048576.12, 1048576.38, 0, 0\n"},
        // Tokens that look like others
        {{0x7f800000, 0xff800000, 0x7fc00000, 0xffffffff}, "    ps_3_0\n    def c223, 1.#INF, -1.#INF, 1.#QNAN, -1.#QNAN\n"}
    };
    for (UINT i = 0; i < COUNT(cases); ++i) {
        const DWORD code[] = {
            PS_3_0, DEF, 0xa00f00df, cases[i].values[0], cases[i].values[1], cases[i].values[2], cases[i].values[3], END
        };
        RUN(produces(code, NULL, cases[i].text));
    }
    return 0;
}

static int testRefused(void)
{
    static const struct { DWORD version; UINT length; DWORD tokens[6]; } cases[] = {
        // Malformed
        {PS_3_0, 2, {MOV, 0x800f0000}},                                     // truncated
        {PS_3_0, 1, {MOV}},
        {PS_3_0, 1, {0x00000001}},                                          // too short
        {PS_3_0, 4, {0x03000001, 0x800f0000, 0x90e40000, 0x90e40000}},      // too long
        {PS_3_0, 3, {0x82000001, 0x800f0000, 0x90e40000}},                  // reserved bits
        {PS_3_0, 3, {MOV, 0x800f0000, 0x90e44000}},
        {PS_3_0, 3, {0x02010001, 0x800f0000, 0x90e40000}},                  // controls of mov
        {PS_3_0, 3, {0x02070029, 0x80000000, 0x80000000}},                  // no such comparison
        {PS_3_0, 3, {MOV, 0x80000000, 0x90e40000}},                         // an empty mask
        {PS_3_0, 1, {0x0001ffff}},                                          // not quite END
        {PS_3_0, 1, {0x00000061}},                                          // no such opcode
        {PS_3_0, 3, {DCL, USAGE(14, 0), 0x900f0000}},                       // no such usage
        {PS_3_0, 3, {DCL, 0x88000000, 0xa00f0800}},                         // no such texture type
        {PS_3_0, 6, {0x15000051, 0xa00f0000, 0, 0, 0, 0}},                  // a predicated definition
        {VS_3_0, 3, {0x03000001, 0xe00f0000, 0xa0e42000}},                  // no address
        {VS_3_0, 4, {0x03000001, 0xe00f0000, 0xa0e42000, 0x80000000}},      // r0 is none
        {VS_3_0, 4, {0x03000001, 0xe00f0000, 0xa0e42000, 0xb0e40000}},      // nor are four components of a0
        // Flow control
        {PS_3_0, 1, {0x0000002b}},
        {PS_3_0, 1, {0x0000002a}},
        {PS_3_0, 1, {0x0000002c}},                                          // break outside of a loop
        {PS_3_0, 2, {0x01000028, 0xe0e40800}},                              // no endif
        {PS_3_0, 3, {0x01000026, 0xf0e40000, 0x0000001d}},                  // rep, endloop
        {PS_3_0, 3, {0x01000028, 0xf0e40000, 0x0000002b}},                  // if i0
        // Registers
        {PS_3_0, 3, {MOV, 0x800f0020, 0x90e40000}},
        {PS_3_0, 3, {MOV, 0x800f0000, 0x90e4000a}},
        {PS_3_0, 3, {MOV, 0x800f0804, 0x90e40000}},
        {PS_3_0, 3, {MOV, 0x800f0000, 0xa0e40800}},                         // s0 as a value
        {PS_3_0, 4, {0x03000042, 0x800f0000, 0x90e40000, 0xa0e40000}},      // c0 as a sampler
        {PS_3_0, 4, {0x03000001, 0x800f0000, 0xa0e42000, 0xf0e40800}},      // c0[aL]
        {PS_2_0, 3, {MOV, 0x800f000c, 0x90e40000}},
        {VS_2_0, 3, {MOV, 0xd00f0002, 0x90e40000}},
        {VS_3_0, 3, {MOV, 0xe00f0000, 0xb0e40800}},                         // c2048
        // Modifiers
        {PS_3_0, 3, {MOV, 0x800f0000, 0x82e40000}},                         // _bias
        {PS_3_0, 3, {MOV, 0x810f0000, 0x90e40000}},                         // _x2
        {PS_3_0, 3, {MOV, 0x804f0000, 0x90e40000}},                         // _centroid
        {PS_2_0, 3, {MOV, 0x800f0000, 0x8be40000}},                         // _abs
        {VS_2_0, 3, {MOV, 0xc01f0000, 0x90e40000}},                         // _sat
        {VS_3_0, 3, {MOV, 0xe02f0000, 0x90e40000}},                         // _pp
        // Instructions that the profile does not have
        {PS_3_0, 1, {0x0000fffd}},                                          // phase
        {PS_3_0, 4, {0x0300000c, 0x800f0000, 0x80e40000, 0x80e40000}},      // slt
        {PS_2_0, 3, {0x01000028, 0xe0e40800, 0x0000002b}},                  // if, endif
        {PS_2_0, 3, {0x0200005b, 0x800f0000, 0xb0e40000}},                  // dsx
        {PS_2_0, 4, {0x13000001, 0x800f0000, 0xb0e41000, 0x80e40000}},      // a predicate
        {PS_2_X, 4, {0x0300005f, 0x800f0000, 0xb0e40000, 0xa0e40800}},      // texldl
        {VS_2_0, 4, {0x0301005e, 0xb00f1000, 0x80e40000, 0x80e40000}},      // setp
        {VS_3_0, 4, {0x03000042, 0x800f0000, 0x90e40000, 0xa0e40800}}       // texld
    };
    static const DWORD versions[] = {0, 0xfffe0101, 0xffff0104, 0xfffe02ff, 0xffff03ff, 0xfffe0400, 0x43425844}; // "DXBC"
    static DWORD code[16];
    for (UINT i = 0; i < COUNT(cases); ++i) {
        UINT at = 0;
        code[at++] = cases[i].version;
        for (UINT j = 0; j < cases[i].length; ++j) code[at++] = cases[i].tokens[j];
        code[at++] = END;
        // Skipping that END does not find another.
        while (at < COUNT(code)) code[at++] = 0xffffffff;
        RUN(refuses(code));
    }
    for (UINT i = 0; i < COUNT(versions); ++i) {
        code[0] = versions[i];
        code[1] = END;
        RUN(refuses(code));
    }
    return 0;
}

static int testBounds(void)
{
    enum { MaxTokens = 16384 }; // 64 KiB
    static DWORD code[MaxTokens + 4];
    for (UINT i = 0; i < COUNT(code); ++i) code[i] = END;
    code[0] = PS_2_0;
    // END is the last token within the limit.
    code[1] = (DWORD)(MaxTokens - 3) << 16 | 0xfffe;
    RUN(produces(code, NULL, "    ps_2_0\n"));
    // It is the first one past it.
    code[1] = (DWORD)(MaxTokens - 2) << 16 | 0xfffe;
    RUN(refuses(code));
    code[1] = 0x7ffffffe;
    RUN(refuses(code));
    // The last instruction crosses it.
    code[1] = (DWORD)(MaxTokens - 4) << 16 | 0xfffe;
    code[MaxTokens - 2] = MOV;
    code[MaxTokens - 1] = 0x800f0000;
    code[MaxTokens] = 0x80e40000;
    RUN(refuses(code));
    return 0;
}

static int testArguments(void)
{
    ID3DXBuffer *buffer = (void *)&buffer;
    CHECK(D3DXDisassembleShader(NULL, FALSE, NULL, &buffer) == D3DERR_INVALIDCALL && !buffer);
    CHECK(D3DXDisassembleShader(empty2, FALSE, NULL, NULL) == D3DERR_INVALIDCALL);
    CHECK(D3DXDisassembleShader(NULL, TRUE, NULL, NULL) == D3DERR_INVALIDCALL);
    // There is no HTML.
    buffer = (void *)&buffer;
    CHECK(D3DXDisassembleShader(empty2, TRUE, NULL, &buffer) == INVALID_DATA && !buffer);
    return 0;
}

int testDisassembly(void)
{
    RUN(testShaders());
    RUN(testComments());
    RUN(testFloats());
    RUN(testRefused());
    RUN(testBounds());
    RUN(testArguments());
    return 0;
}
