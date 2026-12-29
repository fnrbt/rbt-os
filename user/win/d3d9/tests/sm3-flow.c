// Shader model 3 predicates and flow control, written against the SDK's Direct3D 9 headers. The same
// ten panels are drawn and compared in up to six frames:
//   reference    ifc_gt and breakc_ge, handwritten equivalents of the next frame's shaders
//   predication  setp, if/else on p0, instructions predicated with p0.x and !p0.x, rep with breakp
//   subroutine   call, callnz, ret and label, with colors of their own in the upper row
//   context      subroutines that use the caller's aL, and that set p0 for the caller's callnz
// The builtin DLL does not draw the predication frame, because the GLSL backend of Wine 9 has no setp,
// and the program says so. It must still create those shaders and return their code unchanged. The
// context frame needs setp too, and is for ours only.
// The last two frames are the reference frame with two semantics packed in the varying's register:
//   packed control  .zw and .xy, declared in the same order in both stages, and only .xy is used
//   packed          .xz and .yw, declared in opposite orders, and all channels are used
// Wine 9 keeps only the last semantic declared for a register, so the builtin DLL draws the control, but
// of the packed frame it only creates the shaders and returns their code. Ours must draw both.
//
// "blit.sh sm3-flow" runs this program with Wine's builtin d3d9.dll and then with ours. Standard
// output belongs to the protocol of blit-submit.c, so all messages go to standard error. The first
// failed call ends the program with status 1. Wrong pixels are reported once for each panel, and
// the panel's name tells which path through the shaders failed.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

enum { Width = 320, Height = 200, PanelWidth = 48, PanelHeight = 72 };
#define COUNT(a) (sizeof(a) / sizeof *(a))

static IDirect3DDevice9 *device;
static BOOL builtin;

static void expect(int line, const char *what, HRESULT got, HRESULT wanted)
{
    if (got == wanted) return;
    fprintf(stderr, "sm3-flow.c:%d: %s: %s: got %08lx, want %08lx\n", line, builtin ? "builtin" : "ours", what,
            (DWORD)got, (DWORD)wanted);
    exit(1);
}
#define OK(call) expect(__LINE__, #call, (call), D3D_OK)
#define CHECK(condition) expect(__LINE__, #condition, (condition) ? D3D_OK : E_FAIL, D3D_OK)

// --- shaders --------------------------------------------------------------------------------

// The varying is c1 if c0.x > c0.y, else c2.
static const DWORD vertexCode[] = {
    0xfffe0300,                                     // vs_3_0
    0x0200001f, 0x80000000, 0x900f0000,             // dcl_position v0
    0x0200001f, 0x80000000, 0xe00f0000,             // dcl_position o0
    0x0200001f, 0x80000005, 0xe00f0001,             // dcl_texcoord o1
    0x02000001, 0xe00f0000, 0x90e40000,             // mov o0, v0
    0x0301005e, 0xb0011000, 0xa0000000, 0xa0550000, // setp_gt p0.x, c0.x, c0.y
    0x01000028, 0xb0001000,                         // if p0.x
    0x02000001, 0xe00f0001, 0xa0e40001,             //   mov o1, c1
    0x0000002a,                                     // else
    0x02000001, 0xe00f0001, 0xa0e40002,             //   mov o1, c2
    0x0000002b,                                     // endif
    0x0000ffff                                      // end
};

// If the varying's x > c0.x, add c1 to the varying, else replace its z by that of c2.
// The refused cases below refer to the tokens by index.
static const DWORD predicatedCode[] = {
    0xffff0300,                                     //  0: ps_3_0
    0x0200001f, 0x80000005, 0x900f0000,             //  1: dcl_texcoord v0
    0x02000001, 0x800f0000, 0x90e40000,             //  4: mov r0, v0
    0x0301005e, 0xb0011000, 0x90000000, 0xa0000000, //  7: setp_gt p0.x, v0.x, c0.x
    0x14000002, 0x800f0000, 0xb0001000, 0x80e40000, 0xa0e40001, // 11: (p0.x) add r0, r0, c1
    0x13000001, 0x80040000, 0xbd001000, 0xa0e40002, // 16: (!p0.x) mov r0.z, c2
    0x02000001, 0x800f0800, 0x80e40000,             // 20: mov oC0, r0
    0x0000ffff                                      // 23: end
};

// Up to i0.x times, add c3 and then c4 to the varying. r1.x counts from c0.x in steps of c0.y, and
// on reaching c0.z ends the loop between the two additions.
static const DWORD loopCode[] = {
    0xffff0300,                                     // ps_3_0
    0x0200001f, 0x80000005, 0x900f0000,             // dcl_texcoord v0
    0x02000001, 0x800f0000, 0x90e40000,             // mov r0, v0
    0x02000001, 0x80010001, 0xa0000000,             // mov r1.x, c0.x
    0x01000026, 0xf0e40000,                         // rep i0
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40003, //   add r0, r0, c3
    0x03000002, 0x80010001, 0x80000001, 0xa0550000, //   add r1.x, r1.x, c0.y
    0x0303005e, 0xb0011000, 0x80000001, 0xa0aa0000, //   setp_ge p0.x, r1.x, c0.z
    0x01000060, 0xb0001000,                         //   breakp p0.x
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40004, //   add r0, r0, c4
    0x00000027,                                     // endrep
    0x02000001, 0x800f0800, 0x80e40000,             // mov oC0, r0
    0x0000ffff                                      // end
};

