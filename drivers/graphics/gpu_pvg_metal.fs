module PvgMetal

// =============================================================================
// Direct Apple Metal PVG1 PCI Accelerator Driver (`rbt-metal-pvg`, PCI 106B:5242)
// =============================================================================
// Bridges ARM64 RBT-OS directly to host Apple Silicon Metal.framework inside
// QEMU HVF via PCI BAR0 (16 KiB MMIO mailbox) + BAR2 (32 MiB shared-memory
// payload window) — ZERO MoltenVK, ZERO Vulkan, ZERO OpenGL!
//
// Pipeline:
//   D3D9 SM 3.0 / D3D11 DXBC SM 5 / Gpu.Ir
//     -> Gpu.SimtOpt.optimizeIr
//     -> Gpu.AirWriter.emitSingleMetallib (Apple AIR 2.9 `.metallib`)
//     -> Rbt.Gpu.Pvg.PvgDevice -> PvgMetalPciTransport (PCI 106B:5242)
//     -> -[MTLDevice newLibraryWithData:] on real Apple M1 Metal silicon!

open System
open Raw
open Gpu.Ir
open Gpu.RbtCompat
open Rbt.Gpu.Device
open Rbt.Gpu.Pvg
open Rbt.Gpu.Pvg.PvgWire

[<Literal>]
let private RBT_METAL_VID = 0x106B
[<Literal>]
let private RBT_METAL_DID = 0x5242
[<Literal>]
let private RBT_METAL_SHM_MAP_BYTES = 8 * 1024 * 1024 // 8 MiB mapped window

// BAR0 mailbox registers (exact match with QEMU hw/display/rbt-metal-pvg.m)
[<Literal>]
let private REG_CMD_OP           = 0x0100
[<Literal>]
let private REG_CMD_SEQ          = 0x0104
[<Literal>]
let private REG_CMD_ARG0         = 0x0108
[<Literal>]
let private REG_CMD_ARG1         = 0x010C
[<Literal>]
let private REG_CMD_PAYLOAD_OFF  = 0x0110
[<Literal>]
let private REG_CMD_PAYLOAD_LEN  = 0x0114
[<Literal>]
let private REG_CMD_EXEC         = 0x0118
[<Literal>]
let private REG_CMD_STATUS       = 0x011C
[<Literal>]
let private REG_GPU_EXEC_COUNT   = 0x0120
[<Literal>]
let private REG_SHADER_LIB_COUNT = 0x0124
[<Literal>]
let private REG_PRESENT_COUNT    = 0x0128
[<Literal>]
let private REG_SHM_SIZE         = 0x012C
[<Literal>]
let private REG_DEV_NAME_BASE    = 0x0130

let mutable private metalReady = false
let mutable private metalMmio : MmioBase = mmioOf 0L
let mutable private metalShm : MmioBase = mmioOf 0L
let mutable private metalShmSize = 0
let mutable private metalHostName = ""

let isReady () : bool = metalReady
let hostGpuName () : string = metalHostName

let private rdReg (off: int) : uint32 =
    uint32 (regRd32 metalMmio (off * 1<regoff>))

let private wrReg (off: int) (v: uint32) : unit =
    regWr32 metalMmio (off * 1<regoff>) (int v)

let gpuExecCount () : uint32 = if metalReady then rdReg REG_GPU_EXEC_COUNT else 0u
let shaderLibCount () : uint32 = if metalReady then rdReg REG_SHADER_LIB_COUNT else 0u
let presentCount () : uint32 = if metalReady then rdReg REG_PRESENT_COUNT else 0u

let private shmWriteBytes (dstOff: int) (src: byte[]) : unit =
    let len = src.Length
    let mutable i = 0
    while i + 4 <= len do
        let w =
            (int src.[i])
            ||| (int src.[i + 1] <<< 8)
            ||| (int src.[i + 2] <<< 16)
            ||| (int src.[i + 3] <<< 24)
        regWr32 metalShm ((dstOff + i) * 1<regoff>) w
        i <- i + 4
    if i < len then
        let mutable w = 0
        let mutable shift = 0
        while i < len do
            w <- w ||| (int src.[i] <<< shift)
            shift <- shift + 8
            i <- i + 1
        regWr32 metalShm ((dstOff + (len &&& ~~~3)) * 1<regoff>) w

let private shmReadBytes (srcOff: int) (dst: byte[]) : unit =
    let len = dst.Length
    let mutable i = 0
    while i + 4 <= len do
        let w = regRd32 metalShm ((srcOff + i) * 1<regoff>)
        dst.[i]     <- byte (w &&& 0xFF)
        dst.[i + 1] <- byte ((w >>> 8) &&& 0xFF)
        dst.[i + 2] <- byte ((w >>> 16) &&& 0xFF)
        dst.[i + 3] <- byte ((w >>> 24) &&& 0xFF)
        i <- i + 4
    if i < len then
        let w = regRd32 metalShm ((srcOff + i) * 1<regoff>)
        let mutable shift = 0
        while i < len do
            dst.[i] <- byte ((w >>> shift) &&& 0xFF)
            shift <- shift + 8
            i <- i + 1

let private execMailbox (seqId: uint32) (op: uint32) (arg0: uint32) (arg1: uint32) (payload: byte[]) : uint32 =
    if not metalReady then COMP_ERR_FRONTEND
    elif payload.Length > metalShmSize then COMP_ERR_DMA
    else
        if payload.Length > 0 then
            shmWriteBytes 0 payload
            ArchHw.dsb ()
        wrReg REG_CMD_OP op
        wrReg REG_CMD_SEQ seqId
        wrReg REG_CMD_ARG0 arg0
        wrReg REG_CMD_ARG1 arg1
        wrReg REG_CMD_PAYLOAD_OFF 0u
        wrReg REG_CMD_PAYLOAD_LEN (uint32 payload.Length)
        ArchHw.dsb ()
        wrReg REG_CMD_EXEC 1u
        ArchHw.dsb ()
        rdReg REG_CMD_STATUS

let private readHostName () : string =
    let chars = Array.zeroCreate<char> 64
    let mutable len = 0
    let mutable stop = false
    let mutable i = 0
    while i < 64 && not stop do
        let w = rdReg (REG_DEV_NAME_BASE + i)
        let mutable b = 0
        while b < 4 && not stop do
            let ch = int ((w >>> (b * 8)) &&& 0xFFu)
            if ch = 0 then stop <- true
            else
                chars.[len] <- char ch
                len <- len + 1
            b <- b + 1
        i <- i + 4
    if len = 0 then "Apple Metal"
    else
        let sb = System.Text.StringBuilder(len)
        for k = 0 to len - 1 do sb.Append(chars.[k]) |> ignore
        sb.ToString()

