module HvWayland

// ============================================================================
// Pure-F# Wayland core + xdg-shell wire-protocol server over RWL1 (port 5000).
//
// Spec basis:
//   - Wayland core protocol (wayland.xml): 32-bit LE framing
//     (obj_id:u32, (size << 16) | opcode:u32, 4B-padded strings & arrays).
//   - xdg-shell protocol (xdg-shell.xml, xdg_wm_base v2).
//   - Guest transport shim: user/linux-guest/rbt_wl_shim.c & rbt_vsock_proto.h.
//
// Design invariants:
//   - Zero module-level mutable state (all state lives in WaylandServer).
//   - Zero external/BCL dependencies beyond System.String(char[]) and arrays
//     so the module compiles identically under dotnet fsi --define:HOST_TEST
//     and rbtc --kernel.
//   - Fail-closed validation of message sizes, opcodes, object IDs, pool sizes,
//     buffer offsets/dimensions/strides (64-bit overflow-free arithmetic).
//   - Integrates with HvVsock.Rwl1Session; snapshots pixels on wl_surface.commit
//     into CommittedFrame records and queues outbound RWL1 WIRE event frames.
// ============================================================================

// ============================================================================
// Protocol constants
// ============================================================================

let WL_DISPLAY_ID = 1u

// Global registry names and advertised interface versions
let GLOBAL_COMPOSITOR = 1u
let GLOBAL_SHM = 2u
let GLOBAL_SUBCOMPOSITOR = 3u
let GLOBAL_XDG_WM_BASE = 4u
let GLOBAL_SEAT = 5u
let GLOBAL_OUTPUT = 6u
let GLOBAL_DATA_DEVICE_MANAGER = 7u
let GLOBAL_XDG_DECORATION_MANAGER = 8u

let VER_COMPOSITOR = 4u
let VER_SHM = 1u
let VER_SUBCOMPOSITOR = 1u
let VER_XDG_WM_BASE = 3u
let VER_SEAT = 5u
let VER_OUTPUT = 2u
let VER_DATA_DEVICE_MANAGER = 3u
let VER_XDG_DECORATION_MANAGER = 1u

// wl_display error codes
let WL_DISPLAY_ERR_INVALID_OBJECT = 0u
let WL_DISPLAY_ERR_INVALID_METHOD = 1u
let WL_DISPLAY_ERR_NO_MEMORY = 2u
let WL_DISPLAY_ERR_IMPLEMENTATION = 3u

// wl_display opcodes
let WL_DISPLAY_OP_SYNC = 0us
let WL_DISPLAY_OP_GET_REGISTRY = 1us
let WL_DISPLAY_EV_ERROR = 0us
let WL_DISPLAY_EV_DELETE_ID = 1us

// wl_registry opcodes
let WL_REGISTRY_OP_BIND = 0us
let WL_REGISTRY_EV_GLOBAL = 0us
let WL_REGISTRY_EV_GLOBAL_REMOVE = 1us

// wl_callback opcodes
let WL_CALLBACK_EV_DONE = 0us

// wl_compositor opcodes
let WL_COMPOSITOR_OP_CREATE_SURFACE = 0us
let WL_COMPOSITOR_OP_CREATE_REGION = 1us

// wl_region opcodes
let WL_REGION_OP_DESTROY = 0us
let WL_REGION_OP_ADD = 1us
let WL_REGION_OP_SUBTRACT = 2us

// wl_subcompositor opcodes
let WL_SUBCOMPOSITOR_OP_DESTROY = 0us
let WL_SUBCOMPOSITOR_OP_GET_SUBSURFACE = 1us

// wl_subsurface opcodes
let WL_SUBSURFACE_OP_DESTROY = 0us
let WL_SUBSURFACE_OP_SET_POSITION = 1us
let WL_SUBSURFACE_OP_PLACE_ABOVE = 2us
let WL_SUBSURFACE_OP_PLACE_BELOW = 3us
let WL_SUBSURFACE_OP_SET_SYNC = 4us
let WL_SUBSURFACE_OP_SET_DESYNC = 5us

// wl_shm formats and opcodes
let WL_SHM_FORMAT_ARGB8888 = 0u
let WL_SHM_FORMAT_XRGB8888 = 1u
let WL_SHM_OP_CREATE_POOL = 0us
let WL_SHM_EV_FORMAT = 0us

// wl_shm_pool opcodes
let WL_SHM_POOL_OP_CREATE_BUFFER = 0us
let WL_SHM_POOL_OP_DESTROY = 1us
let WL_SHM_POOL_OP_RESIZE = 2us

// wl_buffer opcodes
let WL_BUFFER_OP_DESTROY = 0us
let WL_BUFFER_EV_RELEASE = 0us

// wl_surface opcodes
let WL_SURFACE_OP_DESTROY = 0us
let WL_SURFACE_OP_ATTACH = 1us
let WL_SURFACE_OP_DAMAGE = 2us
let WL_SURFACE_OP_FRAME = 3us
let WL_SURFACE_OP_SET_OPAQUE_REGION = 4us
let WL_SURFACE_OP_SET_INPUT_REGION = 5us
let WL_SURFACE_OP_COMMIT = 6us
let WL_SURFACE_OP_SET_BUFFER_TRANSFORM = 7us
let WL_SURFACE_OP_SET_BUFFER_SCALE = 8us
let WL_SURFACE_OP_DAMAGE_BUFFER = 9us

// xdg_wm_base opcodes
let XDG_WM_BASE_OP_DESTROY = 0us
let XDG_WM_BASE_OP_CREATE_POSITIONER = 1us
let XDG_WM_BASE_OP_GET_XDG_SURFACE = 2us
let XDG_WM_BASE_OP_PONG = 3us
let XDG_WM_BASE_EV_PING = 0us

// xdg_positioner opcodes
let XDG_POSITIONER_OP_DESTROY = 0us
let XDG_POSITIONER_OP_SET_SIZE = 1us
let XDG_POSITIONER_OP_SET_ANCHOR_RECT = 2us
let XDG_POSITIONER_OP_SET_ANCHOR = 3us
let XDG_POSITIONER_OP_SET_GRAVITY = 4us
let XDG_POSITIONER_OP_SET_CONSTRAINT_ADJUSTMENT = 5us
let XDG_POSITIONER_OP_SET_OFFSET = 6us

// xdg_surface opcodes
let XDG_SURFACE_OP_DESTROY = 0us
let XDG_SURFACE_OP_GET_TOPLEVEL = 1us
let XDG_SURFACE_OP_GET_POPUP = 2us
let XDG_SURFACE_OP_SET_WINDOW_GEOMETRY = 3us
let XDG_SURFACE_OP_ACK_CONFIGURE = 4us
let XDG_SURFACE_EV_CONFIGURE = 0us

// xdg_popup opcodes & events (xdg-shell.xml v3)
let XDG_POPUP_OP_DESTROY = 0us
let XDG_POPUP_OP_GRAB = 1us
let XDG_POPUP_OP_REPOSITION = 2us
let XDG_POPUP_EV_CONFIGURE = 0us
let XDG_POPUP_EV_POPUP_DONE = 1us
let XDG_POPUP_EV_REPOSITIONED = 2us

// zxdg_decoration_manager_v1 & zxdg_toplevel_decoration_v1 opcodes & modes
let ZXDG_DECORATION_MANAGER_OP_DESTROY = 0us
let ZXDG_DECORATION_MANAGER_OP_GET_TOPLEVEL_DECORATION = 1us
let ZXDG_TOPLEVEL_DECORATION_OP_DESTROY = 0us
let ZXDG_TOPLEVEL_DECORATION_OP_SET_MODE = 1us
let ZXDG_TOPLEVEL_DECORATION_OP_UNSET_MODE = 2us
let ZXDG_TOPLEVEL_DECORATION_EV_CONFIGURE = 0us
let ZXDG_TOPLEVEL_DECORATION_MODE_CLIENT_SIDE = 1u
let ZXDG_TOPLEVEL_DECORATION_MODE_SERVER_SIDE = 2u

// xdg_toplevel opcodes & states
let XDG_TOPLEVEL_OP_DESTROY = 0us
let XDG_TOPLEVEL_OP_SET_PARENT = 1us
let XDG_TOPLEVEL_OP_SET_TITLE = 2us
let XDG_TOPLEVEL_OP_SET_APP_ID = 3us
let XDG_TOPLEVEL_OP_SHOW_WINDOW_MENU = 4us
let XDG_TOPLEVEL_OP_MOVE = 5us
let XDG_TOPLEVEL_OP_RESIZE = 6us
let XDG_TOPLEVEL_OP_SET_MIN_SIZE = 7us
let XDG_TOPLEVEL_OP_SET_MAX_SIZE = 8us
let XDG_TOPLEVEL_OP_SET_MAXIMIZED = 9us
let XDG_TOPLEVEL_OP_UNSET_MAXIMIZED = 10us
let XDG_TOPLEVEL_OP_SET_FULLSCREEN = 11us
let XDG_TOPLEVEL_OP_UNSET_FULLSCREEN = 12us
let XDG_TOPLEVEL_OP_SET_MINIMIZED = 13us
let XDG_TOPLEVEL_EV_CONFIGURE = 0us
let XDG_TOPLEVEL_EV_CLOSE = 1us
let XDG_TOPLEVEL_STATE_ACTIVATED = 4u

// wl_output opcodes & flags
let WL_OUTPUT_EV_GEOMETRY = 0us
let WL_OUTPUT_EV_MODE = 1us
let WL_OUTPUT_EV_DONE = 2us
let WL_OUTPUT_EV_SCALE = 3us
let WL_OUTPUT_MODE_CURRENT = 1u
let WL_OUTPUT_MODE_PREFERRED = 2u
let DEFAULT_OUTPUT_WIDTH = 1280
let DEFAULT_OUTPUT_HEIGHT = 800
let DEFAULT_OUTPUT_REFRESH_MHZ = 60000

// wl_seat capabilities & opcodes
let WL_SEAT_CAP_POINTER = 1u
let WL_SEAT_CAP_KEYBOARD = 2u
let WL_SEAT_OP_GET_POINTER = 0us
let WL_SEAT_OP_GET_KEYBOARD = 1us
let WL_SEAT_OP_RELEASE = 3us
let WL_SEAT_EV_CAPABILITIES = 0us
let WL_SEAT_EV_NAME = 1us

// wl_pointer opcodes
let WL_POINTER_OP_SET_CURSOR = 0us
let WL_POINTER_OP_RELEASE = 1us
let WL_POINTER_EV_ENTER = 0us
let WL_POINTER_EV_LEAVE = 1us
let WL_POINTER_EV_MOTION = 2us
let WL_POINTER_EV_BUTTON = 3us
let WL_POINTER_EV_AXIS = 4us
let WL_POINTER_EV_FRAME = 5us

// wl_keyboard opcodes
let WL_KEYBOARD_OP_RELEASE = 0us
let WL_KEYBOARD_EV_ENTER = 1us
let WL_KEYBOARD_EV_LEAVE = 2us
let WL_KEYBOARD_EV_KEY = 3us
let WL_KEYBOARD_EV_MODIFIERS = 4us
let WL_KEYBOARD_EV_REPEAT_INFO = 5us

// Resource limits (fail-closed)
let MAX_DIMENSION = 4096
let MAX_POOL_BYTES = 67108864 // 64 MiB
let MAX_SURFACES = 64
let MAX_POSITIONERS = 64
let MAX_POPUPS = 64
let MAX_POOLS = 64
let MAX_BUFFERS = 256
let MAX_OBJECTS = 1024
let MAX_MESSAGE_BYTES = 65536
let MAX_WIRE_BUF_BYTES = 1048576
let MAX_OUT_FRAMES = 512
let MAX_COMMITTED_FRAMES = 64
let MAX_PENDING_FRAME_CBS = 16
let MAX_STRING_BYTES = 4096

// ============================================================================
// Pure LE / UTF-8 / Wayland wire helpers
// ============================================================================

let private readU32Le (buf: byte[]) (off: int) : uint32 =
    let b0 = uint32 (int buf.[off] &&& 0xFF)
    let b1 = uint32 (int buf.[off + 1] &&& 0xFF)
    let b2 = uint32 (int buf.[off + 2] &&& 0xFF)
    let b3 = uint32 (int buf.[off + 3] &&& 0xFF)
    b0 ||| (b1 <<< 8) ||| (b2 <<< 16) ||| (b3 <<< 24)

let private readI32Le (buf: byte[]) (off: int) : int =
    int (readU32Le buf off)

