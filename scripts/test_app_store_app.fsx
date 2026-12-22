#load "../user/linux/LinuxCompartments.fs"
#load "../user/apps/AppStoreApp.fs"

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

let rectsOverlap (a: Rect) (b: Rect) : bool =
    a.W > 0 && a.H > 0 && b.W > 0 && b.H > 0
    && a.X < b.X + b.W && a.X + a.W > b.X
    && a.Y < b.Y + b.H && a.Y + a.H > b.Y

let checkLayoutInvariants (label: string) (m: Model) =
    let hits, cmds = layoutAndRender m
    let w = max 480 m.WinW
    let h = max 360 m.WinH

    // Clear color is classic Tk 8.6 #D9D9D9
    match cmds with
    | Clear col :: _ -> checkEq (label + ": clear color #D9D9D9") col 0xD9D9D9
    | _ -> check (label + ": first cmd is Clear") false

    // Crisp 12px-13px text sizes everywhere (zero blurry micro-text)
    let mutable badSizes = 0
    let mutable textCount = 0
    let mutable badColors = 0
    for c in cmds do
        match c with
        | Text(_, _, sz, _, fg, _) ->
            textCount <- textCount + 1
            if sz < 12 || sz > 13 then
                badSizes <- badSizes + 1
                eprintfn "  BAD TEXT SIZE [%s] size=%d" label sz
            if fg = 0x2563EB || fg = 0x16A34A || fg = 0x3B82F6 then
                badColors <- badColors + 1
        | FillRect(_, col)
        | BevelButton(_, col, _, _, _)
        | SunkenBevel(_, col)
        | SunkenCell(_, col)
        | BorderBox(_, col, _) ->
            // Zero dark slate sidebar or bright blue/green flat buttons
            if col = 0x0F172A || col = 0x2563EB || col = 0x16A34A || col = 0x7C3AED || col = 0xEA580C then
                badColors <- badColors + 1
                eprintfn "  FORBIDDEN COLOR [%s] 0x%06X" label col
        | _ -> ()
    check (label + ": has text cmds") (textCount > 0)
    checkEq (label + ": all text sizes in 12..13px") badSizes 0
    checkEq (label + ": zero modern/rainbow colors") badColors 0

    // All hit boxes within window bounds & non-overlapping
    let mutable oob = 0
    for hb in hits do
        let r = hb.Rect
        if r.W <= 0 || r.H <= 0 || r.X < 0 || r.Y < 0 || r.X + r.W > w || r.Y + r.H > h then
            oob <- oob + 1
            eprintfn "  OOB HIT [%s] %A %A (win %dx%d)" label hb.Target r w h
    checkEq (label + ": all hit boxes in bounds") oob 0

    let arr = List.toArray hits
    let mutable ov = 0
    for i = 0 to arr.Length - 1 do
        for j = i + 1 to arr.Length - 1 do
            if rectsOverlap arr.[i].Rect arr.[j].Rect then
                ov <- ov + 1
                eprintfn "  OVERLAP [%s] %A %A <-> %A %A" label arr.[i].Target arr.[i].Rect arr.[j].Target arr.[j].Rect
    checkEq (label + ": zero overlapping hit boxes") ov 0

    // Determinism
    let hits2, cmds2 = layoutAndRender m
    checkEq (label + ": deterministic hits") hits hits2
    checkEq (label + ": deterministic cmds") cmds cmds2

// ---------------------------------------------------------------------------
// 1. Classic Tk 8.6 layout & catalog load via LinuxRun/1 dispatchArgs
// ---------------------------------------------------------------------------
let store = createStore ()
let rawAll =
    match dispatchArgs store "store_search" [| "" |] with
    | Ok s -> s
    | Err e -> failwithf "store_search failed: %s" e

let parsedAll = parseCatalogResponse rawAll
check "catalog loaded >= 10 apps" (parsedAll.Length >= 10)
checkEq "first row is GNOME Calculator" parsedAll.[0].AppId "org.gnome.Calculator"
check "GNOME Calculator starts NOT installed" (not parsedAll.[0].Installed)

let m0 = initialModel StoreWinW StoreWinH
check "initial model is not RpcConnected (honest offline state)" (not m0.RpcConnected)
checkLayoutInvariants "default 860x580" m0
checkLayoutInvariants "compact 480x360" (initialModel 480 360)

