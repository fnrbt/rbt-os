module NtCsrCapture

open Units
open NtStatus
open NtRecord.Wire

// ReactOS x64 PORT_MESSAGE and CSR_API_MESSAGE, with kernel-owned LPC fields
// zeroed. A capture reference is a section offset; a captured argument is a
// capture-relative offset. Both occupy 64-bit slots with a zero high word.
let private portHeader = 40<bytes>
let private apiField = 48<bytes>
let private statusField = 52<bytes>
let dataOffset = 64<bytes>
let private pointerSize = 8<bytes>
let private messageLimit = dataOffset + 39 * pointerSize

// CSR_CAPTURE_BUFFER keeps the native header/table positions, but never holds
// a PreviousCaptureBuffer, BufferEnd, or an absolute address in its table.
let private countField = 16<bytes>
let private captureHeader = 32<bytes>
let private sectionLimit = 65536<bytes>

let validMessageLength length = length >= dataOffset && length <= messageLimit

let validCaptureLength length capacity =
    length >= captureHeader && length <= capacity && (int length &&& 3) = 0

let private serial gate action =
#if RBT
    // The ring-3 host runs one call at a time, with the guest stopped.
    action ()
#else
    lock gate action
#endif

type private GrantState = Ready | Encoded | Claimed

// The port owner grants one exact start and a bounded window in its section.
// The wire never grants access to a different allocation, even in that section.
type Grant = private {
    Section: byte[]
    Start: int<bytes>
    Capacity: int<bytes>
    mutable State: GrantState
}

type Argument = {
    Field: int<bytes>         // Offset of the argument slot from the message start.
    Length: int<bytes>        // Zero encodes a null argument and a zero table entry.
    Input: byte[]             // A short or empty input leaves the remainder zeroed.
}

type private Snapshot = {
    Message: byte[]
    Storage: (Grant option * byte[]) option
    Fields: uint64
}

type Capture = private { mutable Live: Snapshot option }

let private aligned (alignment: int<bytes>) (offset: int<bytes>) =
    (int offset &&& (int alignment - 1)) = 0

let private align4 (length: int<bytes>) = ((int length + 3) &&& ~~~3) * 1<bytes>

let private slotFits limit offset =
    offset >= dataOffset && aligned pointerSize offset && contains limit offset pointerSize

let private fieldBit offset = 1UL <<< (int (offset - dataOffset) / int pointerSize)

let private zeroHigh source offset = readU32 source (offset + 4<bytes>) = 0

let private clearWords source first finish =
    let mutable offset = first
    while offset < finish && readU32 source offset = 0 do
        offset <- offset + 4<bytes>
    offset = finish

let private copyBytes (source: byte[]) start (target: byte[]) destination length =
    for i = 0 to length - 1 do
        target.[destination + i] <- source.[start + i]

let private copySlice source (start: int<bytes>) (length: int<bytes>) =
    if length = 0<bytes> then [||]
    else
        let copy = Array.zeroCreate<byte> (int length)
        copyBytes source (int start) copy 0 (int length)
        copy

let grantCapture (section: byte[]) start capacity =
    if isNull section || size section > sectionLimit || start < pointerSize || not (aligned pointerSize start)
       || capacity < captureHeader || not (contains (size section) start capacity) then
        Error invalidParameter
    else
        Ok { Section = section; Start = start; Capacity = capacity; State = Ready }

let private withGrant grant action =
    match grant with
    | Some view -> serial view (fun () -> action view.State)
    | None -> action Ready

let rec private argumentCount count (arguments: Argument list) =
    match arguments with
    | [] -> count
    | _ :: rest when count < int ((messageLimit - dataOffset) / pointerSize) -> argumentCount (count + 1) rest
    | _ -> -1

