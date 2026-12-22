#load "../os/linux_compartments.fs"
#load "../os/app_store_app.fs"

open System
open LinuxCompartments
open AppStoreApp

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" name

let checkEq<'T when 'T : equality> (name: string) (actual: 'T) (expected: 'T) =
    if actual = expected then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s (expected=%A, actual=%A)" name expected actual

let rectCenter (r: Rect) : int * int =
    r.X + r.W / 2, r.Y + r.H / 2

// ---------------------------------------------------------------------------
// 1. Catalog load via LinuxRun/1 dispatchArgs
// ---------------------------------------------------------------------------
let store = createStore ()
let rawAll =
    match dispatchArgs store "store_search" [| "" |] with
    | Ok s -> s
    | Err e -> failwithf "store_search failed: %s" e

let parsedAll = parseCatalogResponse rawAll
check "catalog loaded >= 10 apps" (parsedAll.Length >= 10)
checkEq "first card is GNOME Calculator" parsedAll.[0].AppId "org.gnome.Calculator"
check "GNOME Calculator starts NOT installed" (not parsedAll.[0].Installed)

let mutable m = { initialModel StoreWinW StoreWinH with Items = parsedAll; RpcConnected = true }

// Verify deterministic hit rects on boot
match searchBoxRect m with
| Some r -> check "search box hit rect positive" (r.W > 200 && r.H >= 30)
| None -> check "search box hit rect exists" false

match card0ActionRect m with
| Some r -> check "card0 action rect positive" (r.W >= 80 && r.H >= 30)
| None -> check "card0 action rect exists" false

// ---------------------------------------------------------------------------
// 2. Category filter tabs
// ---------------------------------------------------------------------------
let mFlatpak, _ = update m (SetFilter FilterFlatpak)
let fpItems = filteredItems mFlatpak
check "Flatpak tab shows only Flathub" (fpItems.Length >= 7 && fpItems |> Array.forall (fun i -> i.Origin = "Flathub"))

let mNative, _ = update m (SetFilter FilterNative)
let natItems = filteredItems mNative
checkEq "Native tab shows 3 Packages/1 apps" natItems.Length 3
check "Native tab all Packages/1" (natItems |> Array.forall (fun i -> i.Origin = "Packages/1"))

let mInst, _ = update m (SetFilter FilterInstalled)
let instItems = filteredItems mInst
check "Installed tab excludes GNOME Calculator initially" (not (instItems |> Array.exists (fun i -> i.AppId = "org.gnome.Calculator")))

// ---------------------------------------------------------------------------
// 3. Search bar typing + live filtering ("calc" -> org.gnome.Calculator)
// ---------------------------------------------------------------------------
let sx, sy = rectCenter (searchBoxRect m).Value
let m1, _ = update m (Click(sx, sy))
check "clicking search box focuses it" m1.SearchFocused

let mutable ms = m1
let mutable lastActions : UiAction list = []
for ch in "calc" do
    let mn, acts = update ms (TypeChar ch)
    ms <- mn
    lastActions <- acts
checkEq "typing calc yields query calc" ms.Query "calc"
checkEq "last search action is SearchStore calc" lastActions [ SearchStore "calc" ]

let calcFiltered = filteredItems ms
check "filtered calc contains org.gnome.Calculator" (calcFiltered |> Array.exists (fun i -> i.AppId = "org.gnome.Calculator"))

match dispatchArgs store "store_search" [| ms.Query |] with
| Ok raw ->
    let fromRpc = parseCatalogResponse raw
    check "RPC store_search calc returns org.gnome.Calculator" (fromRpc |> Array.exists (fun i -> i.AppId = "org.gnome.Calculator"))
    ms <- { ms with Items = fromRpc }
| Err e ->
    check (sprintf "RPC store_search calc error %s" e) false

// Check backspace + clear
let mBs, bsActs = update ms Backspace
checkEq "backspace updates query" mBs.Query "cal"
checkEq "backspace emits SearchStore cal" bsActs [ SearchStore "cal" ]
let mClr, clrActs = update mBs ClearSearch
checkEq "clear empties query" mClr.Query ""
checkEq "clear emits SearchStore empty" clrActs [ SearchStore "" ]

// ---------------------------------------------------------------------------
// 4. Install flow over LinuxRun/1 dispatchArgs -> button transitions to Open
// ---------------------------------------------------------------------------
let calcHits0, _ = layoutAndRender ms
let installHit = calcHits0 |> List.tryFind (fun h -> h.Target = HitInstall "org.gnome.Calculator")
check "Calculator shows Install button before install" installHit.IsSome

let ix, iy = rectCenter installHit.Value.Rect
let mAfterInst, instActs = update ms (Click(ix, iy))
checkEq "clicking Install emits InstallApp" instActs [ InstallApp "org.gnome.Calculator" ]

