/// Freestanding HiDPI & Multi-Monitor Compositor Engine (SurfaceScale/1).
/// Pure F#, zero BCL dependencies, rbtc --kernel clean and FSI-testable.
/// Aligns with Composit.Output (RefreshMhz, Transform, Scale) and CompositWire
/// (fixed-capacity flat arrays, packed 64-bit wire replies, SharedBuffer ref-leases).
module Composit.HiDpiMultiMonitor

// ============================================================================
// Constants & Wire Protocol (SurfaceScale/1)
// ============================================================================

[<Literal>]
let SurfaceScaleAbi = 0x53534331L // "SSC1" — SurfaceScale/1

[<Literal>]
let MaxOutputs = 8

[<Literal>]
let MaxSurfaces = 16

[<Literal>]
let MaxSharedBuffers = 64

[<Literal>]
let MaxDamageRectsPerOutput = 16

// Q16.16 fixed-point scale factors (65536 = 1.0x)
[<Literal>]
let ScaleShift = 16
[<Literal>]
let ScaleOne = 65536      // 1.00x
[<Literal>]
let Scale100 = 65536      // 1.00x
[<Literal>]
let Scale125 = 81920      // 1.25x
[<Literal>]
let Scale150 = 98304      // 1.50x
[<Literal>]
let Scale200 = 131072     // 2.00x
[<Literal>]
let Scale300 = 196608     // 3.00x
[<Literal>]
let ScaleMin = 65536      // 1.00x minimum supported scale
[<Literal>]
let ScaleMax = 262144     // 4.00x maximum supported scale

// WL_OUTPUT_TRANSFORM_* (matches Composit.Output.OutputState.Transform 0..7)
[<Literal>]
let TransformNormal     = 0
[<Literal>]
let Transform90         = 1
[<Literal>]
let Transform180        = 2
[<Literal>]
let Transform270        = 3
[<Literal>]
let TransformFlipped    = 4
[<Literal>]
let TransformFlipped90  = 5
[<Literal>]
let TransformFlipped180 = 6
[<Literal>]
let TransformFlipped270 = 7

// Surface scale filter selection
[<Literal>]
let FilterIdentity = 0 // 1:1 native pixel blit (razor-sharp Spine titlebar & Sumi glyphs)
[<Literal>]
let FilterCrispBox = 1 // Exact integer upscale (e.g. 1x -> 2x or 1x -> 3x box filter)
[<Literal>]
let FilterBilinear = 2 // Fractional upscale (1.25x / 1.5x) or downscale (2x -> 1x)

// Surface app class / awareness flags
[<Literal>]
let SurfaceLegacy1x   = 0 // Legacy 1x app (Win32 / Android)
[<Literal>]
let SurfaceHiDpiAware = 1 // HiDPI-aware app (negotiates SurfaceScale/1)

// Wire opcodes for packed 64-bit CompositDispatch integration
[<Literal>]
let WireVersion         = 1
[<Literal>]
let WireOutputCount     = 2
[<Literal>]
let WirePrimaryOutput   = 3
[<Literal>]
let WireConfigSerial    = 4
[<Literal>]
let WirePreferredScale  = 5
[<Literal>]
let WireBufferFilter    = 6
[<Literal>]
let WireLiveBuffers     = 7
[<Literal>]
let WireMismatchCount   = 8
[<Literal>]
let WirePointerOutput   = 9
[<Literal>]
let WirePointerLogPos   = 10
[<Literal>]
let WireSurfaceOutput   = 11

// ============================================================================
// Core Freestanding Value Types (flat structs, zero heap allocations)
// ============================================================================

[<Struct>]
type Rect =
    { X: int
      Y: int
      W: int
      H: int }

[<Struct>]
type OutputDescriptor =
    { OutputId: int
      Enabled: bool
      Primary: bool
      PhysX: int
      PhysY: int
      PhysW: int
      PhysH: int
      LogX: int
      LogY: int
      LogW: int
      LogH: int
      ScaleQ16: int
      RefreshMhz: int
      Transform: int }

[<Struct>]
type SharedBufferSlot =
    { Live: bool
      Generation: int
      RefCount: int
      WidthPx: int
      HeightPx: int
      ScaleQ16: int
      OwnerSurface: int }

[<Struct>]
type SurfaceState =
    { Active: bool
      SurfaceId: int
      Aware: bool
      Parked: bool
      LogX: int
      LogY: int
      LogW: int
      LogH: int
      OwnerOutput: int
      PreferredScaleQ16: int
      CommittedBuffer: int       // handle index into Buffers, -1 = none
      BufferScaleQ16: int
      BufferWidthPx: int
      BufferHeightPx: int
      FilterMode: int
      ScaleMismatch: bool
      ScaleNotifyPending: bool
      ConfigureSerial: int }

[<Struct>]
type SurfaceOutputPlacement =
    { Visible: bool
      OutputId: int
      OutputIndex: int
      // Clipped destination rect in output-local physical pixels [DstX, DstY, DstW, DstH)
      DstPhysX: int
      DstPhysY: int
      DstPhysW: int
      DstPhysH: int
      // Corresponding source crop in buffer physical pixels [SrcX, SrcY, SrcW, SrcH)
      SrcBufX: int
      SrcBufY: int
      SrcBufW: int
      SrcBufH: int
      // Effective scale ratio Q16 (outputScale * 65536 / bufferScale)
      ScaleRatioQ16: int
      FilterMode: int
      ScaleMismatch: bool }

[<Struct>]
type ScaleTelemetry =
    { TotalCommits: int
      IdentityCommits: int
      CrispBoxCommits: int
      BilinearCommits: int
      TotalMismatches: int
      UpscaleCommits: int
      DownscaleCommits: int
      LastMismatchSurface: int
      LastMismatchBufScaleQ16: int
      LastMismatchOutScaleQ16: int
      BuffersAllocated: int
      BuffersReleased: int
      LiveBuffers: int
      RescueEvents: int }

[<Struct>]
type DamageQueue =
    { Count: int
      Overflow: bool
      UnionX0: int
      UnionY0: int
      UnionX1: int
      UnionY1: int }

type CompositorTopology =
    { Outputs: OutputDescriptor[]
      mutable OutputCount: int
      mutable PrimaryIndex: int
      mutable ConfigSerial: int
      Surfaces: SurfaceState[]
      Buffers: SharedBufferSlot[]
      // Per-output damage rect storage: [outIdx * MaxDamageRectsPerOutput + i]
      DamageRects: Rect[]
      DamageState: DamageQueue[]
      // Pointer state in Q16 logical coordinates for sub-pixel DPI-invariant continuity
      mutable PtrLogXQ16: int64
      mutable PtrLogYQ16: int64
      mutable PtrOutputIndex: int
      mutable PtrCrossings: int
      // Telemetry
      mutable Telemetry: ScaleTelemetry }

// ============================================================================
// Fixed-Point Q16 Coordinate & Damage Math (Lossless, Overflow-Safe)
// ============================================================================

let clampInt (v: int) (lo: int) (hi: int) : int =
    if v < lo then lo
    elif v > hi then hi
    else v

let clampScaleQ16 (scaleQ16: int) : int =
    clampInt scaleQ16 ScaleMin ScaleMax

let isValidTransform (t: int) : bool =
    t >= TransformNormal && t <= TransformFlipped270

let isRotated90 (transform: int) : bool =
    (transform &&& 1) <> 0

/// Exact floor((v * scaleQ16) / 65536) for any signed integer v.
let logicalToPhysFloor (v: int) (scaleQ16: int) : int =
    let s = clampScaleQ16 scaleQ16
    int ((int64 v * int64 s) >>> ScaleShift)

/// Exact ceil((v * scaleQ16) / 65536) for any signed integer v.
let logicalToPhysCeil (v: int) (scaleQ16: int) : int =
    let s = clampScaleQ16 scaleQ16
    int (((int64 v * int64 s) + 65535L) >>> ScaleShift)

/// Exact round-half-up((v * scaleQ16) / 65536) for pixel-snapped placement.
let logicalToPhysRound (v: int) (scaleQ16: int) : int =
    let s = clampScaleQ16 scaleQ16
    int (((int64 v * int64 s) + 32768L) >>> ScaleShift)

/// Exact floor((p * 65536) / scaleQ16).
let physToLogicalFloor (p: int) (scaleQ16: int) : int =
    let den = int64 (clampScaleQ16 scaleQ16)
    let num = int64 p <<< ScaleShift
    if num >= 0L then int (num / den)
    else int (-((-num + den - 1L) / den))

/// Exact ceil((p * 65536) / scaleQ16).
let physToLogicalCeil (p: int) (scaleQ16: int) : int =
    let den = int64 (clampScaleQ16 scaleQ16)
    let num = int64 p <<< ScaleShift
    if num >= 0L then int ((num + den - 1L) / den)
    else int (-((-num) / den))