let private writeU32Le (dst: byte[]) (off: int) (v: uint32) : unit =
    dst.[off] <- byte (v &&& 0xFFu)
    dst.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    dst.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    dst.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private writeI32Le (dst: byte[]) (off: int) (v: int) : unit =
    writeU32Le dst off (uint32 v)

let private copyBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
    let mutable i = 0
    while i < len do
        dst.[dstOff + i] <- src.[srcOff + i]
        i <- i + 1

let private align4 (n: int) : int =
    (n + 3) &&& ~~~3

let private writeHeader (dst: byte[]) (objId: uint32) (size: int) (opcode: uint16) : unit =
    let sizeAndOp = ((uint32 size) <<< 16) ||| (uint32 opcode)
    writeU32Le dst 0 objId
    writeU32Le dst 4 sizeAndOp

let utf8Encode (s: string) : byte[] =
    let n = s.Length
    let tmp = Array.zeroCreate<byte> (n * 4)
    let mutable len = 0
    let mutable i = 0
    while i < n do
        let c = int s.[i]
        let cp =
            if c >= 0xD800 && c <= 0xDBFF && i + 1 < n then
                let lo = int s.[i + 1]
                if lo >= 0xDC00 && lo <= 0xDFFF then
                    i <- i + 1
                    0x10000 + ((c - 0xD800) <<< 10) + (lo - 0xDC00)
                else
                    0xFFFD
            elif c >= 0xDC00 && c <= 0xDFFF then
                0xFFFD
            else
                c
        if cp <= 0x7F then
            tmp.[len] <- byte cp
            len <- len + 1
        elif cp <= 0x7FF then
            tmp.[len] <- byte (0xC0 ||| (cp >>> 6))
            tmp.[len + 1] <- byte (0x80 ||| (cp &&& 0x3F))
            len <- len + 2
        elif cp <= 0xFFFF then
            tmp.[len] <- byte (0xE0 ||| (cp >>> 12))
            tmp.[len + 1] <- byte (0x80 ||| ((cp >>> 6) &&& 0x3F))
            tmp.[len + 2] <- byte (0x80 ||| (cp &&& 0x3F))
            len <- len + 3
        else
            tmp.[len] <- byte (0xF0 ||| (cp >>> 18))
            tmp.[len + 1] <- byte (0x80 ||| ((cp >>> 12) &&& 0x3F))
            tmp.[len + 2] <- byte (0x80 ||| ((cp >>> 6) &&& 0x3F))
            tmp.[len + 3] <- byte (0x80 ||| (cp &&& 0x3F))
            len <- len + 4
        i <- i + 1
    if len = tmp.Length then tmp else Array.sub tmp 0 len

let utf8Decode (buf: byte[]) (off: int) (len: int) : Result<string, string> =
    if off < 0 || len < 0 || off > buf.Length || len > buf.Length - off then
        Error "utf8_out_of_bounds"
    else
        let chars = Array.zeroCreate<char> len
        let mutable clen = 0
        let mutable i = 0
        let mutable err = ""
        while err.Length = 0 && i < len do
            let b0 = int buf.[off + i] &&& 0xFF
            if b0 = 0 then
                err <- "utf8_embedded_nul"
            elif b0 < 0x80 then
                chars.[clen] <- char b0
                clen <- clen + 1
                i <- i + 1
            elif b0 >= 0xC2 && b0 <= 0xDF then
                if i + 1 >= len then
                    err <- "utf8_truncated"
                else
                    let b1 = int buf.[off + i + 1] &&& 0xFF
                    if (b1 &&& 0xC0) <> 0x80 then
                        err <- "utf8_bad_cont"
                    else
                        let cp = ((b0 &&& 0x1F) <<< 6) ||| (b1 &&& 0x3F)
                        chars.[clen] <- char cp
                        clen <- clen + 1
                        i <- i + 2
            elif b0 >= 0xE0 && b0 <= 0xEF then
                if i + 2 >= len then
                    err <- "utf8_truncated"
                else
                    let b1 = int buf.[off + i + 1] &&& 0xFF
                    let b2 = int buf.[off + i + 2] &&& 0xFF
                    if (b1 &&& 0xC0) <> 0x80 || (b2 &&& 0xC0) <> 0x80 then
                        err <- "utf8_bad_cont"
                    else
                        let cp = ((b0 &&& 0x0F) <<< 12) ||| ((b1 &&& 0x3F) <<< 6) ||| (b2 &&& 0x3F)
                        if cp < 0x800 || (cp >= 0xD800 && cp <= 0xDFFF) then
                            err <- "utf8_invalid_cp"
                        else
                            chars.[clen] <- char cp
                            clen <- clen + 1
                            i <- i + 3
            elif b0 >= 0xF0 && b0 <= 0xF4 then
                if i + 3 >= len then
                    err <- "utf8_truncated"
                else
                    let b1 = int buf.[off + i + 1] &&& 0xFF
                    let b2 = int buf.[off + i + 2] &&& 0xFF
                    let b3 = int buf.[off + i + 3] &&& 0xFF
                    if (b1 &&& 0xC0) <> 0x80 || (b2 &&& 0xC0) <> 0x80 || (b3 &&& 0xC0) <> 0x80 then
                        err <- "utf8_bad_cont"
                    else
                        let cp =
                            ((b0 &&& 0x07) <<< 18)
                            ||| ((b1 &&& 0x3F) <<< 12)
                            ||| ((b2 &&& 0x3F) <<< 6)
                            ||| (b3 &&& 0x3F)
                        if cp < 0x10000 || cp > 0x10FFFF then
                            err <- "utf8_invalid_cp"
                        else
                            let v = cp - 0x10000
                            chars.[clen] <- char (0xD800 + (v >>> 10))
                            chars.[clen + 1] <- char (0xDC00 + (v &&& 0x3FF))
                            clen <- clen + 2
                            i <- i + 4
            else
                err <- "utf8_bad_lead"
        if err.Length > 0 then Error err
        else Ok (System.String(if clen = chars.Length then chars else Array.sub chars 0 clen))

let private wlStringWireSize (bytesLen: int) : int =
    4 + align4 (bytesLen + 1)

let private writeWlStringBytes (utf8: byte[]) (dst: byte[]) (off: int) : int =
    let strLen = utf8.Length + 1
    writeU32Le dst off (uint32 strLen)
    if utf8.Length > 0 then
        copyBytes utf8 0 dst (off + 4) utf8.Length
    dst.[off + 4 + utf8.Length] <- 0uy
    let padded = align4 strLen
    let mutable p = strLen
    while p < padded do
        dst.[off + 4 + p] <- 0uy
        p <- p + 1
    off + 4 + padded

let private readWlString (msg: byte[]) (off: int) (msgEnd: int) : Result<struct (string * int), string> =
    if msgEnd - off < 4 then
        Error "wl_string_truncated_len"
    else
        let rawLen = readU32Le msg off
        if rawLen = 0u then
            Ok (struct ("", off + 4))
        elif rawLen > uint32 MAX_STRING_BYTES then
            Error "wl_string_too_long"
        else
            let slen = int rawLen
            let padded = align4 slen
            let rem = msgEnd - (off + 4)
            if padded > rem then
                Error "wl_string_truncated_data"
            elif msg.[off + 4 + slen - 1] <> 0uy then
                Error "wl_string_missing_nul"
            else
                match utf8Decode msg (off + 4) (slen - 1) with
                | Error e -> Error e
                | Ok s -> Ok (struct (s, off + 4 + padded))

let toWlFixed (pixels: int) : int =
    pixels <<< 8

// ============================================================================
// Public Wayland wire event encoders
// ============================================================================

let encodeDisplayError (objId: uint32) (code: uint32) (message: string) : byte[] =
    let msgBytes = utf8Encode message
    let size = 16 + wlStringWireSize msgBytes.Length
    let out = Array.zeroCreate<byte> size
    writeHeader out WL_DISPLAY_ID size WL_DISPLAY_EV_ERROR
    writeU32Le out 8 objId
    writeU32Le out 12 code
    writeWlStringBytes msgBytes out 16 |> ignore
    out

let encodeDisplayDeleteId (id: uint32) : byte[] =
    let out = Array.zeroCreate<byte> 12
    writeHeader out WL_DISPLAY_ID 12 WL_DISPLAY_EV_DELETE_ID
    writeU32Le out 8 id
    out

let encodeRegistryGlobal (registryId: uint32) (name: uint32) (iface: string) (version: uint32) : byte[] =
    let ifaceBytes = utf8Encode iface
    let size = 12 + wlStringWireSize ifaceBytes.Length + 4
    let out = Array.zeroCreate<byte> size
    writeHeader out registryId size WL_REGISTRY_EV_GLOBAL
    writeU32Le out 8 name
    let next = writeWlStringBytes ifaceBytes out 12
    writeU32Le out next version
    out

let encodeCallbackDone (callbackId: uint32) (callbackData: uint32) : byte[] =
    let out = Array.zeroCreate<byte> 12
    writeHeader out callbackId 12 WL_CALLBACK_EV_DONE
    writeU32Le out 8 callbackData
    out

let encodeShmFormat (shmId: uint32) (format: uint32) : byte[] =
    let out = Array.zeroCreate<byte> 12
    writeHeader out shmId 12 WL_SHM_EV_FORMAT
    writeU32Le out 8 format
    out

let encodeBufferRelease (bufferId: uint32) : byte[] =
    let out = Array.zeroCreate<byte> 8
    writeHeader out bufferId 8 WL_BUFFER_EV_RELEASE
    out

let encodeXdgWmBasePing (wmBaseId: uint32) (serial: uint32) : byte[] =
    let out = Array.zeroCreate<byte> 12
    writeHeader out wmBaseId 12 XDG_WM_BASE_EV_PING
    writeU32Le out 8 serial
    out

let encodeXdgSurfaceConfigure (xdgSurfaceId: uint32) (serial: uint32) : byte[] =
    let out = Array.zeroCreate<byte> 12
    writeHeader out xdgSurfaceId 12 XDG_SURFACE_EV_CONFIGURE
    writeU32Le out 8 serial
    out

let encodeXdgToplevelConfigure (toplevelId: uint32) (width: int) (height: int) (states: uint32[]) : byte[] =
    let arrBytes = states.Length * 4
    let size = 20 + arrBytes
    let out = Array.zeroCreate<byte> size
    writeHeader out toplevelId size XDG_TOPLEVEL_EV_CONFIGURE
    writeI32Le out 8 width
    writeI32Le out 12 height
    writeU32Le out 16 (uint32 arrBytes)
    let mutable i = 0
    while i < states.Length do
        writeU32Le out (20 + i * 4) states.[i]
        i <- i + 1
    out

let encodeXdgToplevelClose (toplevelId: uint32) : byte[] =
    let out = Array.zeroCreate<byte> 8
    writeHeader out toplevelId 8 XDG_TOPLEVEL_EV_CLOSE
    out

let encodeXdgPopupConfigure (popupId: uint32) (x: int) (y: int) (width: int) (height: int) : byte[] =
    let out = Array.zeroCreate<byte> 24
    writeHeader out popupId 24 XDG_POPUP_EV_CONFIGURE
    writeI32Le out 8 x
    writeI32Le out 12 y
    writeI32Le out 16 width
    writeI32Le out 20 height
    out

let encodeXdgPopupDone (popupId: uint32) : byte[] =
    let out = Array.zeroCreate<byte> 8
    writeHeader out popupId 8 XDG_POPUP_EV_POPUP_DONE
    out

let encodeXdgPopupRepositioned (popupId: uint32) (token: uint32) : byte[] =
    let out = Array.zeroCreate<byte> 12
    writeHeader out popupId 12 XDG_POPUP_EV_REPOSITIONED
    writeU32Le out 8 token
    out

let encodeXdgToplevelDecorationConfigure (decorationId: uint32) (mode: uint32) : byte[] =
    let out = Array.zeroCreate<byte> 12
    writeHeader out decorationId 12 ZXDG_TOPLEVEL_DECORATION_EV_CONFIGURE
    writeU32Le out 8 mode
    out

let encodeOutputGeometry
    (outputId: uint32)
    (x: int)
    (y: int)
    (physW: int)
    (physH: int)
    (subpixel: int)
    (make: string)
    (model: string)
    (transform: int)
    : byte[] =
    let makeBytes = utf8Encode make
    let modelBytes = utf8Encode model
    let size = 28 + wlStringWireSize makeBytes.Length + wlStringWireSize modelBytes.Length + 4
    let out = Array.zeroCreate<byte> size
    writeHeader out outputId size WL_OUTPUT_EV_GEOMETRY
    writeI32Le out 8 x
    writeI32Le out 12 y
    writeI32Le out 16 physW
    writeI32Le out 20 physH
    writeI32Le out 24 subpixel
    let p1 = writeWlStringBytes makeBytes out 28
    let p2 = writeWlStringBytes modelBytes out p1
    writeI32Le out p2 transform
    out