// Client-side CsrAllocateMessagePointer/CsrCaptureMessageBuffer and the
// normalized CsrClientCallServer send. All checks precede writes to the view.
let encodeRequest grant (apiNumber: int) (inlineData: byte[]) (arguments: Argument list) =
    withGrant grant (fun state ->
        let count = argumentCount 0 arguments
        if state <> Ready then Error invalidHandle
        elif count < 0 || isNull inlineData || size inlineData > messageLimit - dataOffset then Error invalidParameter
        else
            let messageSize = dataOffset + size inlineData
            let tableEnd = captureHeader + count * pointerSize
            let mutable valid = true
            let mutable fields = 0UL
            let mutable next = tableEnd
            let mutable captureSize = tableEnd
            for argument in arguments do
                if valid then
                    if not (slotFits messageSize argument.Field) || not (contains sectionLimit 0<bytes> argument.Length)
                       || isNull argument.Input || size argument.Input > argument.Length then
                        valid <- false
                    else
                        let bit = fieldBit argument.Field
                        if fields &&& bit <> 0UL then valid <- false
                        else
                            fields <- fields ||| bit
                            if argument.Length <> 0<bytes> then
                                // Upstream's receiver requires a pointer-sized tail at each target.
                                captureSize <- max captureSize (next + pointerSize)
                                next <- next + align4 argument.Length
                                captureSize <- max captureSize next
                                valid <- captureSize <= sectionLimit
            let captureFits =
                match grant with
                | None -> count = 0
                | Some view -> captureSize <= view.Capacity && captureSize < size view.Section - view.Start
            if not valid || not captureFits then Error invalidParameter
            else
                let message = Array.zeroCreate<byte> (int messageSize)
                writeU16 message 0<bytes> (int (messageSize - portHeader))
                writeU16 message 2<bytes> (int messageSize)
                writeU32 message apiField apiNumber
                copyBytes inlineData 0 message (int dataOffset) inlineData.Length
                match grant with
                | None -> ()
                | Some view ->
                    writeU32 message portHeader (int view.Start)
                    for i = int view.Start to int (view.Start + captureSize) - 1 do
                        view.Section.[i] <- 0uy
                    writeU32 view.Section view.Start (int captureSize)
                    writeU32 view.Section (view.Start + countField) count
                    let mutable table = view.Start + captureHeader
                    let mutable target = tableEnd
                    for argument in arguments do
                        writeU32 message argument.Field (if argument.Length = 0<bytes> then 0 else int target)
                        writeU32 message (argument.Field + 4<bytes>) 0
                        if argument.Length <> 0<bytes> then
                            writeU32 view.Section table (int argument.Field)
                            copyBytes argument.Input 0 view.Section (int (view.Start + target)) argument.Input.Length
                            target <- target + align4 argument.Length
                        table <- table + pointerSize
                    view.State <- Encoded
                Ok message)

let private captureSnapshot destination message captured =
    let length = size captured
    let count = readU32 captured countField
    if readU32 captured 0<bytes> <> int length || count < 0 || count > 65535
       || count > int ((length - captureHeader) / pointerSize)
       || not (clearWords captured 4<bytes> countField)
       || not (clearWords captured (countField + 4<bytes>) captureHeader) then
        Error invalidParameter
    else
        let tableEnd = captureHeader + count * pointerSize
        let mutable entry = captureHeader
        let mutable fields = 0UL
        let mutable valid = true
        while valid && entry < tableEnd do
            let fieldOffset = readU32 captured entry * 1<bytes>
            if not (zeroHigh captured entry) then valid <- false
            elif fieldOffset <> 0<bytes> then
                if not (slotFits (size message) fieldOffset) || not (zeroHigh message fieldOffset) then
                    valid <- false
                else
                    let bit = fieldBit fieldOffset
                    let target = readU32 message fieldOffset * 1<bytes>
                    if fields &&& bit <> 0UL || target < tableEnd || not (aligned 4<bytes> target)
                       || not (contains length target pointerSize) then
                        valid <- false
                    else
                        fields <- fields ||| bit
            entry <- entry + pointerSize
        if valid then
            match destination with
            | Some view -> view.State <- Claimed
            | None -> ()
            Ok { Live = Some { Message = message; Storage = Some (destination, captured); Fields = fields } }
        else Error invalidParameter

let private parseMessage message attach =
    let length = size message
    if readU16 message 2<bytes> <> int length || readU16 message 0<bytes> <> int (length - portHeader)
       || not (clearWords message 4<bytes> portHeader) || not (zeroHigh message portHeader)
       || not (clearWords message statusField dataOffset) then
        Error invalidParameter
    else attach (readU32 message portHeader * 1<bytes>)

let private plainMessage message = Ok { Live = Some { Message = message; Storage = None; Fields = 0UL } }

