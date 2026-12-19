/// A tab strip switches the visible page. The shared tree navigator reports its selection.
[<AutoOpen>]
module DemoTabs

open System.Collections.Generic

let run () =
    let page = createSignal 0
    let controls = ResizeArray<struct (int * nativeint)>()
    let register section hwnd = controls.Add(struct (section, hwnd))

    createUIWindow "Tabs + Tree - F#/.NET" 520 380 (rgb 240 240 240) |> ignore

    let tabs = addTabs 8 8 504 28
    tabInsert tabs 0 "General" |> ignore
    tabInsert tabs 1 "Network" |> ignore
    tabInsert tabs 2 "About" |> ignore
    onNotify tabs (-551) (fun _ -> // TCN_SELCHANGE
        set page (tabSel tabs)
        0)

    register 0 (addLabel "General settings" 24 52 200 18)
    register 0 (addCheckbox "Launch at startup" 24 78 200 22 ignore)
    register 0 (addCheckbox "Check for updates" 24 104 200 22 ignore)
    register 1 (addLabel "Network" 24 52 200 18)
    register 1 (addLabel "Proxy host:" 24 80 80 18)
    register 1 (addEdit "" 110 76 180 23 ignore)
    register 2 (addLabel "F#/.NET forms demo" 24 52 200 18)
    register 2 (addLabel "F# and .NET with native Win32 controls." 24 78 270 18)

    addLabel "Selected:" 300 50 70 18 |> ignore
    let selLbl = addLabel "(none)" 300 70 200 18
    let tree = addTree 300 96 204 250

    // Associate each HTREEITEM with application data instead of reading it back from the control.
    let nodes = Dictionary<nativeint, string>()
    let node parent name =
        let handle = treeInsert tree parent name
        nodes[handle] <- name
        handle

    let root = node 0n "Computer"
    let disks = node root "Disks"
    node disks "C:" |> ignore
    node disks "D:" |> ignore
    let net = node root "Network"
    node net "eth0" |> ignore
    node net "wlan0" |> ignore
    treeExpand tree root
    treeExpand tree disks
    treeExpand tree net

    onNotify tree (-402) (fun _ -> // TVN_SELCHANGEDA
        let text =
            match nodes.TryGetValue(treeSelected tree) with
            | true, name -> name
            | false, _ -> "(none)"
        setText selLbl text
        0)

    createEffect (fun () ->
        let current = get page
        for struct (section, hwnd) in controls do
            if section = current then showCtrl hwnd else hideCtrl hwnd)
    |> ignore

    runUI ()