// The three shaders above without predicates
static const DWORD referenceVertexCode[] = {
    0xfffe0300,                                     // vs_3_0
    0x0200001f, 0x80000000, 0x900f0000,             // dcl_position v0
    0x0200001f, 0x80000000, 0xe00f0000,             // dcl_position o0
    0x0200001f, 0x80000005, 0xe00f0001,             // dcl_texcoord o1
    0x02000001, 0xe00f0000, 0x90e40000,             // mov o0, v0
    0x02010029, 0xa0000000, 0xa0550000,             // ifc_gt c0.x, c0.y
    0x02000001, 0xe00f0001, 0xa0e40001,             //   mov o1, c1
    0x0000002a,                                     // else
    0x02000001, 0xe00f0001, 0xa0e40002,             //   mov o1, c2
    0x0000002b,                                     // endif
    0x0000ffff                                      // end
};
static const DWORD referenceBranchCode[] = {
    0xffff0300,                                     // ps_3_0
    0x0200001f, 0x80000005, 0x900f0000,             // dcl_texcoord v0
    0x02000001, 0x800f0000, 0x90e40000,             // mov r0, v0
    0x02010029, 0x90000000, 0xa0000000,             // ifc_gt v0.x, c0.x
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40001, //   add r0, r0, c1
    0x0000002a,                                     // else
    0x02000001, 0x80040000, 0xa0e40002,             //   mov r0.z, c2
    0x0000002b,                                     // endif
    0x02000001, 0x800f0800, 0x80e40000,             // mov oC0, r0
    0x0000ffff                                      // end
};
static const DWORD referenceLoopCode[] = {
    0xffff0300,                                     // ps_3_0
    0x0200001f, 0x80000005, 0x900f0000,             // dcl_texcoord v0
    0x02000001, 0x800f0000, 0x90e40000,             // mov r0, v0
    0x02000001, 0x80010001, 0xa0000000,             // mov r1.x, c0.x
    0x01000026, 0xf0e40000,                         // rep i0
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40003, //   add r0, r0, c3
    0x03000002, 0x80010001, 0x80000001, 0xa0550000, //   add r1.x, r1.x, c0.y
    0x0203002d, 0x80000001, 0xa0aa0000,             //   breakc_ge r1.x, c0.z
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40004, //   add r0, r0, c4
    0x00000027,                                     // endrep
    0x02000001, 0x800f0800, 0x80e40000,             // mov oC0, r0
    0x0000ffff                                      // end
};

// l2 has the branch of referenceBranchCode, and starts a chain of calls of the greatest allowed depth,
// 4, that replaces x and adds to x and z. Then b0 replaces x, and !b1 adds to x and y. All of the
// constants are used in subroutines only. A move and an addition to x in the wrong order, or an
// addition lost after a nested call, give another color.
// The last subroutine, l15, writes oC0, and main always calls it at its end. The GLSL backend of Wine 9
// emits "color_out0 = ps_out[0];" at the end of the last subroutine instead of main, so a write of oC0
// in main, after the calls, would never reach the target.
// Labels stay below 16, the number that Wine has room for. The refused cases below refer to the
// tokens by index, and turn the comments into instructions. The comments' content, 0, is a nop.
static const DWORD subroutineCode[] = {
    0xffff0300,                                     //  0: ps_3_0
    0x0200001f, 0x80000005, 0x900f0000,             //  1: dcl_texcoord v0
    0x02000001, 0x800f0000, 0x90e40000,             //  4: mov r0, v0
    0x0001fffe, 0x00000000,                         //  7: comment
    0x01000019, 0xa0e41002,                         //  9: call l2
    0x0200001a, 0xa0e41005, 0xe0e40800,             // 11: callnz l5, b0
    0x0200001a, 0xa0e41009, 0xede40801,             // 14: callnz l9, !b1
    0x01000019, 0xa0e4100f,                         // 17: call l15
    0x0000001c,                                     // 19: ret
    0x0100001e, 0xa0e41002,                         // 20: label l2
    0x02010029, 0x90000000, 0xa0000000,             // 22: ifc_gt v0.x, c0.x
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40001, // 25:   add r0, r0, c1
    0x0000002a,                                     // 29: else
    0x02000001, 0x80040000, 0xa0e40002,             // 30:   mov r0.z, c2
    0x0000002b,                                     // 33: endif
    0x01000019, 0xa0e41007,                         // 34: call l7
    0x0000001c,                                     // 36: ret
    0x0100001e, 0xa0e41007,                         // 37: label l7
    0x01000019, 0xa0e4100b,                         // 39: call l11
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40007, // 41: add r0, r0, c7
    0x0000001c,                                     // 45: ret
    0x0100001e, 0xa0e4100b,                         // 46: label l11
    0x01000019, 0xa0e4100e,                         // 48: call l14
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40006, // 50: add r0, r0, c6
    0x0000001c,                                     // 54: ret
    0x0100001e, 0xa0e4100e,                         // 55: label l14
    0x0001fffe, 0x00000000,                         // 57: comment
    0x02000001, 0x80010000, 0xa0e40005,             // 59: mov r0.x, c5
    0x0000001c,                                     // 62: ret
    0x0100001e, 0xa0e41005,                         // 63: label l5
    0x02000001, 0x80010000, 0xa0e40008,             // 65: mov r0.x, c8
    0x0000001c,                                     // 68: ret
    0x0100001e, 0xa0e41009,                         // 69: label l9
    0x0001fffe, 0x00000000,                         // 71: comment
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40009, // 73: add r0, r0, c9
    0x0000001c,                                     // 77: ret
    0x0100001e, 0xa0e4100f,                         // 78: label l15
    0x02000001, 0x800f0800, 0x80e40000,             // 80: mov oC0, r0
    0x0000001c,                                     // 83: ret
    0x0000ffff                                      // 84: end
};

// The varying is c1 or c2, as i1.y, the start of aL, is 1 or 2. Only the subroutine uses aL.
static const DWORD contextVertexCode[] = {
    0xfffe0300,                                     // vs_3_0
    0x0200001f, 0x80000000, 0x900f0000,             // dcl_position v0
    0x0200001f, 0x80000000, 0xe00f0000,             // dcl_position o0
    0x0200001f, 0x80000005, 0xe00f0001,             // dcl_texcoord o1
    0x02000001, 0xe00f0000, 0x90e40000,             // mov o0, v0
    0x0200001b, 0xf0e40800, 0xf0e40001,             // loop aL, i1
    0x01000019, 0xa0e41000,                         //   call l0
    0x0000001d,                                     // endloop
    0x02000001, 0xe00f0001, 0x80e40000,             // mov o1, r0
    0x0000001c,                                     // ret
    0x0100001e, 0xa0e41000,                         // label l0
    0x03000001, 0x800f0000, 0xa0e42000, 0xf0e40800, // mov r0, c[aL + 0]
    0x0000001c,                                     // ret
    0x0000ffff                                      // end
};

