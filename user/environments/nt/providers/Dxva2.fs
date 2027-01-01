/// Pure-F# `dxva2.dll` Core for `rbt_nt.dll` inside the Unified Single Heap.
///
/// 100% pure F# (zero C shims) implementing Win64 DXVA2 COM interfaces backed directly
/// by native RBT-OS `Video/1` (`VideoBroker`) and off-heap `EnvironmentBuffers.BufRef`:
/// - `DXVA2CreateDirect3DDeviceManager9` -> `IDirect3DDeviceManager9`
/// - `IDirect3DDeviceManager9::GetVideoService` -> `IDirectXVideoDecoderService`
/// - `IDirectXVideoDecoderService::CreateSurface` -> zero-copy `IDirect3DSurface9`
/// - `IDirectXVideoDecoderService::CreateVideoDecoder` -> `IDirectXVideoDecoder`
/// - `IDirectXVideoDecoder::{GetBuffer, ReleaseBuffer, BeginFrame, Execute, EndFrame}`
///   submitting off-heap slice/picparam `BufRef`s through `VideoBroker.vcsSubmitPicture`
///   and targeting `IDirect3DSurface9` backed by the EXACT SAME zero-copy `GpuImage`
///   in the `rbt_nt.dll` unified heap!
/// - `IDirect3DSurface9::LockRect` is strictly REFUSED (`E_ACCESSDENIED`) when
///   `VideoGrant.AllowCpuReadback = false`, while `D3D9` GPU rendering consumes the
///   surface zero-copy via `tryAcquireD3d9SurfaceGpuImage`!
module Rbt.Nt.Dxva2

open Video
open VideoBroker
open EnvironmentBuffers

#if RBT_NT

open System.Runtime.InteropServices

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

type NativeCallableAttribute() =
    inherit System.Attribute()