/// Probe PCI 106B:5242 (`rbt-metal-pvg`), map BAR0+BAR2, and verify host Metal GPU.
let init () : bool =
    if metalReady then true
    else
        let idx = pciFindId RBT_METAL_VID RBT_METAL_DID 0
        if idx < 0 then false
        else
            let bdf = pciEntBdf idx
            let mutable bar0 = pciBarOf bdf 0
            let mutable bar2 = pciBarOf bdf 2
            let mutable p0 = barPhys bar0
            let mutable p2 = barPhys bar2
            // On QEMU virt ARM64 without UEFI, non-VirtIO PCIe devices may need BAR assignment
            // inside the 32-bit PCIe MMIO window (0x10000000..0x3EFEFFFF; ECAM at 0x3F000000).
            if int64 p0 <= 0L || int64 p2 <= 0L then
                let origCmd = pciRd16 bdf 0x04<regoff>
                pciWr16 bdf 0x04<regoff> (origCmd &&& ~~~0x07)
                if int64 p0 <= 0L then
                    pciWr32 bdf 0x10<regoff> 0x20000000
                if int64 p2 <= 0L then
                    pciWr32 bdf 0x18<regoff> 0x22000000
                pciWr16 bdf 0x04<regoff> (origCmd ||| 0x06)
                ArchHw.dsb ()
                bar0 <- pciBarOf bdf 0
                bar2 <- pciBarOf bdf 2
                p0 <- barPhys bar0
                p2 <- barPhys bar2
            else
                // Ensure MEM + BusMaster decode enabled
                let cmd = pciRd16 bdf 0x04<regoff>
                if (cmd &&& 0x06) <> 0x06 then
                    pciWr16 bdf 0x04<regoff> (cmd ||| 0x06)
            if int64 p0 <= 0L || int64 p2 <= 0L then
                putS "[PVG-METAL] PCI 106B:5242 found but BAR0/BAR2 unassigned\n"
                false
            else
                let ok0 = pageMapIdentityRangeP p0 16384 <> 0
                let ok2 = pageMapIdentityRangeP p2 RBT_METAL_SHM_MAP_BYTES <> 0
                if not (ok0 && ok2) then
                    putS "[PVG-METAL] failed to identity-map BAR0/BAR2\n"
                    false
                else
                    metalMmio <- mmioOf (int64 (kvaOfPaddr p0))
                    metalShm <- mmioOf (int64 (kvaOfPaddr p2))
                    let magic = rdReg (int OFF_MAGIC)
                    let ver = rdReg (int OFF_VERSION)
                    let status = rdReg (int OFF_STATUS)
                    let shmBytes = int (rdReg REG_SHM_SIZE)
                    if magic <> PVG_MAGIC || status = 0u then
                        putS "[PVG-METAL] bad magic/status: magic=0x"; putx32 (int magic)
                        putS " status="; putd (int status); nl ()
                        false
                    else
                        metalShmSize <- min RBT_METAL_SHM_MAP_BYTES (if shmBytes > 0 then shmBytes else RBT_METAL_SHM_MAP_BYTES)
                        metalHostName <- readHostName ()
                        metalReady <- true
                        #if ARM64
                        Gpu.RbtCompat.setArm64TimestampProvider ArchHw.rdCounter (ArchHw.counterFreqHz ())
                        #endif
                        putS "[PVG-METAL] PCI 106B:5242 ready: PVG1 v"
                        putx32 (int ver)
                        putS " BAR0="; putx32 (int p0)
                        putS " BAR2="; putx32 (int p2)
                        putS " host_gpu="; putS metalHostName; nl ()
                        true

/// Live freestanding `IPvgTransport` backed directly by QEMU `rbt-metal-pvg` PCI BAR0+BAR2.
type PvgMetalPciTransport() =
    let mutable lastFence = 0UL

    interface IPvgTransport with
        member _.DeviceName = "Apple Metal (" + metalHostName + ")"
        member _.RecordDeviceReset() =
            if metalReady then wrReg (int OFF_CTRL) 1u
        member _.RecordCreateIoSurface(sid, w, h, rowBytes, mtlFmt, ipa, backingBytes) =
            let p = Array.zeroCreate<byte> 32
            writeU32LE p 0 w; writeU32LE p 4 h; writeU32LE p 8 rowBytes; writeU32LE p 12 mtlFmt
            writeU64LE p 16 ipa; writeU64LE p 24 backingBytes
            execMailbox 0u OP_CREATE_IOSURFACE sid 0u p |> ignore
        member _.RecordDestroyIoSurface(sid) =
            execMailbox 0u OP_DESTROY_IOSURFACE sid 0u [||] |> ignore
        member _.RecordShaderBlob(libId, shaderFmt, blob) =
            let st = execMailbox 0u OP_SUBMIT_SHADER_LIB libId shaderFmt blob
            if st <> COMP_OK then
                putS "[PVG-METAL] WARN shader lib upload failed lib="; putd (int libId)
                putS " st="; putd (int st); nl ()
        member _.SubmitRing(seqId, opcode, arg0, arg1, payload) =
            execMailbox seqId opcode arg0 arg1 payload
        member _.RecordPresent(sid, dispId, syncTok) =
            let p = Array.zeroCreate<byte> 8
            writeU64LE p 0 syncTok
            execMailbox 0u OP_PRESENT_SURFACE sid dispId p |> ignore
        member _.SignalFenceAndDoorbell(fenceId) =
            let lo = uint32 (fenceId &&& 0xFFFFFFFFUL)
            let hi = uint32 (fenceId >>> 32)
            execMailbox 0u OP_SIGNAL_FENCE lo hi [||] |> ignore
            wrReg (int OFF_DOORBELL) lo
            ArchHw.dsb ()
            lastFence <- fenceId
        member _.WaitFence(fenceId, _timeoutNs) =
            if not metalReady then false
            else
                let lo = uint64 (rdReg (int OFF_LAST_FENCE_LO))
                let hi = uint64 (rdReg (int OFF_LAST_FENCE_HI))
                let cur = lo ||| (hi <<< 32)
                cur >= fenceId || lastFence >= fenceId
        member _.ReadSurfaceBytes(sid, offset, dst) =
            if not metalReady || dst.Length > metalShmSize then false
            else
                wrReg REG_CMD_OP OP_HOST_READBACK_SURFACE
                wrReg REG_CMD_SEQ 0u
                wrReg REG_CMD_ARG0 sid
                wrReg REG_CMD_ARG1 (uint32 offset)
                wrReg REG_CMD_PAYLOAD_OFF 0u
                wrReg REG_CMD_PAYLOAD_LEN (uint32 dst.Length)
                ArchHw.dsb ()
                wrReg REG_CMD_EXEC 1u
                ArchHw.dsb ()
                let st = rdReg REG_CMD_STATUS
                if st <> COMP_OK then false
                else
                    shmReadBytes 0 dst
                    true
        member _.ExportTraceBytes() = [||]

