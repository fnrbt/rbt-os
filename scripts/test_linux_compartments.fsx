#load "../user/linux/LinuxCompartments.fs"
#load "../lib/wayland/wire.fs"
#load "../services/virtualization/hv_vsock.fs"

open System
open System.Security.Cryptography
open System.Text
open LinuxCompartments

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

let expectOk (name: string) (r: LrResult<'T>) : 'T =
    match r with
    | Ok v ->
        passed <- passed + 1
        v
    | Err e ->
        failed <- failed + 1
        failwithf "FAIL: %s expected Ok, got Err %s" name e

let expectErr (name: string) (r: LrResult<'T>) =
    match r with
    | Err _ ->
        passed <- passed + 1
    | Ok v ->
        failed <- failed + 1
        eprintfn "FAIL: %s expected Err, got Ok %A" name v

let expectErrContains (name: string) (substr: string) (r: LrResult<'T>) =
    match r with
    | Err e when e.Contains(substr) ->
        passed <- passed + 1
    | other ->
        failed <- failed + 1
        eprintfn "FAIL: %s expected Err containing %A, got %A" name substr other

let hostSha256Hex (s: string) : string =
    let bytes = Encoding.ASCII.GetBytes(s)
    let digest = SHA256.HashData(bytes)
    let sb = StringBuilder(64)
    for b in digest do
        sb.Append(b.ToString("x2")) |> ignore
    sb.ToString()

let isHex64 (s: string) : bool =
    s.Length = 64
    && (let mutable ok = true
        for ch in s do
            let c = int ch
            if not ((c >= 48 && c <= 57) || (c >= 97 && c <= 102)) then ok <- false
        ok)

// ---------------------------------------------------------------------------
// 1. Store bootstrap & System Linux invariants
// ---------------------------------------------------------------------------
let store = createStore ()
let initialComps = listCompartments store
checkEq "bootstrap has singleton System Linux" initialComps.Length 1
let ck = initialComps.[0]
checkEq "System Linux id" ck.Id SystemLinuxId
checkEq "System Linux mode" ck.Mode SystemLinux
checkEq "System Linux starts running" ck.State Running
check "System Linux force_ssd true" ck.Marking.ForceSsd
checkEq "System Linux net defaults off" ck.NetPolicy Off
checkEq "System Linux diskRef immutable" ck.DiskRef "system-linux:immutable"
check "System Linux allows podman_fetch_closure" (isSystemLinuxActionAllowed "podman_fetch_closure")
check "System Linux allows flatpak_run" (isSystemLinuxActionAllowed "flatpak_run")
check "System Linux allows sync_nix_closures" (isSystemLinuxActionAllowed "sync_nix_closures")
check "System Linux rejects shell" (not (isSystemLinuxActionAllowed "shell"))
check "System Linux rejects apt_install" (not (isSystemLinuxActionAllowed "apt_install"))

// System Linux protection via normal compartment APIs & RPCs
expectErrContains "cannot stop System Linux" "System Linux" (stopCompartment store SystemLinuxId)
expectErrContains "cannot delete System Linux" "System Linux" (deleteCompartment store SystemLinuxId)
expectErrContains "cannot rollback System Linux" "System Linux" (rollbackCompartment store SystemLinuxId)
expectErrContains "cannot re-create System Linux" "reserved" (createPersistent store SystemLinuxId "dup" "DUP" 0x112233u false [||])
expectErrContains "cannot mutate System Linux toolchains" "System Linux" (setToolchains store SystemLinuxId true [| "core-cli" |])
expectErrContains "cannot mutate System Linux net" "System Linux" (setNetPolicy store SystemLinuxId Full)
expectErrContains "cannot mutate System Linux marking" "System Linux" (setMarking store SystemLinuxId "HACKED" 0xFF0000u true)
expectErrContains "cannot grant vfs to System Linux" "System Linux" (grantVfs store SystemLinuxId "home" "/home/user" false)
expectErrContains "cannot revoke vfs on System Linux" "System Linux" (revokeVfs store SystemLinuxId "home")
expectErrContains "rpc rejects stop system-linux" "System Linux" (dispatch store "stop system-linux")
expectErrContains "rpc rejects delete system-linux" "System Linux" (dispatch store "delete system-linux")
expectErrContains "rpc rejects rollback system-linux" "System Linux" (dispatch store "rollback system-linux")

// System Linux rejects arbitrary shell & package mutation RPCs
for badOp in [ "shell"; "exec"; "exec_shell"; "apt"; "dnf"; "apk"; "pacman"; "pkg_install"; "nix_env_install"; "arbitrary_pkg" ] do
    expectErrContains ("rpc rejects System Linux mutation op " + badOp) "Podman and Flatpak" (dispatch store badOp)

// ---------------------------------------------------------------------------
// 2. Curated Nix Toolchain Catalog & SHA-256 content-addressing
// ---------------------------------------------------------------------------
let tcs = listToolchains store
let expectedIds = [| "core-cli"; "gcc-clang"; "rust"; "python"; "node"; "go"; "firefox"; "libreoffice" |]
checkEq "catalog has 8 curated toolchains" tcs.Length 8
for id in expectedIds do
    match findToolchain store id with
    | Some tc ->
        check ("toolchain " + id + " valid id") (isValidToolchainId tc.Id)
        check ("toolchain " + id + " has 64-hex hash") (isHex64 tc.ClosureHash)
        check ("toolchain " + id + " has store paths") (tc.StorePaths.Length > 0)
        check ("toolchain " + id + " size > 0") (tc.ApproxSizeMb > 0)
        let canonical = "nix-closure-v1\n" + tc.Id + "\n" + tc.Version + "\n" + String.Join("\n", tc.StorePaths)
        checkEq ("toolchain " + id + " SHA-256 matches FIPS 180-4 oracle") tc.ClosureHash (hostSha256Hex canonical)
        for sp in tc.StorePaths do
            check ("store path valid: " + sp) (isValidStorePath sp)
    | None ->
        failed <- failed + 1
        eprintfn "FAIL: missing curated toolchain %s" id

match findToolchain store "core-cli" with
| Some cc -> checkEq "core-cli starts Cached" cc.CacheStatus Cached
| None -> ()
match findToolchain store "rust" with
| Some rs -> checkEq "rust starts PendingPodmanFetch" rs.CacheStatus PendingPodmanFetch
| None -> ()

// Deterministic closure hash across fresh stores
let store2 = createStore ()
let tcs2 = listToolchains store2
for i = 0 to tcs.Length - 1 do
    checkEq ("deterministic hash across stores #" + string i) tcs.[i].ClosureHash tcs2.[i].ClosureHash

// buildClosureAllowlist
checkEq "shareNix=false produces empty allowlist" (buildClosureAllowlist false [| "core-cli"; "rust" |]).Length 0
checkEq "empty selection produces empty allowlist" (buildClosureAllowlist true [||]).Length 0
checkEq "unknown toolchain yields empty allowlist (no injection)" (buildClosureAllowlist true [| "../evil"; "unknown-tc" |]).Length 0

let al1 = buildClosureAllowlist true [| "rust"; "core-cli"; "rust"; "bogus" |]
let al2 = buildClosureAllowlist true [| "core-cli"; "rust" |]
checkEq "allowlist deduplicates, ignores unknown, order-independent" al1 al2
checkEq "allowlist count (6 core-cli + 4 rust)" al1.Length 10
let mutable isSorted = true
for i = 1 to al1.Length - 1 do
    if String.CompareOrdinal(al1.[i - 1], al1.[i]) >= 0 then isSorted <- false
check "allowlist strictly sorted and unique" isSorted

// ---------------------------------------------------------------------------
// 3. Persistent Compartment Lifecycle + VFS + Net + Toolchains + Forced SSD
// ---------------------------------------------------------------------------
let dev = expectOk "create_persistent dev" (createPersistent store "dev" "dev-vm" "DEV" 0x2563EBu true [| "rust"; "core-cli" |])
checkEq "dev mode" dev.Mode Persistent
checkEq "dev starts Stopped" dev.State Stopped
check "dev force_ssd enforced" dev.Marking.ForceSsd
checkEq "dev diskRef" dev.DiskRef "disk:dev"
checkEq "dev allowlist length" dev.ClosureAllowlist.Length 10
checkEq "dev net defaults Off" dev.NetPolicy Off

// Duplicate ID rejected
expectErr "duplicate compartment id rejected" (createPersistent store "dev" "dev2" "DEV2" 0x111111u false [||])
// Unknown toolchain rejected
expectErr "unknown toolchain rejected on create" (createPersistent store "badtc" "badtc" "BAD" 0x111111u true [| "nonexistent" |])

// Forced-SSD invariant cannot be disabled
expectErrContains "set_marking cannot disable force_ssd" "force_ssd" (setMarking store "dev" "DEV WORK" 0x1D4ED8u false)
let devM = expectOk "set_marking valid" (setMarking store "dev" "DEV WORK" 0x1D4ED8u true)
check "dev marking stays ForceSsd" devM.Marking.ForceSsd
checkEq "dev marking label updated" devM.Marking.Label "DEV WORK"
checkEq "dev marking accent updated" devM.Marking.AccentRgb 0x1D4ED8u

// enforceMarking invariant for all 3 modes
for mode in [ SystemLinux; Persistent; Ephemeral ] do
    let enforced = enforceMarking mode { Label = "X"; AccentRgb = 0x123456u; ForceSsd = false }
    check ("enforceMarking forces SSD for " + modeToString mode) enforced.ForceSsd

// Grant & revoke VFS
let devG1 = expectOk "grant_vfs src rw" (grantVfs store "dev" "src" "/home/user/src" false)
checkEq "dev has 1 grant" devG1.VfsGrants.Length 1
let devG2 = expectOk "grant_vfs docs ro" (grantVfs store "dev" "docs" "/home/user/docs" true)
checkEq "dev has 2 grants" devG2.VfsGrants.Length 2
let devG2u = expectOk "grant_vfs update existing tag" (grantVfs store "dev" "src" "/home/user/repos" true)
checkEq "updating existing tag keeps count 2" devG2u.VfsGrants.Length 2
check "updated grant is ro" devG2u.VfsGrants.[0].ReadOnly
checkEq "updated grant path" devG2u.VfsGrants.[0].Path "/home/user/repos"
expectErrContains "reject RW grant on /nix/store" "read-only" (grantVfs store "dev" "nixrw" "/nix/store/abc" false)
expectOk "allow RO grant on /nix/store subpath" (grantVfs store "dev" "nixro" "/nix/store/abc" true) |> ignore
let devRev = expectOk "revoke_vfs nixro" (revokeVfs store "dev" "nixro")
checkEq "revoked nixro leaves 2 grants" devRev.VfsGrants.Length 2
expectErr "revoke missing vfs tag fails" (revokeVfs store "dev" "missing")

// Net policy transitions
let devN1 = expectOk "set_net allowlist" (setNetPolicy store "dev" (Allowlist [| "crates.io"; "github.com"; "crates.io" |]))
match devN1.NetPolicy with
| Allowlist hs -> checkEq "allowlist deduped & sorted" hs [| "crates.io"; "github.com" |]
| other -> check ("expected Allowlist, got " + netPolicyToString other) false
let devN2 = expectOk "set_net full" (setNetPolicy store "dev" Full)
checkEq "net is Full" devN2.NetPolicy Full
let devN3 = expectOk "set_net off" (setNetPolicy store "dev" Off)
checkEq "net is Off" devN3.NetPolicy Off
expectErr "set_net empty allowlist via rpc rejected" (dispatch store "set_net\tdev\tallowlist:")
expectErr "set_net invalid host rejected" (setNetPolicy store "dev" (Allowlist [| "bad host;id" |]))

// Start / cannot delete while running / stop keeps persistent disk & grants / rollback keeps disk
let devStarted = expectOk "start dev" (startCompartment store "dev")
checkEq "dev is Running" devStarted.State Running
expectErrContains "cannot delete running compartment" "stopped" (deleteCompartment store "dev")
let devStopped = expectOk "stop dev" (stopCompartment store "dev")
checkEq "dev is Stopped" devStopped.State Stopped
checkEq "persistent stop preserves diskRef" devStopped.DiskRef "disk:dev"
checkEq "persistent stop preserves VFS grants" devStopped.VfsGrants.Length 2
checkEq "persistent stop does not wipe overlay" devStopped.WipeCount 0
let devRb = expectOk "rollback dev" (rollbackCompartment store "dev")
checkEq "persistent rollback state" devRb.State RolledBack
checkEq "persistent rollback keeps diskRef" devRb.DiskRef "disk:dev"
checkEq "persistent rollback increments gen" devRb.OverlayGen 2

// Toggle shareNix off -> allowlist empty, then back on with go
let devTcOff = expectOk "set_toolchains shareNix=false" (setToolchains store "dev" false [| "go" |])
checkEq "shareNix=false clears allowlist" devTcOff.ClosureAllowlist.Length 0
let devTcOn = expectOk "set_toolchains shareNix=true go" (setToolchains store "dev" true [| "go" |])
checkEq "go allowlist length is 2" devTcOn.ClosureAllowlist.Length 2

// ---------------------------------------------------------------------------
// 4. Ephemeral Compartment Lifecycle + Auto-Wipe on Stop & Rollback
// ---------------------------------------------------------------------------
let disp = expectOk "create_ephemeral disp1" (createEphemeral store "disp1" "disposable-1" "TEMP" 0xD97706u true [| "python" |])
checkEq "disp mode" disp.Mode Ephemeral
check "disp force_ssd enforced" disp.Marking.ForceSsd
checkEq "disp initial diskRef" disp.DiskRef "hvcow:disp1:gen1"
checkEq "disp initial overlayGen" disp.OverlayGen 1
checkEq "disp initial wipeCount" disp.WipeCount 0

expectOk "grant vfs to disp1" (grantVfs store "disp1" "dl" "/home/user/Downloads" false) |> ignore
let dispRun = expectOk "start disp1" (startCompartment store "disp1")
checkEq "disp1 running" dispRun.State Running
checkEq "disp1 has 1 grant while running" dispRun.VfsGrants.Length 1

// Stop auto-wipes overlay and revokes ephemeral grants
let dispStop = expectOk "stop disp1 auto-wipes" (stopCompartment store "disp1")
checkEq "disp1 stopped" dispStop.State Stopped
checkEq "disp1 overlayGen incremented to 2" dispStop.OverlayGen 2
checkEq "disp1 wipeCount incremented to 1" dispStop.WipeCount 1
checkEq "disp1 diskRef rotated" dispStop.DiskRef "hvcow:disp1:gen2"
checkEq "disp1 ephemeral grants revoked on stop" dispStop.VfsGrants.Length 0
checkEq "disp1 last event records wipe" dispStop.LastEvent "stopped:overlay-wiped"

// Restart, grant again, and rollback wipes again
expectOk "restart disp1" (startCompartment store "disp1") |> ignore
expectOk "grant vfs again to disp1" (grantVfs store "disp1" "tmp" "scratch/session" false) |> ignore
let dispRb = expectOk "rollback disp1 wipes" (rollbackCompartment store "disp1")
checkEq "disp1 rolled back" dispRb.State RolledBack
checkEq "disp1 overlayGen incremented to 3" dispRb.OverlayGen 3
checkEq "disp1 wipeCount incremented to 2" dispRb.WipeCount 2
checkEq "disp1 diskRef rotated to gen3" dispRb.DiskRef "hvcow:disp1:gen3"
checkEq "disp1 grants wiped on rollback" dispRb.VfsGrants.Length 0

// Delete ephemeral after stop/rollback succeeds
let delRes = expectOk "delete disp1" (deleteCompartment store "disp1")
checkEq "delete message" delRes "deleted:disp1"
checkEq "disp1 gone" (getCompartment store "disp1") None

// ---------------------------------------------------------------------------
// 5. sync_nix_closures transitions (PendingPodmanFetch -> Fetching -> Cached)
// ---------------------------------------------------------------------------
let startedFetch = expectOk "beginSyncNixClosures rust" (beginSyncNixClosures store [| "rust" |])
checkEq "beginSyncNixClosures started rust" startedFetch [| "rust" |]
match findToolchain store "rust" with
| Some rs -> checkEq "rust transitioned to Fetching" rs.CacheStatus Fetching
| None -> ()
match findToolchain store "go" with
| Some go -> checkEq "go still PendingPodmanFetch" go.CacheStatus PendingPodmanFetch
| None -> ()

expectErr "sync_nix_closures rejects unknown toolchain" (syncNixClosures store [| "does-not-exist" |])

let syncedSome = expectOk "syncNixClosures rust,python" (syncNixClosures store [| "rust"; "python" |])
checkEq "synced rust and python" syncedSome [| "python"; "rust" |]
match findToolchain store "rust" with
| Some rs -> checkEq "rust is now Cached" rs.CacheStatus Cached
| None -> ()
match findToolchain store "python" with
| Some py -> checkEq "python is now Cached" py.CacheStatus Cached
| None -> ()

let syncedAll = expectOk "syncNixClosures remaining" (syncNixClosures store [||])
checkEq "remaining 5 toolchains synced" syncedAll.Length 5
for tc in listToolchains store do
    checkEq ("all cached: " + tc.Id) tc.CacheStatus Cached

// Idempotent second sync
let syncedNone = expectOk "syncNixClosures idempotent" (syncNixClosures store [||])
checkEq "idempotent sync returns 0" syncedNone.Length 0

// Fail closed if System Linux is not running
let storeCkDown = createStore ()
storeCkDown.Compartments.[0] <- { storeCkDown.Compartments.[0] with State = Stopped }
expectErrContains "sync fails if System Linux down" "System Linux" (syncNixClosures storeCkDown [| "rust" |])
expectErrContains "flatpak launch fails if System Linux down" "System Linux" (launchFlatpak storeCkDown "org.mozilla.firefox" "default")

// ---------------------------------------------------------------------------
// 6. Flatpak App Registry & Profiles (no compartment label needed)
// ---------------------------------------------------------------------------
let fps = listFlatpaks store
check "default flatpaks populated" (fps.Length >= 5)
for fp in fps do
    check ("default flatpak valid appId: " + fp.AppId) (isValidAppId fp.AppId)
    check ("default flatpak has default profile: " + fp.AppId) (fp.Profiles.Length >= 1 && fp.Profiles.[0].ProfileId = "default")

let newProf = expectOk "new_flatpak_profile work" (newFlatpakProfile store "org.mozilla.firefox" "work" "Work Profile")
checkEq "new profile id" newProf.ProfileId "work"
checkEq "new profile launch count" newProf.LaunchCount 0
expectErr "duplicate profile rejected" (newFlatpakProfile store "org.mozilla.firefox" "work" "Work Dup")
expectErr "invalid app id rejected on profile create" (newFlatpakProfile store "firefox" "bad" "Bad")

let profG = expectOk "grant flatpak profile vfs" (grantFlatpakProfileVfs store "org.mozilla.firefox" "work" "downloads" "/home/user/WorkDownloads" false)
checkEq "profile has 1 portal grant" profG.VfsGrants.Length 1

let l1 = expectOk "launch flatpak work #1" (launchFlatpak store "org.mozilla.firefox" "work")
check "launch response #1" (l1 = "launched\torg.mozilla.firefox\twork\t1")
let l2 = expectOk "launch flatpak work #2" (launchFlatpak store "org.mozilla.firefox" "work")
check "launch response #2" (l2 = "launched\torg.mozilla.firefox\twork\t2")

let resetP = expectOk "reset flatpak profile work" (resetFlatpakProfile store "org.mozilla.firefox" "work")
checkEq "reset clears launch count" resetP.LaunchCount 0
checkEq "reset clears last seq" resetP.LastLaunchedSeq 0
checkEq "reset clears portal grants" resetP.VfsGrants.Length 0

// ---------------------------------------------------------------------------
// 7. All 18 LinuxRun/1 RPC Commands via dispatch
// ---------------------------------------------------------------------------
let rStore = createStore ()
check "rpc list" (match dispatch rStore "list" with Ok s -> s.Contains("system-linux") | Err _ -> false)
expectOk "rpc create_persistent" (dispatch rStore "create_persistent\twork\twork-vm\tWORK BLUE\t0x2563EB\ttrue\tcore-cli,go") |> ignore
expectOk "rpc create_ephemeral" (dispatch rStore "create_ephemeral\ttemp\ttemp-vm\tTEMP AMBER\t0xD97706\ttrue\tpython") |> ignore
expectOk "rpc start" (dispatch rStore "start\twork") |> ignore
expectOk "rpc set_net" (dispatch rStore "set_net\twork\tallowlist:golang.org,proxy.golang.org") |> ignore
expectOk "rpc set_marking" (dispatch rStore "set_marking\twork\tWORK SECURE\t0x1E40AF\ttrue") |> ignore
expectErrContains "rpc set_marking reject force_ssd=false" "force_ssd" (dispatch rStore "set_marking\twork\tNO SSD\t0x1E40AF\tfalse")
expectOk "rpc set_toolchains" (dispatch rStore "set_toolchains\twork\ttrue\tcore-cli,rust") |> ignore
expectOk "rpc grant_vfs" (dispatch rStore "grant_vfs\twork\tproj\t/home/user/proj\trw") |> ignore
expectOk "rpc revoke_vfs" (dispatch rStore "revoke_vfs\twork\tproj") |> ignore
expectOk "rpc stop" (dispatch rStore "stop\twork") |> ignore
expectOk "rpc rollback" (dispatch rStore "rollback\twork") |> ignore
expectOk "rpc delete" (dispatch rStore "delete\twork") |> ignore
check "rpc list_toolchains" (match dispatch rStore "list_toolchains" with Ok s -> s.Contains("gcc-clang") && s.Contains("libreoffice") | Err _ -> false)
check "rpc list_flatpaks" (match dispatch rStore "list_flatpaks" with Ok s -> s.Contains("org.mozilla.firefox") && s.Contains("org.libreoffice.LibreOffice") | Err _ -> false)
expectOk "rpc new_flatpak_profile" (dispatch rStore "new_flatpak_profile\torg.libreoffice.LibreOffice\tfinance\tFinance") |> ignore
expectOk "rpc launch_flatpak" (dispatch rStore "launch_flatpak\torg.libreoffice.LibreOffice\tfinance") |> ignore
expectOk "rpc reset_flatpak_profile" (dispatch rStore "reset_flatpak_profile\torg.libreoffice.LibreOffice\tfinance") |> ignore
check "rpc sync_nix_closures" (match dispatch rStore "sync_nix_closures\tall" with Ok s -> s.StartsWith("synced\t7\t") | Err _ -> false)
expectErr "rpc unknown command rejected" (dispatch rStore "rm_rf_root")

// ---------------------------------------------------------------------------
// 8. Strict Input-Injection Rejection Matrix
// ---------------------------------------------------------------------------
let badNames =
    [ ""; "-flag"; "--help"; "."; ".."; "../etc"; "a/b"; "a\\b"; "a b"; "a;id"; "a|sh";
      "a&b"; "$(id)"; "`id`"; "a<b>c"; "a(b)"; "a{b}"; "a\"b"; "a'b"; "a*b"; "a?b";
      "a~b"; "a!b"; "a#b"; "a[b]"; "a\nb"; "a\rb"; "a\x00b"; "a\x1bb"; "a\x7fb"; "a\u00e9b";
      String.replicate 49 "x" ]
for bad in badNames do
    check ("isValidName rejects " + bad.Replace("\n", "\\n").Replace("\r", "\\r")) (not (isValidName bad))

let badAppIds =
    [ ""; "firefox"; "org.firefox"; "1org.app.id"; "-org.app.id"; "org..id"; "org.app.";
      ".org.app.id"; "org.app.id;rm"; "org.app.id\n"; "org.app.id\x7f"; "../a.b.c";
      "org.app.bad$id"; "org.app.bad id"; "a.b." ]
for bad in badAppIds do
    check ("isValidAppId rejects " + bad.Replace("\n", "\\n")) (not (isValidAppId bad))

let goodAppIds =
    [ "org.mozilla.firefox"; "org.libreoffice.LibreOffice"; "com.example.my_app-1"; "io.github.foo.Bar2" ]
for good in goodAppIds do
    check ("isValidAppId accepts " + good) (isValidAppId good)

let badPaths =
    [ ""; "/"; "."; ".."; "/etc/../shadow"; "a/../b"; "/a/./b"; "/a//b"; "-rf";
      "/home/user;id"; "/home/a|b"; "/home/a$(x)"; "/home/a`x`"; "/home/a\\b";
      "/home/a\nb"; "/home/a\x7fb"; "/home/a\u00c0b"; " /leading" ]
for bad in badPaths do
    check ("isValidVfsPath rejects " + bad.Replace("\n", "\\n")) (not (isValidVfsPath bad))

let badLabels =
    [ ""; "   "; "-flag"; " leading"; "trailing "; "bad..label"; "a;b"; "a|b";
      "a$b"; "a`b"; "a<b>c"; "a\nb"; "a\x7fb"; String.replicate 33 "L" ]
for bad in badLabels do
    check ("isValidLabel rejects " + bad.Replace("\n", "\\n")) (not (isValidLabel bad))

let badStorePaths =
    [ ""; "/usr/bin/gcc"; "/nix/store/"; "/nix/store/../etc/passwd"; "/nix/store/a//b";
      "/nix/store/a;id"; "/nix/store/a b"; "/nix/store/a\nb"; "/nix/store/a\x7fb" ]
for bad in badStorePaths do
    check ("isValidStorePath rejects " + bad.Replace("\n", "\\n")) (not (isValidStorePath bad))

expectErr "dispatch rejects newline control char" (dispatch rStore "start\ntemp")
expectErr "dispatch rejects ESC control char" (dispatch rStore "start\x1btemp")
expectErr "dispatch rejects DEL 0x7F" (dispatch rStore "start\x7ftemp")
expectErr "dispatch rejects non-ASCII >= 0x80" (dispatch rStore "start\u00e9")
expectErr "dispatch rejects empty line" (dispatch rStore "")

// ---------------------------------------------------------------------------
// 9. Store Isolation (zero shared mutable module globals)
// ---------------------------------------------------------------------------
let isoA = createStore ()
let isoB = createStore ()
expectOk "isoA create" (createEphemeral isoA "onlyA" "only-a" "A" 0x111111u false [||]) |> ignore
checkEq "isoA has 2 compartments" (listCompartments isoA).Length 2
checkEq "isoB unaffected (1 compartment)" (listCompartments isoB).Length 1

// ---------------------------------------------------------------------------
// 10. seedDefaultCompartments (profiles-provider bootstrap parity)
// ---------------------------------------------------------------------------
let seeded = createStore ()
seedDefaultCompartments seeded
checkEq "seeded has 3 compartments" (listCompartments seeded).Length 3
match getCompartment seeded "dev-work" with
| Some dw ->
    checkEq "dev-work mode Persistent" dw.Mode Persistent
    checkEq "dev-work waits for a real launch" dw.State Stopped
    check "dev-work force_ssd" dw.Marking.ForceSsd
    check "dev-work shareNix" dw.ShareNix
    checkEq "dev-work toolchains count" dw.Toolchains.Length 4
    checkEq "dev-work vfs grants count" dw.VfsGrants.Length 2
    checkEq "dev-work g1 path" dw.VfsGrants.[0].Path "/shared/code"
    check "dev-work g1 rw" (not dw.VfsGrants.[0].ReadOnly)
    checkEq "dev-work g2 path" dw.VfsGrants.[1].Path "/shared/docs"
    check "dev-work g2 ro" dw.VfsGrants.[1].ReadOnly
| None ->
    check "dev-work seeded" false
match getCompartment seeded "scratch-browse" with
| Some sb ->
    checkEq "scratch-browse mode Ephemeral" sb.Mode Ephemeral
    checkEq "scratch-browse state Stopped" sb.State Stopped
    check "scratch-browse force_ssd" sb.Marking.ForceSsd
    checkEq "scratch-browse net Full" sb.NetPolicy Full
    checkEq "scratch-browse vfs grants count" sb.VfsGrants.Length 1
    checkEq "scratch-browse g3 path" sb.VfsGrants.[0].Path "/shared/downloads"
| None ->
    check "scratch-browse seeded" false
// Calling seedDefaultCompartments again is idempotent.
seedDefaultCompartments seeded
checkEq "seedDefaultCompartments idempotent" (listCompartments seeded).Length 3
// Delete on running dev-work fails closed; stopping then deleting succeeds.
expectOk "start dev-work" (dispatchArgs seeded "start" [| "dev-work" |]) |> ignore
expectErrContains "cannot delete running dev-work" "stopped" (dispatchArgs seeded "delete" [| "dev-work" |])
expectOk "stop dev-work" (dispatchArgs seeded "stop" [| "dev-work" |]) |> ignore
expectOk "delete stopped dev-work" (dispatchArgs seeded "delete" [| "dev-work" |]) |> ignore
checkEq "seeded after delete has 2 compartments" (listCompartments seeded).Length 2

// ---------------------------------------------------------------------------
// 11. Slot 8 (virtio-vsock, dev 19) worker bridge contract
// ---------------------------------------------------------------------------
let guestCid = 3UL
let linuxPorts = [| 5000u; 5001u; 5002u |]
let mux = HvVsock.createMux guestCid
for p in linuxPorts do
    check (sprintf "vsock listen port %u" p) (HvVsock.listenPort mux p)

// Helper matching hvVsockDrainTx / hvVsockFlushRx framing (44B hdr + payload).
let makeGuestVsockFrame (srcPort: uint32) (dstPort: uint32) (op: int) (payload: byte[]) : byte[] =
    let frame = Array.zeroCreate<byte> (HvVsock.hdrSize + payload.Length)
    let hdr : HvVsock.VsockHdr =
        { SrcCid = guestCid
          DstCid = HvVsock.VSOCK_CID_HOST
          SrcPort = srcPort
          DstPort = dstPort
          Len = uint32 payload.Length
          Type = uint16 HvVsock.VIRTIO_VSOCK_TYPE_STREAM
          Op = uint16 op
          Flags = 0u
          BufAlloc = uint32 HvVsock.streamBufBytes
          FwdCnt = 0u }
    check "encode guest vsock hdr" (HvVsock.encodeHdr hdr frame 0)
    Array.blit payload 0 frame HvVsock.hdrSize payload.Length
    frame

// Connect to ungranted port 9999 -> fail-closed OP_RST
let reqBad = makeGuestVsockFrame 40001u 9999u HvVsock.OP_REQUEST [||]
checkEq "vsock ungranted port rejected" (HvVsock.handleGuestFrame mux reqBad 0 reqBad.Length) -1
match HvVsock.nextTxPacket mux with
| Some pkt -> checkEq "vsock replies OP_RST for ungranted port" (int pkt.Hdr.Op) HvVsock.OP_RST
| None -> check "vsock emitted OP_RST" false

// Connect to Wayland port 5000 -> OP_RESPONSE, then RW round-trip
let reqWl = makeGuestVsockFrame 40002u 5000u HvVsock.OP_REQUEST [||]
let wlSlot = HvVsock.handleGuestFrame mux reqWl 0 reqWl.Length
check "vsock port 5000 accepted" (wlSlot >= 0)
match HvVsock.nextTxPacket mux with
| Some pkt ->
    checkEq "vsock replies OP_RESPONSE" (int pkt.Hdr.Op) HvVsock.OP_RESPONSE
    checkEq "vsock response dstPort" pkt.Hdr.DstPort 40002u
    checkEq "vsock response srcPort" pkt.Hdr.SrcPort 5000u
| None -> check "vsock emitted OP_RESPONSE" false

let rwData = Encoding.ASCII.GetBytes("RWL1-ping")
let rwFrame = makeGuestVsockFrame 40002u 5000u HvVsock.OP_RW rwData
checkEq "vsock RW accepted on slot" (HvVsock.handleGuestFrame mux rwFrame 0 rwFrame.Length) wlSlot
let rxOut = Array.zeroCreate<byte> 32
let gotBytes = HvVsock.hostRecv mux wlSlot rxOut 0 rxOut.Length
checkEq "vsock hostRecv length" gotBytes rwData.Length
checkEq "vsock hostRecv payload" (Encoding.ASCII.GetString(rxOut, 0, gotBytes)) "RWL1-ping"

// Simulate VIO_CODE_RESET: resetAll + re-apply listenPorts (as hvVsockProc does)
HvVsock.resetAll mux
checkEq "vsock reset clears active streams" (HvVsock.activeStreamCount mux) 0
for p in linuxPorts do
    check (sprintf "vsock re-listen port %u after reset" p) (HvVsock.listenPort mux p)
let reqPortal = makeGuestVsockFrame 40003u 5001u HvVsock.OP_REQUEST [||]
check "vsock port 5001 accepts after reset" (HvVsock.handleGuestFrame mux reqPortal 0 reqPortal.Length >= 0)
match HvVsock.nextTxPacket mux with
| Some pkt -> checkEq "vsock post-reset OP_RESPONSE" (int pkt.Hdr.Op) HvVsock.OP_RESPONSE
| None -> check "vsock emitted post-reset OP_RESPONSE" false

// Config space 8-byte LE guest_cid matches vioAddVsock layout
let cidCfg = HvVsock.encodeGuestCidConfig guestCid
checkEq "vsock config len" cidCfg.Length 8
checkEq "vsock config LE cid byte 0" cidCfg.[0] 3uy
checkEq "vsock config LE cid bytes 1..7 zero" (cidCfg.[1..7] |> Array.forall ((=) 0uy)) true

// ---------------------------------------------------------------------------
// 12. Live host-side port 5000 (RWL1), 5001 (portal), 5002 (system-linux) handlers
// ---------------------------------------------------------------------------
let liveStore = createStore ()
seedDefaultCompartments liveStore

// Port 5000: RWL1 over HvVsock stream
let rwlMarking : HvVsock.Rwl1Marking = { Label = "SYSTEM LINUX"; AccentRgb = DefaultSystemLinuxAccent; ForceSsd = true }
let rwlSess = HvVsock.createRwl1Session rwlMarking 16 4096UL 8192UL true 16384
let mutable rwlCommitCount = 0
rwlSess.OnCommit <- fun ev ->
    rwlCommitCount <- rwlCommitCount + 1
    checkEq "rwl1 bridge commit label" ev.Marking.Label "SYSTEM LINUX"
    check "rwl1 bridge commit forceSsd" ev.Marking.ForceSsd

let wlCommit = Array.zeroCreate<byte> 8
wlCommit.[0] <- 3uy; wlCommit.[4] <- 6uy; wlCommit.[6] <- 8uy
let wlStreamPayload =
    Array.concat
        [| (HvVsock.encodeRwl1ShmCreate 9u 32u).Value
           (HvVsock.encodeRwl1ShmData 9u 0u (Encoding.ASCII.GetBytes("RGBA"))).Value
           (HvVsock.encodeRwl1Wire wlCommit).Value
           (HvVsock.encodeRwl1ShmClose 9u).Value |]
let reqWl2 = makeGuestVsockFrame 40010u 5000u HvVsock.OP_REQUEST [||]
let wlSlot2 = HvVsock.handleGuestFrame mux reqWl2 0 reqWl2.Length
check "vsock port 5000 stream 2 accepted" (wlSlot2 >= 0)
let wlRwFrame = makeGuestVsockFrame 40010u 5000u HvVsock.OP_RW wlStreamPayload
checkEq "vsock port 5000 RWL1 RW accepted" (HvVsock.handleGuestFrame mux wlRwFrame 0 wlRwFrame.Length) wlSlot2
let wlRx = Array.zeroCreate<byte> 4096
let wlGot = HvVsock.hostRecv mux wlSlot2 wlRx 0 wlRx.Length
match HvVsock.rwl1Feed rwlSess wlRx 0 wlGot with
| Result.Ok frs ->
    checkEq "port 5000 decoded 4 RWL1 frames" frs.Length 4
    checkEq "port 5000 commit callback count" rwlCommitCount 1
    checkEq "port 5000 active pools cleaned up" rwlSess.ActivePools 0
| Result.Error e -> check (sprintf "port 5000 RWL1 error %A" e) false

// Port 5001: Portal over scoped VFS (RW with quota + RO + revocation)
let mutable portalLive = true
let mutable portalWritable = true
let portalFiles = System.Collections.Generic.Dictionary<string, byte[]>()
portalFiles.["welcome.txt"] <- Encoding.ASCII.GetBytes("rbt-os portal VfsScope ready\n")
let portalQuota = 64
let mkPortalOps () : PortalVfsOps =
    { IsLive = fun () -> portalLive
      IsWritable = fun () -> portalWritable
      Stat = fun p ->
          if not portalLive then Err "revoked"
          elif portalFiles.ContainsKey(p) then Ok (false, int64 portalFiles.[p].Length)
          else Err "not_found"
      ListDir = fun _ ->
          if not portalLive then Err "revoked"
          else Ok (portalFiles.Keys |> Seq.toArray)
      ReadFile = fun p ->
          if not portalLive then Err "revoked"
          elif portalFiles.ContainsKey(p) then Ok portalFiles.[p]
          else Err "not_found"
      WriteFile = fun p data ->
          if not portalLive then Err "revoked"
          elif not portalWritable then Err "read_only"
          elif data.Length > portalQuota then Err "quota_exceeded"
          else
              portalFiles.[p] <- data
              Ok () }

let portalSess = createPortalSession (mkPortalOps ())
let portalDec = HvVsock.createRct1Decoder 4096
let runPortal (msgType: uint16) (json: string) : bool * string =
    let raw = (HvVsock.rct1EncodeText msgType json).Value
    match HvVsock.rct1Feed portalDec raw 0 raw.Length with
    | Result.Ok [| fr |] ->
        match HvVsock.rct1ParseFlatStringJson fr.Payload true with
        | Result.Ok kv -> handlePortalRequest portalSess fr.MsgType kv
        | Result.Error e -> (false, e)
    | _ -> (false, "decode_failed")

let (pListOk, pListBody) = runPortal HvVsock.RCT1_PORTAL_FILE_OPEN "{\"op\":\"list\",\"path\":\"\"}"
check "portal list ok" pListOk
check "portal list includes welcome.txt" (pListBody.Contains("welcome.txt"))
let (pReadOk, pReadBody) = runPortal HvVsock.RCT1_PORTAL_FILE_OPEN "{\"op\":\"read\",\"path\":\"welcome.txt\"}"
check "portal read ok" pReadOk
check "portal read body matches" (pReadBody.Contains("rbt-os portal VfsScope ready"))
let (pOpenOk, pOpenBody) = runPortal HvVsock.RCT1_PORTAL_FILE_OPEN "{\"op\":\"open\",\"path\":\"welcome.txt\"}"
check "portal open ok" pOpenOk
checkEq "portal open body" pOpenBody "{\"path\":\"welcome.txt\"}"
let (pWriteOk, _) = runPortal HvVsock.RCT1_PORTAL_FILE_SAVE "{\"path\":\"notes.txt\",\"data\":\"hello\"}"
check "portal write ok" pWriteOk
let (pQuotaOk, pQuotaErr) = runPortal HvVsock.RCT1_PORTAL_FILE_SAVE (sprintf "{\"path\":\"big.txt\",\"data\":\"%s\"}" (String('x', 80)))
check "portal quota fails closed" (not pQuotaOk && pQuotaErr = "quota_exceeded")
let (pTravOk, pTravErr) = runPortal HvVsock.RCT1_PORTAL_FILE_OPEN "{\"op\":\"read\",\"path\":\"../secret\"}"
check "portal traversal fails closed" (not pTravOk && pTravErr = "invalid_path")
let (pAbsOk, pAbsErr) = runPortal HvVsock.RCT1_PORTAL_FILE_OPEN "{\"op\":\"read\",\"path\":\"/etc/passwd\"}"
check "portal absolute path fails closed" (not pAbsOk && pAbsErr = "invalid_path")
let (pUriOk, _) = runPortal HvVsock.RCT1_PORTAL_OPEN_URI "{\"uri\":\"https://example.org/docs\"}"
check "portal https uri ok" pUriOk
let (pBadUriOk, _) = runPortal HvVsock.RCT1_PORTAL_OPEN_URI "{\"uri\":\"file:///etc/passwd\"}"
check "portal file uri rejected" (not pBadUriOk)
let (pClipSetOk, _) = runPortal HvVsock.RCT1_PORTAL_CLIPBOARD_SET "{\"mime\":\"text/plain\",\"data\":\"clip-hi\"}"
check "portal clipboard set ok" pClipSetOk
let (pClipGetOk, pClipGetBody) = runPortal HvVsock.RCT1_PORTAL_CLIPBOARD_GET "{}"
check "portal clipboard get ok" (pClipGetOk && pClipGetBody.Contains("clip-hi"))
portalWritable <- false
let (pRoOk, pRoErr) = runPortal HvVsock.RCT1_PORTAL_FILE_SAVE "{\"path\":\"ro.txt\",\"data\":\"x\"}"
check "portal RO write fails closed" (not pRoOk && pRoErr = "read_only")
portalLive <- false
let (pRevOk, pRevErr) = runPortal HvVsock.RCT1_PORTAL_FILE_OPEN "{\"op\":\"read\",\"path\":\"welcome.txt\"}"
check "portal revoked read fails closed" (not pRevOk && pRevErr = "revoked")

// Builds must never turn an ID into an ambient path or transmit anything
// before verifying authority. The project output is fixed, not guest-chosen.
let noProject _ = failwith "unvalidated project ID reached grant provider"
let noConnect () = failwith "unauthorized project reached System Linux"
let noSend _ _ = failwith "unauthorized project transmitted data"
for badId in [""; "/etc"; ".."; "a/b"; "-v"; "proj;id"; "a\tbuild"] do
    expectErr "invalid build ID" (buildPodmanProject noProject noConnect noSend badId)
expectErr "unknown build grant" (buildPodmanProject (fun _ -> None) noConnect noSend "absent")
expectErr "revoked build grant" (buildPodmanProject (fun _ -> Some (mkPortalOps ())) noConnect noSend "dev")
let buildGrant = { mkPortalOps () with IsLive = fun () -> true }
expectErr "read only build grant" (buildPodmanProject (fun _ -> Some buildGrant) noConnect noSend "dev")
let invalidSource =
    { buildGrant with
        IsWritable = fun () -> true
        ListDir = fun _ -> Ok [| "a/../../escape" |]
        Stat = fun _ -> failwith "unsafe member lookup" }
let noUpload (request: string) _ =
    if request.Contains("\"begin\"") || request.Contains("\"end\"") then Ok "{\"ok\":true}"
    else failwith "unsafe member uploaded"
expectErr "untrusted member" (buildPodmanProject (fun _ -> Some invalidSource) (fun () -> true) noUpload "dev")
let badArtifact =
    { invalidSource with
        ListDir = fun _ -> Ok [| "main.c" |]
        Stat = fun _ -> Ok (false, 0L)
        ReadFile = fun _ -> Ok [||]
        WriteFile = fun _ _ -> failwith "unvalidated output replaced existing artifact" }
let maliciousGuest (request: string) _ =
    if request.Contains("\"run\"") then Ok "{\"ok\":true,\"size\":64}"
    elif request.Contains("\"read\"") then Ok ("{\"ok\":true,\"output\":\"" + String('0', 128) + "\"}")
    else Ok "{\"ok\":true}"
expectErr "non-ELF guest output" (buildPodmanProject (fun _ -> Some badArtifact) (fun () -> true) maliciousGuest "dev")

// Port 5002: System Linux control over LinuxCompartments.Store
let ckSess = createSystemLinuxSession liveStore SystemLinuxId
let ckDec = HvVsock.createRct1Decoder 4096
let runCk (msgType: uint16) (json: string) : bool * string =
    let raw = (HvVsock.rct1EncodeText msgType json).Value
    match HvVsock.rct1Feed ckDec raw 0 raw.Length with
    | Result.Ok [| fr |] ->
        match HvVsock.rct1ParseFlatStringJson fr.Payload false with
        | Result.Ok kv -> handleSystemLinuxRequest ckSess fr.MsgType kv
        | Result.Error e -> (false, e)
    | _ -> (false, "decode_failed")

let (ckHealthOk, ckHealthBody) = runCk HvVsock.RCT1_SYSTEM_LINUX_REQUEST "{\"verb\":\"health\"}"
check "system-linux health ok" ckHealthOk
check "system-linux health increments heartbeats" (ckHealthBody.Contains("\"heartbeats\":1"))
match getCompartment liveStore SystemLinuxId with
| Some c -> checkEq "system-linux LastEvent updated on heartbeat" c.LastEvent "heartbeat:1"
| None -> check "system-linux exists" false
let (ckStatusOk, ckStatusBody) = runCk HvVsock.RCT1_SYSTEM_LINUX_REQUEST "{\"verb\":\"status\"}"
check "system-linux status ok" (ckStatusOk && ckStatusBody.Contains("\"mode\":\"system-linux\""))
let (ckPsOk, ckPsBody) = runCk HvVsock.RCT1_SYSTEM_LINUX_REQUEST "{\"verb\":\"podman-ps\"}"
check "system-linux podman-ps ok" (ckPsOk && ckPsBody.Contains("\"podman\""))
let (ckLogsOk, ckLogsBody) = runCk HvVsock.RCT1_SYSTEM_LINUX_REQUEST "{\"verb\":\"podman-logs\",\"arg\":\"web1\",\"tail\":\"20\"}"
check "system-linux podman-logs ok" (ckLogsOk && ckLogsBody.Contains("web1"))
let (ckBadLogsOk, _) = runCk HvVsock.RCT1_SYSTEM_LINUX_REQUEST "{\"verb\":\"podman-logs\",\"arg\":\"-evil\"}"
check "system-linux podman-logs rejects leading dash" (not ckBadLogsOk)
let (ckFpListOk, ckFpListBody) = runCk HvVsock.RCT1_SYSTEM_LINUX_REQUEST "{\"verb\":\"flatpak-list\"}"
check "system-linux flatpak-list ok" (ckFpListOk && ckFpListBody.Contains("org.gnome.TextEditor"))
let (ckFpRunOk, _) = runCk HvVsock.RCT1_SYSTEM_LINUX_REQUEST "{\"verb\":\"flatpak-run\",\"arg\":\"org.gnome.TextEditor\"}"
check "system-linux flatpak-run ok" ckFpRunOk
let (ckShellOk, ckShellErr) = runCk HvVsock.RCT1_SYSTEM_LINUX_REQUEST "{\"verb\":\"shell\"}"
check "system-linux shell rejected" (not ckShellOk && ckShellErr = "verb_not_allowed")
let (ckExtraKeyOk, _) = runCk HvVsock.RCT1_SYSTEM_LINUX_REQUEST "{\"verb\":\"health\",\"cmd\":\"id\"}"
check "system-linux extra key rejected" (not ckExtraKeyOk)

// ---------------------------------------------------------------------------
// 13. App Store Catalog & Flatpak search/install/uninstall/update lifecycle
// ---------------------------------------------------------------------------
let storeCat = createStore ()
let allCat = listCatalog storeCat
check "store catalog has >= 10 entries" (allCat.Length >= 10)
check "store catalog includes org.gnome.Calculator" (allCat |> Array.exists (fun e -> e.AppId = "org.gnome.Calculator" && e.Origin = "Flathub" && not e.DefaultInstalled))
check "store catalog includes org.gimp.GIMP" (allCat |> Array.exists (fun e -> e.AppId = "org.gimp.GIMP"))
check "store catalog includes org.mozilla.firefox" (allCat |> Array.exists (fun e -> e.AppId = "org.mozilla.firefox"))
check "store catalog includes org.videolan.VLC" (allCat |> Array.exists (fun e -> e.AppId = "org.videolan.VLC"))
check "store catalog includes org.libreoffice.LibreOffice" (allCat |> Array.exists (fun e -> e.AppId = "org.libreoffice.LibreOffice"))
check "store catalog includes md.obsidian.Obsidian" (allCat |> Array.exists (fun e -> e.AppId = "md.obsidian.Obsidian"))
check "store catalog includes com.visualstudio.code" (allCat |> Array.exists (fun e -> e.AppId = "com.visualstudio.code"))
check "store catalog includes native rbt.os.Notes" (allCat |> Array.exists (fun e -> e.AppId = "rbt.os.Notes" && e.Origin = "Packages/1"))
check "store catalog includes native rbt.os.DinahRepl" (allCat |> Array.exists (fun e -> e.AppId = "rbt.os.DinahRepl" && e.Origin = "Packages/1"))
check "store catalog includes native rbt.os.Machines" (allCat |> Array.exists (fun e -> e.AppId = "rbt.os.Machines" && e.Origin = "Packages/1"))
check "org.gnome.Calculator NOT pre-installed" (not ((listFlatpaks storeCat) |> Array.exists (fun f -> f.AppId = "org.gnome.Calculator")))

let calcHits = searchCatalog storeCat "CALC"
checkEq "store search case-insensitive calc matches Calculator + LibreOffice summary" (calcHits |> Array.exists (fun e -> e.AppId = "org.gnome.Calculator")) true
let sSearchRes = expectOk "rpc store_search calc" (dispatchArgs storeCat "store_search" [| "calc" |])
check "rpc store_search calc output has Calculator" (sSearchRes.Contains("org.gnome.Calculator") && sSearchRes.Contains("\t0\t"))
expectErr "rpc store_search rejects leading dash" (dispatchArgs storeCat "store_search" [| "-y" |])
expectErr "rpc store_search rejects shell meta" (dispatchArgs storeCat "store_search" [| "calc;id" |])

let installedCalc = expectOk "store_install org.gnome.Calculator" (dispatchArgs storeCat "store_install" [| "org.gnome.Calculator" |])
check "store_install response" (installedCalc.Contains("installed\torg.gnome.Calculator"))
check "installed Calculator now in Flatpaks with default profile"
    ((listFlatpaks storeCat) |> Array.exists (fun f -> f.AppId = "org.gnome.Calculator" && f.Profiles.Length = 1 && f.Profiles.[0].ProfileId = "default"))
let sSearchAfter = expectOk "rpc store_search calc after install" (dispatchArgs storeCat "store_search" [| "org.gnome.Calculator" |])
check "rpc store_search marks Calculator installed=1" (sSearchAfter.Contains("\t1\t"))
let sLaunchCalc = expectOk "rpc flatpak_run org.gnome.Calculator" (dispatchArgs storeCat "flatpak_run" [| "org.gnome.Calculator" |])
check "rpc flatpak_run launched" (sLaunchCalc.StartsWith("launched\torg.gnome.Calculator\tdefault\t1"))
let sUpdateCalc = expectOk "rpc store_update org.gnome.Calculator" (dispatchArgs storeCat "store_update" [| "org.gnome.Calculator" |])
check "rpc store_update single" (sUpdateCalc.StartsWith("updated\torg.gnome.Calculator\t"))
let sUpdateAll = expectOk "rpc store_update all" (dispatchArgs storeCat "store_update" [| "all" |])
check "rpc store_update all" (sUpdateAll.StartsWith("updated\tall\t"))
expectErr "store_install rejects native package" (installFlatpak storeCat "rbt.os.Notes")
expectErr "store_install rejects bad appId" (installFlatpak storeCat "../evil")
let sUninstallCalc = expectOk "rpc store_uninstall org.gnome.Calculator" (dispatchArgs storeCat "store_uninstall" [| "org.gnome.Calculator" |])
check "rpc store_uninstall ok" (sUninstallCalc = "uninstalled\torg.gnome.Calculator")
check "uninstalled Calculator removed from Flatpaks" (not ((listFlatpaks storeCat) |> Array.exists (fun f -> f.AppId = "org.gnome.Calculator")))
expectErr "store_uninstall twice fails" (uninstallFlatpak storeCat "org.gnome.Calculator")

// Port 5002 System Linux lifecycle verbs over RCT1
let (ckSearchOk, ckSearchBody) = runCk HvVsock.RCT1_SYSTEM_LINUX_REQUEST "{\"verb\":\"flatpak-search\",\"arg\":\"obsidian\"}"
check "system-linux flatpak-search ok" (ckSearchOk && ckSearchBody.Contains("md.obsidian.Obsidian"))
let (ckSearchBadOk, _) = runCk HvVsock.RCT1_SYSTEM_LINUX_REQUEST "{\"verb\":\"flatpak-search\",\"arg\":\"--evil\"}"
check "system-linux flatpak-search rejects leading dash" (not ckSearchBadOk)
let (ckInstOk, ckInstBody) = runCk HvVsock.RCT1_SYSTEM_LINUX_REQUEST "{\"verb\":\"flatpak-install\",\"arg\":\"md.obsidian.Obsidian\"}"
check "system-linux flatpak-install ok" (ckInstOk && ckInstBody.Contains("md.obsidian.Obsidian"))
let (ckUpdOk, ckUpdBody) = runCk HvVsock.RCT1_SYSTEM_LINUX_REQUEST "{\"verb\":\"flatpak-update\",\"arg\":\"md.obsidian.Obsidian\"}"
check "system-linux flatpak-update ok" (ckUpdOk && ckUpdBody.Contains("md.obsidian.Obsidian"))
let (ckUpdAllOk, _) = runCk HvVsock.RCT1_SYSTEM_LINUX_REQUEST "{\"verb\":\"flatpak-update\"}"
check "system-linux flatpak-update all ok" ckUpdAllOk
let (ckUninstOk, ckUninstBody) = runCk HvVsock.RCT1_SYSTEM_LINUX_REQUEST "{\"verb\":\"flatpak-uninstall\",\"arg\":\"md.obsidian.Obsidian\"}"
check "system-linux flatpak-uninstall ok" (ckUninstOk && ckUninstBody.Contains("md.obsidian.Obsidian"))
let (ckInstBadOk, _) = runCk HvVsock.RCT1_SYSTEM_LINUX_REQUEST "{\"verb\":\"flatpak-install\",\"arg\":\"org.bad;id\"}"
check "system-linux flatpak-install rejects injection" (not ckInstBadOk)

// ---------------------------------------------------------------------------
// 14. Pure tab-delimited flatpak search/list parsers + JSON output extractor
//     + host-initiated port 5002 bridge request/reply framing round-trip
// ---------------------------------------------------------------------------
checkEq "parseFlatpakSearchOutput empty" (parseFlatpakSearchOutput "").Length 0
checkEq "parseFlatpakListOutput empty" (parseFlatpakListOutput "").Length 0

let searchStdout =
    "Application ID\tName\tDescription\tVersion\r\n"
    + "\n"
    + "WARN: ignoring bad metadata line\n"
    + "org.bad;id\tEvil\tInjected\t1.0\n"
    + "org.gnome.Calculator\tCalculator\tPerform arithmetic, scientific or financial calculations\t46.1\r\n"
    + "org.gnome.Calculator\tCalculator Dup\tDuplicate should be ignored\t46.0\n"
    + "org.gimp.GIMP\tGNU Image Manipulation Program\tCreate images and edit photographs\n"
    + "com.example.Ctrl\tApp\x07Name\tLine\x7fDesc\t2.0\n"
let parsedSearch = parseFlatpakSearchOutput searchStdout
checkEq "parseFlatpakSearchOutput count (skips header/warn/badId/dup)" parsedSearch.Length 3
checkEq "search[0] appId" parsedSearch.[0].AppId "org.gnome.Calculator"
checkEq "search[0] name" parsedSearch.[0].Name "Calculator"
checkEq "search[0] summary" parsedSearch.[0].Summary "Perform arithmetic, scientific or financial calculations"
checkEq "search[0] version" parsedSearch.[0].Version "46.1"
checkEq "search[0] origin" parsedSearch.[0].Origin "Flathub"
checkEq "search[1] appId" parsedSearch.[1].AppId "org.gimp.GIMP"
checkEq "search[1] 3-col version fallback" parsedSearch.[1].Version "latest"
checkEq "search[2] control chars sanitized" parsedSearch.[2].Name "App Name"
checkEq "search[2] DEL sanitized" parsedSearch.[2].Summary "Line Desc"

let listStdout =
    "Application ID\tName\tVersion\n"
    + "../escape\tBad\t1.0\n"
    + "org.mozilla.firefox\tFirefox\t133.0\r\n"
    + "org.mozilla.firefox\tFirefox Dup\t132.0\n"
    + "org.gnome.TextEditor\tText Editor\n"
let parsedList = parseFlatpakListOutput listStdout
checkEq "parseFlatpakListOutput count" parsedList.Length 2
checkEq "list[0] appId" parsedList.[0].AppId "org.mozilla.firefox"
checkEq "list[0] displayName" parsedList.[0].DisplayName "Firefox"
checkEq "list[0] runtime" parsedList.[0].Runtime "flatpak/133.0"
checkEq "list[0] default profile" parsedList.[0].Profiles.[0].ProfileId "default"
checkEq "list[1] appId" parsedList.[1].AppId "org.gnome.TextEditor"
checkEq "list[1] 2-col runtime fallback" parsedList.[1].Runtime "flatpak"

let sampleGuestResp =
    "{\"ok\":true,\"verb\":\"flatpak-search\",\"exit_code\":0,\"output\":\"org.gnome.Calculator\\tCalc \\\"Pro\\\"\\\\1\\tMath\\u0026Logic\\t46.1\\n\"}"
match extractSystemLinuxJsonOutput sampleGuestResp with
| Ok out ->
    check "extractSystemLinuxJsonOutput unescapes" (out.Contains("Calc \"Pro\"\\1") && out.Contains("Math&Logic"))
    let e2eSearch = parseFlatpakSearchOutput out
    checkEq "e2e search parsed 1 entry" e2eSearch.Length 1
    checkEq "e2e search name unescaped" e2eSearch.[0].Name "Calc \"Pro\"\\1"
    checkEq "e2e search summary unescaped" e2eSearch.[0].Summary "Math&Logic"
| Err e -> check (sprintf "extractSystemLinuxJsonOutput failed: %s" e) false
expectErr "extractSystemLinuxJsonOutput rejects missing output" (extractSystemLinuxJsonOutput "{\"ok\":true}")
expectErr "extractSystemLinuxJsonOutput rejects truncated escape" (extractSystemLinuxJsonOutput "{\"output\":\"abc\\")
expectErr "extractSystemLinuxJsonOutput rejects unterminated" (extractSystemLinuxJsonOutput "{\"output\":\"abc")

// Host-initiated RCT1 request/reply framing over HvVsock port 5002
let brMux = HvVsock.createMux guestCid
check "bridge mux listens port 5002" (HvVsock.listenPort brMux HvVsock.VSOCK_PORT_SYSTEM_LINUX)
let brConnect = makeGuestVsockFrame 45002u HvVsock.VSOCK_PORT_SYSTEM_LINUX HvVsock.OP_REQUEST [||]
let brSid = HvVsock.handleGuestFrame brMux brConnect 0 brConnect.Length
check "bridge guest agent connected on port 5002" (brSid >= 0)
match HvVsock.nextTxPacket brMux with
| Some pkt -> checkEq "bridge OP_RESPONSE sent" (int pkt.Hdr.Op) HvVsock.OP_RESPONSE
| None -> check "bridge OP_RESPONSE emitted" false

let brReqBytes = (HvVsock.rct1EncodeText HvVsock.RCT1_SYSTEM_LINUX_REQUEST "{\"verb\":\"flatpak-search\",\"arg\":\"calc\"}").Value
checkEq "bridge hostSend sends full RCT1 request" (HvVsock.hostSend brMux brSid brReqBytes 0 brReqBytes.Length) brReqBytes.Length
let guestDec = HvVsock.createRct1Decoder 4096
match HvVsock.nextTxPacket brMux with
| Some pkt ->
    checkEq "bridge host->guest packet is OP_RW" (int pkt.Hdr.Op) HvVsock.OP_RW
    match HvVsock.rct1Feed guestDec pkt.Payload 0 pkt.Payload.Length with
    | Result.Ok [| fr |] ->
        checkEq "bridge guest decoded RCT1_SYSTEM_LINUX_REQUEST" fr.MsgType HvVsock.RCT1_SYSTEM_LINUX_REQUEST
        checkEq "bridge guest decoded JSON matches" (Encoding.ASCII.GetString(fr.Payload)) "{\"verb\":\"flatpak-search\",\"arg\":\"calc\"}"
    | other -> check (sprintf "bridge guest decode failed: %A" other) false
| None -> check "bridge host->guest OP_RW emitted" false

let brReplyJson = "{\"ok\":true,\"verb\":\"flatpak-search\",\"exit_code\":0,\"output\":\"org.gnome.Calculator\\tCalculator\\tMath app\\t46.1\\n\"}"
let brReplyFrame = (HvVsock.rct1EncodeText HvVsock.RCT1_RESP_OK brReplyJson).Value
// The guest may report progress while an unrelated request is in flight.
let brProgress = (HvVsock.rct1EncodeText 0x0202us "{\"percent\":42,\"done\":0,\"exit_code\":0}").Value
let brGuestRw = makeGuestVsockFrame 45002u HvVsock.VSOCK_PORT_SYSTEM_LINUX HvVsock.OP_RW (Array.append brProgress brReplyFrame)
checkEq "bridge guest reply OP_RW accepted" (HvVsock.handleGuestFrame brMux brGuestRw 0 brGuestRw.Length) brSid
let brRx = Array.zeroCreate<byte> 4096
let brGot = HvVsock.hostRecv brMux brSid brRx 0 brRx.Length
let hostBridgeDec = HvVsock.createRct1Decoder 327680
match HvVsock.rct1Feed hostBridgeDec brRx 0 brGot with
| Result.Ok [| progress; fr |] ->
    checkEq "bridge demultiplexed progress before reply" progress.MsgType HvVsock.RCT1_INSTALL_PROGRESS
    match parseSystemLinuxInstallProgress (Encoding.ASCII.GetString(progress.Payload)) with
    | Ok row -> checkEq "bridge install status" row "42\t0\t0\t"
    | Err e -> check (sprintf "bridge progress failed: %s" e) false
    checkEq "bridge host decoded RCT1_RESP_OK" fr.MsgType HvVsock.RCT1_RESP_OK
    match extractSystemLinuxJsonOutput (Encoding.ASCII.GetString(fr.Payload)) with
    | Ok rawOut ->
        let rows = parseFlatpakSearchOutput rawOut
        checkEq "bridge e2e parsed 1 CatalogEntry" rows.Length 1
        checkEq "bridge e2e appId" rows.[0].AppId "org.gnome.Calculator"
    | Err e -> check (sprintf "bridge e2e extract failed: %s" e) false
| other -> check (sprintf "bridge host decode failed: %A" other) false

// Guest reply RESP_ERR framing
let brErrFrame = (HvVsock.rct1EncodeText HvVsock.RCT1_RESP_ERR "{\"ok\":false,\"verb\":\"flatpak-install\",\"exit_code\":1,\"output\":\"not found\"}").Value
let brErrRw = makeGuestVsockFrame 45002u HvVsock.VSOCK_PORT_SYSTEM_LINUX HvVsock.OP_RW brErrFrame
checkEq "bridge guest RESP_ERR OP_RW accepted" (HvVsock.handleGuestFrame brMux brErrRw 0 brErrRw.Length) brSid
let brErrGot = HvVsock.hostRecv brMux brSid brRx 0 brRx.Length
match HvVsock.rct1Feed hostBridgeDec brRx 0 brErrGot with
| Result.Ok [| fr |] ->
    checkEq "bridge host decoded RCT1_RESP_ERR" fr.MsgType HvVsock.RCT1_RESP_ERR
    check "bridge err payload has exit_code" ((Encoding.ASCII.GetString(fr.Payload)).Contains("\"exit_code\":1"))
| other -> check (sprintf "bridge host err decode failed: %A" other) false

// Install progress frames
match parseSystemLinuxInstallProgress "{\"ok\":true,\"verb\":\"flatpak-install-progress\",\"app_id\":\"org.gimp.GIMP\",\"percent\":42,\"done\":0,\"exit_code\":0,\"detail\":\"42% 43.1 MB/102.6 MB 18.4 MB/s\"}" with
| Ok row -> checkEq "poll 42%" row "42\t0\t0\t42% 43.1 MB/102.6 MB 18.4 MB/s"
| Err e -> check (sprintf "poll 42%% failed: %s" e) false
match parseSystemLinuxInstallProgress "{\"ok\":true,\"percent\":100,\"done\":1,\"exit_code\":0,\"detail\":\"Installed\"}" with
| Ok row -> checkEq "poll 100% done" row "100\t1\t0\tInstalled"
| Err e -> check (sprintf "poll 100%% failed: %s" e) false
match parseSystemLinuxInstallProgress "{\"ok\":true,\"percent\":12,\"done\":1,\"exit_code\":1,\"detail\":\"Network error\"}" with
| Ok row -> checkEq "poll failed rc=1" row "12\t1\t1\tNetwork error"
| Err e -> check (sprintf "poll err failed: %s" e) false
expectErr "progress rejects missing percent" (parseSystemLinuxInstallProgress "{\"ok\":true,\"done\":0,\"exit_code\":0}")

printfn "test_linux_compartments: %d passed, %d failed" passed failed
if failed > 0 then exit 1