/// Exact round-half-up((p * 65536) / scaleQ16).
let physToLogicalRound (p: int) (scaleQ16: int) : int =
    let den = int64 (clampScaleQ16 scaleQ16)
    let half = den >>> 1
    let num = int64 p <<< ScaleShift
    if num >= 0L then int ((num + half) / den)
    else int (-((-num + half - 1L) / den))

/// Effective physical width & height after output rotation transform.
let effectivePhysWidth (o: OutputDescriptor) : int =
    if isRotated90 o.Transform then o.PhysH else o.PhysW

let effectivePhysHeight (o: OutputDescriptor) : int =
    if isRotated90 o.Transform then o.PhysW else o.PhysH

/// Compute logical output size from transformed physical resolution and ScaleQ16.
let computeLogicalExtent (physDim: int) (scaleQ16: int) : int =
    let d = physToLogicalRound physDim scaleQ16
    if d < 1 then 1 else d

/// Scale ratio Q16 = round((outputScale * 65536) / bufferScale).
let computeScaleRatioQ16 (bufScaleQ16: int) (outScaleQ16: int) : int =
    let bs = int64 (clampScaleQ16 bufScaleQ16)
    let os = int64 (clampScaleQ16 outScaleQ16)
    int (((os <<< ScaleShift) + (bs >>> 1)) / bs)

/// Choose composition filter for (bufScaleQ16, outScaleQ16).
/// - Identical scale -> FilterIdentity (crisp 1:1 native blit)
/// - Exact integer upscale (e.g. 1x -> 2x or 1x -> 3x) -> FilterCrispBox
/// - Fractional upscale (1.25x, 1.5x) or any downscale -> FilterBilinear
let selectFilterMode (bufScaleQ16: int) (outScaleQ16: int) : int =
    let bs = clampScaleQ16 bufScaleQ16
    let os = clampScaleQ16 outScaleQ16
    if bs = os then FilterIdentity
    elif os > bs && (os % bs = 0) then FilterCrispBox
    else FilterBilinear

/// Expected native physical buffer dimensions for a logical size at scaleQ16.
let expectedBufferWidth (logW: int) (scaleQ16: int) : int =
    let w = logicalToPhysCeil logW scaleQ16
    if w < 1 then 1 else w

let expectedBufferHeight (logH: int) (scaleQ16: int) : int =
    let h = logicalToPhysCeil logH scaleQ16
    if h < 1 then 1 else h

/// Outward-rounded logical-to-physical damage rect mapping in output-local physical pixels.
/// Uses floor on (x0, y0) and ceil on (x1, y1), eliminating off-by-1 seams on 1.25x / 1.5x!
/// Uses int64 bounds math to guard against signed 32-bit overflow on r.X + r.W / r.Y + r.H.
let logicalRectToPhysDamage (o: OutputDescriptor) (r: Rect) : Rect =
    if not o.Enabled || r.W <= 0 || r.H <= 0 then
        { X = 0; Y = 0; W = 0; H = 0 }
    else
        let ox0 = int64 o.LogX
        let oy0 = int64 o.LogY
        let ox1 = ox0 + int64 o.LogW
        let oy1 = oy0 + int64 o.LogH
        let rx0 = int64 r.X
        let ry0 = int64 r.Y
        let rx1 = rx0 + int64 r.W
        let ry1 = ry0 + int64 r.H
        let lx0 = if ox0 > rx0 then ox0 else rx0
        let ly0 = if oy0 > ry0 then oy0 else ry0
        let lx1 = if ox1 < rx1 then ox1 else rx1
        let ly1 = if oy1 < ry1 then oy1 else ry1
        if lx0 >= lx1 || ly0 >= ly1 then
            { X = 0; Y = 0; W = 0; H = 0 }
        else
            let relX0 = int (lx0 - ox0)
            let relY0 = int (ly0 - oy0)
            let relX1 = int (lx1 - ox0)
            let relY1 = int (ly1 - oy0)
            let maxW = effectivePhysWidth o
            let maxH = effectivePhysHeight o
            let px0 = clampInt (logicalToPhysFloor relX0 o.ScaleQ16) 0 maxW
            let py0 = clampInt (logicalToPhysFloor relY0 o.ScaleQ16) 0 maxH
            let px1 = clampInt (logicalToPhysCeil relX1 o.ScaleQ16) 0 maxW
            let py1 = clampInt (logicalToPhysCeil relY1 o.ScaleQ16) 0 maxH
            if px0 >= px1 || py0 >= py1 then
                { X = 0; Y = 0; W = 0; H = 0 }
            else
                { X = px0; Y = py0; W = px1 - px0; H = py1 - py0 }

/// Pixel-snapped logical-to-physical placement rect on an output (edges snapped via round,
/// guaranteeing adjacent windows share exact physical boundaries with zero overlap and zero gap).
let logicalRectToPhysSnapped (o: OutputDescriptor) (r: Rect) : Rect =
    if not o.Enabled || r.W <= 0 || r.H <= 0 then
        { X = 0; Y = 0; W = 0; H = 0 }
    else
        let ox0 = int64 o.LogX
        let oy0 = int64 o.LogY
        let ox1 = ox0 + int64 o.LogW
        let oy1 = oy0 + int64 o.LogH
        let rx0 = int64 r.X
        let ry0 = int64 r.Y
        let rx1 = rx0 + int64 r.W
        let ry1 = ry0 + int64 r.H
        let lx0 = if ox0 > rx0 then ox0 else rx0
        let ly0 = if oy0 > ry0 then oy0 else ry0
        let lx1 = if ox1 < rx1 then ox1 else rx1
        let ly1 = if oy1 < ry1 then oy1 else ry1
        if lx0 >= lx1 || ly0 >= ly1 then
            { X = 0; Y = 0; W = 0; H = 0 }
        else
            let maxW = effectivePhysWidth o
            let maxH = effectivePhysHeight o
            let px0 = clampInt (logicalToPhysRound (int (lx0 - ox0)) o.ScaleQ16) 0 maxW
            let py0 = clampInt (logicalToPhysRound (int (ly0 - oy0)) o.ScaleQ16) 0 maxH
            let px1 = clampInt (logicalToPhysRound (int (lx1 - ox0)) o.ScaleQ16) 0 maxW
            let py1 = clampInt (logicalToPhysRound (int (ly1 - oy0)) o.ScaleQ16) 0 maxH
            if px0 >= px1 || py0 >= py1 then
                { X = 0; Y = 0; W = 0; H = 0 }
            else
                { X = px0; Y = py0; W = px1 - px0; H = py1 - py0 }

/// Transform an output-local physical rect into raw panel scanout coordinates
/// according to WL_OUTPUT_TRANSFORM_* (0..7).
let transformPhysRectToScanout (o: OutputDescriptor) (r: Rect) : Rect =
    if r.W <= 0 || r.H <= 0 then { X = 0; Y = 0; W = 0; H = 0 }
    else
        let pw = o.PhysW
        let ph = o.PhysH
        let x0 = r.X
        let y0 = r.Y
        let x1 = r.X + r.W
        let y1 = r.Y + r.H
        match o.Transform with
        | TransformNormal ->
            { X = x0; Y = y0; W = r.W; H = r.H }
        | Transform90 ->
            // (x, y) -> (pw - y, x)
            { X = pw - y1; Y = x0; W = r.H; H = r.W }
        | Transform180 ->
            { X = pw - x1; Y = ph - y1; W = r.W; H = r.H }
        | Transform270 ->
            // (x, y) -> (y, ph - x)
            { X = y0; Y = ph - x1; W = r.H; H = r.W }
        | TransformFlipped ->
            { X = pw - x1; Y = y0; W = r.W; H = r.H }
        | TransformFlipped90 ->
            { X = y0; Y = x0; W = r.H; H = r.W }
        | TransformFlipped180 ->
            { X = x0; Y = ph - y1; W = r.W; H = r.H }
        | TransformFlipped270 ->
            { X = pw - y1; Y = ph - x1; W = r.H; H = r.W }
        | _ ->
            { X = x0; Y = y0; W = r.W; H = r.H }

/// Overlap area in logical dp^2 between two rects (int64 to prevent overflow).
let rectOverlapArea (ax: int) (ay: int) (aw: int) (ah: int) (bx: int) (by: int) (bw: int) (bh: int) : int64 =
    if aw <= 0 || ah <= 0 || bw <= 0 || bh <= 0 then 0L
    else
        let ax0 = int64 ax
        let ay0 = int64 ay
        let bx0 = int64 bx
        let by0 = int64 by
        let l = if ax0 > bx0 then ax0 else bx0
        let t = if ay0 > by0 then ay0 else by0
        let ar = ax0 + int64 aw
        let br = bx0 + int64 bw
        let ab = ay0 + int64 ah
        let bb = by0 + int64 bh
        let r = if ar < br then ar else br
        let b = if ab < bb then ab else bb
        if l < r && t < b then (r - l) * (b - t) else 0L

