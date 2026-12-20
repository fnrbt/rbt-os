module WasmProgram

// The trusted build resolves control flow and validates instruction boundaries,
// operand depths and signatures. Only program.mjs output is executable here;
// the guest's data, addresses and read requests are always untrusted.
type Result = { Memory: byte[]; Size: int; Value: int }

let private decode (text: string) start digits =
    let mutable value = 0
    for i = start to start + digits - 1 do
        let c = int text.[i]
        value <- (value <<< 4) ||| (if c <= 57 then c - 48 else c - 87)
    value

let private bit b = if b then 1 else 0

let private binary op (a: int) (b: int) =
    match op with
    | 0x46 -> bit (a = b)
    | 0x47 -> bit (a <> b)
    | 0x48 -> bit (a < b)
    | 0x49 -> bit (uint32 a < uint32 b)
    | 0x4a -> bit (a > b)
    | 0x4b -> bit (uint32 a > uint32 b)
    | 0x4c -> bit (a <= b)
    | 0x4d -> bit (uint32 a <= uint32 b)
    | 0x4e -> bit (a >= b)
    | 0x4f -> bit (uint32 a >= uint32 b)
    | 0x6a -> a + b
    | 0x6b -> a - b
    | 0x6c -> a * b
    | 0x6d -> a / b
    | 0x6e -> int (uint32 a / uint32 b)
    | 0x70 -> int (uint32 a % uint32 b)
    | 0x71 -> a &&& b
    | 0x72 -> a ||| b
    | 0x73 -> a ^^^ b
    | 0x74 -> a <<< (b &&& 31)
    | 0x75 -> a >>> (b &&& 31)
    | 0x76 -> int (uint32 a >>> (b &&& 31))
    | _ -> (a <<< (b &&& 31)) ||| int (uint32 a >>> (-b &&& 31)) // rotl

