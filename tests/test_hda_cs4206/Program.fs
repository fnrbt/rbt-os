module TestHdaCs4206.Program

open System
open System.Collections.Generic
open System.IO

// Exact pure Cirrus Logic CS4206/CS4208 Apple iMac17,1 speaker GPIO/EAPD quirk
// mirrored from drivers/audio/hda.fs (source-synced below).
let hdaCirrusVendor = 0x1013
let hdaCs4206Device = 0x4206
let hdaCs4208Device = 0x4208
let hdaCirrusGpioMask = 0x0B
let hdaCirrusGpioDir = 0x0B
let hdaCirrusGpioSpkOn = 0x0B
let hdaCirrusGpioHpOn = 0x01

let hdaIsCirrusAppleCodec (codecId: int) : bool =
    let vendor = (codecId >>> 16) &&& 0xFFFF
    let device = codecId &&& 0xFFFF
    vendor = hdaCirrusVendor && (device = hdaCs4206Device || device = hdaCs4208Device)

let hdaCirrusGpioData (hpPlugged: int) : int =
    if hpPlugged = 1 then hdaCirrusGpioHpOn else hdaCirrusGpioSpkOn

let hdaEmitCirrusAppleInit (emit: int -> int -> int -> unit) (codecId: int) (afg: int) (spkPin: int) (hpPlugged: int) : bool =
    if not (hdaIsCirrusAppleCodec codecId) || afg <= 0 then false
    else
        emit afg 0x716 hdaCirrusGpioMask
        emit afg 0x717 hdaCirrusGpioDir
        emit afg 0x715 (hdaCirrusGpioData hpPlugged)
        if spkPin > 0 then
            let spkActive = hpPlugged <> 1
            emit spkPin 0x705 0x00
            emit spkPin 0x70C (if spkActive then 0x02 else 0x00)
            emit spkPin 0x707 (if spkActive then 0x40 else 0x00)
            emit spkPin 0x003 0xB000
        true

let hdaEmitCirrusAppleJack (emit: int -> int -> int -> unit) (codecId: int) (afg: int) (spkPin: int) (hpPlugged: int) : bool =
    if not (hdaIsCirrusAppleCodec codecId) || afg <= 0 then false
    else
        emit afg 0x715 (hdaCirrusGpioData hpPlugged)
        if spkPin > 0 then
            emit spkPin 0x70C (if hpPlugged = 1 then 0x00 else 0x02)
        true

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) (detail: string) =
    if cond then
        passed <- passed + 1
        printfn "PASS %s" name
    else
        failed <- failed + 1
        eprintfn "FAIL %s: %s" name detail

