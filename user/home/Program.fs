module Desktop

// The host supplies installation bits and available launch slots, never
// pointers. Each query returns a command plus the window's preferred origin.
// Slot numbers name entries in this instance's launcher, not system apps.
let private window slot x y = int64 slot ||| (int64 x <<< 8) ||| (int64 y <<< 24)

let private item row flags =
    let installed = flags &&& 8 <> 0
    let available bit = flags &&& (1 <<< bit) <> 0
    match row with
    | 0 -> window 1 32 96
    | 1 -> window 2 48 112
    | 2 -> window 3 64 128
    | 3 -> if available 4 then window 4 256 192 else 32L
    | 4 -> if installed then window 5 192 176 else 33L
    | 5 -> if installed then 34L else 35L
    | 6 | 7 | 8 -> int64 (row + 30)
    | 9 -> 39L // scope monitor
    | 10 -> if available 5 then 40L else 0L // exchange implementation
    | 11 -> if available 6 then window 6 96 112 else 0L
    | 12 -> if available 7 then window 7 32 64 else 0L
    | 13 -> if available 8 then window 8 144 208 else 0L
    | 14 -> if available 9 then window 9 96 160 else 0L
    | 15 -> if available 10 then window 10 272 96 else 0L
    | 16 -> if available 11 then 41L else 0L // independent document copy
    | 17 -> if available 11 then 42L else 0L // choose document
    | 18 -> if available 11 then 43L else 0L // revoke
    | 19 -> if available 12 then window 11 144 208 else 0L
    | 20 -> if available 13 then window 12 64 96 else 0L
    | 21 -> if available 14 then window 13 96 128 else 0L
    | _ -> 0L

let main () =
    let event = Port.input ()
    let row = int (event &&& 255L)
    let flags = int (event >>> 8)
#if STUDIO
    // An alternative workspace with drawing and document tools first.
    if row = 255 then 0x484F4D02L
    elif row = 0 then window 3 24 88
    elif row = 2 then window 1 144 160
    else item row flags
#else
    if row = 255 then 0x484F4D01L else item row flags
#endif