let encodeOutputMode (outputId: uint32) (flags: uint32) (width: int) (height: int) (refreshMhz: int) : byte[] =
    let out = Array.zeroCreate<byte> 24
    writeHeader out outputId 24 WL_OUTPUT_EV_MODE
    writeU32Le out 8 flags
    writeI32Le out 12 width
    writeI32Le out 16 height
    writeI32Le out 20 refreshMhz
    out

let encodeOutputDone (outputId: uint32) : byte[] =
    let out = Array.zeroCreate<byte> 8
    writeHeader out outputId 8 WL_OUTPUT_EV_DONE
    out

let encodeOutputScale (outputId: uint32) (factor: int) : byte[] =
    let out = Array.zeroCreate<byte> 12
    writeHeader out outputId 12 WL_OUTPUT_EV_SCALE
    writeI32Le out 8 factor
    out

let encodeSeatCapabilities (seatId: uint32) (caps: uint32) : byte[] =
    let out = Array.zeroCreate<byte> 12
    writeHeader out seatId 12 WL_SEAT_EV_CAPABILITIES
    writeU32Le out 8 caps
    out

let encodeSeatName (seatId: uint32) (name: string) : byte[] =
    let nameBytes = utf8Encode name
    let size = 8 + wlStringWireSize nameBytes.Length
    let out = Array.zeroCreate<byte> size
    writeHeader out seatId size WL_SEAT_EV_NAME
    writeWlStringBytes nameBytes out 8 |> ignore
    out

// wl_pointer event encoders
let encodePointerEnter
    (pointerId: uint32)
    (serial: uint32)
    (surfaceId: uint32)
    (surfaceXFixed: int)
    (surfaceYFixed: int)
    : byte[] =
    let out = Array.zeroCreate<byte> 24
    writeHeader out pointerId 24 WL_POINTER_EV_ENTER
    writeU32Le out 8 serial
    writeU32Le out 12 surfaceId
    writeI32Le out 16 surfaceXFixed
    writeI32Le out 20 surfaceYFixed
    out

let encodePointerLeave (pointerId: uint32) (serial: uint32) (surfaceId: uint32) : byte[] =
    let out = Array.zeroCreate<byte> 16
    writeHeader out pointerId 16 WL_POINTER_EV_LEAVE
    writeU32Le out 8 serial
    writeU32Le out 12 surfaceId
    out

let encodePointerMotion (pointerId: uint32) (timeMs: uint32) (surfaceXFixed: int) (surfaceYFixed: int) : byte[] =
    let out = Array.zeroCreate<byte> 20
    writeHeader out pointerId 20 WL_POINTER_EV_MOTION
    writeU32Le out 8 timeMs
    writeI32Le out 12 surfaceXFixed
    writeI32Le out 16 surfaceYFixed
    out

let encodePointerButton
    (pointerId: uint32)
    (serial: uint32)
    (timeMs: uint32)
    (button: uint32)
    (state: uint32)
    : byte[] =
    let out = Array.zeroCreate<byte> 24
    writeHeader out pointerId 24 WL_POINTER_EV_BUTTON
    writeU32Le out 8 serial
    writeU32Le out 12 timeMs
    writeU32Le out 16 button
    writeU32Le out 20 state
    out

let encodePointerAxis (pointerId: uint32) (timeMs: uint32) (axis: uint32) (valueFixed: int) : byte[] =
    let out = Array.zeroCreate<byte> 20
    writeHeader out pointerId 20 WL_POINTER_EV_AXIS
    writeU32Le out 8 timeMs
    writeU32Le out 12 axis
    writeI32Le out 16 valueFixed
    out

let encodePointerFrame (pointerId: uint32) : byte[] =
    let out = Array.zeroCreate<byte> 8
    writeHeader out pointerId 8 WL_POINTER_EV_FRAME
    out

// wl_keyboard event encoders
let encodeKeyboardEnter (keyboardId: uint32) (serial: uint32) (surfaceId: uint32) (keys: uint32[]) : byte[] =
    let arrBytes = keys.Length * 4
    let size = 20 + arrBytes
    let out = Array.zeroCreate<byte> size
    writeHeader out keyboardId size WL_KEYBOARD_EV_ENTER
    writeU32Le out 8 serial
    writeU32Le out 12 surfaceId
    writeU32Le out 16 (uint32 arrBytes)
    let mutable i = 0
    while i < keys.Length do
        writeU32Le out (20 + i * 4) keys.[i]
        i <- i + 1
    out

let encodeKeyboardLeave (keyboardId: uint32) (serial: uint32) (surfaceId: uint32) : byte[] =
    let out = Array.zeroCreate<byte> 16
    writeHeader out keyboardId 16 WL_KEYBOARD_EV_LEAVE
    writeU32Le out 8 serial
    writeU32Le out 12 surfaceId
    out

let encodeKeyboardKey
    (keyboardId: uint32)
    (serial: uint32)
    (timeMs: uint32)
    (key: uint32)
    (state: uint32)
    : byte[] =
    let out = Array.zeroCreate<byte> 24
    writeHeader out keyboardId 24 WL_KEYBOARD_EV_KEY
    writeU32Le out 8 serial
    writeU32Le out 12 timeMs
    writeU32Le out 16 key
    writeU32Le out 20 state
    out

let encodeKeyboardModifiers
    (keyboardId: uint32)
    (serial: uint32)
    (modsDepressed: uint32)
    (modsLatched: uint32)
    (modsLocked: uint32)
    (group: uint32)
    : byte[] =
    let out = Array.zeroCreate<byte> 28
    writeHeader out keyboardId 28 WL_KEYBOARD_EV_MODIFIERS
    writeU32Le out 8 serial
    writeU32Le out 12 modsDepressed
    writeU32Le out 16 modsLatched
    writeU32Le out 20 modsLocked
    writeU32Le out 24 group
    out

let encodeKeyboardRepeatInfo (keyboardId: uint32) (rate: int) (delay: int) : byte[] =
    let out = Array.zeroCreate<byte> 16
    writeHeader out keyboardId 16 WL_KEYBOARD_EV_REPEAT_INFO
    writeI32Le out 8 rate
    writeI32Le out 12 delay
    out

// ============================================================================
// Server state types
// ============================================================================

type CommittedFrame =
    { SurfaceId: uint32
      Width: int
      Height: int
      Stride: int
      Format: uint32
      Title: string
      AppId: string
      Pixels: byte[]
      Offset: int }

type ObjKind =
    | ObjNone
    | ObjDisplay
    | ObjRegistry
    | ObjCallback
    | ObjCompositor
    | ObjRegion
    | ObjSubcompositor
    | ObjSubsurface
    | ObjShm
    | ObjShmPool
    | ObjBuffer
    | ObjSurface
    | ObjXdgWmBase
    | ObjXdgPositioner
    | ObjXdgSurface
    | ObjXdgToplevel
    | ObjXdgPopup
    | ObjXdgDecorationManager
    | ObjXdgToplevelDecoration
    | ObjOutput
    | ObjSeat
    | ObjPointer
    | ObjKeyboard
    | ObjDataDeviceManager
    | ObjDataDevice
    | ObjDataSource

type ObjEntry =
    { mutable InUse: bool
      mutable Id: uint32
      mutable Kind: ObjKind
      mutable Version: uint32 }

type PoolLink =
    { mutable InUse: bool
      mutable PoolId: uint32
      mutable DeclaredSize: uint32
      mutable ShmSize: uint32
      mutable HasCreatePool: bool
      mutable HasShmCreate: bool }

type BufferEntry =
    { mutable InUse: bool
      mutable BufferId: uint32
      mutable PoolId: uint32
      mutable Offset: int
      mutable Width: int
      mutable Height: int
      mutable Stride: int
      mutable Format: uint32 }

type SurfaceEntry =
    { mutable InUse: bool
      mutable SurfaceId: uint32
      mutable HasPendingBuffer: bool
      mutable PendingBufferId: uint32
      mutable BufferScale: int
      mutable HasCommittedBuffer: bool
      mutable EmptyCommitConfigured: bool
      mutable XdgSurfaceId: uint32
      mutable ToplevelId: uint32
      mutable PopupId: uint32
      mutable GeoX: int
      mutable GeoY: int
      mutable GeoW: int
      mutable GeoH: int
      mutable LastConfigureSerial: uint32
      mutable LastAckedSerial: uint32
      mutable Title: string
      mutable AppId: string
      mutable MinW: int
      mutable MinH: int
      mutable MaxW: int
      mutable MaxH: int
      PendingFrameCbs: uint32[]
      mutable PendingFrameCbCount: int }

type PositionerEntry =
    { mutable InUse: bool
      mutable PositionerId: uint32
      mutable SizeW: int
      mutable SizeH: int
      mutable AnchorX: int
      mutable AnchorY: int
      mutable AnchorW: int
      mutable AnchorH: int
      mutable Anchor: uint32
      mutable Gravity: uint32
      mutable ConstraintAdj: uint32
      mutable OffsetX: int
      mutable OffsetY: int }

type PopupEntry =
    { mutable InUse: bool
      mutable PopupId: uint32
      mutable XdgSurfaceId: uint32
      mutable ParentXdgSurfaceId: uint32
      mutable X: int
      mutable Y: int
      mutable Width: int
      mutable Height: int
      mutable Grabbed: bool
      mutable GrabSeatId: uint32
      mutable GrabSerial: uint32 }

type WaylandServer =
    { Rwl1: HvVsock.Rwl1Session
      Objects: ObjEntry[]
      mutable ObjectCount: int
      Pools: PoolLink[]
      Buffers: BufferEntry[]
      Surfaces: SurfaceEntry[]
      mutable SurfaceCount: int
      Positioners: PositionerEntry[]
      Popups: PopupEntry[]
      mutable WireBuf: byte[]
      mutable WireLen: int
      OutFrames: byte[] option[]
      mutable OutHead: int
      mutable OutTail: int
      mutable OutCount: int
      Committed: CommittedFrame option[]
      mutable CommittedHead: int
      mutable CommittedTail: int
      mutable CommittedCount: int
      mutable NextSerial: uint32
      mutable TimestampMs: uint32
      mutable LastPongSerial: uint32
      mutable DefaultWidth: int
      mutable DefaultHeight: int
      mutable ErrorCount: int
      mutable LastError: string option }

let private initSurface () : SurfaceEntry =
    { InUse = false
      SurfaceId = 0u
      HasPendingBuffer = false
      PendingBufferId = 0u
      BufferScale = 1
      HasCommittedBuffer = false
      EmptyCommitConfigured = false
      XdgSurfaceId = 0u
      ToplevelId = 0u
      PopupId = 0u
      GeoX = 0
      GeoY = 0
      GeoW = 0
      GeoH = 0
      LastConfigureSerial = 0u
      LastAckedSerial = 0u
      Title = ""
      AppId = ""
      MinW = 0
      MinH = 0
      MaxW = 0
      MaxH = 0
      PendingFrameCbs = Array.zeroCreate<uint32> MAX_PENDING_FRAME_CBS
      PendingFrameCbCount = 0 }