match dispatchArgs store "store_install" [| "org.gnome.Calculator" |] with
| Ok resp -> check "store_install succeeded" (resp.Contains("installed\torg.gnome.Calculator"))
| Err e -> check (sprintf "store_install failed: %s" e) false

check "store.Flatpaks now contains org.gnome.Calculator"
    ((listFlatpaks store) |> Array.exists (fun f -> f.AppId = "org.gnome.Calculator" && f.Profiles.[0].ProfileId = "default"))

let instHitsAfter, _ = layoutAndRender mAfterInst
let openHit = instHitsAfter |> List.tryFind (fun h -> h.Target = HitOpen "org.gnome.Calculator")
let removeHit = instHitsAfter |> List.tryFind (fun h -> h.Target = HitUninstall "org.gnome.Calculator")
check "button transitions to Open after install" openHit.IsSome
check "Remove button appears after install" removeHit.IsSome

// ---------------------------------------------------------------------------
// 5. Open flow (flatpak_run + AppManager profile mapping)
// ---------------------------------------------------------------------------
let ox, oy = rectCenter openHit.Value.Rect
let _, openActs = update mAfterInst (Click(ox, oy))
checkEq "clicking Open emits OpenApp" openActs [ OpenApp("org.gnome.Calculator", "Flathub") ]

match dispatchArgs store "flatpak_run" [| "org.gnome.Calculator" |] with
| Ok resp -> check "flatpak_run succeeded" (resp.StartsWith("launched\torg.gnome.Calculator\tdefault\t"))
| Err e -> check (sprintf "flatpak_run failed: %s" e) false

checkEq "AppManager profile for Calculator" (appManagerProfileFor "org.gnome.Calculator" "Flathub") "flatpak:org.gnome.Calculator"
checkEq "AppManager profile for Notes" (appManagerProfileFor "rbt.os.Notes" "Packages/1") "pkg-notes"
checkEq "AppManager profile for Dinah REPL" (appManagerProfileFor "rbt.os.DinahRepl" "Packages/1") "dinah-repl"
checkEq "AppManager profile for Linux Mgr" (appManagerProfileFor "rbt.os.LinuxMgr" "Packages/1") "linux-mgr"

// Uninstall round-trip
let ux, uy = rectCenter removeHit.Value.Rect
let mAfterRem, remActs = update mAfterInst (Click(ux, uy))
checkEq "clicking Remove emits UninstallApp" remActs [ UninstallApp "org.gnome.Calculator" ]
match dispatchArgs store "store_uninstall" [| "org.gnome.Calculator" |] with
| Ok resp -> checkEq "store_uninstall ok" resp "uninstalled\torg.gnome.Calculator"
| Err e -> check (sprintf "store_uninstall failed: %s" e) false
let remHits, _ = layoutAndRender mAfterRem
check "button transitions back to Install after remove" (remHits |> List.exists (fun h -> h.Target = HitInstall "org.gnome.Calculator"))

// ---------------------------------------------------------------------------
// 6. Interactive GNOME Calculator hit-test & math (7 + 5 = 12)
// ---------------------------------------------------------------------------
let mutable calc = calcInitialModel ()
checkEq "calc initial display" calc.Display "0"

let clickCalcKey (key: string) =
    match calcKeyRect calc key with
    | None -> check (sprintf "calc key %s hit rect missing" key) false
    | Some r ->
        let cx, cy = rectCenter r
        match calcHitTest calc cx cy with
        | Some hitKey ->
            checkEq (sprintf "calc hit key %s" key) hitKey key
            calc <- calcPress calc hitKey
        | None -> check (sprintf "calc hitTest missed %s" key) false

clickCalcKey "7"
checkEq "calc after 7" calc.Display "7"
clickCalcKey "+"
clickCalcKey "5"
checkEq "calc after 5" calc.Display "5"
clickCalcKey "="
checkEq "calc 7 + 5 = 12" calc.Display "12"

clickCalcKey "*"
clickCalcKey "3"
clickCalcKey "="
checkEq "calc 12 * 3 = 36" calc.Display "36"

clickCalcKey "-"
clickCalcKey "6"
clickCalcKey "="
checkEq "calc 36 - 6 = 30" calc.Display "30"

clickCalcKey "/"
clickCalcKey "5"
clickCalcKey "="
checkEq "calc 30 / 5 = 6" calc.Display "6"

clickCalcKey "/"
clickCalcKey "0"
clickCalcKey "="
checkEq "calc divide by zero shows Err" calc.Display "Err"

clickCalcKey "C"
checkEq "calc clear resets to 0" calc.Display "0"

printfn "test_app_store_app: %d passed, %d failed" passed failed
if failed > 0 then exit 1
