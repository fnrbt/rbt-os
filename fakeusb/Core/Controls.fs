/// UVC 1.5 section 4.2 controls: camera terminal, processing unit and
/// extension unit controls, with the GET_INFO/LEN/MIN/MAX/RES/DEF/CUR
/// semantics of real firmware (little-endian values of a fixed length;
/// unsupported requests stall with a request error code).
namespace FakeUsb

open System

module Uvc =
    // request codes
    let SET_CUR = 0x01
    let GET_CUR = 0x81
    let GET_MIN = 0x82
    let GET_MAX = 0x83
    let GET_RES = 0x84
    let GET_LEN = 0x85
    let GET_INFO = 0x86
    let GET_DEF = 0x87
    // GET_INFO bits
    let INFO_GET = 0x01
    let INFO_SET = 0x02
    let INFO_DISABLED_AUTO = 0x04
    let INFO_AUTOUPDATE = 0x08
    let INFO_ASYNC = 0x10
    // VC_REQUEST_ERROR_CODE_CONTROL values
    let ERR_NONE = 0
    let ERR_NOT_READY = 1
    let ERR_WRONG_STATE = 2
    let ERR_OUT_OF_RANGE = 4
    let ERR_INVALID_UNIT = 5
    let ERR_INVALID_CONTROL = 6
    let ERR_INVALID_REQUEST = 7
    let ERR_INVALID_VALUE = 8
    // CT selectors
    let CT_AE_MODE = 0x02
    let CT_AE_PRIORITY = 0x03
    let CT_EXPOSURE_ABS = 0x04
    let CT_PRIVACY = 0x11
    let CT_ROI = 0x14
    // PU selectors
    let PU_BRIGHTNESS = 0x02
    let PU_WB_TEMP = 0x0a
    let PU_WB_TEMP_AUTO = 0x0b

    /// bmControls bit -> (selector, length) for the camera terminal.
    let ctBits =
        [ 0, (0x01, 1); 1, (0x02, 1); 2, (0x03, 1); 3, (0x04, 4); 4, (0x05, 1); 5, (0x06, 2); 6, (0x07, 2)
          7, (0x09, 2); 8, (0x0a, 1); 9, (0x0b, 2); 10, (0x0c, 3); 11, (0x0d, 8); 12, (0x0e, 4); 13, (0x0f, 2)
          14, (0x10, 2); 17, (0x08, 1); 18, (0x11, 1); 19, (0x12, 1); 20, (0x13, 12); 21, (0x14, 10) ] |> Map.ofList

    /// bmControls bit -> (selector, length) for the processing unit.
    let puBits =
        [ 0, (0x02, 2); 1, (0x03, 2); 2, (0x06, 2); 3, (0x07, 2); 4, (0x08, 2); 5, (0x09, 2); 6, (0x0a, 2)
          7, (0x0c, 4); 8, (0x01, 2); 9, (0x04, 2); 10, (0x05, 1); 11, (0x10, 1); 12, (0x0b, 1); 13, (0x0d, 1)
          14, (0x0e, 2); 15, (0x0f, 2); 16, (0x11, 1); 17, (0x12, 1); 18, (0x13, 1) ] |> Map.ofList

    let ctName sel =
        match sel with
        | 0x01 -> "scanning-mode" | 0x02 -> "ae-mode" | 0x03 -> "ae-priority" | 0x04 -> "exposure-abs"
        | 0x05 -> "exposure-rel" | 0x06 -> "focus-abs" | 0x07 -> "focus-rel" | 0x08 -> "focus-auto"
        | 0x09 -> "iris-abs" | 0x0a -> "iris-rel" | 0x0b -> "zoom-abs" | 0x0c -> "zoom-rel"
        | 0x0d -> "pantilt-abs" | 0x0e -> "pantilt-rel" | 0x0f -> "roll-abs" | 0x10 -> "roll-rel"
        | 0x11 -> "privacy" | 0x12 -> "focus-simple" | 0x13 -> "window" | 0x14 -> "roi" | s -> "ct-" + string s

    let puName sel =
        match sel with
        | 0x01 -> "backlight" | 0x02 -> "brightness" | 0x03 -> "contrast" | 0x04 -> "gain"
        | 0x05 -> "power-line" | 0x06 -> "hue" | 0x07 -> "saturation" | 0x08 -> "sharpness"
        | 0x09 -> "gamma" | 0x0a -> "wb-temp" | 0x0b -> "wb-temp-auto" | 0x0c -> "wb-comp"
        | 0x0d -> "wb-comp-auto" | 0x0e -> "digital-mult" | 0x0f -> "digital-mult-limit"
        | 0x10 -> "hue-auto" | 0x11 -> "analog-std" | 0x12 -> "analog-lock" | 0x13 -> "contrast-auto"
        | s -> "pu-" + string s

    let le (len: int) (v: int64) = Array.init len (fun i -> byte ((v >>> (8 * i)) &&& 0xffL))
    let rd (b: byte[]) signed =
        let mutable v = 0L
        for i in b.Length - 1 .. -1 .. 0 do v <- (v <<< 8) ||| int64 b.[i]
        if signed && b.Length < 8 && b.Length > 0 && (b.[b.Length - 1] &&& 0x80uy) <> 0uy then
            v - (1L <<< (8 * b.Length))
        else v