[<CompilerIntrinsic("nativeFunctionPointer")>]
let private nativeFnPtr (fn: 'a) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read32")>]
let private memRead32 (addr: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read64")>]
let private memRead64 (addr: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write32")>]
let private memWrite32 (addr: int64) (v: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write64")>]
let private memWrite64 (addr: int64) (v: int64) : unit = failwith "intrinsic"

#else

open System.Runtime.InteropServices

type NativeCallableAttribute() =
    inherit System.Attribute()

let private memRead32 (addr: int64) : int = Marshal.ReadInt32(nativeint addr)
let private memRead64 (addr: int64) : int64 = Marshal.ReadInt64(nativeint addr)
let private memWrite32 (addr: int64) (v: int) : unit = Marshal.WriteInt32(nativeint addr, v)
let private memWrite64 (addr: int64) (v: int64) : unit = Marshal.WriteInt64(nativeint addr, v)

#endif

// ---- Win32 / COM / DXVA2 Constants ------------------------------------------

[<Literal>]
let S_OK = 0
[<Literal>]
let E_NOTIMPL = 0x80004001
[<Literal>]
let E_NOINTERFACE = 0x80004002
[<Literal>]
let E_POINTER = 0x80004003
[<Literal>]
let E_FAIL = 0x80004005
[<Literal>]
let E_ACCESSDENIED = 0x80070005
[<Literal>]
let E_OUTOFMEMORY = 0x8007000E
[<Literal>]
let E_INVALIDARG = 0x80070057

// DXVA2 buffer types (dxva2api.h)
[<Literal>]
let DXVA2_PictureParametersBufferType = 0
[<Literal>]
let DXVA2_MacroBlockControlBufferType = 1
[<Literal>]
let DXVA2_ResidualDifferenceBufferType = 2
[<Literal>]
let DXVA2_DeblockingControlBufferType = 3
[<Literal>]
let DXVA2_InverseQuantizationMatrixBufferType = 4
[<Literal>]
let DXVA2_SliceControlBufferType = 5
[<Literal>]
let DXVA2_BitStreamDateBufferType = 6

// D3D9 / DXVA2 FourCC formats
[<Literal>]
let D3DFMT_NV12 = 0x3231564E
[<Literal>]
let D3DFMT_P010 = 0x30313050
[<Literal>]
let D3DFMT_A8R8G8B8 = 21

// Non-moving 24-byte COM header layout (exact match with RBT-OS Wic.fs/NativeMem.fs):
//   +0  : int64 lpVtbl
//   +8  : int64 slotId (1-based)
//   +16 : int64 kind
[<Literal>]
let private ComHdrVtbl = 0L
[<Literal>]
let private ComHdrSlot = 8L
[<Literal>]
let private ComHdrKind = 16L
[<Literal>]
let private ComHdrSize = 24L

[<Literal>]
let private KindDeviceManager = 1
[<Literal>]
let private KindDecoderService = 2
[<Literal>]
let private KindVideoDecoder = 3
[<Literal>]
let private KindD3d9Surface = 4

// ---- Standard DXVA2 GUIDs (lo64, hi64 in Win64 memory order) ----------------

let packGuid (d1: uint32) (d2: uint16) (d3: uint16)
             (b0: byte) (b1: byte) (b2: byte) (b3: byte)
             (b4: byte) (b5: byte) (b6: byte) (b7: byte) : struct (int64 * int64) =
    let lo =
        (int64 d1 &&& 0xFFFFFFFFL)
        ||| ((int64 d2 &&& 0xFFFFL) <<< 32)
        ||| ((int64 d3 &&& 0xFFFFL) <<< 48)
    let hi =
        (int64 b0 &&& 0xFFL)
        ||| ((int64 b1 &&& 0xFFL) <<< 8)
        ||| ((int64 b2 &&& 0xFFL) <<< 16)
        ||| ((int64 b3 &&& 0xFFL) <<< 24)
        ||| ((int64 b4 &&& 0xFFL) <<< 32)
        ||| ((int64 b5 &&& 0xFFL) <<< 40)
        ||| ((int64 b6 &&& 0xFFL) <<< 48)
        ||| ((int64 b7 &&& 0xFFL) <<< 56)
    struct (lo, hi)

let writeGuid (addr: int64) (struct (lo, hi): struct (int64 * int64)) : unit =
    memWrite64 addr lo
    memWrite64 (addr + 8L) hi

let guidEq (addr: int64) (struct (lo, hi): struct (int64 * int64)) : bool =
    addr <> 0L && memRead64 addr = lo && memRead64 (addr + 8L) = hi

// Interface IIDs
let IID_IUnknown =
    packGuid 0x00000000u 0x0000us 0x0000us 0xC0uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x46uy

let IID_IDirect3DDeviceManager9 =
    packGuid 0xa0cade0fu 0x06d5us 0x4cf4us 0xa1uy 0xc7uy 0xf3uy 0xcduy 0xd7uy 0x25uy 0xaauy 0x75uy

let IID_IDirectXVideoDecoderService =
    packGuid 0xfc51a551u 0xd5e7us 0x11d9us 0xafuy 0x55uy 0x00uy 0x05uy 0x4euy 0x43uy 0xffuy 0x02uy

let IID_IDirectXVideoDecoder =
    packGuid 0xf2b0810au 0xfd00us 0x43c9us 0x91uy 0x8cuy 0xdfuy 0x94uy 0xe2uy 0xd8uy 0xefuy 0x7duy

let IID_IDirect3DSurface9 =
    packGuid 0x0cfbaf3au 0x9ff6us 0x429aus 0x99uy 0xb3uy 0xa2uy 0x79uy 0x6auy 0xf8uy 0xb8uy 0x9buy

// Codec Decoder Mode GUIDs
let DXVA2_ModeH264_E =
    packGuid 0x1b81be68u 0xa0c7us 0x11d3us 0xb9uy 0x84uy 0x00uy 0xc0uy 0x4fuy 0x2euy 0x73uy 0xc5uy

let DXVA2_ModeHEVC_VLD_Main =
    packGuid 0x5b11d51bu 0x2f4cus 0x4452us 0xbcuy 0xc3uy 0x09uy 0xf2uy 0xa1uy 0x16uy 0x0cuy 0xc0uy

let DXVA2_ModeVP9_VLD_Profile0 =
    packGuid 0x463707f8u 0xa1d0us 0x4585us 0x87uy 0x6duy 0x83uy 0xaauy 0x6duy 0x60uy 0xb8uy 0x9euy

let DXVA2_ModeAV1_VLD_Profile0 =
    packGuid 0xb8be4ccbu 0xcf53us 0x46baus 0x8duy 0x59uy 0xd6uy 0xb8uy 0xa6uy 0xdauy 0x5duy 0x2auy

// ---- Internal COM Object & State Tables (rbtc-safe) -------------------------

[<NoEquality; NoComparison>]
type private ComSlot = {
    mutable Active: bool
    mutable RefCount: int
    mutable Kind: int
    mutable PayloadIdx: int
    mutable HeaderBuf: BufRef option
    mutable Ptr: int64
}

[<NoEquality; NoComparison>]
type private DevMgrState = {
    mutable Active: bool
    mutable ResetToken: int
    mutable D3dDevicePtr: int64
    mutable ConnId: int
    mutable Grant: VideoGrant
    mutable NextHandle: int64
    mutable OpenHandle: int64
}

[<NoEquality; NoComparison>]
type private DecSvcState = {
    mutable Active: bool
    mutable MgrSlot: int
    mutable ConnId: int
    mutable Grant: VideoGrant
}

[<NoEquality; NoComparison>]
type private SurfaceState = {
    mutable Active: bool
    mutable SvcSlot: int
    mutable Width: int
    mutable Height: int
    mutable PixelFormat: int
    mutable D3dFormat: int
    mutable SessionId: int
    mutable BrokerSlot: int
    mutable LastLease: GpuImageHandle option
    mutable LockReadbackBuf: BufRef option
    mutable Locked: bool
}

[<NoEquality; NoComparison>]
type private DecoderState = {
    mutable Active: bool
    mutable SvcSlot: int
    mutable SessionId: int
    mutable Codec: int
    mutable Width: int
    mutable Height: int
    mutable InFrame: bool
    mutable TargetSurfComPtr: int64
    mutable BitstreamBuf: BufRef option
    mutable PicParamBuf: BufRef option
    mutable SliceCtrlBuf: BufRef option
    mutable NextPtsUs: int64
}

let private defaultGrant () : VideoGrant =
    { Directions = VideoDirection.Both
      Codecs = VideoCodec.All
      MaxWidth = 3840
      MaxHeight = 2160
      MaxSurfaces = 16
      MaxBitstreamBytes = 4194304
      AllowCpuReadback = false
      AllowStatelessSlice = true }

let mutable private wiredGrant : VideoGrant =
    { Directions = VideoDirection.Both
      Codecs = VideoCodec.All
      MaxWidth = 3840
      MaxHeight = 2160
      MaxSurfaces = 16
      MaxBitstreamBytes = 4194304
      AllowCpuReadback = false
      AllowStatelessSlice = true }

let mutable private comSlots : ComSlot[] = [||]
let mutable private comSlotCount = 0

let mutable private devMgrs : DevMgrState[] = [||]
let mutable private devMgrCount = 0

let mutable private decSvcs : DecSvcState[] = [||]
let mutable private decSvcCount = 0

let mutable private surfStates : SurfaceState[] = [||]
let mutable private surfStateCount = 0

let mutable private decStates : DecoderState[] = [||]
let mutable private decStateCount = 0

let mutable private nextResetToken = 0x52425401

// Off-heap COM vtable page (populated lazily via EnvBuf.allocRaw)
let mutable private vtblPageBuf : BufRef option = None
let mutable private vtblDevMgr = 0L
let mutable private vtblDecSvc = 0L
let mutable private vtblDecoder = 0L
let mutable private vtblSurface = 0L

// ---- Helpers ----------------------------------------------------------------

let private guidToCodec (guidPtr: int64) : int =
    if guidEq guidPtr DXVA2_ModeH264_E then VideoCodec.H264
    elif guidEq guidPtr DXVA2_ModeHEVC_VLD_Main then VideoCodec.HEVC
    elif guidEq guidPtr DXVA2_ModeVP9_VLD_Profile0 then VideoCodec.VP9
    elif guidEq guidPtr DXVA2_ModeAV1_VLD_Profile0 then VideoCodec.AV1
    else 0

let private d3dFmtToVideoFmt (fmt: int) : int =
    match fmt with
    | D3DFMT_NV12 -> VideoPixelFormat.NV12
    | D3DFMT_P010 -> VideoPixelFormat.P010
    | D3DFMT_A8R8G8B8 -> VideoPixelFormat.BGRA8
    | _ -> 0

let private comSlotOf (self: int64) : ComSlot option =
    if self = 0L then None
    else
        let sid = int (memRead64 (self + ComHdrSlot))
        let idx = sid - 1
        if idx < 0 || idx >= comSlotCount then None
        else
            let cs = comSlots.[idx]
            if cs.Active && cs.Ptr = self then Some cs else None

let private allocComObj (vtbl: int64) (kind: int) (payloadIdx: int) : int64 =
    match EnvironmentBuffers.allocRaw ComHdrSize with
    | None -> 0L
    | Some hdrBuf ->
        let ptr = EnvironmentBuffers.addr hdrBuf
        let mutable idx = -1
        let mutable i = 0
        while i < comSlotCount && idx < 0 do
            if not comSlots.[i].Active then idx <- i
            i <- i + 1
        if idx < 0 then
            let cap = comSlots.Length
            if comSlotCount >= cap then
                let newCap = if cap < 16 then 32 else cap * 2
                let grown = Array.zeroCreate<ComSlot> newCap
                let mutable j = 0
                while j < cap do
                    grown.[j] <- comSlots.[j]
                    j <- j + 1
                while j < newCap do
                    grown.[j] <- { Active = false; RefCount = 0; Kind = 0; PayloadIdx = -1; HeaderBuf = None; Ptr = 0L }
                    j <- j + 1
                comSlots <- grown
            idx <- comSlotCount
            comSlotCount <- comSlotCount + 1
        let cs = comSlots.[idx]
        cs.Active <- true
        cs.RefCount <- 1
        cs.Kind <- kind
        cs.PayloadIdx <- payloadIdx
        cs.HeaderBuf <- Some hdrBuf
        cs.Ptr <- ptr
        memWrite64 (ptr + ComHdrVtbl) vtbl
        memWrite64 (ptr + ComHdrSlot) (int64 (idx + 1))
        memWrite64 (ptr + ComHdrKind) (int64 kind)
        ptr

let private disposePayload (kind: int) (pIdx: int) : unit =
    match kind with
    | KindDeviceManager ->
        if pIdx >= 0 && pIdx < devMgrCount && devMgrs.[pIdx].Active then
            VideoBroker.revokeConnection devMgrs.[pIdx].ConnId
            devMgrs.[pIdx].Active <- false
    | KindDecoderService ->
        if pIdx >= 0 && pIdx < decSvcCount && decSvcs.[pIdx].Active then
            decSvcs.[pIdx].Active <- false
    | KindD3d9Surface ->
        if pIdx >= 0 && pIdx < surfStateCount && surfStates.[pIdx].Active then
            let s = surfStates.[pIdx]
            match s.LastLease with
            | Some h -> VideoBroker.releaseGpuImage h
            | None -> ()
            s.LastLease <- None
            match s.LockReadbackBuf with
            | Some b -> EnvironmentBuffers.release b
            | None -> ()
            s.LockReadbackBuf <- None
            if s.SessionId >= 0 && s.BrokerSlot >= 0 then
                VideoBroker.vcsDestroySurface s.SessionId s.BrokerSlot |> ignore
            s.Active <- false
    | KindVideoDecoder ->
        if pIdx >= 0 && pIdx < decStateCount && decStates.[pIdx].Active then
            let d = decStates.[pIdx]
            match d.BitstreamBuf with | Some b -> EnvironmentBuffers.release b | None -> ()
            match d.PicParamBuf with | Some b -> EnvironmentBuffers.release b | None -> ()
            match d.SliceCtrlBuf with | Some b -> EnvironmentBuffers.release b | None -> ()
            d.BitstreamBuf <- None
            d.PicParamBuf <- None
            d.SliceCtrlBuf <- None
            if d.SessionId >= 0 then
                VideoBroker.closeSession d.SessionId |> ignore
            d.Active <- false
    | _ -> ()

// ---- IUnknown Implementation ------------------------------------------------

[<NativeCallable>]
let comQueryInterface (self: int64) (riid: int64) (ppv: int64) : int =
    if ppv = 0L then E_POINTER
    else
        memWrite64 ppv 0L
        match comSlotOf self with
        | None -> E_INVALIDARG
        | Some cs ->
            let matched =
                guidEq riid IID_IUnknown
                || (cs.Kind = KindDeviceManager && guidEq riid IID_IDirect3DDeviceManager9)
                || (cs.Kind = KindDecoderService && guidEq riid IID_IDirectXVideoDecoderService)
                || (cs.Kind = KindVideoDecoder && guidEq riid IID_IDirectXVideoDecoder)
                || (cs.Kind = KindD3d9Surface && guidEq riid IID_IDirect3DSurface9)
            if not matched then E_NOINTERFACE
            else
                cs.RefCount <- cs.RefCount + 1
                memWrite64 ppv self
                S_OK

[<NativeCallable>]
let comAddRef (self: int64) : int =
    match comSlotOf self with
    | None -> 0
    | Some cs ->
        cs.RefCount <- cs.RefCount + 1
        cs.RefCount

[<NativeCallable>]
let comRelease (self: int64) : int =
    match comSlotOf self with
    | None -> 0
    | Some cs ->
        cs.RefCount <- cs.RefCount - 1
        if cs.RefCount > 0 then cs.RefCount
        else
            let kind = cs.Kind
            let pIdx = cs.PayloadIdx
            cs.Active <- false
            cs.Ptr <- 0L
            match cs.HeaderBuf with
            | Some hb -> EnvironmentBuffers.release hb
            | None -> ()
            cs.HeaderBuf <- None
            disposePayload kind pIdx
            0

// ---- IDirect3DDeviceManager9 Methods ----------------------------------------

[<NativeCallable>]
let mgrResetDevice (self: int64) (pDevice: int64) (resetToken: int) : int =
    match comSlotOf self with
    | Some cs when cs.Kind = KindDeviceManager && cs.PayloadIdx >= 0 && cs.PayloadIdx < devMgrCount ->
        let m = devMgrs.[cs.PayloadIdx]
        if resetToken <> m.ResetToken then E_INVALIDARG
        else
            m.D3dDevicePtr <- pDevice
            S_OK
    | _ -> E_INVALIDARG

[<NativeCallable>]
let mgrOpenDeviceHandle (self: int64) (phDevice: int64) : int =
    if phDevice = 0L then E_POINTER
    else
        match comSlotOf self with
        | Some cs when cs.Kind = KindDeviceManager && cs.PayloadIdx >= 0 && cs.PayloadIdx < devMgrCount ->
            let m = devMgrs.[cs.PayloadIdx]
            m.NextHandle <- m.NextHandle + 1L
            m.OpenHandle <- m.NextHandle
            memWrite64 phDevice m.OpenHandle
            S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let mgrCloseDeviceHandle (self: int64) (hDevice: int64) : int =
    match comSlotOf self with
    | Some cs when cs.Kind = KindDeviceManager && cs.PayloadIdx >= 0 && cs.PayloadIdx < devMgrCount ->
        let m = devMgrs.[cs.PayloadIdx]
        if hDevice = 0L || hDevice <> m.OpenHandle then E_INVALIDARG
        else
            m.OpenHandle <- 0L
            S_OK
    | _ -> E_INVALIDARG

[<NativeCallable>]
let mgrTestDevice (self: int64) (hDevice: int64) : int =
    match comSlotOf self with
    | Some cs when cs.Kind = KindDeviceManager && cs.PayloadIdx >= 0 && cs.PayloadIdx < devMgrCount ->
        let m = devMgrs.[cs.PayloadIdx]
        if hDevice <> 0L && hDevice = m.OpenHandle then S_OK else E_INVALIDARG
    | _ -> E_INVALIDARG

[<NativeCallable>]
let mgrLockDevice (self: int64) (hDevice: int64) (ppDevice: int64) (_fBlock: int) : int =
    if ppDevice = 0L then E_POINTER
    else
        match comSlotOf self with
        | Some cs when cs.Kind = KindDeviceManager && cs.PayloadIdx >= 0 && cs.PayloadIdx < devMgrCount ->
            let m = devMgrs.[cs.PayloadIdx]
            if hDevice = 0L || hDevice <> m.OpenHandle then E_INVALIDARG
            else
                memWrite64 ppDevice m.D3dDevicePtr
                S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let mgrUnlockDevice (self: int64) (hDevice: int64) (_fSaveState: int) : int =
    match comSlotOf self with
    | Some cs when cs.Kind = KindDeviceManager && cs.PayloadIdx >= 0 && cs.PayloadIdx < devMgrCount ->
        let m = devMgrs.[cs.PayloadIdx]
        if hDevice <> 0L && hDevice = m.OpenHandle then S_OK else E_INVALIDARG
    | _ -> E_INVALIDARG

// ---- IDirectXVideoDecoderService Methods ------------------------------------

[<NativeCallable>]
let svcCreateSurface (self: int64) (width: int) (height: int) (backBuffers: int) (format: int) (_pool: int) (_usage: int) (_dxvaType: int) (ppSurfaces: int64) (_pSharedHandle: int64) : int =
    if ppSurfaces = 0L || backBuffers < 0 then E_INVALIDARG
    else
        match comSlotOf self with
        | Some cs when cs.Kind = KindDecoderService && cs.PayloadIdx >= 0 && cs.PayloadIdx < decSvcCount ->
            let svc = decSvcs.[cs.PayloadIdx]
            let pxFmt = d3dFmtToVideoFmt format
            let count = backBuffers + 1
            if pxFmt = 0 then E_INVALIDARG
            elif not (grantAllowsResolution svc.Grant width height) then E_ACCESSDENIED
            else
                let mutable liveForSvc = 0
                let mutable k = 0
                while k < surfStateCount do
                    if surfStates.[k].Active && surfStates.[k].SvcSlot = cs.PayloadIdx then liveForSvc <- liveForSvc + 1
                    k <- k + 1
                if liveForSvc + count > svc.Grant.MaxSurfaces then E_OUTOFMEMORY
                else
                    let mutable ok = true
                    let mutable n = 0
                    while n < count && ok do
                        let mutable idx = -1
                        let mutable i = 0
                        while i < surfStateCount && idx < 0 do
                            if not surfStates.[i].Active then idx <- i
                            i <- i + 1
                        if idx < 0 then
                            let cap = surfStates.Length
                            if surfStateCount >= cap then
                                let newCap = if cap < 16 then 32 else cap * 2
                                let grown = Array.zeroCreate<SurfaceState> newCap
                                let mutable j = 0
                                while j < cap do
                                    grown.[j] <- surfStates.[j]
                                    j <- j + 1
                                while j < newCap do
                                    grown.[j] <- { Active = false; SvcSlot = -1; Width = 0; Height = 0; PixelFormat = 0; D3dFormat = 0; SessionId = -1; BrokerSlot = -1; LastLease = None; LockReadbackBuf = None; Locked = false }
                                    j <- j + 1
                                surfStates <- grown
                            idx <- surfStateCount
                            surfStateCount <- surfStateCount + 1
                        let st = surfStates.[idx]
                        st.Active <- true
                        st.SvcSlot <- cs.PayloadIdx
                        st.Width <- width
                        st.Height <- height
                        st.PixelFormat <- pxFmt
                        st.D3dFormat <- format
                        st.SessionId <- -1
                        st.BrokerSlot <- -1
                        st.LastLease <- None
                        st.LockReadbackBuf <- None
                        st.Locked <- false
                        let comPtr = allocComObj vtblSurface KindD3d9Surface idx
                        if comPtr = 0L then
                            st.Active <- false
                            ok <- false
                        else
                            memWrite64 (ppSurfaces + int64 (n * 8)) comPtr
                        n <- n + 1
                    if ok then S_OK else E_OUTOFMEMORY
        | _ -> E_INVALIDARG

[<NativeCallable>]
let svcGetDecoderDeviceGuids (self: int64) (pCount: int64) (pGuidsBuf: int64) : int =
    if pCount = 0L then E_POINTER
    else
        match comSlotOf self with
        | Some cs when cs.Kind = KindDecoderService && cs.PayloadIdx >= 0 && cs.PayloadIdx < decSvcCount ->
            let g = decSvcs.[cs.PayloadIdx].Grant
            let mutable cnt = 0
            let emit guid =
                if pGuidsBuf <> 0L then writeGuid (pGuidsBuf + int64 (cnt * 16)) guid
                cnt <- cnt + 1
            if grantAllowsDirection g VideoDirection.Decode then
                if grantAllowsCodec g VideoCodec.H264 then emit DXVA2_ModeH264_E
                if grantAllowsCodec g VideoCodec.HEVC then emit DXVA2_ModeHEVC_VLD_Main
                if grantAllowsCodec g VideoCodec.VP9 then emit DXVA2_ModeVP9_VLD_Profile0
                if grantAllowsCodec g VideoCodec.AV1 then emit DXVA2_ModeAV1_VLD_Profile0
            memWrite32 pCount cnt
            S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let svcGetDecoderRenderTargets (self: int64) (guidPtr: int64) (pCount: int64) (pFormatsBuf: int64) : int =
    if pCount = 0L || guidPtr = 0L then E_POINTER
    else
        match comSlotOf self with
        | Some cs when cs.Kind = KindDecoderService && cs.PayloadIdx >= 0 && cs.PayloadIdx < decSvcCount ->
            let codec = guidToCodec guidPtr
            if not (grantAllowsCodec decSvcs.[cs.PayloadIdx].Grant codec) then E_INVALIDARG
            else
                if pFormatsBuf <> 0L then
                    memWrite32 pFormatsBuf D3DFMT_NV12
                    memWrite32 (pFormatsBuf + 4L) D3DFMT_P010
                memWrite32 pCount 2
                S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let svcGetDecoderConfigurations (self: int64) (guidPtr: int64) (_pVideoDesc: int64) (_pReserved: int64) (pCount: int64) (pConfigsBuf: int64) : int =
    if pCount = 0L || guidPtr = 0L then E_POINTER
    else
        match comSlotOf self with
        | Some cs when cs.Kind = KindDecoderService && cs.PayloadIdx >= 0 && cs.PayloadIdx < decSvcCount ->
            let codec = guidToCodec guidPtr
            if not (grantAllowsCodec decSvcs.[cs.PayloadIdx].Grant codec) then E_INVALIDARG
            else
                if pConfigsBuf <> 0L then
                    // ConfigBitstreamRaw = 2 (off-heap slice buffer submission) at offset +32
                    memWrite32 (pConfigsBuf + 32L) 2
                memWrite32 pCount 1
                S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let svcCreateVideoDecoder (self: int64) (guidPtr: int64) (pVideoDesc: int64) (_pConfig: int64) (ppRenderTargets: int64) (numRenderTargets: int) (ppDecode: int64) : int =
    if guidPtr = 0L || pVideoDesc = 0L || ppRenderTargets = 0L || ppDecode = 0L || numRenderTargets <= 0 then
        E_INVALIDARG
    else
        memWrite64 ppDecode 0L
        match comSlotOf self with
        | Some cs when cs.Kind = KindDecoderService && cs.PayloadIdx >= 0 && cs.PayloadIdx < decSvcCount ->
            let svc = decSvcs.[cs.PayloadIdx]
            let codec = guidToCodec guidPtr
            // DXVA2_VideoDesc layout: +0 SampleWidth (u32), +4 SampleHeight (u32), ..., +20 Format (D3DFORMAT)
            let width = memRead32 (pVideoDesc + 0L)
            let height = memRead32 (pVideoDesc + 4L)
            let d3dFmt = memRead32 (pVideoDesc + 20L)
            let pxFmt = let f = d3dFmtToVideoFmt d3dFmt in if f = 0 then VideoPixelFormat.NV12 else f
            if codec = 0 then E_INVALIDARG
            else
                match VideoBroker.openDecode svc.ConnId
                        { Codec = codec
                          Profile = 0
                          Width = width
                          Height = height
                          PixelFormat = pxFmt
                          SurfaceCount = numRenderTargets
                          Backend = VideoBackend.HostHardware
                          Flags = VideoFlags.StatelessVcs } with
                | Error VideoStatus.UnsupportedCodec -> E_INVALIDARG
                | Error VideoStatus.ResolutionExceeded
                | Error VideoStatus.DirectionDenied
                | Error VideoStatus.StatelessDenied -> E_ACCESSDENIED
                | Error VideoStatus.SurfaceQuotaExceeded
                | Error VideoStatus.OutOfMemory -> E_OUTOFMEMORY
                | Error _ -> E_FAIL
                | Ok sid ->
                    // Bind each IDirect3DSurface9 render target to a validated Video/1 VCS-IR local slot!
                    let mutable bindOk = true
                    let mutable rt = 0
                    while rt < numRenderTargets && bindOk do
                        let surfComPtr = memRead64 (ppRenderTargets + int64 (rt * 8))
                        match comSlotOf surfComPtr with
                        | Some scs when scs.Kind = KindD3d9Surface && scs.PayloadIdx >= 0 && scs.PayloadIdx < surfStateCount ->
                            let s = surfStates.[scs.PayloadIdx]
                            if VideoBroker.vcsCreateSurface sid rt s.Width s.Height s.PixelFormat <> VideoStatus.Ok then
                                bindOk <- false
                            else
                                s.SessionId <- sid
                                s.BrokerSlot <- rt
                        | _ -> bindOk <- false
                        rt <- rt + 1

                    if not bindOk then
                        VideoBroker.closeSession sid |> ignore
                        E_INVALIDARG
                    else
                        // Pre-allocate off-heap EnvBuf buffers for GetBuffer (zero GC heap copies!).
                        let bsCap = if svc.Grant.MaxBitstreamBytes > 65536 then 65536L else int64 svc.Grant.MaxBitstreamBytes
                        match EnvironmentBuffers.allocRaw bsCap, EnvironmentBuffers.allocRaw 4096L, EnvironmentBuffers.allocRaw 4096L with
                        | Some bsBuf, Some ppBuf, Some scBuf ->
                            let mutable idx = -1
                            let mutable i = 0
                            while i < decStateCount && idx < 0 do
                                if not decStates.[i].Active then idx <- i
                                i <- i + 1
                            if idx < 0 then
                                let cap = decStates.Length
                                if decStateCount >= cap then
                                    let newCap = if cap < 8 then 16 else cap * 2
                                    let grown = Array.zeroCreate<DecoderState> newCap
                                    let mutable j = 0
                                    while j < cap do
                                        grown.[j] <- decStates.[j]
                                        j <- j + 1
                                    while j < newCap do
                                        grown.[j] <-
                                            { Active = false; SvcSlot = -1; SessionId = -1; Codec = 0; Width = 0; Height = 0
                                              InFrame = false; TargetSurfComPtr = 0L; BitstreamBuf = None; PicParamBuf = None
                                              SliceCtrlBuf = None; NextPtsUs = 0L }
                                        j <- j + 1
                                    decStates <- grown
                                idx <- decStateCount
                                decStateCount <- decStateCount + 1
                            let ds = decStates.[idx]
                            ds.Active <- true
                            ds.SvcSlot <- cs.PayloadIdx
                            ds.SessionId <- sid
                            ds.Codec <- codec
                            ds.Width <- width
                            ds.Height <- height
                            ds.InFrame <- false
                            ds.TargetSurfComPtr <- 0L
                            ds.BitstreamBuf <- Some bsBuf
                            ds.PicParamBuf <- Some ppBuf
                            ds.SliceCtrlBuf <- Some scBuf
                            ds.NextPtsUs <- 0L
                            let decPtr = allocComObj vtblDecoder KindVideoDecoder idx
                            if decPtr = 0L then
                                disposePayload KindVideoDecoder idx
                                E_OUTOFMEMORY
                            else
                                memWrite64 ppDecode decPtr
                                S_OK
                        | bsOpt, ppOpt, scOpt ->
                            match bsOpt with | Some b -> EnvironmentBuffers.release b | None -> ()
                            match ppOpt with | Some b -> EnvironmentBuffers.release b | None -> ()
                            match scOpt with | Some b -> EnvironmentBuffers.release b | None -> ()
                            VideoBroker.closeSession sid |> ignore
                            E_OUTOFMEMORY
        | _ -> E_INVALIDARG

// ---- IDirectXVideoDecoder Methods -------------------------------------------

[<NativeCallable>]
let decGetBuffer (self: int64) (bufferType: int) (ppBuffer: int64) (pBufferSize: int64) : int =
    if ppBuffer = 0L || pBufferSize = 0L then E_POINTER
    else
        match comSlotOf self with
        | Some cs when cs.Kind = KindVideoDecoder && cs.PayloadIdx >= 0 && cs.PayloadIdx < decStateCount ->
            let ds = decStates.[cs.PayloadIdx]
            let bOpt =
                match bufferType with
                | DXVA2_BitStreamDateBufferType -> ds.BitstreamBuf
                | DXVA2_PictureParametersBufferType -> ds.PicParamBuf
                | DXVA2_SliceControlBufferType -> ds.SliceCtrlBuf
                | _ -> None
            match bOpt with
            | None -> E_INVALIDARG
            | Some b ->
                memWrite64 ppBuffer (EnvironmentBuffers.addr b)
                memWrite32 pBufferSize (int (EnvironmentBuffers.length b))
                S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let decReleaseBuffer (self: int64) (_bufferType: int) : int =
    match comSlotOf self with
    | Some cs when cs.Kind = KindVideoDecoder -> S_OK
    | _ -> E_INVALIDARG

[<NativeCallable>]
let decBeginFrame (self: int64) (pRenderTarget: int64) (_pvPVPData: int64) : int =
    if pRenderTarget = 0L then E_INVALIDARG
    else
        match comSlotOf self with
        | Some cs when cs.Kind = KindVideoDecoder && cs.PayloadIdx >= 0 && cs.PayloadIdx < decStateCount ->
            let ds = decStates.[cs.PayloadIdx]
            match comSlotOf pRenderTarget with
            | Some scs when scs.Kind = KindD3d9Surface && scs.PayloadIdx >= 0 && scs.PayloadIdx < surfStateCount ->
                let st = surfStates.[scs.PayloadIdx]
                if st.SessionId <> ds.SessionId then E_INVALIDARG
                else
                    ds.InFrame <- true
                    ds.TargetSurfComPtr <- pRenderTarget
                    S_OK
            | _ -> E_INVALIDARG
        | _ -> E_INVALIDARG

/// Execute DXVA2 decode into the target `IDirect3DSurface9`.
/// `pExecuteParams` layout (compact DXVA2_DecodeExecuteParams):
///   +0  : int32 NumCompBuffers
///   +4  : int32 BitstreamDataSize (bytes written into DXVA2_BitStreamDateBufferType)
///   +8  : int32 NumRefSlots (0..4)
///   +12 : int32 RefSlot0..RefSlot3 (at +12, +16, +20, +24)
[<NativeCallable>]
let decExecute (self: int64) (pExecuteParams: int64) : int =
    if pExecuteParams = 0L then E_INVALIDARG
    else
        match comSlotOf self with
        | Some cs when cs.Kind = KindVideoDecoder && cs.PayloadIdx >= 0 && cs.PayloadIdx < decStateCount ->
            let ds = decStates.[cs.PayloadIdx]
            if not ds.InFrame then E_FAIL
            else
                match comSlotOf ds.TargetSurfComPtr, ds.BitstreamBuf with
                | Some scs, Some bsBuf when scs.Kind = KindD3d9Surface && scs.PayloadIdx >= 0 && scs.PayloadIdx < surfStateCount ->
                    let target = surfStates.[scs.PayloadIdx]
                    let byteLen = memRead32 (pExecuteParams + 4L)
                    let numRefs = memRead32 (pExecuteParams + 8L)
                    let r0 = memRead32 (pExecuteParams + 12L)
                    let r1 = memRead32 (pExecuteParams + 16L)
                    let r2 = memRead32 (pExecuteParams + 20L)
                    let r3 = memRead32 (pExecuteParams + 24L)
                    ds.NextPtsUs <- ds.NextPtsUs + 16667L
                    let vcsParams : VcsCodecParams = {
                        Codec = ds.Codec
                        Profile = 0
                        PictureType = if numRefs = 0 then 0 else 1
                        SliceType = if numRefs = 0 then 2 else 0
                        Width = target.Width
                        Height = target.Height
                        Qp = 26
                        Poc = int (ds.NextPtsUs / 16667L)
                        NumRefSlots = numRefs
                        RefSlot0 = r0
                        RefSlot1 = r1
                        RefSlot2 = r2
                        RefSlot3 = r3
                        Flags = VideoFlags.StatelessVcs
                    }
                    match VideoBroker.vcsSubmitPicture ds.SessionId target.BrokerSlot ds.NextPtsUs vcsParams bsBuf byteLen with
                    | Error VideoStatus.InvalidRefSlot
                    | Error VideoStatus.InvalidSlot -> E_INVALIDARG
                    | Error VideoStatus.BitstreamTooLarge -> E_OUTOFMEMORY
                    | Error _ -> E_FAIL
                    | Ok _ ->
                        match target.LastLease with
                        | Some prev -> VideoBroker.releaseGpuImage prev
                        | None -> ()
                        target.LastLease <- None
                        match VideoBroker.vcsExportGpuImage ds.SessionId target.BrokerSlot with
                        | Ok lease ->
                            target.LastLease <- Some lease
                            S_OK
                        | Error _ -> E_FAIL
                | _ -> E_FAIL
        | _ -> E_INVALIDARG

[<NativeCallable>]
let decEndFrame (self: int64) (_pHandleComplete: int64) : int =
    match comSlotOf self with
    | Some cs when cs.Kind = KindVideoDecoder && cs.PayloadIdx >= 0 && cs.PayloadIdx < decStateCount ->
        let ds = decStates.[cs.PayloadIdx]
        if not ds.InFrame then E_FAIL
        else
            ds.InFrame <- false
            S_OK
    | _ -> E_INVALIDARG

// ---- IDirect3DSurface9 (Zero-Copy Video Surface) Methods --------------------

[<NativeCallable>]
let surfGetDesc (self: int64) (pDesc: int64) : int =
    if pDesc = 0L then E_POINTER
    else
        match comSlotOf self with
        | Some cs when cs.Kind = KindD3d9Surface && cs.PayloadIdx >= 0 && cs.PayloadIdx < surfStateCount ->
            let st = surfStates.[cs.PayloadIdx]
            // D3DSURFACE_DESC: +0 Format, +4 Type (3=SURFACE), +8 Usage, +12 Pool, +16 MultiSampleType, +20 Quality, +24 Width, +28 Height
            memWrite32 (pDesc + 0L) st.D3dFormat
            memWrite32 (pDesc + 4L) 3
            memWrite32 (pDesc + 24L) st.Width
            memWrite32 (pDesc + 28L) st.Height
            S_OK
        | _ -> E_INVALIDARG

/// `IDirect3DSurface9::LockRect` — strictly REFUSED (`E_ACCESSDENIED`) when `AllowCpuReadback = false`!
[<NativeCallable>]
let surfLockRect (self: int64) (pLockedRect: int64) (_pRect: int64) (_flags: int) : int =
    if pLockedRect = 0L then E_POINTER
    else
        match comSlotOf self with
        | Some cs when cs.Kind = KindD3d9Surface && cs.PayloadIdx >= 0 && cs.PayloadIdx < surfStateCount ->
            let st = surfStates.[cs.PayloadIdx]
            match st.LastLease with
            | None -> E_FAIL
            | Some lease ->
                let struct (sy, _, totalBytes) = surfaceLayout st.Width st.Height st.PixelFormat
                let allocLen = if totalBytes > 65536L then 65536L else totalBytes
                match EnvironmentBuffers.allocRaw allocLen with
                | None -> E_OUTOFMEMORY
                | Some rbBuf ->
                    match VideoBroker.readbackFrame st.SessionId lease.Image.LeaseId lease.Image.Generation rbBuf (int allocLen) with
                    | Error VideoStatus.ReadbackDenied ->
                        EnvironmentBuffers.release rbBuf
                        E_ACCESSDENIED
                    | Error _ ->
                        EnvironmentBuffers.release rbBuf
                        E_FAIL
                    | Ok _ ->
                        match st.LockReadbackBuf with
                        | Some old -> EnvironmentBuffers.release old
                        | None -> ()
                        st.LockReadbackBuf <- Some rbBuf
                        st.Locked <- true
                        // D3DLOCKED_RECT: +0 Pitch (i32), +8 pBits (void*)
                        memWrite32 (pLockedRect + 0L) sy
                        memWrite64 (pLockedRect + 8L) (EnvironmentBuffers.addr rbBuf)
                        S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let surfUnlockRect (self: int64) : int =
    match comSlotOf self with
    | Some cs when cs.Kind = KindD3d9Surface && cs.PayloadIdx >= 0 && cs.PayloadIdx < surfStateCount ->
        let st = surfStates.[cs.PayloadIdx]
        st.Locked <- false
        match st.LockReadbackBuf with
        | Some b -> EnvironmentBuffers.release b
        | None -> ()
        st.LockReadbackBuf <- None
        S_OK
    | _ -> E_INVALIDARG

// ---- Vtable Initialization (100% Pure F#) -----------------------------------

let private setVtblSlot (baseAddr: int64) (slot: int) (fnPtr: int64) : unit =
    memWrite64 (baseAddr + int64 (slot * 8)) fnPtr

[<NativeCallable>]
let private stubUnimpl (_self: int64) : int = E_NOTIMPL

[<NativeCallable>]
let mgrGetVideoService (self: int64) (hDevice: int64) (riid: int64) (ppService: int64) : int =
    if ppService = 0L then E_POINTER
    else
        memWrite64 ppService 0L
        if riid <> 0L && not (guidEq riid IID_IDirectXVideoDecoderService) && not (guidEq riid IID_IUnknown) then
            E_NOINTERFACE
        else
            match comSlotOf self with
            | Some cs when cs.Kind = KindDeviceManager && cs.PayloadIdx >= 0 && cs.PayloadIdx < devMgrCount ->
                let m = devMgrs.[cs.PayloadIdx]
                if hDevice = 0L || hDevice <> m.OpenHandle then E_INVALIDARG
                else
                    let mutable idx = -1
                    let mutable i = 0
                    while i < decSvcCount && idx < 0 do
                        if not decSvcs.[i].Active then idx <- i
                        i <- i + 1
                    if idx < 0 then
                        let cap = decSvcs.Length
                        if decSvcCount >= cap then
                            let newCap = if cap < 8 then 16 else cap * 2
                            let grown = Array.zeroCreate<DecSvcState> newCap
                            let mutable j = 0
                            while j < cap do
                                grown.[j] <- decSvcs.[j]
                                j <- j + 1
                            while j < newCap do
                                grown.[j] <- { Active = false; MgrSlot = -1; ConnId = -1; Grant = defaultGrant () }
                                j <- j + 1
                            decSvcs <- grown
                        idx <- decSvcCount
                        decSvcCount <- decSvcCount + 1
                    let svc = decSvcs.[idx]
                    svc.Active <- true
                    svc.MgrSlot <- cs.PayloadIdx
                    svc.ConnId <- m.ConnId
                    svc.Grant <- m.Grant
                    let svcPtr = allocComObj vtblDecSvc KindDecoderService idx
                    if svcPtr = 0L then
                        svc.Active <- false
                        E_OUTOFMEMORY
                    else
                        memWrite64 ppService svcPtr
                        S_OK
            | _ -> E_INVALIDARG

let private ensureVtables () : bool =
    if vtblDevMgr <> 0L then true
    else
        match EnvironmentBuffers.allocRaw 4096L with
        | None -> false
        | Some page ->
            vtblPageBuf <- Some page
            let baseAddr = EnvironmentBuffers.addr page
            let vMgr = baseAddr + 0L
            let vSvc = baseAddr + 128L
            let vDec = baseAddr + 256L
            let vSurf = baseAddr + 384L
#if RBT_NT
            let qi = nativeFnPtr comQueryInterface
            let ar = nativeFnPtr comAddRef
            let rl = nativeFnPtr comRelease
            let un = nativeFnPtr stubUnimpl

            // IDirect3DDeviceManager9 (10 slots)
            setVtblSlot vMgr 0 qi; setVtblSlot vMgr 1 ar; setVtblSlot vMgr 2 rl
            setVtblSlot vMgr 3 (nativeFnPtr mgrResetDevice)
            setVtblSlot vMgr 4 (nativeFnPtr mgrOpenDeviceHandle)
            setVtblSlot vMgr 5 (nativeFnPtr mgrCloseDeviceHandle)
            setVtblSlot vMgr 6 (nativeFnPtr mgrTestDevice)
            setVtblSlot vMgr 7 (nativeFnPtr mgrLockDevice)
            setVtblSlot vMgr 8 (nativeFnPtr mgrUnlockDevice)
            setVtblSlot vMgr 9 (nativeFnPtr mgrGetVideoService)

            // IDirectXVideoDecoderService (8 slots)
            setVtblSlot vSvc 0 qi; setVtblSlot vSvc 1 ar; setVtblSlot vSvc 2 rl
            setVtblSlot vSvc 3 (nativeFnPtr svcCreateSurface)
            setVtblSlot vSvc 4 (nativeFnPtr svcGetDecoderDeviceGuids)
            setVtblSlot vSvc 5 (nativeFnPtr svcGetDecoderRenderTargets)
            setVtblSlot vSvc 6 (nativeFnPtr svcGetDecoderConfigurations)
            setVtblSlot vSvc 7 (nativeFnPtr svcCreateVideoDecoder)

            // IDirectXVideoDecoder (10 slots)
            setVtblSlot vDec 0 qi; setVtblSlot vDec 1 ar; setVtblSlot vDec 2 rl
            setVtblSlot vDec 3 un // GetVideoDecoderService
            setVtblSlot vDec 4 un // GetCreationParameters
            setVtblSlot vDec 5 (nativeFnPtr decGetBuffer)
            setVtblSlot vDec 6 (nativeFnPtr decReleaseBuffer)
            setVtblSlot vDec 7 (nativeFnPtr decBeginFrame)
            setVtblSlot vDec 8 (nativeFnPtr decEndFrame)
            setVtblSlot vDec 9 (nativeFnPtr decExecute)

            // IDirect3DSurface9 (15 slots: IUnknown[0..2], IDirect3DResource9[3..10], GetDesc[12], LockRect[13], UnlockRect[14])
            setVtblSlot vSurf 0 qi; setVtblSlot vSurf 1 ar; setVtblSlot vSurf 2 rl
            let mutable s = 3
            while s <= 11 do
                setVtblSlot vSurf s un
                s <- s + 1
            setVtblSlot vSurf 12 (nativeFnPtr surfGetDesc)
            setVtblSlot vSurf 13 (nativeFnPtr surfLockRect)
            setVtblSlot vSurf 14 (nativeFnPtr surfUnlockRect)
#else
            // Hosted .NET / fsi: stamp unique non-zero vtable tags for COM pointer verification.
            setVtblSlot vMgr 0 0xD3D90001L
            setVtblSlot vSvc 0 0xD3D90002L
            setVtblSlot vDec 0 0xD3D90003L
            setVtblSlot vSurf 0 0xD3D90004L
#endif
            vtblDevMgr <- vMgr
            vtblDecSvc <- vSvc
            vtblDecoder <- vDec
            vtblSurface <- vSurf
            true

// ---- Public Entrypoint & Zero-Copy D3D9 Interop -----------------------------

let configureProcessGrant (grant: VideoGrant) : unit =
    wiredGrant <- grant

/// Reset all DXVA2 state (for clean test isolation).
let reset () : unit =
    let mutable i = 0
    while i < comSlotCount do
        let cs = comSlots.[i]
        if cs.Active then
            let kind = cs.Kind
            let pIdx = cs.PayloadIdx
            cs.Active <- false
            match cs.HeaderBuf with | Some b -> EnvironmentBuffers.release b | None -> ()
            cs.HeaderBuf <- None
            disposePayload kind pIdx
        i <- i + 1
    match vtblPageBuf with
    | Some b -> EnvironmentBuffers.release b
    | None -> ()
    vtblPageBuf <- None
    vtblDevMgr <- 0L
    vtblDecSvc <- 0L
    vtblDecoder <- 0L
    vtblSurface <- 0L
    comSlots <- [||]; comSlotCount <- 0
    devMgrs <- [||]; devMgrCount <- 0
    decSvcs <- [||]; decSvcCount <- 0
    surfStates <- [||]; surfStateCount <- 0
    decStates <- [||]; decStateCount <- 0
    wiredGrant <- defaultGrant ()

/// Unified-heap zero-copy handoff to `D3D9` (`rbt_nt.dll`):
/// Extracts the EXACT SAME `VideoBroker.GpuConsumerView` backing `IDirect3DSurface9`
/// for `StretchRect` / shader sampling with ZERO CPU readback!
let tryAcquireD3d9SurfaceGpuImage (pSurface: int64) : Result<GpuConsumerView, int> =
    match comSlotOf pSurface with
    | Some cs when cs.Kind = KindD3d9Surface && cs.PayloadIdx >= 0 && cs.PayloadIdx < surfStateCount ->
        let st = surfStates.[cs.PayloadIdx]
        match st.LastLease with
        | Some h -> VideoBroker.acquireGpuConsumerView h
        | None -> Error VideoStatus.InvalidLease
    | _ -> Error VideoStatus.InvalidSlot

/// Standard Win64 `dxva2.dll` entrypoint: `DXVA2CreateDirect3DDeviceManager9`.
let DXVA2CreateDirect3DDeviceManager9 (pResetToken: int64) (ppDeviceManager: int64) : int =
    if pResetToken = 0L || ppDeviceManager = 0L then E_POINTER
    else
        memWrite64 ppDeviceManager 0L
        if not (ensureVtables ()) then E_OUTOFMEMORY
        else
            let connId = VideoBroker.createConnection wiredGrant
            let mutable idx = -1
            let mutable i = 0
            while i < devMgrCount && idx < 0 do
                if not devMgrs.[i].Active then idx <- i
                i <- i + 1
            if idx < 0 then
                let cap = devMgrs.Length
                if devMgrCount >= cap then
                    let newCap = if cap < 8 then 16 else cap * 2
                    let grown = Array.zeroCreate<DevMgrState> newCap
                    let mutable j = 0
                    while j < cap do
                        grown.[j] <- devMgrs.[j]
                        j <- j + 1
                    while j < newCap do
                        grown.[j] <- { Active = false; ResetToken = 0; D3dDevicePtr = 0L; ConnId = -1; Grant = defaultGrant (); NextHandle = 100L; OpenHandle = 0L }
                        j <- j + 1
                    devMgrs <- grown
                idx <- devMgrCount
                devMgrCount <- devMgrCount + 1
            let tok = nextResetToken
            nextResetToken <- nextResetToken + 1
            let m = devMgrs.[idx]
            m.Active <- true
            m.ResetToken <- tok
            m.D3dDevicePtr <- 0L
            m.ConnId <- connId
            m.Grant <- wiredGrant
            m.NextHandle <- 100L
            m.OpenHandle <- 0L
            let mgrPtr = allocComObj vtblDevMgr KindDeviceManager idx
            if mgrPtr = 0L then
                VideoBroker.revokeConnection connId
                m.Active <- false
                E_OUTOFMEMORY
            else
                memWrite32 pResetToken tok
                memWrite64 ppDeviceManager mgrPtr
                S_OK

#if RBT_NT

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DXVA2CreateDirect3DDeviceManager9")>]
let nt_DXVA2CreateDirect3DDeviceManager9 (pResetToken: int64) (ppDeviceManager: int64) : int =
    DXVA2CreateDirect3DDeviceManager9 pResetToken ppDeviceManager

#endif
