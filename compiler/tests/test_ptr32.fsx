// Test ptrRead32/ptrWrite32/ptrRead16/ptrWrite16 intrinsics
// Allocate a tuple (heap object), get its address via objAddr,
// then write/read 32-bit and 16-bit values in its data area.

// Allocate an 8-field tuple: header (8 bytes) + 8 x 8-byte fields = 72 bytes
let buf = (0, 0, 0, 0, 0, 0, 0, 0)
let addr = objAddr buf
let data = addr + 8  // skip past header to field data

// --- 32-bit tests ---

// Write 32-bit value 12345 at data+0 (lower half of first field)
ptrWrite32 data 12345
let v1 = ptrRead32 data
printfn "%d" v1  // expect 12345

// Write 32-bit value at data+4 (upper half of first 8-byte field)
ptrWrite32 (data + 4) 67890
let v2 = ptrRead32 (data + 4)
printfn "%d" v2  // expect 67890

// Verify the first 32-bit write wasn't clobbered by the second
let v1b = ptrRead32 data
printfn "%d" v1b  // expect 12345

// Write/read 32-bit value in the second 8-byte field
ptrWrite32 (data + 8) 65535
let v3 = ptrRead32 (data + 8)
printfn "%d" v3  // expect 65535

// --- 16-bit tests ---

// Zero the third field via 64-bit write, then write 16-bit
ptrWrite64 (data + 16) 0
ptrWrite16 (data + 16) 4660  // 0x1234
let v4 = ptrRead16 (data + 16)
printfn "%d" v4  // expect 4660

// 32-bit read should see 4660 (0x1234 in lower 16 bits, 0 in upper 16)
let v5 = ptrRead32 (data + 16)
printfn "%d" v5  // expect 4660
