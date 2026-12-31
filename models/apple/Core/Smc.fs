namespace FakeApple

open System
open System.Collections.Generic

type SmcKeyEntry =
    { Key: uint32
      TypeCode: uint32
      Flags: byte
      mutable Data: byte[] }

/// Apple SMC (System Management Controller) model behind RTKit endpoint 0x20 + 1 MiB SRAM.
/// Handles Linux `macsmc.c`, `macsmc-reboot.c`, `gpio-macsmc.c`, and bare-metal RBT-OS poweroff!
type AppleSmcModel(host: IHost, mbox: AppleAscMailbox) =
    let sram = Array.zeroCreate<byte> (int MemMap.SmcSramSize)
    // EP 0x00 (MGMT) in base0, EP 0x20 (SMC) in base1 bit 0!
    let rtkit = RtkitEngine("smc", mbox, 1u, 1u, false)
    let keys = List<SmcKeyEntry>()
    let keyMap = Dictionary<uint32, SmcKeyEntry>()
    let mutable smcInitialized = false
    let mutable cmdsHandled = 0UL
    let mutable poweroffRequested = false

    let addKey (k: uint32) (tc: uint32) (flags: byte) (data: byte[]) =
        let e = { Key = k; TypeCode = tc; Flags = flags; Data = data }
        keys.Add(e)
        keyMap.[k] <- e

    let kHashKey = Bytes.fourCC '#' 'K' 'E' 'Y'
    let kNtap    = Bytes.fourCC 'N' 'T' 'A' 'P'
    let kMbse    = Bytes.fourCC 'M' 'B' 'S' 'E'
    let kOff1    = Bytes.fourCC 'o' 'f' 'f' '1'
    let kOffw    = Bytes.fourCC 'o' 'f' 'f' 'w'
    let kPhra    = Bytes.fourCC 'p' 'h' 'r' 'a'
    let kRest    = Bytes.fourCC 'r' 'e' 's' 't'

    do
        // Populate standard Apple Silicon SMC keys (sorted lexicographically like real SMC)
        addKey kHashKey (Bytes.fourCC 'u' 'i' '3' '2') 0x80uy [| 0uy; 0uy; 0uy; 6uy |]
        addKey kMbse    (Bytes.fourCC 'u' 'i' '3' '2') 0xC0uy [| 0uy; 0uy; 0uy; 0uy |]
        addKey kNtap    (Bytes.fourCC 'f' 'l' 'a' 'g') 0xC0uy [| 0uy |]
        addKey (Bytes.fourCC 'g' 'P' '0' '0') (Bytes.fourCC 'u' 'i' '3' '2') 0xC0uy [| 0uy; 0uy; 0uy; 0uy |]
        addKey (Bytes.fourCC 'g' 'P' '0' '1') (Bytes.fourCC 'u' 'i' '3' '2') 0xC0uy [| 0uy; 0uy; 0uy; 0uy |]
        addKey (Bytes.fourCC 'z' 'E' 'N' 'D') (Bytes.fourCC 'u' 'i' '3' '2') 0x80uy [| 0uy; 0uy; 0uy; 0uy |]
        // Update #KEY count (big-endian u32)
        let cnt = uint32 keys.Count
        keyMap.[kHashKey].Data <- [| byte (cnt >>> 24); byte (cnt >>> 16); byte (cnt >>> 8); byte cnt |]

    let makeReply (result: byte) (msgId: byte) (size: byte) (data: uint32) : uint64 =
        uint64 result
        ||| (uint64 (msgId &&& 0xFuy) <<< 12)
        ||| (uint64 size <<< 16)
        ||| (uint64 data <<< 32)

    let handleSmcApp (ep: byte) (msg: uint64) =
        if ep = 0x20uy then
            let cmd = byte (msg &&& 0xFFUL)
            let msgId = byte ((msg >>> 12) &&& 0xFUL)
            let size = int ((msg >>> 16) &&& 0xFFUL)
            let arg = uint32 (msg >>> 32)
            cmdsHandled <- cmdsHandled + 1UL

            match cmd with
            | 0x17uy -> // SMC_MSG_INITIALIZE -> reply with SRAM IOVA
                smcInitialized <- true
                rtkit.SendApp(0x20uy, MemMap.SmcSramBase)
            | 0x10uy -> // SMC_MSG_READ_KEY
                match keyMap.TryGetValue(arg) with
                | true, entry ->
                    let rlen = min size entry.Data.Length
                    if rlen <= 4 then
                        let mutable v = 0u
                        for i in 0 .. rlen - 1 do
                            v <- v ||| (uint32 entry.Data.[i] <<< (i * 8))
                        rtkit.SendApp(0x20uy, makeReply 0uy msgId (byte rlen) v)
                    else
                        Array.Copy(entry.Data, 0, sram, 0, rlen)
                        rtkit.SendApp(0x20uy, makeReply 0uy msgId (byte rlen) 0u)
                | false, _ ->
                    // Key not found (SMC error 0x84)
                    rtkit.SendApp(0x20uy, makeReply 0x84uy msgId 0uy 0u)
            | 0x11uy -> // SMC_MSG_WRITE_KEY
                let wlen = min 255 size
                let written = Array.zeroCreate<byte> wlen
                Array.Copy(sram, 0, written, 0, wlen)
                match keyMap.TryGetValue(arg) with
                | true, entry -> entry.Data <- written
                | false, _ -> addKey arg (Bytes.fourCC 'h' 'e' 'x' '_') 0xC0uy written

                // Reply BEFORE triggering host poweroff so atomic caller observes success if needed
                rtkit.SendApp(0x20uy, makeReply 0uy msgId (byte wlen) 0u)

                if arg = kMbse && wlen >= 4 then
                    let v = Bytes.rdU32 written 0
                    if v = kOff1 then
                        poweroffRequested <- true
                        host.PowerOff(false)
                    elif v = kPhra then
                        poweroffRequested <- true
                        host.PowerOff(true)
            | 0x12uy -> // SMC_MSG_GET_KEY_BY_INDEX
                let idx = int arg
                if idx >= 0 && idx < keys.Count then
                    // macsmc.c does *key = swab32(*key) and expects ret == 0
                    let k = Bytes.swap32 keys.[idx].Key
                    rtkit.SendApp(0x20uy, makeReply 0uy msgId 0uy k)
                else
                    rtkit.SendApp(0x20uy, makeReply 0x84uy msgId 0uy 0u)
            | 0x13uy -> // SMC_MSG_GET_KEY_INFO
                match keyMap.TryGetValue(arg) with
                | true, entry ->
                    sram.[0] <- byte entry.Data.Length
                    sram.[1] <- byte (entry.TypeCode >>> 24)
                    sram.[2] <- byte (entry.TypeCode >>> 16)
                    sram.[3] <- byte (entry.TypeCode >>> 8)
                    sram.[4] <- byte entry.TypeCode
                    sram.[5] <- entry.Flags
                    rtkit.SendApp(0x20uy, makeReply 0uy msgId 0uy 0u)
                | false, _ ->
                    rtkit.SendApp(0x20uy, makeReply 0x84uy msgId 0uy 0u)
            | 0x20uy -> // SMC_MSG_RW_KEY
                rtkit.SendApp(0x20uy, makeReply 0uy msgId (byte size) 0u)
            | _ ->
                rtkit.SendApp(0x20uy, makeReply 0x86uy msgId 0uy 0u)

    do rtkit.SetAppHandler(handleSmcApp)

    member _.Initialized = smcInitialized
    member _.CmdsHandled = cmdsHandled
    member _.PoweroffRequested = poweroffRequested
    member _.Rtkit = rtkit

    member _.ReadSram(off: uint64, size: uint32) : uint64 =
        let o = int off
        let n = int size
        if o < 0 || o + n > sram.Length then 0UL
        else
            let mutable v = 0UL
            for i in 0 .. n - 1 do
                v <- v ||| (uint64 sram.[o + i] <<< (i * 8))
            v

    member _.WriteSram(off: uint64, value: uint64, size: uint32) =
        let o = int off
        let n = int size
        if o >= 0 && o + n <= sram.Length then
            for i in 0 .. n - 1 do
                sram.[o + i] <- byte ((value >>> (i * 8)) &&& 0xFFUL)

    member _.ReadReg(_off: uint64) : uint64 = 0UL
    member _.WriteReg(_off: uint64, _val: uint64) = ()
