#load "../../rbt-renderer/PixelRaster.fs"
#load "../../rbt-wisp/Checkbox.fs"
#load "../user/boxes/Widget.fs"

open System
open System.Diagnostics
open System.IO
open Wisp

let pointer x y = 0x02000000 ||| (y <<< 12) ||| x
let down, up, space = 0x03010110, 0x03000110, 0x01010039
let events = [
    1,0; 2,pointer 48 68; 3,down; 4,up // half-open checkbox edge
    5,pointer 32 68; 6,down; 7,up; 86,0; 166,0; 167,space; 247,0; 327,0
    400,pointer 240 24; 401,down; 481,0; 482,up // open presets and choose Break
    500,pointer 220 74; 501,down; 502,up
    600,pointer 170 68; 601,down; 602,pointer 319 130; 603,pointer 0 130; 604,up
    700,pointer 250 68; 701,down; 702,up; 861,0; 862,0x01010003; 863,0x0101001c
    900,pointer 32 110; 901,down; 1061,0; 1062,up; 2062,0
    2063,down; 2064,up; 5000,0; 5001,down; 5002,up; 125002,0
    125003,pointer 120 110; 125004,down; 125005,up
    125006,space; 125007,0x0101001c; 366007,0 // delayed tick across two repeat periods
]

let work = fsi.CommandLineArgs.[1]
let launch = ProcessStartInfo(Path.Combine(work,"runner"), UseShellExecute=false, RedirectStandardInput=true, RedirectStandardOutput=true)
let run () =
    use vm = Process.Start(launch)
    use input = new BinaryWriter(vm.StandardInput.BaseStream)
    for unit in ["test";"reactive";"layout";"timer";"frames"] do
        input.Write(File.ReadAllBytes(Path.Combine(work,unit + ".host")))
    for key = 0 to 2047 do input.Write(int (Widget.metrics (int64 key)))
    for key = 0 to 513 do
        for ms = 0 to Motion.durationMs do
            input.Write(uint16 (Widget.transition ((int64 key <<< 16) ||| int64 ms)))
    input.Write(events.Length)
    for now,event in events do input.Write(now); input.Write(event)
    input.Close()
    let output = vm.StandardOutput.ReadToEnd()
    vm.WaitForExit()
    if vm.ExitCode <> 0 then failwithf "native timer exited %d" vm.ExitCode
    output.Split('\n', StringSplitOptions.RemoveEmptyEntries)

let commands = Array.zeroCreate<int64> 16
let captions = Array.create 16 ""
let surface = Array.create (320*144) 0
let mutable now = 0
let mutable frames = 0
let mutable mask = 0
let pixel x y = surface.[y*320+x]
let render () =
    frames <- frames + 1
    Array.fill surface 0 surface.Length 0x192333
    for i = 0 to 15 do
        if mask &&& (1 <<< i) <> 0 then
            let cmd = commands.[i]
            let n = captions.[i].Length
            if not (Widget.valid cmd n) then failwithf "invalid slot %d at %dms: %x %s" i now cmd captions.[i]
            let left = int (cmd >>> 9) &&& 511
            let top = int (cmd >>> 18) &&& 255
            let right = left + (int (cmd >>> 26) &&& 511)
            let bottom = top + (int (cmd >>> 35) &&& 255)
            let bounds x y =
                if x < left || x >= right || y < top || y >= bottom then failwithf "slot %d overdraw at %d,%d" i x y
            Widget.control cmd n (fun x y color -> bounds x y; surface.[y*320+x] <- color)
                (fun x y _ -> bounds x y; bounds (x + n*8 - 1) (y + 15))
let check () =
    let level i = int commands.[i] &&& 511
    let expect ok = if not ok then failwithf "unexpected frame at %dms: %A, %A" now captions commands
    match now with
    | 0 ->
        expect (captions.[0] = "Focus timer  25:00" && pixel 32 68 = 0x2C2E34 && pixel 20 110 = 0x5C9AE8)
        // Replacing a caption must not let it spill into its neighbour.
        expect (not (Widget.valid commands.[5] 3))
        // The translated checkbox must fit before any pixel is writable.
        let at x y = (commands.[2] &&& ~~~0x3FFFE00L) ||| (int64 x <<< 9) ||| (int64 y <<< 18)
        expect (Widget.valid (at 288 112) 0 && not (Widget.valid (at 289 112) 0) && not (Widget.valid (at 288 113) 0))
        expect (not (Widget.valid (commands.[2] ||| 257L) 0) && not (Widget.valid (commands.[2] ||| (1L <<< 52)) 0))
    | 4 -> expect (frames = 1)
    | 86 | 247 -> expect (level 2 = 128)
    | 166 -> expect (mask &&& 65536 <> 0 && pixel 32 68 = 0xF8FAFD)
    | 327 -> expect (mask &&& 65536 = 0 && level 2 = 0)
    | 481 -> expect (level 1 = 128)
    | 482 -> expect (mask &&& 0x1C00 = 0x1C00 && pixel 200 72 = 0x2C2E34)
    | 502 -> expect (mask &&& 0x1C00 = 0 && captions.[0] = "Focus timer  05:00")
    | 602 -> expect (captions.[5] = "99" && pixel 224 68 = 0xE4E6EA)
    | 603 -> expect (captions.[5] = "1" && pixel 118 68 = 0xE4E6EA)
    | 861 -> expect (pixel 238 68 = 0x5C9AE8 && pixel 254 68 = 0xF8FAFD)
    | 863 -> expect (captions.[0] = "Focus timer  02:00")
    | 1061 -> expect (pixel 20 110 = 0x4074B8)
    | 2062 -> expect (captions.[0] = "Focus timer  01:59" && captions.[9] = "Running")
    | 5000 -> expect (captions.[0] = "Focus timer  01:59" && captions.[9] = "Paused")
    | 125002 -> expect (captions.[0] = "Focus timer  00:00" && captions.[9] = "Done")
    | 125005 -> expect (captions.[0] = "Focus timer  02:00" && captions.[9] = "Ready")
    | 366007 -> expect (captions.[0] = "Focus timer  01:59" && captions.[9] = "Running")
    | _ -> ()
for line in run () do
    match line.[0] with
    | 'F' -> check (); now <- int line.[1..]
    | 'C' ->
        let word = int64 line.[1..]
        commands.[int (word >>> 48)] <- word
    | 'T' -> captions.[int line.[1] - 65] <- line.[2..]
    | 'P' -> mask <- int line.[1..]; render ()
    | _ -> failwithf "bad record %s" line
check ()
if now <> fst (List.last events) then failwith "incomplete timer trace"
printfn "WIDGET: native reactive timer; %d events, %d Wisp frames" events.Length frames
