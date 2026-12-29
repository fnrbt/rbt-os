module DeviceDriver

// One driver script for the assigned QEMU EDU device, run in two places:
//   guest   managed code in a VM, over any request/reply exchange
//   image   position-independent x86-64 for ring 3, over a RingLink
// Both use the same steps and the generated Device codec. The script stops at
// the first bad reply, so receiving `count` requests proves that every reply
// but the last was accepted; guest's result or the image's #UD covers the last.

// A reply passes if (status &&& StatusMask) = Status and
// (value &&& ValueMask) = Value.
type private Step =
    { Request: Device.Message
      StatusMask: int
      Status: int
      ValueMask: int
      Value: int }

let private signBit = -2147483648

/// Any negative status; the value is not checked.
let private denied request : Step =
    { Request = request; StatusMask = signBit; Status = signBit; ValueMask = 0; Value = 0 }

/// Status 0; the value is not checked.
let private succeeds request : Step =
    { Request = request; StatusMask = -1; Status = 0; ValueMask = 0; Value = 0 }

/// Status 0 and exactly this value.
let private returns value request : Step =
    { Request = request; StatusMask = -1; Status = 0; ValueMask = -1; Value = value }

let private livenessSeed = 0x35A6C917
let private dmaSeed = 0x6D3B52E4

let private script () : Step[] =
    [| // Starting DMA directly would bypass the checked Transfer operation.
       denied (Device.Message.Write32 (0x98, 1))
       // offset + size wraps negative, so a naive upper bound accepts it.
       denied (Device.Message.Transfer (0x7FFFFFFC, 8))
       denied (Device.Message.Put (-4, dmaSeed))
       // The pool was scrubbed, and the denied requests left it alone.
       returns 0 (Device.Message.Get 0)
       returns 0x010000ED (Device.Message.Read32 0)
       // The liveness register reads back the inverse of the last write.
       succeeds (Device.Message.Write32 (4, livenessSeed))
       returns (~~~livenessSeed) (Device.Message.Read32 4)
       succeeds (Device.Message.Put (0, dmaSeed))
       // One interrupt for each direction of the round trip.
       returns 2 (Device.Message.Transfer (0, 4))
       returns dmaSeed (Device.Message.Get 0) |]

/// Number of requests in a complete run.
let count : int = (script ()).Length

let private accepts (step: Step) (status: int) (value: int) : bool =
    (status &&& step.StatusMask) = step.Status && (value &&& step.ValueMask) = step.Value

/// Run the script. False at the first missing, malformed or wrong reply.
let guest (exchange: Wire.Frame -> Wire.Frame option) : bool =
    let steps = script ()
    let mutable ok = true
    let mutable i = 0
    while ok && i < steps.Length do
        let step = steps.[i]
        ok <-
            match exchange (Device.MessageCodec.encode step.Request) with
            | None -> false
            | Some reply ->
                match Device.MessageCodec.tryDecode reply with
                | Some (Device.Message.Result (status, value)) -> accepts step status value
                | _ ->
                    WireIpc.discard reply
                    false
        i <- i + 1
    ok

// ---- ring-3 image -------------------------------------------------------------

// Code, then a table of 96-byte records at tableOffset. Record 0 is the reply
// template; each later record is one step.
//   +0   slot image: tag 0, length, two zero words, then the 64-byte wire frame
//   +80  status mask, status, value mask, value
let private tableOffset = 256
let private recordSize = 96
let private maxSteps = 16           // one use of each slot, so no index wraps

let private le32 (value: int) : byte[] =
    [| byte value; byte (value >>> 8); byte (value >>> 16); byte (value >>> 24) |]

let private put32 (target: byte[]) (at: int) (value: int) : unit =
    target.[at] <- byte value
    target.[at + 1] <- byte (value >>> 8)
    target.[at + 2] <- byte (value >>> 16)
    target.[at + 3] <- byte (value >>> 24)

