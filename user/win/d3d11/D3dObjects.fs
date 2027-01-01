/// COM identity and lifetime.
///
/// An object lives while the application or another object refers to it. Every
/// child the application refers to also holds one device reference, so once the
/// device count reaches zero only context bindings can remain.
module D3dObjects

open D3dMemory
open D3dStream

let isKind (s: int64) (o: int64) (kind: int) : bool =
    let at = o - s - SObjects
    at >= 0L && at < int64 MaxObjects * ObjectBytes && at % ObjectBytes = 0L && read32 (o + OKind) = kind

/// A new object with no references, or zero if the table is full.
let create (s: int64) (kind: int) : int64 =
    let mutable o = s + SObjects
    let finish = o + int64 MaxObjects * ObjectBytes
    while o < finish && read32 (o + OKind) <> 0 do o <- o + ObjectBytes
    if o = finish then 0L
    else
        zero o ObjectBytes
        write64 (o + OVtable) (read64 (read64 (s + SVtables) + 8L * int64 kind))
        if kind = KTexture || kind = KBuffer then
            write64 (o + ODxgi) (read64 (read64 (s + SVtables) + 8L * int64 VtableDxgiResource))
        write32 (o + OKind) kind
        o

let addRef (s: int64) (o: int64) : int =
    let refs = read32 (o + ORefs) + 1
    write32 (o + ORefs) refs
    if refs = 1 && read32 (o + OKind) <> KDevice then
        let device = read64 (s + SDevice)
        write32 (device + ORefs) (read32 (device + ORefs) + 1)
    refs

let bind (o: int64) : unit =
    if o <> 0L then write32 (o + OBinds) (read32 (o + OBinds) + 1)

let destroyPipeline (s: int64) (entry: int64) : unit =
    if read64 entry <> 0L then
        handleCommand s 0x0013 (read64 entry)
        write64 entry 0L
        let bgl = read64 (entry + 104L)
        if bgl <> 0L then
            handleCommand s 0x000F bgl // DestroyBindGroupLayout
            write64 (entry + 104L) 0L

/// Pipelines are keyed by object address, so they go before it can be reused.
let private purgePipelines (s: int64) (o: int64) : unit =
    for i in 0 .. MaxPipelines - 1 do
        let entry = s + SPipelines + int64 i * PipelineBytes
        if read64 (entry + 8L) = o || read64 (entry + 16L) = o || read64 (entry + 24L) = o then
            destroyPipeline s entry

let rec private destroyIfUnused (s: int64) (o: int64) : unit =
    let kind = read32 (o + OKind)
    if read32 (o + ORefs) = 0 && read32 (o + OBinds) = 0 && kind <> KContext then
        let gpu = read64 (o + OGpu)
        if kind = KTexture then
            if read64 (s + SPass) = o then closePass s
            if gpu <> 0L then
                if read64 (o + OLink) <> 0L then handleCommand s 0x0009 (read64 (o + OLink)) // DestroyTextureView
                handleCommand s 0x0006 gpu // DestroyTexture
        elif kind = KBuffer then
            if gpu <> 0L then handleCommand s 0x0002 gpu // DestroyBuffer
        elif kind = KSamplerState then
            if gpu <> 0L then handleCommand s 0x000B gpu // DestroySampler
        elif kind = KVertexShader || kind = KPixelShader || kind = KLayout then
            purgePipelines s o
            if gpu <> 0L then handleCommand s 0x000D gpu // DestroyShaderModule
        release s (read64 (o + OData))
        write32 (o + OKind) 0
        if kind = KChain && read64 (s + SChain) = o then write64 (s + SChain) 0L
        if kind = KChain || kind = KView || kind = KSrv || kind = KDsv then unbind s (read64 (o + OLink))

and unbind (s: int64) (o: int64) : unit =
    if o <> 0L then
        write32 (o + OBinds) (read32 (o + OBinds) - 1)
        destroyIfUnused s o