// ============================================================================
// State Construction
// ============================================================================

let private emptyOutput : OutputDescriptor =
    { OutputId = 0; Enabled = false; Primary = false
      PhysX = 0; PhysY = 0; PhysW = 0; PhysH = 0
      LogX = 0; LogY = 0; LogW = 0; LogH = 0
      ScaleQ16 = Scale100; RefreshMhz = 60000; Transform = TransformNormal }

let private emptyBuffer : SharedBufferSlot =
    { Live = false; Generation = 0; RefCount = 0
      WidthPx = 0; HeightPx = 0; ScaleQ16 = Scale100; OwnerSurface = -1 }

let private emptySurface : SurfaceState =
    { Active = false; SurfaceId = -1; Aware = false; Parked = false
      LogX = 0; LogY = 0; LogW = 0; LogH = 0
      OwnerOutput = 0; PreferredScaleQ16 = Scale100
      CommittedBuffer = -1; BufferScaleQ16 = Scale100
      BufferWidthPx = 0; BufferHeightPx = 0
      FilterMode = FilterIdentity; ScaleMismatch = false
      ScaleNotifyPending = false; ConfigureSerial = 0 }

let private emptyDamageQueue : DamageQueue =
    { Count = 0; Overflow = false; UnionX0 = 0; UnionY0 = 0; UnionX1 = 0; UnionY1 = 0 }

let private emptyTelemetry : ScaleTelemetry =
    { TotalCommits = 0; IdentityCommits = 0; CrispBoxCommits = 0; BilinearCommits = 0
      TotalMismatches = 0; UpscaleCommits = 0; DownscaleCommits = 0
      LastMismatchSurface = -1; LastMismatchBufScaleQ16 = 0; LastMismatchOutScaleQ16 = 0
      BuffersAllocated = 0; BuffersReleased = 0; LiveBuffers = 0; RescueEvents = 0 }

let create () : CompositorTopology =
    let outputs = Array.zeroCreate<OutputDescriptor> MaxOutputs
    let surfaces = Array.zeroCreate<SurfaceState> MaxSurfaces
    let buffers = Array.zeroCreate<SharedBufferSlot> MaxSharedBuffers
    let dmgRects = Array.zeroCreate<Rect> (MaxOutputs * MaxDamageRectsPerOutput)
    let dmgState = Array.zeroCreate<DamageQueue> MaxOutputs
    for i = 0 to MaxOutputs - 1 do
        outputs.[i] <- emptyOutput
        dmgState.[i] <- emptyDamageQueue
    for i = 0 to MaxSurfaces - 1 do
        surfaces.[i] <- emptySurface
    for i = 0 to MaxSharedBuffers - 1 do
        buffers.[i] <- emptyBuffer
    { Outputs = outputs
      OutputCount = 0
      PrimaryIndex = -1
      ConfigSerial = 1
      Surfaces = surfaces
      Buffers = buffers
      DamageRects = dmgRects
      DamageState = dmgState
      PtrLogXQ16 = 0L
      PtrLogYQ16 = 0L
      PtrOutputIndex = -1
      PtrCrossings = 0
      Telemetry = emptyTelemetry }

// ============================================================================
// Internal Lookup Helpers
// ============================================================================

let findOutputIndex (topo: CompositorTopology) (outputId: int) : int =
    if outputId <= 0 then -1
    else
        let mutable idx = -1
        let mutable i = 0
        while i < MaxOutputs && idx < 0 do
            let o = topo.Outputs.[i]
            if o.Enabled && o.OutputId = outputId then idx <- i
            i <- i + 1
        idx

let findFirstEnabledOutput (topo: CompositorTopology) : int =
    let mutable idx = -1
    let mutable i = 0
    while i < MaxOutputs && idx < 0 do
        if topo.Outputs.[i].Enabled then idx <- i
        i <- i + 1
    idx

let findFreeOutputSlot (topo: CompositorTopology) : int =
    let mutable idx = -1
    let mutable i = 0
    while i < MaxOutputs && idx < 0 do
        if not topo.Outputs.[i].Enabled then idx <- i
        i <- i + 1
    idx

/// Find enabled output containing logical point (lx, ly), or -1 if outside all outputs.
let outputIndexAtLogical (topo: CompositorTopology) (lx: int) (ly: int) : int =
    let mutable idx = -1
    let mutable i = 0
    while i < MaxOutputs && idx < 0 do
        let o = topo.Outputs.[i]
        if o.Enabled && lx >= o.LogX && lx < o.LogX + o.LogW && ly >= o.LogY && ly < o.LogY + o.LogH then
            idx <- i
        i <- i + 1
    idx

/// Majority output index for a logical rectangle (largest overlap area; tie-break primary then lowest OutputId).
let majorityOutputIndex (topo: CompositorTopology) (x: int) (y: int) (w: int) (h: int) : int =
    let mutable bestIdx = -1
    let mutable bestArea = 0L
    let mutable bestPrimary = false
    let mutable bestId = 0x7FFFFFFF
    for i = 0 to MaxOutputs - 1 do
        let o = topo.Outputs.[i]
        if o.Enabled then
            let area = rectOverlapArea x y w h o.LogX o.LogY o.LogW o.LogH
            if area > 0L then
                let better =
                    if area > bestArea then true
                    elif area = bestArea then
                        if o.Primary && not bestPrimary then true
                        elif o.Primary = bestPrimary && o.OutputId < bestId then true
                        else false
                    else false
                if better then
                    bestIdx <- i
                    bestArea <- area
                    bestPrimary <- o.Primary
                    bestId <- o.OutputId
    if bestIdx >= 0 then bestIdx
    elif topo.PrimaryIndex >= 0 && topo.Outputs.[topo.PrimaryIndex].Enabled then topo.PrimaryIndex
    else findFirstEnabledOutput topo

// ============================================================================
// Per-Output Damage Accumulation & Clipped Union
// ============================================================================

let damageClearOutput (topo: CompositorTopology) (outIdx: int) : unit =
    if outIdx >= 0 && outIdx < MaxOutputs then
        topo.DamageState.[outIdx] <- emptyDamageQueue

let damageClearAll (topo: CompositorTopology) : unit =
    for i = 0 to MaxOutputs - 1 do
        topo.DamageState.[i] <- emptyDamageQueue

let damageAddPhysRect (topo: CompositorTopology) (outIdx: int) (pr: Rect) : unit =
    if outIdx >= 0 && outIdx < MaxOutputs && topo.Outputs.[outIdx].Enabled && pr.W > 0 && pr.H > 0 then
        let o = topo.Outputs.[outIdx]
        let maxW = effectivePhysWidth o
        let maxH = effectivePhysHeight o
        let clamp64 (v: int64) (hi: int) : int =
            if v <= 0L then 0
            elif v >= int64 hi then hi
            else int v
        let x0 = clamp64 (int64 pr.X) maxW
        let y0 = clamp64 (int64 pr.Y) maxH
        let x1 = clamp64 (int64 pr.X + int64 pr.W) maxW
        let y1 = clamp64 (int64 pr.Y + int64 pr.H) maxH
        if x0 < x1 && y0 < y1 then
            let cur = topo.DamageState.[outIdx]
            let ux0 = if cur.Count = 0 && not cur.Overflow then x0 else min cur.UnionX0 x0
            let uy0 = if cur.Count = 0 && not cur.Overflow then y0 else min cur.UnionY0 y0
            let ux1 = if cur.Count = 0 && not cur.Overflow then x1 else max cur.UnionX1 x1
            let uy1 = if cur.Count = 0 && not cur.Overflow then y1 else max cur.UnionY1 y1
            if not cur.Overflow && cur.Count < MaxDamageRectsPerOutput then
                topo.DamageRects.[outIdx * MaxDamageRectsPerOutput + cur.Count] <-
                    { X = x0; Y = y0; W = x1 - x0; H = y1 - y0 }
                topo.DamageState.[outIdx] <-
                    { Count = cur.Count + 1
                      Overflow = false
                      UnionX0 = ux0; UnionY0 = uy0; UnionX1 = ux1; UnionY1 = uy1 }
            else
                // Overflow fallback: collapse to 1 rect containing the full union so callers
                // iterating 0 .. damageGetCount-1 NEVER silently drop damage rects >= 16.
                topo.DamageRects.[outIdx * MaxDamageRectsPerOutput] <-
                    { X = ux0; Y = uy0; W = ux1 - ux0; H = uy1 - uy0 }
                topo.DamageState.[outIdx] <-
                    { Count = 1
                      Overflow = true
                      UnionX0 = ux0; UnionY0 = uy0; UnionX1 = ux1; UnionY1 = uy1 }