let receive grant (wire: byte[]) =
    withGrant grant (fun state ->
        if state = Claimed then Error invalidHandle
        elif isNull wire || not (validMessageLength (size wire)) then Error invalidParameter
        else
            let message = copySlice wire 0<bytes> (size wire)
            parseMessage message (fun offset ->
                match grant with
                | Some view when offset = view.Start ->
                    let length = readU32 view.Section view.Start * 1<bytes>
                    // Even the computed capture end is exclusive in CsrCaptureArguments.
                    if not (validCaptureLength length view.Capacity) || length >= size view.Section - view.Start then
                        Error invalidParameter
                    else captureSnapshot (Some view) message (copySlice view.Section view.Start length)
                | None when offset = 0<bytes> -> plainMessage message
                | _ -> Error invalidParameter))

#if RBT
// The native adapter takes each buffer directly from the stopped guest into
// private storage. Owned arrays need neither a second copy nor a heap grant.
let receiveOwned message captureStart loadCapture =
    parseMessage message (fun offset ->
        if offset = 0<bytes> then plainMessage message
        elif offset <> captureStart then Error invalidParameter
        else
            match loadCapture () with
            | Ok captured -> captureSnapshot None message captured
            | Error code -> Error code)
#endif

let private withCapture capture action =
    serial capture (fun () ->
        match capture.Live with
        | None -> Error invalidHandle
        | Some snapshot -> action snapshot)

let apiNumber capture = withCapture capture (fun snapshot -> Ok (readU32 snapshot.Message apiField))

let inlineLength capture = withCapture capture (fun snapshot -> Ok (size snapshot.Message - dataOffset))

// As in CsrValidateMessageBuffer, authority is over the registered slot and
// its bounded suffix of the capture, not a claimed allocation length on wire.
// Null + zero elements is the only exception to requiring a registered slot.
let private select snapshot field elementCount (elementSize: int<bytes>) =
    if elementCount < 0 || elementSize <= 0<bytes> || not (slotFits (size snapshot.Message) field) then
        Error invalidParameter
    else
        let target = readU32 snapshot.Message field * 1<bytes>
        if target = 0<bytes> && zeroHigh snapshot.Message field && elementCount = 0 then
            Ok (struct ([||], 0<bytes>, 0<bytes>))
        else
            let length = int64 elementCount * bytesI64 elementSize
            match snapshot.Storage with
            | Some (_, captured) when snapshot.Fields &&& fieldBit field <> 0UL && length <= bytesI64 (size captured - target) ->
                Ok (struct (captured, target, bytesI32 length))
            | _ -> Error invalidParameter

let read capture field elementCount elementSize =
    withCapture capture (fun snapshot ->
        match select snapshot field elementCount elementSize with
        | Ok (struct (captured, offset, length)) -> Ok (copySlice captured offset length)
        | Error code -> Error code)

let write capture field (data: byte[]) =
    withCapture capture (fun snapshot ->
        if isNull data then Error invalidParameter
        else
            match select snapshot field data.Length 1<bytes> with
            | Ok (struct (captured, offset, length)) ->
                copyBytes data 0 captured (int offset) (int length)
                Ok ()
            | Error code -> Error code)

let readInline capture offset length =
    withCapture capture (fun snapshot ->
        if offset < dataOffset || not (contains (size snapshot.Message) offset length) then Error invalidParameter
        else Ok (copySlice snapshot.Message offset length))

// Bound the terminator scan before reading even the first UTF-16 code unit.
let readUnicodeString capture field =
    withCapture capture (fun snapshot ->
        match select snapshot field 1 2<bytes> with
        | Error code -> Error code
        | Ok (struct (captured, start, _)) ->
            let finish = size captured - 2<bytes>
            let mutable offset = start
            while offset <= finish && readU16 captured offset <> 0 do
                offset <- offset + 2<bytes>
            if offset > finish then Error invalidParameter
            else Ok (copySlice captured start (offset + 2<bytes> - start)))

// CsrReleaseCapturedArguments copies back only into the original grant. The
// reply already holds offsets, so no reverse pointer conversion is necessary.
let private finish capture (replyStatus: int<status>) copyBack =
    withCapture capture (fun snapshot ->
        capture.Live <- None
        if copyBack then
            match snapshot.Storage with
            | Some (Some view, captured) -> copyBytes captured 0 view.Section (int view.Start) captured.Length
            | _ -> ()
        writeU32 snapshot.Message statusField (int replyStatus)
        Ok snapshot.Message)

let release capture replyStatus = finish capture replyStatus true

let reject capture replyStatus = finish capture replyStatus false

let discard capture =
    withCapture capture (fun _ ->
        capture.Live <- None
        Ok ())
