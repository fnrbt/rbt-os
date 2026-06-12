/// Tabs + tree navigator — both WM_NOTIFY consumers. A tab strip switches
/// between three pages (using the same showSec visibility pattern as the
/// widget gallery, driven by a tab signal); a tree view on every page reports
/// its selection into a shared label. Demonstrates property-page navigation.
[<AutoOpen>]
module DemoTabs

let mem = win32Call4 W32_VirtualAlloc 0 16384 0x3000 4
let page = createSignal 0

type SecList = SecNil | SecCons of int * int * SecList
let mutable secs = SecNil
let reg (s: int) (h: int) : int = secs <- SecCons (s, h, secs); h
let rec applyVis (cur: int) (l: SecList) : unit =
    match l with
    | SecNil -> ()
    | SecCons (s, h, r) -> (if s = cur then showCtrl h else hideCtrl h); applyVis cur r

let _ = createUIWindow "Tabs + Tree - fsc" 520 380 (rgb 240 240 240)

let tabs = addTabs 8 8 504 28
let _ =
    tabInsert tabs 0 "General"
    tabInsert tabs 1 "Network"
    tabInsert tabs 2 "About"
let _ = onNotify tabs (0 - 551) (fun _ -> set page (tabSel tabs); 0)   // TCN_SELCHANGE

// page bodies (only one visible at a time), inset below the tab strip
let _ = reg 0 (addLabel "General settings" 24 52 200 18)
let _ = reg 0 (addCheckbox "Launch at startup" 24 78 200 22 (fun _ -> ()))
let _ = reg 0 (addCheckbox "Check for updates" 24 104 200 22 (fun _ -> ()))
let _ = reg 1 (addLabel "Network" 24 52 200 18)
let _ = reg 1 (addLabel "Proxy host:" 24 80 80 18)
let _ = reg 1 (addEdit "" 110 76 180 23 (fun _ -> ()))
let _ = reg 2 (addLabel "fsc forms demo" 24 52 200 18)
let _ = reg 2 (addLabel "Compiled F# to raw Win32." 24 78 300 18)

// a tree navigator on the right, always visible. Map each node HANDLE to our
// own label — the pattern real apps use (associate data with nodes rather than
// querying text back out of the control).
let _ = addLabel "Selected:" 300 50 70 18
let selLbl = addLabel "(none)" 300 70 200 18
let tree = addTree 300 96 204 250

type NodeMap = NMNil | NMCons of int * string * NodeMap
let mutable nodes = NMNil
let node (parent: int) (name: string) : int =
    let h = treeInsert tree parent name
    nodes <- NMCons (h, name, nodes)
    h
let rec lookup (h: int) (m: NodeMap) : string =
    match m with
    | NMNil -> "(none)"
    | NMCons (k, v, r) -> if k = h then v else lookup h r

let _ =
    let root = node 0 "Computer"
    let disks = node root "Disks"
    let _ = node disks "C:"
    let _ = node disks "D:"
    let net = node root "Network"
    let _ = node net "eth0"
    let _ = node net "wlan0"
    treeExpand tree root
    treeExpand tree disks
    treeExpand tree net
let _ = onNotify tree (0 - 402) (fun _ ->          // TVN_SELCHANGEDA
    setText selLbl (lookup (treeSelected tree) nodes)
    0)

let _ = createEffect (fun () -> applyVis (get page) secs)

runUI ()
