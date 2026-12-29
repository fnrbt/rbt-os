// Direct3D 9 rendering. Include after windows.h and d3d9.h. Clears and presents are synchronous.
// Consecutive draws with the same targets, pipeline and textures collect in one batch, which the
// next incompatible operation or EngineFlush sends.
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
// viewport that covers the target; otherwise nothing is cleared. Its low 8 bits count.
HRESULT EngineClear(DWORD flags, D3DCOLOR fill, float z, DWORD stencil);

// Draw a triangle list with the render states and scissor of d3d9.c. With neither shader, the vertices
// are the 32-byte clip-space position and color that D3d9.fs produces. The alpha test is part
// of the pixel shader module that the engine creates. The packet and what it points at are copied.
// The draw may stay pending; a failure of earlier pending draws can also be returned here.
HRESULT EngineDraw(const struct ProgramPacket *packet);

// Hand pending draws to D3d9SendDraw, without waiting for them. It allocates a fresh handle
// for Finish, and handles must increase in submission order, so call it before allocating any
// handle outside the engine or sending any other commands, and before destroying or reading what
// draws may use. Does nothing if no draw is pending.
HRESULT EngineFlush(void);

// Texture stage states of the fixed-function pipeline. EngineReset restores the defaults.
// Every valid state is stored; EnginePrepareFixed rejects what cannot be drawn.
HRESULT EngineSetStage(DWORD stage, DWORD type, DWORD value);
HRESULT EngineGetStage(DWORD stage, DWORD type, DWORD *out);

// Before a fixed-function draw: decide from the stage states whether its vertices need
// texture coordinates. `bound` tells whether stage 0 has a texture.
HRESULT EnginePrepareFixed(BOOL bound);

// Draw the fixed-function packet that D3d9.fs has left in its frame. `clearing` tells that it
// belongs to a clear, which the alpha test does not affect.
HRESULT EngineDrawFixed(BOOL clearing);

// Show the default color target.
HRESULT EnginePresent(void);

// Texture of the default color target, or 0 if there is none. EngineReset replaces it.
UINT64 EngineBackTexture(void);

// Provided by d3d9.c.

// Submit one Render/1 envelope and wait for it. A failure may lose the objects it creates.
HRESULT D3d9Send(const UINT *data, UINT byteCount);
// Submit an envelope that only draws. The data may be overwritten as soon as this returns. It must
// not call back into the engine.
HRESULT D3d9SendDraw(const UINT *data, UINT byteCount);
// Handles increase, across all users of the provider connection.
UINT64 D3d9NextHandle(void);
// Address of struct State.
int64_t D3d9State(void);
// Whether the scissor test is on, and if so its rectangle, exactly as the application set it.
BOOL D3d9Scissor(RECT *out);

#endif