// predicatedCode with subroutines: l0 sets p0.x, by which main calls l1 or l2.
static const DWORD contextPixelCode[] = {
    0xffff0300,                                     // ps_3_0
    0x0200001f, 0x80000005, 0x900f0000,             // dcl_texcoord v0
    0x02000001, 0x800f0000, 0x90e40000,             // mov r0, v0
    0x01000019, 0xa0e41000,                         // call l0
    0x0200001a, 0xa0e41001, 0xb0001000,             // callnz l1, p0.x
    0x0200001a, 0xa0e41002, 0xbd001000,             // callnz l2, !p0.x
    0x02000001, 0x800f0800, 0x80e40000,             // mov oC0, r0
    0x0000001c,                                     // ret
    0x0100001e, 0xa0e41000,                         // label l0
    0x0301005e, 0xb0011000, 0x90000000, 0xa0000000, // setp_gt p0.x, v0.x, c0.x
    0x0000001c,                                     // ret
    0x0100001e, 0xa0e41001,                         // label l1
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40001, // add r0, r0, c1
    0x0000001c,                                     // ret
    0x0100001e, 0xa0e41002,                         // label l2
    0x02000001, 0x80040000, 0xa0e40002,             // mov r0.z, c2
    0x0000001c,                                     // ret
    0x0000ffff                                      // end
};

// The reference shaders with other declarations of the varying. The bodies are those of the reference
// shaders, for the pixel shaders without the first instruction, mov r0, v0.
#define TEXCOORD(index, reg) 0x0200001f, 0x80000005u + 0x10000u * (index), (reg) // dcl_texcoord<index> reg
#define VERTEX_START 0xfffe0300, \
    0x0200001f, 0x80000000, 0x900f0000,             /* dcl_position v0 */ \
    0x0200001f, 0x80000000, 0xe00f0000              /* dcl_position o0 */
#define VERTEX_BODY \
    0x02000001, 0xe00f0000, 0x90e40000,             /* mov o0, v0 */ \
    0x02010029, 0xa0000000, 0xa0550000,             /* ifc_gt c0.x, c0.y */ \
    0x02000001, 0xe00f0001, 0xa0e40001,             /*   mov o1, c1 */ \
    0x0000002a,                                     /* else */ \
    0x02000001, 0xe00f0001, 0xa0e40002,             /*   mov o1, c2 */ \
    0x0000002b,                                     /* endif */ \
    0x0000ffff                                      /* end */
#define BRANCH_BODY \
    0x02010029, 0x90000000, 0xa0000000,             /* ifc_gt v0.x, c0.x */ \
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40001, /*   add r0, r0, c1 */ \
    0x0000002a,                                     /* else */ \
    0x02000001, 0x80040000, 0xa0e40002,             /*   mov r0.z, c2 */ \
    0x0000002b,                                     /* endif */ \
    0x02000001, 0x800f0800, 0x80e40000,             /* mov oC0, r0 */ \
    0x0000ffff                                      /* end */
#define LOOP_BODY \
    0x02000001, 0x80010001, 0xa0000000,             /* mov r1.x, c0.x */ \
    0x01000026, 0xf0e40000,                         /* rep i0 */ \
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40003, /*   add r0, r0, c3 */ \
    0x03000002, 0x80010001, 0x80000001, 0xa0550000, /*   add r1.x, r1.x, c0.y */ \
    0x0203002d, 0x80000001, 0xa0aa0000,             /*   breakc_ge r1.x, c0.z */ \
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40004, /*   add r0, r0, c4 */ \
    0x00000027,                                     /* endrep */ \
    0x02000001, 0x800f0800, 0x80e40000,             /* mov oC0, r0 */ \
    0x0000ffff                                      /* end */
#define READ_ALL 0x02000001, 0x800f0000, 0x90e40000 // mov r0, v0
// The colors c1 and c2 of the vertex shader have z = 0, and the target has no alpha, so this gives the
// reference frame's colors without a read of v0.zw, which Wine leaves undefined.
#define READ_XY \
    0x03000003, 0x800f0000, 0x90000000, 0x90000000, /* sub r0, v0.x, v0.x */ \
    0x02000001, 0x80030000, 0x90e40000              /* mov r0.xy, v0 */

// The refused cases below refer to the tokens of the declarations by index.
static const DWORD packedVertexCode[] = {
    VERTEX_START, TEXCOORD(0, 0xe0050001), TEXCOORD(1, 0xe00a0001), VERTEX_BODY // o1.xz at 7, o1.yw at 10
};
static const DWORD packedBranchCode[] = {
    0xffff0300, TEXCOORD(1, 0x900a0000), TEXCOORD(0, 0x90050000), READ_ALL, BRANCH_BODY // v0.yw at 1, v0.xz at 4
};
static const DWORD packedLoopCode[] = {
    0xffff0300, TEXCOORD(1, 0x900a0000), TEXCOORD(0, 0x90050000), READ_ALL, LOOP_BODY // v0.yw, v0.xz
};
static const DWORD controlVertexCode[] = {
    VERTEX_START, TEXCOORD(1, 0xe00c0001), TEXCOORD(0, 0xe0030001), VERTEX_BODY // o1.zw, o1.xy
};
static const DWORD controlBranchCode[] = {
    0xffff0300, TEXCOORD(1, 0x900c0000), TEXCOORD(0, 0x90030000), READ_XY, BRANCH_BODY // v0.zw, v0.xy
};
static const DWORD controlLoopCode[] = {
    0xffff0300, TEXCOORD(1, 0x900c0000), TEXCOORD(0, 0x90030000), READ_XY, LOOP_BODY // v0.zw, v0.xy
};

// Valid shaders that do not fit the vertex shaders above. See testRefusedDraws.
static const DWORD otherMaskCode[] = {
    0xffff0300, TEXCOORD(1, 0x90030000), TEXCOORD(0, 0x900c0000), READ_ALL, BRANCH_BODY // v0.xy, v0.zw
};
static const DWORD otherSemanticCode[] = {
    0xffff0300, TEXCOORD(2, 0x900a0000), TEXCOORD(0, 0x90050000), READ_ALL, BRANCH_BODY // v0.yw, v0.xz
};
static const DWORD splitCode[] = {
    0xffff0300, TEXCOORD(0, 0x90050000), TEXCOORD(1, 0x900a0001), // v0.xz at 1, v1.yw at 4
    // Only declared channels are read, even by the swizzles.
    0x02000001, 0x80050000, 0x90a00000,             // mov r0.xz, v0.xxzz
    0x02000001, 0x800a0000, 0x90f50001,             // mov r0.yw, v1.yyww
    BRANCH_BODY
};

