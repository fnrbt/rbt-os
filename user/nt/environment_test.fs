module NtEnvironmentTest

open Units
open NtEnvironment

let private image = 0x8000000000L
let private baseAddress = 0x8000050000L
let private stackTop = 0x803FF01000L

let private load (buffer: byte[]) (offset: int) (width: int) : int64 =
    let mutable result = 0L
    let mutable i = 0
    while i < width do
        result <- result ||| (int64 buffer.[offset + i] <<< (8 * i))
        i <- i + 1
    result

let private stringAt (buffer: byte[]) (descriptor: int) (source: byte[]) : bool =
    let pointer = load buffer (descriptor + 8) 8
    let length = load buffer descriptor 2
    let maximum = load buffer (descriptor + 2) 2
    if length <> int64 source.Length || maximum <> length + 2L
       || pointer < baseAddress + 0x3000L || pointer > baseAddress + 0x4000L - maximum
       || pointer % 2L <> 0L then
        false
    else
        let start = int (pointer - baseAddress)
        let mutable i = 0
        let mutable same = true
        while same && i < source.Length do
            same <- buffer.[start + i] = source.[i]
            i <- i + 1
        same && load buffer (start + source.Length) 2 = 0L

let private checkLayout () : int =
    let path = [| 0x43uy; 0uy; 0x3Auy; 0uy; 0x5Cuy; 0uy; 0x2Duy; 0x4Euy |]
    let command = [| 0x22uy; 0uy; 0x3Duy; 0xD8uy; 0x00uy; 0xDEuy; 0x22uy; 0uy |]
    let template = [| 0xA3uy; 0x25uy; 0xF0uy |]
    let buffer = build image stackTop 0x12345678 0x13579BDF path command template 3<bytes>
    if buffer.Length <> 0x5000 then 1
    elif load buffer 0x08 8 <> stackTop || load buffer 0x10 8 <> stackTop - 0x4000L
         || load buffer 0x30 8 <> baseAddress then 2
    elif load buffer 0x40 8 <> 0x12345678L || load buffer 0x48 8 <> 0x13579BDFL then 3
    elif load buffer 0x60 8 <> baseAddress + 0x2000L
         || load buffer 0x2010 8 <> image || load buffer 0x2020 8 <> baseAddress + 0x3000L then 4
    elif load buffer 0x3008 4 <> 1L || not (stringAt buffer 0x3060 path)
         || not (stringAt buffer 0x3070 command) then 5
    elif load buffer 0x3000 4 <> 0x1000L
         || baseAddress + 0x3000L + load buffer 0x3004 4
            <> load buffer 0x3078 8 + int64 command.Length + 2L then 6
    elif load buffer 0x58 8 <> baseAddress + 0x4000L
         || load buffer 0x4000 8 <> baseAddress + 0x4010L then 7
    elif load buffer 0x4010 6 <> 0xF025A3L then 8
    else 0

let private checkIsolation () : int =
    let path = [| 0x41uy; 0uy |]
    let command = [| 0x42uy; 0uy |]
    let template = [| 0x13uy |]
    let first = build image stackTop 1 2 path command template 1<bytes>
    path.[0] <- 0x43uy
    command.[0] <- 0x44uy
    template.[0] <- 0x27uy
    let second = build image stackTop 3 4 path command template 1<bytes>
    if first.Length <> 0x5000 || second.Length <> 0x5000 then 9
    elif not (stringAt first 0x3060 [| 0x41uy; 0uy |])
         || not (stringAt first 0x3070 [| 0x42uy; 0uy |]) then 10
    elif not (stringAt second 0x3060 path) || not (stringAt second 0x3070 command) then 11
    elif load second 0x40 8 <> 3L || load second 0x48 8 <> 4L
         || load first 0x40 8 <> 1L || first.[0x4010] <> 0x13uy then 12
    else
        first.[0x4010] <- 0x35uy
        if second.[0x4010] <> 0x27uy then 13 else 0

let private checkBounds () : int =
    let empty: byte[] = [||]
    let largePath: byte[] = Array.zeroCreate 2996
    let mutable i = 0
    while i < largePath.Length do
        largePath.[i] <- 0x50uy
        i <- i + 2
    let template: byte[] = Array.zeroCreate 4078
    template.[4077] <- 0xA5uy
    let full = build image 0x800005A000L 1 1 largePath empty template 2<bytes>
    if full.Length <> 0x5000 || not (stringAt full 0x3060 largePath)
       || not (stringAt full 0x3070 empty) || load full 0x3004 4 <> 0x1000L
       || load full 0x4FFD 3 <> 0xA5L then 14
    elif (build image stackTop 1 1 largePath [| 0x41uy; 0uy |] empty 0<bytes>).Length <> 0 then 15
    elif (build image stackTop 1 1 empty empty template 3<bytes>).Length <> 0 then 16
    elif (build image stackTop 1 1 empty empty (Array.zeroCreate 4081) 0<bytes>).Length <> 0 then 17
    elif (build image stackTop 1 1 empty empty template 2147483647<bytes>).Length <> 0 then 18
    elif (build image stackTop 1 1 empty empty empty -1<bytes>).Length <> 0 then 19
    elif (build image 0x8000059000L 1 1 empty empty empty 0<bytes>).Length <> 0 then 20
    elif (build 0x800004F000L stackTop 1 1 empty empty empty 0<bytes>).Length <> 0 then 21
    elif (build 0x8000060000L 0x8000070000L 1 1 empty empty empty 0<bytes>).Length <> 0 then 22
    elif (build (image + 1L) stackTop 1 1 empty empty empty 0<bytes>).Length <> 0 then 23
    elif (build image (stackTop + 8L) 1 1 empty empty empty 0<bytes>).Length <> 0 then 24
    elif (build image -9223372036854775808L 1 1 empty empty empty 0<bytes>).Length <> 0 then 25
    elif (build 0x803FFF1000L stackTop 1 1 empty empty empty 0<bytes>).Length <> 0 then 26
    else 0

let private checkStrings () : int =
    let empty: byte[] = [||]
    if (build image stackTop 1 1 [| 0x41uy |] empty empty 0<bytes>).Length <> 0 then 27
    elif (build image stackTop 1 1 empty [| 0uy; 0uy; 0x41uy; 0uy |] empty 0<bytes>).Length <> 0 then 28
    elif (build image stackTop 1 1 [| 0x3Duy; 0xD8uy |] empty empty 0<bytes>).Length <> 0 then 29
    elif (build image stackTop 1 1 empty [| 0uy; 0xDCuy |] empty 0<bytes>).Length <> 0 then 30
    else 0

let check () : int =
    let layout = checkLayout ()
    if layout <> 0 then layout
    else
        let isolation = checkIsolation ()
        if isolation <> 0 then isolation
        else
            let bounds = checkBounds ()
            if bounds <> 0 then bounds else checkStrings ()