// Values occupy one word even for i64. A frame shares its arguments with
// the caller's operand stack, followed by locals and its own operand stack.
// Both are limited at build time to 64 slots. Never use host recursion.
let run entry initial offset (data: string) (image: string) (read: int -> byte option) (length: int) =
    let code = Array.init (image.Length / 8) (fun i -> decode image (i * 8) 8)
    let values = Array.zeroCreate<int64> (32 * 128)
    let bases = Array.zeroCreate<int> 32
    let returns = Array.zeroCreate<int> 32
    let mutable depth = 0
    let mutable frame = 0
    let mutable pc = entry + 1
    let mutable sp = 1 + (code.[entry] >>> 8)
    values.[0] <- int64 length
    // Reserve the bounded maximum once. The second page remains zero and
    // inaccessible until a successful memory.grow. No host pointer crosses.
    let memory = Array.zeroCreate<byte> 131072
    let mutable size = 65536
    let mutable globalValue = int64 initial
    for i = 0 to data.Length / 2 - 1 do memory.[offset + i] <- byte (decode data (i * 2) 2)
    // The encoder scores all eight masks. A full version-10 symbol takes
    // about 17 million instructions, including its Reed-Solomon work.
    let mutable fuel = 24000000
    while depth >= 0 && fuel > 0 do
        fuel <- fuel - 1
        let ins = code.[pc]
        pc <- pc + 1
        let op = ins &&& 255
        let arg = ins >>> 8
        match op with
        | 0x01 -> // rbt.read: denial traps before any subsequent effects
            match read (int values.[sp - 1]) with
            | None -> fuel <- 0
            | Some v -> values.[sp - 1] <- int64 v
        | 0x0c -> pc <- arg
        | 0x0d ->
            sp <- sp - 1
            if values.[sp] <> 0L then pc <- arg
        | 0x0e ->
            sp <- sp - 1
            let i = int values.[sp]
            let which = if i >= 0 && i < arg then i else arg
            pc <- code.[pc + which] >>> 8
        | 0x0f ->
            if arg <> 0 then values.[frame] <- values.[sp - 1]
            sp <- frame + arg
            depth <- depth - 1
            if depth >= 0 then
                pc <- returns.[depth]
                frame <- bases.[depth]
        | 0x10 ->
            if depth = 31 then fuel <- 0
            else
                returns.[depth] <- pc
                bases.[depth] <- frame
                depth <- depth + 1
                let header = code.[arg]
                frame <- sp - (header &&& 255)
                let count = header >>> 8
                for i = sp to sp + count - 1 do values.[i] <- 0L
                sp <- sp + count
                pc <- arg + 1
        | 0x1b ->
            sp <- sp - 2
            if values.[sp + 1] = 0L then values.[sp - 1] <- values.[sp]
        | 0x20 ->
            values.[sp] <- values.[frame + arg]
            sp <- sp + 1
        | 0x21 | 0x22 ->
            values.[frame + arg] <- values.[sp - 1]
            if op = 0x21 then sp <- sp - 1
        | 0x23 ->
            values.[sp] <- globalValue
            sp <- sp + 1
        | 0x24 ->
            sp <- sp - 1
            globalValue <- values.[sp]
        | 0x28 | 0x29 | 0x2c | 0x2d | 0x36 | 0x37 | 0x3a ->
            let width = if op = 0x28 || op = 0x36 then 4 elif op = 0x29 || op = 0x37 then 8 else 1
            let store = op >= 0x36
            let slot = if store then sp - 2 else sp - 1
            let address = int64 (uint32 values.[slot]) + int64 (uint32 code.[pc])
            pc <- pc + 1
            if address > int64 (size - width) then fuel <- 0
            else
                let p = int address
                if store then
                    let v = values.[slot + 1]
                    for i = 0 to width - 1 do memory.[p + i] <- byte (v >>> (8 * i))
                    sp <- slot
                else
                    let mutable v = 0L
                    for i = 0 to width - 1 do v <- v ||| (int64 memory.[p + i] <<< (8 * i))
                    if op = 0x2c then v <- (v <<< 56) >>> 56
                    elif op = 0x28 then v <- int64 (int v)
                    values.[slot] <- v
        | 0x3f ->
            values.[sp] <- int64 (size >>> 16)
            sp <- sp + 1
        | 0x40 ->
            let pages = size >>> 16
            let delta = int values.[sp - 1]
            if delta < 0 || delta > 2 - pages then values.[sp - 1] <- -1L
            else
                values.[sp - 1] <- int64 pages
                size <- size + (delta <<< 16)
        | 0x41 ->
            values.[sp] <- int64 code.[pc]
            pc <- pc + 1
            sp <- sp + 1
        | 0x42 ->
            values.[sp] <- int64 (uint32 code.[pc]) ||| (int64 code.[pc + 1] <<< 32)
            pc <- pc + 2
            sp <- sp + 1
        | 0x45 -> values.[sp - 1] <- if values.[sp - 1] = 0L then 1L else 0L
        | 0xc0 -> values.[sp - 1] <- (values.[sp - 1] <<< 56) >>> 56
        | 0xfc -> // memory.copy (memmove) and memory.fill
            sp <- sp - 3
            let dest = int values.[sp]
            let src = int values.[sp + 1]
            let count = int values.[sp + 2]
            if count < 0 || count > fuel || dest < 0 || dest > size - count ||
               (arg = 10 && (src < 0 || src > size - count)) then fuel <- 0
            else
                fuel <- fuel - count
                if arg = 11 then
                    for i = 0 to count - 1 do memory.[dest + i] <- byte src
                elif dest > src then
                    for i = count - 1 downto 0 do memory.[dest + i] <- memory.[src + i]
                else
                    for i = 0 to count - 1 do memory.[dest + i] <- memory.[src + i]
        | _ ->
            sp <- sp - 1
            let a = int values.[sp - 1]
            let b = int values.[sp]
            if ((op = 0x6d || op = 0x6e || op = 0x70) && b = 0) ||
               (op = 0x6d && a = -2147483648 && b = -1) then fuel <- 0
            else values.[sp - 1] <- int64 (binary op a b)
    if depth < 0 then Some { Memory = memory; Size = size; Value = int values.[0] }
    else None
