// Shader models 2 (vs_2_0, ps_2_0) and 3, vertex declarations, streams and event queries for d3d9.c.
// Programs.fs implements them; programs.c holds their storage and COM ABI.
#pragma once
#include <windows.h>
#include <d3d9.h>
#include <stdint.h>

// --- supplied by d3d9.c -------------------------------------------------------

// Add or release one device reference and return the new count.
ULONG D3d9DeviceRef(BOOL add);
IDirect3DDevice9 *D3d9Device(void);
int64_t D3d9State(void);
// Submit the queued draws and wait for all submitted ones. Fails if any of them did, or if the
// device is lost.
HRESULT D3d9Drain(void);

// --- device methods -----------------------------------------------------------

// Expanded for the prototypes here and for the vtable entries below.
#define D3D9_PROGRAM_DEVICE_METHODS(X) \
    X(SetStreamSource, UINT, IDirect3DVertexBuffer9 *, UINT, UINT) \
    X(GetStreamSource, UINT, IDirect3DVertexBuffer9 **, UINT *, UINT *) \
    X(CreateVertexDeclaration, const D3DVERTEXELEMENT9 *, IDirect3DVertexDeclaration9 **) \
    X(SetVertexDeclaration, IDirect3DVertexDeclaration9 *) \
    X(GetVertexDeclaration, IDirect3DVertexDeclaration9 **) \
    X(CreateVertexShader, const DWORD *, IDirect3DVertexShader9 **) \
    X(SetVertexShader, IDirect3DVertexShader9 *) \
    X(GetVertexShader, IDirect3DVertexShader9 **) \
    X(SetVertexShaderConstantF, UINT, const float *, UINT) \
    X(GetVertexShaderConstantF, UINT, float *, UINT) \
    X(SetVertexShaderConstantI, UINT, const int *, UINT) \
    X(GetVertexShaderConstantI, UINT, int *, UINT) \
    X(SetVertexShaderConstantB, UINT, const BOOL *, UINT) \
    X(GetVertexShaderConstantB, UINT, BOOL *, UINT) \
    X(CreatePixelShader, const DWORD *, IDirect3DPixelShader9 **) \
    X(SetPixelShader, IDirect3DPixelShader9 *) \
    X(GetPixelShader, IDirect3DPixelShader9 **) \
    X(SetPixelShaderConstantF, UINT, const float *, UINT) \
    X(GetPixelShaderConstantF, UINT, float *, UINT) \
    X(SetPixelShaderConstantI, UINT, const int *, UINT) \
    X(GetPixelShaderConstantI, UINT, int *, UINT) \
    X(SetPixelShaderConstantB, UINT, const BOOL *, UINT) \
    X(GetPixelShaderConstantB, UINT, BOOL *, UINT) \
    X(CreateQuery, D3DQUERYTYPE, IDirect3DQuery9 **)

#define D3D9_PROGRAM_PROTOTYPE(name, ...) HRESULT WINAPI Program##name(IDirect3DDevice9 *, __VA_ARGS__);
D3D9_PROGRAM_DEVICE_METHODS(D3D9_PROGRAM_PROTOTYPE)
#undef D3D9_PROGRAM_PROTOTYPE

// Designated initializers for IDirect3DDevice9Vtbl. Ends with a comma.
#define D3D9_PROGRAM_SLOT(name, ...) .name = Program##name,
#define D3D9_PROGRAM_METHODS D3D9_PROGRAM_DEVICE_METHODS(D3D9_PROGRAM_SLOT)

// --- draws ----------------------------------------------------------------------

// Pointers are widened. They stay valid, and what they point at unchanged, until
// the next call into the device or one of its objects.
struct ProgramPacket {
    uint64_t vs, vsBytes, ps, psBytes; // Whole token streams, from version to END
    uint64_t vsConstants, psConstants; // float[256][4] and float[224][4]
    // A vertex has a float4 for each input that is not in instanceMask, by ascending v register.
    // Without indices, the vertices are a triangle list. vertexBytes does not include the
    // instances, which follow the vertices.
    uint64_t vertices, vertexBytes, vertexCount;
    uint64_t inputCount, inputLocations; // uint32_t[inputCount]: ascending v registers, of all inputs
    uint64_t samplerMask; // Declared samplers: s0-s15 of the pixel shader, then s0-s3 of the vertex shader in bits 16-19
    // Counts: one more than the highest c register that the shader reads but does not define, or 0
    // if there is none. 256 if a vertex shader addresses c registers relatively. The coefficients
    // of a shader model 2 SINCOS are not included.
    uint64_t vsConstantUsed, psConstantUsed;
    uint64_t colorMask; // Color outputs that the pixel shader writes: 1 for oC0, 3 for oC0 and oC1
    // uint32_t[indexCount]: a triangle list of indices below vertexCount, or both 0. With
    // indices, vertexCount can be anything from 1. indexCount vertices and the instances would
    // together fit 1 MiB.
    uint64_t indices, indexCount;
    // Bit n is set if v[n] advances per instance: a subset of inputLocations, but never all of it.
    // At vertices + vertexBytes there are instanceCount records of a float4 for each of these, by
    // ascending v register. Divisors are already applied. An ordinary draw has mask 0 and count 1.
    // With mask 0, a larger count repeats the geometry. There are at most 2^31 corners in all.
    uint64_t instanceMask, instanceCount;
    // For a draw whose packed geometry can be kept for later draws, the `p` that geometryHit and
    // commitGeometry of Programs.fs take, or else 0. On a hit, the counts above are right, but what
    // vertices and indices point at is only written by a call of packIndexed.
    uint64_t leaseState;
};

// The SetStreamSourceFreq value of a stream below 16, initially 1. d3d9.c validates both arguments.
UINT ProgramFrequency(UINT stream);
void ProgramSetFrequency(UINT stream, UINT frequency);

// Unbind shaders, declaration and streams 1 to 15, zero the constants, and set all stream
// frequencies to 1.
void ProgramReset(void);
// Is a shader of either stage bound?
int ProgramActive(void);
// The shader part of ValidateDevice, for when ProgramActive: can the bound shaders draw together?
// D3DERR_NOTAVAILABLE if a stage has none, D3DERR_INVALIDCALL if the two do not match. The masks
// are those of struct ProgramPacket. Both pointers must be valid; they are only written on success.
HRESULT ProgramValidate(UINT *samplerMask, UINT *colorMask);
// For a successful SetFVF.
void ProgramClearDecl(void);

// `up` is null to use the bound streams and indices. `start` is the first vertex,
// or the first index of an indexed draw. `out` is only written on success.
HRESULT ProgramDraw(D3DPRIMITIVETYPE type, INT base, UINT min, UINT num, UINT start, UINT primitiveCount,
                    BOOL indexed, const void *up, UINT stride, const void *indices, D3DFORMAT format,
                    struct ProgramPacket *out);