// One fault each, made by replacing one or two tokens of a valid shader.
struct Refused {
    const char *name;
    struct { size_t at; DWORD was, now; } edits[2]; // now == 0: no edit
};
static const struct Refused refusedPredicates[] = {
    {"setp_gt p1.x", {{8, 0xb0011000, 0xb0011001}}},
    {"(p1.x) add", {{13, 0xb0001000, 0xb0001001}}},
    {"reserved bit 14 in the destination p0.x", {{8, 0xb0011000, 0xb0015000}}},
    {"reserved bit 14 in the predicate p0.x", {{13, 0xb0001000, 0xb0005000}}},
    {"(-p0.x) mov", {{18, 0xbd001000, 0xb1001000}}},
    {"(p0.xxyy) add", {{13, 0xb0001000, 0xb0501000}}},
    {"(p0.y) add with only p0.x written", {{13, 0xb0001000, 0xb0551000}}},
    {"(r0.x) add", {{13, 0xb0001000, 0x80000000}}},
    {"predicate without parameter bit 31", {{13, 0xb0001000, 0x30001000}}},
    {"predicated add of length 3", {{11, 0x14000002, 0x13000002}}},
    {"predicated mov of length 2", {{16, 0x13000001, 0x12000001}}},
    // Of the right length, and with p0.x written before
    {"(p0.x) setp_gt p0.x, r0, c1", {{11, 0x14000002, 0x1401005e}, {12, 0x800f0000, 0xb0011000}}}
};
static const struct Refused refusedSubroutines[] = {
    {"call r2", {{10, 0xa0e41002, 0x80e40002}}},
    {"callnz r5, b0", {{12, 0xa0e41005, 0x80e40005}}},
    {"callnz l5, c0", {{13, 0xe0e40800, 0xa0e40000}}},
    // The call of l5 goes to l9, not to miss its label.
    {"label r5", {{12, 0xa0e41005, 0xa0e41009}, {64, 0xa0e41005, 0x80e40005}}},
    // The next instruction is still found after these five.
    {"call of length 2", {{11, 0x0200001a, 0x02000019}}},
    {"callnz of length 1", {{9, 0x01000019, 0x0100001a}}},
    {"first instruction, mov, of length 3", {{4, 0x02000001, 0x03000001}, {7, 0x0001fffe, 0xa0e40000}}},
    {"label of length 2", {{55, 0x0100001e, 0x0200001e}, {57, 0x0001fffe, 0xa0e4100e}}},
    {"ret of length 1", {{59, 0x02000001, 0x0001fffe}, {61, 0xa0e40005, 0x0100001c}}}, // takes the old ret
    {"call l3 without label l3", {{7, 0x0001fffe, 0x01000019}, {8, 0x00000000, 0xa0e41003}}},
    {"label l5 twice", {{15, 0xa0e41009, 0xa0e41005}, {70, 0xa0e41009, 0xa0e41005}}},
    {"code between ret and the next label", {{57, 0x0001fffe, 0x0000001c}}},
    {"l14 calls itself", {{57, 0x0001fffe, 0x01000019}, {58, 0x00000000, 0xa0e4100e}}},
    {"backward call from l9 to l5", {{71, 0x0001fffe, 0x01000019}, {72, 0x00000000, 0xa0e41005}}},
    // The rest of the add becomes a comment.
    {"ret inside ifc", {{25, 0x03000002, 0x0000001c}, {26, 0x800f0000, 0x0002fffe}}},
    {"no ret before label l2", {{19, 0x0000001c, 0x0000fffe}}},
    {"no ret before end", {{83, 0x0000001c, 0x0000fffe}}},
    {"call depth 5, from l14 to l5", {{57, 0x0001fffe, 0x01000019}, {58, 0x00000000, 0xa0e41005}}}
};
static const struct Refused refusedPackedVertex[] = {
    {"overlapping o1.xz and o1.xyw", {{12, 0xe00a0001, 0xe00b0001}}},
    {"dcl_texcoord0 of both o1.xz and o1.yw", {{11, 0x80010005, 0x80000005}}}
};
// Of referenceVertexCode, where no write goes to an undeclared channel as a result
static const struct Refused refusedReferenceVertex[] = {
    {"dcl_position of both o0 and o1", {{8, 0x80000005, 0x80000000}}}
};
static const struct Refused refusedPackedBranch[] = {
    {"overlapping v0.yw and v0.xyz", {{6, 0x90050000, 0x90070000}}},
    {"dcl_texcoord1 of both v0.yw and v0.xz", {{5, 0x80000005, 0x80010005}}}
};
static const struct Refused refusedSplit[] = {
    {"dcl_texcoord0 of both v0.xz and v1.yw", {{5, 0x80010005, 0x80000005}}}
};

// Wine need not validate, so this is for ours only.
static void testRefusedShaders(const struct Refused *refused, size_t count, const DWORD *valid, size_t size)
{
    const BOOL isVertex = valid[0] == 0xfffe0300;
    for (size_t i = 0; i < count; ++i) {
        IDirect3DVertexShader9 *vertex = (void *)1;
        IDirect3DPixelShader9 *pixel = (void *)1;
        DWORD code[COUNT(subroutineCode)]; // the longest
        CHECK(size <= sizeof code);
        memcpy(code, valid, size);
        fprintf(stderr, "sm3-flow.c: refused shader: %s\n", refused[i].name);
        for (size_t j = 0; j < COUNT(refused[i].edits); ++j) {
            if (!refused[i].edits[j].now) continue;
            CHECK(code[refused[i].edits[j].at] == refused[i].edits[j].was);
            code[refused[i].edits[j].at] = refused[i].edits[j].now;
        }
        expect(__LINE__, refused[i].name,
               isVertex ? IDirect3DDevice9_CreateVertexShader(device, code, &vertex)
                        : IDirect3DDevice9_CreatePixelShader(device, code, &pixel),
               D3DERR_INVALIDCALL);
        const void *shader = isVertex ? (const void *)vertex : (const void *)pixel;
        CHECK(!shader);
    }
}

