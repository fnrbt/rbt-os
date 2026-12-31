module NtCsrEndpoint

open Units
open NtStatus
open NtRecord.Wire
open NtCsrCapture

// One prebound ApiPort. No port name, caller ID, or destination handle comes
// from the guest. The capture allocation is the only grant in its exchange.
let captureStart = 512<bytes>
let captureCapacity = 3072<bytes>
let private replyStatus = 52<bytes>
let private disconnectStatus = -1073741769<status> // STATUS_PORT_DISCONNECTED
let private revisionMismatch = -1073741735<status>
let private serverId = 0xF5C0
let private protocolVersion = 1

let private connectInfo = dataOffset + 8<bytes>
let private connectSize = 24<bytes>
let private infoSize = 8<bytes>

type private State =
    | Unconnected
    | Listening of negotiated: bool
    | Requested of negotiated: bool * Capture
    | Disconnected

type Port = private { mutable State: State }

let create () = { State = Unconnected }

let private serial port action =
#if RBT
    // The host is the sole owner of this port and the guest is stopped.
    action ()
#else
    lock port action
#endif

let connect port =
    serial port (fun () ->
        match port.State with
        | Unconnected -> port.State <- Listening false; success
        | Disconnected -> disconnectStatus
        | _ -> invalidHandle)

let private disconnect port =
    match port.State with
    | Disconnected -> disconnectStatus
    | Unconnected -> invalidHandle
    | state ->
        port.State <- Disconnected
        match state with
        | Requested (_, request) -> discard request |> ignore
        | _ -> ()
        success

let retire port =
    serial port (fun () ->
        match port.State with
        | Unconnected -> port.State <- Disconnected
        | _ -> disconnect port |> ignore)

let close port = serial port (fun () -> disconnect port)

let private enqueue port negotiated result =
    match result with
    | Error code -> code
    | Ok request -> port.State <- Requested (negotiated, request); success

let submit port message section =
    serial port (fun () ->
        match port.State with
        | Disconnected -> disconnectStatus
        | Listening negotiated ->
            let grant =
                match section with
                | None -> Ok None
                | Some view when not (isNull view) && size view <= captureStart + captureCapacity + 1<bytes> ->
                    match grantCapture view captureStart (size view - captureStart - 1<bytes>) with
                    | Ok bound -> Ok (Some bound)
                    | Error code -> Error code
                | Some _ -> Error invalidParameter
            match grant with
            | Error code -> code
            | Ok bound -> enqueue port negotiated (receive bound message)
        | _ -> invalidHandle)

// CsrpClientConnect (CSRSRV's API zero) negotiates the FSC service's wire
// revision and announces its bounded capture size. No other server is granted.
let private negotiate request alreadyConnected =
    match apiNumber request, inlineLength request with
    | Ok 0, Ok length when length = connectSize ->
        match readInline request dataOffset connectSize with
        | Error code -> code
        | Ok data ->
            if readU32 data 4<bytes> <> 0 || readU32 data 20<bytes> <> 0
               || readU32 data 16<bytes> <> int infoSize then invalidParameter
            elif readU32 data 0<bytes> <> serverId then accessDenied
            elif alreadyConnected then nameCollision
            else
                match read request connectInfo 2 4<bytes> with
                | Error code -> code
                | Ok info ->
                    let oldest = readU32 info 0<bytes>
                    let newest = readU32 info 4<bytes>
                    if oldest < 1 || newest < oldest then invalidParameter
                    elif oldest > protocolVersion then revisionMismatch
                    else
                        writeU32 info 0<bytes> protocolVersion
                        writeU32 info 4<bytes> (int captureCapacity)
                        match write request connectInfo info with
                        | Error code -> code
                        | Ok () -> success
    | _ -> invalidParameter

let private replyRequest port =
    match port.State with
    | Disconnected -> Error disconnectStatus
    | Requested (negotiated, request) ->
        let code = negotiate request negotiated
        port.State <- Listening (negotiated || code = success)
        if code = success then release request code else reject request code
    | _ -> Error invalidHandle

let reply port = serial port (fun () -> replyRequest port)

