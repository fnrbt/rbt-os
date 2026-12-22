#load "../user/linux/LinuxCompartments.fs"
#load "../user/apps/LinuxManagerApp.fs"

open System
open LinuxManagerApp

let mutable passed = 0
let mutable failed = 0

let assertTrue (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let assertEq (name: string) (expected: 'a) (actual: 'a) =
    if expected = actual then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s (expected=%A actual=%A)" name expected actual

let centerOf (r: Rect) : int * int =
    r.X + r.W / 2, r.Y + r.H / 2

let findHit (m: Model) (target: HitTarget) : HitBox option =
    hitBoxes m |> List.tryFind (fun h -> h.Target = target)

let clickTarget (m: Model) (target: HitTarget) : Model * UiAction list =
    match findHit m target with
    | None ->
        assertTrue (sprintf "hit box exists for %A" target) false
        m, []
    | Some hb ->
        let cx, cy = centerOf hb.Rect
        let hit = hitTest m cx cy
        assertEq (sprintf "hitTest center matches %A" target) (Some target) (hit |> Option.map (fun h -> h.Target))
        update m (Click(cx, cy))

let checkNoOverlapsAndBounds (label: string) (m: Model) =
    let hits = hitBoxes m
    let w = max 320 m.WinW
    let h = max 240 m.WinH
    let mutable badBounds = 0
    for hb in hits do
        let r = hb.Rect
        if r.W <= 0 || r.H <= 0 || r.X < 0 || r.Y < 0 || r.X + r.W > w || r.Y + r.H > h then
            badBounds <- badBounds + 1
            printfn "  OUT-OF-BOUNDS [%s] %A rect=%A win=%dx%d" label hb.Target r w h
    assertEq (label + ": all hit boxes in bounds") 0 badBounds

    let arr = List.toArray hits
    let mutable overlaps = 0
    for i = 0 to arr.Length - 1 do
        for j = i + 1 to arr.Length - 1 do
            if rectsOverlap arr.[i].Rect arr.[j].Rect then
                overlaps <- overlaps + 1
                printfn "  OVERLAP [%s] %A %A <-> %A %A" label arr.[i].Target arr.[i].Rect arr.[j].Target arr.[j].Rect
    assertEq (label + ": zero overlapping hit boxes") 0 overlaps

    let cmds = renderCommands m
    assertTrue (label + ": non-empty render cmds") (cmds.Length > 10)
    let mutable badCmdRects = 0
    for cmd in cmds do
        match cmd with
        | FillRect(r, _)
        | BevelFrame(r, _, _, _, _)
        | SunkenPane(r, _)
        | SunkenCell(r, _)
        | Swatch(r, _, _) ->
            if r.W < 0 || r.H < 0 then badCmdRects <- badCmdRects + 1
        | EtchedHLine(_, _, lw) ->
            if lw < 0 then badCmdRects <- badCmdRects + 1
        | _ -> ()
    assertEq (label + ": zero negative render rect dimensions") 0 badCmdRects

    // Determinism check
    let cmds2 = renderCommands m
    assertEq (label + ": deterministic render commands") cmds cmds2

// ============================================================================
// 1. Classic Tk palette, hex colors, and layout non-overlap across viewports
// ============================================================================

let m780 = initialModel 780 520
assertEq "initial clear color is #D9D9D9" (Clear 0xD9D9D9) (List.head (renderCommands m780))
assertEq "red hex" 0xC93B3B (colorHex Red)
assertEq "orange hex" 0xD97724 (colorHex Orange)
assertEq "amber hex" 0xC89D1A (colorHex Amber)
assertEq "green hex" 0x2E8B57 (colorHex Green)
assertEq "blue hex" 0x2B6CB0 (colorHex Blue)
assertEq "purple hex" 0x7B4EA3 (colorHex Purple)
assertEq "gray hex" 0x5A626A (colorHex Gray)

for (w, h) in [ (780, 520); (480, 360) ] do
    let m0 = initialModel w h
    checkNoOverlapsAndBounds (sprintf "Tab0 %dx%d" w h) m0
    let m1, _ = update m0 (SetTab TabFlatpaks)
    checkNoOverlapsAndBounds (sprintf "Tab1 %dx%d" w h) m1
    let m1p, _ = clickTarget m1 HitFlatpakPortalGrants
    checkNoOverlapsAndBounds (sprintf "Tab1+drawer %dx%d" w h) m1p
    let m2, _ = update m0 (SetTab TabPodman)
    checkNoOverlapsAndBounds (sprintf "Tab2 %dx%d" w h) m2

// Smallest supported viewport smoke test (no crash, valid non-negative cmds)
for tab in [ TabCompartments; TabFlatpaks; TabPodman ] do
    let mSmall = fst (update (initialModel 320 240) (SetTab tab))
    let cmds = renderCommands mSmall
    assertTrue (sprintf "320x240 tab %d renders without crash" tab) (cmds.Length > 5)
    let negCount =
        cmds |> List.sumBy (function
            | FillRect(r, _) | BevelFrame(r, _, _, _, _) | SunkenPane(r, _) | SunkenCell(r, _) | Swatch(r, _, _) ->
                if r.W < 0 || r.H < 0 then 1 else 0
            | EtchedHLine(_, _, lw) -> if lw < 0 then 1 else 0
            | _ -> 0)
    assertEq (sprintf "320x240 tab %d zero negative dims" tab) 0 negCount

// ============================================================================
// 2. All 3 tabs via hit-testing + classic content checks
// ============================================================================

let mTab1, aTab1 = clickTarget m780 (HitTab TabFlatpaks)
assertEq "switch to Flatpaks tab" TabFlatpaks mTab1.ActiveTab
assertEq "tab switch emits no action" [] aTab1

let mTab2, aTab2 = clickTarget mTab1 (HitTab TabPodman)
assertEq "switch to Podman tab" TabPodman mTab2.ActiveTab
assertEq "tab2 switch emits no action" [] aTab2
let hasCokernelText =
    renderCommands mTab2
    |> List.exists (function Text(_, _, _, _, _, s) -> s.Contains("Podman + Flatpak immutable service") | _ -> false)
assertTrue "Podman tab shows co-kernel status label" hasCokernelText

let mOpenC, aOpenC = clickTarget mTab2 HitOpenContainers
assertEq "Open Containers/1 emits OpenContainersApp" [ OpenContainersApp ] aOpenC
assertTrue "Open Containers/1 status ok" mOpenC.StatusOk

let mBack0, _ = clickTarget mTab2 (HitTab TabCompartments)
assertEq "switch back to Compartments tab" TabCompartments mBack0.ActiveTab

// ============================================================================
// 3. Compartment CRUD + Co-kernel guards + Start/Stop + Rollback
// ============================================================================

let startCount = m780.Compartments.Length
let mNewP, aNewP = clickTarget m780 HitCreatePersistent
assertEq "CreatePersistent action" [ CreatePersistent ] aNewP
assertEq "persistent added" (startCount + 1) mNewP.Compartments.Length
match selectedCompartment mNewP with
| Some c ->
    assertEq "new comp is Persistent" Persistent c.Mode
    assertTrue "new persistent ForceSsd locked ON" c.ForceSsd
    assertEq "new comp starts stopped" false c.Running
| None -> assertTrue "new persistent selected" false

let mNewE, aNewE = clickTarget mNewP HitCreateEphemeral
assertEq "CreateEphemeral action" [ CreateEphemeral ] aNewE
assertEq "ephemeral added" (startCount + 2) mNewE.Compartments.Length
match selectedCompartment mNewE with
| Some c ->
    assertEq "new comp is Ephemeral" Ephemeral c.Mode
    assertTrue "new ephemeral ForceSsd locked ON" c.ForceSsd
| None -> assertTrue "new ephemeral selected" false

// Rollback guarded on Ephemeral
let mRollE, aRollE = clickTarget mNewE HitRollback
assertEq "rollback on ephemeral blocked" [] aRollE
assertEq "rollback button disabled on ephemeral" (Some false) (findHit mNewE HitRollback |> Option.map (fun h -> h.Enabled))
assertTrue "rollback guard status not ok" (not mRollE.StatusOk)

// Start & Stop on new ephemeral
let eid = mNewE.SelectedCompId
let mStarted, aStarted = clickTarget mNewE HitStartStop
assertEq "start emits StartCompartment" [ StartCompartment eid ] aStarted
assertEq "button label flips to Stop" (Some "Stop") (findHit mStarted HitStartStop |> Option.map (fun h -> h.Label))
let mStopped, aStopped = clickTarget mStarted HitStartStop
assertEq "stop emits StopCompartment" [ StopCompartment eid ] aStopped
assertEq "button label flips to Start" (Some "Start") (findHit mStopped HitStartStop |> Option.map (fun h -> h.Label))

// Delete non-co-kernel
let mAfterDel, aAfterDel = clickTarget mStopped HitDelete
assertEq "delete emits DeleteCompartment" [ DeleteCompartment eid ] aAfterDel
assertEq "compartment removed" (startCount + 1) mAfterDel.Compartments.Length

// Rollback allowed on Persistent
let mSelPersist, _ = clickTarget m780 (HitCompartmentRow 2)
let mRolled, aRolled = clickTarget mSelPersist HitRollback
assertEq "rollback on persistent emits RollbackCompartment" [ RollbackCompartment 2 ] aRolled
assertTrue "rollback persistent status ok" mRolled.StatusOk

// Co-kernel guards: cannot delete, cannot rollback, cannot stop!
let mCo, _ = clickTarget m780 (HitCompartmentRow 1)
assertEq "co-kernel Delete disabled" (Some false) (findHit mCo HitDelete |> Option.map (fun h -> h.Enabled))
assertEq "co-kernel Rollback disabled" (Some false) (findHit mCo HitRollback |> Option.map (fun h -> h.Enabled))
assertEq "co-kernel StartStop disabled" (Some false) (findHit mCo HitStartStop |> Option.map (fun h -> h.Enabled))
let mCoDel, aCoDel = clickTarget mCo HitDelete
assertEq "co-kernel delete emits no action" [] aCoDel
assertEq "co-kernel still present" mCo.Compartments.Length mCoDel.Compartments.Length
assertTrue "co-kernel delete sets error status" (not mCoDel.StatusOk)
let mCoRoll, aCoRoll = clickTarget mCo HitRollback
assertEq "co-kernel rollback emits no action" [] aCoRoll
let mCoStop, aCoStop = clickTarget mCo HitStartStop
assertEq "co-kernel stop emits no action" [] aCoStop

// ============================================================================
// 4. All 7 enforced accent color swatches
// ============================================================================

let mutable mCol = m780
for col in allColors do
    let mNext, acts = clickTarget mCol (HitColorSwatch col)
    assertEq (sprintf "swatch %A emits SetMarkingColor" col) [ SetMarkingColor(2, col) ] acts
    assertEq (sprintf "swatch %A updates model" col) (Some col) (selectedCompartment mNext |> Option.map (fun c -> c.Color))
    mCol <- mNext

// ============================================================================
// 5. Shared /nix/store + all 8 Nix toolchains + SyncNixClosures
// ============================================================================

let expectedToolchains = [ "core-cli"; "gcc-clang"; "rust"; "python"; "node"; "go"; "firefox"; "libreoffice" ]
let comp2 = (selectedCompartment m780).Value
assertEq "8 nix toolchains present" expectedToolchains (comp2.Toolchains |> Array.map (fun t -> t.Id) |> Array.toList)

let cacheTextExists (sub: string) (m: Model) =
    renderCommands m |> List.exists (function Text(_, _, _, _, _, s) -> s.Contains(sub) | _ -> false)
assertTrue "cached status shown" (cacheTextExists "cached" m780)
assertTrue "fetch via Podman status shown" (cacheTextExists "fetch via Podman" m780)

let mShareOff, aShareOff = clickTarget m780 HitShareNix
assertEq "ToggleShareNix off" [ ToggleShareNix(2, false) ] aShareOff
let mShareOn, aShareOn = clickTarget mShareOff HitShareNix
assertEq "ToggleShareNix on" [ ToggleShareNix(2, true) ] aShareOn

let mutable mTc = mShareOn
for tcId in expectedToolchains do
    let before = ((selectedCompartment mTc).Value.Toolchains |> Array.find (fun t -> t.Id = tcId)).Enabled
    let mNext, acts = clickTarget mTc (HitToolchain tcId)
    assertEq (sprintf "toggle toolchain %s" tcId) [ ToggleToolchain(2, tcId, not before) ] acts
    let after = ((selectedCompartment mNext).Value.Toolchains |> Array.find (fun t -> t.Id = tcId)).Enabled
    assertEq (sprintf "toolchain %s flipped" tcId) (not before) after
    mTc <- mNext

// SyncNixClosures converts enabled FetchViaPodman toolchains to Cached
let mGoOn, _ = clickTarget m780 (HitToolchain "go")
let goBefore = ((selectedCompartment mGoOn).Value.Toolchains |> Array.find (fun t -> t.Id = "go")).Cache
assertEq "go starts FetchViaPodman" FetchViaPodman goBefore
let mSynced, aSynced = clickTarget mGoOn HitSyncNix
assertEq "Apply / Sync emits SyncNixClosures" [ SyncNixClosures 2 ] aSynced
let goAfter = ((selectedCompartment mSynced).Value.Toolchains |> Array.find (fun t -> t.Id = "go")).Cache
assertEq "go is Cached after sync" Cached goAfter

// ============================================================================
// 6. Network policy, Audio, Clipboard, VfsScope grant/revoke
// ============================================================================

let mNetOff, aNetOff = clickTarget m780 (HitNetPolicy NetOff)
assertEq "NetOff action" [ SetNetPolicy(2, NetOff) ] aNetOff
let mNetFull, aNetFull = clickTarget mNetOff (HitNetPolicy NetFull)
assertEq "NetFull action" [ SetNetPolicy(2, NetFull) ] aNetFull
let mNetAllow, aNetAllow = clickTarget mNetFull (HitNetPolicy NetAllowlist)
assertEq "NetAllowlist action" [ SetNetPolicy(2, NetAllowlist) ] aNetAllow

let mAudOff, aAudOff = clickTarget mNetAllow HitAudio
assertEq "Audio toggle off" [ ToggleAudio(2, false) ] aAudOff
let mCbOff, aCbOff = clickTarget mAudOff HitClipboard
assertEq "Clipboard toggle off" [ ToggleClipboard(2, false) ] aCbOff

let grantsBefore = (selectedCompartment m780).Value.VfsGrants.Length
let mGranted, aGranted = clickTarget m780 HitGrantVfs
assertEq "GrantVfs action emitted" 1 aGranted.Length
match aGranted with
| [ GrantVfs(2, path, true) ] -> assertTrue "grant path non-empty" (path.StartsWith("/shared/"))
| _ -> assertTrue "expected GrantVfs(2, _, true)" false
assertEq "grant count incremented" (grantsBefore + 1) (selectedCompartment mGranted).Value.VfsGrants.Length

let mSelG0, _ = clickTarget mGranted (HitVfsGrantRow 0)
let firstGrantId = (selectedCompartment mSelG0).Value.VfsGrants.[0].Id
let mRevoked, aRevoked = clickTarget mSelG0 HitRevokeVfs
assertEq "RevokeVfs emits selected grant id" [ RevokeVfs(2, firstGrantId) ] aRevoked
assertEq "grant count decremented" grantsBefore (selectedCompartment mRevoked).Value.VfsGrants.Length

// Revoking when empty is safely disabled & guarded
let mEmptyG, _ = clickTarget m780 (HitCompartmentRow 1)
assertEq "Revoke disabled when 0 grants" (Some false) (findHit mEmptyG HitRevokeVfs |> Option.map (fun h -> h.Enabled))
let mEmptyRev, aEmptyRev = clickTarget mEmptyG HitRevokeVfs
assertEq "Revoke empty emits no action" [] aEmptyRev
assertTrue "Revoke empty status not ok" (not mEmptyRev.StatusOk)

// ============================================================================
// 7. Flatpaks tab: Launch, New Profile, Reset Profile, Portal Grants
// ============================================================================

let mFp, _ = update m780 (SetTab TabFlatpaks)
let mFpRow1, _ = clickTarget mFp (HitFlatpakRow 1)
assertEq "select flatpak row 1" 1 mFpRow1.SelectedFlatpakIdx
let fp1 = (selectedFlatpak mFpRow1).Value

let mFpLaunch, aFpLaunch = clickTarget mFpRow1 HitFlatpakLaunch
assertEq "LaunchFlatpak emitted" [ LaunchFlatpak(fp1.AppId, fp1.ProfileId) ] aFpLaunch

let mFpNew, aFpNew = clickTarget mFpLaunch HitFlatpakNewProfile
assertEq "NewFlatpakProfile emitted" [ NewFlatpakProfile fp1.AppId ] aFpNew
let newProfId = (selectedFlatpak mFpNew).Value.ProfileId
assertTrue "new profile id differs" (newProfId <> fp1.ProfileId)

let mFpReset, aFpReset = clickTarget mFpNew HitFlatpakResetProfile
assertEq "ResetFlatpakProfile emitted" [ ResetFlatpakProfile(fp1.AppId, newProfId) ] aFpReset
assertEq "portal grants cleared after reset" 0 (selectedFlatpak mFpReset).Value.PortalGrants

let mFpPortals, _ = clickTarget mFpReset HitFlatpakPortalGrants
assertTrue "portal grants drawer opens" mFpPortals.PortalGrantsOpen
let mFpPortalsEsc, _ = update mFpPortals (Key(KeyEsc, false))
assertTrue "Esc closes portal grants drawer" (not mFpPortalsEsc.PortalGrantsOpen)

// ============================================================================
// 8. Keyboard shortcuts: 1/2/3 tabs, Up/Down selection, Enter, Tab+Space
// ============================================================================

let mk1, _ = update m780 (Key(Key2, false))
assertEq "Key2 switches to Flatpaks" TabFlatpaks mk1.ActiveTab
let mkDown, _ = update mk1 (Key(KeyDown, false))
assertEq "Down selects next flatpak" 1 mkDown.SelectedFlatpakIdx
let mkUp, _ = update mkDown (Key(KeyUp, false))
assertEq "Up selects prev flatpak" 0 mkUp.SelectedFlatpakIdx
let mkEnterFp, aEnterFp = update mkUp (Key(KeyEnter, false))
assertEq "Enter on Flatpaks launches app" [ LaunchFlatpak(m780.Flatpaks.[0].AppId, m780.Flatpaks.[0].ProfileId) ] aEnterFp
let mkTab3, _ = update mkEnterFp (Key(Key3, false))
assertEq "Key3 switches to Podman" TabPodman mkTab3.ActiveTab
let _, aEnterPm = update mkTab3 (Key(KeyEnter, false))
assertEq "Enter on Podman opens Containers/1" [ OpenContainersApp ] aEnterPm
let mkTab0, _ = update mkTab3 (Key(Key1, false))
assertEq "Key1 switches to Compartments" TabCompartments mkTab0.ActiveTab

// Up/Down on Compartments
let mcDown, _ = update m780 (Key(KeyDown, false))
assertEq "Down selects next compartment" 3 mcDown.SelectedCompId
let mcUp, _ = update mcDown (Key(KeyUp, false))
assertEq "Up selects prev compartment" 2 mcUp.SelectedCompId
let _, aEnterComp = update mcUp (Key(KeyEnter, false))
assertEq "Enter on running persistent stops it" [ StopCompartment 2 ] aEnterComp

// Space toggles focused checkbox (focus starts at 0 = ShareNix; Tab moves to 1 = core-cli)
let mSp0, aSp0 = update m780 (Key(KeySpace, false))
assertEq "Space at focus 0 toggles ShareNix" [ ToggleShareNix(2, false) ] aSp0
let mTabFocus, _ = update mSp0 (Key(KeyTab, false))
assertEq "Tab advances focus to 1" 1 mTabFocus.FocusIndex
let _, aSp1 = update mTabFocus (Key(KeySpace, false))
assertEq "Space at focus 1 toggles core-cli" [ ToggleToolchain(2, "core-cli", false) ] aSp1
let mShiftTab, _ = update mTabFocus (Key(KeyTab, true))
assertEq "Shift+Tab returns focus to 0" 0 mShiftTab.FocusIndex

// Pointer move hover & pointer up clear pressed state
let btnHb = (findHit m780 HitSyncNix).Value
let mHover, _ = update m780 (PointerMove(btnHb.Rect.X + 4, btnHb.Rect.Y + 4))
assertEq "hover updates" (Some HitSyncNix) mHover.HoverTarget
let mPressed, _ = update mHover (Click(btnHb.Rect.X + 4, btnHb.Rect.Y + 4))
assertEq "pressed set on click" (Some HitSyncNix) mPressed.PressedTarget
let mReleased, _ = update mPressed PointerUp
assertEq "pressed cleared on PointerUp" None mReleased.PressedTarget

// ============================================================================
// 9. End-to-end LinuxRun/1 CapRpc bridge: UI action -> encode -> Store mutation
// ============================================================================

let rpcStore = LinuxCompartments.createStore ()
LinuxCompartments.seedDefaultCompartments rpcStore

let runActionOnStore (prevM: Model) (nextM: Model) (acts: UiAction list) : LinuxCompartments.LrResult<string> list =
    [ for a in acts do
          match encodeLinuxRunAction prevM nextM a with
          | None -> ()
          | Some (methodName, payload) ->
              let args =
                  if isEmptyArgMethod methodName || payload.Length = 0 then [||]
                  else payload.Split('\t')
              yield LinuxCompartments.dispatchArgs rpcStore methodName args ]

let expectRpcOk (label: string) (results: LinuxCompartments.LrResult<string> list) =
    assertEq (label + ": single RPC emitted") 1 results.Length
    match results with
    | [ LinuxCompartments.Ok _ ] -> passed <- passed + 1
    | other ->
        failed <- failed + 1
        printfn "FAIL: %s expected Ok, got %A" label other

// Initial Flatpak profile IDs align with LinuxCompartments defaultFlatpaks ("default")
assertEq "firefox default profile id" "default" m780.Flatpaks.[0].ProfileId

// Create Persistent -> Start -> Stop -> Rollback -> Delete
let mr1, ar1 = clickTarget m780 HitCreatePersistent
expectRpcOk "create_persistent" (runActionOnStore m780 mr1 ar1)
assertTrue "persist-4 exists in Store" (LinuxCompartments.getCompartment rpcStore "persist-4").IsSome

let mr2, ar2 = clickTarget mr1 HitStartStop
expectRpcOk "start persist-4" (runActionOnStore mr1 mr2 ar2)
assertEq "persist-4 Running in Store" (Some LinuxCompartments.Running) (LinuxCompartments.getCompartment rpcStore "persist-4" |> Option.map (fun c -> c.State))

let mrRoll, arRoll = clickTarget mr2 HitRollback
expectRpcOk "rollback persist-4" (runActionOnStore mr2 mrRoll arRoll)
assertEq "persist-4 RolledBack in Store" (Some LinuxCompartments.RolledBack) (LinuxCompartments.getCompartment rpcStore "persist-4" |> Option.map (fun c -> c.State))

let mr3, ar3 = clickTarget mr2 HitStartStop
expectRpcOk "stop persist-4" (runActionOnStore mr2 mr3 ar3)
assertEq "persist-4 Stopped in Store" (Some LinuxCompartments.Stopped) (LinuxCompartments.getCompartment rpcStore "persist-4" |> Option.map (fun c -> c.State))

// Nix toolchain toggle + Sync over LinuxRun/1
let mrTc, arTc = clickTarget mr3 (HitToolchain "rust")
expectRpcOk "set_toolchains (rust on)" (runActionOnStore mr3 mrTc arTc)
let persistAfterTc = (LinuxCompartments.getCompartment rpcStore "persist-4").Value
assertTrue "rust in Store toolchains" (Array.exists ((=) "rust") persistAfterTc.Toolchains)

let mrShareOff, arShareOff = clickTarget mrTc HitShareNix
expectRpcOk "set_toolchains (shareNix off)" (runActionOnStore mrTc mrShareOff arShareOff)
assertEq "shareNix false in Store" false (LinuxCompartments.getCompartment rpcStore "persist-4").Value.ShareNix

let mrSync, arSync = clickTarget mrShareOff HitSyncNix
expectRpcOk "sync_nix_closures" (runActionOnStore mrShareOff mrSync arSync)
assertEq "rust Cached in Store after sync" (Some LinuxCompartments.Cached) (LinuxCompartments.findToolchain rpcStore "rust" |> Option.map (fun t -> t.CacheStatus))

// Marking color, Net policy, VFS grant & revoke over LinuxRun/1
let mrCol, arCol = clickTarget mrSync (HitColorSwatch Purple)
expectRpcOk "set_marking purple" (runActionOnStore mrSync mrCol arCol)
assertEq "marking RGB updated in Store" 0x7B4EA3u (LinuxCompartments.getCompartment rpcStore "persist-4").Value.Marking.AccentRgb

let mrNet, arNet = clickTarget mrCol (HitNetPolicy NetFull)
expectRpcOk "set_net full" (runActionOnStore mrCol mrNet arNet)
assertEq "net Full in Store" LinuxCompartments.Full (LinuxCompartments.getCompartment rpcStore "persist-4").Value.NetPolicy

let mrGr, arGr = clickTarget mrNet HitGrantVfs
expectRpcOk "grant_vfs" (runActionOnStore mrNet mrGr arGr)
assertEq "1 VFS grant in Store" 1 (LinuxCompartments.getCompartment rpcStore "persist-4").Value.VfsGrants.Length

let mrRv, arRv = clickTarget mrGr HitRevokeVfs
expectRpcOk "revoke_vfs" (runActionOnStore mrGr mrRv arRv)
assertEq "0 VFS grants in Store after revoke" 0 (LinuxCompartments.getCompartment rpcStore "persist-4").Value.VfsGrants.Length

// Delete stopped persist-4 over LinuxRun/1
let mrDel, arDel = clickTarget mrRv HitDelete
expectRpcOk "delete persist-4" (runActionOnStore mrRv mrDel arDel)
assertTrue "persist-4 deleted from Store" (LinuxCompartments.getCompartment rpcStore "persist-4").IsNone

// Create Ephemeral -> Store tracks Ephemeral mode
let mrEph, arEph = clickTarget mrDel HitCreateEphemeral
expectRpcOk "create_ephemeral" (runActionOnStore mrDel mrEph arEph)
assertEq "ephem-5 mode Ephemeral in Store" (Some LinuxCompartments.Ephemeral) (LinuxCompartments.getCompartment rpcStore "ephem-5" |> Option.map (fun c -> c.Mode))

// Audio/Clipboard currently host-only -> encodeLinuxRunAction returns None cleanly
assertEq "ToggleAudio returns None" None (encodeLinuxRunAction m780 m780 (ToggleAudio(2, false)))
assertEq "ToggleClipboard returns None" None (encodeLinuxRunAction m780 m780 (ToggleClipboard(2, false)))

// Flatpak Launch / New Profile / Reset Profile over LinuxRun/1
let mrTabFp, _ = update mrEph (SetTab TabFlatpaks)
let mrLaunch, arLaunch = clickTarget mrTabFp HitFlatpakLaunch
expectRpcOk "launch_flatpak default" (runActionOnStore mrTabFp mrLaunch arLaunch)
let ffDefault = (LinuxCompartments.listFlatpaks rpcStore).[0].Profiles.[0]
assertEq "firefox default LaunchCount incremented in Store" 1 ffDefault.LaunchCount

let mrNewProf, arNewProf = clickTarget mrLaunch HitFlatpakNewProfile
expectRpcOk "new_flatpak_profile" (runActionOnStore mrLaunch mrNewProf arNewProf)
let ffNewProfId = (selectedFlatpak mrNewProf).Value.ProfileId
assertTrue "new firefox profile in Store" ((LinuxCompartments.listFlatpaks rpcStore).[0].Profiles |> Array.exists (fun p -> p.ProfileId = ffNewProfId))

let mrResetProf, arResetProf = clickTarget mrNewProf HitFlatpakResetProfile
expectRpcOk "reset_flatpak_profile" (runActionOnStore mrNewProf mrResetProf arResetProf)

// Podman tab OpenContainersApp queries LinuxRun/1 list_flatpaks (empty-arg method)
let mrTabPm, _ = update mrResetProf (SetTab TabPodman)
let mrOpenC, arOpenC = clickTarget mrTabPm HitOpenContainers
expectRpcOk "Podman OpenContainersApp" (runActionOnStore mrTabPm mrOpenC arOpenC)
assertTrue "list_flatpaks is empty-arg method" (isEmptyArgMethod "list_flatpaks")

printfn "PASS=%d FAIL=%d" passed failed
if failed > 0 then exit 1