/// Mark an entire output dirty in physical pixels.
let damageFullOutput (topo: CompositorTopology) (outIdx: int) : unit =
    if outIdx >= 0 && outIdx < MaxOutputs && topo.Outputs.[outIdx].Enabled then
        let o = topo.Outputs.[outIdx]
        damageAddPhysRect topo outIdx { X = 0; Y = 0; W = effectivePhysWidth o; H = effectivePhysHeight o }

/// Add a logical damage rect across EVERY intersecting output (outward-rounded so fractional scales have zero seam).
let damageAddLogical (topo: CompositorTopology) (logicalRect: Rect) : unit =
    if logicalRect.W > 0 && logicalRect.H > 0 then
        for i = 0 to MaxOutputs - 1 do
            let o = topo.Outputs.[i]
            if o.Enabled then
                let pr = logicalRectToPhysDamage o logicalRect
                if pr.W > 0 && pr.H > 0 then
                    damageAddPhysRect topo i pr

/// Return the physical damage union rect on output `outIdx` (empty rect if clean).
let damageGetUnionPhys (topo: CompositorTopology) (outIdx: int) : Rect =
    if outIdx < 0 || outIdx >= MaxOutputs then { X = 0; Y = 0; W = 0; H = 0 }
    else
        let q = topo.DamageState.[outIdx]
        if q.Count = 0 && not q.Overflow then { X = 0; Y = 0; W = 0; H = 0 }
        else { X = q.UnionX0; Y = q.UnionY0; W = q.UnionX1 - q.UnionX0; H = q.UnionY1 - q.UnionY0 }

let damageGetCount (topo: CompositorTopology) (outIdx: int) : int =
    if outIdx < 0 || outIdx >= MaxOutputs then 0
    else topo.DamageState.[outIdx].Count

let damageIsOverflow (topo: CompositorTopology) (outIdx: int) : bool =
    if outIdx < 0 || outIdx >= MaxOutputs then false
    else topo.DamageState.[outIdx].Overflow

let damageGetRect (topo: CompositorTopology) (outIdx: int) (rectIdx: int) : Rect =
    if outIdx < 0 || outIdx >= MaxOutputs || rectIdx < 0 || rectIdx >= topo.DamageState.[outIdx].Count then
        { X = 0; Y = 0; W = 0; H = 0 }
    else
        topo.DamageRects.[outIdx * MaxDamageRectsPerOutput + rectIdx]

// ============================================================================
// SharedBuffer Lease Table (Zero-Leak Reference Counting)
// ============================================================================

/// Allocate a SharedBuffer handle with explicit physical pixel size & buffer scale.
/// Returns handle index in [0..MaxSharedBuffers-1], or -1 if invalid or full.
let allocSharedBuffer (topo: CompositorTopology) (widthPx: int) (heightPx: int) (scaleQ16: int) : int =
    if widthPx <= 0 || heightPx <= 0 || scaleQ16 < ScaleMin || scaleQ16 > ScaleMax then -1
    else
        let mutable slot = -1
        let mutable i = 0
        while i < MaxSharedBuffers && slot < 0 do
            if not topo.Buffers.[i].Live then slot <- i
            i <- i + 1
        if slot < 0 then -1
        else
            let prev = topo.Buffers.[slot]
            topo.Buffers.[slot] <-
                { Live = true
                  Generation = prev.Generation + 1
                  RefCount = 1
                  WidthPx = widthPx
                  HeightPx = heightPx
                  ScaleQ16 = scaleQ16
                  OwnerSurface = -1 }
            let t = topo.Telemetry
            topo.Telemetry <-
                { t with
                    BuffersAllocated = t.BuffersAllocated + 1
                    LiveBuffers = t.LiveBuffers + 1 }
            slot

/// Acquire an extra reference on a live SharedBuffer handle. Returns true on success.
let retainSharedBuffer (topo: CompositorTopology) (handle: int) : bool =
    if handle < 0 || handle >= MaxSharedBuffers then false
    else
        let b = topo.Buffers.[handle]
        if not b.Live || b.RefCount <= 0 then false
        else
            topo.Buffers.[handle] <- { b with RefCount = b.RefCount + 1 }
            true

/// Release a reference on a SharedBuffer handle. When RefCount hits 0, the slot is reclaimed.
let releaseSharedBuffer (topo: CompositorTopology) (handle: int) : bool =
    if handle < 0 || handle >= MaxSharedBuffers then false
    else
        let b = topo.Buffers.[handle]
        if not b.Live || b.RefCount <= 0 then false
        else
            let nextRef = b.RefCount - 1
            if nextRef = 0 then
                topo.Buffers.[handle] <-
                    { b with
                        Live = false
                        RefCount = 0
                        WidthPx = 0
                        HeightPx = 0
                        OwnerSurface = -1 }
                let t = topo.Telemetry
                topo.Telemetry <-
                    { t with
                        BuffersReleased = t.BuffersReleased + 1
                        LiveBuffers = t.LiveBuffers - 1 }
            else
                topo.Buffers.[handle] <- { b with RefCount = nextRef }
            true

/// Exact count of currently live SharedBuffers (audited directly over the table).
let liveBufferCount (topo: CompositorTopology) : int =
    let mutable count = 0
    for i = 0 to MaxSharedBuffers - 1 do
        if topo.Buffers.[i].Live then count <- count + 1
    count

// ============================================================================
// Surface Management, Majority Output & Scale Negotiation (SurfaceScale/1)
// ============================================================================

let private refreshSurfaceScale (topo: CompositorTopology) (sid: int) : unit =
    let s = topo.Surfaces.[sid]
    if s.Active then
        let outIdx = majorityOutputIndex topo s.LogX s.LogY s.LogW s.LogH
        if outIdx < 0 then
            topo.Surfaces.[sid] <- { s with OwnerOutput = 0; Parked = true }
        else
            let o = topo.Outputs.[outIdx]
            let newPref = o.ScaleQ16
            let notify = s.ScaleNotifyPending || (s.Aware && s.PreferredScaleQ16 <> newPref)
            let filterMode = selectFilterMode s.BufferScaleQ16 o.ScaleQ16
            let mismatch = s.CommittedBuffer >= 0 && s.BufferScaleQ16 <> o.ScaleQ16
            topo.Surfaces.[sid] <-
                { s with
                    OwnerOutput = o.OutputId
                    Parked = false
                    PreferredScaleQ16 = newPref
                    FilterMode = filterMode
                    ScaleMismatch = mismatch
                    ScaleNotifyPending = notify }

/// Rescue a single surface onto a surviving output (clamping bounds and size to work area).
let private rescueSurfaceToOutput (topo: CompositorTopology) (sid: int) (targetOutIdx: int) : bool =
    let s = topo.Surfaces.[sid]
    if not s.Active then false
    elif targetOutIdx < 0 || targetOutIdx >= MaxOutputs || not topo.Outputs.[targetOutIdx].Enabled then
        topo.Surfaces.[sid] <- { s with OwnerOutput = 0; Parked = true }
        false
    else
        let o = topo.Outputs.[targetOutIdx]
        let nw = if s.LogW > o.LogW then o.LogW else s.LogW
        let nh = if s.LogH > o.LogH then o.LogH else s.LogH
        let nx = clampInt s.LogX o.LogX (o.LogX + o.LogW - nw)
        let ny = clampInt s.LogY o.LogY (o.LogY + o.LogH - nh)
        let newPref = o.ScaleQ16
        let notify = s.ScaleNotifyPending || (s.Aware && s.PreferredScaleQ16 <> newPref)
        let filterMode = selectFilterMode s.BufferScaleQ16 o.ScaleQ16
        let mismatch = s.CommittedBuffer >= 0 && s.BufferScaleQ16 <> o.ScaleQ16
        topo.Surfaces.[sid] <-
            { s with
                Parked = false
                LogX = nx; LogY = ny; LogW = nw; LogH = nh
                OwnerOutput = o.OutputId
                PreferredScaleQ16 = newPref
                FilterMode = filterMode
                ScaleMismatch = mismatch
                ScaleNotifyPending = notify
                ConfigureSerial = s.ConfigureSerial + 1 }
        let t = topo.Telemetry
        topo.Telemetry <- { t with RescueEvents = t.RescueEvents + 1 }
        damageAddLogical topo { X = nx; Y = ny; W = nw; H = nh }
        true

/// Create a surface at logical rect (x, y, w, h). Returns surface slot [0..MaxSurfaces-1] or -1.
let createSurface (topo: CompositorTopology) (aware: bool) (x: int) (y: int) (w: int) (h: int) : int =
    if w <= 0 || h <= 0 then -1
    else
        let mutable sid = -1
        let mutable i = 0
        while i < MaxSurfaces && sid < 0 do
            if not topo.Surfaces.[i].Active then sid <- i
            i <- i + 1
        if sid < 0 then -1
        else
            let outIdx = majorityOutputIndex topo x y w h
            let ownerId, prefScale, parked =
                if outIdx >= 0 then
                    let o = topo.Outputs.[outIdx]
                    o.OutputId, o.ScaleQ16, false
                else
                    0, Scale100, true
            topo.Surfaces.[sid] <-
                { Active = true
                  SurfaceId = sid
                  Aware = aware
                  Parked = parked
                  LogX = x; LogY = y; LogW = w; LogH = h
                  OwnerOutput = ownerId
                  PreferredScaleQ16 = prefScale
                  CommittedBuffer = -1
                  BufferScaleQ16 = Scale100
                  BufferWidthPx = 0
                  BufferHeightPx = 0
                  FilterMode = selectFilterMode Scale100 prefScale
                  ScaleMismatch = false
                  ScaleNotifyPending = aware
                  ConfigureSerial = 1 }
            if not parked then
                damageAddLogical topo { X = x; Y = y; W = w; H = h }
            sid