/// Replace the object bound at a state field.
let replace (s: int64) (field: int64) (o: int64) : unit =
    let previous = read64 field
    bind o
    write64 field o
    unbind s previous

/// D3D11's default pipeline state.
let clearState (s: int64) : unit =
    replace s (s + SVertexShader) 0L
    replace s (s + SPixelShader) 0L
    replace s (s + SLayout) 0L
    replace s (s + STarget) 0L
    replace s (s + SDepthTarget) 0L
    replace s (s + SBlendState) 0L
    replace s (s + SDepthState) 0L
    replace s (s + SRasterState) 0L
    replace s (s + SIndexBuffer) 0L
    write32 (s + SIndexFormat) 0
    write32 (s + SIndexOffset) 0
    for i in 0 .. 31 do
        let slot = s + SVertex + 16L * int64 i
        replace s slot 0L
        write64 (slot + 8L) 0L
    for stage in 0 .. 2 do
        for i in 0 .. MaxCBufSlots - 1 do
            let slot = s + SCBuf + int64 stage * CBufStageBytes + int64 i * CBufSlotBytes
            replace s slot 0L
            write64 (slot + 8L) 0L
    for stage in 0 .. 1 do
        for i in 0 .. MaxSrvSlots - 1 do
            replace s (s + SSrv + (int64 stage * int64 MaxSrvSlots + int64 i) * 8L) 0L
        for i in 0 .. MaxSamplerSlots - 1 do
            replace s (s + SSampler + (int64 stage * int64 MaxSamplerSlots + int64 i) * 8L) 0L
    write32 (s + STopology) 0
    write32 (s + SViewports) 0
    write32 (s + SScissors) 0
    write32 (s + SSampleMask) (-1)
    write32 (s + SStencilRef) 0
    for i in 0 .. 3 do write32 (s + SBlend + 4L * int64 i) 0x3f800000

let private closeDevice (s: int64) : unit =
    clearState s
    replace s (s + SContextState) 0L
    closePass s
    // Pending destroy commands stay queued for the next device, unless this one
    // was lost and the stream is incomplete.
    if read32 (s + SRemoved) <> 0 then
        resetStream s
        write32 (s + SRemoved) 0
    write32 (read64 (s + SContext) + OKind) 0
    write32 (read64 (s + SDevice) + OKind) 0
    write64 (s + SContext) 0L
    write64 (s + SDevice) 0L

let private releaseDevice (s: int64) : int =
    let device = read64 (s + SDevice)
    let refs = read32 (device + ORefs) - 1
    write32 (device + ORefs) refs
    if refs = 0 then closeDevice s
    refs

let releaseRef (s: int64) (o: int64) : int =
    if read32 (o + OKind) = KDevice then releaseDevice s
    elif read32 (o + ORefs) = 0 then 0 // Over-released, but still bound.
    else
        let refs = read32 (o + ORefs) - 1
        write32 (o + ORefs) refs
        if refs = 0 then
            destroyIfUnused s o
            releaseDevice s |> ignore
        refs

/// Return an object, or null, through an optional out parameter.
let giveObject (s: int64) (o: int64) (out: int64) : unit =
    if out <> 0L then
        if o <> 0L then addRef s o |> ignore
        write64 out o

/// abi.c lists the interfaces: IID pointer, mask of object kinds, pointer offset.
let query (s: int64) (o: int64) (iid: int64) (out: int64) : int =
    if out = 0L then BadPointer
    else
        write64 out 0L
        if iid = 0L then BadPointer
        else
            let kind = 1 <<< read32 (o + OKind)
            let mutable entry = read64 (s + SInterfaces)
            let mutable result = NoInterface
            while result <> Ok && read64 entry <> 0L do
                let id = read64 entry
                if read32 (entry + 8L) &&& kind <> 0
                   && read64 id = read64 iid && read64 (id + 8L) = read64 (iid + 8L) then
                    addRef s o |> ignore
                    write64 out (o + readU32 (entry + 12L))
                    result <- Ok
                entry <- entry + 16L
            result