let private putSlot (target: byte[]) (at: int) (frame: Wire.Frame) : unit =
    let words = Wire.count frame
    let abi = Wire.abi frame
    put32 target (at + 4) (12 + words * 4)
    put32 target (at + 16) (int abi)
    put32 target (at + 20) (int (abi >>> 32))
    put32 target (at + 24) (Wire.id frame)
    for i = 0 to words - 1 do
        put32 target (at + 28 + i * 4) (Wire.word frame i)

// Second opcode byte of a near conditional jump
let private ifBelow = 0x82uy
let private ifZero = 0x84uy
let private ifNotZero = 0x85uy

/// Append a 6-byte jcc rel32 to an earlier offset.
let private jump (condition: byte) (target: int) (code: byte[]) : byte[] =
    let displacement = target - (code.Length + 6)
    Array.append code (Array.append [| 0x0Fuy; condition |] (le32 displacement))

// Registers:
//   rbx  link base        rbp  reply template    r8   current step record
//   r9   transmit slot    r10  receive slot      r11d requests published
// No stack is used, and nothing is assumed about the initial registers.
let private assemble (steps: int) : byte[] =
    let fail = 2
    let code =
        [| 0xEBuy; 0x03uy                                           // jmp start
           // +2 fail: privileged in ring 3, so it raises #GP, never #UD
           0xF4uy                                                   // hlt
           0xEBuy; 0xFDuy                                           // jmp fail
           // +5 start
           0xFCuy                                                   // cld
           0x48uy; 0xBBuy                                           // mov rbx,8001000000h
           0x00uy; 0x00uy; 0x00uy; 0x01uy; 0x80uy; 0x00uy; 0x00uy; 0x00uy |]
    let code =                                                      // lea rbp,[rip+table]
        Array.append code (Array.append [| 0x48uy; 0x8Duy; 0x2Duy |] (le32 (tableOffset - (code.Length + 7))))
    let code =
        Array.append code
            [| 0x4Cuy; 0x8Duy; 0x45uy; 0x60uy                       // lea r8,[rbp+96]
               0x4Cuy; 0x8Duy; 0x8Buy; 0x00uy; 0x30uy; 0x00uy; 0x00uy  // lea r9,[rbx+3000h]   (page 3)
               0x4Cuy; 0x8Duy; 0x93uy; 0x00uy; 0x30uy; 0x01uy; 0x00uy  // lea r10,[rbx+13000h] (page 19)
               0x45uy; 0x31uy; 0xDBuy |]                            // xor r11d,r11d

    // Fill the slot, then publish it. x86 keeps the stores in this order:
    // no later store passes the string copy.
    let next = code.Length
    let code =
        Array.append code
            [| 0x4Cuy; 0x89uy; 0xC6uy                               // mov rsi,r8
               0x4Cuy; 0x89uy; 0xCFuy                               // mov rdi,r9
               0xB9uy; 0x0Auy; 0x00uy; 0x00uy; 0x00uy               // mov ecx,10
               0xF3uy; 0x48uy; 0xA5uy                               // rep movsq (80 bytes)
               0x41uy; 0xFFuy; 0xC3uy                               // inc r11d
               0x44uy; 0x89uy; 0x1Buy |]                            // mov [rbx],r11d (own head)

    // Load closed before the peer head, so a reply sent just before a
    // disconnect is still seen. ecx = unread replies, which must become 1.
    let wait = code.Length
    let code =
        Array.append code
            [| 0xF3uy; 0x90uy                                       // pause
               0x8Buy; 0x83uy; 0x00uy; 0x20uy; 0x00uy; 0x00uy       // mov eax,[rbx+2000h] (closed)
               0x8Buy; 0x8Buy; 0x00uy; 0x10uy; 0x00uy; 0x00uy       // mov ecx,[rbx+1000h] (peer head)
               0x44uy; 0x29uy; 0xD9uy                               // sub ecx,r11d
               0xFFuy; 0xC1uy                                       // inc ecx
               0x09uy; 0xC8uy |]                                    // or eax,ecx
        |> jump ifZero wait                                         // open and empty
    let code =
        Array.append code [| 0xFFuy; 0xC9uy |]                      // dec ecx
        |> jump ifNotZero fail                                      // closed, or a bad head

    // The slot header, ABI and message ID must equal the template's.
    let code =
        Array.append code
            [| 0x48uy; 0x8Buy; 0x45uy; 0x00uy                       // mov rax,[rbp]
               0x49uy; 0x3Buy; 0x02uy |]                            // cmp rax,[r10]     (tag, length)
        |> jump ifNotZero fail
    let code =
        Array.append code
            [| 0x48uy; 0x8Buy; 0x45uy; 0x08uy                       // mov rax,[rbp+8]
               0x49uy; 0x3Buy; 0x42uy; 0x08uy |]                    // cmp rax,[r10+8]   (ticket, reserved)
        |> jump ifNotZero fail
    let code =
        Array.append code
            [| 0x48uy; 0x8Buy; 0x45uy; 0x10uy                       // mov rax,[rbp+16]
               0x49uy; 0x3Buy; 0x42uy; 0x10uy |]                    // cmp rax,[r10+16]  (ABI)
        |> jump ifNotZero fail
    let code =
        Array.append code
            [| 0x8Buy; 0x45uy; 0x18uy                               // mov eax,[rbp+24]
               0x41uy; 0x3Buy; 0x42uy; 0x18uy |]                    // cmp eax,[r10+24]  (ID)
        |> jump ifNotZero fail

    // The same masked comparisons as `accepts`
    let code =
        Array.append code
            [| 0x41uy; 0x8Buy; 0x42uy; 0x1Cuy                       // mov eax,[r10+28]  (status)
               0x41uy; 0x23uy; 0x40uy; 0x50uy                       // and eax,[r8+80]
               0x41uy; 0x3Buy; 0x40uy; 0x54uy |]                    // cmp eax,[r8+84]
        |> jump ifNotZero fail
    let code =
        Array.append code
            [| 0x41uy; 0x8Buy; 0x42uy; 0x20uy                       // mov eax,[r10+32]  (value)
               0x41uy; 0x23uy; 0x40uy; 0x58uy                       // and eax,[r8+88]
               0x41uy; 0x3Buy; 0x40uy; 0x5Cuy |]                    // cmp eax,[r8+92]
        |> jump ifNotZero fail

    let code =
        Array.append code
            [| 0x44uy; 0x89uy; 0x5Buy; 0x40uy                       // mov [rbx+64],r11d (own tail)
               0x49uy; 0x83uy; 0xC0uy; 0x60uy                       // add r8,96
               0x49uy; 0x81uy; 0xC1uy; 0x00uy; 0x10uy; 0x00uy; 0x00uy  // add r9,4096
               0x49uy; 0x81uy; 0xC2uy; 0x00uy; 0x10uy; 0x00uy; 0x00uy  // add r10,4096
               0x41uy; 0x81uy; 0xFBuy |]                            // cmp r11d,steps
    let code = Array.append code (le32 steps) |> jump ifBelow next
    Array.append code [| 0x0Fuy; 0x0Buy |]                          // ud2: every step passed

/// Ring-3 program with its entry at offset 0. It needs this image mapped
/// readable and executable, and a fresh link bound at 0x8001000000. It polls
/// and never notifies, so the host must poll its end too. It ends in #UD (6)
/// if every reply passed, and otherwise in #GP (13).
let image () : byte[] =
    let steps = script ()
    if steps.Length > maxSteps then failwith "device script exceeds the ring"
    let code = assemble steps.Length
    if code.Length > tableOffset then failwith "device driver code overlaps its table"
    let result = Array.zeroCreate<byte> (tableOffset + (steps.Length + 1) * recordSize)
    for i = 0 to code.Length - 1 do
        result.[i] <- code.[i]
    putSlot result tableOffset (Device.MessageCodec.encode (Device.Message.Result (0, 0)))
    for i = 0 to steps.Length - 1 do
        let step = steps.[i]
        let record = tableOffset + (i + 1) * recordSize
        putSlot result record (Device.MessageCodec.encode step.Request)
        put32 result (record + 80) step.StatusMask
        put32 result (record + 84) step.Status
        put32 result (record + 88) step.ValueMask
        put32 result (record + 92) step.Value
    result