// GetFunction must report the size of the code, and copy all of it and no more.
#define CHECK_FUNCTION(type, shader, code) \
    do { \
        DWORD copy[COUNT(code) + 1]; \
        UINT size = 0; \
        memset(copy, 0xcc, sizeof copy); \
        OK(type##_GetFunction(shader, NULL, &size)); \
        CHECK(size == sizeof(code)); \
        OK(type##_GetFunction(shader, copy, &size)); \
        CHECK(size == sizeof(code) && !memcmp(copy, code, sizeof(code))); \
        CHECK(copy[COUNT(code)] == 0xcccccccc); \
    } while (0)

static struct {
    IDirect3DVertexShader9 *vertex, *referenceVertex, *contextVertex;
    IDirect3DPixelShader9 *predicated, *loop, *referenceBranch, *referenceLoop, *subroutine, *contextPixel;
    IDirect3DVertexShader9 *packedVertex, *controlVertex;
    IDirect3DPixelShader9 *packedBranch, *packedLoop, *controlBranch, *controlLoop, *otherMask, *otherSemantic, *split;
} shaders;

static void checkFunctions(void)
{
    CHECK_FUNCTION(IDirect3DVertexShader9, shaders.vertex, vertexCode);
    CHECK_FUNCTION(IDirect3DVertexShader9, shaders.referenceVertex, referenceVertexCode);
    CHECK_FUNCTION(IDirect3DPixelShader9, shaders.predicated, predicatedCode);
    CHECK_FUNCTION(IDirect3DPixelShader9, shaders.loop, loopCode);
    CHECK_FUNCTION(IDirect3DPixelShader9, shaders.referenceBranch, referenceBranchCode);
    CHECK_FUNCTION(IDirect3DPixelShader9, shaders.referenceLoop, referenceLoopCode);
    // Created later, and the two of the context frame for ours only
    if (shaders.subroutine) CHECK_FUNCTION(IDirect3DPixelShader9, shaders.subroutine, subroutineCode);
    if (shaders.contextVertex) CHECK_FUNCTION(IDirect3DVertexShader9, shaders.contextVertex, contextVertexCode);
    if (shaders.contextPixel) CHECK_FUNCTION(IDirect3DPixelShader9, shaders.contextPixel, contextPixelCode);
    if (!shaders.packedVertex) return;
    CHECK_FUNCTION(IDirect3DVertexShader9, shaders.packedVertex, packedVertexCode);
    CHECK_FUNCTION(IDirect3DVertexShader9, shaders.controlVertex, controlVertexCode);
    CHECK_FUNCTION(IDirect3DPixelShader9, shaders.packedBranch, packedBranchCode);
    CHECK_FUNCTION(IDirect3DPixelShader9, shaders.packedLoop, packedLoopCode);
    CHECK_FUNCTION(IDirect3DPixelShader9, shaders.controlBranch, controlBranchCode);
    CHECK_FUNCTION(IDirect3DPixelShader9, shaders.controlLoop, controlLoopCode);
    CHECK_FUNCTION(IDirect3DPixelShader9, shaders.otherMask, otherMaskCode);
    CHECK_FUNCTION(IDirect3DPixelShader9, shaders.otherSemantic, otherSemanticCode);
    CHECK_FUNCTION(IDirect3DPixelShader9, shaders.split, splitCode);
}

// --- frame ----------------------------------------------------------------------------------

// All channels are multiples of .2, which is 51 of 255, so all sums are whole.
static const float vertexColors[2][4] = {
    {.8f, .2f, 0.f, 1.f}, // c1: red
    {.2f, .6f, 0.f, 1.f}  // c2: green
};
static const float pixelColors[9][4] = {
    {0.f, .2f, .6f, 0.f}, // c1: added under p0.x
    {1.f, 1.f, .2f, 0.f}, // c2: only z is moved, under !p0.x
    {0.f, 0.f, .2f, 0.f}, // c3: added before breakp
    {0.f, .2f, 0.f, 0.f}, // c4: added after breakp
    {.2f, 1.f, 1.f, 0.f}, // c5: only x is moved, in l14
    {.2f, 0.f, 0.f, 0.f}, // c6: added in l11 after l14
    {0.f, 0.f, .2f, 0.f}, // c7: added in l7 after l11
    {.8f, 1.f, 1.f, 0.f}, // c8: only x is moved, in l5 if b0
    {.2f, .2f, 0.f, 0.f}  // c9: added in l9 if !b1
};
static const DWORD background = 0x0b1725;

// In drawing order, which alternates between the pixel shaders. The colors are written out here,
// not computed, for the test to be independent of its input.
static const struct Panel {
    const char *name;
    int left, top;
    float vertexCompare[4]; // c0 of the vertex shader
    BOOL loop;              // the frame's loop shader, not its branch shader
    float pixelCompare[4];  // c0 of the pixel shader
    int count;              // i0.x
    DWORD color;            // in the reference and predication frames
    BOOL calls[2];          // b0 and b1, in the subroutine frame
    DWORD callColor;        // in the subroutine frame, where the loops are those of the reference frame
} panels[] = {
    {"vs if, ps p0.x", 8, 16, {2.f, 1.f, 0.f, 0.f}, FALSE, {.5f, 0.f, 0.f, 0.f}, 0, 0xcc6699,
     {TRUE, TRUE}, 0xcc66cc}, // l5
    {"red, rep 3 to its end", 8, 112, {2.f, 1.f, 0.f, 0.f}, TRUE, {0.f, 1.f, 9.f, 0.f}, 3, 0xcccc99,
     {FALSE, FALSE}, 0xcccc99},
    {"vs else, ps !p0.x", 72, 16, {1.f, 2.f, 0.f, 0.f}, FALSE, {.5f, 0.f, 0.f, 0.f}, 0, 0x339933,
     {FALSE, FALSE}, 0x99cc66}, // l9
    {"red, rep 3 with breakp in pass 2", 72, 112, {2.f, 1.f, 0.f, 0.f}, TRUE, {0.f, 1.f, 2.f, 0.f}, 3, 0xcc6666,
     {FALSE, FALSE}, 0xcc6666},
    {"vs if, ps !p0.x", 136, 16, {2.f, 1.f, 0.f, 0.f}, FALSE, {.9f, 0.f, 0.f, 0.f}, 0, 0xcc3333,
     {TRUE, FALSE}, 0xff6666}, // l5, then l9
    {"green, rep 1 to its end", 136, 112, {1.f, 2.f, 0.f, 0.f}, TRUE, {0.f, 1.f, 9.f, 0.f}, 1, 0x33cc33,
     {FALSE, FALSE}, 0x33cc33},
    {"vs else, ps p0.x", 200, 16, {1.f, 2.f, 0.f, 0.f}, FALSE, {.1f, 0.f, 0.f, 0.f}, 0, 0x33cc99,
     {FALSE, TRUE}, 0x66cccc}, // neither
    {"green, rep 4 with breakp in pass 3", 200, 112, {1.f, 2.f, 0.f, 0.f}, TRUE, {0.f, 1.f, 3.f, 0.f}, 4, 0x33ff99,
     {FALSE, FALSE}, 0x33ff99},
    {"vs else as c0.x == c0.y, ps !p0.x", 264, 16, {1.f, 1.f, 0.f, 0.f}, FALSE, {.5f, 0.f, 0.f, 0.f}, 0, 0x339933,
     {TRUE, TRUE}, 0xcc9966}, // l5
    {"red, rep 0", 264, 112, {2.f, 1.f, 0.f, 0.f}, TRUE, {0.f, 1.f, 9.f, 0.f}, 0, 0xcc3300,
     {FALSE, FALSE}, 0xcc3300}
};

struct Frame {
    const char *name;
    IDirect3DVertexShader9 *vertex;
    IDirect3DPixelShader9 *branch, *loop;
    BOOL calls; // use calls and callColor of the panels
};

static DWORD wantedColor(const struct Frame *frame, size_t i)
{
    if (i == COUNT(panels)) return background;
    return frame->calls ? panels[i].callColor : panels[i].color;
}

// Pixel centers are at integers. Edges are at an integer plus a quarter, so no center is on an edge.
static void drawPanel(const struct Frame *frame, const struct Panel *panel, HRESULT wanted)
{
    const int count[4] = {panel->count, 0, 0, 0};
    float vertices[4][4];
    for (int i = 0; i < 4; ++i) {
        const int x = panel->left + (i & 1 ? PanelWidth : 0), y = panel->top + (i & 2 ? PanelHeight : 0);
        vertices[i][0] = 2.f * ((float)x - .75f) / Width - 1.f;
        vertices[i][1] = 1.f - 2.f * ((float)y - .75f) / Height;
        vertices[i][2] = .5f;
        vertices[i][3] = 1.f;
    }
    OK(IDirect3DDevice9_SetPixelShader(device, panel->loop ? frame->loop : frame->branch));
    if (frame->calls) OK(IDirect3DDevice9_SetPixelShaderConstantB(device, 0, panel->calls, COUNT(panel->calls)));
    OK(IDirect3DDevice9_SetVertexShaderConstantF(device, 0, panel->vertexCompare, 1));
    OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 0, panel->pixelCompare, 1));
    OK(IDirect3DDevice9_SetPixelShaderConstantI(device, 0, count, 1));
    if (frame->vertex == shaders.contextVertex) {
        // One pass, with aL the index of the color that the other vertex shaders choose by c0
        const int loop[4] = {1, panel->vertexCompare[0] > panel->vertexCompare[1] ? 1 : 2, 1, 0};
        int gotLoop[4] = {-1, -1, -1, -1};
        IDirect3DVertexShader9 *vertex = NULL;
        IDirect3DPixelShader9 *pixel = NULL;
        OK(IDirect3DDevice9_SetVertexShaderConstantI(device, 1, loop, 1));
        OK(IDirect3DDevice9_GetVertexShaderConstantI(device, 1, gotLoop, 1));
        CHECK(!memcmp(gotLoop, loop, sizeof loop));
        OK(IDirect3DDevice9_GetVertexShader(device, &vertex));
        OK(IDirect3DDevice9_GetPixelShader(device, &pixel));
        CHECK(vertex == frame->vertex && pixel == (panel->loop ? frame->loop : frame->branch));
        IDirect3DVertexShader9_Release(vertex);
        IDirect3DPixelShader9_Release(pixel);
    }
    expect(__LINE__, panel->name,
           IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLESTRIP, 2, vertices, sizeof *vertices), wanted);
}

