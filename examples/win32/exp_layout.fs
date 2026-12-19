/// Experiment 4 — WM_SIZE updates two signals. Batching the width and height
/// writes lets one effect reflow all controls once per change (logged Y<w>x<h>).
[<AutoOpen>]
module ExpLayout

let run () =
    let width = createSignal 0
    let height = createSignal 0
    let hwnd = createUIWindow "Layout Experiment" 500 300 (rgb 240 240 240)

    let side = addListbox 8 8 150 200 ignore
    lbAdd side "Inbox"
    lbAdd side "Sent"
    lbAdd side "Drafts"
    lbAdd side "Archive"
    let content = addEdit "resize the window - everything reflows" 170 8 300 24 ignore
    let status = addLabel "" 170 260 300 18

    createEffect (fun () ->
        let w = get width
        let h = get height
        if w > 0 then
            let contentWidth = max 0 (w - 178)
            moveCtrl side 8 8 150 (max 0 (h - 16))
            moveCtrl content 170 8 contentWidth 24
            moveCtrl status 170 (max 0 (h - 24)) contentWidth 18
            setText status $"{w}x{h}"
            printfn "Y%dx%d" w h) |> ignore

    let resize w h =
        batch (fun () ->
            set width w
            set height h)

    onResize resize
    // The window was already shown before registration, so seed its current size.
    let struct (w, h) = clientSize hwnd
    resize w h

    runUI ()
