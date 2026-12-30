#load "../lib/wayland/wire.fs"
#load "../lib/wayland/wayland.fs"
#load "../services/virtualization/hv_vsock.fs"
#load "../services/virtualization/hv_wayland.fs"

open HvVsock
open WaylandWire
open Wayland
open HvWayland

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let checkEq (name: string) (expected: 'T) (actual: 'T) =
    if expected = actual then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s (expected %A, got %A)" name expected actual

// ============================================================================
// Test wire encoding / decoding helpers
// ============================================================================

let rdU32 (b: byte[]) (off: int) : uint32 =
    uint32 (int b.[off] &&& 0xFF)
    ||| (uint32 (int b.[off + 1] &&& 0xFF) <<< 8)
    ||| (uint32 (int b.[off + 2] &&& 0xFF) <<< 16)
    ||| (uint32 (int b.[off + 3] &&& 0xFF) <<< 24)

let rdI32 (b: byte[]) (off: int) : int = int (rdU32 b off)

let wrU32 (b: byte[]) (off: int) (v: uint32) =
    b.[off] <- byte (v &&& 0xFFu)
    b.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    b.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    b.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let wrI32 (b: byte[]) (off: int) (v: int) = wrU32 b off (uint32 v)

let align4 (n: int) = (n + 3) &&& ~~~3

let wlStrBytes (s: string) : byte[] =
    let u = utf8Encode s
    let slen = u.Length + 1
    let padded = align4 slen
    let out = Array.zeroCreate<byte> (4 + padded)
    wrU32 out 0 (uint32 slen)
    for i = 0 to u.Length - 1 do
        out.[4 + i] <- u.[i]
    out

let rdWlStr (b: byte[]) (off: int) : string * int =
    let slen = int (rdU32 b off)
    let padded = align4 slen
    match utf8Decode b (off + 4) (slen - 1) with
    | Ok s -> s, off + 4 + padded
    | Error e -> failwithf "bad wl string: %s" e

let mkMsg (objId: uint32) (op: uint16) (payload: byte[]) : byte[] =
    let size = 8 + payload.Length
    let out = Array.zeroCreate<byte> size
    wrU32 out 0 objId
    wrU32 out 4 ((uint32 size <<< 16) ||| uint32 op)
    for i = 0 to payload.Length - 1 do
        out.[8 + i] <- payload.[i]
    out

let mkU32Args (args: uint32[]) : byte[] =
    let out = Array.zeroCreate<byte> (args.Length * 4)
    for i = 0 to args.Length - 1 do
        wrU32 out (i * 4) args.[i]
    out

let mkBindMsg (regId: uint32) (name: uint32) (iface: string) (ver: uint32) (newId: uint32) : byte[] =
    let s = wlStrBytes iface
    let payload = Array.zeroCreate<byte> (4 + s.Length + 8)
    wrU32 payload 0 name
    for i = 0 to s.Length - 1 do
        payload.[4 + i] <- s.[i]
    wrU32 payload (4 + s.Length) ver
    wrU32 payload (8 + s.Length) newId
    mkMsg regId WL_REGISTRY_OP_BIND payload

let unwrapRwl1Wire (frame: byte[]) : uint32 * uint16 * byte[] =
    check "rwl1 magic" (rdU32 frame 0 = RWL1_MAGIC)
    let ft = uint16 (int frame.[4] ||| (int frame.[5] <<< 8))
    checkEq "rwl1 frame type wire" RWL1_FRAME_WIRE ft
    let plen = int (rdU32 frame 8)
    let payload = Array.sub frame RWL1_HEADER_SIZE plen
    let objId = rdU32 payload 0
    let sizeOp = rdU32 payload 4
    let sz = int (sizeOp >>> 16)
    let op = uint16 (sizeOp &&& 0xFFFFu)
    checkEq "wl event size matches payload" plen sz
    objId, op, payload

let decodeAllOutEvents (srv: HvWayland.Session) : (uint32 * uint16 * byte[])[] =
    drainOutFrames srv |> Array.map unwrapRwl1Wire

let sendWire (srv: HvWayland.Session) (msg: byte[]) : Result<unit, string> =
    match encodeRwl1Wire msg with
    | None -> Error "encode_failed"
    | Some f -> feedRwl1Bytes srv f 0 f.Length

let mkDefaultMarking () : Rwl1Marking =
    { Label = "linux-test"
      AccentRgb = 0x3A82F6u
      ForceSsd = true }

let makePattern4x4 () : byte[] =
    let px = Array.zeroCreate<byte> (4 * 4 * 4)
    for y = 0 to 3 do
        for x = 0 to 3 do
            let off = (y * 4 + x) * 4
            // Distinct ARGB8888 (little-endian BGRA byte order) per pixel
            px.[off + 0] <- byte (x * 60 + 10) // B
            px.[off + 1] <- byte (y * 55 + 20) // G
            px.[off + 2] <- byte ((x + y) * 35 + 30) // R
            px.[off + 3] <- 0xFFuy // A
    px

let expectOk (name: string) (r: Result<unit, string>) =
    match r with
    | Ok () -> passed <- passed + 1
    | Error e ->
        failed <- failed + 1
        printfn "FAIL: %s (unexpected error: %s)" name e

let expectErr (name: string) (r: Result<unit, string>) =
    match r with
    | Error _ -> passed <- passed + 1
    | Ok () ->
        failed <- failed + 1
        printfn "FAIL: %s (expected Error, got Ok)" name

// ============================================================================
// 1. UTF-8 codec checks
// ============================================================================

let utf8RoundTrip (name: string) (s: string) =
    let enc = utf8Encode s
    match utf8Decode enc 0 enc.Length with
    | Ok dec -> checkEq name s dec
    | Error e ->
        failed <- failed + 1
        printfn "FAIL: %s (%s)" name e

utf8RoundTrip "utf8 ascii" "org.gnome.Calculator"
utf8RoundTrip "utf8 empty" ""
utf8RoundTrip "utf8 2-byte" "caf\u00e9"
utf8RoundTrip "utf8 3-byte" "\u2603 snowman"
utf8RoundTrip "utf8 4-byte surrogate" "app \U0001F600!"
check "utf8 rejects embedded nul" (utf8Decode [| 0x41uy; 0x00uy; 0x42uy |] 0 3 |> Result.isError)
check "utf8 rejects overlong" (utf8Decode [| 0xC0uy; 0xAFuy |] 0 2 |> Result.isError)
check "utf8 rejects truncated" (utf8Decode [| 0xE2uy; 0x82uy |] 0 2 |> Result.isError)

// ============================================================================
// 2. Full end-to-end Wayland + xdg-shell + RWL1 client simulation
// ============================================================================

let srv = createDefaultServer (mkDefaultMarking ())

// 2a. wl_display.sync (id 20)
let syncCbId = 20u
expectOk "wl_display.sync" (sendWire srv (mkMsg WL_DISPLAY_ID WL_DISPLAY_OP_SYNC (mkU32Args [| syncCbId |])))
let syncEvs = decodeAllOutEvents srv
checkEq "sync emitted 2 events" 2 syncEvs.Length
let (sObj0, sOp0, _) = syncEvs.[0]
let (sObj1, sOp1, sPay1) = syncEvs.[1]
checkEq "sync cb done obj" syncCbId sObj0
checkEq "sync cb done op" WL_CALLBACK_EV_DONE sOp0
checkEq "sync delete_id obj" WL_DISPLAY_ID sObj1
checkEq "sync delete_id op" WL_DISPLAY_EV_DELETE_ID sOp1
checkEq "sync delete_id value" syncCbId (rdU32 sPay1 8)

// 2b. wl_display.get_registry (id 2)
let regId = 2u
expectOk "get_registry" (sendWire srv (mkMsg WL_DISPLAY_ID WL_DISPLAY_OP_GET_REGISTRY (mkU32Args [| regId |])))
let globals = decodeAllOutEvents srv
checkEq "9 globals advertised" 9 globals.Length
let checkGlobal idx expectedName expectedIface expectedVer =
    let (oid, op, pay) = globals.[idx]
    checkEq (sprintf "global[%d] obj" idx) regId oid
    checkEq (sprintf "global[%d] op" idx) WL_REGISTRY_EV_GLOBAL op
    let name = rdU32 pay 8
    let iface, next = rdWlStr pay 12
    let ver = rdU32 pay next
    checkEq (sprintf "global[%d] name" idx) expectedName name
    checkEq (sprintf "global[%d] iface" idx) expectedIface iface
    checkEq (sprintf "global[%d] ver" idx) expectedVer ver

checkGlobal 0 GLOBAL_COMPOSITOR "wl_compositor" 4u
checkGlobal 1 GLOBAL_SHM "wl_shm" 1u
checkGlobal 2 GLOBAL_SUBCOMPOSITOR "wl_subcompositor" 1u
checkGlobal 3 GLOBAL_XDG_WM_BASE "xdg_wm_base" 3u
checkGlobal 4 GLOBAL_SEAT "wl_seat" 5u
checkGlobal 5 GLOBAL_OUTPUT "wl_output" 2u
checkGlobal 6 GLOBAL_DATA_DEVICE_MANAGER "wl_data_device_manager" 3u
checkGlobal 7 GLOBAL_XDG_DECORATION_MANAGER "zxdg_decoration_manager_v1" 1u
checkGlobal 8 GLOBAL_VIEWPORTER "wp_viewporter" 1u

// 2c. Bind core globals
let compId = 3u
let shmId = 4u
let subcompId = 5u
let wmBaseId = 6u
let seatId = 7u
let outputId = 8u

expectOk "bind wl_compositor" (sendWire srv (mkBindMsg regId GLOBAL_COMPOSITOR "wl_compositor" 4u compId))
checkEq "bind compositor silent" 0 (drainOutFrames srv).Length

expectOk "bind wl_shm" (sendWire srv (mkBindMsg regId GLOBAL_SHM "wl_shm" 1u shmId))
let shmEvs = decodeAllOutEvents srv
checkEq "wl_shm emits 2 formats" 2 shmEvs.Length
checkEq "shm fmt 0 ARGB8888" (shmId, WL_SHM_EV_FORMAT, WL_SHM_FORMAT_ARGB8888) (let o, p, d = shmEvs.[0] in o, p, rdU32 d 8)
checkEq "shm fmt 1 XRGB8888" (shmId, WL_SHM_EV_FORMAT, WL_SHM_FORMAT_XRGB8888) (let o, p, d = shmEvs.[1] in o, p, rdU32 d 8)

expectOk "bind wl_subcompositor" (sendWire srv (mkBindMsg regId GLOBAL_SUBCOMPOSITOR "wl_subcompositor" 1u subcompId))
checkEq "bind subcompositor silent" 0 (drainOutFrames srv).Length

expectOk "bind xdg_wm_base" (sendWire srv (mkBindMsg regId GLOBAL_XDG_WM_BASE "xdg_wm_base" 2u wmBaseId))
checkEq "bind xdg_wm_base silent" 0 (drainOutFrames srv).Length

// A real v1 libwayland client need not install handlers for any later events.
expectOk "bind v1 seat" (sendWire srv (mkBindMsg regId GLOBAL_SEAT "wl_seat" 1u 901u))
expectOk "bind v1 output" (sendWire srv (mkBindMsg regId GLOBAL_OUTPUT "wl_output" 1u 902u))
checkEq "v1 seat and output event set"
    [| (901u, WL_SEAT_EV_CAPABILITIES); (902u, WL_OUTPUT_EV_GEOMETRY); (902u, WL_OUTPUT_EV_MODE) |]
    (decodeAllOutEvents srv |> Array.map (fun (id, op, _) -> id, op))

expectOk "bind wl_seat" (sendWire srv (mkBindMsg regId GLOBAL_SEAT "wl_seat" 5u seatId))
let seatEvs = decodeAllOutEvents srv
checkEq "wl_seat emits caps + name" 2 seatEvs.Length
let (stO0, stP0, stD0) = seatEvs.[0]
let (stO1, stP1, stD1) = seatEvs.[1]
checkEq "seat caps" (seatId, WL_SEAT_EV_CAPABILITIES, 3u) (stO0, stP0, rdU32 stD0 8)
let seatName, _ = rdWlStr stD1 8
checkEq "seat name" (seatId, WL_SEAT_EV_NAME, "seat0") (stO1, stP1, seatName)

expectOk "bind wl_output" (sendWire srv (mkBindMsg regId GLOBAL_OUTPUT "wl_output" 2u outputId))
let outEvs = decodeAllOutEvents srv
checkEq "wl_output emits geometry, mode, scale, done" 4 outEvs.Length
let (o0, op0, d0) = outEvs.[0]
checkEq "output geometry hdr" (outputId, WL_OUTPUT_EV_GEOMETRY) (o0, op0)
let makeStr, pMakeEnd = rdWlStr d0 28
let modelStr, _ = rdWlStr d0 pMakeEnd
checkEq "output make" "rbt-os" makeStr
checkEq "output model" "Virtual" modelStr
let (o1, op1, d1) = outEvs.[1]
checkEq "output mode hdr" (outputId, WL_OUTPUT_EV_MODE) (o1, op1)
checkEq "output mode flags" (WL_OUTPUT_MODE_CURRENT ||| WL_OUTPUT_MODE_PREFERRED) (rdU32 d1 8)
checkEq "output mode width" 1280 (rdI32 d1 12)
checkEq "output mode height" 800 (rdI32 d1 16)
checkEq "output mode refresh" 60000 (rdI32 d1 20)
let (o2, op2, d2) = outEvs.[2]
checkEq "output scale" (outputId, WL_OUTPUT_EV_SCALE, 1) (o2, op2, rdI32 d2 8)
let (o3, op3, _) = outEvs.[3]
checkEq "output done" (outputId, WL_OUTPUT_EV_DONE) (o3, op3)

// 2d. xdg_wm_base ping/pong
match queuePing srv.Protocol wmBaseId with
| None ->
    failed <- failed + 1
    printfn "FAIL: queuePing returned None"
| Some pingSerial ->
    let pingEvs = decodeAllOutEvents srv
    checkEq "ping event count" 1 pingEvs.Length
    let (po, pop, pd) = pingEvs.[0]
    checkEq "ping event" (wmBaseId, XDG_WM_BASE_EV_PING, pingSerial) (po, pop, rdU32 pd 8)
    expectOk "pong" (sendWire srv (mkMsg wmBaseId XDG_WM_BASE_OP_PONG (mkU32Args [| pingSerial |])))
    checkEq "last pong serial" pingSerial srv.Protocol.LastPongSerial