let mutable m = applyCatalogReply m0 rawAll
check "applyCatalogReply sets RpcConnected" m.RpcConnected
check "applyCatalogReply StatusOk" m.StatusOk
checkLayoutInvariants "live 860x580" m

// Verify deterministic hit rects on boot
match searchBoxRect m with
| Some r -> check "search box hit rect positive" (r.W > 200 && r.H >= 24)
| None -> check "search box hit rect exists" false

match card0ActionRect m with
| Some r -> check "card0 action rect positive" (r.W >= 70 && r.H >= 24)
| None -> check "card0 action rect exists" false

// ---------------------------------------------------------------------------
// 2. Category filter tabs (clicking rendered Tk 3D tabs)
// ---------------------------------------------------------------------------
let hits0, _ = layoutAndRender m
let clickTab (fid: int) (label: string) =
    let hb = hits0 |> List.tryFind (fun h -> h.Target = HitFilter fid)
    check (sprintf "tab %s exists" label) hb.IsSome
    let cx, cy = rectCenter hb.Value.Rect
    let mn, _ = update m (Click(cx, cy))
    mn

let mFlatpak = clickTab FilterFlatpak "Flatpak"
let fpItems = filteredItems mFlatpak
check "Flatpak tab shows only Flathub" (fpItems.Length >= 7 && fpItems |> Array.forall (fun i -> i.Origin = "Flathub"))
checkLayoutInvariants "Flatpak tab" mFlatpak

let mNative = clickTab FilterNative "Native"
let natItems = filteredItems mNative
checkEq "Native tab shows 3 Packages/1 apps" natItems.Length 3
check "Native tab all Packages/1" (natItems |> Array.forall (fun i -> i.Origin = "Packages/1"))

let mInst = clickTab FilterInstalled "Installed"
let instItems = filteredItems mInst
check "Installed tab excludes GNOME Calculator initially" (not (instItems |> Array.exists (fun i -> i.AppId = "org.gnome.Calculator")))

// ---------------------------------------------------------------------------
// 3. Search bar focus, typing, Search button, Backspace, Clear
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

let sBtnHit = hits0 |> List.tryFind (fun h -> h.Target = HitSearchBtn)
check "Search button exists" sBtnHit.IsSome
let sbx, sby = rectCenter sBtnHit.Value.Rect
let _, sBtnActs = update ms (Click(sbx, sby))
checkEq "clicking Search emits SearchStore calc" sBtnActs [ SearchStore "calc" ]

match dispatchArgs store "store_search" [| ms.Query |] with
| Ok raw ->
    let fromRpc = parseCatalogResponse raw
    check "RPC store_search calc returns org.gnome.Calculator" (fromRpc |> Array.exists (fun i -> i.AppId = "org.gnome.Calculator"))
    ms <- applyCatalogReply ms raw
| Err e ->
    check (sprintf "RPC store_search calc error %s" e) false

// Check backspace + clear button
let mBs, bsActs = update ms Backspace
checkEq "backspace updates query" mBs.Query "cal"
checkEq "backspace emits SearchStore cal" bsActs [ SearchStore "cal" ]

let clrHit = hits0 |> List.tryFind (fun h -> h.Target = HitSearchClear)
check "Clear button exists" clrHit.IsSome
let clx, cly = rectCenter clrHit.Value.Rect
let mClr, clrActs = update mBs (Click(clx, cly))
checkEq "Clear button empties query" mClr.Query ""
checkEq "Clear button emits SearchStore empty" clrActs [ SearchStore "" ]

// Check hover/pressed bevel state transitions
let _, _ = update m (PointerMove(sbx, sby))
let mPress, _ = update m (Click(sbx, sby))
checkEq "clicking Search records PressedTarget" mPress.PressedTarget (Some HitSearchBtn)
let mRel, _ = update mPress PointerUp
checkEq "PointerUp clears PressedTarget" mRel.PressedTarget None

// ---------------------------------------------------------------------------
// 4. Honest Install / Error flow (never fakes success before RPC reply)
// ---------------------------------------------------------------------------
let calcHits0, _ = layoutAndRender ms
let installHit = calcHits0 |> List.tryFind (fun h -> h.Target = HitInstall "org.gnome.Calculator")
check "Calculator shows Install button before install" installHit.IsSome