/// Destroy a surface, releasing its committed SharedBuffer (zero leaks) and damaging its old rect.
let destroySurface (topo: CompositorTopology) (sid: int) : bool =
    if sid < 0 || sid >= MaxSurfaces || not topo.Surfaces.[sid].Active then false
    else
        let s = topo.Surfaces.[sid]
        let oldRect = { X = s.LogX; Y = s.LogY; W = s.LogW; H = s.LogH }
        if s.CommittedBuffer >= 0 then
            releaseSharedBuffer topo s.CommittedBuffer |> ignore
        topo.Surfaces.[sid] <- emptySurface
        damageAddLogical topo oldRect
        true

/// Move/resize a surface in logical coordinates; updates majority output, preferredScale, and damage.
let setSurfaceRect (topo: CompositorTopology) (sid: int) (x: int) (y: int) (w: int) (h: int) : bool =
    if sid < 0 || sid >= MaxSurfaces || not topo.Surfaces.[sid].Active || w <= 0 || h <= 0 then false
    else
        let s = topo.Surfaces.[sid]
        let oldRect = { X = s.LogX; Y = s.LogY; W = s.LogW; H = s.LogH }
        let newRect = { X = x; Y = y; W = w; H = h }
        topo.Surfaces.[sid] <- { s with LogX = x; LogY = y; LogW = w; LogH = h; ConfigureSerial = s.ConfigureSerial + 1 }
        refreshSurfaceScale topo sid
        damageAddLogical topo oldRect
        damageAddLogical topo newRect
        true

/// Acknowledge SurfaceScale/1 preferredScale delivery to an app. Returns preferredScaleQ16.
let ackPreferredScale (topo: CompositorTopology) (sid: int) : int =
    if sid < 0 || sid >= MaxSurfaces || not topo.Surfaces.[sid].Active then -1
    else
        let s = topo.Surfaces.[sid]
        topo.Surfaces.[sid] <- { s with ScaleNotifyPending = false }
        s.PreferredScaleQ16

/// Commit a SharedBuffer handle to a surface under SurfaceScale/1.
/// - Validates buffer liveness & non-zero dimensions.
/// - Transfers ownership/retains new buffer and atomically releases the previously committed buffer!
/// - Computes FilterMode (Identity / CrispBox / Bilinear) and records explicit ScaleMismatch telemetry.
/// - Adds surface logical damage across every intersecting output.
/// Returns 0 on success, negative error code on rejection (without leaking any buffer).
let commitSurfaceBuffer (topo: CompositorTopology) (sid: int) (bufHandle: int) : int =
    if sid < 0 || sid >= MaxSurfaces || not topo.Surfaces.[sid].Active then -1
    elif bufHandle < 0 || bufHandle >= MaxSharedBuffers then -2
    else
        let b = topo.Buffers.[bufHandle]
        if not b.Live || b.WidthPx <= 0 || b.HeightPx <= 0 then -3
        else
            let s = topo.Surfaces.[sid]
            let prevBuf = s.CommittedBuffer
            // If committing a different handle, retain new and release old atomically.
            if bufHandle <> prevBuf then
                if not (retainSharedBuffer topo bufHandle) then -4
                else
                    topo.Buffers.[bufHandle] <- { topo.Buffers.[bufHandle] with OwnerSurface = sid }
                    if prevBuf >= 0 then
                        releaseSharedBuffer topo prevBuf |> ignore
                    let outIdx = findOutputIndex topo s.OwnerOutput
                    let outScale =
                        if outIdx >= 0 then topo.Outputs.[outIdx].ScaleQ16
                        else s.PreferredScaleQ16
                    let filter = selectFilterMode b.ScaleQ16 outScale
                    let mismatch = b.ScaleQ16 <> outScale
                    topo.Surfaces.[sid] <-
                        { s with
                            CommittedBuffer = bufHandle
                            BufferScaleQ16 = b.ScaleQ16
                            BufferWidthPx = b.WidthPx
                            BufferHeightPx = b.HeightPx
                            FilterMode = filter
                            ScaleMismatch = mismatch }
                    let t = topo.Telemetry
                    topo.Telemetry <-
                        { t with
                            TotalCommits = t.TotalCommits + 1
                            IdentityCommits = t.IdentityCommits + (if filter = FilterIdentity then 1 else 0)
                            CrispBoxCommits = t.CrispBoxCommits + (if filter = FilterCrispBox then 1 else 0)
                            BilinearCommits = t.BilinearCommits + (if filter = FilterBilinear then 1 else 0)
                            TotalMismatches = t.TotalMismatches + (if mismatch then 1 else 0)
                            UpscaleCommits = t.UpscaleCommits + (if outScale > b.ScaleQ16 then 1 else 0)
                            DownscaleCommits = t.DownscaleCommits + (if outScale < b.ScaleQ16 then 1 else 0)
                            LastMismatchSurface = if mismatch then sid else t.LastMismatchSurface
                            LastMismatchBufScaleQ16 = if mismatch then b.ScaleQ16 else t.LastMismatchBufScaleQ16
                            LastMismatchOutScaleQ16 = if mismatch then outScale else t.LastMismatchOutScaleQ16 }
                    damageAddLogical topo { X = s.LogX; Y = s.LogY; W = s.LogW; H = s.LogH }
                    0
            else
                // Re-committing same handle (in-place redraw): refresh telemetry & damage
                let outIdx = findOutputIndex topo s.OwnerOutput
                let outScale =
                    if outIdx >= 0 then topo.Outputs.[outIdx].ScaleQ16
                    else s.PreferredScaleQ16
                let filter = selectFilterMode b.ScaleQ16 outScale
                let mismatch = b.ScaleQ16 <> outScale
                topo.Surfaces.[sid] <-
                    { s with
                        BufferScaleQ16 = b.ScaleQ16
                        BufferWidthPx = b.WidthPx
                        BufferHeightPx = b.HeightPx
                        FilterMode = filter
                        ScaleMismatch = mismatch }
                let t = topo.Telemetry
                topo.Telemetry <-
                    { t with
                        TotalCommits = t.TotalCommits + 1
                        IdentityCommits = t.IdentityCommits + (if filter = FilterIdentity then 1 else 0)
                        CrispBoxCommits = t.CrispBoxCommits + (if filter = FilterCrispBox then 1 else 0)
                        BilinearCommits = t.BilinearCommits + (if filter = FilterBilinear then 1 else 0)
                        TotalMismatches = t.TotalMismatches + (if mismatch then 1 else 0)
                        UpscaleCommits = t.UpscaleCommits + (if outScale > b.ScaleQ16 then 1 else 0)
                        DownscaleCommits = t.DownscaleCommits + (if outScale < b.ScaleQ16 then 1 else 0)
                        LastMismatchSurface = if mismatch then sid else t.LastMismatchSurface
                        LastMismatchBufScaleQ16 = if mismatch then b.ScaleQ16 else t.LastMismatchBufScaleQ16
                        LastMismatchOutScaleQ16 = if mismatch then outScale else t.LastMismatchOutScaleQ16 }
                damageAddLogical topo { X = s.LogX; Y = s.LogY; W = s.LogW; H = s.LogH }
                0