// 2e. Create SHM pool (normal order: SHM_CREATE -> SHM_DATA -> wl_shm.create_pool)
let poolId = 10u
let pixels = makePattern4x4 ()
let poolSize = uint32 pixels.Length // 64 bytes (4x4 ARGB8888)
expectOk "RWL1 SHM_CREATE" (feedRwl1Frame srv (Rwl1ShmCreate (poolId, poolSize)))
expectOk "RWL1 SHM_DATA" (feedRwl1Frame srv (Rwl1ShmData (poolId, 0u, pixels)))
expectOk "wl_shm.create_pool" (sendWire srv (mkMsg shmId WL_SHM_OP_CREATE_POOL (mkU32Args [| poolId; poolSize |])))

// 2f. create_buffer (4x4, stride 16, ARGB8888)
let bufId = 11u
expectOk "create_buffer" (sendWire srv (mkMsg poolId WL_SHM_POOL_OP_CREATE_BUFFER (mkU32Args [| bufId; 0u; 4u; 4u; 16u; WL_SHM_FORMAT_ARGB8888 |])))

// 2g. create_surface, region, subsurface stub, xdg_surface, xdg_toplevel
let surfId = 12u
let childSurfId = 13u
let regionId = 14u
let subsurfId = 15u
let xdgSurfId = 16u
let toplevelId = 17u
let posId = 18u

expectOk "create_surface" (sendWire srv (mkMsg compId WL_COMPOSITOR_OP_CREATE_SURFACE (mkU32Args [| surfId |])))
expectOk "create_surface child" (sendWire srv (mkMsg compId WL_COMPOSITOR_OP_CREATE_SURFACE (mkU32Args [| childSurfId |])))
expectOk "create_region" (sendWire srv (mkMsg compId WL_COMPOSITOR_OP_CREATE_REGION (mkU32Args [| regionId |])))
expectOk "region.add" (sendWire srv (mkMsg regionId WL_REGION_OP_ADD (mkU32Args [| 0u; 0u; 4u; 4u |])))
expectOk "region.subtract" (sendWire srv (mkMsg regionId WL_REGION_OP_SUBTRACT (mkU32Args [| 0u; 0u; 1u; 1u |])))
expectOk "get_subsurface" (sendWire srv (mkMsg subcompId WL_SUBCOMPOSITOR_OP_GET_SUBSURFACE (mkU32Args [| subsurfId; childSurfId; surfId |])))
expectOk "subsurface.set_position" (sendWire srv (mkMsg subsurfId WL_SUBSURFACE_OP_SET_POSITION (mkU32Args [| 1u; 2u |])))
expectOk "subsurface.set_desync" (sendWire srv (mkMsg subsurfId WL_SUBSURFACE_OP_SET_DESYNC [||]))
expectOk "subsurface.destroy" (sendWire srv (mkMsg subsurfId WL_SUBSURFACE_OP_DESTROY [||]))
checkEq "subsurface destroy delete_id" 1 (drainOutFrames srv).Length

expectOk "create_positioner" (sendWire srv (mkMsg wmBaseId XDG_WM_BASE_OP_CREATE_POSITIONER (mkU32Args [| posId |])))
expectOk "positioner.destroy" (sendWire srv (mkMsg posId XDG_POSITIONER_OP_DESTROY [||]))
drainOutFrames srv |> ignore

expectOk "get_xdg_surface" (sendWire srv (mkMsg wmBaseId XDG_WM_BASE_OP_GET_XDG_SURFACE (mkU32Args [| xdgSurfId; surfId |])))
expectOk "get_toplevel" (sendWire srv (mkMsg xdgSurfId XDG_SURFACE_OP_GET_TOPLEVEL (mkU32Args [| toplevelId |])))

let initCfgEvs = decodeAllOutEvents srv
checkEq "get_toplevel emits toplevel.configure + xdg_surface.configure" 2 initCfgEvs.Length
let (tcO, tcOp, tcD) = initCfgEvs.[0]
checkEq "toplevel.configure hdr" (toplevelId, XDG_TOPLEVEL_EV_CONFIGURE) (tcO, tcOp)
checkEq "toplevel.configure width" 1280 (rdI32 tcD 8)
checkEq "toplevel.configure height" 800 (rdI32 tcD 12)
checkEq "toplevel.configure states len" 4u (rdU32 tcD 16)
checkEq "toplevel.configure activated state" XDG_TOPLEVEL_STATE_ACTIVATED (rdU32 tcD 20)
let (scO, scOp, scD) = initCfgEvs.[1]
checkEq "xdg_surface.configure hdr" (xdgSurfId, XDG_SURFACE_EV_CONFIGURE) (scO, scOp)
let serial1 = rdU32 scD 8
check "serial1 nonzero" (serial1 > 0u)

// 2h. set_title "Calculator", set_app_id "org.gnome.Calculator", min/max size, window geometry
expectOk "set_title" (sendWire srv (mkMsg toplevelId XDG_TOPLEVEL_OP_SET_TITLE (wlStrBytes "Calculator")))
expectOk "set_app_id" (sendWire srv (mkMsg toplevelId XDG_TOPLEVEL_OP_SET_APP_ID (wlStrBytes "org.gnome.Calculator")))
expectOk "set_min_size" (sendWire srv (mkMsg toplevelId XDG_TOPLEVEL_OP_SET_MIN_SIZE (mkU32Args [| 100u; 80u |])))
expectOk "set_max_size" (sendWire srv (mkMsg toplevelId XDG_TOPLEVEL_OP_SET_MAX_SIZE (mkU32Args [| 1920u; 1080u |])))
expectOk "set_window_geometry" (sendWire srv (mkMsg xdgSurfId XDG_SURFACE_OP_SET_WINDOW_GEOMETRY (mkU32Args [| 0u; 0u; 4u; 4u |])))

// 2i. Empty initial commit -> emits toplevel.configure + xdg_surface.configure
expectOk "initial empty commit" (sendWire srv (mkMsg surfId WL_SURFACE_OP_COMMIT [||]))
let emptyCfgEvs = decodeAllOutEvents srv
checkEq "empty commit emits toplevel.configure + xdg_surface.configure" 2 emptyCfgEvs.Length
let (ec0O, ec0Op, _) = emptyCfgEvs.[0]
let (ec1O, ec1Op, ec1D) = emptyCfgEvs.[1]
checkEq "empty commit toplevel.configure hdr" (toplevelId, XDG_TOPLEVEL_EV_CONFIGURE) (ec0O, ec0Op)
checkEq "empty commit xdg_surface.configure hdr" (xdgSurfId, XDG_SURFACE_EV_CONFIGURE) (ec1O, ec1Op)
let serial2 = rdU32 ec1D 8
check "serial2 > serial1" (serial2 > serial1)

// Second empty commit should NOT re-emit initial configure
expectOk "second empty commit" (sendWire srv (mkMsg surfId WL_SURFACE_OP_COMMIT [||]))
checkEq "second empty commit silent" 0 (drainOutFrames srv).Length

// 2j. ack_configure
expectOk "ack_configure" (sendWire srv (mkMsg xdgSurfId XDG_SURFACE_OP_ACK_CONFIGURE (mkU32Args [| serial2 |])))

// 2k. attach + damage + damage_buffer + opaque/input region + scale + frame + commit
let frameCbId = 30u
expectOk "set_opaque_region" (sendWire srv (mkMsg surfId WL_SURFACE_OP_SET_OPAQUE_REGION (mkU32Args [| regionId |])))
expectOk "set_input_region" (sendWire srv (mkMsg surfId WL_SURFACE_OP_SET_INPUT_REGION (mkU32Args [| regionId |])))
expectOk "set_buffer_scale" (sendWire srv (mkMsg surfId WL_SURFACE_OP_SET_BUFFER_SCALE (mkU32Args [| 1u |])))
expectOk "attach" (sendWire srv (mkMsg surfId WL_SURFACE_OP_ATTACH (mkU32Args [| bufId; 0u; 0u |])))
expectOk "damage" (sendWire srv (mkMsg surfId WL_SURFACE_OP_DAMAGE (mkU32Args [| 0u; 0u; 4u; 4u |])))
expectOk "damage_buffer" (sendWire srv (mkMsg surfId WL_SURFACE_OP_DAMAGE_BUFFER (mkU32Args [| 0u; 0u; 4u; 4u |])))
expectOk "frame" (sendWire srv (mkMsg surfId WL_SURFACE_OP_FRAME (mkU32Args [| frameCbId |])))
expectOk "commit" (sendWire srv (mkMsg surfId WL_SURFACE_OP_COMMIT [||]))

let commitEvs = decodeAllOutEvents srv
checkEq "commit emits release + callback.done + delete_id" 3 commitEvs.Length
checkEq "wl_buffer.release" (bufId, WL_BUFFER_EV_RELEASE) (let o, p, _ = commitEvs.[0] in o, p)
checkEq "wl_callback.done" (frameCbId, WL_CALLBACK_EV_DONE) (let o, p, _ = commitEvs.[1] in o, p)
checkEq "delete_id for frame cb" (WL_DISPLAY_ID, WL_DISPLAY_EV_DELETE_ID, frameCbId) (let o, p, d = commitEvs.[2] in o, p, rdU32 d 8)

match takeCommittedFrame srv.Protocol with
| None ->
    failed <- failed + 1
    printfn "FAIL: expected CommittedFrame"
| Some cf ->
    checkEq "cf.SurfaceId" surfId cf.SurfaceId
    checkEq "cf.Width" 4 cf.Width
    checkEq "cf.Height" 4 cf.Height
    checkEq "cf.Stride" 16 cf.Stride
    checkEq "cf.Format" WL_SHM_FORMAT_ARGB8888 cf.Format
    checkEq "cf.Title" "Calculator" cf.Title
    checkEq "cf.AppId" "org.gnome.Calculator" cf.AppId
    checkEq "cf.Offset" 0 cf.Offset
    checkEq "cf.Pixels exact match" pixels cf.Pixels
    // Mutate SHM pool after commit and verify snapshot isolation
    let zeroes = Array.zeroCreate<byte> pixels.Length
    expectOk "overwrite pool after commit" (feedRwl1Frame srv (Rwl1ShmData (poolId, 0u, zeroes)))
    checkEq "snapshot immutable after pool write" pixels cf.Pixels

// 2l. Reverse SHM order: wl_shm.create_pool BEFORE RWL1 SHM_CREATE, fed 1 byte at a time
let pool2Id = 40u
let buf2Id = 41u
let pixels2 = Array.init 64 (fun i -> byte ((i * 13 + 7) &&& 0xFF))
let createPool2Frame = encodeRwl1Wire (mkMsg shmId WL_SHM_OP_CREATE_POOL (mkU32Args [| pool2Id; 64u |])) |> Option.get
let mutable byteErr = false
for i = 0 to createPool2Frame.Length - 1 do
    match feedRwl1Bytes srv createPool2Frame i 1 with
    | Ok () -> ()
    | Error _ -> byteErr <- true
check "1-byte streaming wl_shm.create_pool before SHM_CREATE" (not byteErr)
expectOk "create_buffer before SHM_CREATE" (sendWire srv (mkMsg pool2Id WL_SHM_POOL_OP_CREATE_BUFFER (mkU32Args [| buf2Id; 0u; 4u; 4u; 16u; WL_SHM_FORMAT_XRGB8888 |])))
expectOk "late RWL1 SHM_CREATE" (feedRwl1Frame srv (Rwl1ShmCreate (pool2Id, 64u)))
expectOk "late RWL1 SHM_DATA" (feedRwl1Frame srv (Rwl1ShmData (pool2Id, 0u, pixels2)))
expectOk "attach buf2" (sendWire srv (mkMsg surfId WL_SURFACE_OP_ATTACH (mkU32Args [| buf2Id; 0u; 0u |])))
expectOk "commit buf2" (sendWire srv (mkMsg surfId WL_SURFACE_OP_COMMIT [||]))
drainOutFrames srv |> ignore
match takeCommittedFrame srv.Protocol with
| None ->
    failed <- failed + 1
    printfn "FAIL: expected CommittedFrame for reverse SHM order"
| Some cf2 ->
    checkEq "cf2.Format XRGB8888" WL_SHM_FORMAT_XRGB8888 cf2.Format
    checkEq "cf2.Pixels exact match" pixels2 cf2.Pixels

// 2m. pool resize + SHM_RESIZE grow works
expectOk "pool2 resize grow" (sendWire srv (mkMsg pool2Id WL_SHM_POOL_OP_RESIZE (mkU32Args [| 128u |])))
expectOk "SHM_RESIZE grow" (feedRwl1Frame srv (Rwl1ShmResize (pool2Id, 128u)))

// 2n. wl_seat.get_pointer & get_keyboard + input event encoders
let ptrId = 50u
let kbdId = 51u
expectOk "get_pointer" (sendWire srv (mkMsg seatId WL_SEAT_OP_GET_POINTER (mkU32Args [| ptrId |])))
expectOk "get_keyboard" (sendWire srv (mkMsg seatId WL_SEAT_OP_GET_KEYBOARD (mkU32Args [| kbdId |])))
expectOk "pointer.set_cursor" (sendWire srv (mkMsg ptrId WL_POINTER_OP_SET_CURSOR (mkU32Args [| 1u; 0u; 0u; 0u |])))

let pe = encodePointerEnter ptrId 100u surfId (toWlFixed 10) (toWlFixed 20)
checkEq "ptr enter len" 24 pe.Length
checkEq "ptr enter hdr" (ptrId, WL_POINTER_EV_ENTER) (rdU32 pe 0, uint16 (rdU32 pe 4 &&& 0xFFFFu))
checkEq "ptr enter serial" 100u (rdU32 pe 8)
checkEq "ptr enter surf" surfId (rdU32 pe 12)
checkEq "ptr enter x fixed" 2560 (rdI32 pe 16)
checkEq "ptr enter y fixed" 5120 (rdI32 pe 20)

let pl = encodePointerLeave ptrId 101u surfId
checkEq "ptr leave len" 16 pl.Length
checkEq "ptr leave op" WL_POINTER_EV_LEAVE (uint16 (rdU32 pl 4 &&& 0xFFFFu))