let ix, iy = rectCenter installHit.Value.Rect
let mPendingInst, instActs = update ms (Click(ix, iy))
checkEq "clicking Install emits InstallApp" instActs [ InstallApp "org.gnome.Calculator" ]
check "Install does NOT optimistically flip Installed before RPC reply"
    (not (mPendingInst.Items |> Array.find (fun i -> i.AppId = "org.gnome.Calculator")).Installed)

// Simulated RPC error keeps Installed = false and sets StatusOk = false
let mInstErr = applyRpcError mPendingInst "store_install" -5
check "applyRpcError sets StatusOk = false" (not mInstErr.StatusOk)
check "applyRpcError message includes code" (mInstErr.StatusText.Contains("-5"))
check "error does not flip Installed"
    (not (mInstErr.Items |> Array.find (fun i -> i.AppId = "org.gnome.Calculator")).Installed)

// Real LinuxRun/1 store_install reply
let mAfterInst =
    match dispatchArgs store "store_install" [| "org.gnome.Calculator" |] with
    | Ok resp ->
        check "store_install succeeded" (resp.Contains("installed\torg.gnome.Calculator"))
        applyInstallReply mPendingInst "org.gnome.Calculator" resp
    | Err e ->
        check (sprintf "store_install failed: %s" e) false
        mPendingInst

check "store.Flatpaks now contains org.gnome.Calculator"
    ((listFlatpaks store) |> Array.exists (fun f -> f.AppId = "org.gnome.Calculator" && f.Profiles.[0].ProfileId = "default"))

let instHitsAfter, _ = layoutAndRender mAfterInst
let openHit = instHitsAfter |> List.tryFind (fun h -> h.Target = HitOpen "org.gnome.Calculator")
let removeHit = instHitsAfter |> List.tryFind (fun h -> h.Target = HitUninstall "org.gnome.Calculator")
check "button transitions to Open after RPC install" openHit.IsSome
check "Remove button appears after RPC install" removeHit.IsSome

// ---------------------------------------------------------------------------
// 5. Open flow (real flatpak_run CapRpc, ZERO fake flatpak:* AppManager profiles)
// ---------------------------------------------------------------------------
let ox, oy = rectCenter openHit.Value.Rect
let mPendingOpen, openActs = update mAfterInst (Click(ox, oy))
checkEq "clicking Open emits OpenApp" openActs [ OpenApp("org.gnome.Calculator", "Flathub") ]

match dispatchArgs store "flatpak_run" [| "org.gnome.Calculator" |] with
| Ok resp ->
    check "flatpak_run succeeded" (resp.StartsWith("launched\torg.gnome.Calculator\tdefault\t"))
    let mOpened = applyOpenReply mPendingOpen "org.gnome.Calculator" resp
    check "Open displays real LinuxRun/1 reply" (mOpened.StatusText = resp)
    check "Open sets StatusOk = true on real reply" mOpened.StatusOk
| Err e ->
    check (sprintf "flatpak_run failed: %s" e) false

let mOpenErr = applyRpcDisconnected mPendingOpen "flatpak_run"
check "disconnected flatpak_run sets StatusOk = false" (not mOpenErr.StatusOk)
check "disconnected flatpak_run sets RpcConnected = false" (not mOpenErr.RpcConnected)
check "disconnected flatpak_run mentions disconnected" (mOpenErr.StatusText.Contains("disconnected"))

// Zero fake flatpak:* AppManager profiles; native Packages/1 map to real profiles
checkEq "Flathub app has NO fake AppManager profile" (appManagerProfileFor "org.gnome.Calculator" "Flathub") ""
checkEq "GIMP Flathub app has NO fake AppManager profile" (appManagerProfileFor "org.gimp.GIMP" "Flathub") ""
checkEq "AppManager profile for Notes" (appManagerProfileFor "rbt.os.Notes" "Packages/1") "pkg-notes"
checkEq "AppManager profile for Dinah REPL" (appManagerProfileFor "rbt.os.DinahRepl" "Packages/1") "dinah-repl"
checkEq "AppManager profile for Linux Mgr" (appManagerProfileFor "rbt.os.LinuxMgr" "Packages/1") "linux-mgr"