/// Derive consistent (dstPos, dstSpan, srcPos, srcSpan) along one axis for a surface
/// clipped to [cLog0..cLog1) on an output [oLog0..oLog0+oLogW).
/// Anchors bezel-touching edges to exact integer physical output edges (0 or oPhysMax)
/// and derives dstSpan from srcSpan via exact outputScale/bufferScale ratio so mixed-DPI
/// fractional straddling (e.g. 1.25x / 1.5x) has zero 1px seam gap, overlap, or stretch.
let private mapPlacementAxis
    (oLog0: int) (oLogW: int) (oPhysMax: int) (oScale: int)
    (sLog0: int) (sLogW: int) (bufDim: int) (bScale: int)
    (cLog0: int) (cLog1: int) : int * int * int * int =
    let sx0 =
        if cLog0 = sLog0 then 0
        else clampInt (logicalToPhysRound (cLog0 - sLog0) bScale) 0 bufDim
    let sx1 =
        if cLog1 = sLog0 + sLogW then bufDim
        else clampInt (logicalToPhysRound (cLog1 - sLog0) bScale) 0 bufDim
    let srcSpan = max 0 (sx1 - sx0)
    let dstSpan =
        if bScale = oScale then srcSpan
        else
            let bs = int64 (clampScaleQ16 bScale)
            let os = int64 (clampScaleQ16 oScale)
            int (((int64 srcSpan * os) + (bs >>> 1)) / bs)
    let touchesStart = (cLog0 = oLog0)
    let touchesEnd = (cLog1 = oLog0 + oLogW)
    let d0, d1 =
        if touchesStart && touchesEnd then
            (0, oPhysMax)
        elif touchesStart then
            (0, clampInt dstSpan 0 oPhysMax)
        elif touchesEnd then
            (clampInt (oPhysMax - dstSpan) 0 oPhysMax, oPhysMax)
        else
            let p0 = clampInt (logicalToPhysRound (cLog0 - oLog0) oScale) 0 oPhysMax
            let p1 = clampInt (p0 + dstSpan) 0 oPhysMax
            (p0, p1)
    (d0, max 0 (d1 - d0), sx0, srcSpan)

/// Compute exact clipped physical destination rect AND source buffer crop rect for rendering
/// surface `sid` onto output `outIdx`. Works seamlessly when a window straddles mixed-DPI outputs
/// (e.g., 2.0x laptop display beside 1.0x external monitor, or 1.25x beside 1.5x).
let surfacePlacementOnOutput (topo: CompositorTopology) (sid: int) (outIdx: int) : SurfaceOutputPlacement =
    let empty : SurfaceOutputPlacement =
        { Visible = false; OutputId = 0; OutputIndex = -1
          DstPhysX = 0; DstPhysY = 0; DstPhysW = 0; DstPhysH = 0
          SrcBufX = 0; SrcBufY = 0; SrcBufW = 0; SrcBufH = 0
          ScaleRatioQ16 = ScaleOne; FilterMode = FilterIdentity; ScaleMismatch = false }
    if sid < 0 || sid >= MaxSurfaces || outIdx < 0 || outIdx >= MaxOutputs then empty
    else
        let s = topo.Surfaces.[sid]
        let o = topo.Outputs.[outIdx]
        if not s.Active || s.Parked || not o.Enabled then empty
        else
            let lx0 = max o.LogX s.LogX
            let ly0 = max o.LogY s.LogY
            let lx1 = min (o.LogX + o.LogW) (s.LogX + s.LogW)
            let ly1 = min (o.LogY + o.LogH) (s.LogY + s.LogH)
            if lx0 >= lx1 || ly0 >= ly1 then empty
            else
                let bufScale = s.BufferScaleQ16
                let bufW = if s.BufferWidthPx > 0 then s.BufferWidthPx else expectedBufferWidth s.LogW bufScale
                let bufH = if s.BufferHeightPx > 0 then s.BufferHeightPx else expectedBufferHeight s.LogH bufScale
                let maxW = effectivePhysWidth o
                let maxH = effectivePhysHeight o
                let dx, dw, sx, sw =
                    mapPlacementAxis o.LogX o.LogW maxW o.ScaleQ16 s.LogX s.LogW bufW bufScale lx0 lx1
                let dy, dh, sy, sh =
                    mapPlacementAxis o.LogY o.LogH maxH o.ScaleQ16 s.LogY s.LogH bufH bufScale ly0 ly1
                if dw <= 0 || dh <= 0 then empty
                else
                    let ratio = computeScaleRatioQ16 bufScale o.ScaleQ16
                    let filter = selectFilterMode bufScale o.ScaleQ16
                    let mismatch = s.CommittedBuffer >= 0 && bufScale <> o.ScaleQ16
                    { Visible = true
                      OutputId = o.OutputId
                      OutputIndex = outIdx
                      DstPhysX = dx; DstPhysY = dy; DstPhysW = dw; DstPhysH = dh
                      SrcBufX = sx; SrcBufY = sy; SrcBufW = sw; SrcBufH = sh
                      ScaleRatioQ16 = ratio
                      FilterMode = filter
                      ScaleMismatch = mismatch }

// ============================================================================
// Pointer Continuity Across Mixed-DPI Edges
// ============================================================================

/// Clamp pointer Q16 logical coordinate into an enabled output (used on init or hotplug).
let private clampPointerToOutput (topo: CompositorTopology) (outIdx: int) : unit =
    if outIdx >= 0 && outIdx < MaxOutputs && topo.Outputs.[outIdx].Enabled then
        let o = topo.Outputs.[outIdx]
        let minX = int64 o.LogX <<< ScaleShift
        let maxX = (int64 (o.LogX + o.LogW) <<< ScaleShift) - 1L
        let minY = int64 o.LogY <<< ScaleShift
        let maxY = (int64 (o.LogY + o.LogH) <<< ScaleShift) - 1L
        let cx = if topo.PtrLogXQ16 < minX then minX elif topo.PtrLogXQ16 > maxX then maxX else topo.PtrLogXQ16
        let cy = if topo.PtrLogYQ16 < minY then minY elif topo.PtrLogYQ16 > maxY then maxY else topo.PtrLogYQ16
        topo.PtrLogXQ16 <- cx
        topo.PtrLogYQ16 <- cy
        topo.PtrOutputIndex <- outIdx
    else
        topo.PtrOutputIndex <- -1

/// Set pointer logical position directly (whole logical coordinates).
let setPointerLogical (topo: CompositorTopology) (lx: int) (ly: int) : bool =
    let idx = outputIndexAtLogical topo lx ly
    if idx < 0 then false
    else
        let prev = topo.PtrOutputIndex
        topo.PtrLogXQ16 <- int64 lx <<< ScaleShift
        topo.PtrLogYQ16 <- int64 ly <<< ScaleShift
        topo.PtrOutputIndex <- idx
        if prev >= 0 && prev <> idx then
            topo.PtrCrossings <- topo.PtrCrossings + 1
        true

/// Overflow-safe integer linear interpolation a + (b - a) * (|num| / |den|), where 0 <= |num| <= |den|.
let private lerpQ16 (a: int64) (b: int64) (num: int64) (den: int64) : int64 =
    let mutable an = if num < 0L then -num else num
    let mutable ad = if den < 0L then -den else den
    if ad = 0L || an = 0L then a
    else
        if an > ad then an <- ad
        while ad > 0x7FFFFFFFL do
            an <- an >>> 1
            ad <- ad >>> 1
        if ad = 0L then a
        else
            let delta = b - a
            let q = delta / ad
            let r = delta % ad
            a + q * an + (r * an) / ad