let pm = encodePointerMotion ptrId 1234u (toWlFixed 50) (toWlFixed 60)
checkEq "ptr motion len" 20 pm.Length
checkEq "ptr motion time" 1234u (rdU32 pm 8)
checkEq "ptr motion x" (50 <<< 8) (rdI32 pm 12)
checkEq "ptr motion y" (60 <<< 8) (rdI32 pm 16)

let pb = encodePointerButton ptrId 102u 1235u 272u 1u
checkEq "ptr button len" 24 pb.Length
checkEq "ptr button code" 272u (rdU32 pb 16)
checkEq "ptr button state" 1u (rdU32 pb 20)

let pa = encodePointerAxis ptrId 1236u 0u (toWlFixed 15)
checkEq "ptr axis len" 20 pa.Length
checkEq "ptr axis val" (15 <<< 8) (rdI32 pa 16)

let pf = encodePointerFrame ptrId
checkEq "ptr frame len" 8 pf.Length
checkEq "ptr frame op" WL_POINTER_EV_FRAME (uint16 (rdU32 pf 4 &&& 0xFFFFu))

let ke = encodeKeyboardEnter kbdId 200u surfId [| 30u; 48u |]
checkEq "kbd enter len" 28 ke.Length
checkEq "kbd enter arr len" 8u (rdU32 ke 16)
checkEq "kbd enter key0" 30u (rdU32 ke 20)
checkEq "kbd enter key1" 48u (rdU32 ke 24)

let kl = encodeKeyboardLeave kbdId 201u surfId
checkEq "kbd leave len" 16 kl.Length
checkEq "kbd leave op" WL_KEYBOARD_EV_LEAVE (uint16 (rdU32 kl 4 &&& 0xFFFFu))

let kk = encodeKeyboardKey kbdId 202u 1240u 30u 1u
checkEq "kbd key len" 24 kk.Length
checkEq "kbd key code" 30u (rdU32 kk 16)
checkEq "kbd key state" 1u (rdU32 kk 20)

let km = encodeKeyboardModifiers kbdId 203u 1u 0u 2u 0u
checkEq "kbd mods len" 28 km.Length
checkEq "kbd mods depressed" 1u (rdU32 km 12)
checkEq "kbd mods locked" 2u (rdU32 km 20)

let kr = encodeKeyboardRepeatInfo kbdId 25 600
checkEq "kbd repeat len" 16 kr.Length
checkEq "kbd repeat rate" 25 (rdI32 kr 8)
checkEq "kbd repeat delay" 600 (rdI32 kr 12)

// Queue pointer/keyboard events into server outbound RWL1 stream
check "queuePointerEvent" (srv.Protocol.TrySendEvent pm)
check "queueKeyboardEvent" (srv.Protocol.TrySendEvent kk)
let inputEvs = decodeAllOutEvents srv
checkEq "queued input events count" 2 inputEvs.Length
checkEq "queued ptr motion" (ptrId, WL_POINTER_EV_MOTION) (let o, p, _ = inputEvs.[0] in o, p)
checkEq "queued kbd key" (kbdId, WL_KEYBOARD_EV_KEY) (let o, p, _ = inputEvs.[1] in o, p)

// xdg_toplevel.close encoder
let closeEv = encodeXdgToplevelClose toplevelId
checkEq "toplevel close len" 8 closeEv.Length
checkEq "toplevel close op" XDG_TOPLEVEL_EV_CLOSE (uint16 (rdU32 closeEv 4 &&& 0xFFFFu))

// ============================================================================
// 2o. zxdg_decoration_manager_v1 (SSD enforcement)
// ============================================================================

let decoMgrId = 70u
let decoId = 71u
expectOk "bind zxdg_decoration_manager_v1" (sendWire srv (mkBindMsg regId GLOBAL_XDG_DECORATION_MANAGER "zxdg_decoration_manager_v1" 1u decoMgrId))
checkEq "bind deco manager silent" 0 (drainOutFrames srv).Length

expectOk "get_toplevel_decoration" (sendWire srv (mkMsg decoMgrId ZXDG_DECORATION_MANAGER_OP_GET_TOPLEVEL_DECORATION (mkU32Args [| decoId; toplevelId |])))
let decoInitEvs = decodeAllOutEvents srv
checkEq "get_toplevel_decoration emits 1 configure" 1 decoInitEvs.Length
checkEq "deco init configure" (decoId, ZXDG_TOPLEVEL_DECORATION_EV_CONFIGURE, ZXDG_TOPLEVEL_DECORATION_MODE_SERVER_SIDE) (let o, p, d = decoInitEvs.[0] in o, p, rdU32 d 8)

expectOk "deco set_mode CLIENT_SIDE" (sendWire srv (mkMsg decoId ZXDG_TOPLEVEL_DECORATION_OP_SET_MODE (mkU32Args [| ZXDG_TOPLEVEL_DECORATION_MODE_CLIENT_SIDE |])))
let decoCsEvs = decodeAllOutEvents srv
checkEq "set_mode CLIENT_SIDE emits 1 configure" 1 decoCsEvs.Length
checkEq "set_mode CLIENT_SIDE enforced SERVER_SIDE" (decoId, ZXDG_TOPLEVEL_DECORATION_EV_CONFIGURE, ZXDG_TOPLEVEL_DECORATION_MODE_SERVER_SIDE) (let o, p, d = decoCsEvs.[0] in o, p, rdU32 d 8)

expectOk "deco set_mode SERVER_SIDE" (sendWire srv (mkMsg decoId ZXDG_TOPLEVEL_DECORATION_OP_SET_MODE (mkU32Args [| ZXDG_TOPLEVEL_DECORATION_MODE_SERVER_SIDE |])))
let decoSsEvs = decodeAllOutEvents srv
checkEq "set_mode SERVER_SIDE emits 1 configure" 1 decoSsEvs.Length
checkEq "set_mode SERVER_SIDE mode" ZXDG_TOPLEVEL_DECORATION_MODE_SERVER_SIDE (let _, _, d = decoSsEvs.[0] in rdU32 d 8)

expectOk "deco unset_mode" (sendWire srv (mkMsg decoId ZXDG_TOPLEVEL_DECORATION_OP_UNSET_MODE [||]))
let decoUnsetEvs = decodeAllOutEvents srv
checkEq "unset_mode emits 1 configure" 1 decoUnsetEvs.Length
checkEq "unset_mode enforced SERVER_SIDE" (decoId, ZXDG_TOPLEVEL_DECORATION_EV_CONFIGURE, ZXDG_TOPLEVEL_DECORATION_MODE_SERVER_SIDE) (let o, p, d = decoUnsetEvs.[0] in o, p, rdU32 d 8)

expectOk "deco destroy" (sendWire srv (mkMsg decoId ZXDG_TOPLEVEL_DECORATION_OP_DESTROY [||]))
let decoDelEvs = decodeAllOutEvents srv
checkEq "deco destroy emits delete_id" 1 decoDelEvs.Length
checkEq "deco destroy delete_id value" (WL_DISPLAY_ID, WL_DISPLAY_EV_DELETE_ID, decoId) (let o, p, d = decoDelEvs.[0] in o, p, rdU32 d 8)

// Invalid decoration requests (fail-closed)
expectErr "deco bad toplevel unknown" (sendWire srv (mkMsg decoMgrId ZXDG_DECORATION_MANAGER_OP_GET_TOPLEVEL_DECORATION (mkU32Args [| 72u; 999u |])))
drainOutFrames srv |> ignore
expectErr "deco bad toplevel wrong kind" (sendWire srv (mkMsg decoMgrId ZXDG_DECORATION_MANAGER_OP_GET_TOPLEVEL_DECORATION (mkU32Args [| 73u; surfId |])))
drainOutFrames srv |> ignore
expectOk "deco re-acquire" (sendWire srv (mkMsg decoMgrId ZXDG_DECORATION_MANAGER_OP_GET_TOPLEVEL_DECORATION (mkU32Args [| 74u; toplevelId |])))
drainOutFrames srv |> ignore
expectErr "deco set_mode invalid 99" (sendWire srv (mkMsg 74u ZXDG_TOPLEVEL_DECORATION_OP_SET_MODE (mkU32Args [| 99u |])))
drainOutFrames srv |> ignore
expectOk "deco destroy 74" (sendWire srv (mkMsg 74u ZXDG_TOPLEVEL_DECORATION_OP_DESTROY [||]))
drainOutFrames srv |> ignore
expectOk "decoMgr destroy" (sendWire srv (mkMsg decoMgrId ZXDG_DECORATION_MANAGER_OP_DESTROY [||]))
let decoMgrDelEvs = decodeAllOutEvents srv
checkEq "decoMgr destroy emits delete_id" (WL_DISPLAY_ID, WL_DISPLAY_EV_DELETE_ID, decoMgrId) (let o, p, d = decoMgrDelEvs.[0] in o, p, rdU32 d 8)

// ============================================================================
// 2p. xdg_positioner + xdg_popup lifecycle
// ============================================================================

let popupSurfId = 80u
let popupXdgId = 81u
let popupPosId = 82u
let popupPos2Id = 83u
let popupId = 84u

expectOk "create popup wl_surface" (sendWire srv (mkMsg compId WL_COMPOSITOR_OP_CREATE_SURFACE (mkU32Args [| popupSurfId |])))
expectOk "create popup xdg_surface" (sendWire srv (mkMsg wmBaseId XDG_WM_BASE_OP_GET_XDG_SURFACE (mkU32Args [| popupXdgId; popupSurfId |])))
expectOk "create popup positioner" (sendWire srv (mkMsg wmBaseId XDG_WM_BASE_OP_CREATE_POSITIONER (mkU32Args [| popupPosId |])))
expectOk "pos set_size" (sendWire srv (mkMsg popupPosId XDG_POSITIONER_OP_SET_SIZE (mkU32Args [| 200u; 150u |])))
expectOk "pos set_anchor_rect" (sendWire srv (mkMsg popupPosId XDG_POSITIONER_OP_SET_ANCHOR_RECT (mkU32Args [| 10u; 20u; 40u; 30u |])))
expectOk "pos set_anchor" (sendWire srv (mkMsg popupPosId XDG_POSITIONER_OP_SET_ANCHOR (mkU32Args [| 5u |])))
expectOk "pos set_gravity" (sendWire srv (mkMsg popupPosId XDG_POSITIONER_OP_SET_GRAVITY (mkU32Args [| 8u |])))
expectOk "pos set_constraint_adjustment" (sendWire srv (mkMsg popupPosId XDG_POSITIONER_OP_SET_CONSTRAINT_ADJUSTMENT (mkU32Args [| 3u |])))
expectOk "pos set_offset" (sendWire srv (mkMsg popupPosId XDG_POSITIONER_OP_SET_OFFSET (mkU32Args [| 5u; 6u |])))

expectOk "get_popup" (sendWire srv (mkMsg popupXdgId XDG_SURFACE_OP_GET_POPUP (mkU32Args [| popupId; xdgSurfId; popupPosId |])))
let popCfgEvs = decodeAllOutEvents srv
checkEq "get_popup emits popup.configure + xdg_surface.configure" 2 popCfgEvs.Length
let (pcO, pcOp, pcD) = popCfgEvs.[0]
checkEq "popup.configure hdr" (popupId, XDG_POPUP_EV_CONFIGURE) (pcO, pcOp)
checkEq "popup.configure x" 15 (rdI32 pcD 8)
checkEq "popup.configure y" 26 (rdI32 pcD 12)
checkEq "popup.configure w" 200 (rdI32 pcD 16)
checkEq "popup.configure h" 150 (rdI32 pcD 20)
let (psO, psOp, psD) = popCfgEvs.[1]
checkEq "popup xdg_surface.configure hdr" (popupXdgId, XDG_SURFACE_EV_CONFIGURE) (psO, psOp)
let popSerial1 = rdU32 psD 8
check "popSerial1 nonzero" (popSerial1 > 0u)

// grab: valid seat succeeds, invalid seat / wrong kind fails closed
expectOk "popup.grab valid seat" (sendWire srv (mkMsg popupId XDG_POPUP_OP_GRAB (mkU32Args [| seatId; 42u |])))
expectErr "popup.grab unknown seat" (sendWire srv (mkMsg popupId XDG_POPUP_OP_GRAB (mkU32Args [| 999u; 43u |])))
drainOutFrames srv |> ignore
expectErr "popup.grab non-seat object" (sendWire srv (mkMsg popupId XDG_POPUP_OP_GRAB (mkU32Args [| surfId; 44u |])))
drainOutFrames srv |> ignore

// reposition with new positioner
expectOk "create popup positioner 2" (sendWire srv (mkMsg wmBaseId XDG_WM_BASE_OP_CREATE_POSITIONER (mkU32Args [| popupPos2Id |])))
expectOk "pos2 set_size" (sendWire srv (mkMsg popupPos2Id XDG_POSITIONER_OP_SET_SIZE (mkU32Args [| 320u; 180u |])))
expectOk "pos2 set_anchor_rect" (sendWire srv (mkMsg popupPos2Id XDG_POSITIONER_OP_SET_ANCHOR_RECT (mkU32Args [| 50u; 60u; 10u; 10u |])))
expectOk "pos2 set_offset" (sendWire srv (mkMsg popupPos2Id XDG_POSITIONER_OP_SET_OFFSET (mkU32Args [| uint32 (-10); 15u |])))
expectOk "popup.reposition" (sendWire srv (mkMsg popupId XDG_POPUP_OP_REPOSITION (mkU32Args [| popupPos2Id; 777u |])))
let repEvs = decodeAllOutEvents srv
checkEq "reposition emits repositioned + popup.configure + xdg_surface.configure" 3 repEvs.Length
let (rO, rOp, rD) = repEvs.[0]
checkEq "popup.repositioned hdr" (popupId, XDG_POPUP_EV_REPOSITIONED) (rO, rOp)
checkEq "popup.repositioned token" 777u (rdU32 rD 8)
let (rcO, rcOp, rcD) = repEvs.[1]
checkEq "reposition popup.configure hdr" (popupId, XDG_POPUP_EV_CONFIGURE) (rcO, rcOp)
checkEq "reposition popup x" 40 (rdI32 rcD 8)
checkEq "reposition popup y" 75 (rdI32 rcD 12)
checkEq "reposition popup w" 320 (rdI32 rcD 16)
checkEq "reposition popup h" 180 (rdI32 rcD 20)
let (rsO, rsOp, rsD) = repEvs.[2]
checkEq "reposition xdg_surface.configure hdr" (popupXdgId, XDG_SURFACE_EV_CONFIGURE) (rsO, rsOp)
check "reposition serial > popSerial1" (rdU32 rsD 8 > popSerial1)

