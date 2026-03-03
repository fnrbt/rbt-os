// Test: puts function with while+if, followed by more code
let com1 = 0x3F8

let uartInit () =
    portOut8 (com1 + 1) 0x00
    portOut8 (com1 + 3) 0x80
    portOut8 com1 0x01
    portOut8 (com1 + 1) 0x00
    portOut8 (com1 + 3) 0x03
    portOut8 (com1 + 2) 0xC7
    portOut8 (com1 + 4) 0x03

let serialWait () =
    let mutable ready = 0
    while ready = 0 do
        ready <- portIn8 (com1 + 5) &&& 0x20

let putc (c: int) =
    serialWait ()
    portOut8 com1 c

let puts (arr: int[]) =
    let mutable i = 0
    while i < Array.length arr do
        let c = arr.[i]
        if c = 10 then putc 13
        putc c
        i <- i + 1

let nl () = putc 13; putc 10

uartInit ()
puts [| 72; 73; 10 |]  // "HI\n"
putc 65  // 'A' — marker after puts
nl ()
putc 66  // 'B'
nl ()
puts [| 79; 75; 10 |]  // "OK\n"
putc 67  // 'C'
nl ()