// Draws with valid shaders that do not fit together, for ours only. They would cover some of the
// background, which verify checks, and the valid draws of the packed frame follow in the same scene.
// ValidateDevice must refuse each pair before its draw does, without writing the number of passes, and
// must accept the packed pair afterwards. Wine does not validate the pairs.
static void testRefusedDraws(void)
{
    const struct Frame pairs[] = {
        {"dcl_texcoord0 o1.xy with v0.zw", shaders.controlVertex, shaders.otherMask, NULL, FALSE},
        {"dcl_texcoord2 v0.yw without an output", shaders.packedVertex, shaders.otherSemantic, NULL, FALSE},
        {"o1.xz and o1.yw with v0.xz and v1.yw", shaders.packedVertex, shaders.split, NULL, FALSE}
    };
    for (size_t i = 0; i < COUNT(pairs); ++i) {
        struct Panel panel = panels[0];
        panel.name = pairs[i].name;
        panel.left += 32; // over the gap between two panels
        fprintf(stderr, "sm3-flow.c: refused draw: %s\n", panel.name);
        OK(IDirect3DDevice9_SetVertexShader(device, pairs[i].vertex));
        OK(IDirect3DDevice9_SetPixelShader(device, pairs[i].branch)); // as drawPanel does again
        DWORD passes = 0xcccccccc;
        expect(__LINE__, panel.name, IDirect3DDevice9_ValidateDevice(device, &passes), D3DERR_INVALIDCALL);
        CHECK(passes == 0xcccccccc);
        drawPanel(&pairs[i], &panel, D3DERR_INVALIDCALL);
    }
    // The pair of the first valid draw
    DWORD passes = 0xcccccccc;
    OK(IDirect3DDevice9_SetVertexShader(device, shaders.packedVertex));
    OK(IDirect3DDevice9_SetPixelShader(device, shaders.packedBranch));
    OK(IDirect3DDevice9_ValidateDevice(device, &passes));
    CHECK(passes == 1);
}