// reposition with invalid positioner rejected
expectErr "popup.reposition invalid pos" (sendWire srv (mkMsg popupId XDG_POPUP_OP_REPOSITION (mkU32Args [| 999u; 778u |])))
drainOutFrames srv |> ignore

// popup_done encoder check
let pdEv = encodeXdgPopupDone popupId
checkEq "popup_done len" 8 pdEv.Length
checkEq "popup_done op" XDG_POPUP_EV_POPUP_DONE (uint16 (rdU32 pdEv 4 &&& 0xFFFFu))

// destroy popup clears role and emits delete_id
expectOk "popup.destroy" (sendWire srv (mkMsg popupId XDG_POPUP_OP_DESTROY [||]))
let popDelEvs = decodeAllOutEvents srv
checkEq "popup destroy emits delete_id" (WL_DISPLAY_ID, WL_DISPLAY_EV_DELETE_ID, popupId) (let o, p, d = popDelEvs.[0] in o, p, rdU32 d 8)

// Re-assign popup role with nullable parent (0u) after destroy
expectOk "get_popup nullable parent" (sendWire srv (mkMsg popupXdgId XDG_SURFACE_OP_GET_POPUP (mkU32Args [| 85u; 0u; popupPosId |])))
let nullParentEvs = decodeAllOutEvents srv
checkEq "nullable parent get_popup emits 2 events" 2 nullParentEvs.Length
expectOk "popup 85 destroy" (sendWire srv (mkMsg 85u XDG_POPUP_OP_DESTROY [||]))
drainOutFrames srv |> ignore

// Fail-closed popup validation cases
expectErr "pos set_size 0 rejected" (sendWire srv (mkMsg popupPosId XDG_POSITIONER_OP_SET_SIZE (mkU32Args [| 0u; 10u |])))
drainOutFrames srv |> ignore
expectErr "get_popup bad parent unknown" (sendWire srv (mkMsg popupXdgId XDG_SURFACE_OP_GET_POPUP (mkU32Args [| 86u; 999u; popupPosId |])))
drainOutFrames srv |> ignore
expectErr "get_popup self parent" (sendWire srv (mkMsg popupXdgId XDG_SURFACE_OP_GET_POPUP (mkU32Args [| 87u; popupXdgId; popupPosId |])))
drainOutFrames srv |> ignore
expectErr "get_popup bad positioner" (sendWire srv (mkMsg popupXdgId XDG_SURFACE_OP_GET_POPUP (mkU32Args [| 88u; xdgSurfId; 999u |])))
drainOutFrames srv |> ignore
expectErr "get_popup wrong kind positioner" (sendWire srv (mkMsg popupXdgId XDG_SURFACE_OP_GET_POPUP (mkU32Args [| 89u; xdgSurfId; surfId |])))
drainOutFrames srv |> ignore
expectOk "pos destroy" (sendWire srv (mkMsg popupPosId XDG_POSITIONER_OP_DESTROY [||]))
expectOk "pos2 destroy" (sendWire srv (mkMsg popupPos2Id XDG_POSITIONER_OP_DESTROY [||]))
drainOutFrames srv |> ignore

// ============================================================================
// Viewporter v1: delayed crop/scale, snapshot lifetime and protocol errors.
// ============================================================================
let vpMgr = 100u
let vp = 101u
let vpSurf = 102u
let vpSend id op args = sendWire srv (mkMsg id op (mkU32Args args))
let vpOk name id op args = expectOk name (vpSend id op args)
let vpError name id op args offender code =
    expectErr name (vpSend id op args)
    let events = decodeAllOutEvents srv
    checkEq name [| (WL_DISPLAY_ID, WL_DISPLAY_EV_ERROR, offender, code) |]
        (events |> Array.map (fun (o,p,d) -> o,p,rdU32 d 8,rdU32 d 12))
let vpCommit () = vpOk "commit viewport state" vpSurf WL_SURFACE_OP_COMMIT [||]
let vpFrame name w h indices =
    let f = takeCommittedFrame srv.Protocol |> Option.get
    checkEq name (vpSurf, w, h, 4 * w, WL_SHM_FORMAT_ARGB8888) (f.SurfaceId, f.Width, f.Height, f.Stride, f.Format)
    checkEq name (indices |> Array.collect (fun i -> Array.sub pixels (4 * i) 4)) f.Pixels
let vpDestroy id =
    vpOk "destroy viewport object" id 0us [||]
    checkEq "viewport delete_id" [| (WL_DISPLAY_ID, WL_DISPLAY_EV_DELETE_ID, id) |]
        (decodeAllOutEvents srv |> Array.map (fun (o,p,d) -> o,p,rdU32 d 8))
let vpBind () = expectOk "bind viewporter" (sendWire srv (mkBindMsg regId GLOBAL_VIEWPORTER "wp_viewporter" 1u vpMgr))
let vpGet () = vpOk "get viewport" vpMgr WP_VIEWPORTER_OP_GET_VIEWPORT [|vp; vpSurf|]
let src = WP_VIEWPORT_OP_SET_SOURCE
let dst = WP_VIEWPORT_OP_SET_DESTINATION
let unsetSrc = Array.create 4 (uint32 -256)
let unsetDst = Array.create 2 (uint32 -1)
drainCommittedFrames srv.Protocol |> ignore
vpBind ()
vpOk "create viewport surface" compId WL_COMPOSITOR_OP_CREATE_SURFACE [|vpSurf|]
vpError "wrong surface kind" vpMgr WP_VIEWPORTER_OP_GET_VIEWPORT [|vp; compId|] vpMgr 0u
vpError "reused id" vpMgr WP_VIEWPORTER_OP_GET_VIEWPORT [|compId; vpSurf|] vpMgr 0u
vpGet ()
vpError "duplicate viewport" vpMgr WP_VIEWPORTER_OP_GET_VIEWPORT [|103u; vpSurf|] vpMgr 0u
vpDestroy vpMgr
vpError "truncated source" vp src [|1u; 2u|] vp 1u
vpError "negative source" vp src [|uint32 -1; 0u; 256u; 256u|] vp 0u
vpError "empty source" vp src [|0u; 0u; 0u; 256u|] vp 0u
vpError "incomplete unset" vp dst [|uint32 -1; 1u|] vp 0u
vpError "oversized destination" vp dst [|uint32 MAX_DIMENSION + 1u; 1u|] vp 0u
vpOk "fractional extent" vp src [|256u; 256u; 384u; 512u|]
vpError "noninteger crop without destination" vpSurf WL_SURFACE_OP_COMMIT [||] vp 1u
vpOk "scale fractional crop" vp dst [|3u; 2u|]
vpCommit ()
checkEq "null content has no size" None (takeCommittedFrame srv.Protocol)
expectOk "restore SHM" (feedRwl1Frame srv (Rwl1ShmData (poolId, 0u, pixels)))
vpOk "attach viewport buffer" vpSurf WL_SURFACE_OP_ATTACH [|bufId; 0u; 0u|]
vpCommit ()
vpFrame "fractional crop scaled" 3 2 [|5;5;6;9;9;10|]
checkEq "single release" [|bufId, WL_BUFFER_EV_RELEASE|] (decodeAllOutEvents srv |> Array.map (fun (o,p,_) -> o,p))
expectOk "reuse released SHM" (feedRwl1Frame srv (Rwl1ShmData (poolId, 0u, Array.zeroCreate 64)))
vpOk "overflowing right edge" vp src [|0x7fffffffu; 0u; 256u; 256u|]
vpError "bounds checked at commit" vpSurf WL_SURFACE_OP_COMMIT [||] vp 2u
vpOk "crop" vp src [|256u;256u;512u;512u|]
vpOk "unset destination" vp dst unsetDst
checkEq "viewport requests are pending" None (takeCommittedFrame srv.Protocol)
vpCommit ()
vpFrame "crop released snapshot" 2 2 [|5;6;9;10|]
vpOk "unset source" vp src unsetSrc
vpOk "downscale" vp dst [|2u;2u|]
vpCommit ()
vpFrame "sample pixel centers" 2 2 [|5;7;13;15|]
vpOk "set buffer scale" vpSurf WL_SURFACE_OP_SET_BUFFER_SCALE [|2u|]
vpOk "crop after scale" vp src [|256u;0u;256u;256u|]
vpCommit ()
vpFrame "source units after buffer scale" 2 2 [|2;3;6;7|]
vpOk "reset buffer scale" vpSurf WL_SURFACE_OP_SET_BUFFER_SCALE [|1u|]
vpOk "rotate" vpSurf WL_SURFACE_OP_SET_BUFFER_TRANSFORM [|1u|]
vpCommit ()
vpFrame "source units after rotation" 2 2 [|8;8;8;8|]
vpOk "reset transform" vpSurf WL_SURFACE_OP_SET_BUFFER_TRANSFORM [|0u|]
checkEq "mapping-only commits do not release again" 0 (drainOutFrames srv).Length
vpDestroy vp
checkEq "viewport destroy is pending" None (takeCommittedFrame srv.Protocol)
vpCommit ()
vpFrame "destroy restores full frame" 4 4 [|0..15|]
vpBind ()
vpGet ()
let vpXdg = 104u
vpOk "xdg viewport surface" wmBaseId XDG_WM_BASE_OP_GET_XDG_SURFACE [|vpXdg;vpSurf|]
vpOk "enlarge full buffer" vp dst [|8u;8u|]
vpOk "geometry in destination units" vpXdg XDG_SURFACE_OP_SET_WINDOW_GEOMETRY [|2u;2u;4u;4u|]
vpCommit ()
vpFrame "geometry clips after scaling" 4 4 [|5;5;6;6;5;5;6;6;9;9;10;10;9;9;10;10|]
vpOk "change only geometry" vpXdg XDG_SURFACE_OP_SET_WINDOW_GEOMETRY [|0u;0u;2u;2u|]
vpCommit ()
vpFrame "geometry remaps snapshot" 2 2 [|0;0;0;0|]
vpDestroy vpXdg
vpOk "source outside detached content" vp src [|4096u;0u;256u;256u|]
vpOk "detach" vpSurf WL_SURFACE_OP_ATTACH [|0u;0u;0u|]
vpCommit ()
checkEq "detach clears content" None (takeCommittedFrame srv.Protocol)
vpDestroy vpSurf
vpOk "reuse surface id" compId WL_COMPOSITOR_OP_CREATE_SURFACE [|vpSurf|]
vpError "orphaned viewport" vp dst [|2u;2u|] vp 3u
vpDestroy vp
vpGet ()
vpDestroy vp
vpDestroy vpSurf
vpDestroy vpMgr

// ============================================================================
// 3. Negative / fail-closed validation tests
// ============================================================================

let nsrv = createDefaultServer (mkDefaultMarking ())
expectOk "nsrv get_registry" (sendWire nsrv (mkMsg WL_DISPLAY_ID WL_DISPLAY_OP_GET_REGISTRY (mkU32Args [| 2u |])))
expectOk "nsrv bind comp" (sendWire nsrv (mkBindMsg 2u GLOBAL_COMPOSITOR "wl_compositor" 4u 3u))
expectOk "nsrv bind shm" (sendWire nsrv (mkBindMsg 2u GLOBAL_SHM "wl_shm" 1u 4u))
expectOk "nsrv bind xdg" (sendWire nsrv (mkBindMsg 2u GLOBAL_XDG_WM_BASE "xdg_wm_base" 2u 5u))
expectOk "nsrv pool" (feedRwl1Frame nsrv (Rwl1ShmCreate (10u, 64u)))
expectOk "nsrv wl pool" (sendWire nsrv (mkMsg 4u WL_SHM_OP_CREATE_POOL (mkU32Args [| 10u; 64u |])))
drainOutFrames nsrv |> ignore

// Unknown object ID
expectErr "unknown object id 999" (sendWire nsrv (mkMsg 999u 0us [||]))
let errEvs = decodeAllOutEvents nsrv
checkEq "unknown obj emitted wl_display.error" 1 errEvs.Length
checkEq "error event header" (WL_DISPLAY_ID, WL_DISPLAY_EV_ERROR) (let o, p, _ = errEvs.[0] in o, p)

// Object ID 0
expectErr "object id 0" (sendWire nsrv (mkMsg 0u 0us [||]))
drainOutFrames nsrv |> ignore

// Bad message size (< 8)
let badSmall = Array.zeroCreate<byte> 8
wrU32 badSmall 0 WL_DISPLAY_ID
wrU32 badSmall 4 ((4u <<< 16) ||| 0u)
expectErr "bad msg size 4" (sendWire nsrv badSmall)
drainOutFrames nsrv |> ignore

// Bad alignment (size 10)
let badAlign = Array.zeroCreate<byte> 10
wrU32 badAlign 0 WL_DISPLAY_ID
wrU32 badAlign 4 ((10u <<< 16) ||| 0u)
expectErr "bad msg alignment 10" (sendWire nsrv badAlign)
drainOutFrames nsrv |> ignore

// Bad global / interface mismatch / version > advertised / version 0
expectErr "bind unknown global" (sendWire nsrv (mkBindMsg 2u 99u "wl_shm" 1u 60u))
expectErr "bind interface mismatch" (sendWire nsrv (mkBindMsg 2u GLOBAL_SHM "wl_compositor" 1u 61u))
expectErr "bind version 0" (sendWire nsrv (mkBindMsg 2u GLOBAL_SHM "wl_shm" 0u 62u))
expectErr "bind version too high" (sendWire nsrv (mkBindMsg 2u GLOBAL_SHM "wl_shm" 9u 63u))
expectErr "duplicate object id" (sendWire nsrv (mkBindMsg 2u GLOBAL_SHM "wl_shm" 1u 4u))

// Bad shm pool create size
expectErr "create_pool size 0" (sendWire nsrv (mkMsg 4u WL_SHM_OP_CREATE_POOL (mkU32Args [| 70u; 0u |])))
expectErr "create_pool size negative" (sendWire nsrv (mkMsg 4u WL_SHM_OP_CREATE_POOL (mkU32Args [| 71u; 0xFFFFFF00u |])))
expectErr "create_pool size > 64MiB" (sendWire nsrv (mkMsg 4u WL_SHM_OP_CREATE_POOL (mkU32Args [| 72u; uint32 (MAX_POOL_BYTES + 4) |])))

