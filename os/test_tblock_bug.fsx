// Minimal reproduction of TBlock bug:
// "if cond then side_effect; more_code_after" fails when then-branch runs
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

uartInit ()

// Test 1: if-else inside while loop (puts pattern)
// while loop body: if c = 10 then putc 13; putc c; i <- i + 1
let arr = [| 65; 10; 66 |]  // A, \n, B
let mutable i = 0
while i < 3 do
    let c = arr.[i]
    if c = 10 then putc 13  // send \r before \n
    putc c
    i <- i + 1
putc 33  // '!' — end marker
putc 13; putc 10  // \r\n
// Expected serial output: A\r\nB!\r\n
// Byte by byte: 65 13 10 66 33 13 10
