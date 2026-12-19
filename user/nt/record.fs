module NtRecord

open NtStatus

open Units

type DecodedRecord =
    { Status: int<status>
      Op: int
      Handle: int<handle>
      Rights: int<access>
      Flags: int
      Name: byte[] }

let private headerSize = 12<bytes>
let private invalidRecord () : DecodedRecord =
    { Status = invalidParameter; Op = 0; Handle = 0<handle>; Rights = 0<access>
      Flags = 0; Name = [||] }

module Wire =
    let size (source: byte[]) = source.Length * 1<bytes>

    let contains (available: int<bytes>) (offset: int<bytes>) (length: int<bytes>) =
        offset >= 0<bytes> && offset <= available && length >= 0<bytes> && length <= available - offset

    // The caller checks the complete field range before using these primitives.
    let readByte (source: byte[]) (offset: int<bytes>) =
        int source.[int offset]

    let readU16 source offset =
        readByte source offset ||| (readByte source (offset + 1<bytes>) <<< 8)

    let readU32 source offset =
        sx32 (int64 (readU16 source offset) ||| (int64 (readU16 source (offset + 2<bytes>)) <<< 16))

    let writeU16 (target: byte[]) (offset: int<bytes>) (value: int) =
        target.[int offset] <- byte (value &&& 255)
        target.[int (offset + 1<bytes>)] <- byte ((value >>> 8) &&& 255)

    let writeU32 target offset value =
        writeU16 target offset value
        writeU16 target (offset + 2<bytes>) (value >>> 16)

open Wire

let private isFlatName (source: byte[]) (start: int<bytes>) (length: int<bytes>) : bool =
    let finish = start + length
    let mutable offset = start
    let mutable valid = true
    while valid && offset < finish do
        let codeUnit = readU16 source offset
        valid <- codeUnit <> 0 && codeUnit <> 0x005C
        offset <- offset + 2<bytes>
    valid

// The source is a private copy of the input. The decoded name owns its bytes.
let decode (source: byte[]) (start: int<bytes>) (length: int<bytes>) : DecodedRecord =
    if length < headerSize || not (contains (size source) start length) then
        invalidRecord ()
    else
        let op = readByte source start
        let flags = readByte source (start + 1<bytes>)
        let nameLength = readU16 source (start + 2<bytes>) * 1<bytes>
        if op < 1 || op > 6 || nameLength <> length - headerSize then
            invalidRecord ()
        elif op <= 2 then
            // Create (1) and open (2) carry a name and requested access, not a handle.
            if (op = 1 && flags &&& 7 <> flags) || (op = 2 && flags <> 0)
               || nameLength < 2<bytes> || nameLength > 512<bytes> || (int nameLength &&& 1) <> 0
               || readU32 source (start + 4<bytes>) <> 0 then
                invalidRecord ()
            else
                let nameStart = start + headerSize
                if not (isFlatName source nameStart nameLength) then
                    invalidRecord ()
                else
                    let name: byte[] = Array.zeroCreate (int nameLength)
                    let mutable i = 0<bytes>
                    while i < nameLength do
                        name.[int i] <- source.[int (nameStart + i)]
                        i <- i + 1<bytes>
                    { Status = success; Op = op; Handle = 0<handle>
                      Rights = readU32 source (start + 8<bytes>) * 1<access>
                      Flags = flags; Name = name }
        elif flags <> 0 || nameLength <> 0<bytes> || readU32 source (start + 8<bytes>) <> 0 then
            invalidRecord ()
        else
            { Status = success; Op = op; Handle = readU32 source (start + 4<bytes>) * 1<handle>
              Rights = 0<access>; Flags = 0; Name = [||] }