// Bad pool size mismatch with SHM_CREATE
expectOk "mismatch pool SHM_CREATE" (feedRwl1Frame nsrv (Rwl1ShmCreate (73u, 64u)))
expectErr "create_pool size mismatch" (sendWire nsrv (mkMsg 4u WL_SHM_OP_CREATE_POOL (mkU32Args [| 73u; 128u |])))

// Bad create_buffer cases
expectErr "buf negative offset" (sendWire nsrv (mkMsg 10u WL_SHM_POOL_OP_CREATE_BUFFER (mkU32Args [| 80u; 0xFFFFFFFFu; 1u; 1u; 4u; 0u |])))
expectErr "buf zero width" (sendWire nsrv (mkMsg 10u WL_SHM_POOL_OP_CREATE_BUFFER (mkU32Args [| 81u; 0u; 0u; 1u; 4u; 0u |])))
expectErr "buf dim > 4096" (sendWire nsrv (mkMsg 10u WL_SHM_POOL_OP_CREATE_BUFFER (mkU32Args [| 82u; 0u; 4097u; 1u; 16388u; 0u |])))
expectErr "buf stride < w*4" (sendWire nsrv (mkMsg 10u WL_SHM_POOL_OP_CREATE_BUFFER (mkU32Args [| 83u; 0u; 4u; 1u; 12u; 0u |])))
expectErr "buf unsupported format" (sendWire nsrv (mkMsg 10u WL_SHM_POOL_OP_CREATE_BUFFER (mkU32Args [| 84u; 0u; 2u; 2u; 8u; 999u |])))
expectErr "buf offset overflow" (sendWire nsrv (mkMsg 10u WL_SHM_POOL_OP_CREATE_BUFFER (mkU32Args [| 85u; 0x7FFFFFF0u; 4u; 4u; 16u; 0u |])))
expectErr "buf exceeds pool size" (sendWire nsrv (mkMsg 10u WL_SHM_POOL_OP_CREATE_BUFFER (mkU32Args [| 86u; 48u; 4u; 2u; 16u; 0u |])))

// Pool resize shrink rejected
expectErr "pool resize shrink" (sendWire nsrv (mkMsg 10u WL_SHM_POOL_OP_RESIZE (mkU32Args [| 32u |])))
expectErr "SHM_RESIZE shrink" (feedRwl1Frame nsrv (Rwl1ShmResize (10u, 32u)))

// Surface bad attach & bad scale
expectOk "nsrv create_surface" (sendWire nsrv (mkMsg 3u WL_COMPOSITOR_OP_CREATE_SURFACE (mkU32Args [| 90u |])))
expectErr "attach unknown buffer" (sendWire nsrv (mkMsg 90u WL_SURFACE_OP_ATTACH (mkU32Args [| 777u; 0u; 0u |])))
expectErr "set_buffer_scale 0" (sendWire nsrv (mkMsg 90u WL_SURFACE_OP_SET_BUFFER_SCALE (mkU32Args [| 0u |])))
expectErr "set_buffer_scale 99" (sendWire nsrv (mkMsg 90u WL_SURFACE_OP_SET_BUFFER_SCALE (mkU32Args [| 99u |])))

// set_title missing trailing NUL rejected
expectOk "nsrv get_xdg_surface" (sendWire nsrv (mkMsg 5u XDG_WM_BASE_OP_GET_XDG_SURFACE (mkU32Args [| 91u; 90u |])))
expectOk "nsrv get_toplevel" (sendWire nsrv (mkMsg 91u XDG_SURFACE_OP_GET_TOPLEVEL (mkU32Args [| 92u |])))
let badTitlePayload = [| 4uy; 0uy; 0uy; 0uy; byte 'A'; byte 'B'; byte 'C'; byte 'D' |]
expectErr "set_title missing nul" (sendWire nsrv (mkMsg 92u XDG_TOPLEVEL_OP_SET_TITLE badTitlePayload))

// Max surfaces limit (64)
let msrv = createDefaultServer (mkDefaultMarking ())
expectOk "msrv get_registry" (sendWire msrv (mkMsg WL_DISPLAY_ID WL_DISPLAY_OP_GET_REGISTRY (mkU32Args [| 2u |])))
expectOk "msrv bind comp" (sendWire msrv (mkBindMsg 2u GLOBAL_COMPOSITOR "wl_compositor" 4u 3u))
for i = 0 to MAX_SURFACES - 1 do
    expectOk (sprintf "surface %d" i) (sendWire msrv (mkMsg 3u WL_COMPOSITOR_OP_CREATE_SURFACE (mkU32Args [| uint32 (100 + i) |])))
expectErr "65th surface rejected" (sendWire msrv (mkMsg 3u WL_COMPOSITOR_OP_CREATE_SURFACE (mkU32Args [| uint32 (100 + MAX_SURFACES) |])))

// Commit with unbacked SHM pool (create_pool arrived, SHM_CREATE never did)
let usrv = createDefaultServer (mkDefaultMarking ())
expectOk "usrv get_registry" (sendWire usrv (mkMsg WL_DISPLAY_ID WL_DISPLAY_OP_GET_REGISTRY (mkU32Args [| 2u |])))
expectOk "usrv bind comp" (sendWire usrv (mkBindMsg 2u GLOBAL_COMPOSITOR "wl_compositor" 4u 3u))
expectOk "usrv bind shm" (sendWire usrv (mkBindMsg 2u GLOBAL_SHM "wl_shm" 1u 4u))
expectOk "usrv wl create_pool" (sendWire usrv (mkMsg 4u WL_SHM_OP_CREATE_POOL (mkU32Args [| 10u; 64u |])))
expectOk "usrv create_buffer" (sendWire usrv (mkMsg 10u WL_SHM_POOL_OP_CREATE_BUFFER (mkU32Args [| 11u; 0u; 4u; 4u; 16u; 0u |])))
expectOk "usrv create_surface" (sendWire usrv (mkMsg 3u WL_COMPOSITOR_OP_CREATE_SURFACE (mkU32Args [| 12u |])))
expectOk "usrv attach" (sendWire usrv (mkMsg 12u WL_SURFACE_OP_ATTACH (mkU32Args [| 11u; 0u; 0u |])))
expectErr "commit without SHM backing rejected" (sendWire usrv (mkMsg 12u WL_SURFACE_OP_COMMIT [||]))

// ============================================================================
// 4. RWL1 stream ordering: Waydroid single-window HWC commit/overwrite/teardown
// ============================================================================

let hwcWire id op args = (encodeRwl1Wire (mkMsg id op (mkU32Args args))).Value
let hwcServer () =
    let s = createDefaultServer (mkDefaultMarking ())
    expectOk "hwc registry" (sendWire s (mkMsg WL_DISPLAY_ID WL_DISPLAY_OP_GET_REGISTRY (mkU32Args [| 2u |])))
    expectOk "hwc compositor" (sendWire s (mkBindMsg 2u GLOBAL_COMPOSITOR "wl_compositor" 4u 3u))
    expectOk "hwc shm" (sendWire s (mkBindMsg 2u GLOBAL_SHM "wl_shm" 1u 4u))
    expectOk "hwc xdg" (sendWire s (mkBindMsg 2u GLOBAL_XDG_WM_BASE "xdg_wm_base" 2u 5u))
    expectOk "hwc surface" (sendWire s (mkMsg 3u WL_COMPOSITOR_OP_CREATE_SURFACE (mkU32Args [| 12u |])))
    expectOk "hwc xdg_surface" (sendWire s (mkMsg 5u XDG_WM_BASE_OP_GET_XDG_SURFACE (mkU32Args [| 16u; 12u |])))
    expectOk "hwc toplevel" (sendWire s (mkMsg 16u XDG_SURFACE_OP_GET_TOPLEVEL (mkU32Args [| 17u |])))
    expectOk "hwc app_id" (sendWire s (mkMsg 17u XDG_TOPLEVEL_OP_SET_APP_ID (wlStrBytes "waydroid.org.rbt.abi")))
    expectOk "hwc initial commit" (sendWire s (mkMsg 12u WL_SURFACE_OP_COMMIT [||]))
    let (_, _, configure) = decodeAllOutEvents s |> Array.last
    expectOk "hwc ack" (sendWire s (mkMsg 16u XDG_SURFACE_OP_ACK_CONFIGURE (mkU32Args [| rdU32 configure 8 |])))
    s
let hwcData (px: byte[]) = (encodeRwl1ShmData 10u 0u px).Value
let hwcClose = (encodeRwl1ShmClose 10u).Value
let hwcPublish (px: byte[]) =
    [| (encodeRwl1ShmCreate 10u 64u).Value
       hwcData px
       hwcWire 4u WL_SHM_OP_CREATE_POOL [| 10u; 64u |]
       hwcWire 10u WL_SHM_POOL_OP_CREATE_BUFFER [| 11u; 0u; 4u; 4u; 16u; WL_SHM_FORMAT_ARGB8888 |]
       hwcWire 12u WL_SURFACE_OP_ATTACH [| 11u; 0u; 0u |]
       hwcWire 12u WL_SURFACE_OP_COMMIT [||] |]
let hwcRetire =
    [| hwcWire 11u WL_BUFFER_OP_DESTROY [||]
       hwcWire 10u WL_SHM_POOL_OP_DESTROY [||]
       hwcClose |]
let hwcGarbage = Array.create 64 0xA5uy
let hwcBadAttach = hwcWire 12u WL_SURFACE_OP_ATTACH [| 777u; 0u; 0u |]
let hwcFeed (s: HvWayland.Session) (stream: byte[]) (step: int) : Result<unit, string> =
    let mutable off = 0
    let mutable result : Result<unit, string> = Ok ()
    while off < stream.Length && Result.isOk result do
        let n = min step (stream.Length - off)
        result <- feedRwl1Bytes s stream off n
        off <- off + n
    result
let hwcFrames (s: HvWayland.Session) =
    drainCommittedFrames s.Protocol |> Array.map (fun f -> f.SurfaceId, f.AppId, f.Pixels)
let hwcFrame (px: byte[]) = 12u, "waydroid.org.rbt.abi", px

// The same pool/buffer ids are published twice; every pool write after a commit is garbage.
let hwcStream =
    Array.concat [| yield! hwcPublish pixels
                    yield hwcData hwcGarbage
                    yield! hwcRetire
                    yield! hwcPublish pixels2
                    yield hwcData hwcGarbage
                    yield! hwcRetire |]
let hwcCycleEvents =
    [| (11u, WL_BUFFER_EV_RELEASE, 0u)
       (WL_DISPLAY_ID, WL_DISPLAY_EV_DELETE_ID, 11u)
       (WL_DISPLAY_ID, WL_DISPLAY_EV_DELETE_ID, 10u) |]
// Whole stream, single bytes, then splits that land inside headers and payloads.
for step in [| hwcStream.Length; 1; 7; 13; 100 |] do
    let name what = sprintf "hwc step %d: %s" step what
    let s = hwcServer ()
    expectOk (name "feed") (hwcFeed s hwcStream step)
    checkEq (name "snapshots") [| hwcFrame pixels; hwcFrame pixels2 |] (hwcFrames s)
    checkEq (name "release and delete order") (Array.append hwcCycleEvents hwcCycleEvents)
        (decodeAllOutEvents s |> Array.map (fun (o, p, d) -> o, p, (if o = WL_DISPLAY_ID then rdU32 d 8 else 0u)))
    checkEq (name "RWL1 drained") (0, 0UL, 0) (s.Rwl1.ActivePools, s.Rwl1.TotalPoolBytes, s.Rwl1.BufLen)
    check (name "pool links freed") (s.Protocol.Pools |> Array.forall (fun p -> not p.InUse))
    check (name "buffers freed") (s.Protocol.Buffers |> Array.forall (fun b -> not b.InUse))

// A stream error keeps earlier commits, runs nothing later, and poisons the session.
let hwcOob = hwcServer ()
let hwcOobStream =
    Array.concat [| yield! hwcPublish pixels
                    yield (encodeRwl1ShmData 10u 60u (Array.zeroCreate 8)).Value
                    yield! hwcRetire |]
checkEq "hwc OOB reason" (Error "pool_out_of_bounds") (hwcFeed hwcOob hwcOobStream hwcOobStream.Length)
checkEq "hwc OOB keeps earlier commit" [| hwcFrame pixels |] (hwcFrames hwcOob)
checkEq "hwc OOB skips teardown" 1 hwcOob.Rwl1.ActivePools
checkEq "hwc OOB poisons" (Some Rwl1PoolOutOfBounds) hwcOob.Rwl1.Poison
checkEq "hwc OOB stays poisoned" (Error "pool_out_of_bounds") (feedRwl1Bytes hwcOob hwcClose 0 hwcClose.Length)
checkEq "hwc poisoned feed runs nothing" 1 hwcOob.Rwl1.ActivePools
checkEq "hwc OOB errors counted" (2, Some "pool_out_of_bounds") (hwcOob.Protocol.ErrorCount, hwcOob.Protocol.LastError)

// A Wayland rejection skips the rest of the batch but keeps a partial tail framed.
let hwcRej = hwcServer ()
let hwcRejStream =
    Array.concat [| yield! hwcPublish pixels
                    yield hwcBadAttach
                    yield hwcData hwcGarbage
                    yield! hwcRetire
                    yield Array.sub hwcClose 0 5 |]
checkEq "hwc reject reason" (Error "attach_unknown_buffer") (hwcFeed hwcRej hwcRejStream hwcRejStream.Length)
checkEq "hwc reject keeps earlier commit" [| hwcFrame pixels |] (hwcFrames hwcRej)
checkEq "hwc reject skips later SHM" (Some pixels) (rwl1GetPoolBytes hwcRej.Rwl1 10u)
checkEq "hwc reject does not poison" (None, 1) (hwcRej.Rwl1.Poison, hwcRej.Protocol.ErrorCount)
expectOk "hwc partial tail completes" (feedRwl1Bytes hwcRej hwcClose 5 (hwcClose.Length - 5))
checkEq "hwc tail close applied" 0 hwcRej.Rwl1.ActivePools

