// tools/build/b path rbtc -> rbtc --run --entry main os/intel_scanout.fs scripts/IntelPipeChecks.fs
module IntelPipeChecks
open IntelScanout

// Synthetic register bank, not evidence from a panel. Model both asynchronous
// edges (transcoder state and the SURFLIVE latch) and refusal at each stage.
let mode =
    { Clock = 148500; Width = 1920; HStart = 2008; HEnd = 2052; HTotal = 2200
      Height = 1080; VStart = 1084; VEnd = 1089; VTotal = 1125; Flags = 3 }

let checkPipe (bank: int[]) port fault =
    let t = if port = 0 then 0x6F000 else 0x60000
    let conf = t + 0x10008
    let get reg = bank.[reg / 4]
    let put reg value = bank.[reg / 4] <- value
    let mutable invalid = false
    let mutable writes = 0
    let mutable waits = 0
    let surface = 0x200000
    let read reg = get reg
    let write reg value =
        writes <- writes + 1
        if reg = 0x70180 && value < 0 && get conf <> 0xC0000000 then invalid <- true
        if reg = conf && value < 0 && get (t + 0x400) >= 0 then invalid <- true
        if reg <> conf && reg <> 0x46140 && reg <> 0x45270 && reg <> 0x6001C && reg <> 0x70030 &&
           (reg < 0x70180 || reg > 0x701A4) && (reg < t || reg > t + 0x44) &&
           reg <> t + 0x400 && reg <> t + 0x410 then invalid <- true
        if fault <> 1 || reg <> t + 8 then put reg value
    let delay us =
        waits <- waits + 1
        if us <> 50 then invalid <- true
        if get conf < 0 && fault <> 2 then
            put conf 0xC0000000
            if fault <> 3 then put 0x70040 (get 0x70040 + 1)
            if fault <> 4 then put 0x701AC (get 0x7019C)
    let buf = 0x64000 + port * 256
    let pll = if port = 0 then 0 else 1
    put 0x45404 (0x50000001 ||| (4 <<< (port * 2)))
    put 0x45008 0xC0000000
    put 0x46010 0xC0000000
    put 0x6C058 (3 ||| (3 <<< (pll * 6)))
    put 0x6C05C ((1 + 2 * pll) <<< (port * 3))
    put 0x6C060 (1 ||| (1 <<< (pll * 8)))
    put 0x7027C (879 <<< 16)
    put 0x70240 0x80000010
    put 0xC7200 0x80000008
    put 0xC7204 7
    put 0xC4000 (if port = 0 then 0 else 1 <<< (port + 20))
    put buf 0x80000002
    put (buf + 64) 0x80040300
    put (t + 8) 0x2345678
    put 0x7019C 4096
    put 0x70188 40
    put 0x6001C 0x031F0257
    match sklIdleLink read with
    | None -> false
    | Some link ->
        if fault = 5 then put 0x6C060 0
        if fault = 6 then put 0x71008 0xC0000000
        if fault = 7 then put 0x45404 0
        if fault = 8 then put 0x70240 0
        if fault = 9 then put (buf + 64) 0x80040200
        if fault = 10 then put (if port = 0 then 0xC7204 else 0xC4000) 0
        if fault = 11 then put 0x6C05C (get 0x6C05C ||| (1 <<< (15 + port)))
        if fault = 12 then put 0x72180 0x84000000
        if fault = 13 then put 0x6C058 (get 0x6C058 ||| (32 <<< (6 * pll)))
        if fault = 16 then put 0x6F800 0x80000000
        if fault = 17 then put 0x6F900 0x80000000
        if fault = 18 then put 0x6C058 (get 0x6C058 ||| 16)
        if fault = 19 then put 0x70240 0x80000001
        if fault = 20 then put 0x7027C -1
        if fault = 21 then put 0x7027C 0x0000000F
        if fault = 22 then put 0x7027C (892 <<< 16)
        let bytes = int64 surface + 7680L * 1080L - (if fault = 14 then 1L else 0L)
        let m = if fault = 15 then { mode with HStart = 1920 } else mode
        let ok = startSklPipe link m surface 7680 bytes read write delay
        if invalid || link.Port <> port || link.Rate <> 270000 || link.Lanes <> 2 || not link.Enhanced then false
        elif fault <> 0 then
            not ok && (if fault >= 5 then writes = 0 else writes > 0 && waits <= 4002) &&
            get conf = 0 && get (t + 0x400) = 0 && get 0x70180 = 0 && get 0x7019C = 4096 &&
            get (t + 8) = 0x2345678 && get 0x6001C = 0x031F0257 && get 0x70188 = 40 && get 0x46140 = 0
        else
            let route =
                if port = 0 then get 0x6F400 = 0x82030002 && get 0x46140 = 0
                else
                    match externalRoute 0 read with
                    | Some (struct (p, 2)) -> p = port && externalHpd read = (1 <<< (port - 1))
                    | _ -> false
            match readPlane 0x1916 9 0 bytes read with
            | Some (struct (s, w, h, pitch)) ->
                ok && route && s = surface && w = 1920 && h = 1080 && pitch = 7680 &&
                get t = 0x0897077F && get (t + 12) = 0x04640437 && get 0x45270 = 119 && waits = 2
            | None -> false

let main () =
    let bank = Array.zeroCreate<int> (0xC8000 / 4)
    let mutable result = 42
    for port = 0 to 3 do
        for fault = 0 to 22 do
            if result = 42 then
                if not (checkPipe bank port fault) then result <- 100 + port * 30 + fault
                for i = 0 to bank.Length - 1 do bank.[i] <- 0
    result