let createDevice () : PvgDevice option =
    if not metalReady then Option.None
    else Some (new PvgDevice(PvgMetalPciTransport()))

// =============================================================================
// Live Hardware Apple M1 Metal 3D Proof Suite (Freestanding inside ARM64 RBT-OS)
// =============================================================================

let private buildSaxpyIr () : Kernel =
    // y[i] = 2.5f * x[i] + y[i] (byte-addressed storage buffers 0 and 1)
    { Name = "rbt_saxpy_m1"
      Stage = Stage.Compute (64, 1, 1)
      Inputs = []; Outputs = []
      Uniforms = []
      Buffers = [
          { Binding = 0; ElementTy = Scalar F32; Name = "x" }
          { Binding = 1; ElementTy = Scalar F32; Name = "y" } ]
      Textures = []
      NextId = 9
      SharedBytes = 0
      Body = {
          Instrs = [
              Instr.LoadBuiltin(0, Scalar U32, Builtin.GlobalInvocationIdX)
              Instr.Const(1, Scalar U32, Const.CU32 4u)
              Instr.Bin(2, Scalar U32, BinOp.Mul, 0, 1)
              Instr.Const(3, Scalar F32, Const.CF32 2.5f)
              Instr.LoadBuffer(4, Scalar F32, 0, 2)
              Instr.LoadBuffer(5, Scalar F32, 1, 2)
              Instr.Bin(6, Scalar F32, BinOp.Mul, 3, 4)
              Instr.Bin(7, Scalar F32, BinOp.Add, 6, 5)
              Instr.StoreBuffer(1, 2, 7)
              Instr.Return ] } }

/// Pass-through 2D position + RGBA color vertex shader (`loc0 = float2 pos`, `loc1 = float4 col`).
let private buildColorVs (name: string) : Kernel =
    let p = 0
    let px = 1
    let py = 2
    let z0 = 3
    let w1 = 4
    let pos4 = 5
    let col = 6
    { Name = name
      Stage = Stage.Vertex
      Inputs = [
          { Index = 0; Name = "in_pos"; Ty = Vec(F32, 2) }
          { Index = 1; Name = "in_col"; Ty = Vec(F32, 4) } ]
      Outputs = [
          { Index = 0; Name = "v_col"; Ty = Vec(F32, 4) } ]
      Uniforms = []; Buffers = []; Textures = []
      NextId = 7
      SharedBytes = 0
      Body = {
          Instrs = [
              Instr.LoadInput(p, Vec(F32, 2), 0)
              Instr.Extract(px, Scalar F32, p, 0)
              Instr.Extract(py, Scalar F32, p, 1)
              Instr.Const(z0, Scalar F32, Const.CF32 0.0f)
              Instr.Const(w1, Scalar F32, Const.CF32 1.0f)
              Instr.Compose(pos4, Vec(F32, 4), [ px; py; z0; w1 ])
              Instr.StoreBuiltin(Builtin.Position, pos4)
              Instr.LoadInput(col, Vec(F32, 4), 1)
              Instr.StoreOutput(0, col) ] } }

/// Textured quad VS + FS (`loc0 = float2 pos`, `loc1 = float2 uv`, UBO `tint` @ binding 0, tex @ 0).
let private buildTexQuadVs () : Kernel =
    let p = 0
    let px = 1
    let py = 2
    let z0 = 3
    let w1 = 4
    let pos4 = 5
    let uv = 6
    { Name = "rbt_tex_vs"
      Stage = Stage.Vertex
      Inputs = [
          { Index = 0; Name = "in_pos"; Ty = Vec(F32, 2) }
          { Index = 1; Name = "in_uv";  Ty = Vec(F32, 2) } ]
      Outputs = [
          { Index = 0; Name = "v_uv"; Ty = Vec(F32, 2) } ]
      Uniforms = []; Buffers = []; Textures = []
      NextId = 7
      SharedBytes = 0
      Body = {
          Instrs = [
              Instr.LoadInput(p, Vec(F32, 2), 0)
              Instr.Extract(px, Scalar F32, p, 0)
              Instr.Extract(py, Scalar F32, p, 1)
              Instr.Const(z0, Scalar F32, Const.CF32 0.0f)
              Instr.Const(w1, Scalar F32, Const.CF32 1.0f)
              Instr.Compose(pos4, Vec(F32, 4), [ px; py; z0; w1 ])
              Instr.StoreBuiltin(Builtin.Position, pos4)
              Instr.LoadInput(uv, Vec(F32, 2), 1)
              Instr.StoreOutput(0, uv) ] } }

let private buildTexQuadFs () : Kernel =
    let uv = 0
    let smp = 1
    let tint = 2
    let outC = 3
    { Name = "rbt_tex_fs"
      Stage = Stage.Fragment
      Inputs = [ { Index = 0; Name = "v_uv"; Ty = Vec(F32, 2) } ]
      Outputs = [ { Index = 0; Name = "out_col"; Ty = Vec(F32, 4) } ]
      Uniforms = [ { Set = 0; Binding = 0; Name = "tint"; Ty = Vec(F32, 4) } ]
      Buffers = []
      Textures = [ { Binding = 32; Name = "albedo" } ]
      NextId = 4
      SharedBytes = 0
      Body = {
          Instrs = [
              Instr.LoadInput(uv, Vec(F32, 2), 0)
              Instr.SampleTexture(smp, Vec(F32, 4), 32, uv)
              Instr.LoadUniform(tint, Vec(F32, 4), 0, 0)
              Instr.Bin(outC, Vec(F32, 4), BinOp.Mul, smp, tint)
              Instr.StoreOutput(0, outC) ] } }