// The first error is reported even when the skipped remainder loses framing.
let hwcBoth = hwcServer ()
let hwcBothStream = Array.append hwcBadAttach (Array.create RWL1_HEADER_SIZE 0xFFuy)
checkEq "hwc first error wins" (Error "attach_unknown_buffer") (hwcFeed hwcBoth hwcBothStream hwcBothStream.Length)
checkEq "hwc lost framing poisons" (Error "bad_magic") (feedRwl1Bytes hwcBoth hwcClose 0 hwcClose.Length)

// ============================================================================
// 5. Opt-in zwp_linux_dmabuf_v1 as Waydroid's HWC uses it. The backend here only
//    records the calls it gets and keeps a table of live resource generations.
// ============================================================================

type DmaCall =
    | Queried of uint32 * int * int * uint32
    // surface, mapping generation, app id, buffer, events already queued
    | Presented of uint32 * int64 * string * DmaBuffer * int

type DmaPeer =
    { Session: HvWayland.Session
      Live: System.Collections.Generic.Dictionary<uint32, uint32>
      Calls: ResizeArray<DmaCall> }

let dmaRwl1 () =
    createRwl1Session (mkDefaultMarking ()) MAX_POOLS (uint64 MAX_POOL_BYTES) (uint64 MAX_POOL_BYTES * 2UL)
        true (RWL1_HEADER_SIZE + RWL1_MAX_PAYLOAD)

let dmaPeer () : DmaPeer =
    let live = System.Collections.Generic.Dictionary<uint32, uint32>()
    live.[7u] <- 41u
    live.[8u] <- 42u
    let calls = ResizeArray<DmaCall>()
    let session : HvWayland.Session option ref = ref None
    let generationOf (resource: uint32) = if live.ContainsKey resource then live.[resource] else 0u
    let query (resource: uint32) (width: int) (height: int) (fourcc: uint32) : uint32 =
        calls.Add(Queried (resource, width, height, fourcc))
        generationOf resource
    let present (surface: uint32) (generation: int64) (appId: string) (buffer: DmaBuffer) : bool =
        calls.Add(Presented (surface, generation, appId, buffer, session.Value.Value.Out.Count))
        buffer.Generation = generationOf buffer.Resource
    let backend : DmaBackend = { Query = query; Present = present }
    let s = HvWayland.createDmaServer (dmaRwl1 ()) backend
    session.Value <- Some s
    { Session = s; Live = live; Calls = calls }

let dmaWire (p: DmaPeer) id op args = sendWire p.Session (mkMsg id op (mkU32Args args))
let dmaOk name (p: DmaPeer) id op args = expectOk name (dmaWire p id op args)
let dmaEvents (p: DmaPeer) =
    decodeAllOutEvents p.Session
    |> Array.map (fun (o, op, d) -> o, op, (if o = WL_DISPLAY_ID then rdU32 d 8 else 0u))
// A refusal sends wl_display.error and nothing else, so never a release or done.
let dmaRefused name reason (p: DmaPeer) id op args =
    drainOutFrames p.Session |> ignore
    checkEq name (Error reason) (dmaWire p id op args)
    checkEq (name + ": only an error event") [| (WL_DISPLAY_ID, WL_DISPLAY_EV_ERROR) |]
        (decodeAllOutEvents p.Session |> Array.map (fun (o, op, _) -> o, op))
let dmaPresents (p: DmaPeer) =
    p.Calls.ToArray() |> Array.choose (fun call ->
        match call with
        | Presented (surface, generation, appId, buffer, _) -> Some (surface, generation, appId, buffer)
        | Queried _ -> None)
let dmaQueries (p: DmaPeer) = p.Calls.Count - (dmaPresents p).Length

let dmaApp = "waydroid.org.rbt.abi"
let dmaImage resource generation : DmaBuffer =
    { Resource = resource; Generation = generation; Width = 4; Height = 4; Fourcc = DRM_FORMAT_ABGR8888 }
let dmaBind version = mkBindMsg 2u GLOBAL_LINUX_DMABUF "zwp_linux_dmabuf_v1" version 6u

let dmaRegistry (p: DmaPeer) =
    dmaOk "dma registry" p WL_DISPLAY_ID WL_DISPLAY_OP_GET_REGISTRY [| 2u |]
    expectOk "dma compositor" (sendWire p.Session (mkBindMsg 2u GLOBAL_COMPOSITOR "wl_compositor" 4u 3u))
    expectOk "dma shm" (sendWire p.Session (mkBindMsg 2u GLOBAL_SHM "wl_shm" 1u 4u))
    expectOk "dma xdg" (sendWire p.Session (mkBindMsg 2u GLOBAL_XDG_WM_BASE "xdg_wm_base" 2u 5u))

let dmaAck (p: DmaPeer) =
    let (_, _, configure) = decodeAllOutEvents p.Session |> Array.last
    dmaOk "dma ack" p 16u XDG_SURFACE_OP_ACK_CONFIGURE [| rdU32 configure 8 |]

let dmaConnect version : DmaPeer =
    let p = dmaPeer ()
    dmaRegistry p
    expectOk "dma bind" (sendWire p.Session (dmaBind version))
    dmaOk "dma surface" p 3u WL_COMPOSITOR_OP_CREATE_SURFACE [| 12u |]
    dmaOk "dma xdg_surface" p 5u XDG_WM_BASE_OP_GET_XDG_SURFACE [| 16u; 12u |]
    dmaOk "dma toplevel" p 16u XDG_SURFACE_OP_GET_TOPLEVEL [| 17u |]
    expectOk "dma app_id" (sendWire p.Session (mkMsg 17u XDG_TOPLEVEL_OP_SET_APP_ID (wlStrBytes dmaApp)))
    dmaOk "dma initial commit" p 12u WL_SURFACE_OP_COMMIT [||]
    dmaAck p
    p

let dmaParamsOp = ZWP_LINUX_DMABUF_OP_CREATE_PARAMS
let dmaAdd = ZWP_LINUX_BUFFER_PARAMS_OP_ADD
let dmaCreate = ZWP_LINUX_BUFFER_PARAMS_OP_CREATE_IMMED
// plane offset stride modifier_hi modifier_lo, then the shim's resource id
let dmaPlane stride resource = [| 0u; 0u; stride; 0u; 0u; resource |]
let dmaImport (p: DmaPeer) buffer resource =
    dmaOk "import create_params" p 6u dmaParamsOp [| 20u |]
    dmaOk "import add" p 20u dmaAdd (dmaPlane 16u resource)
    dmaOk "import create_immed" p 20u dmaCreate [| buffer; 4u; 4u; DRM_FORMAT_ABGR8888; 0u |]
    dmaOk "import params.destroy" p 20u ZWP_LINUX_BUFFER_PARAMS_OP_DESTROY [||]
let dmaAttach (p: DmaPeer) buffer = dmaOk "dma attach" p 12u WL_SURFACE_OP_ATTACH [| buffer; 0u; 0u |]
let dmaCommitRefused name reason p = dmaRefused name reason p 12u WL_SURFACE_OP_COMMIT [||]
let dmaSurface (p: DmaPeer) = p.Session.Protocol.Surfaces |> Array.find (fun s -> s.InUse && s.SurfaceId = 12u)
let dmaMapping (p: DmaPeer) = (dmaSurface p).RawFrame |> Option.map (fun raw -> raw.Generation)
let dmaReleases (p: DmaPeer) buffer =
    dmaEvents p |> Array.filter (fun e -> e = (buffer, WL_BUFFER_EV_RELEASE, 0u)) |> Array.length

// 5a. Only the DMA constructor advertises it, and a forged bind cannot enable it.
for (what, s) in [| ("createServer", HvWayland.createServer (dmaRwl1 ()))
                    ("createDefaultServer", createDefaultServer (mkDefaultMarking ())) |] do
    expectOk (what + " registry") (sendWire s (mkMsg WL_DISPLAY_ID WL_DISPLAY_OP_GET_REGISTRY (mkU32Args [| 2u |])))
    checkEq (what + " advertises no dmabuf") 9 (decodeAllOutEvents s).Length
    checkEq (what + " forged dmabuf bind") (Error "registry_unknown_global") (sendWire s (dmaBind 3u))
    checkEq (what + " forged object is absent") (Error "unknown_object")
        (sendWire s (mkMsg 6u dmaParamsOp (mkU32Args [| 20u |])))

let dmaAdvert = dmaPeer ()
dmaOk "dma get_registry" dmaAdvert WL_DISPLAY_ID WL_DISPLAY_OP_GET_REGISTRY [| 2u |]
let dmaGlobals = decodeAllOutEvents dmaAdvert.Session
checkEq "dma server has one more global" 10 dmaGlobals.Length
let (_, _, dmaGlobal) = Array.last dmaGlobals
let dmaIface, dmaVerOff = rdWlStr dmaGlobal 12
checkEq "dma global" (10u, "zwp_linux_dmabuf_v1", 3u) (rdU32 dmaGlobal 8, dmaIface, rdU32 dmaGlobal dmaVerOff)
checkEq "dma bind v0" (Error "registry_bad_version") (sendWire dmaAdvert.Session (dmaBind 0u))
checkEq "dma bind v4" (Error "registry_bad_version") (sendWire dmaAdvert.Session (dmaBind 4u))
checkEq "dma bind wrong interface" (Error "registry_interface_mismatch")
    (sendWire dmaAdvert.Session (mkBindMsg 2u GLOBAL_LINUX_DMABUF "wl_shm" 1u 6u))

// 5b. v2 gets format events only, v3 modifier events only.
drainOutFrames dmaAdvert.Session |> ignore
expectOk "dma bind v2" (sendWire dmaAdvert.Session (dmaBind 2u))
checkEq "dma v2 formats" [| (6u, 0us, 12, 0x34324241u); (6u, 0us, 12, 0x34324258u) |]
    (decodeAllOutEvents dmaAdvert.Session |> Array.map (fun (o, op, d) -> o, op, d.Length, rdU32 d 8))
dmaOk "dmabuf destroy" dmaAdvert 6u ZWP_LINUX_DMABUF_OP_DESTROY [||]
drainOutFrames dmaAdvert.Session |> ignore
expectOk "dma bind v3" (sendWire dmaAdvert.Session (dmaBind 3u))
checkEq "dma v3 modifiers"
    [| (6u, 1us, 20, 0x34324241u, 0u, 0u)
       (6u, 1us, 20, 0x34324241u, 0x00FFFFFFu, 0xFFFFFFFFu)
       (6u, 1us, 20, 0x34324258u, 0u, 0u)
       (6u, 1us, 20, 0x34324258u, 0x00FFFFFFu, 0xFFFFFFFFu) |]
    (decodeAllOutEvents dmaAdvert.Session
     |> Array.map (fun (o, op, d) -> o, op, d.Length, rdU32 d 8, rdU32 d 12, rdU32 d 16))

// 5c. One whole frame, coalesced and fragmented: capture, release, done.
let dmaStream =
    Array.concat [| hwcWire 6u dmaParamsOp [| 20u |]
                    hwcWire 20u dmaAdd (dmaPlane 16u 7u)
                    hwcWire 20u dmaCreate [| 21u; 4u; 4u; DRM_FORMAT_ABGR8888; 0u |]
                    hwcWire 20u ZWP_LINUX_BUFFER_PARAMS_OP_DESTROY [||]
                    hwcWire 12u WL_SURFACE_OP_ATTACH [| 21u; 0u; 0u |]
                    hwcWire 12u WL_SURFACE_OP_FRAME [| 30u |]
                    hwcWire 12u WL_SURFACE_OP_COMMIT [||]
                    hwcWire 21u WL_BUFFER_OP_DESTROY [||] |]
for version in [| 2u; 3u |] do
    for step in [| dmaStream.Length; 1; 7; 13; 100 |] do
        let name what = sprintf "dma v%d step %d: %s" version step what
        let p = dmaConnect version
        expectOk (name "feed") (hwcFeed p.Session dmaStream step)
        // Only the params delete_id is queued when the host captures the image.
        checkEq (name "backend calls")
            [| Queried (7u, 4, 4, DRM_FORMAT_ABGR8888); Presented (12u, 1L, dmaApp, dmaImage 7u 41u, 1) |]
            (p.Calls.ToArray())
        checkEq (name "events")
            [| (WL_DISPLAY_ID, WL_DISPLAY_EV_DELETE_ID, 20u)
               (21u, WL_BUFFER_EV_RELEASE, 0u)
               (30u, WL_CALLBACK_EV_DONE, 0u)
               (WL_DISPLAY_ID, WL_DISPLAY_EV_DELETE_ID, 30u)
               (WL_DISPLAY_ID, WL_DISPLAY_EV_DELETE_ID, 21u) |] (dmaEvents p)
        checkEq (name "no software frame") 0 (drainCommittedFrames p.Session.Protocol).Length
        checkEq (name "mapped without pixels") (Some (1L, 4, 4, 0))
            ((dmaSurface p).RawFrame |> Option.map (fun raw -> raw.Generation, raw.Width, raw.Height, raw.Pixels.Length))
        check (name "params and buffers freed")
            ((p.Session.Protocol.DmaParams |> Array.forall (fun e -> not e.InUse))
             && (p.Session.Protocol.Buffers |> Array.forall (fun b -> not b.InUse && b.Dma.IsNone)))

// 5d. params.add is checked before the host hears of the resource.
let dmaBadAdd = dmaConnect 3u
dmaOk "bad add params" dmaBadAdd 6u dmaParamsOp [| 20u |]
for (what, args, reason) in
    [| ("ordinary 28-byte add", [| 0u; 0u; 16u; 0u; 0u |], "dmabuf_add_bad_size")
       ("oversized add", [| 0u; 0u; 16u; 0u; 0u; 7u; 0u |], "dmabuf_add_bad_size")
       ("plane 1", [| 1u; 0u; 16u; 0u; 0u; 7u |], "dmabuf_bad_plane")
       ("plane max", [| 0xFFFFFFFFu; 0u; 16u; 0u; 0u; 7u |], "dmabuf_bad_plane")
       ("offset 4", [| 0u; 4u; 16u; 0u; 0u; 7u |], "dmabuf_bad_offset")
       ("offset max", [| 0u; 0xFFFFFFFFu; 16u; 0u; 0u; 7u |], "dmabuf_bad_offset")
       ("stride 0", dmaPlane 0u 7u, "dmabuf_bad_stride")
       ("stride unaligned", dmaPlane 17u 7u, "dmabuf_bad_stride")
       ("stride past max", dmaPlane 5124u 7u, "dmabuf_bad_stride")
       ("stride wraps", dmaPlane 0xFFFFFFFCu 7u, "dmabuf_bad_stride")
       ("tiled modifier", [| 0u; 0u; 16u; 0x01000000u; 1u; 7u |], "dmabuf_bad_modifier")
       ("modifier low word only", [| 0u; 0u; 16u; 0u; 0xFFFFFFFFu; 7u |], "dmabuf_bad_modifier")
       ("modifier high word only", [| 0u; 0u; 16u; 0x00FFFFFFu; 0u; 7u |], "dmabuf_bad_modifier")
       ("resource 0", dmaPlane 16u 0u, "dmabuf_bad_resource") |] do
    dmaRefused ("add " + what) reason dmaBadAdd 20u dmaAdd args
