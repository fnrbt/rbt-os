module WaylandWire

// Wayland core (wayland.xml), xdg-shell v3, decorations and viewporter.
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
let GLOBAL_VIEWPORTER = 9u
let GLOBAL_LINUX_DMABUF = 10u // Advertised only by a host-selected DMA server.

let VER_COMPOSITOR = 4u
let VER_SHM = 1u
let VER_SUBCOMPOSITOR = 1u
let VER_XDG_WM_BASE = 3u
let VER_SEAT = 5u
let VER_OUTPUT = 2u
let VER_DATA_DEVICE_MANAGER = 3u
let VER_XDG_DECORATION_MANAGER = 1u
let VER_VIEWPORTER = 1u
let VER_LINUX_DMABUF = 3u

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

// Stable viewporter.xml v1
let WP_VIEWPORTER_OP_DESTROY = 0us
let WP_VIEWPORTER_OP_GET_VIEWPORT = 1us
let WP_VIEWPORTER_ERR_VIEWPORT_EXISTS = 0u
let WP_VIEWPORT_OP_DESTROY = 0us
let WP_VIEWPORT_OP_SET_SOURCE = 1us
let WP_VIEWPORT_OP_SET_DESTINATION = 2us
let WP_VIEWPORT_ERR_BAD_VALUE = 0u
let WP_VIEWPORT_ERR_BAD_SIZE = 1u
let WP_VIEWPORT_ERR_OUT_OF_BUFFER = 2u
let WP_VIEWPORT_ERR_NO_SURFACE = 3u

// linux-dmabuf-unstable-v1.xml v3
let ZWP_LINUX_DMABUF_OP_DESTROY = 0us
let ZWP_LINUX_DMABUF_OP_CREATE_PARAMS = 1us
let ZWP_LINUX_DMABUF_EV_FORMAT = 0us
let ZWP_LINUX_DMABUF_EV_MODIFIER = 1us
let ZWP_LINUX_BUFFER_PARAMS_OP_DESTROY = 0us
let ZWP_LINUX_BUFFER_PARAMS_OP_ADD = 1us
let ZWP_LINUX_BUFFER_PARAMS_OP_CREATE = 2us
let ZWP_LINUX_BUFFER_PARAMS_OP_CREATE_IMMED = 3us
let ZWP_LINUX_BUFFER_PARAMS_ERR_ALREADY_USED = 0u
let ZWP_LINUX_BUFFER_PARAMS_ERR_PLANE_IDX = 1u
let ZWP_LINUX_BUFFER_PARAMS_ERR_PLANE_SET = 2u
let ZWP_LINUX_BUFFER_PARAMS_ERR_INCOMPLETE = 3u
let ZWP_LINUX_BUFFER_PARAMS_ERR_INVALID_FORMAT = 4u
let ZWP_LINUX_BUFFER_PARAMS_ERR_INVALID_DIMENSIONS = 5u
let ZWP_LINUX_BUFFER_PARAMS_ERR_OUT_OF_BOUNDS = 6u
let ZWP_LINUX_BUFFER_PARAMS_ERR_INVALID_WL_BUFFER = 7u

// An fd takes no wire bytes. The guest shim appends the virtio resource id it
// resolved from that fd, so add is 32 bytes here instead of 28.
let ZWP_LINUX_BUFFER_PARAMS_ADD_SIZE = 32

let DRM_FORMAT_ABGR8888 = 0x34324241u // AB24
let DRM_FORMAT_XBGR8888 = 0x34324258u // XB24
let DRM_FORMAT_MOD_LINEAR_HI = 0u
let DRM_FORMAT_MOD_LINEAR_LO = 0u
let DRM_FORMAT_MOD_INVALID_HI = 0x00FFFFFFu
let DRM_FORMAT_MOD_INVALID_LO = 0xFFFFFFFFu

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

let MAX_STRING_BYTES = 4096

// ============================================================================
// Pure LE / UTF-8 / Wayland wire helpers
// ============================================================================

let readU32Le (buf: byte[]) (off: int) : uint32 =
    let b0 = uint32 (int buf.[off] &&& 0xFF)
    let b1 = uint32 (int buf.[off + 1] &&& 0xFF)
    let b2 = uint32 (int buf.[off + 2] &&& 0xFF)
    let b3 = uint32 (int buf.[off + 3] &&& 0xFF)
    b0 ||| (b1 <<< 8) ||| (b2 <<< 16) ||| (b3 <<< 24)

let readI32Le (buf: byte[]) (off: int) : int =
    int (readU32Le buf off)

let private writeU32Le (dst: byte[]) (off: int) (v: uint32) : unit =
    dst.[off] <- byte (v &&& 0xFFu)
    dst.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    dst.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    dst.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private writeI32Le (dst: byte[]) (off: int) (v: int) : unit =
    writeU32Le dst off (uint32 v)

let copyBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
    let mutable i = 0
    while i < len do
        dst.[dstOff + i] <- src.[srcOff + i]
        i <- i + 1

let private align4 (n: int) : int =
    (n + 3) &&& ~~~3

let readHeader (buf: byte[]) (off: int) : struct (uint32 * int * uint16) =
    let sizeAndOp = readU32Le buf (off + 4)
    struct (readU32Le buf off, int (sizeAndOp >>> 16), uint16 (sizeAndOp &&& 0xFFFFu))

// Telemetry only: count complete commit-shaped requests, without an object table.
let countSurfaceCommits (data: byte[]) : int =
    let mutable count = 0
    let mutable off = 0
    let mutable go = true
    while go && data.Length - off >= 8 do
        let struct (objId, size, opcode) = readHeader data off
        if size < 8 || size > data.Length - off then
            go <- false
        else
            if objId <> 0u && opcode = WL_SURFACE_OP_COMMIT && size = 8 then
                count <- count + 1
            off <- off + size
    count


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

let readWlString (msg: byte[]) (off: int) (msgEnd: int) : Result<struct (string * int), string> =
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

let encodeDmabufFormat (dmabufId: uint32) (format: uint32) : byte[] =
    let out = Array.zeroCreate<byte> 12
    writeHeader out dmabufId 12 ZWP_LINUX_DMABUF_EV_FORMAT
    writeU32Le out 8 format
    out

let encodeDmabufModifier (dmabufId: uint32) (format: uint32) (modifierHi: uint32) (modifierLo: uint32) : byte[] =
    let out = Array.zeroCreate<byte> 20
    writeHeader out dmabufId 20 ZWP_LINUX_DMABUF_EV_MODIFIER
    writeU32Le out 8 format
    writeU32Le out 12 modifierHi
    writeU32Le out 16 modifierLo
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
