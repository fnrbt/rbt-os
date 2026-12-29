// Expand once for typed C23 method definitions, once for designated vtable
// entries. No variadic or cast function pointers, including for unused slots.
#ifdef D3D9_ENGINE
// d3d9.c, textures.h and programs.h provide these.
#define UNSUPPORTED_COMPACT_METHODS(X)
#else
#define UNSUPPORTED_COMPACT_METHODS(X) \
    X(EvictManagedResources) \
    X(GetDisplayMode, UINT, D3DDISPLAYMODE *) \
    X(GetBackBuffer, UINT, UINT, D3DBACKBUFFER_TYPE, IDirect3DSurface9 **) \
    X(CreateTexture, UINT, UINT, UINT, DWORD, D3DFORMAT, D3DPOOL, IDirect3DTexture9 **, HANDLE *) \
    X(CreateCubeTexture, UINT, UINT, DWORD, D3DFORMAT, D3DPOOL, IDirect3DCubeTexture9 **, HANDLE *) \
    X(CreateRenderTarget, UINT, UINT, D3DFORMAT, D3DMULTISAMPLE_TYPE, DWORD, BOOL, IDirect3DSurface9 **, HANDLE *) \
    X(CreateDepthStencilSurface, UINT, UINT, D3DFORMAT, D3DMULTISAMPLE_TYPE, DWORD, BOOL, IDirect3DSurface9 **, HANDLE *) \
    X(UpdateSurface, IDirect3DSurface9 *, const RECT *, IDirect3DSurface9 *, const POINT *) \
    X(UpdateTexture, IDirect3DBaseTexture9 *, IDirect3DBaseTexture9 *) \
    X(GetRenderTargetData, IDirect3DSurface9 *, IDirect3DSurface9 *) \
    X(StretchRect, IDirect3DSurface9 *, const RECT *, IDirect3DSurface9 *, const RECT *, D3DTEXTUREFILTERTYPE) \
    X(ColorFill, IDirect3DSurface9 *, const RECT *, D3DCOLOR) \
    X(CreateOffscreenPlainSurface, UINT, UINT, D3DFORMAT, D3DPOOL, IDirect3DSurface9 **, HANDLE *) \
    X(SetRenderTarget, DWORD, IDirect3DSurface9 *) \
    X(GetRenderTarget, DWORD, IDirect3DSurface9 **) \
    X(SetDepthStencilSurface, IDirect3DSurface9 *) \
    X(GetDepthStencilSurface, IDirect3DSurface9 **) \
    X(BeginStateBlock) \
    X(EndStateBlock, IDirect3DStateBlock9 **) \
    X(SetScissorRect, const RECT *) \
    X(GetScissorRect, RECT *) \
    X(GetSamplerState, DWORD, D3DSAMPLERSTATETYPE, DWORD *) \
    X(SetSamplerState, DWORD, D3DSAMPLERSTATETYPE, DWORD) \
    X(CreateVertexDeclaration, const D3DVERTEXELEMENT9 *, IDirect3DVertexDeclaration9 **) \
    X(SetVertexDeclaration, IDirect3DVertexDeclaration9 *) \
    X(GetVertexDeclaration, IDirect3DVertexDeclaration9 **) \
    X(CreateVertexShader, const DWORD *, IDirect3DVertexShader9 **) \
    X(SetVertexShaderConstantF, UINT, const float *, UINT) \
    X(GetVertexShaderConstantF, UINT, float *, UINT) \
    X(SetVertexShaderConstantI, UINT, const int *, UINT) \
    X(GetVertexShaderConstantI, UINT, int *, UINT) \
    X(SetVertexShaderConstantB, UINT, const BOOL *, UINT) \
    X(GetVertexShaderConstantB, UINT, BOOL *, UINT) \
    X(CreatePixelShader, const DWORD *, IDirect3DPixelShader9 **) \
    X(SetPixelShaderConstantF, UINT, const float *, UINT) \
    X(GetPixelShaderConstantF, UINT, float *, UINT) \
    X(SetPixelShaderConstantI, UINT, const int *, UINT) \
    X(GetPixelShaderConstantI, UINT, int *, UINT) \
    X(SetPixelShaderConstantB, UINT, const BOOL *, UINT) \
    X(GetPixelShaderConstantB, UINT, BOOL *, UINT) \
    X(CreateQuery, D3DQUERYTYPE, IDirect3DQuery9 **) \
    X(GetTextureStageState, DWORD, D3DTEXTURESTAGESTATETYPE, DWORD *) \
    X(SetTextureStageState, DWORD, D3DTEXTURESTAGESTATETYPE, DWORD) \
    X(SetStreamSourceFreq, UINT, UINT) \
    X(GetStreamSourceFreq, UINT, UINT *)
#endif

// Setters that a state block would record. Calling one while recording makes
// EndStateBlock fail.
#define UNSUPPORTED_STATE_SETTERS(X) \
    X(SetMaterial, const D3DMATERIAL9 *) \
    X(SetLight, DWORD, const D3DLIGHT9 *) \
    X(LightEnable, DWORD, BOOL) \
    X(SetClipPlane, DWORD, const float *) \
    X(SetCurrentTexturePalette, UINT) \
    X(SetNPatchMode, float)

// Getters that a pure device does not have at all.
#define UNSUPPORTED_STATE_GETTERS(X) \
    X(GetMaterial, D3DMATERIAL9 *) \
    X(GetLight, DWORD, D3DLIGHT9 *) \
    X(GetLightEnable, DWORD, BOOL *) \
    X(GetClipPlane, DWORD, float *) \
    X(GetClipStatus, D3DCLIPSTATUS9 *)

#define UNSUPPORTED_DEVICE_METHODS(X) \
    UNSUPPORTED_COMPACT_METHODS(X) \
    X(SetCursorProperties, UINT, UINT, IDirect3DSurface9 *) \
    X(CreateAdditionalSwapChain, D3DPRESENT_PARAMETERS *, IDirect3DSwapChain9 **) \
    X(GetSwapChain, UINT, IDirect3DSwapChain9 **) \
    X(GetRasterStatus, UINT, D3DRASTER_STATUS *) \
    X(SetDialogBoxMode, BOOL) \
    X(CreateVolumeTexture, UINT, UINT, UINT, UINT, DWORD, D3DFORMAT, D3DPOOL, IDirect3DVolumeTexture9 **, HANDLE *) \
    X(GetFrontBufferData, UINT, IDirect3DSurface9 *) \
    X(CreateStateBlock, D3DSTATEBLOCKTYPE, IDirect3DStateBlock9 **) \
    X(SetClipStatus, const D3DCLIPSTATUS9 *) \
    X(ValidateDevice, DWORD *) \
    X(SetPaletteEntries, UINT, const PALETTEENTRY *) \
    X(GetPaletteEntries, UINT, PALETTEENTRY *) \
    X(GetCurrentTexturePalette, UINT *) \
    X(ProcessVertices, UINT, UINT, UINT, IDirect3DVertexBuffer9 *, IDirect3DVertexDeclaration9 *, DWORD) \
    X(DrawRectPatch, UINT, const float *, const D3DRECTPATCH_INFO *) \
    X(DrawTriPatch, UINT, const float *, const D3DTRIPATCH_INFO *) \
    X(DeletePatch, UINT)
