// Native hardware regression probe for EnvGraphics; Oracle.fsx checks the pixels. Not part of any production image.
module GraphicsProbe

open EnvironmentRuntime
open EnvGraphics

/// Address of a pixel in one of the caller's three contiguous 32x16 frames.
let pixelAt (pixels: int64) (frame: int) (x: int) (y: int) : int64 =
    pixels + int64 (((frame * 16 + y) * 32 + x) * 4)

/// Drops coordinates outside the frame; the oracle then sees the unwritten pixel.
let store (pixels: int64) (frame: int) (x: int) (y: int) (argb: uint32) : unit =
    if x >= 0 && x < 32 && y >= 0 && y < 16 then
        ptrWrite32 (pixelAt pixels frame x y) (int argb)

let readFrame (t: Target) (pixels: int64) (frame: int) : bool =
    readPixels t 0 0 32 16 (fun x y argb -> store pixels frame x y argb)

/// Whether a rectangle is accepted, discarding its pixels.
let readable (t: Target) (x: int) (y: int) (width: int) (height: int) : bool =
    readPixels t x y width height (fun _ _ _ -> ())

/// Clip-space vertex at Z=0.5, W=1.
let corner (x: int) (y: int) (argb: uint32) : Vertex =
    { X = x; Y = y; Z = 0x3F000000; W = 0x3F800000; Argb = argb }

/// Visually clockwise: screen (0,0) red, (32,0) green, (0,16) blue.
let vertex (index: int) : Vertex =
    // -1082130432 is the bit pattern of -1.0f.
    if index = 0 then corner (-1082130432) 0x3F800000 0xFFFF0000u
    elif index = 1 then corner 0x3F800000 0x3F800000 0xFF00FF00u
    else corner (-1082130432) (-1082130432) 0xFF0000FFu

let exercise (t: Target) (pixels: int64) : int64 =
    if not (clear t 0x6A256CCBu) then -2L
    elif not (readFrame t pixels 0) then -3L
    elif not (drawCulled t 3 3 vertex) then -4L
    elif not (readFrame t pixels 1) then -5L
    // The third frame's first pixel holds the offset read until that frame is captured.
    elif not (readPixels t 4 2 1 1 (fun x y argb -> store pixels 2 x y argb)) then -6L
    elif ptrRead32 (pixelAt pixels 2 0 0) <> ptrRead32 (pixelAt pixels 1 4 2) then -7L
    elif readable t 31 0 2 1 then -8L
    elif readable t 0 15 1 2 then -9L
    elif readable t (-1) 0 1 1 then -10L
    elif present t then -11L
    elif not (clear t 0x913CE257u) then -12L
    elif not (drawCulled t 2 3 vertex) then -13L
    elif not (readFrame t pixels 2) then -14L
    else 0L

/// 0 on success, -1 when no target can be created, otherwise the failing step.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "graphics_probe")>]
let probe (pixels: int64) : int64 =
    match create 32 16 with
    | None -> -1L
    | Some t ->
        let status = exercise t pixels
        let destroyed = destroy t
        if status <> 0L then status
        elif not destroyed then -15L
        elif clear t 0xFFFFFFFFu then -16L
        elif readable t 0 0 1 1 then -17L
        else 0L
