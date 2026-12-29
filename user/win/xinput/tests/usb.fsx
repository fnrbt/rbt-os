// Descriptor parsing for the wired Xbox 360 pad. Loads the real driver source;
// everything that needs the kernel is compiled out under INTERACTIVE.
#load "../../../../drivers/usb/gamepad.fs"

let mutable failures = 0
let check name ok =
    printfn "%s: %s" (if ok then "PASS" else "FAIL") name
    if not ok then failures <- failures + 1

let hex (text: string) =
    text.Split([| ' '; '\n'; '\r' |], System.StringSplitOptions.RemoveEmptyEntries)
    |> Array.map (fun b -> System.Convert.ToInt32 (b, 16))

// 045e:028e configuration: gamepad, headset, unknown and security interfaces.
let wired =
    hex """
    09 02 99 00 04 01 00 A0 FA
    09 04 00 00 02 FF 5D 01 00
    11 21 00 01 01 25 81 14 00 00 00 00 13 01 08 00 00
    07 05 81 03 20 00 04
    07 05 01 03 20 00 08
    09 04 01 00 04 FF 5D 03 00
    1B 21 00 01 01 01 82 40 01 02 20 16 83 00 00 00 00 00 00 16 03 00 00 00 00 00 00
    07 05 82 03 20 00 02
    07 05 02 03 20 00 04
    07 05 83 03 20 00 40
    07 05 03 03 20 00 10
    09 04 02 00 01 FF 5D 02 00
    09 21 00 01 01 22 84 07 00
    07 05 84 03 20 00 10
    09 04 03 00 00 FF FD 13 04
    06 41 00 01 01 03"""

let input, output, second = 35, 42, 49

// Any read outside the descriptor is a failure, not a zero.
let parse (bytes: int[]) = Gamepad.inputEndpoint (fun i -> bytes.[i]) bytes.Length
let total (bytes: int[]) =
    let copy = Array.copy bytes
    copy.[2] <- copy.Length &&& 255
    copy.[3] <- copy.Length >>> 8
    copy
let patch at value = let copy = Array.copy wired in copy.[at] <- value; copy
let rejects name bytes = check ("rejects " + name) (parse bytes = -1)

check "exact wired IDs" (Gamepad.isWired360 0x045E 0x028E)
check "other IDs" (not (Gamepad.isWired360 0x045E 0x0719 || Gamepad.isWired360 0x045E 0x02EA || Gamepad.isWired360 0x046D 0x028E))
check "fixture length" (wired.Length = 153)
check "wired configuration" (parse wired = input)
check "interface 0 alone" (parse (total wired.[0 .. second - 1]) = input)
let swapped = Array.concat [ wired.[0 .. input - 1]; wired.[output .. second - 1]; wired.[input .. output - 1]; wired.[second ..] ]
check "endpoint order" (parse swapped = output)

rejects "empty" [||]
rejects "short header" wired.[0 .. 7]
rejects "wrong descriptor type" (patch 1 7)
rejects "total length mismatch" (patch 2 0x98)
for n = 0 to wired.Length - 1 do
    if parse (Array.truncate n wired) <> -1 then check (sprintf "truncated to %d" n) false
let mutable accepted = []
for n = 9 to wired.Length - 1 do
    if parse (total (Array.truncate n wired)) <> -1 then accepted <- n :: accepted
// Only cuts on a descriptor boundary after both endpoints remain well formed.
check "cuts accepted only at boundaries" (List.rev accepted = [ 49; 58; 85; 92; 99; 106; 113; 122; 131; 138; 147 ])
rejects "zero-length descriptor" (patch 18 0)
rejects "one-byte descriptor" (patch 18 1)
rejects "descriptor past the end" (patch 147 7)

rejects "interface number" (patch 11 4)
rejects "alternate setting" (patch 12 1)
rejects "endpoint count" (patch 13 3)
rejects "HID class" (patch 14 3)
rejects "subclass" (patch 15 1)
rejects "wireless protocol" (patch 16 0x81)
rejects "duplicate interface 0" (patch (second + 2) 0)
rejects "IN address" (patch (input + 2) 0x82)
rejects "OUT address" (patch (output + 2) 2)
rejects "duplicate IN" (patch (output + 2) 0x81)
rejects "bulk IN" (patch (input + 3) 2)
rejects "bulk OUT" (patch (output + 3) 2)
rejects "IN packet size" (patch (input + 4) 64)
rejects "high-bandwidth IN" (patch (input + 5) 8)
rejects "OUT packet size" (patch (output + 4) 8)
rejects "zero interval" (patch (input + 6) 0)
rejects "missing OUT" (total (Array.append wired.[0 .. output - 1] wired.[second ..]))
rejects "missing interface 0" (total (Array.append wired.[0 .. 8] wired.[second ..]))

if failures > 0 then
    printfn "%d failure(s)" failures
    exit 1
printfn "all passed"
