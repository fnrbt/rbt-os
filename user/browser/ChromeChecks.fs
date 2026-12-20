module ChromeChecks

open BrowserChrome
open Rbt.Renderer

// Send the surface ABI to the mounted widgets; hit points come from Wisp's
// actual layout, not a parallel set of toolbar/tab coordinates.
let private check dst =
    let mutable error = 0
    let expect n ok = if error = 0 && not ok then error <- n
    let first = "https://example.org/"
    let state = create 800 first
    let key code mods = input state (0x01010000 ||| code) mods
    let typeKey code = key code 0 |> ignore
    let ctrl code = key code 1 |> ignore
    let view () = (geometry state).Value
    let action n kind tab url closed =
        match take state with
        | Some a -> expect n (a.Kind = kind && a.Url = url && a.TabId = tab && a.ClosedId = closed)
        | None -> expect n false
    let move x y = input state (0x02000000 ||| x ||| (y <<< 12)) 0
    let down () = input state 0x03010110 0
    let up () = input state 0x03000110 0
    let click (r: {| x: float; y: float; width: float; height: float |}) =
        move (int (r.x + r.width / 2.0)) (int (r.y + r.height / 2.0)) |> ignore
        down () |> ignore
        up () |> ignore
    let frame = paint state
    let toolbar = (view ()).toolbar
    let address = toolbar.address
    let countInk (fb: Framebuffer) (r: {| x: float; y: float; width: float; height: float |}) =
        let mutable ink = 0
        for y = int r.y + 2 to int (r.y + r.height) - 3 do
            for x = int r.x + 2 to int (r.x + r.width) - 3 do
                let p = fb.Px.[y * fb.W + x]
                if Pixel.r p < 128uy && Pixel.a p = 255uy then ink <- ink + 1
        ink
    Overlay.blit dst 3200 0 0 800 90 0 0 frame
    expect 2 (frame.W = 800 && frame.H = 62 && countInk frame address > 40 &&
              (ptrRead32 dst &&& 0xFFFFFF) = 0xE4E4E4 && ptrRead32 (dst + 62L * 3200L) = 0)
    expect 3 (countInk frame toolbar.back > 5 && countInk frame toolbar.forward > 5 && countInk frame toolbar.reload > 5)
    expect 4 (not (key 30 0))
    ctrl 38 // Ctrl+L selects the whole URL
    let focused = paint state
    let mutable selection = 0
    for p in focused.Px do
        if p = 0xFFC6D4E0u then selection <- selection + 1
    expect 5 (selection > 100)
    // Edit a bare hostname and exercise undo before submitting it.
    for code in [30; 52; 48; 46] do typeKey code
    ctrl 44
    typeKey 28
    action 6 Navigate 0 "https://a.b" -1
    commit state 0 "https://a.b/home" "First site"
    paint state |> ignore
    click toolbar.back
    action 7 Navigate 0 first -1
    click toolbar.forward
    action 8 Navigate 0 "https://a.b/home" -1
    click toolbar.reload
    action 9 Reload 0 "https://a.b/home" -1
    key 105 4 |> ignore // Alt+Left
    action 10 Navigate 0 first -1
    click address
    ctrl 30
    for code in [30; 57; 48; 53; 28] do typeKey code
    let search = "https://www.google.com/search?q=a%20b%2F"
    action 11 Navigate 0 search -1
    click toolbar.forward
    expect 12 (Option.isNone (take state))
    click toolbar.bookmark
    expect 13 ((paint state).H = 90)
    click (view ()).newTab
    action 14 NewTab 1 "" -1
    navigate state "https://other.example/"
    action 15 Navigate 1 "https://other.example/" -1
    key 105 4 |> ignore
    expect 16 (Option.isNone (take state))
    paint state |> ignore
    let tabs = (view ()).tabs
    click tabs.[0].select
    action 17 Select 0 search -1
    click tabs.[1].close
    action 18 CloseTab 0 search 1
    click toolbar.back
    action 19 Navigate 0 first -1
    // A drag out of a button must release capture without activating it.
    move (int toolbar.forward.x + 6) (int toolbar.forward.y + 6) |> ignore
    expect 20 (down () && move 500 100 && up () && Option.isNone (take state))
    ctrl 38
    expect 21 (not (move 400 160) && not (down ()) && not (up ()) && not (key 48 0))
    for i = 2 to 4 do
        ctrl 20
        action (20+i) NewTab i "" -1
    ctrl 20
    expect 25 (Option.isNone (take state) && active state = 4)
    ctrl 17
    action 26 CloseTab 0 first 4
    ctrl 15 // Ctrl+Tab, then reverse to the bookmarked tab
    action 27 Select 2 "" -1
    key 15 3 |> ignore
    action 28 Select 0 first -1
    click toolbar.settings
    paint state |> ignore
    for code in [15; 15; 15; 28] do typeKey code // Close, Google, DuckDuckGo
    ctrl 38
    typeKey 30
    typeKey 28
    action 29 Navigate 0 "https://duckduckgo.com/?q=a" -1
    dispose state
    if error = 0 then 1 else error

let private invoke ([<HeapEntry>] entry: unit -> int) = entry ()
let main (dst: int64) = int64 (invoke (fun () -> check dst))