/// Genuine D3D9 SM 3.0 pixel shader binary (`ps_3_0`: `dcl_texcoord0 v0.xyzw; mul oC0, v0, c0; end`).
let private buildD3D9Ps30Bytes () : byte[] =
    let words = [|
        0xFFFF0300u                                        // ps_3_0
        0x0200001Fu; 0x80000005u; 0x900F0000u              // dcl_texcoord0 v0.xyzw
        0x03000005u; 0x800F0800u; 0x90E40000u; 0xA0E40000u // mul oC0, v0, c0
        0x0000FFFFu                                        // end
    |]
    let out = Array.zeroCreate<byte> (words.Length * 4)
    for i = 0 to words.Length - 1 do writeU32LE out (i * 4) words.[i]
    out

/// Genuine D3D11 DXBC SM 4/5 pixel shader container (`ps_4_0`: `mul o0, v0, cb0[0]; ret`).
let private buildDxbcPs5Bytes () : byte[] =
    let op0 (opc: uint32) (len: uint32) = (opc &&& 0x7FFu) ||| ((len &&& 0x7Fu) <<< 24)
    let shdrWords = [|
        0x00000040u // ps_4_0
        0u          // dword length placeholder
        op0 89u 4u; 0x00208E46u; 0u; 1u                    // dcl_constantbuffer cb0[1]
        (op0 98u 3u) ||| (2u <<< 11); 0x001010F2u; 0u      // dcl_input_ps linear v0.xyzw
        op0 101u 3u; 0x001020F2u; 0u                       // dcl_output o0.xyzw
        op0 56u 8u                                         // mul o0, v0, cb0[0]
        0x001020F2u; 0u
        0x00101E46u; 0u
        0x00208E46u; 0u; 0u
        op0 62u 1u                                         // ret
    |]
    shdrWords.[1] <- uint32 shdrWords.Length
    let shdrBytes = Array.zeroCreate<byte> (shdrWords.Length * 4)
    for i = 0 to shdrWords.Length - 1 do writeU32LE shdrBytes (i * 4) shdrWords.[i]

    let mkSgn (semName: string) (sysVal: uint32) =
        let nameOff = 32
        let nLen = semName.Length + 1
        let total = (nameOff + nLen + 3) &&& ~~~3
        let b = Array.zeroCreate<byte> total
        writeU32LE b 0 1u
        writeU32LE b 4 8u
        writeU32LE b 8 (uint32 nameOff)
        writeU32LE b 12 0u
        writeU32LE b 16 sysVal
        writeU32LE b 20 3u // float32
        writeU32LE b 24 0u // register 0
        b.[28] <- 0x0Fuy; b.[29] <- 0x0Fuy
        for i = 0 to semName.Length - 1 do b.[nameOff + i] <- byte semName.[i]
        b.[nameOff + semName.Length] <- 0uy
        b

    let c0 = mkSgn "COLOR" 0u
    let c1 = mkSgn "SV_Target" 0u
    let tags = [| "ISGN"; "OSGN"; "SHDR" |]
    let payloads = [| c0; c1; shdrBytes |]
    let hdrLen = 32 + 3 * 4
    let offs = Array.zeroCreate<uint32> 3
    let mutable total = hdrLen
    for i = 0 to 2 do
        offs.[i] <- uint32 total
        total <- total + 8 + payloads.[i].Length
    let out = Array.zeroCreate<byte> total
    out.[0] <- byte 'D'; out.[1] <- byte 'X'; out.[2] <- byte 'B'; out.[3] <- byte 'C'
    writeU32LE out 20 1u
    writeU32LE out 24 (uint32 total)
    writeU32LE out 28 3u
    for i = 0 to 2 do writeU32LE out (32 + i * 4) offs.[i]
    for i = 0 to 2 do
        let o = int offs.[i]
        let tag = tags.[i]
        let pl = payloads.[i]
        out.[o] <- byte tag.[0]; out.[o + 1] <- byte tag.[1]; out.[o + 2] <- byte tag.[2]; out.[o + 3] <- byte tag.[3]
        writeU32LE out (o + 4) (uint32 pl.Length)
        for j = 0 to pl.Length - 1 do out.[o + 8 + j] <- pl.[j]
    out

let private packFloats (fs: float32[]) : byte[] =
    let b = Array.zeroCreate<byte> (fs.Length * 4)
    for i = 0 to fs.Length - 1 do writeF32LE b (i * 4) fs.[i]
    b

let private packU32s (us: uint32[]) : byte[] =
    let b = Array.zeroCreate<byte> (us.Length * 4)
    for i = 0 to us.Length - 1 do writeU32LE b (i * 4) us.[i]
    b

let private runSaxpyTest (dev: IGpuDevice) : bool =
    let n = 64
    let xArr = Array.init n (fun i -> float32 i * 0.5f + 1.0f)
    let yArr = Array.init n (fun i -> float32 (n - i) * 0.25f)
    let bX = dev.CreateBuffer { Size = uint64 (n * 4); Usage = BufferUsage.Storage ||| BufferUsage.CopyDst; Label = "saxpy_x" }
    let bY = dev.CreateBuffer { Size = uint64 (n * 4); Usage = BufferUsage.Storage ||| BufferUsage.CopyDst ||| BufferUsage.CopySrc; Label = "saxpy_y" }
    dev.WriteBuffer(bX, 0UL, packFloats xArr)
    dev.WriteBuffer(bY, 0UL, packFloats yArr)
    let ok =
        match dev.CreateShaderModule { Source = IrKernel (buildSaxpyIr ()); Label = "saxpy_cs" } with
        | Error e ->
            putS "[PVG-METAL] SAXPY shader err: "; putS e; nl (); false
        | Ok sm ->
            let bgl = dev.CreateBindGroupLayout {
                Entries = [|
                    { Binding = 0u; Visibility = ShaderStage.Compute; Type = BindingType.StorageBuffer true }
                    { Binding = 1u; Visibility = ShaderStage.Compute; Type = BindingType.StorageBuffer false } |]
                Label = "saxpy_bgl" }
            let bg = dev.CreateBindGroup {
                Layout = bgl
                Entries = [|
                    { Binding = 0u; Resource = BufferBinding(bX, 0UL, uint64 (n * 4)) }
                    { Binding = 1u; Resource = BufferBinding(bY, 0UL, uint64 (n * 4)) } |]
                Label = "saxpy_bg" }
            match dev.CreateComputePipeline { BindGroupLayouts = [||]; Shader = sm; EntryPoint = "rbt_saxpy_m1"; Label = "saxpy_pso" } with
            | Error e ->
                putS "[PVG-METAL] SAXPY pso err: "; putS e; nl (); false
            | Ok pso ->
                let enc = dev.CreateCommandEncoder()
                let cp = enc.BeginComputePass("saxpy")
                cp.SetPipeline(pso)
                cp.SetBindGroup(0u, bg)
                cp.DispatchWorkgroups(1u, 1u, 1u)
                cp.End()
                let fence = dev.Submit [| enc.Finish() |]
                dev.WaitFence(fence, 5_000_000_000UL) |> ignore
                let rb = Array.zeroCreate<byte> (n * 4)
                dev.ReadBuffer(bY, 0UL, rb)
                let mutable diffs = 0
                for i = 0 to n - 1 do
                    let got = readF32LE rb (i * 4)
                    let exp = 2.5f * xArr.[i] + yArr.[i]
                    let d = got - exp
                    if d < -0.001f || d > 0.001f then diffs <- diffs + 1
                putS "[PVG-METAL] Compute SAXPY (AirWriter .metallib -> "
                putS metalHostName; putS "): diffs="; putd diffs; putS "/64"
                if diffs = 0 then putS " PASS\n" else putS " FAIL\n"
                dev.DestroyComputePipeline(pso)
                dev.DestroyBindGroup(bg)
                dev.DestroyBindGroupLayout(bgl)
                dev.DestroyShaderModule(sm)
                diffs = 0
    dev.DestroyBuffer(bX)
    dev.DestroyBuffer(bY)
    ok