let createServer (rwl1: HvVsock.Rwl1Session) : WaylandServer =
    let objects = Array.zeroCreate<ObjEntry> MAX_OBJECTS
    let mutable i = 0
    while i < MAX_OBJECTS do
        objects.[i] <- { InUse = false; Id = 0u; Kind = ObjNone; Version = 0u }
        i <- i + 1
    objects.[0].InUse <- true
    objects.[0].Id <- WL_DISPLAY_ID
    objects.[0].Kind <- ObjDisplay
    objects.[0].Version <- 1u

    let pools = Array.zeroCreate<PoolLink> MAX_POOLS
    let mutable p = 0
    while p < MAX_POOLS do
        pools.[p] <-
            { InUse = false
              PoolId = 0u
              DeclaredSize = 0u
              ShmSize = 0u
              HasCreatePool = false
              HasShmCreate = false }
        p <- p + 1

    let buffers = Array.zeroCreate<BufferEntry> MAX_BUFFERS
    let mutable b = 0
    while b < MAX_BUFFERS do
        buffers.[b] <-
            { InUse = false
              BufferId = 0u
              PoolId = 0u
              Offset = 0
              Width = 0
              Height = 0
              Stride = 0
              Format = 0u }
        b <- b + 1

    let surfaces = Array.zeroCreate<SurfaceEntry> MAX_SURFACES
    let mutable s = 0
    while s < MAX_SURFACES do
        surfaces.[s] <- initSurface ()
        s <- s + 1

    let positioners = Array.zeroCreate<PositionerEntry> MAX_POSITIONERS
    let mutable pos = 0
    while pos < MAX_POSITIONERS do
        positioners.[pos] <-
            { InUse = false
              PositionerId = 0u
              SizeW = 0
              SizeH = 0
              AnchorX = 0
              AnchorY = 0
              AnchorW = 0
              AnchorH = 0
              Anchor = 0u
              Gravity = 0u
              ConstraintAdj = 0u
              OffsetX = 0
              OffsetY = 0 }
        pos <- pos + 1

    let popups = Array.zeroCreate<PopupEntry> MAX_POPUPS
    let mutable pop = 0
    while pop < MAX_POPUPS do
        popups.[pop] <-
            { InUse = false
              PopupId = 0u
              XdgSurfaceId = 0u
              ParentXdgSurfaceId = 0u
              X = 0
              Y = 0
              Width = 0
              Height = 0
              Grabbed = false
              GrabSeatId = 0u
              GrabSerial = 0u }
        pop <- pop + 1

    { Rwl1 = rwl1
      Objects = objects
      ObjectCount = 1
      Pools = pools
      Buffers = buffers
      Surfaces = surfaces
      SurfaceCount = 0
      Positioners = positioners
      Popups = popups
      WireBuf = Array.zeroCreate<byte> 4096
      WireLen = 0
      OutFrames = Array.zeroCreate<byte[] option> MAX_OUT_FRAMES
      OutHead = 0
      OutTail = 0
      OutCount = 0
      Committed = Array.zeroCreate<CommittedFrame option> MAX_COMMITTED_FRAMES
      CommittedHead = 0
      CommittedTail = 0
      CommittedCount = 0
      NextSerial = 1u
      TimestampMs = 16u
      LastPongSerial = 0u
      DefaultWidth = DEFAULT_OUTPUT_WIDTH
      DefaultHeight = DEFAULT_OUTPUT_HEIGHT
      ErrorCount = 0
      LastError = None }

let createDefaultServer (marking: HvVsock.Rwl1Marking) : WaylandServer =
    let rwl1 =
        HvVsock.createRwl1Session
            marking
            MAX_POOLS
            (uint64 MAX_POOL_BYTES)
            (uint64 MAX_POOL_BYTES * 2UL)
            true
            (HvVsock.RWL1_HEADER_SIZE + HvVsock.RWL1_MAX_PAYLOAD)
    createServer rwl1

// ============================================================================
// Queue helpers (outbound RWL1 WIRE event frames & committed frames)
// ============================================================================

let private allocSerial (srv: WaylandServer) : uint32 =
    let s = srv.NextSerial
    srv.NextSerial <- if s = 0xFFFFFFFFu then 1u else s + 1u
    s

let private enqueueOutWireEvent (srv: WaylandServer) (wlEventBytes: byte[]) : bool =
    if srv.OutCount >= MAX_OUT_FRAMES then
        false
    else
        match HvVsock.encodeRwl1Wire wlEventBytes with
        | None -> false
        | Some frame ->
            srv.OutFrames.[srv.OutHead] <- Some frame
            srv.OutHead <- (srv.OutHead + 1) % MAX_OUT_FRAMES
            srv.OutCount <- srv.OutCount + 1
            true

let queuePointerEvent (srv: WaylandServer) (wlEventBytes: byte[]) : bool =
    enqueueOutWireEvent srv wlEventBytes

let queueKeyboardEvent (srv: WaylandServer) (wlEventBytes: byte[]) : bool =
    enqueueOutWireEvent srv wlEventBytes

let queuePing (srv: WaylandServer) (wmBaseId: uint32) : uint32 option =
    let serial = allocSerial srv
    if enqueueOutWireEvent srv (encodeXdgWmBasePing wmBaseId serial) then Some serial
    else None

let takeOutFrame (srv: WaylandServer) : byte[] option =
    if srv.OutCount = 0 then
        None
    else
        let f = srv.OutFrames.[srv.OutTail]
        srv.OutFrames.[srv.OutTail] <- None
        srv.OutTail <- (srv.OutTail + 1) % MAX_OUT_FRAMES
        srv.OutCount <- srv.OutCount - 1
        f

let drainOutFrames (srv: WaylandServer) : byte[][] =
    let n = srv.OutCount
    let out = Array.zeroCreate<byte[]> n
    let mutable i = 0
    while i < n do
        match takeOutFrame srv with
        | Some f -> out.[i] <- f
        | None -> ()
        i <- i + 1
    out

let private enqueueCommitted (srv: WaylandServer) (frame: CommittedFrame) : bool =
    if srv.CommittedCount >= MAX_COMMITTED_FRAMES then
        false
    else
        srv.Committed.[srv.CommittedHead] <- Some frame
        srv.CommittedHead <- (srv.CommittedHead + 1) % MAX_COMMITTED_FRAMES
        srv.CommittedCount <- srv.CommittedCount + 1
        true

let takeCommittedFrame (srv: WaylandServer) : CommittedFrame option =
    if srv.CommittedCount = 0 then
        None
    else
        let f = srv.Committed.[srv.CommittedTail]
        srv.Committed.[srv.CommittedTail] <- None
        srv.CommittedTail <- (srv.CommittedTail + 1) % MAX_COMMITTED_FRAMES
        srv.CommittedCount <- srv.CommittedCount - 1
        f

let drainCommittedFrames (srv: WaylandServer) : CommittedFrame[] =
    let n = srv.CommittedCount
    let out = Array.zeroCreate<CommittedFrame> n
    let mutable i = 0
    while i < n do
        match takeCommittedFrame srv with
        | Some f -> out.[i] <- f
        | None -> ()
        i <- i + 1
    out

// ============================================================================
// Object, pool, buffer, and surface tables
// ============================================================================

let private findObjIdx (srv: WaylandServer) (id: uint32) : int =
    if id = 0u then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_OBJECTS && found < 0 do
            if srv.Objects.[i].InUse && srv.Objects.[i].Id = id then
                found <- i
            i <- i + 1
        found

let private allocObj (srv: WaylandServer) (id: uint32) (kind: ObjKind) (version: uint32) : Result<unit, string> =
    if id = 0u then Error "invalid_object_id"
    elif findObjIdx srv id >= 0 then Error "object_id_in_use"
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_OBJECTS && found < 0 do
            if not srv.Objects.[i].InUse then
                found <- i
            i <- i + 1
        if found < 0 then Error "object_table_full"
        else
            let e = srv.Objects.[found]
            e.InUse <- true
            e.Id <- id
            e.Kind <- kind
            e.Version <- version
            srv.ObjectCount <- srv.ObjectCount + 1
            Ok ()

let private freeObj (srv: WaylandServer) (id: uint32) (emitDeleteId: bool) : unit =
    let idx = findObjIdx srv id
    if idx >= 0 then
        let e = srv.Objects.[idx]
        e.InUse <- false
        e.Id <- 0u
        e.Kind <- ObjNone
        e.Version <- 0u
        srv.ObjectCount <- srv.ObjectCount - 1
    if emitDeleteId && id <> 0u && id <> WL_DISPLAY_ID then
        enqueueOutWireEvent srv (encodeDisplayDeleteId id) |> ignore

let private failProtocol (srv: WaylandServer) (objId: uint32) (code: uint32) (msg: string) : Result<unit, string> =
    srv.ErrorCount <- srv.ErrorCount + 1
    srv.LastError <- Some msg
    enqueueOutWireEvent srv (encodeDisplayError objId code msg) |> ignore
    Error msg

let private findPoolIdx (srv: WaylandServer) (poolId: uint32) : int =
    if poolId = 0u then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_POOLS && found < 0 do
            if srv.Pools.[i].InUse && srv.Pools.[i].PoolId = poolId then
                found <- i
            i <- i + 1
        found

let private allocOrGetPool (srv: WaylandServer) (poolId: uint32) : int =
    let existing = findPoolIdx srv poolId
    if existing >= 0 then existing
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_POOLS && found < 0 do
            if not srv.Pools.[i].InUse then
                found <- i
            i <- i + 1
        if found >= 0 then
            let p = srv.Pools.[found]
            p.InUse <- true
            p.PoolId <- poolId
            p.DeclaredSize <- 0u
            p.ShmSize <- 0u
            p.HasCreatePool <- false
            p.HasShmCreate <- false
        found

let private maybeReleasePoolLink (p: PoolLink) : unit =
    if not p.HasCreatePool && not p.HasShmCreate then
        p.InUse <- false
        p.PoolId <- 0u
        p.DeclaredSize <- 0u
        p.ShmSize <- 0u

let private effectivePoolSize (p: PoolLink) : uint32 =
    if p.HasCreatePool && p.HasShmCreate then
        if p.DeclaredSize < p.ShmSize then p.DeclaredSize else p.ShmSize
    elif p.HasCreatePool then p.DeclaredSize
    elif p.HasShmCreate then p.ShmSize
    else 0u

let private findBufferIdx (srv: WaylandServer) (bufId: uint32) : int =
    if bufId = 0u then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_BUFFERS && found < 0 do
            if srv.Buffers.[i].InUse && srv.Buffers.[i].BufferId = bufId then
                found <- i
            i <- i + 1
        found

let private allocBufferSlot (srv: WaylandServer) : int =
    let mutable found = -1
    let mutable i = 0
    while i < MAX_BUFFERS && found < 0 do
        if not srv.Buffers.[i].InUse then
            found <- i
        i <- i + 1
    found

let private freeBuffer (srv: WaylandServer) (bufId: uint32) : unit =
    let idx = findBufferIdx srv bufId
    if idx >= 0 then
        let b = srv.Buffers.[idx]
        b.InUse <- false
        b.BufferId <- 0u
        b.PoolId <- 0u
        b.Offset <- 0
        b.Width <- 0
        b.Height <- 0
        b.Stride <- 0
        b.Format <- 0u

let private findSurfaceIdx (srv: WaylandServer) (surfId: uint32) : int =
    if surfId = 0u then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_SURFACES && found < 0 do
            if srv.Surfaces.[i].InUse && srv.Surfaces.[i].SurfaceId = surfId then
                found <- i
            i <- i + 1
        found

let private findSurfaceByXdg (srv: WaylandServer) (xdgSurfId: uint32) : int =
    if xdgSurfId = 0u then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_SURFACES && found < 0 do
            if srv.Surfaces.[i].InUse && srv.Surfaces.[i].XdgSurfaceId = xdgSurfId then
                found <- i
            i <- i + 1
        found

let private findSurfaceByToplevel (srv: WaylandServer) (toplevelId: uint32) : int =
    if toplevelId = 0u then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_SURFACES && found < 0 do
            if srv.Surfaces.[i].InUse && srv.Surfaces.[i].ToplevelId = toplevelId then
                found <- i
            i <- i + 1
        found

let private allocSurface (srv: WaylandServer) (surfId: uint32) : int =
    if srv.SurfaceCount >= MAX_SURFACES then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_SURFACES && found < 0 do
            if not srv.Surfaces.[i].InUse then
                found <- i
            i <- i + 1
        if found >= 0 then
            let s = srv.Surfaces.[found]
            s.InUse <- true
            s.SurfaceId <- surfId
            s.HasPendingBuffer <- false
            s.PendingBufferId <- 0u
            s.BufferScale <- 1
            s.HasCommittedBuffer <- false
            s.EmptyCommitConfigured <- false
            s.XdgSurfaceId <- 0u
            s.ToplevelId <- 0u
            s.PopupId <- 0u
            s.GeoX <- 0
            s.GeoY <- 0
            s.GeoW <- 0
            s.GeoH <- 0
            s.LastConfigureSerial <- 0u
            s.LastAckedSerial <- 0u
            s.Title <- ""
            s.AppId <- ""
            s.MinW <- 0
            s.MinH <- 0
            s.MaxW <- 0
            s.MaxH <- 0
            s.PendingFrameCbCount <- 0
            srv.SurfaceCount <- srv.SurfaceCount + 1
        found

let private freeSurface (srv: WaylandServer) (surfId: uint32) : unit =
    let idx = findSurfaceIdx srv surfId
    if idx >= 0 then
        let s = srv.Surfaces.[idx]
        s.InUse <- false
        s.SurfaceId <- 0u
        s.HasPendingBuffer <- false
        s.PendingBufferId <- 0u
        s.BufferScale <- 1
        s.HasCommittedBuffer <- false
        s.EmptyCommitConfigured <- false
        s.XdgSurfaceId <- 0u
        s.ToplevelId <- 0u
        s.PopupId <- 0u
        s.PendingFrameCbCount <- 0
        srv.SurfaceCount <- srv.SurfaceCount - 1

