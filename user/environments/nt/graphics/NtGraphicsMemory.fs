/// Native storage and window for the NT Direct3D 9 COM state.
/// The loader donates fresh, zeroed, stable native memory that aliases nothing else (scratch
/// included) and keeps it alive as long as the canonical root. It holds RegionBytes for D3d9Com,
/// SurfaceBytes for NtSurfaces' objects, then 4 * width * height bytes for one system memory surface.
/// Binding happens once and grants nothing: the render service enforces authority per operation.
module NtGraphicsMemory

[<Literal>]
let RegionBytes = 131072L

[<Literal>]
let SurfaceBytes = 4096L

// Zero boundRegion means unbound.
let mutable private boundRegion = 0L
let mutable private boundWindow = 0L
let mutable private boundWidth = 0L
let mutable private boundHeight = 0L

/// Returns 1 on success, or 0 with nothing changed.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_env_bind_d3d9")>]
let bind (region: int64) (bytes: int64) (hwnd: int64) (w: int64) (h: int64) : int64 =
    if boundRegion <> 0L
       || region <= 0L || (region &&& 7L) <> 0L
       || hwnd = 0L
       || w <= 0L || w > D3d9.MaxWidth
       || h <= 0L || h > D3d9.MaxHeight
       // The dimensions are bounded by now, so the size cannot overflow.
       || bytes < RegionBytes + SurfaceBytes + 4L * w * h
       || not (EnvironmentRuntime.renderReady ())
       // Must stay last: it succeeds once. It rejects overflow and overlap with the file frame or scratch.
       || not (EnvironmentRuntime.reserveGraphics region bytes) then
        0L
    else
        boundWindow <- hwnd
        boundWidth <- w
        boundHeight <- h
        boundRegion <- region
        1L

// Each is 0 before binding.
let address () : int64 = boundRegion

let window () : int64 = boundWindow

let width () : int64 = boundWidth

let height () : int64 = boundHeight