[<EntryPoint>]
let main _ =
    // 1. Codec detection: CS4206 (1013:4206) and CS4208 (1013:4208)
    check "detect: CS4206 1013:4206 matched" (hdaIsCirrusAppleCodec 0x10134206) "CS4206 not matched"
    check "detect: CS4208 1013:4208 matched" (hdaIsCirrusAppleCodec 0x10134208) "CS4208 not matched"
    check "detect: Realtek ALC295 10ec:0295 ignored" (not (hdaIsCirrusAppleCodec 0x10EC0295)) "Realtek matched"
    check "detect: Realtek ALC897 10ec:0897 ignored" (not (hdaIsCirrusAppleCodec 0x10EC0897)) "ALC897 matched"
    check "detect: Intel HDMI 8086:280b ignored" (not (hdaIsCirrusAppleCodec 0x8086280B)) "Intel HDMI matched"
    check "detect: Cirrus non-Apple 1013:4210 ignored" (not (hdaIsCirrusAppleCodec 0x10134210)) "CS4210 matched"
    check "detect: zero/invalid codecId ignored" (not (hdaIsCirrusAppleCodec 0) && not (hdaIsCirrusAppleCodec -1)) "invalid matched"

    // 2. Non-Cirrus codecs emit ZERO verbs (100% untouched)
    let nonCirrusVerbs = List<int * int * int>()
    let emitNon n v p = nonCirrusVerbs.Add(n, v, p)
    let r1 = hdaEmitCirrusAppleInit emitNon 0x10EC0295 0x01 0x14 0
    let r2 = hdaEmitCirrusAppleJack emitNon 0x10EC0295 0x01 0x14 1
    let r3 = hdaEmitCirrusAppleInit emitNon 0x8086280B 0x01 0x05 0
    check "non-cirrus: emits 0 verbs on init and jack" (not r1 && not r2 && not r3 && nonCirrusVerbs.Count = 0) $"count={nonCirrusVerbs.Count}"

    // 3. CS4206 iMac17,1 speaker init verbs (HP unplugged)
    let initSpk = List<int * int * int>()
    let okInit = hdaEmitCirrusAppleInit (fun n v p -> initSpk.Add(n, v, p)) 0x10134206 0x01 0x0A 0
    let expectedInitSpk =
        [| (0x01, 0x716, 0x0B)     // SET_GPIO_MASK (GPIO0|GPIO1|GPIO3)
           (0x01, 0x717, 0x0B)     // SET_GPIO_DIRECTION
           (0x01, 0x715, 0x0B)     // SET_GPIO_DATA (speakers enabled)
           (0x0A, 0x705, 0x00)     // SET_POWER_STATE D0
           (0x0A, 0x70C, 0x02)     // SET_EAPD_BTLENABLE (EAPD on)
           (0x0A, 0x707, 0x40)     // SET_PIN_WIDGET_CONTROL (PIN_OUT)
           (0x0A, 0x003, 0xB000)   // SET_AMP_GAIN_MUTE (unmute out L+R)
        |]
    check "cs4206: init emits exact 7 GPIO/EAPD/pin verbs (HP unplugged)"
        (okInit && initSpk.ToArray() = expectedInitSpk)
        $"actual={initSpk.ToArray()}"

    // 4. CS4208 iMac17,1 speaker init verbs (HP plugged -> speaker muted, HP GPIO0 high)
    let initHp = List<int * int * int>()
    let okInitHp = hdaEmitCirrusAppleInit (fun n v p -> initHp.Add(n, v, p)) 0x10134208 0x01 0x0B 1
    let expectedInitHp =
        [| (0x01, 0x716, 0x0B)
           (0x01, 0x717, 0x0B)
           (0x01, 0x715, 0x01)     // GPIO0 high, speaker GPIO1/3 low
           (0x0B, 0x705, 0x00)
           (0x0B, 0x70C, 0x00)     // EAPD off
           (0x0B, 0x707, 0x00)     // PIN_OUT off
           (0x0B, 0x003, 0xB000)
        |]
    check "cs4208: init emits exact 7 verbs (HP plugged)"
        (okInitHp && initHp.ToArray() = expectedInitHp)
        $"actual={initHp.ToArray()}"

    // 5. Jack plug / unplug transitions
    let jackPlug = List<int * int * int>()
    let okPlug = hdaEmitCirrusAppleJack (fun n v p -> jackPlug.Add(n, v, p)) 0x10134206 0x01 0x0A 1
    check "cs4206: jack plug mutes speaker GPIO + EAPD"
        (okPlug && jackPlug.ToArray() = [| (0x01, 0x715, 0x01); (0x0A, 0x70C, 0x00) |])
        $"actual={jackPlug.ToArray()}"

    let jackUnplug = List<int * int * int>()
    let okUnplug = hdaEmitCirrusAppleJack (fun n v p -> jackUnplug.Add(n, v, p)) 0x10134206 0x01 0x0A 0
    check "cs4206: jack unplug enables speaker GPIO + EAPD"
        (okUnplug && jackUnplug.ToArray() = [| (0x01, 0x715, 0x0B); (0x0A, 0x70C, 0x02) |])
        $"actual={jackUnplug.ToArray()}"

    // 6. Invalid AFG (0) safely no-ops
    let badAfg = List<int * int * int>()
    check "cs4206: afg=0 safely returns false and emits 0 verbs"
        (not (hdaEmitCirrusAppleInit (fun n v p -> badAfg.Add(n, v, p)) 0x10134206 0 0x0A 0) && badAfg.Count = 0)
        "unexpected verb"

    // 7. Source-sync check against drivers/audio/hda.fs
    let hdaPath =
        let candidates =
            [| Path.Combine(AppContext.BaseDirectory, "../../../../../drivers/audio/hda.fs")
               "drivers/audio/hda.fs" |]
        candidates |> Array.tryFind File.Exists
    match hdaPath with
    | Some p ->
        let src = File.ReadAllText(p)
        let synced =
            src.Contains("let hdaIsCirrusAppleCodec (codecId: int) : bool =") &&
            src.Contains("let hdaEmitCirrusAppleInit (emit: int -> int -> int -> unit) (codecId: int) (afg: int) (spkPin: int) (hpPlugged: int) : bool =") &&
            src.Contains("let hdaEmitCirrusAppleJack (emit: int -> int -> int -> unit) (codecId: int) (afg: int) (spkPin: int) (hpPlugged: int) : bool =") &&
            src.Contains("if hdaIsCirrusAppleCodec codecId then") &&
            src.Contains("emit afg 0x716 hdaCirrusGpioMask") &&
            src.Contains("emit afg 0x717 hdaCirrusGpioDir") &&
            src.Contains("emit afg 0x715 (hdaCirrusGpioData hpPlugged)")
        check "source-sync: drivers/audio/hda.fs defines and invokes CS4206/CS4208 quirk" synced $"missing expected quirk code in {p}"
    | None ->
        check "source-sync: drivers/audio/hda.fs located" false "could not locate drivers/audio/hda.fs"

    printfn "Summary: %d passed, %d failed" passed failed
    if failed = 0 then 0 else 1