let private findPositionerIdx (srv: WaylandServer) (posId: uint32) : int =
    if posId = 0u then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_POSITIONERS && found < 0 do
            if srv.Positioners.[i].InUse && srv.Positioners.[i].PositionerId = posId then
                found <- i
            i <- i + 1
        found

let private allocPositioner (srv: WaylandServer) (posId: uint32) : int =
    let mutable found = -1
    let mutable i = 0
    while i < MAX_POSITIONERS && found < 0 do
        if not srv.Positioners.[i].InUse then
            found <- i
        i <- i + 1
    if found >= 0 then
        let p = srv.Positioners.[found]
        p.InUse <- true
        p.PositionerId <- posId
        p.SizeW <- 0
        p.SizeH <- 0
        p.AnchorX <- 0
        p.AnchorY <- 0
        p.AnchorW <- 0
        p.AnchorH <- 0
        p.Anchor <- 0u
        p.Gravity <- 0u
        p.ConstraintAdj <- 0u
        p.OffsetX <- 0
        p.OffsetY <- 0
    found

let private freePositioner (srv: WaylandServer) (posId: uint32) : unit =
    let idx = findPositionerIdx srv posId
    if idx >= 0 then
        let p = srv.Positioners.[idx]
        p.InUse <- false
        p.PositionerId <- 0u
        p.SizeW <- 0
        p.SizeH <- 0
        p.AnchorX <- 0
        p.AnchorY <- 0
        p.AnchorW <- 0
        p.AnchorH <- 0
        p.Anchor <- 0u
        p.Gravity <- 0u
        p.ConstraintAdj <- 0u
        p.OffsetX <- 0
        p.OffsetY <- 0

let private findPopupIdx (srv: WaylandServer) (popupId: uint32) : int =
    if popupId = 0u then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < MAX_POPUPS && found < 0 do
            if srv.Popups.[i].InUse && srv.Popups.[i].PopupId = popupId then
                found <- i
            i <- i + 1
        found

let private allocPopup (srv: WaylandServer) (popupId: uint32) (xdgSurfId: uint32) (parentXdgId: uint32) : int =
    let mutable found = -1
    let mutable i = 0
    while i < MAX_POPUPS && found < 0 do
        if not srv.Popups.[i].InUse then
            found <- i
        i <- i + 1
    if found >= 0 then
        let p = srv.Popups.[found]
        p.InUse <- true
        p.PopupId <- popupId
        p.XdgSurfaceId <- xdgSurfId
        p.ParentXdgSurfaceId <- parentXdgId
        p.X <- 0
        p.Y <- 0
        p.Width <- 1
        p.Height <- 1
        p.Grabbed <- false
        p.GrabSeatId <- 0u
        p.GrabSerial <- 0u
    found

let private freePopup (srv: WaylandServer) (popupId: uint32) : unit =
    let idx = findPopupIdx srv popupId
    if idx >= 0 then
        let p = srv.Popups.[idx]
        p.InUse <- false
        p.PopupId <- 0u
        p.XdgSurfaceId <- 0u
        p.ParentXdgSurfaceId <- 0u
        p.X <- 0
        p.Y <- 0
        p.Width <- 0
        p.Height <- 0
        p.Grabbed <- false
        p.GrabSeatId <- 0u
        p.GrabSerial <- 0u

let private applyPositionerToPopup (pos: PositionerEntry) (popup: PopupEntry) : unit =
    let w =
        if pos.SizeW <= 0 then 1
        elif pos.SizeW > MAX_DIMENSION then MAX_DIMENSION
        else pos.SizeW
    let h =
        if pos.SizeH <= 0 then 1
        elif pos.SizeH > MAX_DIMENSION then MAX_DIMENSION
        else pos.SizeH
    let rawX = int64 pos.AnchorX + int64 pos.OffsetX
    let rawY = int64 pos.AnchorY + int64 pos.OffsetY
    let minCoord = int64 (-MAX_DIMENSION)
    let maxCoord = int64 MAX_DIMENSION
    let x =
        if rawX < minCoord then -MAX_DIMENSION
        elif rawX > maxCoord then MAX_DIMENSION
        else int rawX
    let y =
        if rawY < minCoord then -MAX_DIMENSION
        elif rawY > maxCoord then MAX_DIMENSION
        else int rawY
    popup.X <- x
    popup.Y <- y
    popup.Width <- w
    popup.Height <- h

// ============================================================================
// Emit helpers for globals and configure sequences
// ============================================================================

let private emitToplevelConfigure (srv: WaylandServer) (s: SurfaceEntry) : unit =
    if s.XdgSurfaceId <> 0u && s.ToplevelId <> 0u then
        let states = [| XDG_TOPLEVEL_STATE_ACTIVATED |]
        let serial = allocSerial srv
        s.LastConfigureSerial <- serial
        enqueueOutWireEvent srv (encodeXdgToplevelConfigure s.ToplevelId srv.DefaultWidth srv.DefaultHeight states) |> ignore
        enqueueOutWireEvent srv (encodeXdgSurfaceConfigure s.XdgSurfaceId serial) |> ignore

let private emitPopupConfigure (srv: WaylandServer) (s: SurfaceEntry) (p: PopupEntry) : unit =
    if s.XdgSurfaceId <> 0u && p.PopupId <> 0u then
        let serial = allocSerial srv
        s.LastConfigureSerial <- serial
        enqueueOutWireEvent srv (encodeXdgPopupConfigure p.PopupId p.X p.Y p.Width p.Height) |> ignore
        enqueueOutWireEvent srv (encodeXdgSurfaceConfigure s.XdgSurfaceId serial) |> ignore

let private emitRegistryGlobals (srv: WaylandServer) (registryId: uint32) : unit =
    enqueueOutWireEvent srv (encodeRegistryGlobal registryId GLOBAL_COMPOSITOR "wl_compositor" VER_COMPOSITOR) |> ignore
    enqueueOutWireEvent srv (encodeRegistryGlobal registryId GLOBAL_SHM "wl_shm" VER_SHM) |> ignore
    enqueueOutWireEvent srv (encodeRegistryGlobal registryId GLOBAL_SUBCOMPOSITOR "wl_subcompositor" VER_SUBCOMPOSITOR) |> ignore
    enqueueOutWireEvent srv (encodeRegistryGlobal registryId GLOBAL_XDG_WM_BASE "xdg_wm_base" VER_XDG_WM_BASE) |> ignore
    enqueueOutWireEvent srv (encodeRegistryGlobal registryId GLOBAL_SEAT "wl_seat" VER_SEAT) |> ignore
    enqueueOutWireEvent srv (encodeRegistryGlobal registryId GLOBAL_OUTPUT "wl_output" VER_OUTPUT) |> ignore
    enqueueOutWireEvent srv (encodeRegistryGlobal registryId GLOBAL_DATA_DEVICE_MANAGER "wl_data_device_manager" VER_DATA_DEVICE_MANAGER) |> ignore
    enqueueOutWireEvent srv (encodeRegistryGlobal registryId GLOBAL_XDG_DECORATION_MANAGER "zxdg_decoration_manager_v1" VER_XDG_DECORATION_MANAGER) |> ignore

let private emitOutputAdvert (srv: WaylandServer) (outputId: uint32) : unit =
    enqueueOutWireEvent
        srv
        (encodeOutputGeometry outputId 0 0 320 200 0 "rbt-os" "Virtual" 0)
    |> ignore
    enqueueOutWireEvent
        srv
        (encodeOutputMode
            outputId
            (WL_OUTPUT_MODE_CURRENT ||| WL_OUTPUT_MODE_PREFERRED)
            DEFAULT_OUTPUT_WIDTH
            DEFAULT_OUTPUT_HEIGHT
            DEFAULT_OUTPUT_REFRESH_MHZ)
    |> ignore
    enqueueOutWireEvent srv (encodeOutputScale outputId 1) |> ignore
    enqueueOutWireEvent srv (encodeOutputDone outputId) |> ignore

let private emitSeatAdvert (srv: WaylandServer) (seatId: uint32) : unit =
    enqueueOutWireEvent
        srv
        (encodeSeatCapabilities seatId (WL_SEAT_CAP_POINTER ||| WL_SEAT_CAP_KEYBOARD))
    |> ignore
    enqueueOutWireEvent srv (encodeSeatName seatId "seat0") |> ignore

let private emitShmAdvert (srv: WaylandServer) (shmId: uint32) : unit =
    enqueueOutWireEvent srv (encodeShmFormat shmId WL_SHM_FORMAT_ARGB8888) |> ignore
    enqueueOutWireEvent srv (encodeShmFormat shmId WL_SHM_FORMAT_XRGB8888) |> ignore

// ============================================================================
// Request handlers (per interface)
// ============================================================================

let private handleDisplay (srv: WaylandServer) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = WL_DISPLAY_OP_SYNC then
        if size <> 12 then
            failProtocol srv WL_DISPLAY_ID WL_DISPLAY_ERR_INVALID_METHOD "sync_bad_size"
        else
            let cbId = readU32Le msg (off + 8)
            match allocObj srv cbId ObjCallback 1u with
            | Error e -> failProtocol srv WL_DISPLAY_ID WL_DISPLAY_ERR_INVALID_OBJECT e
            | Ok () ->
                let serial = allocSerial srv
                enqueueOutWireEvent srv (encodeCallbackDone cbId serial) |> ignore
                freeObj srv cbId true
                Ok ()
    elif opcode = WL_DISPLAY_OP_GET_REGISTRY then
        if size <> 12 then
            failProtocol srv WL_DISPLAY_ID WL_DISPLAY_ERR_INVALID_METHOD "get_registry_bad_size"
        else
            let regId = readU32Le msg (off + 8)
            match allocObj srv regId ObjRegistry 1u with
            | Error e -> failProtocol srv WL_DISPLAY_ID WL_DISPLAY_ERR_INVALID_OBJECT e
            | Ok () ->
                emitRegistryGlobals srv regId
                Ok ()
    else
        failProtocol srv WL_DISPLAY_ID WL_DISPLAY_ERR_INVALID_METHOD "display_unknown_opcode"

