#load "../lib/protocols/AmdDisplayWire.fs"
#load "../drivers/graphics/amd/AmdDisplayActor.fs"

open AmdDisplayWire

let actor = Actor.create ()
let call op arg =
    let reply = actor (message op arg)
    if operation reply <> op then failwithf "wrong reply to %d" op
    body reply
let expect label wanted actual =
    if wanted <> actual then failwithf "%s: expected %A, got %A" label wanted actual

let probe vram doorbell mmio mib ready first last =
    call identify 0x73df1002L = 1L && call bar0 vram = 1L && call bar2 doorbell = 1L &&
    call bar5 mmio = 1L && call memory (readiness mib ready) = 1L &&
    call fbBase (dword first) = 1L && call fbTop (dword last) = 1L
let wide size = bar size true true true true
let vram = wide 0x10000000L
let doorbell = wide 0x200000L
let mmio = bar 0x80000L true true false false
let geometry = probe vram doorbell mmio
expect "PCI ID" 0L (call identify 0x73de1002L)
expect "assigned BARs" true (geometry 12288 true 256 1023)
expect "64 GiB and unsigned FB units" true (geometry 65536 true -4096 -1)
expect "unready" false (geometry 12288 false 256 1023)
expect "reversed" false (geometry 12288 true -1 0)
expect "overspan" false (geometry 12288 true 256 1024)
expect "empty" false (geometry 0 true 0 0)
expect "oversized" false (geometry 65537 true 0 0)
expect "BAR0 small" false (probe (wide 0xfffffffL) doorbell mmio 16 true 0 0)
expect "BAR2 large" false (probe vram (wide 0x10000001L) mmio 16 true 0 0)
expect "BAR5 prefetch" false (probe vram doorbell (bar 0x80000L true true false true) 16 true 0 0)
expect "no base" false (probe (bar 0x10000000L false true true true) doorbell mmio 16 true 0 0)

let put16 (a: byte[]) p v = a.[p] <- byte v; a.[p+1] <- byte (v >>> 8)
let put32 a p v = put16 a p v; put16 a (p+2) (v >>> 16)
let sum (a: byte[]) start n =
    let mutable s = 0
    for i in start .. start+n-1 do s <- s + int a.[i]
    s &&& 65535
let seal (a: byte[]) = put16 a 8 (sum a 10 (a.Length-10))
let sealIp a = put16 a 14 (sum a 60 (int a.[66])); seal a
let fixture stride rom =
    let n = if rom then 3 else 2
    let last = 144 + n * (8 + stride)
    let a = Array.zeroCreate<byte> (last + 161)
    put32 a 0 0x28211407
    put16 a 10 a.Length
    put16 a 12 60
    put32 a 60 0x53445049
    put16 a 64 4
    put16 a 66 (last-60)
    put16 a 72 1
    put16 a 76 140
    a.[138] <- if stride = 8 then 1uy else 0uy
    put16 a 142 n
    let ip index hw version address =
        let p = 144 + index*(8+stride)
        put16 a p hw
        a.[p+3] <- 1uy
        put32 a (p+4) version
        put32 a (p+8) address
    ip 0 11 0x02030a 0x1260
    ip 1 255 0x0b000b (if stride = 8 then 0xc0016000 else 0x16000)
    if rom then ip 2 4 11 0x16800
    let extra entry start signature length =
        put16 a entry start
        put32 a start signature
        put32 a (start+8) length
        put16 a (entry+2) (sum a start length)
    extra 20 last 0x4347 12
    extra 28 (last+12) 0x56524148 136
    extra 36 (last+148) 0x004e4356 13
    sealIp a
    a
let validate op (a: byte[]) =
    expect "begin" 1L (call op (int64 a.Length))
    for p in 0 .. 4 .. a.Length-1 do
        let mutable word = 0
        for j in p .. min (p+3) (a.Length-1) do word <- word ||| (int a.[j] <<< (8*(j-p)))
        expect "transfer" 1L (call data (chunk p word))
    call finish 0L
let normal = fixture 4 false
let boot = fixture 8 true
expect "generic" 2L (validate capture normal)
expect "missing SMUIO" 0L (validate bootCapture normal)
expect "v4 wide + adjacent optional tables" 3L (validate bootCapture boot)
let bad name edit =
    let a = Array.copy boot
    edit a
    sealIp a
    expect name 0L (validate bootCapture a)
bad "wrong signature" (fun a -> put32 a 0 0)
bad "wrong declared size" (fun a -> put16 a 10 60)
bad "IP header overlaps directory" (fun a -> put16 a 12 59)
bad "unsupported version" (fun a -> put16 a 64 5)
bad "v3 ignores wide flag" (fun a -> put16 a 64 3)
bad "short IP table" (fun a -> put16 a 66 80)
bad "truncated segment" (fun a -> put16 a 66 131)
bad "multiple dies" (fun a -> put16 a 72 2)
bad "die outside IP table" (fun a -> put16 a 76 190)
bad "wrong die" (fun a -> put16 a 140 1)
bad "overrun" (fun a -> put16 a 142 65535)
bad "GC version" (fun a -> a.[148] <- 9uy)
bad "GC base" (fun a -> put32 a 152 0)
bad "MP0 base" (fun a -> put32 a 168 0x17000)
bad "SMUIO base" (fun a -> put32 a 184 0x16000)
bad "missing bases" (fun a -> a.[179] <- 0uy)
bad "instance" (fun a -> a.[162] <- 1uy)
bad "duplicate GC" (fun a -> System.Array.Copy(a,144,a,176,16))
bad "optional checksum" (fun a -> put16 a 22 0)
bad "optional negative length" (fun a -> put32 a 200 System.Int32.MinValue)
bad "optional past end" (fun a -> put16 a 36 65535)
bad "overlap" (fun a ->
    put16 a 36 220
    put32 a 220 0x004e4356
    put32 a 228 12
    put16 a 38 (sum a 220 12)
    put16 a 30 (sum a 204 136))
let damaged = Array.copy normal
put16 damaged 14 0
expect "binary checksum" 0L (validate capture damaged)
seal damaged
expect "IP checksum" 0L (validate capture damaged)
put32 normal 152 0
sealIp normal
expect "generic GC need not expose ROM" 2L (validate capture normal)
expect "short header" 0L (call capture 59L)
expect "over reservation" 0L (call capture 10241L)
expect "restart" 1L (call capture 60L)
expect "out of order" 0L (call data (chunk 4 0))
expect "aborted" 0L (call data (chunk 0 0))
expect "restart boot" 1L (call bootCapture (int64 boot.Length))
expect "no stale tail" 0L (call finish 0L)
expect "recovery" 3L (validate bootCapture boot)
expect "no replay" 0L (call finish 0L)
printfn "AMD display discovery actor passed"
