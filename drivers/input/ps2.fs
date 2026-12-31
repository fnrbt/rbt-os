module Actor

open Ps2Wire

// Project PS/2 actor key events onto the hardware-agnostic Input contract.
let toInputKeyEvent (word: int64) : Input.Event option =
    if word >= 0x10000L && word < 0x20000L then
        let usage = int word &&& 32767
        let action = if (int (word >>> 15) &&& 1) <> 0 then Input.KeyAction.Down else Input.KeyAction.Up
        Some (Input.Event.Key (usage, action))
    else None

let create () : (int64 -> int64) =
    // scancode set 1 make code -> HID usage
    let ps2Set1Hid : int[] = [|
        0x00; 0x29; 0x1E; 0x1F; 0x20; 0x21; 0x22; 0x23; 0x24; 0x25; 0x26; 0x27; 0x2D; 0x2E; 0x2A; 0x2B
        0x14; 0x1A; 0x08; 0x15; 0x17; 0x1C; 0x18; 0x0C; 0x12; 0x13; 0x2F; 0x30; 0x28; 0xE0; 0x04; 0x16
        0x07; 0x09; 0x0A; 0x0B; 0x0D; 0x0E; 0x0F; 0x33; 0x34; 0x35; 0xE1; 0x31; 0x1D; 0x1B; 0x06; 0x19
        0x05; 0x11; 0x10; 0x36; 0x37; 0x38; 0xE5; 0x55; 0xE2; 0x2C; 0x39; 0x3A; 0x3B; 0x3C; 0x3D; 0x3E
        0x3F; 0x40; 0x41; 0x42; 0x43; 0x53; 0x47; 0x5F; 0x60; 0x61; 0x56; 0x5C; 0x5D; 0x5E; 0x57; 0x59
        0x5A; 0x5B; 0x62; 0x63; 0x46; 0x00; 0x64; 0x44; 0x45; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00
        0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00
        0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00 |]
    
    // set 1 E0-prefixed make code -> HID usage
    let ps2Set1E0Hid : int[] = [|
        0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00
        0x0CB6; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x0CB5; 0x00; 0x00; 0x58; 0xE4; 0x00; 0x00
        0x0CE2; 0x00; 0x0CCD; 0x00; 0x0CB7; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x0CEA; 0x00
        0x0CE9; 0x00; 0x00; 0x00; 0x00; 0x54; 0x00; 0x46; 0xE6; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00
        0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x4A; 0x52; 0x4B; 0x00; 0x50; 0x00; 0x4F; 0x00; 0x4D
        0x51; 0x4E; 0x49; 0x4C; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0xE3; 0xE7; 0x65; 0x0C30; 0x00
        0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00
        0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00 |]
    
    // set 2 code -> set 1 code (the 8042 translation; 0x83 F7 handled apart)
    let ps2Set2To1 : int[] = [|
        0x00; 0x43; 0x00; 0x3F; 0x3D; 0x3B; 0x3C; 0x58; 0x00; 0x44; 0x42; 0x40; 0x3E; 0x0F; 0x29; 0x00
        0x00; 0x38; 0x2A; 0x00; 0x1D; 0x10; 0x02; 0x00; 0x00; 0x00; 0x2C; 0x1F; 0x1E; 0x11; 0x03; 0x5B
        0x00; 0x2E; 0x2D; 0x20; 0x12; 0x05; 0x04; 0x5C; 0x00; 0x39; 0x2F; 0x21; 0x14; 0x13; 0x06; 0x5D
        0x00; 0x31; 0x30; 0x23; 0x22; 0x15; 0x07; 0x00; 0x00; 0x00; 0x32; 0x24; 0x16; 0x08; 0x09; 0x00
        0x00; 0x33; 0x25; 0x17; 0x18; 0x0B; 0x0A; 0x00; 0x00; 0x34; 0x35; 0x26; 0x27; 0x19; 0x0C; 0x5E
        0x00; 0x00; 0x28; 0x00; 0x1A; 0x0D; 0x00; 0x00; 0x3A; 0x36; 0x1C; 0x1B; 0x00; 0x2B; 0x00; 0x00
        0x00; 0x56; 0x00; 0x00; 0x00; 0x00; 0x0E; 0x00; 0x00; 0x4F; 0x00; 0x4B; 0x47; 0x00; 0x00; 0x00
        0x52; 0x53; 0x50; 0x4C; 0x4D; 0x48; 0x01; 0x45; 0x57; 0x4E; 0x51; 0x4A; 0x37; 0x49; 0x46; 0x00 |]
    let mutable translated = false
    let mutable limit = -1
    let mutable mouseId = -1
    let mutable pending = idle
    let mutable e0 = false
    let mutable f0 = false
    let mutable pause = 0
    let mutable at = 0
    let mutable packet = 0
    let mutable buttonsHeld = 0

    let clearKey () =
        e0 <- false
        f0 <- false
        pause <- 0

    let scan b =
        if b = 0xE1 then
            clearKey ()
            pause <- 1
            idle
        elif b = 0xE0 then
            e0 <- true
            idle
        elif not translated && b = 0xF0 then
            f0 <- true
            idle
        elif translated && (b = 0xFA || b = 0xFE || b = 0 || b = 0xFF) then idle
        else
            let k =
                if translated then b &&& 127
                elif b = 0x83 then 0x41
                elif b < 128 then ps2Set2To1.[b]
                else 0
            let pressed = if f0 || (translated && b >= 128) then 0 else 1
            f0 <- false
            // Pause is E1 1D 45 / E1 9D C5 after translation. Don't eat
            // an unrelated key after an incomplete synthetic Ctrl prefix.
            if pause = 1 && k = 0x1D then
                pause <- 2
                idle
            else
                let usage =
                    if pause = 2 && k = 0x45 then 0x48
                    elif e0 then ps2Set1E0Hid.[k]
                    else ps2Set1Hid.[k]
                clearKey ()
                if usage = 0 then idle else key usage pressed

    let report (p: int) =
        let dx = if p &&& 0x40 <> 0 then 0 else ((p >>> 8) &&& 255) - ((p &&& 0x10) <<< 4)
        let dy = if p &&& 0x80 <> 0 then 0 else ((p &&& 0x20) <<< 3) - ((p >>> 16) &&& 255)
        let z = (p >>> 24) &&& 255
        let tag = z &&& 0xC0
        let explorer = mouseId = 4
        // Explorer 4.0 tagged scroll packets have six delta bits and do not
        // update the side buttons. Ordinary Explorer reports have four bits.
        let tagged = explorer && (tag = 0x40 || tag = 0x80)
        let side =
            if not explorer then 0
            elif tagged then buttonsHeld &&& 0x18
            else (z >>> 1) &&& 0x18
        let buttons = (p &&& 7) ||| side
        // Negate the signed delta for evdev (up/right positive).
        let sign = if not explorer then 0x80 elif tagged then 0x20 else 8
        let wheel = (z &&& sign) - (z &&& (sign - 1))
        buttonsHeld <- buttons
        pointer dx dy wheel (tagged && tag = 0x40) buttons

    let auxiliary b =
        if at = 0 && b &&& 8 = 0 then idle
        else
            packet <- packet ||| (b <<< (at * 8))
            at <- at + 1
            if at = (if mouseId = 0 then 3 else 4) then
                let p = packet
                packet <- 0
                at <- 0
                report p
            else idle

    // The acknowledged rate sequences can change framing: never guess a
    // packet length after a failed transaction or unexpected device ID.
    let advance value =
        if pending = testController then if value = 1 then resetKeyboard else failed
        elif pending = resetKeyboard then if value = 1 then configure else failed
        elif pending = configure then
            if value <> 1 then failed
            elif limit < 0 then ready -1
            else resetMouse
        elif pending = resetMouse then
            if value <> 1 then disableMouse
            elif limit = 0 then
                mouseId <- 0
                enableMouse
            else identifyWheel
        elif pending = identifyWheel || pending = identifyExplorer then
            mouseId <- value
            if value = 3 && limit = 4 && pending = identifyWheel then identifyExplorer
            elif value = 4 && limit = 4 then enableTilt
            elif value = 0 || value = 3 then restoreRate
            else disableMouse
        elif pending = enableTilt then if value = 1 then restoreRate else disableMouse
        elif pending = restoreRate then if value = 1 then enableMouse else disableMouse
        elif pending = enableMouse then if value = 1 then ready mouseId else disableMouse
        elif pending = disableMouse then
            mouseId <- -1
            ready -1
        else failed

    fun word ->
        if pending = idle && word >= 0x100L && word < 0x110L then
            translated <- word &&& 8L <> 0L
            limit <- int (word &&& 7L) - 1
            pending <- testController
            pending
        elif pending = quiesce && word = resume then
            pending <- testController
            pending
        elif pending = ready mouseId && word = suspend && mouseId = -1 then
            clearKey ()
            pending <- quiesce
            pending
        elif pending = ready mouseId then
            if word = keyLost then
                clearKey ()
                idle
            elif word = mouseLost then
                at <- 0
                packet <- 0
                idle
            elif word >= 0x400L && word < 0x500L then scan (int word &&& 255)
            elif word >= 0x500L && word < 0x600L && mouseId >= 0 then auxiliary (int word &&& 255)
            else failed
        elif word >= 0x200L && word <= 0x300L then
            pending <- advance (int word - 0x201)
            pending
        else failed