let private handleRegistry (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode <> WL_REGISTRY_OP_BIND then
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "registry_unknown_opcode"
    elif size < 20 then
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "registry_bind_short"
    else
        let name = readU32Le msg (off + 8)
        let msgEnd = off + size
        match readWlString msg (off + 12) msgEnd with
        | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD e
        | Ok (struct (iface, nextOff)) ->
            if msgEnd - nextOff <> 8 then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "registry_bind_bad_tail"
            else
                let ver = readU32Le msg nextOff
                let newId = readU32Le msg (nextOff + 4)
                let (expectedKind, expectedIface, maxVer) =
                    if name = GLOBAL_COMPOSITOR then (ObjCompositor, "wl_compositor", VER_COMPOSITOR)
                    elif name = GLOBAL_SHM then (ObjShm, "wl_shm", VER_SHM)
                    elif name = GLOBAL_SUBCOMPOSITOR then (ObjSubcompositor, "wl_subcompositor", VER_SUBCOMPOSITOR)
                    elif name = GLOBAL_XDG_WM_BASE then (ObjXdgWmBase, "xdg_wm_base", VER_XDG_WM_BASE)
                    elif name = GLOBAL_SEAT then (ObjSeat, "wl_seat", VER_SEAT)
                    elif name = GLOBAL_OUTPUT then (ObjOutput, "wl_output", VER_OUTPUT)
                    elif name = GLOBAL_DATA_DEVICE_MANAGER then (ObjDataDeviceManager, "wl_data_device_manager", VER_DATA_DEVICE_MANAGER)
                    elif name = GLOBAL_XDG_DECORATION_MANAGER then (ObjXdgDecorationManager, "zxdg_decoration_manager_v1", VER_XDG_DECORATION_MANAGER)
                    else (ObjNone, "", 0u)
                if expectedKind = ObjNone then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "registry_unknown_global"
                elif iface <> expectedIface then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "registry_interface_mismatch"
                elif ver = 0u || ver > maxVer then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "registry_bad_version"
                else
                    match allocObj srv newId expectedKind ver with
                    | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
                    | Ok () ->
                        if expectedKind = ObjShm then emitShmAdvert srv newId
                        elif expectedKind = ObjSeat then emitSeatAdvert srv newId
                        elif expectedKind = ObjOutput then emitOutputAdvert srv newId
                        Ok ()

let private handleCompositor (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = WL_COMPOSITOR_OP_CREATE_SURFACE then
        if size <> 12 then
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "create_surface_bad_size"
        else
            let surfId = readU32Le msg (off + 8)
            if srv.SurfaceCount >= MAX_SURFACES then
                failProtocol srv objId WL_DISPLAY_ERR_NO_MEMORY "max_surfaces_exceeded"
            else
                match allocObj srv surfId ObjSurface 4u with
                | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
                | Ok () ->
                    if allocSurface srv surfId < 0 then
                        freeObj srv surfId false
                        failProtocol srv objId WL_DISPLAY_ERR_NO_MEMORY "max_surfaces_exceeded"
                    else
                        Ok ()
    elif opcode = WL_COMPOSITOR_OP_CREATE_REGION then
        if size <> 12 then
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "create_region_bad_size"
        else
            let regId = readU32Le msg (off + 8)
            match allocObj srv regId ObjRegion 1u with
            | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
            | Ok () -> Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "compositor_unknown_opcode"

let private handleRegion (srv: WaylandServer) (objId: uint32) (opcode: uint16) (size: int) : Result<unit, string> =
    if opcode = WL_REGION_OP_DESTROY && size = 8 then
        freeObj srv objId true
        Ok ()
    elif (opcode = WL_REGION_OP_ADD || opcode = WL_REGION_OP_SUBTRACT) && size = 24 then
        Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "region_invalid_request"

let private handleSubcompositor (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = WL_SUBCOMPOSITOR_OP_DESTROY && size = 8 then
        freeObj srv objId true
        Ok ()
    elif opcode = WL_SUBCOMPOSITOR_OP_GET_SUBSURFACE && size = 20 then
        let newId = readU32Le msg (off + 8)
        let surfId = readU32Le msg (off + 12)
        let parentId = readU32Le msg (off + 16)
        if findSurfaceIdx srv surfId < 0 || findSurfaceIdx srv parentId < 0 then
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "subsurface_bad_surface"
        else
            match allocObj srv newId ObjSubsurface 1u with
            | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
            | Ok () -> Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "subcompositor_invalid_request"

let private handleSubsurface (srv: WaylandServer) (objId: uint32) (opcode: uint16) (size: int) : Result<unit, string> =
    if opcode = WL_SUBSURFACE_OP_DESTROY && size = 8 then
        freeObj srv objId true
        Ok ()
    elif opcode = WL_SUBSURFACE_OP_SET_POSITION && size = 16 then
        Ok ()
    elif (opcode = WL_SUBSURFACE_OP_PLACE_ABOVE || opcode = WL_SUBSURFACE_OP_PLACE_BELOW) && size = 12 then
        Ok ()
    elif (opcode = WL_SUBSURFACE_OP_SET_SYNC || opcode = WL_SUBSURFACE_OP_SET_DESYNC) && size = 8 then
        Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "subsurface_invalid_request"

let private handleShm (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode <> WL_SHM_OP_CREATE_POOL || size <> 16 then
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "shm_invalid_request"
    else
        let poolId = readU32Le msg (off + 8)
        let rawSize = readI32Le msg (off + 12)
        if rawSize <= 0 || rawSize > MAX_POOL_BYTES then
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "shm_pool_bad_size"
        else
            let existingIdx = findPoolIdx srv poolId
            if existingIdx >= 0 && srv.Pools.[existingIdx].HasCreatePool then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "shm_pool_already_created"
            elif existingIdx >= 0 && srv.Pools.[existingIdx].HasShmCreate && srv.Pools.[existingIdx].ShmSize <> uint32 rawSize then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "shm_pool_size_mismatch"
            else
                match allocObj srv poolId ObjShmPool 1u with
                | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
                | Ok () ->
                    let pidx = allocOrGetPool srv poolId
                    if pidx < 0 then
                        freeObj srv poolId false
                        failProtocol srv objId WL_DISPLAY_ERR_NO_MEMORY "shm_pool_table_full"
                    else
                        let p = srv.Pools.[pidx]
                        p.DeclaredSize <- uint32 rawSize
                        p.HasCreatePool <- true
                        Ok ()

let private handleShmPool (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    let pidx = findPoolIdx srv objId
    if pidx < 0 then
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "shm_pool_missing"
    else
        let pool = srv.Pools.[pidx]
        if opcode = WL_SHM_POOL_OP_CREATE_BUFFER then
            if size <> 32 then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "create_buffer_bad_size"
            else
                let bufId = readU32Le msg (off + 8)
                let offset = readI32Le msg (off + 12)
                let width = readI32Le msg (off + 16)
                let height = readI32Le msg (off + 20)
                let stride = readI32Le msg (off + 24)
                let fmt = readU32Le msg (off + 28)
                if fmt <> WL_SHM_FORMAT_ARGB8888 && fmt <> WL_SHM_FORMAT_XRGB8888 then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "buffer_unsupported_format"
                elif offset < 0 || width <= 0 || height <= 0 || stride <= 0 then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "buffer_negative_or_zero_dim"
                elif width > MAX_DIMENSION || height > MAX_DIMENSION then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "buffer_dim_too_large"
                elif int64 stride < int64 width * 4L then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "buffer_stride_too_small"
                else
                    let span = int64 height * int64 stride
                    let endOff = int64 offset + span
                    let cap = int64 (effectivePoolSize pool)
                    if span <= 0L || endOff > int64 MAX_POOL_BYTES || endOff > cap then
                        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "buffer_out_of_bounds"
                    else
                        let bidx = allocBufferSlot srv
                        if bidx < 0 then
                            failProtocol srv objId WL_DISPLAY_ERR_NO_MEMORY "buffer_table_full"
                        else
                            match allocObj srv bufId ObjBuffer 1u with
                            | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
                            | Ok () ->
                                let b = srv.Buffers.[bidx]
                                b.InUse <- true
                                b.BufferId <- bufId
                                b.PoolId <- objId
                                b.Offset <- offset
                                b.Width <- width
                                b.Height <- height
                                b.Stride <- stride
                                b.Format <- fmt
                                Ok ()
        elif opcode = WL_SHM_POOL_OP_DESTROY && size = 8 then
            pool.HasCreatePool <- false
            maybeReleasePoolLink pool
            freeObj srv objId true
            Ok ()
        elif opcode = WL_SHM_POOL_OP_RESIZE && size = 12 then
            let rawNew = readI32Le msg (off + 8)
            if rawNew <= 0 || rawNew > MAX_POOL_BYTES || uint32 rawNew < pool.DeclaredSize then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "shm_pool_bad_resize"
            else
                pool.DeclaredSize <- uint32 rawNew
                Ok ()
        else
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "shm_pool_invalid_request"

let private handleBuffer (srv: WaylandServer) (objId: uint32) (opcode: uint16) (size: int) : Result<unit, string> =
    if opcode = WL_BUFFER_OP_DESTROY && size = 8 then
        freeBuffer srv objId
        freeObj srv objId true
        Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "buffer_invalid_request"

let private completeSurfaceFrameCallbacks (srv: WaylandServer) (s: SurfaceEntry) : unit =
    if s.PendingFrameCbCount > 0 then
        srv.TimestampMs <- srv.TimestampMs + 16u
        let ts = srv.TimestampMs
        let mutable i = 0
        while i < s.PendingFrameCbCount do
            let cbId = s.PendingFrameCbs.[i]
            enqueueOutWireEvent srv (encodeCallbackDone cbId ts) |> ignore
            freeObj srv cbId true
            s.PendingFrameCbs.[i] <- 0u
            i <- i + 1
        s.PendingFrameCbCount <- 0

let private handleSurface (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    let sidx = findSurfaceIdx srv objId
    if sidx < 0 then
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "surface_missing"
    else
        let s = srv.Surfaces.[sidx]
        if opcode = WL_SURFACE_OP_DESTROY && size = 8 then
            if s.PopupId <> 0u then
                freePopup srv s.PopupId
            freeSurface srv objId
            freeObj srv objId true
            Ok ()
        elif opcode = WL_SURFACE_OP_ATTACH && size = 20 then
            let bufId = readU32Le msg (off + 8)
            if bufId = 0u then
                s.HasPendingBuffer <- true
                s.PendingBufferId <- 0u
                Ok ()
            elif findBufferIdx srv bufId < 0 then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "attach_unknown_buffer"
            else
                s.HasPendingBuffer <- true
                s.PendingBufferId <- bufId
                Ok ()
        elif (opcode = WL_SURFACE_OP_DAMAGE || opcode = WL_SURFACE_OP_DAMAGE_BUFFER) && size = 24 then
            Ok ()
        elif opcode = WL_SURFACE_OP_FRAME && size = 12 then
            let cbId = readU32Le msg (off + 8)
            if s.PendingFrameCbCount >= MAX_PENDING_FRAME_CBS then
                failProtocol srv objId WL_DISPLAY_ERR_NO_MEMORY "too_many_frame_callbacks"
            else
                match allocObj srv cbId ObjCallback 1u with
                | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
                | Ok () ->
                    s.PendingFrameCbs.[s.PendingFrameCbCount] <- cbId
                    s.PendingFrameCbCount <- s.PendingFrameCbCount + 1
                    Ok ()
        elif (opcode = WL_SURFACE_OP_SET_OPAQUE_REGION || opcode = WL_SURFACE_OP_SET_INPUT_REGION) && size = 12 then
            let regId = readU32Le msg (off + 8)
            if regId = 0u then
                Ok ()
            else
                let ridx = findObjIdx srv regId
                if ridx >= 0 && srv.Objects.[ridx].Kind = ObjRegion then Ok ()
                else failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "surface_bad_region"
        elif opcode = WL_SURFACE_OP_SET_BUFFER_TRANSFORM && size = 12 then
            Ok ()
        elif opcode = WL_SURFACE_OP_SET_BUFFER_SCALE && size = 12 then
            let scale = readI32Le msg (off + 8)
            if scale < 1 || scale > 16 then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "surface_bad_scale"
            else
                s.BufferScale <- scale
                Ok ()
        elif opcode = WL_SURFACE_OP_COMMIT && size = 8 then
            if s.HasPendingBuffer && s.PendingBufferId <> 0u then
                let bufId = s.PendingBufferId
                let bidx = findBufferIdx srv bufId
                if bidx < 0 then
                    s.HasPendingBuffer <- false
                    s.PendingBufferId <- 0u
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "commit_missing_buffer"
                else
                    let b = srv.Buffers.[bidx]
                    match HvVsock.rwl1GetPoolBytes srv.Rwl1 b.PoolId with
                    | None ->
                        failProtocol srv objId WL_DISPLAY_ERR_IMPLEMENTATION "commit_missing_shm_pool"
                    | Some poolBytes ->
                        let span = int64 b.Height * int64 b.Stride
                        let endOff = int64 b.Offset + span
                        if b.Offset < 0 || span <= 0L || endOff > int64 poolBytes.Length then
                            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "commit_buffer_out_of_bounds"
                        else
                            let useGeo =
                                s.GeoW > 0 && s.GeoH > 0
                                && s.GeoX >= 0 && s.GeoY >= 0
                                && s.GeoX + s.GeoW <= b.Width
                                && s.GeoY + s.GeoH <= b.Height
                            let frameW = if useGeo then s.GeoW else b.Width
                            let frameH = if useGeo then s.GeoH else b.Height
                            let frameStride = if useGeo then frameW * 4 else b.Stride
                            let byteLen = frameH * frameStride
                            let pixels = Array.zeroCreate<byte> byteLen
                            if useGeo then
                                let mutable ry = 0
                                while ry < frameH do
                                    let srcRow = b.Offset + (s.GeoY + ry) * b.Stride + s.GeoX * 4
                                    copyBytes poolBytes srcRow pixels (ry * frameStride) frameStride
                                    ry <- ry + 1
                            else
                                copyBytes poolBytes b.Offset pixels 0 byteLen
                            let frame : CommittedFrame =
                                { SurfaceId = s.SurfaceId
                                  Width = frameW
                                  Height = frameH
                                  Stride = frameStride
                                  Format = b.Format
                                  Title = s.Title
                                  AppId = s.AppId
                                  Pixels = pixels
                                  Offset = 0 }
                            enqueueCommitted srv frame |> ignore
                            s.HasPendingBuffer <- false
                            s.PendingBufferId <- 0u
                            s.HasCommittedBuffer <- true
                            enqueueOutWireEvent srv (encodeBufferRelease bufId) |> ignore
                            completeSurfaceFrameCallbacks srv s
                            Ok ()
            else
                s.HasPendingBuffer <- false
                s.PendingBufferId <- 0u
                if not s.HasCommittedBuffer && not s.EmptyCommitConfigured && s.ToplevelId <> 0u then
                    s.EmptyCommitConfigured <- true
                    emitToplevelConfigure srv s
                completeSurfaceFrameCallbacks srv s
                Ok ()
        else
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "surface_invalid_request"

let private handleXdgWmBase (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = XDG_WM_BASE_OP_DESTROY && size = 8 then
        freeObj srv objId true
        Ok ()
    elif opcode = XDG_WM_BASE_OP_CREATE_POSITIONER && size = 12 then
        let posId = readU32Le msg (off + 8)
        match allocObj srv posId ObjXdgPositioner 3u with
        | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
        | Ok () ->
            if allocPositioner srv posId < 0 then
                freeObj srv posId false
                failProtocol srv objId WL_DISPLAY_ERR_NO_MEMORY "max_positioners_exceeded"
            else
                Ok ()
    elif opcode = XDG_WM_BASE_OP_GET_XDG_SURFACE && size = 16 then
        let xdgId = readU32Le msg (off + 8)
        let surfId = readU32Le msg (off + 12)
        let sidx = findSurfaceIdx srv surfId
        if sidx < 0 then
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "get_xdg_surface_bad_surface"
        elif srv.Surfaces.[sidx].XdgSurfaceId <> 0u then
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "surface_already_has_xdg"
        else
            match allocObj srv xdgId ObjXdgSurface 2u with
            | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
            | Ok () ->
                srv.Surfaces.[sidx].XdgSurfaceId <- xdgId
                Ok ()
    elif opcode = XDG_WM_BASE_OP_PONG && size = 12 then
        srv.LastPongSerial <- readU32Le msg (off + 8)
        Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "xdg_wm_base_invalid_request"

let private handleXdgPositioner (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    let pidx = findPositionerIdx srv objId
    if pidx < 0 then
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "xdg_positioner_missing"
    else
        let p = srv.Positioners.[pidx]
        if opcode = XDG_POSITIONER_OP_DESTROY && size = 8 then
            freePositioner srv objId
            freeObj srv objId true
            Ok ()
        elif opcode = XDG_POSITIONER_OP_SET_SIZE && size = 16 then
            let w = readI32Le msg (off + 8)
            let h = readI32Le msg (off + 12)
            if w <= 0 || h <= 0 || w > MAX_DIMENSION || h > MAX_DIMENSION then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "positioner_bad_size"
            else
                p.SizeW <- w
                p.SizeH <- h
                Ok ()
        elif opcode = XDG_POSITIONER_OP_SET_ANCHOR_RECT && size = 24 then
            let x = readI32Le msg (off + 8)
            let y = readI32Le msg (off + 12)
            let w = readI32Le msg (off + 16)
            let h = readI32Le msg (off + 20)
            if w < 0 || h < 0 || w > MAX_DIMENSION || h > MAX_DIMENSION then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "positioner_bad_anchor_rect"
            else
                p.AnchorX <- x
                p.AnchorY <- y
                p.AnchorW <- w
                p.AnchorH <- h
                Ok ()
        elif opcode = XDG_POSITIONER_OP_SET_ANCHOR && size = 12 then
            p.Anchor <- readU32Le msg (off + 8)
            Ok ()
        elif opcode = XDG_POSITIONER_OP_SET_GRAVITY && size = 12 then
            p.Gravity <- readU32Le msg (off + 8)
            Ok ()
        elif opcode = XDG_POSITIONER_OP_SET_CONSTRAINT_ADJUSTMENT && size = 12 then
            p.ConstraintAdj <- readU32Le msg (off + 8)
            Ok ()
        elif opcode = XDG_POSITIONER_OP_SET_OFFSET && size = 16 then
            p.OffsetX <- readI32Le msg (off + 8)
            p.OffsetY <- readI32Le msg (off + 12)
            Ok ()
        else
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "xdg_positioner_invalid_request"

let private handleXdgSurface (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    let sidx = findSurfaceByXdg srv objId
    if sidx < 0 then
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "xdg_surface_missing"
    else
        let s = srv.Surfaces.[sidx]
        if opcode = XDG_SURFACE_OP_DESTROY && size = 8 then
            if s.PopupId <> 0u then
                freePopup srv s.PopupId
                s.PopupId <- 0u
            s.XdgSurfaceId <- 0u
            freeObj srv objId true
            Ok ()
        elif opcode = XDG_SURFACE_OP_GET_TOPLEVEL && size = 12 then
            let tlId = readU32Le msg (off + 8)
            if s.ToplevelId <> 0u then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "xdg_surface_already_toplevel"
            elif s.PopupId <> 0u then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "xdg_surface_already_has_role"
            else
                match allocObj srv tlId ObjXdgToplevel 2u with
                | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
                | Ok () ->
                    s.ToplevelId <- tlId
                    emitToplevelConfigure srv s
                    Ok ()
        elif opcode = XDG_SURFACE_OP_GET_POPUP && size = 20 then
            let popupId = readU32Le msg (off + 8)
            let parentXdgId = readU32Le msg (off + 12)
            let posId = readU32Le msg (off + 16)
            if s.ToplevelId <> 0u || s.PopupId <> 0u then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "xdg_surface_already_has_role"
            else
                let parentOk =
                    if parentXdgId = 0u then true
                    elif parentXdgId = objId then false
                    else
                        let pobjIdx = findObjIdx srv parentXdgId
                        pobjIdx >= 0 && srv.Objects.[pobjIdx].Kind = ObjXdgSurface && findSurfaceByXdg srv parentXdgId >= 0
                if not parentOk then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "get_popup_bad_parent"
                else
                    let posObjIdx = findObjIdx srv posId
                    let posIdx = findPositionerIdx srv posId
                    if posObjIdx < 0 || srv.Objects.[posObjIdx].Kind <> ObjXdgPositioner || posIdx < 0 then
                        failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "get_popup_bad_positioner"
                    else
                        match allocObj srv popupId ObjXdgPopup 3u with
                        | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
                        | Ok () ->
                            let pidx = allocPopup srv popupId objId parentXdgId
                            if pidx < 0 then
                                freeObj srv popupId false
                                failProtocol srv objId WL_DISPLAY_ERR_NO_MEMORY "max_popups_exceeded"
                            else
                                let popup = srv.Popups.[pidx]
                                applyPositionerToPopup srv.Positioners.[posIdx] popup
                                s.PopupId <- popupId
                                emitPopupConfigure srv s popup
                                Ok ()
        elif opcode = XDG_SURFACE_OP_SET_WINDOW_GEOMETRY && size = 24 then
            let x = readI32Le msg (off + 8)
            let y = readI32Le msg (off + 12)
            let w = readI32Le msg (off + 16)
            let h = readI32Le msg (off + 20)
            if w <= 0 || h <= 0 || w > MAX_DIMENSION || h > MAX_DIMENSION then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "xdg_geometry_bad_size"
            else
                s.GeoX <- x
                s.GeoY <- y
                s.GeoW <- w
                s.GeoH <- h
                Ok ()
        elif opcode = XDG_SURFACE_OP_ACK_CONFIGURE && size = 12 then
            s.LastAckedSerial <- readU32Le msg (off + 8)
            Ok ()
        else
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "xdg_surface_invalid_request"

let private handleXdgToplevel (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    let sidx = findSurfaceByToplevel srv objId
    if sidx < 0 then
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "xdg_toplevel_missing"
    else
        let s = srv.Surfaces.[sidx]
        if opcode = XDG_TOPLEVEL_OP_DESTROY && size = 8 then
            s.ToplevelId <- 0u
            freeObj srv objId true
            Ok ()
        elif opcode = XDG_TOPLEVEL_OP_SET_TITLE then
            match readWlString msg (off + 8) (off + size) with
            | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD e
            | Ok (struct (title, nextOff)) ->
                if nextOff <> off + size then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "set_title_trailing_bytes"
                else
                    s.Title <- title
                    Ok ()
        elif opcode = XDG_TOPLEVEL_OP_SET_APP_ID then
            match readWlString msg (off + 8) (off + size) with
            | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD e
            | Ok (struct (appId, nextOff)) ->
                if nextOff <> off + size then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "set_app_id_trailing_bytes"
                else
                    s.AppId <- appId
                    Ok ()
        elif opcode = XDG_TOPLEVEL_OP_SET_MIN_SIZE && size = 16 then
            let w = readI32Le msg (off + 8)
            let h = readI32Le msg (off + 12)
            if w < 0 || h < 0 || w > MAX_DIMENSION || h > MAX_DIMENSION then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "set_min_size_invalid"
            else
                s.MinW <- w
                s.MinH <- h
                Ok ()
        elif opcode = XDG_TOPLEVEL_OP_SET_MAX_SIZE && size = 16 then
            let w = readI32Le msg (off + 8)
            let h = readI32Le msg (off + 12)
            if w < 0 || h < 0 || w > MAX_DIMENSION || h > MAX_DIMENSION then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "set_max_size_invalid"
            else
                s.MaxW <- w
                s.MaxH <- h
                Ok ()
        elif opcode = XDG_TOPLEVEL_OP_SET_PARENT
             || opcode = XDG_TOPLEVEL_OP_SHOW_WINDOW_MENU
             || opcode = XDG_TOPLEVEL_OP_MOVE
             || opcode = XDG_TOPLEVEL_OP_RESIZE
             || opcode = XDG_TOPLEVEL_OP_SET_MAXIMIZED
             || opcode = XDG_TOPLEVEL_OP_UNSET_MAXIMIZED
             || opcode = XDG_TOPLEVEL_OP_SET_FULLSCREEN
             || opcode = XDG_TOPLEVEL_OP_UNSET_FULLSCREEN
             || opcode = XDG_TOPLEVEL_OP_SET_MINIMIZED then
            Ok ()
        else
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "xdg_toplevel_invalid_request"

let private handleXdgPopup (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    let pidx = findPopupIdx srv objId
    if pidx < 0 then
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "xdg_popup_missing"
    else
        let p = srv.Popups.[pidx]
        if opcode = XDG_POPUP_OP_DESTROY && size = 8 then
            let sidx = findSurfaceByXdg srv p.XdgSurfaceId
            if sidx >= 0 && srv.Surfaces.[sidx].PopupId = objId then
                srv.Surfaces.[sidx].PopupId <- 0u
            freePopup srv objId
            freeObj srv objId true
            Ok ()
        elif opcode = XDG_POPUP_OP_GRAB && size = 16 then
            let seatId = readU32Le msg (off + 8)
            let serial = readU32Le msg (off + 12)
            let seatIdx = findObjIdx srv seatId
            if seatIdx < 0 || srv.Objects.[seatIdx].Kind <> ObjSeat then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "popup_grab_bad_seat"
            else
                p.Grabbed <- true
                p.GrabSeatId <- seatId
                p.GrabSerial <- serial
                Ok ()
        elif opcode = XDG_POPUP_OP_REPOSITION && size = 16 then
            let posId = readU32Le msg (off + 8)
            let token = readU32Le msg (off + 12)
            let posObjIdx = findObjIdx srv posId
            let posIdx = findPositionerIdx srv posId
            if posObjIdx < 0 || srv.Objects.[posObjIdx].Kind <> ObjXdgPositioner || posIdx < 0 then
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "popup_reposition_bad_positioner"
            else
                let sidx = findSurfaceByXdg srv p.XdgSurfaceId
                if sidx < 0 then
                    failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "xdg_popup_surface_missing"
                else
                    applyPositionerToPopup srv.Positioners.[posIdx] p
                    enqueueOutWireEvent srv (encodeXdgPopupRepositioned objId token) |> ignore
                    emitPopupConfigure srv srv.Surfaces.[sidx] p
                    Ok ()
        else
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "xdg_popup_invalid_request"

let private handleXdgDecorationManager (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = ZXDG_DECORATION_MANAGER_OP_DESTROY && size = 8 then
        freeObj srv objId true
        Ok ()
    elif opcode = ZXDG_DECORATION_MANAGER_OP_GET_TOPLEVEL_DECORATION && size = 16 then
        let newId = readU32Le msg (off + 8)
        let toplevelId = readU32Le msg (off + 12)
        let tlObjIdx = findObjIdx srv toplevelId
        if tlObjIdx < 0 || srv.Objects.[tlObjIdx].Kind <> ObjXdgToplevel || findSurfaceByToplevel srv toplevelId < 0 then
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "decoration_bad_toplevel"
        else
            match allocObj srv newId ObjXdgToplevelDecoration 1u with
            | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
            | Ok () ->
                enqueueOutWireEvent srv (encodeXdgToplevelDecorationConfigure newId ZXDG_TOPLEVEL_DECORATION_MODE_SERVER_SIDE) |> ignore
                Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "xdg_decoration_manager_invalid_request"

let private handleXdgToplevelDecoration (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = ZXDG_TOPLEVEL_DECORATION_OP_DESTROY && size = 8 then
        freeObj srv objId true
        Ok ()
    elif opcode = ZXDG_TOPLEVEL_DECORATION_OP_SET_MODE && size = 12 then
        let mode = readU32Le msg (off + 8)
        if mode <> ZXDG_TOPLEVEL_DECORATION_MODE_CLIENT_SIDE && mode <> ZXDG_TOPLEVEL_DECORATION_MODE_SERVER_SIDE then
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "decoration_bad_mode"
        else
            enqueueOutWireEvent srv (encodeXdgToplevelDecorationConfigure objId ZXDG_TOPLEVEL_DECORATION_MODE_SERVER_SIDE) |> ignore
            Ok ()
    elif opcode = ZXDG_TOPLEVEL_DECORATION_OP_UNSET_MODE && size = 8 then
        enqueueOutWireEvent srv (encodeXdgToplevelDecorationConfigure objId ZXDG_TOPLEVEL_DECORATION_MODE_SERVER_SIDE) |> ignore
        Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "xdg_toplevel_decoration_invalid_request"

let private handleSeat (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = WL_SEAT_OP_GET_POINTER && size = 12 then
        let pid = readU32Le msg (off + 8)
        match allocObj srv pid ObjPointer 5u with
        | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
        | Ok () -> Ok ()
    elif opcode = WL_SEAT_OP_GET_KEYBOARD && size = 12 then
        let kid = readU32Le msg (off + 8)
        match allocObj srv kid ObjKeyboard 5u with
        | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
        | Ok () -> Ok ()
    elif opcode = WL_SEAT_OP_RELEASE && size = 8 then
        freeObj srv objId true
        Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "seat_invalid_request"

let private handlePointer (srv: WaylandServer) (objId: uint32) (opcode: uint16) (size: int) : Result<unit, string> =
    if opcode = WL_POINTER_OP_SET_CURSOR && size = 24 then
        Ok ()
    elif opcode = WL_POINTER_OP_RELEASE && size = 8 then
        freeObj srv objId true
        Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "pointer_invalid_request"

let private handleKeyboard (srv: WaylandServer) (objId: uint32) (opcode: uint16) (size: int) : Result<unit, string> =
    if opcode = WL_KEYBOARD_OP_RELEASE && size = 8 then
        freeObj srv objId true
        Ok ()
    else
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "keyboard_invalid_request"

let private handleDataDeviceManager (srv: WaylandServer) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = 0us && size = 12 then
        let newId = readU32Le msg (off + 8)
        match allocObj srv newId ObjDataSource 3u with
        | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
        | Ok () -> Ok ()
    elif opcode = 1us && size = 16 then
        let newId = readU32Le msg (off + 8)
        match allocObj srv newId ObjDataDevice 3u with
        | Error e -> failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT e
        | Ok () -> Ok ()
    else
        Ok ()

let private handleDataDevice (srv: WaylandServer) (objId: uint32) (opcode: uint16) (size: int) : Result<unit, string> =
    if opcode = 2us && size = 8 then
        freeObj srv objId true
    Ok ()

let private handleDataSource (srv: WaylandServer) (objId: uint32) (opcode: uint16) (size: int) : Result<unit, string> =
    if opcode = 1us && size = 8 then
        freeObj srv objId true
    Ok ()

// ============================================================================
// Wire dispatch & RWL1 session integration
// ============================================================================

let private dispatchMessage (srv: WaylandServer) (msg: byte[]) (off: int) (size: int) (objId: uint32) (opcode: uint16) : Result<unit, string> =
    let idx = findObjIdx srv objId
    if idx < 0 then
        failProtocol srv objId WL_DISPLAY_ERR_INVALID_OBJECT "unknown_object"
    else
        match srv.Objects.[idx].Kind with
        | ObjDisplay -> handleDisplay srv opcode msg off size
        | ObjRegistry -> handleRegistry srv objId opcode msg off size
        | ObjCompositor -> handleCompositor srv objId opcode msg off size
        | ObjRegion -> handleRegion srv objId opcode size
        | ObjSubcompositor -> handleSubcompositor srv objId opcode msg off size
        | ObjSubsurface -> handleSubsurface srv objId opcode size
        | ObjShm -> handleShm srv objId opcode msg off size
        | ObjShmPool -> handleShmPool srv objId opcode msg off size
        | ObjBuffer -> handleBuffer srv objId opcode size
        | ObjSurface -> handleSurface srv objId opcode msg off size
        | ObjXdgWmBase -> handleXdgWmBase srv objId opcode msg off size
        | ObjXdgPositioner -> handleXdgPositioner srv objId opcode msg off size
        | ObjXdgSurface -> handleXdgSurface srv objId opcode msg off size
        | ObjXdgToplevel -> handleXdgToplevel srv objId opcode msg off size
        | ObjXdgPopup -> handleXdgPopup srv objId opcode msg off size
        | ObjXdgDecorationManager -> handleXdgDecorationManager srv objId opcode msg off size
        | ObjXdgToplevelDecoration -> handleXdgToplevelDecoration srv objId opcode msg off size
        | ObjSeat -> handleSeat srv objId opcode msg off size
        | ObjPointer -> handlePointer srv objId opcode size
        | ObjKeyboard -> handleKeyboard srv objId opcode size
        | ObjDataDeviceManager -> handleDataDeviceManager srv objId opcode msg off size
        | ObjDataDevice -> handleDataDevice srv objId opcode size
        | ObjDataSource -> handleDataSource srv objId opcode size
        | ObjOutput
        | ObjCallback
        | ObjNone ->
            failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "object_accepts_no_requests"

let private ensureWireCap (srv: WaylandServer) (extra: int) : bool =
    if extra < 0 || extra > MAX_WIRE_BUF_BYTES - srv.WireLen then false
    else
        let needed = srv.WireLen + extra
        if needed > srv.WireBuf.Length then
            let mutable nextLen = srv.WireBuf.Length
            if nextLen < 256 then nextLen <- 256
            while nextLen < needed do
                let doubled = nextLen * 2
                nextLen <- if doubled > nextLen && doubled <= MAX_WIRE_BUF_BYTES then doubled else MAX_WIRE_BUF_BYTES
            let grown = Array.zeroCreate<byte> nextLen
            if srv.WireLen > 0 then
                copyBytes srv.WireBuf 0 grown 0 srv.WireLen
            srv.WireBuf <- grown
        true

let private feedWireBytes (srv: WaylandServer) (data: byte[]) : Result<unit, string> =
    if data.Length = 0 then Ok ()
    elif not (ensureWireCap srv data.Length) then
        srv.WireLen <- 0
        failProtocol srv WL_DISPLAY_ID WL_DISPLAY_ERR_NO_MEMORY "wire_buffer_overflow"
    else
        copyBytes data 0 srv.WireBuf srv.WireLen data.Length
        srv.WireLen <- srv.WireLen + data.Length
        let buf = srv.WireBuf
        let total = srv.WireLen
        let mutable pos = 0
        let mutable errOpt : string option = None
        let mutable go = true
        while go && total - pos >= 8 do
            let objId = readU32Le buf pos
            let sizeAndOp = readU32Le buf (pos + 4)
            let msgSize = int (sizeAndOp >>> 16)
            let opcode = uint16 (sizeAndOp &&& 0xFFFFu)
            if msgSize < 8 || (msgSize &&& 3) <> 0 || msgSize > MAX_MESSAGE_BYTES then
                errOpt <- Some "wire_bad_message_size"
                failProtocol srv objId WL_DISPLAY_ERR_INVALID_METHOD "wire_bad_message_size" |> ignore
                go <- false
            elif total - pos < msgSize then
                go <- false
            else
                match dispatchMessage srv buf pos msgSize objId opcode with
                | Error e ->
                    errOpt <- Some e
                    go <- false
                | Ok () ->
                    pos <- pos + msgSize
        let rem = total - pos
        if errOpt.IsSome then
            srv.WireLen <- 0
            Error errOpt.Value
        else
            if pos > 0 && rem > 0 then
                copyBytes buf pos buf 0 rem
            srv.WireLen <- rem
            Ok ()

let private applyServerSideShm (srv: WaylandServer) (frame: HvVsock.Rwl1Frame) : Result<unit, string> =
    match frame with
    | HvVsock.Rwl1Wire data ->
        feedWireBytes srv data
    | HvVsock.Rwl1ShmCreate (poolId, size) ->
        if poolId = 0u || size = 0u || uint64 size > uint64 MAX_POOL_BYTES then
            failProtocol srv WL_DISPLAY_ID WL_DISPLAY_ERR_INVALID_METHOD "shm_create_invalid"
        else
            let existingIdx = findPoolIdx srv poolId
            if existingIdx >= 0 && srv.Pools.[existingIdx].HasShmCreate then
                failProtocol srv poolId WL_DISPLAY_ERR_INVALID_OBJECT "shm_create_duplicate"
            elif existingIdx >= 0 && srv.Pools.[existingIdx].HasCreatePool && srv.Pools.[existingIdx].DeclaredSize <> size then
                failProtocol srv poolId WL_DISPLAY_ERR_INVALID_METHOD "shm_create_size_mismatch"
            else
                let pidx = allocOrGetPool srv poolId
                if pidx < 0 then
                    failProtocol srv WL_DISPLAY_ID WL_DISPLAY_ERR_NO_MEMORY "shm_pool_table_full"
                else
                    let p = srv.Pools.[pidx]
                    p.ShmSize <- size
                    p.HasShmCreate <- true
                    Ok ()
    | HvVsock.Rwl1ShmData (_, _, _) ->
        // Pixel bytes are stored in srv.Rwl1 by HvVsock.rwl1Feed.
        Ok ()
    | HvVsock.Rwl1ShmResize (poolId, newSize) ->
        if poolId = 0u || newSize = 0u || uint64 newSize > uint64 MAX_POOL_BYTES then
            failProtocol srv poolId WL_DISPLAY_ERR_INVALID_METHOD "shm_resize_invalid"
        else
            let pidx = findPoolIdx srv poolId
            if pidx < 0 || not srv.Pools.[pidx].HasShmCreate then
                failProtocol srv poolId WL_DISPLAY_ERR_INVALID_OBJECT "shm_resize_missing_pool"
            else
                let p = srv.Pools.[pidx]
                if newSize < p.ShmSize then
                    failProtocol srv poolId WL_DISPLAY_ERR_INVALID_METHOD "shm_resize_shrink"
                else
                    p.ShmSize <- newSize
                    Ok ()
    | HvVsock.Rwl1ShmClose poolId ->
        let pidx = findPoolIdx srv poolId
        if pidx >= 0 then
            let p = srv.Pools.[pidx]
            p.HasShmCreate <- false
            p.ShmSize <- 0u
            maybeReleasePoolLink p
        Ok ()

let feedRwl1Bytes (srv: WaylandServer) (chunk: byte[]) (off: int) (len: int) : Result<unit, string> =
    match HvVsock.rwl1Feed srv.Rwl1 chunk off len with
    | Error e ->
        let msg = HvVsock.rwl1ErrorText e
        srv.ErrorCount <- srv.ErrorCount + 1
        srv.LastError <- Some msg
        Error msg
    | Ok frames ->
        let mutable i = 0
        let mutable errOpt : string option = None
        while i < frames.Length && errOpt.IsNone do
            match applyServerSideShm srv frames.[i] with
            | Error e -> errOpt <- Some e
            | Ok () -> i <- i + 1
        match errOpt with
        | Some e -> Error e
        | None -> Ok ()

let feedRwl1Frame (srv: WaylandServer) (frame: HvVsock.Rwl1Frame) : Result<unit, string> =
    let encodedOpt =
        match frame with
        | HvVsock.Rwl1Wire data -> HvVsock.encodeRwl1Wire data
        | HvVsock.Rwl1ShmCreate (poolId, size) -> HvVsock.encodeRwl1ShmCreate poolId size
        | HvVsock.Rwl1ShmData (poolId, offset, data) -> HvVsock.encodeRwl1ShmData poolId offset data
        | HvVsock.Rwl1ShmResize (poolId, newSize) -> HvVsock.encodeRwl1ShmResize poolId newSize
        | HvVsock.Rwl1ShmClose poolId -> HvVsock.encodeRwl1ShmClose poolId
    match encodedOpt with
    | None ->
        let msg = "rwl1_encode_failed"
        srv.ErrorCount <- srv.ErrorCount + 1
        srv.LastError <- Some msg
        Error msg
    | Some bytes ->
        feedRwl1Bytes srv bytes 0 bytes.Length