/// Pure-F# zero-Exchange-page CSR message processor used by the `rbt_ring`
/// zero-syscall transport (replaces single-page `0x1006c` Exchange traps).
/// Accepts the CSR_API_MESSAGE bytes and an optional CSR_CAPTURE_BUFFER slice
/// directly from an `rbt_ring` slot (<= 4080 bytes total) and returns
/// `(ntStatus, replyMsgBytes, updatedCaptureBytes option)`.
let processMessage (port: Port) (wire: byte[]) (captureOpt: byte[] option) : struct (int<status> * byte[] * byte[] option) =
    serial port (fun () ->
        if isNull wire || not (validMessageLength (size wire)) then
            struct (invalidParameter, [||], None)
        else
            match port.State with
            | Disconnected -> struct (disconnectStatus, [||], None)
            | Listening negotiated ->
                let mutable sectionView : byte[] option = None
                let grant =
                    match captureOpt with
                    | None -> Ok None
                    | Some cap ->
                        if isNull cap || not (validCaptureLength (size cap) captureCapacity) then
                            Error invalidParameter
                        else
                            // Materialize a bounded capture window matching captureStart..captureStart+cap.Length+1
                            let section = Array.zeroCreate<byte> (int captureStart + cap.Length + 1)
                            for i = 0 to cap.Length - 1 do
                                section.[int captureStart + i] <- cap.[i]
                            sectionView <- Some section
                            match grantCapture section captureStart (cap.Length * 1<bytes>) with
                            | Ok bound -> Ok (Some bound)
                            | Error code -> Error code
                match grant with
                | Error code -> struct (code, [||], None)
                | Ok bound ->
                    let submitted = enqueue port negotiated (receive bound wire)
                    if submitted <> success then struct (submitted, [||], None)
                    else
                        match replyRequest port with
                        | Error code -> struct (code, [||], None)
                        | Ok response ->
                            let outCap =
                                match sectionView, captureOpt with
                                | Some section, Some orig when readU32 response replyStatus = 0 ->
                                    let updated = Array.zeroCreate<byte> orig.Length
                                    for i = 0 to orig.Length - 1 do
                                        updated.[i] <- section.[int captureStart + i]
                                    Some updated
                                | _ -> None
                            struct (success, response, outCap)
            | _ -> struct (invalidHandle, [||], None))

#if RBT
let private copyIn page offset length =
    let wire: byte[] = Array.zeroCreate (int length)
    for i = 0 to wire.Length - 1 do
        wire.[i] <- byte (kRd8 page (offset + i * 1<bytes>))
    wire

let private copyOut page offset (wire: byte[]) =
    for i = 0 to wire.Length - 1 do
        kWr8 page (offset + i * 1<bytes>) (int wire.[i])

let private nativeRequest port page length negotiated =
    let wire = copyIn page 0<bytes> length
    let mutable view = None
    let request =
        receiveOwned wire captureStart (fun () ->
            let extent = kRd32 page captureStart * 1<bytes>
            if not (validCaptureLength extent captureCapacity) then Error invalidParameter
            else
                let storage = copyIn page captureStart extent
                view <- Some storage
                Ok storage)
    let submitted = enqueue port negotiated request
    if submitted <> success then submitted
    else
        match replyRequest port with
        | Error code -> code
        | Ok response ->
            match view with
            | Some storage when readU32 response replyStatus = 0 -> copyOut page captureStart storage
            | _ -> ()
            copyOut page 0<bytes> response
            success

// Cold legacy 0x1006c fallback for single-page Exchange mode. New direct NT
// processes route CSR calls over `rbt_ring` via `processMessage` (0 syscalls).
let nativeCall port (page: KPtr) op length =
    let code =
        match op, length with
        | 0L, 0L -> connect port
        | 2L, 0L -> close port
        | 1L, n when n >= 0L && n <= 376L && validMessageLength (int n * 1<bytes>) ->
            match port.State with
            | Disconnected -> disconnectStatus
            | Listening negotiated -> nativeRequest port page (int n * 1<bytes>) negotiated
            | _ -> invalidHandle
        | _ -> invalidParameter
    u32ToI64 (int code)
#endif
