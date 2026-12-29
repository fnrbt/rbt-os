// Direct3D 9 rendering. Include after windows.h and d3d9.h. Consecutive draws with the same
// targets and pipeline collect in one batch, as long as all their textures fit, which the next
// incompatible operation, EngineFlush, EngineDrain or EnginePresent sends. A clear of whole targets
// also stays pending: the first batch of draws to the same targets includes it, and anything else
// sends it on its own. Neither draws nor clears are waited for, but presents are.
#ifndef ENGINE_H
#define ENGINE_H

#include <stdint.h>

// Defined in programs.h.
struct ProgramPacket;

// Create the default targets, destroying the previous ones: BGRA8Unorm color, cleared to
// opaque black, and depth, cleared to 1. D3DFMT_UNKNOWN is no depth, D3DFMT_D24S8 is
// Depth24PlusStencil8 with stencil cleared to 0, and any other format is Depth32Float.
// After a failure there are none.
HRESULT EngineReset(UINT width, UINT height, D3DFORMAT depthFormat);

// Destroy everything, including cached shaders and pipelines. EngineReset starts again.
void EngineShutdown(void);

// Clear the viewport of the current targets, within the scissor if its test is on. Flags:
// D3DCLEAR_TARGET, D3DCLEAR_ZBUFFER, D3DCLEAR_STENCIL. Stencil needs a D24S8 surface and a
// viewport that covers the target; otherwise nothing is cleared. Its low 8 bits count. Whatever was
// pending goes to D3d9SendDraw first. A clear of all of the targets then stays pending, so that its
// failure may show only later, as for draws. One of a part goes to D3d9SendDraw at once.
HRESULT EngineClear(DWORD flags, D3DCOLOR fill, float z, DWORD stencil);

// Draw a triangle list with the render states and scissor of d3d9.c. With neither shader, the vertices
// are the 32-byte clip-space position and color that D3d9.fs produces. The alpha test is part
// of the pixel shader module that the engine creates. The packet and what it points at are copied.
// vsConstantUsed and psConstantUsed are the numbers of float4 registers that the shaders need, from
// c0 on: up to 256 and 224, or 0 for none. Only that many are read.
// The draw may stay pending; a failure of earlier pending draws or a pending clear can also be
// returned here. A draw that is rejected leaves a pending clear in effect.
// With a vs_2_0 shader but no pixel shader, the texture stages take its place. EnginePrepareFixedPixel
// must have succeeded for this draw. samplerMask then does not include stage 0, and colorMask is 1.
HRESULT EngineDraw(const struct ProgramPacket *packet);

// Hand pending draws, or a pending clear, to D3d9SendDraw, without waiting for them. It allocates a
// fresh handle for Finish, and handles must increase in submission order, so call it before
// allocating any handle outside the engine or sending any other commands, and before destroying or
// reading what draws or clears may use. Does nothing if nothing is pending.
HRESULT EngineFlush(void);

// The same, but wait for what was pending, and so for everything submitted before it. Does
// nothing if nothing is pending: earlier submissions may then still be in flight.
HRESULT EngineDrain(void);

// Texture stage states of the fixed-function pipeline. EngineReset restores the defaults.
// Every valid state is stored; EnginePrepareFixed rejects what cannot be drawn.
HRESULT EngineSetStage(DWORD stage, DWORD type, DWORD value);
HRESULT EngineGetStage(DWORD stage, DWORD type, DWORD *out);

// Before a fixed-function draw: decide from the stage states whether its vertices need
// texture coordinates. `bound` tells whether stage 0 has a texture.
HRESULT EnginePrepareFixed(BOOL bound);

// For ValidateDevice: the same decisions as draws, but with a specific error where those return
// D3DERR_NOTAVAILABLE. They change no state.
// The texture stages, as in EnginePrepareFixed. On success the mask is 1 if stage 0 samples its
// texture, or else 0; on failure it is left alone.
HRESULT EngineValidateFixed(BOOL bound, UINT *samplerMask);
// Whether a pixel shader with this ProgramPacket.colorMask can draw, given whether render target 1
// is bound: D3DERR_CONFLICTINGRENDERSTATE if it writes oC1 without a target or with unequal masks.
HRESULT EngineValidateSecond(UINT colorMask, BOOL secondBound);

// Draw the fixed-function packet that D3d9.fs has left in its frame. `clearing` tells that it
// belongs to a clear, which the alpha test does not affect.
HRESULT EngineDrawFixed(BOOL clearing);

// Draws with one shader of model 2 and one fixed-function stage. `outputs` is ProgramVertexOutputs()
// and `inputs` is ProgramPixelInputs(): texture coordinates in bits 0-7, colors in bits 8 and 9.
// The Validate functions change nothing. Their Prepare counterparts accept exactly the same, but fail
// only with D3DERR_NOTAVAILABLE.

// A vertex shader with the texture stages. They need its oD0 if they use the diffuse color, as they do
// when disabled, and if they sample, the oTn that D3DTSS_TEXCOORDINDEX selects: without these,
// D3DERR_NOTAVAILABLE. Other errors, `bound` and the mask are as in EngineValidateFixed, but the mask
// is 1 only if a combination really uses the texture. Prepare each draw before its EngineDraw.
HRESULT EngineValidateFixedPixel(BOOL bound, UINT outputs, UINT *samplerMask);
HRESULT EnginePrepareFixedPixel(BOOL bound, UINT outputs);

// A pixel shader with fixed-function vertices, which can supply both colors and all eight sets of texture
// coordinates: D3DERR_NOTAVAILABLE only for bits above 9. Without a diffuse color in the FVF, v0 is
// white; a specular color or set that it lacks is zero in all components. The texture stages do not
// matter. Prepare each draw after the FVF is set and before D3d9.fs starts it.
HRESULT EngineValidateFixedVertex(UINT inputs);
HRESULT EnginePrepareFixedVertex(UINT inputs);
// In place of EngineDrawFixed(FALSE), for every packet of such a draw. Of `packet`, which
// ProgramFixedVertex fills, this uses ps, psBytes, psConstants, psConstantUsed, colorMask and
// samplerMask.
HRESULT EngineDrawFixedPixelShader(const struct ProgramPacket *packet);

// Show the default color target after any pending draws or clear, in the same submission, and wait
// for it.
HRESULT EnginePresent(void);

// Texture of the default color target, or 0 if there is none. EngineReset replaces it.
UINT64 EngineBackTexture(void);

// Provided by d3d9.c.

// Submit one Render/1 envelope and wait for it and all before it. A failure may lose the objects
// it creates.
HRESULT D3d9Send(const UINT *data, UINT byteCount);
// Submit an envelope in order without waiting for it: draws, clears, or validated updates of
// sampled textures that have a copy in memory. It returns no data and presents nothing. The data
// may be overwritten as soon as this returns. A failure, which may only show later, loses the
// device. It must not call back into the engine.
HRESULT D3d9SendDraw(const UINT *data, UINT byteCount);
// Make the device lost until a Reset succeeds.
void D3d9Lose(void);
// Handles increase, across all users of the provider connection.
UINT64 D3d9NextHandle(void);
// Address of struct State.
int64_t D3d9State(void);
// Whether the scissor test is on, and if so its rectangle, exactly as the application set it.
BOOL D3d9Scissor(RECT *out);

#endif