// ---------------------------------------------------------------------------
// 6. Honest Remove (uninstall) & Error flow
// ---------------------------------------------------------------------------
let ux, uy = rectCenter removeHit.Value.Rect
let mPendingRem, remActs = update mAfterInst (Click(ux, uy))
checkEq "clicking Remove emits UninstallApp" remActs [ UninstallApp "org.gnome.Calculator" ]
check "Remove does NOT optimistically flip Installed before RPC reply"
    (mPendingRem.Items |> Array.find (fun i -> i.AppId = "org.gnome.Calculator")).Installed

let mAfterRem =
    match dispatchArgs store "store_uninstall" [| "org.gnome.Calculator" |] with
    | Ok resp ->
        checkEq "store_uninstall ok" resp "uninstalled\torg.gnome.Calculator"
        applyUninstallReply mPendingRem "org.gnome.Calculator" resp
    | Err e ->
        check (sprintf "store_uninstall failed: %s" e) false
        mPendingRem

let remHits, _ = layoutAndRender mAfterRem
check "button transitions back to Install after RPC remove" (remHits |> List.exists (fun h -> h.Target = HitInstall "org.gnome.Calculator"))

// ---------------------------------------------------------------------------
// 7. Update All & Pagination (Prev / Next)
// ---------------------------------------------------------------------------
let updHit = hits0 |> List.tryFind (fun h -> h.Target = HitUpdateAll)
check "Update All button exists" updHit.IsSome
let upx, upy = rectCenter updHit.Value.Rect
let mUpd, updActs = update m (Click(upx, upy))
checkEq "Update All emits UpdateAllApps" updActs [ UpdateAllApps ]
let mUpdOk = applyUpdateReply mUpd "0 updates pending"
checkEq "Update All displays real reply" mUpdOk.StatusText "0 updates pending"
check "Update All reply StatusOk" mUpdOk.StatusOk

let nextHit = hits0 |> List.tryFind (fun h -> h.Target = HitScrollNext)
check "Next pagination button exists for 11 apps" nextHit.IsSome
let nx, ny = rectCenter nextHit.Value.Rect
let mPage2, _ = update m (Click(nx, ny))
checkEq "Next increments ScrollRow to 1" mPage2.ScrollRow 1
let mBack, _ = update mPage2 (Key(KeyUp, false))
checkEq "KeyUp decrements ScrollRow back to 0" mBack.ScrollRow 0

// ---------------------------------------------------------------------------
// 8. Real streaming PTY install progress bar helpers & Tk 8.6 rendering
// ---------------------------------------------------------------------------
let mProg0 = beginInstallProgress m "org.gimp.GIMP"
checkEq "beginInstallProgress sets active" mProg0.InstallActive (Some "org.gimp.GIMP")
checkEq "beginInstallProgress starts at 0%" mProg0.InstallPercent 0
let mProg42, pDone42, pRc42 = applyInstallPollReply mProg0 "42\t0\t0\t42% 43.1 MB/102.6 MB 18.4 MB/s"
checkEq "poll 42% pct" mProg42.InstallPercent 42
check "poll 42% not done" (not pDone42)
checkEq "poll 42% rc" pRc42 0
let _, progCmds = layoutAndRender mProg42
let hasProgFill =
    progCmds |> List.exists (function
        | FillRect(r, col) when col = ColProgFill && r.W > 50 && r.H >= 10 -> true
        | _ -> false)
check "layoutAndRender emits scaled ColProgFill bar during install" hasProgFill
let mProg100, pDone100, pRc100 = applyInstallPollReply mProg42 "100\t1\t0\tInstalled"
checkEq "poll 100% pct" mProg100.InstallPercent 100
check "poll 100% done" pDone100
checkEq "poll 100% rc" pRc100 0
let mProgDone = finishInstallProgress mProg100
check "finishInstallProgress clears active" mProgDone.InstallActive.IsNone
let mGimpInst = markItemInstalled mProgDone "org.gimp.GIMP"
check "markItemInstalled flips matching item without extra search"
    (mGimpInst.Items |> Array.forall (fun i -> if i.AppId = "org.gimp.GIMP" then i.Installed else i.Installed = (mProgDone.Items |> Array.find (fun j -> j.AppId = i.AppId)).Installed))
let mMarkHit = markItemInstalled m "org.gnome.Calculator"
check "markItemInstalled flips Calculator to Installed=true"
    (mMarkHit.Items |> Array.find (fun i -> i.AppId = "org.gnome.Calculator")).Installed

printfn "test_app_store_app: %d passed, %d failed" passed failed
if failed > 0 then exit 1