// Read the target back over different contents, and compare every pixel. The X byte is undefined.
static void verify(const struct Frame *frame, IDirect3DSurface9 *target)
{
    static size_t owner[Height][Width]; // index into panels, or COUNT(panels) for the background
    size_t wrong[COUNT(panels) + 1] = {0};
    BOOL failed = FALSE;
    IDirect3DSurface9 *memory = NULL;
    D3DLOCKED_RECT locked = {0};
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) owner[y][x] = COUNT(panels);
    for (size_t i = 0; i < COUNT(panels); ++i)
        for (int y = 0; y < PanelHeight; ++y)
            for (int x = 0; x < PanelWidth; ++x) owner[panels[i].top + y][panels[i].left + x] = i;

    OK(IDirect3DDevice9_CreateOffscreenPlainSurface(device, Width, Height, D3DFMT_X8R8G8B8, D3DPOOL_SYSTEMMEM, &memory,
                                                    NULL));
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, 0));
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x)
            ((DWORD *)((BYTE *)locked.pBits + y * locked.Pitch))[x] = ~wantedColor(frame, owner[y][x]);
    OK(IDirect3DSurface9_UnlockRect(memory));
    OK(IDirect3DDevice9_GetRenderTargetData(device, target, memory));
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, D3DLOCK_READONLY));
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) {
            const DWORD got = ((const DWORD *)((const BYTE *)locked.pBits + y * locked.Pitch))[x] & 0xffffff;
            const size_t i = owner[y][x];
            if (got == wantedColor(frame, i) || wrong[i]++) continue;
            failed = TRUE;
            fprintf(stderr, "sm3-flow.c: %s: %s frame: %s: first wrong pixel %d,%d: got %06lx, want %06lx\n",
                    builtin ? "builtin" : "ours", frame->name, i < COUNT(panels) ? panels[i].name : "background", x, y,
                    got, wantedColor(frame, i));
        }
    OK(IDirect3DSurface9_UnlockRect(memory));
    IDirect3DSurface9_Release(memory);
    if (failed) exit(1);
    fprintf(stderr, "sm3-flow.c: %s: %s frame: all pixels are right\n", builtin ? "builtin" : "ours", frame->name);
}

// One scene without a flush or readback until its end
static void testFrame(const struct Frame *frame, IDirect3DSurface9 *target)
{
    OK(IDirect3DDevice9_SetVertexShader(device, frame->vertex));
    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, 0xff000000 | background, 1.f, 0));
    OK(IDirect3DDevice9_BeginScene(device));
    if (frame->vertex == shaders.packedVertex) testRefusedDraws();
    for (size_t i = 0; i < COUNT(panels); ++i) drawPanel(frame, &panels[i], D3D_OK);
    OK(IDirect3DDevice9_EndScene(device));
    verify(frame, target);
}