/// Move pointer by a Q16 logical delta (dxQ16, dyQ16) across mixed-DPI outputs.
/// - Preserves sub-pixel precision across boundaries.
/// - Allows smooth edge crossing into any adjacent output covering the target coordinate.
/// - On diagonal motion toward a shorter adjacent output, verifies the ray actually crosses
///   the shared bezel segment and lands smoothly at the interpolated crossing coordinate
///   (never teleporting to a top/bottom/left/right corner!).
/// Returns the output index containing the pointer after motion, or -1 if no outputs exist.
let movePointerLogicalQ16 (topo: CompositorTopology) (dxQ16: int64) (dyQ16: int64) : int =
    if topo.OutputCount = 0 then
        topo.PtrOutputIndex <- -1
        -1
    else
        let curIdx =
            if topo.PtrOutputIndex >= 0 && topo.Outputs.[topo.PtrOutputIndex].Enabled then topo.PtrOutputIndex
            elif topo.PrimaryIndex >= 0 && topo.Outputs.[topo.PrimaryIndex].Enabled then topo.PrimaryIndex
            else findFirstEnabledOutput topo
        if curIdx < 0 then -1
        else
            let startX = topo.PtrLogXQ16
            let startY = topo.PtrLogYQ16
            let targetX = startX + dxQ16
            let targetY = startY + dyQ16
            let lx = int (targetX >>> ScaleShift)
            let ly = int (targetY >>> ScaleShift)
            let hit = outputIndexAtLogical topo lx ly
            if hit >= 0 then
                topo.PtrLogXQ16 <- targetX
                topo.PtrLogYQ16 <- targetY
                if hit <> curIdx then topo.PtrCrossings <- topo.PtrCrossings + 1
                topo.PtrOutputIndex <- hit
                hit
            else
                // Try sliding along X only, then Y only, checking shared bezel segment for cross-output hops
                let curY = int (startY >>> ScaleShift)
                let curX = int (startX >>> ScaleShift)
                let hitX = outputIndexAtLogical topo lx curY
                let hitY = outputIndexAtLogical topo curX ly
                let mutable handled = false
                let mutable resultOut = curIdx

                if hitX >= 0 && hitX <> curIdx && dxQ16 <> 0L then
                    let dstO = topo.Outputs.[hitX]
                    let bezelXQ16 =
                        if dxQ16 < 0L then int64 (dstO.LogX + dstO.LogW) <<< ScaleShift
                        else int64 dstO.LogX <<< ScaleShift
                    let crossY = lerpQ16 startY targetY (bezelXQ16 - startX) dxQ16
                    let minY = int64 dstO.LogY <<< ScaleShift
                    let maxY = (int64 (dstO.LogY + dstO.LogH) <<< ScaleShift) - 1L
                    if crossY >= minY && crossY <= maxY then
                        topo.PtrLogXQ16 <- targetX
                        topo.PtrLogYQ16 <- crossY
                        topo.PtrCrossings <- topo.PtrCrossings + 1
                        clampPointerToOutput topo hitX
                        handled <- true
                        resultOut <- hitX

                if not handled && hitY >= 0 && hitY <> curIdx && dyQ16 <> 0L then
                    let dstO = topo.Outputs.[hitY]
                    let bezelYQ16 =
                        if dyQ16 < 0L then int64 (dstO.LogY + dstO.LogH) <<< ScaleShift
                        else int64 dstO.LogY <<< ScaleShift
                    let crossX = lerpQ16 startX targetX (bezelYQ16 - startY) dyQ16
                    let minX = int64 dstO.LogX <<< ScaleShift
                    let maxX = (int64 (dstO.LogX + dstO.LogW) <<< ScaleShift) - 1L
                    if crossX >= minX && crossX <= maxX then
                        topo.PtrLogXQ16 <- crossX
                        topo.PtrLogYQ16 <- targetY
                        topo.PtrCrossings <- topo.PtrCrossings + 1
                        clampPointerToOutput topo hitY
                        handled <- true
                        resultOut <- hitY

                if not handled then
                    if hitX = curIdx then
                        topo.PtrLogXQ16 <- targetX
                        topo.PtrLogYQ16 <- targetY
                        clampPointerToOutput topo curIdx
                        resultOut <- curIdx
                    elif hitY = curIdx then
                        topo.PtrLogXQ16 <- targetX
                        topo.PtrLogYQ16 <- targetY
                        clampPointerToOutput topo curIdx
                        resultOut <- curIdx
                    else
                        // Dead corner: clamp both axes to the current output
                        topo.PtrLogXQ16 <- targetX
                        topo.PtrLogYQ16 <- targetY
                        clampPointerToOutput topo curIdx
                        resultOut <- curIdx
                resultOut

/// Move pointer by a physical device-pixel delta (dPhysX, dPhysY) scaled inversely by
/// the current output's ScaleQ16 so pointer speed feels uniform across 2.0x and 1.0x displays!
let movePointerPhysDelta (topo: CompositorTopology) (dPhysX: int) (dPhysY: int) : int =
    let curIdx =
        if topo.PtrOutputIndex >= 0 && topo.Outputs.[topo.PtrOutputIndex].Enabled then topo.PtrOutputIndex
        elif topo.PrimaryIndex >= 0 && topo.Outputs.[topo.PrimaryIndex].Enabled then topo.PrimaryIndex
        else findFirstEnabledOutput topo
    if curIdx < 0 then -1
    else
        let scale = int64 (clampScaleQ16 topo.Outputs.[curIdx].ScaleQ16)
        // dLogQ16 = (dPhys << 32) / scaleQ16
        let dxQ16 = (int64 dPhysX <<< (ScaleShift * 2)) / scale
        let dyQ16 = (int64 dPhysY <<< (ScaleShift * 2)) / scale
        movePointerLogicalQ16 topo dxQ16 dyQ16

/// Current pointer coordinates in logical dp.
let pointerLogicalX (topo: CompositorTopology) : int = int (topo.PtrLogXQ16 >>> ScaleShift)
let pointerLogicalY (topo: CompositorTopology) : int = int (topo.PtrLogYQ16 >>> ScaleShift)

/// Current pointer coordinates in output-local physical pixels on its active output.
let pointerPhysX (topo: CompositorTopology) : int =
    let idx = topo.PtrOutputIndex
    if idx < 0 || not topo.Outputs.[idx].Enabled then 0
    else
        let o = topo.Outputs.[idx]
        let relQ16 = topo.PtrLogXQ16 - (int64 o.LogX <<< ScaleShift)
        clampInt (int ((relQ16 * int64 o.ScaleQ16) >>> (ScaleShift * 2))) 0 (effectivePhysWidth o - 1)

let pointerPhysY (topo: CompositorTopology) : int =
    let idx = topo.PtrOutputIndex
    if idx < 0 || not topo.Outputs.[idx].Enabled then 0
    else
        let o = topo.Outputs.[idx]
        let relQ16 = topo.PtrLogYQ16 - (int64 o.LogY <<< ScaleShift)
        clampInt (int ((relQ16 * int64 o.ScaleQ16) >>> (ScaleShift * 2))) 0 (effectivePhysHeight o - 1)

// ============================================================================
// Per-Output Topology & Dynamic Hotplug
// ============================================================================

/// Rightmost logical X edge across all currently enabled outputs (for auto-placing a new display).
let nextAutoLogX (topo: CompositorTopology) : int =
    let mutable right = 0
    for i = 0 to MaxOutputs - 1 do
        let o = topo.Outputs.[i]
        if o.Enabled then
            let r = o.LogX + o.LogW
            if r > right then right <- r
    right

/// Add (hotplug) an output to the topology.
/// Returns the output slot index [0..MaxOutputs-1] on success, or -1 on invalid params / duplicate ID / full.
let addOutput
    (topo: CompositorTopology)
    (outputId: int)
    (physX: int) (physY: int) (physW: int) (physH: int)
    (logX: int) (logY: int)
    (scaleQ16: int)
    (refreshMhz: int)
    (transform: int)
    (primary: bool) : int =
    if outputId <= 0 || physW <= 0 || physH <= 0 || refreshMhz <= 0 then -1
    elif scaleQ16 < ScaleMin || scaleQ16 > ScaleMax || not (isValidTransform transform) then -1
    elif findOutputIndex topo outputId >= 0 then -1
    else
        let slot = findFreeOutputSlot topo
        if slot < 0 then -1
        else
            let effW = if isRotated90 transform then physH else physW
            let effH = if isRotated90 transform then physW else physH
            let logW = computeLogicalExtent effW scaleQ16
            let logH = computeLogicalExtent effH scaleQ16
            let becomePrimary = primary || topo.PrimaryIndex < 0
            if becomePrimary && topo.PrimaryIndex >= 0 then
                let oldP = topo.Outputs.[topo.PrimaryIndex]
                topo.Outputs.[topo.PrimaryIndex] <- { oldP with Primary = false }
            topo.Outputs.[slot] <-
                { OutputId = outputId
                  Enabled = true
                  Primary = becomePrimary
                  PhysX = physX; PhysY = physY; PhysW = physW; PhysH = physH
                  LogX = logX; LogY = logY; LogW = logW; LogH = logH
                  ScaleQ16 = scaleQ16
                  RefreshMhz = refreshMhz
                  Transform = transform }
            topo.OutputCount <- topo.OutputCount + 1
            if becomePrimary then topo.PrimaryIndex <- slot
            topo.ConfigSerial <- topo.ConfigSerial + 1
            damageFullOutput topo slot
            // Initialize pointer onto the first connected output
            if topo.PtrOutputIndex < 0 then
                topo.PtrLogXQ16 <- int64 (logX + logW / 2) <<< ScaleShift
                topo.PtrLogYQ16 <- int64 (logY + logH / 2) <<< ScaleShift
                topo.PtrOutputIndex <- slot
            // Unpark any parked surfaces onto the newly attached output & refresh scale assignments
            for sid = 0 to MaxSurfaces - 1 do
                let s = topo.Surfaces.[sid]
                if s.Active then
                    if s.Parked then rescueSurfaceToOutput topo sid slot |> ignore
                    else refreshSurfaceScale topo sid
            slot

/// Hotplug-add an output automatically placed to the right of all existing outputs (LogY = 0).
let addOutputAuto
    (topo: CompositorTopology)
    (outputId: int)
    (physW: int) (physH: int)
    (scaleQ16: int)
    (refreshMhz: int)
    (transform: int)
    (primary: bool) : int =
    let lx = nextAutoLogX topo
    addOutput topo outputId 0 0 physW physH lx 0 scaleQ16 refreshMhz transform primary