dmaOk "implicit modifier" dmaBadAdd 20u dmaAdd [| 0u; 0u; 16u; 0x00FFFFFFu; 0xFFFFFFFFu; 7u |]
dmaRefused "second plane 0" "dmabuf_plane_already_set" dmaBadAdd 20u dmaAdd (dmaPlane 16u 8u)
checkEq "add never reaches the host" 0 dmaBadAdd.Calls.Count

// 5e. create_immed: checked shape, one query, and params that work once.
let dmaBadCreate = dmaConnect 3u
for (what, stride, args, reason) in
    [| ("width 0", 16u, [| 21u; 0u; 4u; DRM_FORMAT_ABGR8888; 0u |], "dmabuf_bad_dimensions")
       ("height 0", 16u, [| 21u; 4u; 0u; DRM_FORMAT_ABGR8888; 0u |], "dmabuf_bad_dimensions")
       ("negative width", 16u, [| 21u; 0xFFFFFFFFu; 4u; DRM_FORMAT_ABGR8888; 0u |], "dmabuf_bad_dimensions")
       ("width 1281", 5120u, [| 21u; 1281u; 4u; DRM_FORMAT_ABGR8888; 0u |], "dmabuf_bad_dimensions")
       ("height 801", 16u, [| 21u; 4u; 801u; DRM_FORMAT_ABGR8888; 0u |], "dmabuf_bad_dimensions")
       ("width wraps stride", 16u, [| 21u; 0x40000004u; 4u; DRM_FORMAT_ABGR8888; 0u |], "dmabuf_bad_dimensions")
       ("max int", 16u, [| 21u; 0x7FFFFFFFu; 0x7FFFFFFFu; DRM_FORMAT_ABGR8888; 0u |], "dmabuf_bad_dimensions")
       ("padded stride", 20u, [| 21u; 4u; 4u; DRM_FORMAT_ABGR8888; 0u |], "dmabuf_stride_not_tight")
       ("short stride", 12u, [| 21u; 4u; 4u; DRM_FORMAT_ABGR8888; 0u |], "dmabuf_stride_not_tight")
       ("AR24", 16u, [| 21u; 4u; 4u; 0x34325241u; 0u |], "dmabuf_bad_format")
       ("wl_shm format", 16u, [| 21u; 4u; 4u; 0u; 0u |], "dmabuf_bad_format")
       ("y_invert flag", 16u, [| 21u; 4u; 4u; DRM_FORMAT_ABGR8888; 1u |], "dmabuf_bad_flags")
       ("buffer id 0", 16u, [| 0u; 4u; 4u; DRM_FORMAT_ABGR8888; 0u |], "dmabuf_buffer_bad_id")
       ("buffer id in use", 16u, [| 12u; 4u; 4u; DRM_FORMAT_ABGR8888; 0u |], "dmabuf_buffer_bad_id")
       ("truncated", 16u, [| 21u; 4u; 4u; DRM_FORMAT_ABGR8888 |], "dmabuf_params_invalid_request") |] do
    dmaOk "bad create params" dmaBadCreate 6u dmaParamsOp [| 20u |]
    dmaOk "bad create add" dmaBadCreate 20u dmaAdd (dmaPlane stride 7u)
    dmaRefused ("create " + what) reason dmaBadCreate 20u dmaCreate args
    dmaOk "bad create destroy" dmaBadCreate 20u ZWP_LINUX_BUFFER_PARAMS_OP_DESTROY [||]
dmaOk "planeless params" dmaBadCreate 6u dmaParamsOp [| 20u |]
dmaRefused "create without plane" "dmabuf_params_incomplete" dmaBadCreate 20u dmaCreate
    [| 21u; 4u; 4u; DRM_FORMAT_ABGR8888; 0u |]
dmaRefused "failed create consumes params" "dmabuf_params_already_used" dmaBadCreate 20u dmaAdd (dmaPlane 16u 7u)
dmaRefused "params id in use" "dmabuf_params_bad_id" dmaBadCreate 6u dmaParamsOp [| 20u |]
dmaOk "async params" dmaBadCreate 6u dmaParamsOp [| 22u |]
dmaOk "async add" dmaBadCreate 22u dmaAdd (dmaPlane 16u 7u)
dmaRefused "async create" "dmabuf_async_create_unsupported" dmaBadCreate 22u
    ZWP_LINUX_BUFFER_PARAMS_OP_CREATE [| 4u; 4u; DRM_FORMAT_ABGR8888; 0u |]
dmaRefused "async create consumes params" "dmabuf_params_already_used" dmaBadCreate 22u dmaCreate
    [| 21u; 4u; 4u; DRM_FORMAT_ABGR8888; 0u |]
checkEq "malformed creates never reach the host" 0 dmaBadCreate.Calls.Count

let dmaCreates = dmaConnect 3u
dmaOk "unknown resource params" dmaCreates 6u dmaParamsOp [| 20u |]
dmaOk "unknown resource add" dmaCreates 20u dmaAdd (dmaPlane 16u 99u)
dmaRefused "unknown resource" "dmabuf_resource_refused" dmaCreates 20u dmaCreate [| 21u; 4u; 4u; DRM_FORMAT_ABGR8888; 0u |]
dmaRefused "unknown resource retry" "dmabuf_params_already_used" dmaCreates 20u dmaCreate [| 21u; 4u; 4u; DRM_FORMAT_ABGR8888; 0u |]
dmaRefused "refused buffer has no object" "attach_unknown_buffer" dmaCreates 12u WL_SURFACE_OP_ATTACH [| 21u; 0u; 0u |]
dmaRefused "params is not a buffer" "attach_unknown_buffer" dmaCreates 12u WL_SURFACE_OP_ATTACH [| 20u; 0u; 0u |]
dmaOk "recycle params" dmaCreates 20u ZWP_LINUX_BUFFER_PARAMS_OP_DESTROY [||]
dmaRefused "destroyed params" "unknown_object" dmaCreates 20u dmaAdd (dmaPlane 16u 7u)
dmaOk "largest params" dmaCreates 6u dmaParamsOp [| 20u |]
dmaOk "largest add" dmaCreates 20u dmaAdd (dmaPlane 5120u 7u)
dmaOk "params outlive dmabuf" dmaCreates 6u ZWP_LINUX_DMABUF_OP_DESTROY [||]
dmaOk "largest create" dmaCreates 20u dmaCreate [| 21u; 1280u; 800u; DRM_FORMAT_XBGR8888; 0u |]
checkEq "one query per valid create"
    [| Queried (99u, 4, 4, DRM_FORMAT_ABGR8888); Queried (7u, 1280, 800, DRM_FORMAT_XBGR8888) |]
    (dmaCreates.Calls.ToArray())

let dmaV1 = dmaConnect 1u
dmaOk "v1 params" dmaV1 6u dmaParamsOp [| 20u |]
dmaOk "v1 add" dmaV1 20u dmaAdd (dmaPlane 16u 7u)
dmaRefused "v1 create_immed" "dmabuf_create_immed_needs_v2" dmaV1 20u dmaCreate [| 21u; 4u; 4u; DRM_FORMAT_ABGR8888; 0u |]

// 5f. An attach names one import, not whatever later holds its wl_buffer id.
let dmaDestroyBuffer p = dmaOk "dma buffer destroy" p 21u WL_BUFFER_OP_DESTROY [||]
let dmaShmBuffer (p: DmaPeer) =
    expectOk "dma SHM_CREATE" (feedRwl1Frame p.Session (Rwl1ShmCreate (10u, 64u)))
    dmaOk "dma create_pool" p 4u WL_SHM_OP_CREATE_POOL [| 10u; 64u |]
    dmaOk "dma shm buffer" p 10u WL_SHM_POOL_OP_CREATE_BUFFER [| 21u; 0u; 4u; 4u; 16u; WL_SHM_FORMAT_ARGB8888 |]
for (what, before, after, reason) in
    [| ("destroyed", (fun p -> dmaImport p 21u 7u), ignore, "dmabuf_commit_missing_buffer")
       ("same resource again", (fun p -> dmaImport p 21u 7u), (fun p -> dmaImport p 21u 7u), "dmabuf_stale_attachment")
       ("other resource", (fun p -> dmaImport p 21u 7u), (fun p -> dmaImport p 21u 8u), "dmabuf_stale_attachment")
       ("import to SHM", (fun p -> dmaImport p 21u 7u), dmaShmBuffer, "dmabuf_stale_attachment")
       ("SHM to import", dmaShmBuffer, (fun p -> dmaImport p 21u 7u), "dmabuf_stale_attachment") |] do
    let p = dmaConnect 3u
    before p
    dmaAttach p 21u
    dmaDestroyBuffer p
    after p
    dmaCommitRefused ("stale attach: " + what) reason p
    checkEq ("stale attach presents nothing: " + what) 0 (dmaPresents p).Length
    checkEq ("stale attach maps nothing: " + what) None (dmaMapping p)
    checkEq ("stale attach commits no pixels: " + what) 0 (drainCommittedFrames p.Session.Protocol).Length
let dmaReattach = dmaConnect 3u
dmaImport dmaReattach 21u 7u
dmaAttach dmaReattach 21u
dmaDestroyBuffer dmaReattach
dmaImport dmaReattach 21u 8u
dmaAttach dmaReattach 21u
dmaOk "reattached commit" dmaReattach 12u WL_SURFACE_OP_COMMIT [||]
checkEq "reattach presents the new import" [| (12u, 1L, dmaApp, dmaImage 8u 42u) |] (dmaPresents dmaReattach)

// 5g. The host refuses when the resource changed after import.
let dmaChanged = dmaConnect 3u
dmaImport dmaChanged 21u 7u
dmaChanged.Live.[7u] <- 43u
dmaAttach dmaChanged 21u
dmaOk "refused frame callback" dmaChanged 12u WL_SURFACE_OP_FRAME [| 30u |]
dmaCommitRefused "generation changed" "dmabuf_present_refused" dmaChanged
checkEq "host saw the imported generation" [| (12u, 1L, dmaApp, dmaImage 7u 41u) |] (dmaPresents dmaChanged)
checkEq "import is not queried again" 1 (dmaQueries dmaChanged)
checkEq "refused import is unmapped" None (dmaMapping dmaChanged)
checkEq "refusal has no software fallback" 0 (drainCommittedFrames dmaChanged.Session.Protocol).Length

// 5h. Only a configured toplevel may present.
let dmaRole = dmaPeer ()
dmaRegistry dmaRole
expectOk "role bind" (sendWire dmaRole.Session (dmaBind 3u))
dmaOk "role surface" dmaRole 3u WL_COMPOSITOR_OP_CREATE_SURFACE [| 12u |]
dmaImport dmaRole 21u 7u
dmaAttach dmaRole 21u
let dmaNoRole = "dmabuf_requires_configured_toplevel"
dmaCommitRefused "no role" dmaNoRole dmaRole
dmaOk "role xdg_surface" dmaRole 5u XDG_WM_BASE_OP_GET_XDG_SURFACE [| 16u; 12u |]
dmaCommitRefused "xdg_surface without toplevel" dmaNoRole dmaRole
dmaOk "role toplevel" dmaRole 16u XDG_SURFACE_OP_GET_TOPLEVEL [| 17u |]
let (_, _, dmaRoleConfigure) = decodeAllOutEvents dmaRole.Session |> Array.last
dmaCommitRefused "configure not acked" dmaNoRole dmaRole
for serial in [| 0u; 0xFFFFFFFFu; rdU32 dmaRoleConfigure 8 + 1u |] do
    dmaOk "forged ack" dmaRole 16u XDG_SURFACE_OP_ACK_CONFIGURE [| serial |]
    dmaCommitRefused (sprintf "forged ack %u" serial) dmaNoRole dmaRole
checkEq "no role presents nothing" 0 (dmaPresents dmaRole).Length
dmaOk "real ack" dmaRole 16u XDG_SURFACE_OP_ACK_CONFIGURE [| rdU32 dmaRoleConfigure 8 |]
dmaOk "configured commit" dmaRole 12u WL_SURFACE_OP_COMMIT [||]
checkEq "configured toplevel presents" 1 (dmaPresents dmaRole).Length

// 5i. Imports are shown 1:1 or not at all, both at import and afterwards.
let dmaViewport (p: DmaPeer) =
    expectOk "dma viewporter" (sendWire p.Session (mkBindMsg 2u GLOBAL_VIEWPORTER "wp_viewporter" 1u 7u))
    dmaOk "dma viewport" p 7u WP_VIEWPORTER_OP_GET_VIEWPORT [| 8u; 12u |]
for (what, id, op, args, reason) in
    [| ("scale", 12u, WL_SURFACE_OP_SET_BUFFER_SCALE, [| 2u |], "dmabuf_scale_unsupported")
       ("transform", 12u, WL_SURFACE_OP_SET_BUFFER_TRANSFORM, [| 1u |], "dmabuf_transform_unsupported")
       ("crop", 8u, WP_VIEWPORT_OP_SET_SOURCE, [| 256u; 0u; 512u; 1024u |], "dmabuf_crop_unsupported")
       ("source overflow", 8u, WP_VIEWPORT_OP_SET_SOURCE, [| 0x7FFFFFFFu; 0u; 1024u; 1024u |], "dmabuf_crop_unsupported")
       ("destination", 8u, WP_VIEWPORT_OP_SET_DESTINATION, [| 8u; 8u |], "dmabuf_viewport_unsupported")
       ("geometry", 16u, XDG_SURFACE_OP_SET_WINDOW_GEOMETRY, [| 1u; 1u; 2u; 2u |], "dmabuf_geometry_unsupported") |] do
    let before = dmaConnect 3u
    dmaViewport before
    dmaImport before 21u 7u
    dmaOk "nonidentity state" before id op args
    dmaAttach before 21u
    dmaCommitRefused ("import with " + what) reason before
    checkEq ("nothing presented with " + what) 0 (dmaPresents before).Length
    let after = dmaConnect 3u
    dmaViewport after
    dmaImport after 21u 7u
    dmaAttach after 21u
    dmaOk "identity import" after 12u WL_SURFACE_OP_COMMIT [||]
    dmaOk "later nonidentity state" after id op args
    dmaCommitRefused ("later " + what) reason after
    checkEq ("released image untouched by later " + what) 1 (dmaPresents after).Length
    checkEq ("no software frame for later " + what) 0 (drainCommittedFrames after.Session.Protocol).Length
