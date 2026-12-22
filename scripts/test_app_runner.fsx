#load "../os/app_runner.fs"

open System
open AppRunner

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

let expectOk (name: string) (r: ArResult<'T>) : 'T =
    match r with
    | Ok v ->
        passed <- passed + 1
        v
    | Err e ->
        failed <- failed + 1
        failwithf "FAIL: %s expected Ok, got Err %s" name e

let expectErr (name: string) (r: ArResult<'T>) =
    match r with
    | Err _ ->
        passed <- passed + 1
    | Ok v ->
        failed <- failed + 1
        eprintfn "FAIL: %s expected Err, got Ok %A" name v

let expectErrContains (name: string) (substr: string) (r: ArResult<'T>) =
    match r with
    | Err e when e.Contains(substr) ->
        passed <- passed + 1
    | other ->
        failed <- failed + 1
        eprintfn "FAIL: %s expected Err containing %A, got %A" name substr other

// ============================================================================
// 1. Register all 7 runners and verify uniform AppManager operations
// ============================================================================

let reg = createRegistry ()
checkEq "initial apps empty" (listApps reg).Length 0
checkEq "initial profiles empty" (listAllProfiles reg).Length 0
checkEq "initial wipe count 0" (getWipeCount reg) 0

let nativeApp =
    { AppId = "native:notes"
      Name = "Notes"
      Runner = Native
      ArtifactRef = "Packages/1/pkg_notes.rbo"
      DeclaredCaps = [| "VfsScope"; "BlockLease"; "Fonts/1" |]
      OriginAllowlist = [||]
      MinimalChrome = false }

let flatpakApp =
    { AppId = "org.mozilla.firefox"
      Name = "Firefox"
      Runner = Flatpak
      ArtifactRef = "flatpak:org.mozilla.firefox/x86_64/stable"
      DeclaredCaps = [| "VfsScope"; "Net"; "Fonts/1"; "Audio/1" |]
      OriginAllowlist = [||]
      MinimalChrome = false }

let pwaApp =
    { AppId = "pwa:mail.example.com"
      Name = "Example Mail"
      Runner = Pwa
      ArtifactRef = "https://mail.example.com/inbox"
      DeclaredCaps = [| "Net"; "VfsScope"; "Fonts/1" |]
      OriginAllowlist = [| "https://MAIL.example.com:443"; "https://api.example.com" |]
      MinimalChrome = false } // intentionally false; PwaRunner must enforce MinimalChrome = true

let dotnetApp =
    { AppId = "dotnet:hello-aot"
      Name = "Hello NativeAOT"
      Runner = DotnetAot
      ArtifactRef = "Packages/1/hello_aot.pkg"
      DeclaredCaps = [| "VfsScope"; "Fonts/1" |]
      OriginAllowlist = [||]
      MinimalChrome = false }

let beamApp =
    { AppId = "beam:telemetry"
      Name = "BEAM Telemetry"
      Runner = Beam
      ArtifactRef = "Packages/1/telemetry.beam"
      DeclaredCaps = [| "VfsScope"; "Net" |]
      OriginAllowlist = [||]
      MinimalChrome = false }

let jvmApp =
    { AppId = "jvm:calc-demo"
      Name = "JVM Calc"
      Runner = Jvm
      ArtifactRef = "Packages/1/calc_demo.jar"
      DeclaredCaps = [| "VfsScope" |]
      OriginAllowlist = [||]
      MinimalChrome = false }

let wasiApp =
    { AppId = "wasi:image-filter"
      Name = "WASI Filter"
      Runner = Wasi
      ArtifactRef = "Packages/1/image_filter.wasm"
      DeclaredCaps = [| "VfsScope" |]
      OriginAllowlist = [||]
      MinimalChrome = false }

let regNative = expectOk "register native" (registerApp reg nativeApp)
let regFlatpak = expectOk "register flatpak" (registerApp reg flatpakApp)
let regPwa = expectOk "register pwa" (registerApp reg pwaApp)
let regDotnet = expectOk "register dotnet" (registerApp reg dotnetApp)
let regBeam = expectOk "register beam" (registerApp reg beamApp)
let regJvm = expectOk "register jvm" (registerApp reg jvmApp)
let regWasi = expectOk "register wasi" (registerApp reg wasiApp)

checkEq "7 apps registered" (listApps reg).Length 7
checkEq "duplicate register rejected" (match registerApp reg nativeApp with Err _ -> true | Ok _ -> false) true
check "pwa manifest canonicalized minimal chrome" regPwa.MinimalChrome
checkEq "pwa allowlist canonicalized & sorted" regPwa.OriginAllowlist [| "https://api.example.com"; "https://mail.example.com" |]
checkEq "native caps sorted" regNative.DeclaredCaps [| "BlockLease"; "Fonts/1"; "VfsScope" |]
checkEq "getApp finds flatpak" (match getApp reg "org.mozilla.firefox" with Some a -> a.Name | None -> "") "Firefox"
check "getApp unknown is None" (getApp reg "nonexistent").IsNone

// Defensive copy check
let listed = listApps reg
listed.[0].DeclaredCaps.[0] <- "TAMPERED"
check "listApps defensive copy" ((getApp reg "native:notes").Value.DeclaredCaps.[0] <> "TAMPERED")

// ============================================================================
// 2. Native & Ring-3 runtime launch projections (DotnetAot, Beam, Jvm, Wasi)
// ============================================================================

let np = expectOk "native profile" (createProfileWithPolicy reg "native:notes" "default" "Default" [| "BlockLease"; "VfsScope" |] "off")
match expectOk "native launch" (resolveLaunch reg "native:notes" "default" 960 640) with
| NativeLaunch (pkgRef, pid, gen) ->
    checkEq "native pkgRef" pkgRef "Packages/1/pkg_notes.rbo"
    checkEq "native pid" pid "default"
    checkEq "native gen" gen 1
| other ->
    check (sprintf "expected NativeLaunch, got %A" other) false

let checkRing3 (appId: string) (expectedKind: RunnerKind) (expectedElf: string) (expectedPkg: string) =
    let _p = expectOk ("create profile " + appId) (createProfile reg appId "default" "Default")
    match expectOk ("launch " + appId) (resolveLaunch reg appId "default" 1024 768) with
    | Ring3RuntimeLaunch (rk, elf, pkg, vfsCapRoot, pid, gen) ->
        checkEq (appId + " runtimeKind") rk expectedKind
        checkEq (appId + " elfArtifact") elf expectedElf
        checkEq (appId + " pkgRef") pkg expectedPkg
        check (appId + " vfsCapRoot isolated") (vfsCapRoot.StartsWith("/profiles/" + runnerToString expectedKind + "/"))
        check (appId + " vfsCapRoot ends /cap") (vfsCapRoot.EndsWith("/default/gen1/cap"))
        checkEq (appId + " profileId") pid "default"
        checkEq (appId + " gen") gen 1
    | other ->
        check (sprintf "%s expected Ring3RuntimeLaunch, got %A" appId other) false

checkRing3 "dotnet:hello-aot" DotnetAot "/runtimes/dotnet_aot_guest.elf" "Packages/1/hello_aot.pkg"
checkRing3 "beam:telemetry" Beam "/runtimes/beam_guest.elf" "Packages/1/telemetry.beam"
checkRing3 "jvm:calc-demo" Jvm "/runtimes/jvm_guest.elf" "Packages/1/calc_demo.jar"
checkRing3 "wasi:image-filter" Wasi "/runtimes/wasi_guest.elf" "Packages/1/image_filter.wasm"

check "isRing3Runtime DotnetAot" (isRing3Runtime DotnetAot)
check "isRing3Runtime Beam" (isRing3Runtime Beam)
check "isRing3Runtime Jvm" (isRing3Runtime Jvm)
check "isRing3Runtime Wasi" (isRing3Runtime Wasi)
check "isRing3Runtime Native false" (not (isRing3Runtime Native))
check "isRing3Runtime Flatpak false" (not (isRing3Runtime Flatpak))
check "isRing3Runtime Pwa false" (not (isRing3Runtime Pwa))
expectErr "defaultRuntimeElf Native" (defaultRuntimeElf Native)
expectErr "defaultRuntimeElf Flatpak" (defaultRuntimeElf Flatpak)
expectErr "defaultRuntimeElf Pwa" (defaultRuntimeElf Pwa)

// ============================================================================
// 3. Flatpak multi-profile isolation (1 immutable install + isolated XDG/portal)
// ============================================================================

let fpPersonal = expectOk "fp personal" (createProfileWithPolicy reg "org.mozilla.firefox" "personal" "Personal" [| "Fonts/1"; "VfsScope" |] "off")
let fpWork = expectOk "fp work" (createProfileWithPolicy reg "org.mozilla.firefox" "work" "Work" [| "Fonts/1"; "Net"; "VfsScope" |] "off")

checkEq "firefox has 2 profiles" (listProfiles reg "org.mozilla.firefox").Length 2
checkEq "single firefox app install" (listApps reg |> Array.filter (fun a -> a.AppId = "org.mozilla.firefox")).Length 1

let fpPersonalPlan = expectOk "fp personal launch" (resolveLaunch reg "org.mozilla.firefox" "personal" 1280 800)
let fpWorkPlan = expectOk "fp work launch" (resolveLaunch reg "org.mozilla.firefox" "work" 1280 800)

match fpPersonalPlan, fpWorkPlan with
| FlatpakLaunch (id1, pid1, xdg1, portal1, lbl1, rgb1, ssd1),
  FlatpakLaunch (id2, pid2, xdg2, portal2, lbl2, rgb2, ssd2) ->
    checkEq "fp same appId" id1 id2
    checkEq "fp personal id" id1 "org.mozilla.firefox"
    checkEq "fp pid1" pid1 "personal"
    checkEq "fp pid2" pid2 "work"
    check "fp distinct xdg roots" (xdg1 <> xdg2)
    check "fp personal xdg root" (xdg1 = "/profiles/flatpak/org.mozilla.firefox/personal/gen1/xdg")
    check "fp work xdg root" (xdg2 = "/profiles/flatpak/org.mozilla.firefox/work/gen1/xdg")
    check "fp distinct portal tags" (portal1 <> portal2)
    checkEq "fp portal1 tag" portal1 "portal:org.mozilla.firefox:personal:gen1"
    checkEq "fp portal2 tag" portal2 "portal:org.mozilla.firefox:work:gen1"
    checkEq "fp marking lbl1" lbl1 "FLATPAK:Personal"
    checkEq "fp marking lbl2" lbl2 "FLATPAK:Work"
    checkEq "fp marking rgb1" rgb1 DefaultFlatpakMarkingRgb
    checkEq "fp marking rgb2" rgb2 DefaultFlatpakMarkingRgb
    check "fp personal forceSsd true" ssd1
    check "fp work forceSsd true" ssd2
    let dirs1 = flatpakXdgDirs xdg1
    let dirs2 = flatpakXdgDirs xdg2
    checkEq "fp xdg dir count" dirs1.Length 4
    check "fp xdg config isolated" (dirs1.[0] <> dirs2.[0])
    check "fp xdg data isolated" (dirs1.[1] <> dirs2.[1])
    check "fp xdg cache isolated" (dirs1.[2] <> dirs2.[2])
    check "fp xdg state isolated" (dirs1.[3] <> dirs2.[3])
| other ->
    check (sprintf "expected FlatpakLaunch pair, got %A" other) false

// Ensure personal profile does NOT leak into work profile
check "fp personal != work vfs" (fpPersonal.VfsRootPath <> fpWork.VfsRootPath)

// ============================================================================
// 4. PWA multi-profile isolation (Personal vs Work)
// ============================================================================

let pwaPersonal = expectOk "pwa personal" (createProfile reg "pwa:mail.example.com" "personal" "Personal")
let pwaWork = expectOk "pwa work" (createProfileWithPolicy reg "pwa:mail.example.com" "work" "Work" [| "Net"; "VfsScope" |] "origins:https://mail.example.com")

checkEq "pwa has 2 profiles" (listProfiles reg "pwa:mail.example.com").Length 2
checkEq "pwa personal default netPolicy" pwaPersonal.NetPolicy "origins:https://api.example.com,https://mail.example.com"
checkEq "pwa work attenuated netPolicy" pwaWork.NetPolicy "origins:https://mail.example.com"

let pwaPersonalPlan = expectOk "pwa personal launch" (resolveLaunch reg "pwa:mail.example.com" "personal" 1100 720)
let pwaWorkPlan = expectOk "pwa work launch" (resolveLaunch reg "pwa:mail.example.com" "work" 1100 720)

match pwaPersonalPlan, pwaWorkPlan with
| PwaLaunch (url1, orig1, st1, mc1, pid1, gen1),
  PwaLaunch (url2, orig2, st2, mc2, pid2, gen2) ->
    checkEq "pwa start url1" url1 "https://mail.example.com/inbox"
    checkEq "pwa start url2" url2 "https://mail.example.com/inbox"
    checkEq "pwa personal origins" orig1 [| "https://api.example.com"; "https://mail.example.com" |]
    checkEq "pwa work attenuated origins" orig2 [| "https://mail.example.com" |]
    check "pwa distinct storage roots" (st1 <> st2)
    checkEq "pwa personal storage root" st1 "/profiles/pwa/mail.example.com/personal/gen1/pwa-storage"
    checkEq "pwa work storage root" st2 "/profiles/pwa/mail.example.com/work/gen1/pwa-storage"
    check "pwa personal minimalChrome enforced" mc1
    check "pwa work minimalChrome enforced" mc2
    checkEq "pwa pid1" pid1 "personal"
    checkEq "pwa pid2" pid2 "work"
    checkEq "pwa gen1" gen1 1
    checkEq "pwa gen2" gen2 1
| other ->
    check (sprintf "expected PwaLaunch pair, got %A" other) false

// Personal can access api.example.com; Work is attenuated and cannot!
check "pwa personal allows mail" (checkPwaPlanUrlAllowed pwaPersonalPlan "https://mail.example.com/settings")
check "pwa personal allows api" (checkPwaPlanUrlAllowed pwaPersonalPlan "https://api.example.com/v1/messages")
check "pwa work allows mail" (checkPwaPlanUrlAllowed pwaWorkPlan "https://mail.example.com/settings")
check "pwa work denies api (attenuated)" (not (checkPwaPlanUrlAllowed pwaWorkPlan "https://api.example.com/v1/messages"))
check "non-pwa plan denies pwa url check" (not (checkPwaPlanUrlAllowed fpPersonalPlan "https://mail.example.com/"))

// ============================================================================
// 5. PWA origin-allowlist enforcement (fail-closed attack matrix)
// ============================================================================

let allow = [| "https://mail.example.com"; "http://localhost:8080" |]

// Allowed canonical variations
check "allow exact https" (checkPwaOriginAllowed allow "https://mail.example.com")
check "allow https with path/query/frag" (checkPwaOriginAllowed allow "https://mail.example.com/a/b?x=1&y=2#frag")
check "allow https uppercase host + default port 443" (checkPwaOriginAllowed allow "HTTPS://MAIL.EXAMPLE.COM:443/inbox")
check "allow http localhost:8080" (checkPwaOriginAllowed allow "http://localhost:8080/api")
check "allow http with default port 80 when allowlisted" (checkPwaOriginAllowed [| "http://example.local" |] "http://EXAMPLE.LOCAL:80/home")

// Cross-origin & spoofing attacks (all MUST fail closed)
check "deny cross-origin" (not (checkPwaOriginAllowed allow "https://evil.example.com/"))
check "deny scheme downgrade https->http" (not (checkPwaOriginAllowed allow "http://mail.example.com/"))
check "deny scheme upgrade on http-only" (not (checkPwaOriginAllowed allow "https://localhost:8080/"))
check "deny port mismatch" (not (checkPwaOriginAllowed allow "https://mail.example.com:8443/"))
check "deny default port mismatch on custom port" (not (checkPwaOriginAllowed allow "http://localhost/"))
check "deny subdomain spoof" (not (checkPwaOriginAllowed allow "https://evil.mail.example.com/"))
check "deny suffix spoof" (not (checkPwaOriginAllowed allow "https://mail.example.com.evil.com/"))

// Non-http(s) schemes (MUST fail closed)
check "deny javascript:" (not (checkPwaOriginAllowed allow "javascript:alert(1)"))
check "deny JAVASCRIPT: uppercase" (not (checkPwaOriginAllowed allow "JAVASCRIPT:alert(1)"))
check "deny data:" (not (checkPwaOriginAllowed allow "data:text/html,<script>alert(1)</script>"))
check "deny file:" (not (checkPwaOriginAllowed allow "file:///etc/passwd"))
check "deny ftp:" (not (checkPwaOriginAllowed allow "ftp://mail.example.com/"))
check "deny blob:" (not (checkPwaOriginAllowed allow "blob:https://mail.example.com/uuid"))
check "deny chrome:" (not (checkPwaOriginAllowed allow "chrome://settings"))

// Userinfo, backslash, percent-encoding, control/whitespace, malformed URLs
check "deny userinfo @" (not (checkPwaOriginAllowed allow "https://mail.example.com@evil.com/"))
check "deny userinfo user:pass@" (not (checkPwaOriginAllowed allow "https://user:pass@mail.example.com/"))
check "deny backslash trick" (not (checkPwaOriginAllowed allow "https://evil.com\\@mail.example.com/"))
check "deny backslash path" (not (checkPwaOriginAllowed allow "https://mail.example.com\\evil"))
check "deny percent-encoded @" (not (checkPwaOriginAllowed allow "https://mail.example.com%40evil.com/"))
check "deny percent-encoded host" (not (checkPwaOriginAllowed allow "https://%6d%61%69%6c.example.com/"))
check "deny protocol-relative" (not (checkPwaOriginAllowed allow "//mail.example.com/inbox"))
check "deny relative path" (not (checkPwaOriginAllowed allow "/inbox"))
check "deny empty url" (not (checkPwaOriginAllowed allow ""))
check "deny empty authority" (not (checkPwaOriginAllowed allow "https:///inbox"))
check "deny trailing colon empty port" (not (checkPwaOriginAllowed allow "https://mail.example.com:/"))
check "deny port 0" (not (checkPwaOriginAllowed allow "https://mail.example.com:0/"))
check "deny port 99999" (not (checkPwaOriginAllowed allow "https://mail.example.com:99999/"))
check "deny non-numeric port" (not (checkPwaOriginAllowed allow "https://mail.example.com:abc/"))
check "deny newline control char" (not (checkPwaOriginAllowed allow "https://mail.example.com/\n"))
check "deny tab control char" (not (checkPwaOriginAllowed allow "https://mail.example.com/\t"))
check "deny space in url" (not (checkPwaOriginAllowed allow "https://mail .example.com/"))
check "deny DEL char" (not (checkPwaOriginAllowed allow "https://mail.example.com/\x7f"))
check "deny empty allowlist" (not (checkPwaOriginAllowed [||] "https://mail.example.com/"))
check "deny poisoned allowlist" (not (checkPwaOriginAllowed [| "javascript:alert(1)"; "https://mail.example.com/path" |] "https://mail.example.com/"))

// IPv6 literal origin support
check "allow ipv6 literal origin" (checkPwaOriginAllowed [| "http://[::1]:8080" |] "http://[::1]:8080/health")
check "deny ipv6 wrong port" (not (checkPwaOriginAllowed [| "http://[::1]:8080" |] "http://[::1]:9090/health"))
check "deny malformed ipv6" (not (checkPwaOriginAllowed [| "http://[::1]:8080" |] "http://[::1/health"))

// ============================================================================
// 6. resetProfile across ALL runners (generation bump + grant revocation + wipe)
// ============================================================================

let wipesBefore = getWipeCount reg
let rNative = expectOk "reset native" (resetProfile reg "native:notes" "default")
checkEq "native gen bumped" rNative.Generation 2
checkEq "native caps revoked" rNative.GrantedCaps.Length 0
checkEq "native netPolicy off" rNative.NetPolicy "off"
check "native vfs rotated gen2" (rNative.VfsRootPath.EndsWith("/gen2"))
check "native old vfs != new vfs" (rNative.VfsRootPath <> np.VfsRootPath)

let rFpPersonal = expectOk "reset fp personal" (resetProfile reg "org.mozilla.firefox" "personal")
checkEq "fp personal gen bumped" rFpPersonal.Generation 2
checkEq "fp personal caps revoked" rFpPersonal.GrantedCaps.Length 0
checkEq "fp personal netPolicy off" rFpPersonal.NetPolicy "off"
// Work profile MUST be completely untouched!
let fpWorkAfter = (getProfile reg "org.mozilla.firefox" "work").Value
checkEq "fp work gen untouched" fpWorkAfter.Generation 1
checkEq "fp work caps untouched" fpWorkAfter.GrantedCaps [| "Fonts/1"; "Net"; "VfsScope" |]
match expectOk "fp personal launch after reset" (resolveLaunch reg "org.mozilla.firefox" "personal" 1280 800) with
| FlatpakLaunch (_, _, xdg, portal, _, _, ssd) ->
    checkEq "fp personal gen2 xdg" xdg "/profiles/flatpak/org.mozilla.firefox/personal/gen2/xdg"
    checkEq "fp personal gen2 portal" portal "portal:org.mozilla.firefox:personal:gen2"
    check "fp personal gen2 forceSsd" ssd
| other -> check (sprintf "expected FlatpakLaunch, got %A" other) false

// PWA reset: gen bumped, grants revoked, netPolicy = off, launched plan fails closed on ALL origins!
let rPwaPersonal = expectOk "reset pwa personal" (resetProfile reg "pwa:mail.example.com" "personal")
checkEq "pwa personal gen bumped" rPwaPersonal.Generation 2
checkEq "pwa personal netPolicy off" rPwaPersonal.NetPolicy "off"
let pwaResetPlan = expectOk "pwa personal launch post-reset" (resolveLaunch reg "pwa:mail.example.com" "personal" 1024 700)
match pwaResetPlan with
| PwaLaunch (_, allowed, storage, mc, _, gen) ->
    checkEq "pwa post-reset gen" gen 2
    checkEq "pwa post-reset allowedOrigins empty" allowed.Length 0
    checkEq "pwa post-reset storage gen2" storage "/profiles/pwa/mail.example.com/personal/gen2/pwa-storage"
    check "pwa post-reset minimalChrome" mc
| other -> check (sprintf "expected PwaLaunch, got %A" other) false
check "pwa post-reset denies even own startUrl" (not (checkPwaPlanUrlAllowed pwaResetPlan "https://mail.example.com/inbox"))

// Re-granting PWA netPolicy works only within declared allowlist
let _ = expectOk "pwa re-grant mail origin" (setProfileNetPolicy reg "pwa:mail.example.com" "personal" "origins:https://mail.example.com")
let pwaRegrantedPlan = expectOk "pwa relaunch after regrant" (resolveLaunch reg "pwa:mail.example.com" "personal" 1024 700)
check "pwa regranted allows mail" (checkPwaPlanUrlAllowed pwaRegrantedPlan "https://mail.example.com/inbox")
check "pwa regranted still denies api" (not (checkPwaPlanUrlAllowed pwaRegrantedPlan "https://api.example.com/v1"))

// Reset all 4 ring-3 runtime profiles
for id in [| "dotnet:hello-aot"; "beam:telemetry"; "jvm:calc-demo"; "wasi:image-filter" |] do
    let r = expectOk ("reset " + id) (resetProfile reg id "default")
    checkEq (id + " gen2") r.Generation 2
    checkEq (id + " caps empty") r.GrantedCaps.Length 0
    checkEq (id + " net off") r.NetPolicy "off"

checkEq "7 wipes recorded" (getWipeCount reg - wipesBefore) 7
let wiped = listWipedRoots reg
checkEq "wiped roots length" wiped.Length 7
check "wiped contains native gen1" (Array.exists (fun s -> s = np.VfsRootPath) wiped)
check "wiped contains fp personal gen1" (Array.exists (fun s -> s = fpPersonal.VfsRootPath) wiped)
check "wiped contains pwa personal gen1" (Array.exists (fun s -> s = pwaPersonal.VfsRootPath) wiped)

// Double reset bumps to gen 3
let rNative3 = expectOk "reset native again" (resetProfile reg "native:notes" "default")
checkEq "native gen3" rNative3.Generation 3

// ============================================================================
// 7. Strict validation & fail-closed privilege attenuation checks
// ============================================================================

// Invalid AppIds
expectErr "reject empty appId" (registerApp reg { nativeApp with AppId = "" })
expectErr "reject control char appId" (registerApp reg { nativeApp with AppId = "native:a\nb" })
expectErr "reject DEL appId" (registerApp reg { nativeApp with AppId = "native:a\x7fb" })
expectErr "reject traversal appId" (registerApp reg { nativeApp with AppId = "native:../etc" })
expectErr "reject slash appId" (registerApp reg { nativeApp with AppId = "native/notes" })
expectErr "reject leading dash appId" (registerApp reg { nativeApp with AppId = "-bad" })
expectErr "reject flatpak 2-segment id" (registerApp reg { flatpakApp with AppId = "org.firefox" })
expectErr "reject flatpak bare id" (registerApp reg { flatpakApp with AppId = "firefox" })
expectErr "reject flatpak trailing dot" (registerApp reg { flatpakApp with AppId = "org.mozilla.firefox." })
expectErr "reject flatpak digit start" (registerApp reg { flatpakApp with AppId = "1org.mozilla.firefox" })
expectErr "reject flatpak double dot" (registerApp reg { flatpakApp with AppId = "org.mozilla..firefox" })
expectErr "reject pwa missing prefix" (registerApp reg { pwaApp with AppId = "mail.example.com" })
expectErr "reject pwa empty slug" (registerApp reg { pwaApp with AppId = "pwa:" })
expectErr "reject pwa traversal" (registerApp reg { pwaApp with AppId = "pwa:../evil.com" })
expectErr "reject pwa space" (registerApp reg { pwaApp with AppId = "pwa:mail example.com" })

// Invalid PWA manifests
expectErr "reject pwa javascript startUrl" (registerApp reg { pwaApp with AppId = "pwa:js.test"; ArtifactRef = "javascript:alert(1)" })
expectErr "reject pwa data startUrl" (registerApp reg { pwaApp with AppId = "pwa:data.test"; ArtifactRef = "data:text/html,hi" })
expectErr "reject pwa file startUrl" (registerApp reg { pwaApp with AppId = "pwa:file.test"; ArtifactRef = "file:///etc/passwd" })
expectErr "reject pwa userinfo startUrl" (registerApp reg { pwaApp with AppId = "pwa:ui.test"; ArtifactRef = "https://good.com@evil.com/"; OriginAllowlist = [| "https://good.com" |] })
expectErr "reject pwa empty allowlist" (registerApp reg { pwaApp with AppId = "pwa:empty.test"; ArtifactRef = "https://empty.test/"; OriginAllowlist = [||] })
expectErr "reject pwa startUrl not in allowlist" (registerApp reg { pwaApp with AppId = "pwa:mismatch.test"; ArtifactRef = "https://other.test/"; OriginAllowlist = [| "https://allowed.test" |] })
expectErr "reject pwa origin with path" (registerApp reg { pwaApp with AppId = "pwa:path.test"; ArtifactRef = "https://path.test/app"; OriginAllowlist = [| "https://path.test/app" |] })
expectErr "reject non-pwa with origin allowlist" (registerApp reg { nativeApp with AppId = "native:bad"; OriginAllowlist = [| "https://example.com" |] })

// Invalid ProfileIds
expectErr "reject empty profileId" (createProfile reg "native:notes" "" "Empty")
expectErr "reject traversal profileId" (createProfile reg "native:notes" "../work" "Bad")
expectErr "reject slash profileId" (createProfile reg "native:notes" "a/b" "Bad")
expectErr "reject dot profileId" (createProfile reg "native:notes" "a.b" "Bad")
expectErr "reject control char profileId" (createProfile reg "native:notes" "p\r1" "Bad")
expectErr "reject leading dash profileId" (createProfile reg "native:notes" "-priv" "Bad")
expectErr "reject duplicate profileId" (createProfile reg "native:notes" "default" "Dup")

// Privilege escalation rejections
expectErrContains "reject undeclared cap on create" "not declared"
    (createProfileWithPolicy reg "native:notes" "extra" "Extra" [| "Ring3" |] "off")
expectErrContains "reject undeclared cap on update" "not declared"
    (setProfileCaps reg "native:notes" "default" [| "AppManager/1" |])
expectErr "reject pwa netPolicy full"
    (setProfileNetPolicy reg "pwa:mail.example.com" "personal" "full")
expectErr "reject pwa netPolicy wildcard"
    (setProfileNetPolicy reg "pwa:mail.example.com" "personal" "origins:*")
expectErrContains "reject pwa out-of-allowlist origin" "not in app allowlist"
    (setProfileNetPolicy reg "pwa:mail.example.com" "personal" "origins:https://evil.example.com")
expectErr "reject pwa netPolicy javascript"
    (setProfileNetPolicy reg "pwa:mail.example.com" "personal" "origins:javascript:alert(1)")

// Inactive profile & invalid dimensions & cross-app confusion
let _ = expectOk "deactivate jvm" (setProfileActive reg "jvm:calc-demo" "default" false)
expectErrContains "reject inactive profile launch" "inactive"
    (resolveLaunch reg "jvm:calc-demo" "default" 800 600)
let _ = expectOk "reactivate jvm" (setProfileActive reg "jvm:calc-demo" "default" true)
expectErr "reject zero window width" (resolveLaunch reg "jvm:calc-demo" "default" 0 600)
expectErr "reject negative window height" (resolveLaunch reg "jvm:calc-demo" "default" 800 -10)
expectErr "reject absurd window width" (resolveLaunch reg "jvm:calc-demo" "default" 99999 600)
expectErrContains "reject cross-app profile confusion" "mismatch"
    (projectLaunch flatpakApp np 800 600)
expectErr "reject traversal vfs root"
    (projectLaunch nativeApp { np with VfsRootPath = "/profiles/../etc" } 800 600)

// ============================================================================
// 8. Uninstall app removes app + wipes all its profiles uniformly
// ============================================================================

let wipesPreUninstall = getWipeCount reg
let removedCount = expectOk "uninstall firefox" (uninstallApp reg "org.mozilla.firefox")
checkEq "uninstall firefox removed 2 profiles" removedCount 2
check "firefox gone from getApp" (getApp reg "org.mozilla.firefox").IsNone
checkEq "firefox profiles empty" (listProfiles reg "org.mozilla.firefox").Length 0
checkEq "uninstall bumped wipe count by 2" (getWipeCount reg - wipesPreUninstall) 2
checkEq "6 apps remain" (listApps reg).Length 6
expectErr "uninstall missing app" (uninstallApp reg "org.mozilla.firefox")
// Other apps untouched
check "pwa still registered" (getApp reg "pwa:mail.example.com").IsSome
checkEq "pwa still has 2 profiles" (listProfiles reg "pwa:mail.example.com").Length 2

// ============================================================================
// Summary
// ============================================================================

printfn "test_app_runner: %d passed, %d failed" passed failed
if failed > 0 then
    exit 1