/// Remove (unplug) an output with automatic primary failover and window rescue onto surviving outputs.
/// Returns the number of windows rescued, or -1 if outputId was not found.
let removeOutput (topo: CompositorTopology) (outputId: int) : int =
    let idx = findOutputIndex topo outputId
    if idx < 0 then -1
    else
        let wasPrimary = topo.Outputs.[idx].Primary
        topo.Outputs.[idx] <- emptyOutput
        topo.OutputCount <- topo.OutputCount - 1
        damageClearOutput topo idx
        // Elect surviving primary if needed
        let survivorIdx =
            if wasPrimary then
                let first = findFirstEnabledOutput topo
                if first >= 0 then
                    topo.Outputs.[first] <- { topo.Outputs.[first] with Primary = true }
                    topo.PrimaryIndex <- first
                    first
                else
                    topo.PrimaryIndex <- -1
                    -1
            else
                if topo.PrimaryIndex >= 0 && topo.Outputs.[topo.PrimaryIndex].Enabled then topo.PrimaryIndex
                else findFirstEnabledOutput topo
        topo.ConfigSerial <- topo.ConfigSerial + 1
        // Rescue pointer if it was on the removed output
        if topo.PtrOutputIndex = idx then
            if survivorIdx >= 0 then
                let so = topo.Outputs.[survivorIdx]
                topo.PtrLogXQ16 <- int64 (so.LogX + so.LogW / 2) <<< ScaleShift
                topo.PtrLogYQ16 <- int64 (so.LogY + so.LogH / 2) <<< ScaleShift
                topo.PtrOutputIndex <- survivorIdx
            else
                topo.PtrOutputIndex <- -1
        // Rescue every surface owned by the removed output (or now having zero overlap with any output)
        let mutable rescued = 0
        for sid = 0 to MaxSurfaces - 1 do
            let s = topo.Surfaces.[sid]
            if s.Active then
                if s.OwnerOutput = outputId then
                    if rescueSurfaceToOutput topo sid survivorIdx then
                        rescued <- rescued + 1
                else
                    // Check if surface still overlaps any surviving output
                    let mutable overlap = 0L
                    for oi = 0 to MaxOutputs - 1 do
                        let o = topo.Outputs.[oi]
                        if o.Enabled then
                            overlap <- overlap + rectOverlapArea s.LogX s.LogY s.LogW s.LogH o.LogX o.LogY o.LogW o.LogH
                    if overlap = 0L then
                        if rescueSurfaceToOutput topo sid survivorIdx then
                            rescued <- rescued + 1
                    else
                        refreshSurfaceScale topo sid
        if survivorIdx >= 0 then
            damageFullOutput topo survivorIdx
        rescued

/// Live scale change on an existing output: updates logical extents, rescues out-of-bounds surfaces,
/// renegotiates preferredScale on all surfaces on that output, and marks full output damage.
let setOutputScale (topo: CompositorTopology) (outputId: int) (newScaleQ16: int) : bool =
    let idx = findOutputIndex topo outputId
    if idx < 0 || newScaleQ16 < ScaleMin || newScaleQ16 > ScaleMax then false
    else
        let o = topo.Outputs.[idx]
        let effW = effectivePhysWidth o
        let effH = effectivePhysHeight o
        let newLogW = computeLogicalExtent effW newScaleQ16
        let newLogH = computeLogicalExtent effH newScaleQ16
        topo.Outputs.[idx] <- { o with ScaleQ16 = newScaleQ16; LogW = newLogW; LogH = newLogH }
        topo.ConfigSerial <- topo.ConfigSerial + 1
        if topo.PtrOutputIndex = idx then clampPointerToOutput topo idx
        for sid = 0 to MaxSurfaces - 1 do
            let s = topo.Surfaces.[sid]
            if s.Active then
                if s.OwnerOutput = outputId then
                    // Ensure window remains inside the resized logical desktop
                    let needClamp =
                        s.LogX < o.LogX || s.LogY < o.LogY ||
                        s.LogX + s.LogW > o.LogX + newLogW || s.LogY + s.LogH > o.LogY + newLogH
                    if needClamp then rescueSurfaceToOutput topo sid idx |> ignore
                    else refreshSurfaceScale topo sid
                else
                    refreshSurfaceScale topo sid
        damageFullOutput topo idx
        true

/// Live rotation/transform change on an existing output.
let setOutputTransform (topo: CompositorTopology) (outputId: int) (newTransform: int) : bool =
    let idx = findOutputIndex topo outputId
    if idx < 0 || not (isValidTransform newTransform) then false
    else
        let o = topo.Outputs.[idx]
        let effW = if isRotated90 newTransform then o.PhysH else o.PhysW
        let effH = if isRotated90 newTransform then o.PhysW else o.PhysH
        let newLogW = computeLogicalExtent effW o.ScaleQ16
        let newLogH = computeLogicalExtent effH o.ScaleQ16
        topo.Outputs.[idx] <- { o with Transform = newTransform; LogW = newLogW; LogH = newLogH }
        topo.ConfigSerial <- topo.ConfigSerial + 1
        if topo.PtrOutputIndex = idx then clampPointerToOutput topo idx
        for sid = 0 to MaxSurfaces - 1 do
            let s = topo.Surfaces.[sid]
            if s.Active && s.OwnerOutput = outputId then
                rescueSurfaceToOutput topo sid idx |> ignore
        damageFullOutput topo idx
        true

/// Reposition an existing output in logical desktop coordinates.
let setOutputPosition (topo: CompositorTopology) (outputId: int) (newLogX: int) (newLogY: int) : bool =
    let idx = findOutputIndex topo outputId
    if idx < 0 then false
    else
        let o = topo.Outputs.[idx]
        let dx = newLogX - o.LogX
        let dy = newLogY - o.LogY
        topo.Outputs.[idx] <- { o with LogX = newLogX; LogY = newLogY }
        topo.ConfigSerial <- topo.ConfigSerial + 1
        if topo.PtrOutputIndex = idx then
            topo.PtrLogXQ16 <- topo.PtrLogXQ16 + (int64 dx <<< ScaleShift)
            topo.PtrLogYQ16 <- topo.PtrLogYQ16 + (int64 dy <<< ScaleShift)
        for sid = 0 to MaxSurfaces - 1 do
            let s = topo.Surfaces.[sid]
            if s.Active && s.OwnerOutput = outputId then
                topo.Surfaces.[sid] <- { s with LogX = s.LogX + dx; LogY = s.LogY + dy }
        damageFullOutput topo idx
        true

/// Compute total logical bounding box across all enabled outputs.
let desktopBoundingBox (topo: CompositorTopology) : Rect =
    let mutable found = false
    let mutable minX = 0
    let mutable minY = 0
    let mutable maxX = 0
    let mutable maxY = 0
    for i = 0 to MaxOutputs - 1 do
        let o = topo.Outputs.[i]
        if o.Enabled then
            if not found then
                minX <- o.LogX; minY <- o.LogY
                maxX <- o.LogX + o.LogW; maxY <- o.LogY + o.LogH
                found <- true
            else
                if o.LogX < minX then minX <- o.LogX
                if o.LogY < minY then minY <- o.LogY
                if o.LogX + o.LogW > maxX then maxX <- o.LogX + o.LogW
                if o.LogY + o.LogH > maxY then maxY <- o.LogY + o.LogH
    if not found then { X = 0; Y = 0; W = 0; H = 0 }
    else { X = minX; Y = minY; W = maxX - minX; H = maxY - minY }

// ============================================================================
// Packed 64-bit CompositWire-Compatible Dispatch Entry
// ============================================================================

let private packPair (low: int) (high: int) : int64 =
    (int64 low &&& 0xFFFFFFFFL) ||| (int64 high <<< 32)

let dispatch (topo: CompositorTopology) (word: int64) : int64 =
    let arg = int word
    let op = int (word >>> 56) &&& 255
    match op with
    | WireVersion -> SurfaceScaleAbi
    | WireOutputCount -> int64 topo.OutputCount
    | WirePrimaryOutput ->
        if topo.PrimaryIndex >= 0 && topo.Outputs.[topo.PrimaryIndex].Enabled then
            int64 topo.Outputs.[topo.PrimaryIndex].OutputId
        else 0L
    | WireConfigSerial -> int64 topo.ConfigSerial
    | WirePreferredScale ->
        if arg >= 0 && arg < MaxSurfaces && topo.Surfaces.[arg].Active then
            int64 topo.Surfaces.[arg].PreferredScaleQ16
        else -1L
    | WireBufferFilter ->
        if arg >= 0 && arg < MaxSurfaces && topo.Surfaces.[arg].Active then
            int64 topo.Surfaces.[arg].FilterMode
        else -1L
    | WireLiveBuffers -> int64 (liveBufferCount topo)
    | WireMismatchCount -> int64 topo.Telemetry.TotalMismatches
    | WirePointerOutput ->
        if topo.PtrOutputIndex >= 0 && topo.Outputs.[topo.PtrOutputIndex].Enabled then
            int64 topo.Outputs.[topo.PtrOutputIndex].OutputId
        else 0L
    | WirePointerLogPos ->
        packPair (pointerLogicalX topo) (pointerLogicalY topo)
    | WireSurfaceOutput ->
        if arg >= 0 && arg < MaxSurfaces && topo.Surfaces.[arg].Active then
            int64 topo.Surfaces.[arg].OwnerOutput
        else -1L
    | _ -> -1L