let dmaIdentity = dmaConnect 3u
dmaViewport dmaIdentity
dmaImport dmaIdentity 21u 7u
dmaOk "identity source" dmaIdentity 8u WP_VIEWPORT_OP_SET_SOURCE [| 0u; 0u; 1024u; 1024u |]
dmaOk "identity geometry" dmaIdentity 16u XDG_SURFACE_OP_SET_WINDOW_GEOMETRY [| 0u; 0u; 4u; 4u |]
dmaAttach dmaIdentity 21u
dmaOk "identity commit" dmaIdentity 12u WL_SURFACE_OP_COMMIT [||]
checkEq "identity releases once" 1 (dmaReleases dmaIdentity 21u)
dmaOk "later identity destination" dmaIdentity 8u WP_VIEWPORT_OP_SET_DESTINATION [| 4u; 4u |]
dmaOk "viewport-only commit" dmaIdentity 12u WL_SURFACE_OP_COMMIT [||]
checkEq "viewport-only commit sends nothing" 0 (drainOutFrames dmaIdentity.Session).Length
checkEq "viewport-only commit presents nothing" 1 (dmaPresents dmaIdentity).Length

// 5j. A mapping keeps its generation until it ends, and never gets it back.
let dmaRemap = dmaConnect 3u
dmaImport dmaRemap 21u 7u
let dmaShow () =
    drainOutFrames dmaRemap.Session |> ignore
    dmaAttach dmaRemap 21u
    dmaOk "remap commit" dmaRemap 12u WL_SURFACE_OP_COMMIT [||]
    checkEq "one release per commit" 1 (dmaReleases dmaRemap 21u)
dmaShow ()
dmaShow ()
dmaOk "empty commit" dmaRemap 12u WL_SURFACE_OP_COMMIT [||]
checkEq "empty commit releases nothing" 0 (dmaReleases dmaRemap 21u)
checkEq "recommit keeps the mapping" (Some 1L) (dmaMapping dmaRemap)
dmaAttach dmaRemap 0u
dmaOk "detach commit" dmaRemap 12u WL_SURFACE_OP_COMMIT [||]
checkEq "detach unmaps" None (dmaMapping dmaRemap)
dmaShow ()
dmaOk "toplevel destroy" dmaRemap 17u XDG_TOPLEVEL_OP_DESTROY [||]
checkEq "toplevel destroy unmaps" None (dmaMapping dmaRemap)
drainOutFrames dmaRemap.Session |> ignore
dmaOk "new toplevel" dmaRemap 16u XDG_SURFACE_OP_GET_TOPLEVEL [| 18u |]
let (_, _, dmaNewConfigure) = decodeAllOutEvents dmaRemap.Session |> Array.last
dmaAttach dmaRemap 21u
dmaCommitRefused "old ack does not cover a new role" dmaNoRole dmaRemap
dmaOk "new ack" dmaRemap 16u XDG_SURFACE_OP_ACK_CONFIGURE [| rdU32 dmaNewConfigure 8 |]
expectOk "new app_id" (sendWire dmaRemap.Session (mkMsg 18u XDG_TOPLEVEL_OP_SET_APP_ID (wlStrBytes "waydroid.other")))
dmaShow ()
checkEq "presented mappings"
    [| (12u, 1L, dmaApp, dmaImage 7u 41u); (12u, 1L, dmaApp, dmaImage 7u 41u)
       (12u, 2L, dmaApp, dmaImage 7u 41u); (12u, 3L, "waydroid.other", dmaImage 7u 41u) |] (dmaPresents dmaRemap)
checkEq "remaps commit no pixels" 0 (drainCommittedFrames dmaRemap.Session.Protocol).Length

// 5k. SHM still works here, and a later import supersedes its queued frame.
let dmaMixed = dmaConnect 3u
expectOk "SHM on a DMA stream" (hwcFeed dmaMixed.Session (Array.concat (hwcPublish pixels)) 13)
checkEq "SHM frame on a DMA stream" [| hwcFrame pixels |] (hwcFrames dmaMixed.Session)
checkEq "SHM never reaches the backend" 0 dmaMixed.Calls.Count
dmaAttach dmaMixed 11u
dmaOk "queue an SHM frame" dmaMixed 12u WL_SURFACE_OP_COMMIT [||]
dmaImport dmaMixed 21u 7u
dmaAttach dmaMixed 21u
dmaOk "import over SHM" dmaMixed 12u WL_SURFACE_OP_COMMIT [||]
checkEq "import supersedes queued SHM" 0 (hwcFrames dmaMixed.Session).Length
checkEq "import keeps the SHM mapping" [| (12u, 1L, dmaApp, dmaImage 7u 41u) |] (dmaPresents dmaMixed)
dmaAttach dmaMixed 11u
dmaOk "SHM over import" dmaMixed 12u WL_SURFACE_OP_COMMIT [||]
checkEq "SHM after an import" [| hwcFrame pixels |] (hwcFrames dmaMixed.Session)

// 5l. Full tables and a full outbox are refused.
let dmaFull = dmaConnect 3u
for i = 0 to MAX_DMA_PARAMS - 1 do
    dmaOk "fill params" dmaFull 6u dmaParamsOp [| uint32 (100 + i) |]
dmaRefused "params table full" "dmabuf_params_table_full" dmaFull 6u dmaParamsOp [| 99u |]
dmaOk "free one params" dmaFull 100u ZWP_LINUX_BUFFER_PARAMS_OP_DESTROY [||]
dmaOk "reuse freed params" dmaFull 6u dmaParamsOp [| 100u |]
dmaOk "make room to import" dmaFull 100u ZWP_LINUX_BUFFER_PARAMS_OP_DESTROY [||]
for i = 0 to MAX_BUFFERS - 1 do
    dmaImport dmaFull (uint32 (400 + i)) 7u
dmaOk "one buffer too many: params" dmaFull 6u dmaParamsOp [| 20u |]
dmaOk "one buffer too many: add" dmaFull 20u dmaAdd (dmaPlane 16u 7u)
dmaRefused "buffer table full" "dmabuf_buffer_table_full" dmaFull 20u dmaCreate [| 399u; 4u; 4u; DRM_FORMAT_ABGR8888; 0u |]
checkEq "full table is not queried" MAX_BUFFERS (dmaQueries dmaFull)

let dmaFillOutbox (p: DmaPeer) =
    while p.Session.Protocol.TrySendEvent (encodeBufferRelease 999u) do ()
let dmaPressure = dmaConnect 3u
dmaImport dmaPressure 21u 7u
dmaAttach dmaPressure 21u
dmaFillOutbox dmaPressure
checkEq "undeliverable release" (Error "dmabuf_event_backpressure") (dmaWire dmaPressure 12u WL_SURFACE_OP_COMMIT [||])
checkEq "undeliverable release is not sent" 0 (dmaReleases dmaPressure 21u)
let dmaPressureBind = dmaPeer ()
dmaRegistry dmaPressureBind
dmaFillOutbox dmaPressureBind
checkEq "undeliverable formats" (Error "dmabuf_advert_backpressure") (sendWire dmaPressureBind.Session (dmaBind 3u))

// ============================================================================
// 6. Unmap, remap and close, as ordinary clients do them. Surface 12 is the
//    configured toplevel (xdg_surface 16, xdg_toplevel 17) of sections 4 and 5.
// ============================================================================

let lifeOk name (s: HvWayland.Session) id op args = expectOk name (sendWire s (mkMsg id op (mkU32Args args)))
let lifeEvents (s: HvWayland.Session) =
    decodeAllOutEvents s |> Array.map (fun (o, op, d) -> o, op, (if o = WL_DISPLAY_ID then rdU32 d 8 else 0u))
let lifeDeleted id = WL_DISPLAY_ID, WL_DISPLAY_EV_DELETE_ID, id

// 6a. Unmapping returns a toplevel to its initial state: the next empty commit
//     asks for a configure, once. One buffer and one callback id serve throughout.
let remapCycles what (s: HvWayland.Session) buffer (paint: int64 -> unit) (shown: int64 -> unit) =
    let name step = sprintf "remap %s: %s" what step
    let surface = s.Protocol.Surfaces |> Array.find (fun e -> e.InUse && e.SurfaceId = 12u)
    let show generation =
        paint generation
        lifeOk (name "attach") s 12u WL_SURFACE_OP_ATTACH [| buffer; 0u; 0u |]
        lifeOk (name "frame") s 12u WL_SURFACE_OP_FRAME [| 30u |]
        lifeOk (name "commit") s 12u WL_SURFACE_OP_COMMIT [||]
        checkEq (name (sprintf "mapping %d releases and completes once" generation))
            [| (buffer, WL_BUFFER_EV_RELEASE, 0u); (30u, WL_CALLBACK_EV_DONE, 0u); lifeDeleted 30u |] (lifeEvents s)
        shown generation
    drainOutFrames s |> ignore
    show 1L
    for generation in [| 2L; 3L |] do
        let acked = surface.LastAckedSerial
        lifeOk (name "detach") s 12u WL_SURFACE_OP_ATTACH [| 0u; 0u; 0u |]
        lifeOk (name "detach commit") s 12u WL_SURFACE_OP_COMMIT [||]
        checkEq (name "detach alone sends nothing") [||] (lifeEvents s)
        checkEq (name "detach unmaps") true surface.RawFrame.IsNone
        lifeOk (name "empty remap commit") s 12u WL_SURFACE_OP_COMMIT [||]
        let configured = decodeAllOutEvents s
        checkEq (name (sprintf "empty commit configures mapping %d" generation))
            [| (17u, XDG_TOPLEVEL_EV_CONFIGURE); (16u, XDG_SURFACE_EV_CONFIGURE) |]
            (configured |> Array.map (fun (o, op, _) -> o, op))
        let serial =
            configured |> Array.tryPick (fun (o, op, d) ->
                if o = 16u && op = XDG_SURFACE_EV_CONFIGURE then Some (rdU32 d 8) else None)
        check (name "configure serial is fresh") (serial |> Option.exists (fun fresh -> fresh > acked))
        lifeOk (name "further empty commit") s 12u WL_SURFACE_OP_COMMIT [||]
        checkEq (name "further empty commit is silent") [||] (lifeEvents s)
        serial |> Option.iter (fun fresh -> lifeOk (name "ack") s 16u XDG_SURFACE_OP_ACK_CONFIGURE [| fresh |])
        show generation

let lifeShmServer () =
    let s = hwcServer ()
    // Everything in hwcPublish up to the buffer; the attach and commit are the test's.
    expectOk "life SHM buffer" (hwcFeed s (Array.concat (Array.take 4 (hwcPublish pixels))) 4096)
    s

let remapShm = lifeShmServer ()
let remapPixels generation = if generation % 2L = 1L then pixels else pixels2
remapCycles "SHM" remapShm 11u
    (fun generation -> expectOk "remap SHM paint" (feedRwl1Frame remapShm (Rwl1ShmData (10u, 0u, remapPixels generation))))
    (fun generation ->
        checkEq (sprintf "remap SHM: mapping %d content" generation) [| (12u, generation, remapPixels generation) |]
            (drainCommittedFrames remapShm.Protocol |> Array.map (fun f -> f.SurfaceId, f.Generation, f.Pixels)))

let remapDma = dmaConnect 3u
dmaImport remapDma 21u 7u
remapCycles "DMA" remapDma.Session 21u ignore (fun generation ->
    checkEq (sprintf "remap DMA: mappings up to %d" generation)
        [| for g in 1L .. generation -> 12u, g, dmaApp, dmaImage 7u 41u |] (dmaPresents remapDma))

// 6b. Destroying a surface drops its uncommitted frame callbacks: no done, but
//     one delete_id each, and another surface's callback stays pending.
let closing = lifeShmServer ()
let closingShow surface =
    lifeOk "closing attach" closing surface WL_SURFACE_OP_ATTACH [| 11u; 0u; 0u |]
    lifeOk "closing commit" closing surface WL_SURFACE_OP_COMMIT [||]
let closingOpen () = lifeOk "closing surface" closing 3u WL_COMPOSITOR_OP_CREATE_SURFACE [| 13u |]
let closingFrames () =
    for callback in [| 31u; 32u |] do
        lifeOk "closing frame" closing 13u WL_SURFACE_OP_FRAME [| callback |]
closingShow 12u
closingOpen ()
closingShow 13u
lifeOk "surviving frame" closing 12u WL_SURFACE_OP_FRAME [| 33u |]
drainOutFrames closing |> ignore
closingFrames ()
checkEq "uncommitted callbacks are silent" [||] (lifeEvents closing)
lifeOk "close with a pending redraw" closing 13u WL_SURFACE_OP_DESTROY [||]
// The protocol does not order these three.
checkEq "close deletes the surface and both callbacks once" [| lifeDeleted 13u; lifeDeleted 31u; lifeDeleted 32u |]
    (lifeEvents closing |> Array.sort)
lifeOk "surviving commit" closing 12u WL_SURFACE_OP_COMMIT [||]
checkEq "surviving callback completes alone" [| (33u, WL_CALLBACK_EV_DONE, 0u); lifeDeleted 33u |] (lifeEvents closing)
closingOpen ()
closingFrames ()
lifeOk "reused callbacks commit" closing 13u WL_SURFACE_OP_COMMIT [||]
checkEq "reused callback ids complete once"
    [| (31u, WL_CALLBACK_EV_DONE, 0u); lifeDeleted 31u; (32u, WL_CALLBACK_EV_DONE, 0u); lifeDeleted 32u |]
    (lifeEvents closing)

printfn "HvWayland tests: %d passed, %d failed" passed failed
if failed > 0 then exit 1