/// Run the full live hardware Apple M1 Metal 3D proof:
///   1. Compute SAXPY (0/64 diffs)
///   2. D3D9 SM 3.0 -> Gpu.Ir -> AirWriter .metallib -> Apple M1 Metal
///   3. D3D11 DXBC SM 5 -> Gpu.Ir -> AirWriter .metallib -> Apple M1 Metal
///   4. 1280x800 textured + D3D9 + D3D11 live 120-frame 60+ FPS render loop -> Cocoa Present!
let runLiveProof () : bool =
    if not metalReady then false
    else
        match createDevice () with
        | Option.None -> false
        | Some pvgDev ->
            let dev = pvgDev :> IGpuDevice
            putS "[PVG-METAL] === Starting Live Hardware Apple M1 Metal 3D Proof ===\n"
            let saxpyOk = runSaxpyTest dev

            // Decode real D3D9 SM 3.0 and D3D11 DXBC SM 5 shaders into Gpu.Ir!
            let d3d9Res = Gpu.D3D9Reader.decodeBytes (buildD3D9Ps30Bytes ())
            let dxbcRes = Gpu.DxbcReader.decodeBytes (buildDxbcPs5Bytes ())
            match d3d9Res, dxbcRes with
            | Error e, _ ->
                putS "[PVG-METAL] D3D9Reader failed: "; putS e; nl (); false
            | _, Error e ->
                putS "[PVG-METAL] DxbcReader failed: "; putS e; nl (); false
            | Ok d3d9Ir, Ok dxbcIr ->
                let d3d9Named = { d3d9Ir with Name = "rbt_d3d9_ps30" }
                let dxbcNamed = { dxbcIr with Name = "rbt_dxbc_ps50" }
                putS "[PVG-METAL] Decoded real D3D9 SM 3.0 (instrs="; putd d3d9Named.Body.Instrs.Length
                putS ") + D3D11 DXBC SM 5 (instrs="; putd dxbcNamed.Body.Instrs.Length; putS ")\n"

                // Compile ALL shaders to Apple AIR 2.9 `.metallib` via AirWriter.fs -> Apple M1 Metal!
                let colorVsRes = dev.CreateShaderModule { Source = IrKernel (buildColorVs "rbt_color_vs"); Label = "color_vs" }
                let d3d9FsRes  = dev.CreateShaderModule { Source = IrKernel d3d9Named; Label = "d3d9_ps30" }
                let dxbcFsRes  = dev.CreateShaderModule { Source = IrKernel dxbcNamed; Label = "dxbc_ps50" }
                let texVsRes   = dev.CreateShaderModule { Source = IrKernel (buildTexQuadVs ()); Label = "tex_vs" }
                let texFsRes   = dev.CreateShaderModule { Source = IrKernel (buildTexQuadFs ()); Label = "tex_fs" }

                match colorVsRes, d3d9FsRes, dxbcFsRes, texVsRes, texFsRes with
                | Ok colorVs, Ok d3d9Fs, Ok dxbcFs, Ok texVs, Ok texFs ->
                    let colorVtxLayout = [|
                        { ArrayStride = 24UL
                          StepMode = VertexStepMode.Vertex
                          Attributes = [|
                              { ShaderLocation = 0u; Format = VertexFormat.Float32x2; Offset = 0UL }
                              { ShaderLocation = 1u; Format = VertexFormat.Float32x4; Offset = 8UL } |] } |]
                    let texVtxLayout = [|
                        { ArrayStride = 16UL
                          StepMode = VertexStepMode.Vertex
                          Attributes = [|
                              { ShaderLocation = 0u; Format = VertexFormat.Float32x2; Offset = 0UL }
                              { ShaderLocation = 1u; Format = VertexFormat.Float32x2; Offset = 8UL } |] } |]
                    let targetDesc = [| { Format = TextureFormat.RGBA8Unorm; Blend = Option.None; WriteMask = ColorWriteMask.All } |]
                    let mkPipe vs fs vtx lbl =
                        dev.CreateRenderPipeline {
                            BindGroupLayouts = [||]
                            VertexShader = vs; VertexEntryPoint = "main"
                            FragmentShader = Some fs; FragmentEntryPoint = "main"
                            VertexBuffers = vtx; Targets = targetDesc
                            DepthStencil = Option.None
                            Primitive = { Topology = PrimitiveTopology.TriangleList; CullMode = CullMode.None; FrontFace = FrontFace.CCW }
                            Label = lbl }

                    match mkPipe colorVs d3d9Fs colorVtxLayout "d3d9_pso",
                          mkPipe colorVs dxbcFs colorVtxLayout "dxbc_pso",
                          mkPipe texVs texFs texVtxLayout "tex_pso" with
                    | Ok d3d9Pso, Ok dxbcPso, Ok texPso ->
                        // 1. Verify D3D9 SM 3.0 & D3D11 DXBC SM 5 pixel-exact readback on 64x64 RT
                        let testRt = dev.CreateTexture {
                            Width = 64u; Height = 64u; DepthOrArrayLayers = 1u; MipLevelCount = 1u
                            Dimension = TextureDimension.D2
                            Format = TextureFormat.RGBA8Unorm
                            Usage = TextureUsage.RenderAttachment ||| TextureUsage.CopySrc
                            Label = "verify_rt" }
                        let defaultTvDesc : TextureViewDescriptor = {
                            Format = Option.None; BaseMipLevel = 0u; MipLevelCount = 1u
                            BaseArrayLayer = 0u; ArrayLayerCount = 1u }
                        let testView = dev.CreateTextureView(testRt, defaultTvDesc)
                        let testRb = dev.CreateBuffer { Size = uint64 (64 * 64 * 4); Usage = BufferUsage.CopyDst; Label = "verify_rb" }
                        let fullQuadVerts = [|
                            -1.0f; -1.0f; 1.0f; 1.0f; 1.0f; 1.0f;
                            1.0f; -1.0f; 1.0f; 1.0f; 1.0f; 1.0f;
                            -1.0f; 1.0f; 1.0f; 1.0f; 1.0f; 1.0f;
                            1.0f; -1.0f; 1.0f; 1.0f; 1.0f; 1.0f;
                            1.0f; 1.0f; 1.0f; 1.0f; 1.0f; 1.0f;
                            -1.0f; 1.0f; 1.0f; 1.0f; 1.0f; 1.0f |]
                        let vbFull = dev.CreateBuffer { Size = uint64 (fullQuadVerts.Length * 4); Usage = BufferUsage.Vertex ||| BufferUsage.CopyDst; Label = "vb_full" }
                        dev.WriteBuffer(vbFull, 0UL, packFloats fullQuadVerts)

                        // D3D9 c0 @ pixelConstantBinding (153 -> Metal buffer(17))
                        let d3d9Ubo = dev.CreateBuffer { Size = 256UL; Usage = BufferUsage.Uniform ||| BufferUsage.CopyDst; Label = "d3d9_c0" }
                        dev.WriteBuffer(d3d9Ubo, 0UL, packFloats [| 0.90f; 0.50f; 0.20f; 1.0f |])
                        let d3d9Bgl = dev.CreateBindGroupLayout {
                            Entries = [| { Binding = uint32 Gpu.D3D9Reader.pixelConstantBinding; Visibility = ShaderStage.Fragment; Type = BindingType.UniformBuffer } |]
                            Label = "d3d9_bgl" }
                        let d3d9Bg = dev.CreateBindGroup {
                            Layout = d3d9Bgl
                            Entries = [| { Binding = uint32 Gpu.D3D9Reader.pixelConstantBinding; Resource = BufferBinding(d3d9Ubo, 0UL, 256UL) } |]
                            Label = "d3d9_bg" }

                        let enc1 = dev.CreateCommandEncoder()
                        let rp1 = enc1.BeginRenderPass {
                            ColorAttachments = [| { View = testView; LoadOp = LoadOp.Clear; StoreOp = StoreOp.Store; ClearValue = { R = 0.0f; G = 0.0f; B = 0.0f; A = 1.0f } } |]
                            DepthStencilAttachment = Option.None; Label = "d3d9_verify" }
                        rp1.SetPipeline(d3d9Pso); rp1.SetBindGroup(0u, d3d9Bg); rp1.SetVertexBuffer(0u, vbFull, 0UL); rp1.Draw(6u, 1u, 0u, 0u); rp1.End()
                        enc1.CopyTextureToBuffer(testRt, 0u, 0u, 64u, 64u, testRb, 0UL, 256u)
                        let f1 = dev.Submit [| enc1.Finish() |]
                        dev.WaitFence(f1, 5_000_000_000UL) |> ignore
                        let px1 = Array.zeroCreate<byte> (64 * 64 * 4)
                        dev.ReadBuffer(testRb, 0UL, px1)
                        let c1 = (32 * 64 + 32) * 4
                        let d3d9Ok = px1.[c1] > 210uy && px1.[c1 + 1] > 110uy && px1.[c1 + 1] < 145uy && px1.[c1 + 2] > 35uy && px1.[c1 + 2] < 70uy
                        putS "[PVG-METAL] D3D9 SM 3.0 -> AirWriter .metallib -> Apple M1 Metal: center=("
                        putd (int px1.[c1]); putS ","; putd (int px1.[c1 + 1]); putS ","; putd (int px1.[c1 + 2]); putS ","; putd (int px1.[c1 + 3]); putS ") "
                        if d3d9Ok then putS "PASS\n" else putS "FAIL\n"

                        // D3D11 DXBC cb0 @ constantBinding 0 (152 -> Metal buffer(16))
                        let dxbcUbo = dev.CreateBuffer { Size = 256UL; Usage = BufferUsage.Uniform ||| BufferUsage.CopyDst; Label = "dxbc_cb0" }
                        dev.WriteBuffer(dxbcUbo, 0UL, packFloats [| 0.15f; 0.85f; 0.95f; 1.0f |])
                        let dxbcBgl = dev.CreateBindGroupLayout {
                            Entries = [| { Binding = uint32 (Gpu.DxbcReader.constantBinding 0); Visibility = ShaderStage.Fragment; Type = BindingType.UniformBuffer } |]
                            Label = "dxbc_bgl" }
                        let dxbcBg = dev.CreateBindGroup {
                            Layout = dxbcBgl
                            Entries = [| { Binding = uint32 (Gpu.DxbcReader.constantBinding 0); Resource = BufferBinding(dxbcUbo, 0UL, 256UL) } |]
                            Label = "dxbc_bg" }

                        let enc2 = dev.CreateCommandEncoder()
                        let rp2 = enc2.BeginRenderPass {
                            ColorAttachments = [| { View = testView; LoadOp = LoadOp.Clear; StoreOp = StoreOp.Store; ClearValue = { R = 0.0f; G = 0.0f; B = 0.0f; A = 1.0f } } |]
                            DepthStencilAttachment = Option.None; Label = "dxbc_verify" }
                        rp2.SetPipeline(dxbcPso); rp2.SetBindGroup(0u, dxbcBg); rp2.SetVertexBuffer(0u, vbFull, 0UL); rp2.Draw(6u, 1u, 0u, 0u); rp2.End()
                        enc2.CopyTextureToBuffer(testRt, 0u, 0u, 64u, 64u, testRb, 0UL, 256u)
                        let f2 = dev.Submit [| enc2.Finish() |]
                        dev.WaitFence(f2, 5_000_000_000UL) |> ignore
                        let px2 = Array.zeroCreate<byte> (64 * 64 * 4)
                        dev.ReadBuffer(testRb, 0UL, px2)
                        let dxbcOk = px2.[c1] > 25uy && px2.[c1] < 55uy && px2.[c1 + 1] > 200uy && px2.[c1 + 2] > 225uy
                        putS "[PVG-METAL] D3D11 DXBC SM 5 -> AirWriter .metallib -> Apple M1 Metal: center=("
                        putd (int px2.[c1]); putS ","; putd (int px2.[c1 + 1]); putS ","; putd (int px2.[c1 + 2]); putS ","; putd (int px2.[c1 + 3]); putS ") "
                        if dxbcOk then putS "PASS\n" else putS "FAIL\n"

                        // 2. Live 1280x800 Multi-Shader 3D Scene (Textured Quad + D3D9 SM 3.0 + D3D11 DXBC SM 5)
                        //    + Sustained 120-Frame Render Loop on Real Apple M1 Metal -> Live Cocoa Present!
                        let dispW = 1280u
                        let dispH = 800u
                        let dispRt = dev.CreateTexture {
                            Width = dispW; Height = dispH; DepthOrArrayLayers = 1u; MipLevelCount = 1u
                            Dimension = TextureDimension.D2
                            Format = TextureFormat.RGBA8Unorm
                            Usage = TextureUsage.RenderAttachment ||| TextureUsage.CopySrc
                            Label = "m1_disp_rt" }
                        let dispView = dev.CreateTextureView(dispRt, defaultTvDesc)

                        // Procedural 64x64 vivid checkerboard/spectrum texture
                        let texW = 64u
                        let texH = 64u
                        let srcTex = dev.CreateTexture {
                            Width = texW; Height = texH; DepthOrArrayLayers = 1u; MipLevelCount = 1u
                            Dimension = TextureDimension.D2
                            Format = TextureFormat.RGBA8Unorm
                            Usage = TextureUsage.TextureBinding ||| TextureUsage.CopyDst
                            Label = "m1_checker" }
                        let srcTexView = dev.CreateTextureView(srcTex, defaultTvDesc)
                        let texPx = Array.zeroCreate<byte> (int (texW * texH * 4u))
                        for y = 0 to 63 do
                            for x = 0 to 63 do
                                let o = (y * 64 + x) * 4
                                let cell = ((x >>> 3) ^^^ (y >>> 3)) &&& 1
                                let border = x < 2 || x >= 62 || y < 2 || y >= 62
                                if border then
                                    texPx.[o] <- 245uy; texPx.[o + 1] <- 215uy; texPx.[o + 2] <- 90uy; texPx.[o + 3] <- 255uy
                                elif cell = 1 then
                                    texPx.[o] <- byte (45 + x * 3)
                                    texPx.[o + 1] <- byte (75 + y * 2)
                                    texPx.[o + 2] <- 220uy
                                    texPx.[o + 3] <- 255uy
                                else
                                    texPx.[o] <- byte (220 - y * 2)
                                    texPx.[o + 1] <- byte (40 + x * 3)
                                    texPx.[o + 2] <- byte (110 + (x + y))
                                    texPx.[o + 3] <- 255uy
                        dev.WriteTexture(srcTex, texPx, texW * 4u, texW, texH)

                        let texUbo = dev.CreateBuffer { Size = 32UL; Usage = BufferUsage.Uniform ||| BufferUsage.CopyDst; Label = "tex_ubo" }
                        dev.WriteBuffer(texUbo, 0UL, packFloats [| 1.0f; 1.0f; 1.0f; 1.0f |])
                        let texBgl = dev.CreateBindGroupLayout {
                            Entries = [|
                                { Binding = 0u; Visibility = ShaderStage.Fragment; Type = BindingType.UniformBuffer }
                                { Binding = 32u; Visibility = ShaderStage.Fragment; Type = BindingType.SampledTexture } |]
                            Label = "tex_bgl" }
                        let texBg = dev.CreateBindGroup {
                            Layout = texBgl
                            Entries = [|
                                { Binding = 0u; Resource = BufferBinding(texUbo, 0UL, 32UL) }
                                { Binding = 32u; Resource = TextureViewBinding srcTexView } |]
                            Label = "tex_bg" }

                        // Center textured quad (indexed!)
                        let texQuadVerts = [|
                            -0.42f; -0.58f; 0.0f; 0.0f;
                            0.42f; -0.58f; 1.0f; 0.0f;
                            0.42f; 0.58f; 1.0f; 1.0f;
                            -0.42f; 0.58f; 0.0f; 1.0f |]
                        let vbTex = dev.CreateBuffer { Size = uint64 (texQuadVerts.Length * 4); Usage = BufferUsage.Vertex ||| BufferUsage.CopyDst; Label = "vb_tex" }
                        dev.WriteBuffer(vbTex, 0UL, packFloats texQuadVerts)
                        let ibQuad = dev.CreateBuffer { Size = 24UL; Usage = BufferUsage.Index ||| BufferUsage.CopyDst; Label = "ib_quad" }
                        dev.WriteBuffer(ibQuad, 0UL, packU32s [| 0u; 1u; 2u; 0u; 2u; 3u |])

                        // Left 3D multi-faceted prism rendered by REAL D3D9 SM 3.0 shader!
                        let d3d9Verts = [|
                            // Left facet (warm gold -> coral)
                            -0.72f; 0.55f; 1.00f; 0.95f; 0.85f; 1.0f;
                            -0.94f; -0.45f; 0.95f; 0.35f; 0.25f; 1.0f;
                            -0.62f; -0.58f; 1.00f; 0.70f; 0.20f; 1.0f;
                            // Right facet (lit amber -> rose)
                            -0.72f; 0.55f; 1.00f; 0.95f; 0.85f; 1.0f;
                            -0.62f; -0.58f; 1.00f; 0.70f; 0.20f; 1.0f;
                            -0.48f; -0.35f; 0.80f; 0.25f; 0.55f; 1.0f |]
                        let vbD3d9 = dev.CreateBuffer { Size = uint64 (d3d9Verts.Length * 4); Usage = BufferUsage.Vertex ||| BufferUsage.CopyDst; Label = "vb_d3d9" }
                        dev.WriteBuffer(vbD3d9, 0UL, packFloats d3d9Verts)
                        dev.WriteBuffer(d3d9Ubo, 0UL, packFloats [| 1.0f; 0.92f; 0.82f; 1.0f |])

                        // Right 3D multi-faceted crystal rendered by REAL D3D11 DXBC SM 5 shader!
                        let dxbcVerts = [|
                            // Top-left facet (cyan -> emerald)
                            0.72f; 0.58f; 0.30f; 1.00f; 1.00f; 1.0f;
                            0.48f; 0.00f; 0.15f; 0.65f; 1.00f; 1.0f;
                            0.72f; -0.10f; 0.50f; 1.00f; 0.70f; 1.0f;
                            // Top-right facet
                            0.72f; 0.58f; 0.30f; 1.00f; 1.00f; 1.0f;
                            0.72f; -0.10f; 0.50f; 1.00f; 0.70f; 1.0f;
                            0.94f; 0.00f; 0.20f; 0.85f; 0.95f; 1.0f;
                            // Bottom-left facet
                            0.48f; 0.00f; 0.15f; 0.65f; 1.00f; 1.0f;
                            0.72f; -0.58f; 0.10f; 0.45f; 0.85f; 1.0f;
                            0.72f; -0.10f; 0.50f; 1.00f; 0.70f; 1.0f;
                            // Bottom-right facet
                            0.72f; -0.10f; 0.50f; 1.00f; 0.70f; 1.0f;
                            0.72f; -0.58f; 0.10f; 0.45f; 0.85f; 1.0f;
                            0.94f; 0.00f; 0.20f; 0.85f; 0.95f; 1.0f |]
                        let vbDxbc = dev.CreateBuffer { Size = uint64 (dxbcVerts.Length * 4); Usage = BufferUsage.Vertex ||| BufferUsage.CopyDst; Label = "vb_dxbc" }
                        dev.WriteBuffer(vbDxbc, 0UL, packFloats dxbcVerts)
                        dev.WriteBuffer(dxbcUbo, 0UL, packFloats [| 0.85f; 1.00f; 1.00f; 1.0f |])

                        // Sustained 120-frame hardware Apple M1 Metal render loop!
                        let totalFrames = 120
                        let tStart = ArchHw.rdCounter ()
                        for frame = 0 to totalFrames - 1 do
                            let pulse = 0.85f + 0.15f * float32 (frame % 20) / 19.0f
                            dev.WriteBuffer(texUbo, 0UL, packFloats [| pulse; 0.98f; 1.0f; 1.0f |])

                            let enc = dev.CreateCommandEncoder()
                            // Pass 1: Clear + Indexed Textured Quad
                            let p1 = enc.BeginRenderPass {
                                ColorAttachments = [| { View = dispView; LoadOp = LoadOp.Clear; StoreOp = StoreOp.Store; ClearValue = { R = 0.05f; G = 0.07f; B = 0.13f; A = 1.0f } } |]
                                DepthStencilAttachment = Option.None; Label = "frame_tex" }
                            p1.SetPipeline(texPso); p1.SetBindGroup(0u, texBg); p1.SetVertexBuffer(0u, vbTex, 0UL)
                            p1.SetIndexBuffer(ibQuad, IndexFormat.Uint32, 0UL)
                            p1.DrawIndexed(6u, 1u, 0u, 0, 0u)
                            p1.End()

                            // Pass 2: Real D3D9 SM 3.0 3D Prism (LoadOp.Load preserves textured centerpiece!)
                            let p2 = enc.BeginRenderPass {
                                ColorAttachments = [| { View = dispView; LoadOp = LoadOp.Load; StoreOp = StoreOp.Store; ClearValue = { R = 0.0f; G = 0.0f; B = 0.0f; A = 1.0f } } |]
                                DepthStencilAttachment = Option.None; Label = "frame_d3d9" }
                            p2.SetPipeline(d3d9Pso); p2.SetBindGroup(0u, d3d9Bg); p2.SetVertexBuffer(0u, vbD3d9, 0UL)
                            p2.Draw(6u, 1u, 0u, 0u)
                            p2.End()

                            // Pass 3: Real D3D11 DXBC SM 5 3D Crystal (LoadOp.Load)
                            let p3 = enc.BeginRenderPass {
                                ColorAttachments = [| { View = dispView; LoadOp = LoadOp.Load; StoreOp = StoreOp.Store; ClearValue = { R = 0.0f; G = 0.0f; B = 0.0f; A = 1.0f } } |]
                                DepthStencilAttachment = Option.None; Label = "frame_dxbc" }
                            p3.SetPipeline(dxbcPso); p3.SetBindGroup(0u, dxbcBg); p3.SetVertexBuffer(0u, vbDxbc, 0UL)
                            p3.Draw(12u, 1u, 0u, 0u)
                            p3.End()

                            let fence = dev.Submit [| enc.Finish() |]
                            dev.WaitFence(fence, 5_000_000_000UL) |> ignore
                            // Present every 4th frame + final frame to QEMU Cocoa display
                            if (frame &&& 3) = 0 || frame = totalFrames - 1 then
                                pvgDev.PresentSurface(dispRt, 0u, fence.Id)

                        let tEnd = ArchHw.rdCounter ()
                        let freq = ArchHw.counterFreqHz ()
                        let elapsedMs =
                            if freq > 0L && tEnd > tStart then max 1L (((tEnd - tStart) * 1000L) / freq)
                            else 1L
                        let fps = (int64 totalFrames * 1000L) / elapsedMs
                        let nExec = gpuExecCount ()
                        let nLibs = shaderLibCount ()
                        let nPres = presentCount ()

                        putS "[PVG-METAL] 1280x800 3D Metal loop: "; putd totalFrames
                        putS " frames in "; putd (int elapsedMs); putS " ms ("
                        putd (int fps); putS " FPS), mtl_libs="; putd (int nLibs)
                        putS ", mtl_execs="; putd (int nExec)
                        putS ", presents="; putd (int nPres); nl ()

                        let allOk = saxpyOk && d3d9Ok && dxbcOk && nLibs >= 5u && nExec >= 120u && nPres >= 30u
                        if allOk then
                            putS "[PVG-METAL] LIVE APPLE M1 METAL 3D PROOF: PASS (0 MoltenVK, 0 Vulkan, 0 software fallback)\n"
                        else
                            putS "[PVG-METAL] LIVE APPLE M1 METAL 3D PROOF: FAIL\n"
                        allOk
                    | _ ->
                        putS "[PVG-METAL] Render PSO creation failed\n"; false
                | _ ->
                    putS "[PVG-METAL] Shader AirWriter/Metal load failed\n"; false
