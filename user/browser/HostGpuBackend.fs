module HostGpuBackend

// ============================================================================
// Host-side WebGL2 & WebGPU adapter wiring BrowserVmSlots.GpuHostBackend
// to Rbt.Gpu.Virgl.VirglDevice + Rbt.Gpu.Gles3.Gles3Context + Gpu.Wgsl,
// backed by a validating software IVirglTransport (zero Vulkan/QEMU required).
// ============================================================================

open System
open System.Collections.Generic
open System.Text
open Gpu.Ir
open Gpu.Wgsl
open Gpu.Virgl
open Rbt.Gpu.Device
open Rbt.Gpu.Virgl
open Rbt.Gpu.Gles3.Gles3Context

type private VirglRes = {
    Desc: VirglResourceDesc
    Data: byte[]
}

type private VirglVertElem = {
    SrcOff: int
    VbIdx: int
    Format: uint32
}

/// Pure-F# validating + executing IVirglTransport for host tests.
/// Validates every SUBMIT_3D word stream with Gpu.Virgl.decodeAndValidateStream
/// and executes resource uploads, clears, vertex draws, and copies into real
/// RGBA8 backing buffers so Gles3Context and VirglDevice render real pixels.
type SoftwareVirglTransport(name: string) =
    let resources = Dictionary<uint32, VirglRes>()
    let surfaces = Dictionary<uint32, uint32>() // surfaceHandle -> resId
    let vertexElems = Dictionary<uint32, VirglVertElem[]>()
    let createdObjTypes = HashSet<int>()
    let commandsSeen = HashSet<int>()
    let mutable nextFence = 1UL
    let mutable validatedSubmits = 0
    let mutable lastError : string option = Option.None

    let mutable curColorRes = 0u
    let mutable curVeHandle = 0u
    let mutable curVbs : (int * int * uint32)[] = [||] // (stride, offset, resId)
    let mutable curIndexRes = 0u
    let mutable curIndexSize = 2
    let mutable curIndexOff = 0
    let mutable curFsConst : float[] = [||]
    let mutable curVpScaleX = 0.0
    let mutable curVpScaleY = 0.0
    let mutable curVpTransX = 0.0
    let mutable curVpTransY = 0.0

    let clampByte01 (v: float) : byte =
        if v <= 0.0 then 0uy
        elif v >= 1.0 then 255uy
        else byte (int (v * 255.0 + 0.5))

    let bytesPerTexel (fmt: uint32) =
        if fmt = Pipe.FmtR8Unorm then 1
        elif fmt = Pipe.FmtR32G32B32A32Float then 16
        else 4

    let f32At (bs: byte[]) (off: int) : float =
        if off < 0 || off + 4 > bs.Length then 0.0
        else float (BitConverter.ToSingle(bs, off))

    let edgeFn ax ay bx by px py = (px - ax) * (by - ay) - (py - ay) * (bx - ax)

    let executeClear (resId: uint32) (r: float32) (g: float32) (b: float32) (a: float32) =
        match resources.TryGetValue resId with
        | true, res ->
            let cr, cg, cb, ca = clampByte01 (float r), clampByte01 (float g), clampByte01 (float b), clampByte01 (float a)
            let pxCount = int (res.Desc.Width * res.Desc.Height)
            for i = 0 to pxCount - 1 do
                let o = i * 4
                if o + 3 < res.Data.Length then
                    res.Data.[o] <- cr
                    res.Data.[o + 1] <- cg
                    res.Data.[o + 2] <- cb
                    res.Data.[o + 3] <- ca
        | _ -> ()

    let readAttrVec4 (elems: VirglVertElem[]) (idx: int) (vIdx: int) (defX: float) (defY: float) (defZ: float) (defW: float) =
        if idx >= elems.Length then struct (defX, defY, defZ, defW)
        else
            let el = elems.[idx]
            if el.VbIdx >= curVbs.Length then struct (defX, defY, defZ, defW)
            else
                let (stride, vbOff, resId) = curVbs.[el.VbIdx]
                match resources.TryGetValue resId with
                | false, _ -> struct (defX, defY, defZ, defW)
                | true, vb ->
                    let actualStride = if stride > 0 then stride else 16
                    let baseOff = vbOff + vIdx * actualStride + el.SrcOff
                    let x = f32At vb.Data baseOff
                    let y = f32At vb.Data (baseOff + 4)
                    let z = if el.Format = Pipe.FmtR32G32B32Float || el.Format = Pipe.FmtR32G32B32A32Float then f32At vb.Data (baseOff + 8) else defZ
                    let w = if el.Format = Pipe.FmtR32G32B32A32Float then f32At vb.Data (baseOff + 12) else defW
                    struct (x, y, z, w)

    let executeDraw (start: int) (count: int) (indexed: bool) =
        match resources.TryGetValue curColorRes with
        | false, _ -> ()
        | true, rt ->
            let w = int rt.Desc.Width
            let h = int rt.Desc.Height
            let elems =
                match vertexElems.TryGetValue curVeHandle with
                | true, es -> es
                | _ -> [||]
            let tintR = if curFsConst.Length >= 1 then curFsConst.[0] else 1.0
            let tintG = if curFsConst.Length >= 2 then curFsConst.[1] else 1.0
            let tintB = if curFsConst.Length >= 3 then curFsConst.[2] else 1.0
            let tintA = if curFsConst.Length >= 4 then curFsConst.[3] else 1.0
            let sx = if curVpScaleX <> 0.0 then curVpScaleX else float w * 0.5
            let sy = if curVpScaleY <> 0.0 then curVpScaleY else float h * 0.5
            let tx = if curVpScaleX <> 0.0 then curVpTransX else float w * 0.5
            let ty = if curVpScaleY <> 0.0 then curVpTransY else float h * 0.5
            let resolveVertexIdx (k: int) =
                if not indexed then start + k
                else
                    match resources.TryGetValue curIndexRes with
                    | false, _ -> start + k
                    | true, ib ->
                        let byteOff = curIndexOff + (start + k) * curIndexSize
                        if curIndexSize = 2 && byteOff + 2 <= ib.Data.Length then int (BitConverter.ToUInt16(ib.Data, byteOff))
                        elif curIndexSize = 4 && byteOff + 4 <= ib.Data.Length then int (BitConverter.ToUInt32(ib.Data, byteOff))
                        else start + k
            let mutable t = 0
            while t + 2 < count do
                let i0 = resolveVertexIdx t
                let i1 = resolveVertexIdx (t + 1)
                let i2 = resolveVertexIdx (t + 2)
                let struct (x0, y0, _, _) = readAttrVec4 elems 0 i0 0.0 0.0 0.0 1.0
                let struct (x1, y1, _, _) = readAttrVec4 elems 0 i1 0.0 0.0 0.0 1.0
                let struct (x2, y2, _, _) = readAttrVec4 elems 0 i2 0.0 0.0 0.0 1.0
                let struct (r0, g0, b0, a0) =
                    if elems.Length >= 2 then readAttrVec4 elems 1 i0 1.0 0.0 0.0 1.0
                    else struct (1.0, 0.25, 0.25, 1.0)
                let struct (r1, g1, b1, a1) =
                    if elems.Length >= 2 then readAttrVec4 elems 1 i1 0.0 1.0 0.0 1.0
                    else struct (0.25, 1.0, 0.25, 1.0)
                let struct (r2, g2, b2, a2) =
                    if elems.Length >= 2 then readAttrVec4 elems 1 i2 0.0 0.0 1.0 1.0
                    else struct (0.25, 0.25, 1.0, 1.0)
                let px0, py0 = tx + x0 * sx, ty + y0 * sy
                let px1, py1 = tx + x1 * sx, ty + y1 * sy
                let px2, py2 = tx + x2 * sx, ty + y2 * sy
                let area = edgeFn px0 py0 px1 py1 px2 py2
                if area <> 0.0 then
                    let sign = if area > 0.0 then 1.0 else -1.0
                    let invArea = 1.0 / area
                    let xMin = max 0 (int (min px0 (min px1 px2)))
                    let xMax = min (w - 1) (int (max px0 (max px1 px2)))
                    let yMin = max 0 (int (min py0 (min py1 py2)))
                    let yMax = min (h - 1) (int (max py0 (max py1 py2)))
                    for py = yMin to yMax do
                        let cy = float py + 0.5
                        for px = xMin to xMax do
                            let cx = float px + 0.5
                            let w0 = edgeFn px1 py1 px2 py2 cx cy * sign
                            let w1 = edgeFn px2 py2 px0 py0 cx cy * sign
                            let w2 = edgeFn px0 py0 px1 py1 cx cy * sign
                            if w0 >= 0.0 && w1 >= 0.0 && w2 >= 0.0 then
                                let b0' = (w0 * sign) * invArea
                                let b1' = (w1 * sign) * invArea
                                let b2' = (w2 * sign) * invArea
                                let off = (py * w + px) * 4
                                if off + 3 < rt.Data.Length then
                                    rt.Data.[off] <- clampByte01 ((b0' * r0 + b1' * r1 + b2' * r2) * tintR)
                                    rt.Data.[off + 1] <- clampByte01 ((b0' * g0 + b1' * g1 + b2' * g2) * tintG)
                                    rt.Data.[off + 2] <- clampByte01 ((b0' * b0 + b1' * b1 + b2' * b2) * tintB)
                                    rt.Data.[off + 3] <- clampByte01 ((b0' * a0 + b1' * a1 + b2' * a2) * tintA)
                t <- t + 3

    let executeCommands (words: uint32[]) (cmds: DecodedCommand list) =
        for c in cmds do
            commandsSeen.Add c.Cmd |> ignore
            let p = c.Offset + 1
            match c.Cmd with
            | cmd when cmd = ContextCmd.CreateObject ->
                createdObjTypes.Add c.ObjType |> ignore
                let handle = words.[p]
                if c.ObjType = ObjectType.Surface && c.PayloadLen = 5 then
                    surfaces.[handle] <- words.[p + 1]
                elif c.ObjType = ObjectType.VertexElements && c.PayloadLen >= 1 then
                    let cnt = (c.PayloadLen - 1) / 4
                    let arr =
                        Array.init cnt (fun i ->
                            { SrcOff = int words.[p + 1 + i * 4]
                              VbIdx = int words.[p + 1 + i * 4 + 2]
                              Format = words.[p + 1 + i * 4 + 3] })
                    vertexElems.[handle] <- arr
            | cmd when cmd = ContextCmd.BindObject ->
                if c.ObjType = ObjectType.VertexElements && c.PayloadLen = 1 then
                    curVeHandle <- words.[p]
            | cmd when cmd = ContextCmd.SetFramebufferState ->
                if c.PayloadLen >= 2 then
                    let nrCbufs = int words.[p]
                    if nrCbufs >= 1 && c.PayloadLen >= 3 then
                        match surfaces.TryGetValue words.[p + 2] with
                        | true, rid -> curColorRes <- rid
                        | _ -> ()
            | cmd when cmd = ContextCmd.SetViewportState ->
                if c.PayloadLen >= 7 then
                    curVpScaleX <- float (BitConverter.Int32BitsToSingle (int words.[p + 1]))
                    curVpScaleY <- float (BitConverter.Int32BitsToSingle (int words.[p + 2]))
                    curVpTransX <- float (BitConverter.Int32BitsToSingle (int words.[p + 4]))
                    curVpTransY <- float (BitConverter.Int32BitsToSingle (int words.[p + 5]))
            | cmd when cmd = ContextCmd.Clear ->
                if c.PayloadLen = 8 && (words.[p] &&& Pipe.ClearColor0) <> 0u then
                    let r = BitConverter.Int32BitsToSingle (int words.[p + 1])
                    let g = BitConverter.Int32BitsToSingle (int words.[p + 2])
                    let b = BitConverter.Int32BitsToSingle (int words.[p + 3])
                    let a = BitConverter.Int32BitsToSingle (int words.[p + 4])
                    executeClear curColorRes r g b a
            | cmd when cmd = ContextCmd.SetVertexBuffers ->
                let cnt = c.PayloadLen / 3
                curVbs <-
                    Array.init cnt (fun i ->
                        (int words.[p + i * 3], int words.[p + i * 3 + 1], words.[p + i * 3 + 2]))
            | cmd when cmd = ContextCmd.SetIndexBuffer ->
                if c.PayloadLen = 3 then
                    curIndexRes <- words.[p]
                    curIndexSize <- max 2 (int words.[p + 1])
                    curIndexOff <- int words.[p + 2]
                else
                    curIndexRes <- 0u
            | cmd when cmd = ContextCmd.SetConstantBuffer ->
                if c.PayloadLen >= 2 then
                    let shaderType = words.[p]
                    let nWords = c.PayloadLen - 2
                    if shaderType = Pipe.ShaderFragment && nWords >= 4 then
                        curFsConst <- Array.init nWords (fun i -> float (BitConverter.Int32BitsToSingle (int words.[p + 2 + i])))
            | cmd when cmd = ContextCmd.ResourceInlineWrite ->
                if c.PayloadLen >= 11 then
                    let resId = words.[p]
                    let x = int words.[p + 5]
                    let w = int words.[p + 8]
                    let nWords = c.PayloadLen - 11
                    match resources.TryGetValue resId with
                    | true, res ->
                        let raw = Array.zeroCreate<byte> (nWords * 4)
                        Buffer.BlockCopy(words, (p + 11) * 4, raw, 0, raw.Length)
                        let take = min (min w raw.Length) (max 0 (res.Data.Length - x))
                        if take > 0 then Buffer.BlockCopy(raw, 0, res.Data, x, take)
                    | _ -> ()
            | cmd when cmd = ContextCmd.ResourceCopyRegion ->
                if c.PayloadLen = 13 then
                    let dstId = words.[p]
                    let dstX = int words.[p + 2]
                    let srcId = words.[p + 5]
                    let srcX = int words.[p + 7]
                    let sz = int words.[p + 10]
                    match resources.TryGetValue srcId, resources.TryGetValue dstId with
                    | (true, sr), (true, dr) ->
                        let take = min sz (min (max 0 (sr.Data.Length - srcX)) (max 0 (dr.Data.Length - dstX)))
                        if take > 0 then Buffer.BlockCopy(sr.Data, srcX, dr.Data, dstX, take)
                    | _ -> ()
            | cmd when cmd = ContextCmd.DrawVbo ->
                if c.PayloadLen >= 12 then
                    executeDraw (int words.[p]) (int words.[p + 1]) (words.[p + 3] <> 0u)
            | _ -> ()

    member _.ValidatedSubmits = validatedSubmits
    member _.LastError = lastError
    member _.HasObjectType(objType: int) = createdObjTypes.Contains objType
    member _.HasCommand(cmd: int) = commandsSeen.Contains cmd

    interface IVirglTransport with
        member _.DeviceName = name

        member _.CreateResource(resId, desc) =
            let byteSize =
                if desc.Target = Pipe.Buffer then max 1 (int desc.Width)
                else max 1 (int desc.Width * int desc.Height * bytesPerTexel desc.Format)
            resources.[resId] <- { Desc = desc; Data = Array.zeroCreate<byte> byteSize }

        member _.DestroyResource(resId) =
            resources.Remove resId |> ignore

        member _.UploadResource(resId, _level, x, y, _z, w, h, _d, stride, data) =
            match resources.TryGetValue resId with
            | false, _ -> ()
            | true, res ->
                if res.Desc.Target = Pipe.Buffer then
                    let take = min data.Length (max 0 (res.Data.Length - int x))
                    if take > 0 then Buffer.BlockCopy(data, 0, res.Data, int x, take)
                else
                    let bpp = bytesPerTexel res.Desc.Format
                    let dstStride = int res.Desc.Width * bpp
                    let copyRow = min (int w * bpp) (min (int stride) dstStride)
                    for row = 0 to int h - 1 do
                        let srcOff = row * int stride
                        let dstOff = (int y + row) * dstStride + int x * bpp
                        if srcOff + copyRow <= data.Length && dstOff + copyRow <= res.Data.Length then
                            Buffer.BlockCopy(data, srcOff, res.Data, dstOff, copyRow)

        member _.DownloadResource(resId, _level, x, y, _z, w, h, _d, stride, dst) =
            match resources.TryGetValue resId with
            | false, _ -> ()
            | true, res ->
                if res.Desc.Target = Pipe.Buffer then
                    let take = min dst.Length (max 0 (res.Data.Length - int x))
                    if take > 0 then Buffer.BlockCopy(res.Data, int x, dst, 0, take)
                else
                    let bpp = bytesPerTexel res.Desc.Format
                    let srcStride = int res.Desc.Width * bpp
                    let copyRow = min (int w * bpp) (min (int stride) srcStride)
                    for row = 0 to int h - 1 do
                        let srcOff = (int y + row) * srcStride + int x * bpp
                        let dstOff = row * int stride
                        if srcOff + copyRow <= res.Data.Length && dstOff + copyRow <= dst.Length then
                            Buffer.BlockCopy(res.Data, srcOff, dst, dstOff, copyRow)

        member _.Submit3d(words) =
            match decodeAndValidateStream words with
            | Error e ->
                lastError <- Some e
                0UL
            | Ok cmds ->
                validatedSubmits <- validatedSubmits + 1
                executeCommands words cmds
                let f = nextFence
                nextFence <- nextFence + 1UL
                f

        member _.WaitFence(_fence, _timeoutNs) = true

// ---- Helper readers over BrowserVmSlots.GpuHostContext ---------------------

let private rdI32 (b: byte[]) (off: int) : int =
    (int b.[off] &&& 0xFF)
    ||| ((int b.[off + 1] &&& 0xFF) <<< 8)
    ||| ((int b.[off + 2] &&& 0xFF) <<< 16)
    ||| ((int b.[off + 3] &&& 0xFF) <<< 24)

let private readF64 (ctx: BrowserVmSlots.GpuHostContext) (arg: int64) (count: int) : float[] =
    let out = Array.zeroCreate<float> count
    let byteLen = count * 8
    if byteLen <= 0 || arg = 0L then out
    else
        let raw =
            if arg > 0L && arg < 65536L then
                match ctx.ReadBuffer (int arg) with
                | Some bs when bs.Length >= byteLen -> bs
                | _ -> [||]
            else
                let tmp = Array.zeroCreate<byte> byteLen
                if ctx.ReadGuest arg tmp 0 byteLen then tmp else [||]
        if raw.Length >= byteLen then
            Buffer.BlockCopy(raw, 0, out, 0, byteLen)
        out

let private readBytes (ctx: BrowserVmSlots.GpuHostContext) (arg: int64) (byteLen: int) : byte[] =
    if byteLen <= 0 || arg = 0L then [||]
    elif arg > 0L && arg < 65536L then
        match ctx.ReadBuffer (int arg) with
        | Some bs ->
            let take = min byteLen bs.Length
            if take = bs.Length then bs else bs.[0 .. take - 1]
        | Option.None -> [||]
    else
        let tmp = Array.zeroCreate<byte> byteLen
        if ctx.ReadGuest arg tmp 0 byteLen then tmp else [||]

let private writeBytes (ctx: BrowserVmSlots.GpuHostContext) (arg: int64) (src: byte[]) : int =
    if src.Length = 0 || arg = 0L then 0
    elif arg > 0L && arg < 65536L && ctx.WriteBuffer (int arg) src then src.Length
    elif ctx.WriteGuest arg src 0 src.Length then src.Length
    else 0

// ---- WebGPU VirGL3D backend state ------------------------------------------

type private GpuCmdRecord =
    | GCmdBeginRender of cvId: int * loadClear: bool * clear: Color4
    | GCmdRenderPipe of pipeId: int
    | GCmdRenderBindGroup of slot: uint32 * bgId: int
    | GCmdRenderVertexBuf of slot: uint32 * bufId: int * off: uint64
    | GCmdRenderDraw of vc: uint32 * ic: uint32 * fv: uint32 * fi: uint32
    | GCmdEndRender
    | GCmdCopyBufToBuf of srcId: int * srcOff: uint64 * dstId: int * dstOff: uint64 * sz: uint64
    | GCmdCopyTexToBuf of texId: int * dstId: int * dstOff: uint64 * bpr: uint32 * w: uint32 * h: uint32

let private mapBufUsage (u: uint32) =
    let mutable f = BufferUsage.CopySrc ||| BufferUsage.CopyDst
    if (u &&& 0x10u) <> 0u then f <- f ||| BufferUsage.Index
    if (u &&& 0x20u) <> 0u then f <- f ||| BufferUsage.Vertex
    if (u &&& 0x40u) <> 0u then f <- f ||| BufferUsage.Uniform
    if (u &&& 0x80u) <> 0u then f <- f ||| BufferUsage.Storage
    f

let private mapTexFmt (code: int) =
    match code with
    | 1 -> TextureFormat.BGRA8Unorm
    | 2 -> TextureFormat.Depth32Float
    | 3 -> TextureFormat.Depth24Plus
    | 4 -> TextureFormat.Depth24PlusStencil8
    | 5 -> TextureFormat.RGBA8UnormSrgb
    | 6 -> TextureFormat.RGBA16Float
    | 7 -> TextureFormat.RGBA32Float
    | 8 -> TextureFormat.R8Unorm
    | _ -> TextureFormat.RGBA8Unorm

let private mapVtxFmt (code: int) =
    match code with
    | 1 -> VertexFormat.Float32
    | 2 -> VertexFormat.Float32x2
    | 3 -> VertexFormat.Float32x3
    | 4 -> VertexFormat.Float32x4
    | 5 -> VertexFormat.Uint32
    | 6 -> VertexFormat.Int32
    | 7 -> VertexFormat.Unorm8x4
    | _ -> VertexFormat.Float32x3

/// Create a BrowserVmSlots.GpuHostBackend backed by:
///  - WebGL2: Rbt.Gpu.Gles3.Gles3Context over VirglDevice(glTransport)
///  - WebGPU: VirglDevice(gpuTransport) + Gpu.Wgsl.compileModule
///  - WebAudio: WebAudio.dispatchAudioOp audioGraph
let createVirglGles3Backend
    (audioGraph: WebAudio.AudioGraph)
    : BrowserVmSlots.GpuHostBackend * SoftwareVirglTransport * SoftwareVirglTransport =
    let glTransport = SoftwareVirglTransport("SoftwareVirGL-WebGL2")
    let glDev = new VirglDevice(glTransport) :> IGpuDevice
    let glContexts = Dictionary<int, Gles3Context>()
    let glStaged = Dictionary<int, byte[]>()
    let mutable nextGlCtxId = 1

    let glCreate (w: int) (h: int) =
        let id = nextGlCtxId
        nextGlCtxId <- id + 1
        glContexts.[id] <- new Gles3Context(glDev, max 1 w, max 1 h)
        glStaged.[id] <- [||]
        id

    let glStage (ctxId: int) (data: byte[]) =
        match glContexts.ContainsKey ctxId with
        | false -> -1
        | true ->
            glStaged.[ctxId] <- data
            data.Length

    let glCall (ctxId: int) (op: int) (arg: int64) (ctx: BrowserVmSlots.GpuHostContext) : int64 =
        if op = 999 then
            match glContexts.TryGetValue ctxId with
            | true, gl ->
                glContexts.Remove ctxId |> ignore
                glStaged.Remove ctxId |> ignore
                (gl :> IDisposable).Dispose()
            | _ -> ()
            0L
        else
        match glContexts.TryGetValue ctxId with
        | false, _ -> -1L
        | true, gl ->
            let staged = match glStaged.TryGetValue ctxId with true, b -> b | _ -> [||]
            match op with
            | 101 -> int64 (writeBytes ctx arg staged)
            | 102 ->
                glStaged.[ctxId] <- readBytes ctx arg 65536
                0L
            | 1 -> int64 (gl.GetError())
            | 2 ->
                let a = readF64 ctx arg 1
                int64 (gl.GetParameterInt(uint32 a.[0]))
            | 3 ->
                let a = readF64 ctx arg 1
                let bs = Encoding.UTF8.GetBytes(gl.GetString(uint32 a.[0]))
                glStaged.[ctxId] <- bs
                int64 bs.Length
            | 4 -> let a = readF64 ctx arg 2 in gl.Resize(int a.[0], int a.[1]); 0L
            | 5 -> let a = readF64 ctx arg 4 in gl.Viewport(int a.[0], int a.[1], int a.[2], int a.[3]); 0L
            | 6 -> let a = readF64 ctx arg 4 in gl.Scissor(int a.[0], int a.[1], int a.[2], int a.[3]); 0L
            | 7 -> let a = readF64 ctx arg 4 in gl.ClearColor(float32 a.[0], float32 a.[1], float32 a.[2], float32 a.[3]); 0L
            | 8 -> let a = readF64 ctx arg 1 in gl.ClearDepth(float32 a.[0]); 0L
            | 9 -> let a = readF64 ctx arg 1 in gl.ClearStencil(int a.[0]); 0L
            | 10 -> let a = readF64 ctx arg 1 in gl.Clear(uint32 a.[0]); 0L
            | 11 -> let a = readF64 ctx arg 1 in gl.Enable(uint32 a.[0]); 0L
            | 12 -> let a = readF64 ctx arg 1 in gl.Disable(uint32 a.[0]); 0L
            | 24 -> gl.Finish(); 0L
            | 25 -> gl.Flush(); 0L
            | 30 -> int64 (gl.CreateBuffer())
            | 31 -> gl.DeleteBuffer(uint32 arg); 0L
            | 32 -> let a = readF64 ctx arg 2 in gl.BindBuffer(uint32 a.[0], uint32 a.[1]); 0L
            | 33 ->
                let a = readF64 ctx arg 4
                let data = if a.[3] <> 0.0 then Some staged else Option.None
                gl.BufferData(uint32 a.[0], uint64 a.[1], data, uint32 a.[2]); 0L
            | 34 -> let a = readF64 ctx arg 2 in gl.BufferSubData(uint32 a.[0], uint64 a.[1], staged); 0L
            | 40 -> int64 (gl.CreateVertexArray())
            | 42 -> gl.BindVertexArray(uint32 arg); 0L
            | 43 -> gl.EnableVertexAttribArray(uint32 arg); 0L
            | 44 -> gl.DisableVertexAttribArray(uint32 arg); 0L
            | 45 ->
                let a = readF64 ctx arg 6
                gl.VertexAttribPointer(uint32 a.[0], int a.[1], uint32 a.[2], a.[3] <> 0.0, int a.[4], uint64 a.[5]); 0L
            | 50 -> int64 (gl.CreateShader(uint32 arg))
            | 52 -> gl.ShaderSource(uint32 arg, Encoding.UTF8.GetString staged); 0L
            | 53 -> gl.CompileShader(uint32 arg); 0L
            | 54 -> if gl.GetShaderCompileStatus(uint32 arg) then 1L else 0L
            | 55 ->
                let bs = Encoding.UTF8.GetBytes(gl.GetShaderInfoLog(uint32 arg))
                glStaged.[ctxId] <- bs
                int64 bs.Length
            | 56 -> int64 (gl.CreateProgram())
            | 58 -> let a = readF64 ctx arg 2 in gl.AttachShader(uint32 a.[0], uint32 a.[1]); 0L
            | 60 -> gl.LinkProgram(uint32 arg); 0L
            | 61 -> if gl.GetProgramLinkStatus(uint32 arg) then 1L else 0L
            | 62 ->
                let bs = Encoding.UTF8.GetBytes(gl.GetProgramInfoLog(uint32 arg))
                glStaged.[ctxId] <- bs
                int64 bs.Length
            | 63 -> gl.UseProgram(uint32 arg); 0L
            | 64 -> int64 (gl.GetAttribLocation(uint32 arg, Encoding.UTF8.GetString staged))
            | 65 -> int64 (gl.GetUniformLocation(uint32 arg, Encoding.UTF8.GetString staged))
            | 70 -> let a = readF64 ctx arg 2 in gl.Uniform1f(int a.[0], float32 a.[1]); 0L
            | 73 -> let a = readF64 ctx arg 5 in gl.Uniform4f(int a.[0], float32 a.[1], float32 a.[2], float32 a.[3], float32 a.[4]); 0L
            | 74 -> let a = readF64 ctx arg 2 in gl.Uniform1i(int a.[0], int a.[1]); 0L
            | 120 -> let a = readF64 ctx arg 3 in gl.DrawArrays(uint32 a.[0], int a.[1], int a.[2]); 0L
            | 122 -> let a = readF64 ctx arg 4 in gl.DrawElements(uint32 a.[0], int a.[1], uint32 a.[2], uint64 a.[3]); 0L
            | 124 ->
                let a = readF64 ctx arg 6
                let rw, rh = max 0 (int a.[2]), max 0 (int a.[3])
                let dst = Array.zeroCreate<byte> (rw * rh * 4)
                gl.ReadPixels(int a.[0], int a.[1], rw, rh, uint32 a.[4], uint32 a.[5], dst)
                glStaged.[ctxId] <- dst
                int64 dst.Length
            | 125 ->
                let dst = Array.zeroCreate<byte> (gl.Width * gl.Height * 4)
                gl.PresentRgbaTopDown dst
                int64 (ctx.PresentCanvas gl.Width gl.Height dst)
            | _ -> -1L

    // WebGPU over VirglDevice + Gpu.Wgsl
    let gpuTransport = SoftwareVirglTransport("SoftwareVirGL-WebGPU")
    let gpuDev = new VirglDevice(gpuTransport) :> IGpuDevice
    let mutable gpuStaged : byte[] = [||]
    let mutable nextGpuId = 1
    let allocGpuId () = let i = nextGpuId in nextGpuId <- nextGpuId + 1; i
    let buffers = Dictionary<int, GpuBuffer * uint64>()
    let textures = Dictionary<int, GpuTexture * uint32 * uint32 * TextureFormat>()
    let views = Dictionary<int, GpuTextureView * TextureFormat * uint32 * uint32>()
    let samplers = Dictionary<int, GpuSampler>()
    let shaders = Dictionary<int, CompiledModule * Dictionary<string, GpuShaderModule * WgslEntryPoint>>()
    let bgls = Dictionary<int, GpuBindGroupLayout>()
    let bgs = Dictionary<int, GpuBindGroup>()
    let renderPipes = Dictionary<int, GpuRenderPipeline * int option>()
    let encoders = Dictionary<int, List<GpuCmdRecord>>()
    let cmdBufs = Dictionary<int, GpuCmdRecord list>()

    let ensureShaderMod (shId: int) (epName: string) (wantStage: Stage option) =
        let (compiled, mods) = shaders.[shId]
        match mods.TryGetValue epName with
        | true, pair -> Ok pair
        | _ ->
            let epOpt =
                compiled.EntryPoints
                |> List.tryFind (fun e ->
                    (epName = "" || e.Name = epName) &&
                    (match wantStage with
                     | Option.None -> true
                     | Some Stage.Vertex -> e.Stage = Stage.Vertex
                     | Some Stage.Fragment -> e.Stage = Stage.Fragment
                     | Some (Stage.Compute _) -> match e.Stage with Stage.Compute _ -> true | _ -> false))
            match epOpt with
            | Option.None -> Error (sprintf "WGSL entry point '%s' not found" epName)
            | Some ep ->
                match gpuDev.CreateShaderModule { Source = IrKernel ep.Kernel; Label = ep.Name } with
                | Error e -> Error e
                | Ok sm ->
                    mods.[epName] <- (sm, ep)
                    Ok (sm, ep)

    let gpuStage (_reserved: int) (data: byte[]) =
        gpuStaged <- data
        data.Length

    let gpuCall (op: int) (arg: int64) (extra: int64) (ctx: BrowserVmSlots.GpuHostContext) : int64 =
        match op with
        | 1 -> 1L
        | 2 -> gpuStaged <- readBytes ctx arg 65536; 0L
        | 3 -> int64 (writeBytes ctx arg gpuStaged)
        | 10 ->
            let a = readF64 ctx arg 2
            let sz = uint64 (max 1.0 a.[0])
            let h = gpuDev.CreateBuffer { Size = sz; Usage = mapBufUsage (uint32 a.[1]); Label = "webgpu_buf" }
            let id = allocGpuId ()
            buffers.[id] <- (h, sz)
            int64 id
        | 11 ->
            let id = int arg
            match buffers.TryGetValue id with
            | true, (h, _) -> buffers.Remove id |> ignore; gpuDev.DestroyBuffer h
            | _ -> ()
            0L
        | 12 ->
            let a = readF64 ctx arg 2
            let (h, _) = buffers.[int a.[0]]
            if gpuStaged.Length > 0 then gpuDev.WriteBuffer(h, uint64 a.[1], gpuStaged)
            0L
        | 13 ->
            let a = readF64 ctx arg 3
            let (h, _) = buffers.[int a.[0]]
            let sz = max 0 (int a.[2])
            let dst = Array.zeroCreate<byte> sz
            gpuDev.ReadBuffer(h, uint64 a.[1], dst)
            gpuStaged <- dst
            int64 sz
        | 20 ->
            let a = readF64 ctx arg 4
            let w, h = uint32 (max 1.0 a.[0]), uint32 (max 1.0 a.[1])
            let fmt = mapTexFmt (int a.[2])
            let t = gpuDev.CreateTexture {
                Width = w; Height = h; DepthOrArrayLayers = 1u; MipLevelCount = 1u
                Dimension = TextureDimension.D2; Format = fmt
                Usage = TextureUsage.CopySrc ||| TextureUsage.CopyDst ||| TextureUsage.RenderAttachment ||| TextureUsage.TextureBinding
                Label = "webgpu_tex"
            }
            let id = allocGpuId ()
            textures.[id] <- (t, w, h, fmt)
            int64 id
        | 21 ->
            let (t, w, h, fmt) = textures.[int arg]
            let tv = gpuDev.CreateTextureView(t, { Format = Option.None; BaseMipLevel = 0u; MipLevelCount = 1u; BaseArrayLayer = 0u; ArrayLayerCount = 1u })
            let id = allocGpuId ()
            views.[id] <- (tv, fmt, w, h)
            int64 id
        | 22 ->
            let a = readF64 ctx arg 4
            let (t, _, _, _) = textures.[int a.[0]]
            gpuDev.WriteTexture(t, gpuStaged, uint32 a.[1], uint32 a.[2], uint32 a.[3])
            0L
        | 24 ->
            let s = gpuDev.CreateSampler {
                MagFilter = FilterMode.Nearest; MinFilter = FilterMode.Nearest; MipmapFilter = FilterMode.Nearest
                AddressModeU = AddressMode.ClampToEdge; AddressModeV = AddressMode.ClampToEdge; AddressModeW = AddressMode.ClampToEdge
                MaxAnisotropy = 1.0f; Compare = Option.None
            }
            let id = allocGpuId ()
            samplers.[id] <- s
            int64 id
        | 30 ->
            let wgsl = Encoding.UTF8.GetString gpuStaged
            match Gpu.Wgsl.compileModule wgsl with
            | Error e ->
                gpuStaged <- Encoding.UTF8.GetBytes e
                0L
            | Ok compiled ->
                let id = allocGpuId ()
                shaders.[id] <- (compiled, Dictionary())
                int64 id
        | 40 ->
            let n = int extra
            let a = readF64 ctx arg (1 + 3 * n)
            let cnt = int a.[0]
            let entries =
                Array.init cnt (fun i ->
                    { Binding = uint32 a.[1 + i * 3]
                      Visibility = LanguagePrimitives.EnumOfValue<uint32, ShaderStage>(uint32 a.[2 + i * 3])
                      Type =
                        match int a.[3 + i * 3] with
                        | 1 -> BindingType.StorageBuffer true
                        | 2 -> BindingType.StorageBuffer false
                        | 3 -> BindingType.SampledTexture
                        | 4 -> BindingType.Sampler
                        | _ -> BindingType.UniformBuffer })
            let id = allocGpuId ()
            bgls.[id] <- gpuDev.CreateBindGroupLayout { Entries = entries; Label = "webgpu_bgl" }
            int64 id
        | 41 ->
            let n = int extra
            let a = readF64 ctx arg (2 + 5 * n)
            let bglId = int a.[0]
            let cnt = int a.[1]
            let entries =
                Array.init cnt (fun i ->
                    let rid = int a.[4 + i * 5]
                    let res =
                        match int a.[3 + i * 5] with
                        | 1 -> let (tv, _, _, _) = views.[rid] in TextureViewBinding tv
                        | 2 -> SamplerBinding samplers.[rid]
                        | _ -> let (bh, _) = buffers.[rid] in BufferBinding(bh, uint64 a.[5 + i * 5], uint64 a.[6 + i * 5])
                    { Binding = uint32 a.[2 + i * 5]; Resource = res })
            let id = allocGpuId ()
            bgs.[id] <- gpuDev.CreateBindGroup { Layout = bgls.[bglId]; Entries = entries; Label = "webgpu_bg" }
            int64 id
        | 52 ->
            let total = int extra
            let a = readF64 ctx arg total
            let bglIn = int a.[0]
            let vsId = int a.[1]
            let fsId = int a.[2]
            let targetFmt = mapTexFmt (int a.[3])
            let topo =
                match int a.[7] with
                | 1 -> PrimitiveTopology.LineList
                | 2 -> PrimitiveTopology.LineStrip
                | 3 -> PrimitiveTopology.TriangleStrip
                | 4 -> PrimitiveTopology.PointList
                | _ -> PrimitiveTopology.TriangleList
            let cull =
                match int a.[8] with
                | 1 -> CullMode.Front
                | 2 -> CullMode.Back
                | _ -> CullMode.None
            let vbCount = int a.[9]
            let mutable cur = 10
            let vbs = List<VertexBufferLayout>()
            for _ in 0 .. vbCount - 1 do
                let stride = uint64 a.[cur]
                let step = if int a.[cur + 1] = 1 then VertexStepMode.Instance else VertexStepMode.Vertex
                let ac = int a.[cur + 2]
                cur <- cur + 3
                let attrs =
                    Array.init ac (fun _ ->
                        let fmt = mapVtxFmt (int a.[cur])
                        let off = uint64 a.[cur + 1]
                        let loc = uint32 a.[cur + 2]
                        cur <- cur + 3
                        { Format = fmt; Offset = off; ShaderLocation = loc })
                vbs.Add { ArrayStride = stride; StepMode = step; Attributes = attrs }
            let names = Encoding.UTF8.GetString(gpuStaged).Split('\n')
            let vsName = if names.Length > 0 then names.[0] else ""
            let fsName = if names.Length > 1 then names.[1] else ""
            match ensureShaderMod vsId vsName (Some Stage.Vertex) with
            | Error _ -> 0L
            | Ok (vsMod, _vsEp) ->
                let fsRes =
                    if fsId > 0 then ensureShaderMod fsId fsName (Some Stage.Fragment) |> Result.map Some
                    else Ok Option.None
                match fsRes with
                | Error _ -> 0L
                | Ok fsOpt ->
                    let autoOpt, bglArr =
                        if bglIn > 0 then Option.None, [| bgls.[bglIn] |]
                        else
                            let aid = allocGpuId ()
                            let bgl = gpuDev.CreateBindGroupLayout { Entries = [||]; Label = "webgpu_auto_bgl" }
                            bgls.[aid] <- bgl
                            Some aid, [| bgl |]
                    match gpuDev.CreateRenderPipeline {
                        Label = "webgpu_rp"
                        BindGroupLayouts = bglArr
                        VertexShader = vsMod; VertexEntryPoint = "main"
                        FragmentShader = fsOpt |> Option.map fst; FragmentEntryPoint = "main"
                        VertexBuffers = vbs.ToArray()
                        Targets = [| { Format = targetFmt; Blend = Option.None; WriteMask = ColorWriteMask.All } |]
                        Primitive = { Topology = topo; FrontFace = FrontFace.CCW; CullMode = cull }
                        DepthStencil = Option.None
                    } with
                    | Error _ -> 0L
                    | Ok pipe ->
                        let id = allocGpuId ()
                        renderPipes.[id] <- (pipe, autoOpt)
                        int64 id
        | 60 ->
            let id = allocGpuId ()
            encoders.[id] <- List()
            int64 id
        | 61 ->
            let a = readF64 ctx arg 9
            encoders.[int a.[0]].Add(GCmdBeginRender(int a.[1], a.[2] <> 0.0, { R = float32 a.[3]; G = float32 a.[4]; B = float32 a.[5]; A = float32 a.[6] }))
            0L
        | 62 -> let a = readF64 ctx arg 2 in encoders.[int a.[0]].Add(GCmdRenderPipe(int a.[1])); 0L
        | 63 -> let a = readF64 ctx arg 3 in encoders.[int a.[0]].Add(GCmdRenderBindGroup(uint32 a.[1], int a.[2])); 0L
        | 64 -> let a = readF64 ctx arg 4 in encoders.[int a.[0]].Add(GCmdRenderVertexBuf(uint32 a.[1], int a.[2], uint64 a.[3])); 0L
        | 66 -> let a = readF64 ctx arg 5 in encoders.[int a.[0]].Add(GCmdRenderDraw(uint32 a.[1], uint32 a.[2], uint32 a.[3], uint32 a.[4])); 0L
        | 68 -> encoders.[int arg].Add(GCmdEndRender); 0L
        | 75 -> let a = readF64 ctx arg 6 in encoders.[int a.[0]].Add(GCmdCopyBufToBuf(int a.[1], uint64 a.[2], int a.[3], uint64 a.[4], uint64 a.[5])); 0L
        | 76 -> let a = readF64 ctx arg 7 in encoders.[int a.[0]].Add(GCmdCopyTexToBuf(int a.[1], int a.[2], uint64 a.[3], uint32 a.[4], uint32 a.[5], uint32 a.[6])); 0L
        | 77 ->
            let encId = int arg
            let recs = List.ofSeq encoders.[encId]
            encoders.Remove encId |> ignore
            let cid = allocGpuId ()
            cmdBufs.[cid] <- recs
            int64 cid
        | 78 ->
            let n = max 0 (int extra)
            let ids = readF64 ctx arg n
            for idf in ids do
                let cid = int idf
                match cmdBufs.TryGetValue cid with
                | false, _ -> ()
                | true, recs ->
                    cmdBufs.Remove cid |> ignore
                    let enc = gpuDev.CreateCommandEncoder()
                    let mutable rPass : IGpuRenderPass option = Option.None
                    for r in recs do
                        match r with
                        | GCmdBeginRender(cvId, loadClear, cl) ->
                            let (cv, _, vw, vh) = views.[cvId]
                            let pass = enc.BeginRenderPass {
                                Label = "webgpu_rp"
                                ColorAttachments = [| {
                                    View = cv
                                    LoadOp = if loadClear then LoadOp.Clear else LoadOp.Load
                                    StoreOp = StoreOp.Store
                                    ClearValue = cl
                                } |]
                                DepthStencilAttachment = Option.None
                            }
                            pass.SetViewport(0.0f, float32 vh, float32 vw, -float32 vh, 0.0f, 1.0f)
                            rPass <- Some pass
                        | GCmdRenderPipe pid ->
                            let (pipe, _) = renderPipes.[pid]
                            rPass |> Option.iter (fun p -> p.SetPipeline pipe)
                        | GCmdRenderBindGroup(slot, bgId) ->
                            rPass |> Option.iter (fun p -> p.SetBindGroup(slot, bgs.[bgId]))
                        | GCmdRenderVertexBuf(slot, bId, off) ->
                            let (bh, _) = buffers.[bId]
                            rPass |> Option.iter (fun p -> p.SetVertexBuffer(slot, bh, off))
                        | GCmdRenderDraw(vc, ic, fv, fi) ->
                            rPass |> Option.iter (fun p -> p.Draw(vc, ic, fv, fi))
                        | GCmdEndRender ->
                            rPass |> Option.iter (fun p -> p.End())
                            rPass <- Option.None
                        | GCmdCopyBufToBuf(sId, sOff, dId, dOff, sz) ->
                            let (sb, _) = buffers.[sId]
                            let (db, _) = buffers.[dId]
                            enc.CopyBufferToBuffer(sb, sOff, db, dOff, sz)
                        | GCmdCopyTexToBuf(tId, dId, dOff, bpr, w, h) ->
                            let (t, _, _, _) = textures.[tId]
                            let (db, _) = buffers.[dId]
                            enc.CopyTextureToBuffer(t, 0u, 0u, w, h, db, dOff, bpr)
                    let f = gpuDev.Submit [| enc.Finish() |]
                    gpuDev.WaitFence(f, UInt64.MaxValue) |> ignore
            0L
        | 80 ->
            let (t, w, h, _) = textures.[int arg]
            let total = int (w * h * 4u)
            let rb = gpuDev.CreateBuffer { Size = uint64 total; Usage = BufferUsage.CopyDst; Label = "webgpu_present" }
            let enc = gpuDev.CreateCommandEncoder()
            enc.CopyTextureToBuffer(t, 0u, 0u, w, h, rb, 0UL, w * 4u)
            let f = gpuDev.Submit [| enc.Finish() |]
            gpuDev.WaitFence(f, UInt64.MaxValue) |> ignore
            let px = Array.zeroCreate<byte> total
            gpuDev.ReadBuffer(rb, 0UL, px)
            gpuDev.DestroyBuffer rb
            int64 (ctx.PresentCanvas (int w) (int h) px)
        | _ -> -1L

    let backend : BrowserVmSlots.GpuHostBackend =
        { WebGlCreate = glCreate
          WebGlStage = glStage
          WebGlCall = glCall
          WebGpuStage = gpuStage
          WebGpuCall = gpuCall
          AudioOp = WebAudio.dispatchAudioOp audioGraph }

    (backend, glTransport, gpuTransport)