static void testShaders(void)
{
    static const D3DVERTEXELEMENT9 elements[] = {
        {0, 0, D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0},
        D3DDECL_END()
    };
    IDirect3DSurface9 *back = NULL;
    IDirect3DVertexDeclaration9 *declaration = NULL;
    OK(IDirect3DDevice9_GetBackBuffer(device, 0, 0, D3DBACKBUFFER_TYPE_MONO, &back));
    OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &declaration));
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode, &shaders.vertex));
    OK(IDirect3DDevice9_CreateVertexShader(device, referenceVertexCode, &shaders.referenceVertex));
    OK(IDirect3DDevice9_CreatePixelShader(device, predicatedCode, &shaders.predicated));
    OK(IDirect3DDevice9_CreatePixelShader(device, loopCode, &shaders.loop));
    OK(IDirect3DDevice9_CreatePixelShader(device, referenceBranchCode, &shaders.referenceBranch));
    OK(IDirect3DDevice9_CreatePixelShader(device, referenceLoopCode, &shaders.referenceLoop));
    CHECK(shaders.vertex && shaders.referenceVertex && shaders.predicated && shaders.loop && shaders.referenceBranch &&
          shaders.referenceLoop);
    checkFunctions(); // before any draw, to have this result even if a frame fails
    if (!builtin)
        testRefusedShaders(refusedPredicates, COUNT(refusedPredicates), predicatedCode, sizeof predicatedCode);

    OK(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
    OK(IDirect3DDevice9_SetVertexShaderConstantF(device, 1, vertexColors[0], COUNT(vertexColors)));
    OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 1, pixelColors[0], COUNT(pixelColors)));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_CULLMODE, D3DCULL_NONE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHABLENDENABLE, FALSE));

    // The first wrong frame ends the program. The frames with subroutines, and then those with packed varyings, are
    // last, even in creation, so that the results of the other frames are known if a DLL cannot create or draw them.
    const struct Frame reference = {"reference", shaders.referenceVertex, shaders.referenceBranch,
                                    shaders.referenceLoop, FALSE};
    const struct Frame predication = {"predication", shaders.vertex, shaders.predicated, shaders.loop, FALSE};
    testFrame(&reference, back);
    if (builtin)
        fprintf(stderr, "sm3-flow.c: builtin: predication frame: NOT DRAWN: the GLSL backend of Wine 9 cannot "
                        "translate setp. Only creation and GetFunction of its shaders are tested here; the "
                        "reference frame has the same expected pixels.\n");
    else
        testFrame(&predication, back);

    OK(IDirect3DDevice9_CreatePixelShader(device, subroutineCode, &shaders.subroutine));
    CHECK(shaders.subroutine);
    checkFunctions();
    if (!builtin)
        testRefusedShaders(refusedSubroutines, COUNT(refusedSubroutines), subroutineCode, sizeof subroutineCode);
    const struct Frame subroutines = {"subroutine", shaders.referenceVertex, shaders.subroutine,
                                      shaders.referenceLoop, TRUE};
    testFrame(&subroutines, back);

    if (builtin) {
        fprintf(stderr, "sm3-flow.c: builtin: context frame: NOT TESTED: it needs setp, as the predication frame\n");
    } else {
        OK(IDirect3DDevice9_CreateVertexShader(device, contextVertexCode, &shaders.contextVertex));
        OK(IDirect3DDevice9_CreatePixelShader(device, contextPixelCode, &shaders.contextPixel));
        CHECK(shaders.contextVertex && shaders.contextPixel);
        checkFunctions();
        const struct Frame context = {"context", shaders.contextVertex, shaders.contextPixel, shaders.loop, FALSE};
        testFrame(&context, back);
    }

    OK(IDirect3DDevice9_CreateVertexShader(device, packedVertexCode, &shaders.packedVertex));
    OK(IDirect3DDevice9_CreateVertexShader(device, controlVertexCode, &shaders.controlVertex));
    OK(IDirect3DDevice9_CreatePixelShader(device, packedBranchCode, &shaders.packedBranch));
    OK(IDirect3DDevice9_CreatePixelShader(device, packedLoopCode, &shaders.packedLoop));
    OK(IDirect3DDevice9_CreatePixelShader(device, controlBranchCode, &shaders.controlBranch));
    OK(IDirect3DDevice9_CreatePixelShader(device, controlLoopCode, &shaders.controlLoop));
    OK(IDirect3DDevice9_CreatePixelShader(device, otherMaskCode, &shaders.otherMask));
    OK(IDirect3DDevice9_CreatePixelShader(device, otherSemanticCode, &shaders.otherSemantic));
    OK(IDirect3DDevice9_CreatePixelShader(device, splitCode, &shaders.split));
    CHECK(shaders.packedVertex && shaders.controlVertex && shaders.packedBranch && shaders.packedLoop &&
          shaders.controlBranch && shaders.controlLoop && shaders.otherMask && shaders.otherSemantic && shaders.split);
    checkFunctions();
    if (!builtin) {
        testRefusedShaders(refusedPackedVertex, COUNT(refusedPackedVertex), packedVertexCode, sizeof packedVertexCode);
        testRefusedShaders(refusedReferenceVertex, COUNT(refusedReferenceVertex), referenceVertexCode,
                           sizeof referenceVertexCode);
        testRefusedShaders(refusedPackedBranch, COUNT(refusedPackedBranch), packedBranchCode, sizeof packedBranchCode);
        testRefusedShaders(refusedSplit, COUNT(refusedSplit), splitCode, sizeof splitCode);
    }
    const struct Frame control = {"packed control", shaders.controlVertex, shaders.controlBranch,
                                  shaders.controlLoop, FALSE};
    const struct Frame packed = {"packed", shaders.packedVertex, shaders.packedBranch, shaders.packedLoop, FALSE};
    testFrame(&control, back);
    if (builtin)
        fprintf(stderr, "sm3-flow.c: builtin: packed frame: NOT DRAWN: Wine 9 keeps only the last semantic declared "
                        "for a register, so with the opposite orders of declaration here nothing links, and the "
                        "varying is 0. Only creation and GetFunction of its shaders are tested here; the packed "
                        "control frame has the same expected pixels.\n");
    else
        testFrame(&packed, back);
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL)); // discards the contents

    // Specializing the shaders for the draws must not have changed their code.
    checkFunctions();

    OK(IDirect3DDevice9_SetVertexShader(device, NULL));
    OK(IDirect3DDevice9_SetPixelShader(device, NULL));
    CHECK(IDirect3DPixelShader9_Release(shaders.split) == 0);
    CHECK(IDirect3DPixelShader9_Release(shaders.otherSemantic) == 0);
    CHECK(IDirect3DPixelShader9_Release(shaders.otherMask) == 0);
    CHECK(IDirect3DPixelShader9_Release(shaders.controlLoop) == 0);
    CHECK(IDirect3DPixelShader9_Release(shaders.controlBranch) == 0);
    CHECK(IDirect3DPixelShader9_Release(shaders.packedLoop) == 0);
    CHECK(IDirect3DPixelShader9_Release(shaders.packedBranch) == 0);
    CHECK(IDirect3DVertexShader9_Release(shaders.controlVertex) == 0);
    CHECK(IDirect3DVertexShader9_Release(shaders.packedVertex) == 0);
    if (!builtin) {
        CHECK(IDirect3DPixelShader9_Release(shaders.contextPixel) == 0);
        CHECK(IDirect3DVertexShader9_Release(shaders.contextVertex) == 0);
    }
    CHECK(IDirect3DPixelShader9_Release(shaders.subroutine) == 0);
    CHECK(IDirect3DPixelShader9_Release(shaders.referenceLoop) == 0);
    CHECK(IDirect3DPixelShader9_Release(shaders.referenceBranch) == 0);
    CHECK(IDirect3DPixelShader9_Release(shaders.loop) == 0);
    CHECK(IDirect3DPixelShader9_Release(shaders.predicated) == 0);
    CHECK(IDirect3DVertexShader9_Release(shaders.referenceVertex) == 0);
    CHECK(IDirect3DVertexShader9_Release(shaders.vertex) == 0);
    // The declaration is still bound, and the swap chain owns the back buffer.
    IDirect3DVertexDeclaration9_Release(declaration);
    IDirect3DSurface9_Release(back);
}

int main(void)
{
    const char *overrides = getenv("WINEDLLOVERRIDES");
    builtin = overrides && strstr(overrides, "d3d9=b");
    CHECK(builtin || (overrides && strstr(overrides, "d3d9=n")));

    const HWND window = CreateWindowW(L"STATIC", L"sm3-flow", WS_POPUP, 0, 0, Width, Height, NULL, NULL,
                                      GetModuleHandleW(NULL), NULL);
    CHECK(window);
    IDirect3D9 *d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    D3DPRESENT_PARAMETERS pp = {
        .BackBufferWidth = Width, .BackBufferHeight = Height, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = window, .Windowed = TRUE
    };
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, window, D3DCREATE_SOFTWARE_VERTEXPROCESSING,
                               &pp, &device));
    CHECK(device);
    testShaders();

    CHECK(IDirect3DDevice9_Release(device) == 0);
    CHECK(IDirect3D9_Release(d3d) == 0);
    CHECK(DestroyWindow(window));
    return 0;
}