/// Static description of one control.  Range values are raw little-endian
/// byte strings of `Len` bytes; None = the request is not supported (stall).
type CtrlSpec =
    { Entity: int; Selector: int; Name: string; Len: int; Info: int
      Min: byte[] option; Max: byte[] option; Res: byte[] option; Def: byte[] option
      /// signed scalar (range checks)
      Signed: bool
      /// scalar range-checked on SET_CUR (Min/Max/Res); false = opaque bytes
      Scalar: bool
      /// AE mode style: Res is a bitmap of allowed single-bit values
      Bitmap: bool }

module CtrlSpec =
    /// A scalar control (all of MIN/MAX/RES/DEF supported).
    let scalar ent sel name len signed info (mn: int64) (mx: int64) (res: int64) (df: int64) =
        { Entity = ent; Selector = sel; Name = name; Len = len; Info = info
          Min = Some(Uvc.le len mn); Max = Some(Uvc.le len mx); Res = Some(Uvc.le len res); Def = Some(Uvc.le len df)
          Signed = signed; Scalar = true; Bitmap = false }
    /// AE-mode style bitmap: RES = allowed modes, DEF = default, MIN/MAX stall.
    let bitmap ent sel name (allowed: int) (df: int) =
        { Entity = ent; Selector = sel; Name = name; Len = 1; Info = 0x03
          Min = None; Max = None; Res = Some [| byte allowed |]; Def = Some [| byte df |]
          Signed = false; Scalar = false; Bitmap = true }
    /// Opaque fixed-length bytes (extension units, compound controls).
    let opaque ent sel name len info (mn: byte[]) (mx: byte[]) (res: byte[]) (df: byte[]) =
        { Entity = ent; Selector = sel; Name = name; Len = len; Info = info
          Min = Some mn; Max = Some mx; Res = Some res; Def = Some df
          Signed = false; Scalar = false; Bitmap = false }

/// Live control: spec + current value.
type Control(spec: CtrlSpec) =
    let mutable cur = defaultArg spec.Def (Array.zeroCreate spec.Len) |> Array.copy
    member _.Spec = spec
    member _.Cur with get () = cur and set (v: byte[]) = cur <- Array.copy v
    member _.Value = Uvc.rd cur spec.Signed
    member _.Reset() = cur <- defaultArg spec.Def (Array.zeroCreate spec.Len) |> Array.copy
    /// Validate a SET_CUR payload: None = ok, Some err = request error code.
    member _.Check(v: byte[]) =
        if spec.Info &&& Uvc.INFO_SET = 0 then Some Uvc.ERR_INVALID_REQUEST
        elif v.Length <> spec.Len then Some Uvc.ERR_INVALID_REQUEST
        elif spec.Bitmap then
            let x = int v.[0]
            let allowed = match spec.Res with Some r -> int r.[0] | None -> 0xff
            if x = 0 || (x &&& (x - 1)) <> 0 || (x &&& allowed) = 0 then Some Uvc.ERR_INVALID_VALUE else None
        elif spec.Scalar then
            let x = Uvc.rd v spec.Signed
            let mn = spec.Min |> Option.map (fun b -> Uvc.rd b spec.Signed)
            let mx = spec.Max |> Option.map (fun b -> Uvc.rd b spec.Signed)
            let res = spec.Res |> Option.map (fun b -> Uvc.rd b false) |> Option.defaultValue 1L
            match mn, mx with
            | Some a, Some b when x < a || x > b -> Some Uvc.ERR_OUT_OF_RANGE
            | Some a, _ when res > 1L && (x - a) % res <> 0L -> Some Uvc.ERR_INVALID_VALUE
            | _ -> None
        else None
