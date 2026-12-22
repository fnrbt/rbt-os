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
    | Err e when e.IndexOf(substr, StringComparison.Ordinal) >= 0 ->
        passed <- passed + 1
    | other ->
        failed <- failed + 1
        eprintfn "FAIL: %s expected Err containing %A, got %A" name substr other

// ============================================================================
// 1. PwaHost/1 contract & extractOrigin canonicalization / fail-closed rules
// ============================================================================

checkEq "PwaHostInterface constant" PwaHostInterface "PwaHost/1"

checkEq "extractOrigin https default port" (expectOk "sqlite origin" (extractOrigin "https://www.sqlite.org/index.html")) "https://www.sqlite.org"
checkEq "extractOrigin uppercase + :443" (expectOk "upper 443" (extractOrigin "HTTPS://APP.EXAMPLE.COM:443/v1?a=1#h")) "https://app.example.com"
checkEq "extractOrigin http default :80" (expectOk "http 80" (extractOrigin "http://LOCALHOST:80/home")) "http://localhost"
checkEq "extractOrigin http custom port" (expectOk "http 8080" (extractOrigin "http://10.0.100.20:8080/dashboard")) "http://10.0.100.20:8080"
checkEq "extractOrigin https custom port" (expectOk "https 8443" (extractOrigin "https://app.example.com:8443/")) "https://app.example.com:8443"
checkEq "extractOrigin ipv6 custom port" (expectOk "ipv6" (extractOrigin "http://[::1]:9090/app")) "http://[::1]:9090"

expectErr "extractOrigin rejects javascript:" (extractOrigin "javascript:alert(1)")
expectErr "extractOrigin rejects data:" (extractOrigin "data:text/html,<h1>x</h1>")
expectErr "extractOrigin rejects file:" (extractOrigin "file:///etc/passwd")
expectErr "extractOrigin rejects ftp:" (extractOrigin "ftp://example.com/")
expectErr "extractOrigin rejects userinfo" (extractOrigin "https://good.example@evil.example/")
expectErr "extractOrigin rejects backslash" (extractOrigin "https://good.example\\evil")
expectErr "extractOrigin rejects percent host" (extractOrigin "https://%65vil.example/")
expectErr "extractOrigin rejects whitespace" (extractOrigin "https://example.com/ ")
expectErr "extractOrigin rejects newline" (extractOrigin "https://example.com/\n")
expectErr "extractOrigin rejects relative" (extractOrigin "/app/index.html")
expectErr "extractOrigin rejects protocol-relative" (extractOrigin "//evil.example/app")
expectErr "extractOrigin rejects port 0" (extractOrigin "https://example.com:0/")
expectErr "extractOrigin rejects port > 65535" (extractOrigin "https://example.com:70000/")
expectErr "extractOrigin rejects empty" (extractOrigin "")

// ============================================================================
// 2. PWA manifest registration & strict validation
// ============================================================================

let reg = createRegistry ()

let webAppOrigin = expectOk "derive builtin origin" (extractOrigin "https://www.sqlite.org/")
let webAppManifest =
    { AppId = "pwa:web-app"
      Name = "Web App"
      Runner = Pwa
      ArtifactRef = "https://www.sqlite.org/"
      DeclaredCaps = [| "Net"; "VfsScope"; "Fonts/1" |]
      OriginAllowlist = [| webAppOrigin |]
      MinimalChrome = false } // must be coerced to true

let regWebApp = expectOk "register pwa:web-app" (registerApp reg webAppManifest)
check "pwa:web-app MinimalChrome enforced" regWebApp.MinimalChrome
checkEq "pwa:web-app allowlist canonical" regWebApp.OriginAllowlist [| "https://www.sqlite.org" |]

let mailManifest =
    { AppId = "pwa:mail.example.com"
      Name = "Example Mail"
      Runner = Pwa
      ArtifactRef = "https://mail.example.com/inbox"
      DeclaredCaps = [| "Net"; "VfsScope"; "Fonts/1" |]
      OriginAllowlist = [| "https://MAIL.EXAMPLE.COM:443"; "https://api.example.com" |]
      MinimalChrome = true }

let regMail = expectOk "register pwa:mail.example.com" (registerApp reg mailManifest)
checkEq "mail allowlist sorted & canonical" regMail.OriginAllowlist [| "https://api.example.com"; "https://mail.example.com" |]

// Strict rejections
expectErr "reject missing pwa: prefix" (registerApp reg { webAppManifest with AppId = "web-app" })
expectErr "reject empty pwa slug" (registerApp reg { webAppManifest with AppId = "pwa:" })
expectErr "reject non-http startUrl" (registerApp reg { webAppManifest with AppId = "pwa:bad-scheme"; ArtifactRef = "data:text/html,hi" })
expectErr "reject empty origin allowlist" (registerApp reg { webAppManifest with AppId = "pwa:empty-allow"; OriginAllowlist = [||] })
expectErr "reject startUrl outside allowlist" (registerApp reg { webAppManifest with AppId = "pwa:mismatch"; ArtifactRef = "https://other.example/" })
expectErr "reject origin entry with path" (registerApp reg { webAppManifest with AppId = "pwa:with-path"; OriginAllowlist = [| "https://www.sqlite.org/docs" |] })

// Defensive copy on registration
let mutSrc = [| "https://docs.example.com" |]
let docsManifest =
    { AppId = "pwa:docs.example.com"
      Name = "Docs"
      Runner = Pwa
      ArtifactRef = "https://docs.example.com/"
      DeclaredCaps = [| "Net" |]
      OriginAllowlist = mutSrc
      MinimalChrome = true }
let _ = expectOk "register docs" (registerApp reg docsManifest)
mutSrc.[0] <- "https://evil.example.com"
checkEq "manifest copied allowlist defensively" (getApp reg "pwa:docs.example.com").Value.OriginAllowlist [| "https://docs.example.com" |]

// ============================================================================
// 3. Origin allowlist enforcement across initial URL, redirects, subresources
// ============================================================================

let simulateNavigation (allowedOrigins: string[]) (hops: string[]) : ArResult<string> =
    let mutable i = 0
    let mutable blocked = ""
    while blocked = "" && i < hops.Length do
        if not (checkPwaOriginAllowed allowedOrigins hops.[i]) then
            blocked <- hops.[i]
        i <- i + 1
    if blocked <> "" then Err ("blocked cross-origin url: " + blocked)
    elif hops.Length = 0 then Err "empty navigation"
    else Ok hops.[hops.Length - 1]

let mailOrigins = [| "https://mail.example.com"; "https://api.example.com" |]

checkEq "initial + same-origin redirect allowed"
    (expectOk "same-origin chain"
        (simulateNavigation mailOrigins [| "https://mail.example.com/"; "https://mail.example.com/inbox"; "https://api.example.com/v1/sync" |]))
    "https://api.example.com/v1/sync"

expectErrContains "cross-origin redirect blocked" "evil.example.com"
    (simulateNavigation mailOrigins [| "https://mail.example.com/"; "https://evil.example.com/phish" |])

expectErrContains "scheme downgrade redirect blocked" "http://mail.example.com"
    (simulateNavigation mailOrigins [| "https://mail.example.com/"; "http://mail.example.com/insecure" |])

expectErrContains "port mismatch redirect blocked" ":8443"
    (simulateNavigation mailOrigins [| "https://mail.example.com/"; "https://mail.example.com:8443/admin" |])

expectErrContains "userinfo spoof redirect blocked" "evil.com"
    (simulateNavigation mailOrigins [| "https://mail.example.com/"; "https://mail.example.com@evil.com/steal" |])

// Subresource enforcement
check "same-origin image subresource allowed" (checkPwaOriginAllowed mailOrigins "https://mail.example.com/assets/logo.png")
check "allowlisted api subresource allowed" (checkPwaOriginAllowed mailOrigins "https://api.example.com/v1/avatar.png")
check "cross-origin tracker subresource blocked" (not (checkPwaOriginAllowed mailOrigins "https://tracker.evil.com/pixel.gif"))
check "subdomain spoof subresource blocked" (not (checkPwaOriginAllowed mailOrigins "https://sub.mail.example.com/script.js"))
check "suffix spoof subresource blocked" (not (checkPwaOriginAllowed mailOrigins "https://mail.example.com.attacker.net/a.css"))
check "file subresource blocked" (not (checkPwaOriginAllowed mailOrigins "file:///etc/hosts"))
check "data subresource blocked" (not (checkPwaOriginAllowed mailOrigins "data:image/svg+xml,<svg/>"))

// ============================================================================
// 4. Multi-profile isolation & netPolicy attenuation
// ============================================================================

let pPersonal = expectOk "mail personal profile" (createProfile reg "pwa:mail.example.com" "personal" "Personal")
let pWork = expectOk "mail work profile" (createProfileWithPolicy reg "pwa:mail.example.com" "work" "Work" [| "Net"; "VfsScope" |] "origins:https://mail.example.com")

checkEq "mail has 2 profiles" (listProfiles reg "pwa:mail.example.com").Length 2
check "distinct vfs roots" (pPersonal.VfsRootPath <> pWork.VfsRootPath)
checkEq "personal gen 1" pPersonal.Generation 1
checkEq "work gen 1" pWork.Generation 1

// net:full and wildcard rejected
expectErr "reject net:full on pwa" (setProfileNetPolicy reg "pwa:mail.example.com" "personal" "full")
expectErr "reject net wildcard on pwa" (setProfileNetPolicy reg "pwa:mail.example.com" "personal" "origins:*")
expectErrContains "reject out-of-allowlist origin" "not in app allowlist"
    (setProfileNetPolicy reg "pwa:mail.example.com" "work" "origins:https://evil.example.com")

let planPersonal = expectOk "resolve personal" (resolveLaunch reg "pwa:mail.example.com" "personal" 900 640)
let planWork = expectOk "resolve work" (resolveLaunch reg "pwa:mail.example.com" "work" 900 640)

check "personal allows api" (checkPwaPlanUrlAllowed planPersonal "https://api.example.com/v1/threads")
check "work denies api" (not (checkPwaPlanUrlAllowed planWork "https://api.example.com/v1/threads"))
check "work allows mail" (checkPwaPlanUrlAllowed planWork "https://mail.example.com/inbox")

// ============================================================================
// 5. Swappable PwaHost/1 dispatch (two independent host implementations)
// ============================================================================

type RecordedLaunch =
    { HostId: string
      WindowToken: int
      Req: PwaLaunchRequest }

let makeMockHost (hostId: string) (minChrome: bool) (originLock: bool) (nextProcId: int) =
    let launches = ResizeArray<RecordedLaunch>()
    let host : IPwaHost<int, int> =
        { HostId = hostId
          SupportsMinimalChrome = minChrome
          SupportsOriginLock = originLock
          LaunchPwa = fun req winCap ->
              launches.Add { HostId = hostId; WindowToken = winCap; Req = req }
              nextProcId + launches.Count }
    (host, launches)

let (rbtHost, rbtLaunches) = makeMockHost "rbt-browser" true true 100
let (altHost, altLaunches) = makeMockHost "alt-browser" true true 500

let pidA = expectOk "launch personal via rbt-browser" (launchPwaViaHost rbtHost regMail planPersonal 41 900 640)
let pidB = expectOk "launch personal via alt-browser" (launchPwaViaHost altHost regMail planPersonal 77 900 640)
let pidWorkA = expectOk "launch work via rbt-browser" (launchPwaViaHost rbtHost regMail planWork 42 1024 720)

checkEq "rbt-browser proc id 1" pidA 101
checkEq "alt-browser proc id 1" pidB 501
checkEq "rbt-browser proc id 2" pidWorkA 102
checkEq "rbt-browser launch count" rbtLaunches.Count 2
checkEq "alt-browser launch count" altLaunches.Count 1

let reqA = rbtLaunches.[0].Req
let reqB = altLaunches.[0].Req
let reqWork = rbtLaunches.[1].Req

checkEq "both hosts receive identical AppId" reqA.AppId reqB.AppId
checkEq "both hosts receive identical Title" reqA.Title reqB.Title
checkEq "both hosts receive identical StartUrl" reqA.StartUrl reqB.StartUrl
checkEq "both hosts receive identical AllowedOrigins" reqA.AllowedOrigins reqB.AllowedOrigins
checkEq "both hosts receive identical StorageVfsRoot" reqA.StorageVfsRoot reqB.StorageVfsRoot
checkEq "both hosts receive identical MinimalChrome" reqA.MinimalChrome reqB.MinimalChrome
checkEq "both hosts receive identical ProfileId" reqA.ProfileId reqB.ProfileId
checkEq "both hosts receive identical Generation" reqA.Generation reqB.Generation
checkEq "rbt-browser got window token 41" rbtLaunches.[0].WindowToken 41
checkEq "alt-browser got window token 77" altLaunches.[0].WindowToken 77

// Personal vs work storage roots & origins passed through to host
check "host sees distinct storage roots for personal vs work" (reqA.StorageVfsRoot <> reqWork.StorageVfsRoot)
checkEq "host sees personal origins" reqA.AllowedOrigins [| "https://api.example.com"; "https://mail.example.com" |]
checkEq "host sees attenuated work origins" reqWork.AllowedOrigins [| "https://mail.example.com" |]
checkEq "work window dims passed through" (reqWork.WinW, reqWork.WinH) (1024, 720)

// Defensive copy: host mutating req.AllowedOrigins does not mutate plan
reqA.AllowedOrigins.[0] <- "https://tampered.invalid"
check "plan unaffected by host mutation" (checkPwaPlanUrlAllowed planPersonal "https://api.example.com/v1")

// ============================================================================
// 6. Fail-closed host capability rejections
// ============================================================================

let (noOriginLockHost, noOriginLockCalls) = makeMockHost "legacy-browser" true false 900
let (noMinChromeHost, noMinChromeCalls) = makeMockHost "tabbed-only" false true 950
let (emptyIdHost, emptyIdCalls) = makeMockHost "" true true 990
let (badIdHost, badIdCalls) = makeMockHost "bad host" true true 995

expectErrContains "reject host lacking SupportsOriginLock" "origin lock"
    (launchPwaViaHost noOriginLockHost regMail planPersonal 10 800 600)
checkEq "noOriginLockHost callback not invoked" noOriginLockCalls.Count 0

expectErrContains "reject host lacking SupportsMinimalChrome" "minimal chrome"
    (launchPwaViaHost noMinChromeHost regMail planPersonal 11 800 600)
checkEq "noMinChromeHost callback not invoked" noMinChromeCalls.Count 0

expectErrContains "reject empty host id" "host id"
    (launchPwaViaHost emptyIdHost regMail planPersonal 12 800 600)
checkEq "emptyIdHost callback not invoked" emptyIdCalls.Count 0

expectErrContains "reject whitespace host id" "host id"
    (launchPwaViaHost badIdHost regMail planPersonal 13 800 600)
checkEq "badIdHost callback not invoked" badIdCalls.Count 0

// Non-PwaLaunch plans rejected
let nativeApp =
    { AppId = "native:notes"
      Name = "Notes"
      Runner = Native
      ArtifactRef = "Packages/1/notes.rbo"
      DeclaredCaps = [| "VfsScope" |]
      OriginAllowlist = [||]
      MinimalChrome = false }
let _ = expectOk "reg native" (registerApp reg nativeApp)
let _ = expectOk "native prof" (createProfile reg "native:notes" "default" "Default")
let nativePlan = expectOk "native plan" (resolveLaunch reg "native:notes" "default" 640 480)
expectErrContains "reject NativeLaunch in launchPwaViaHost" "not a pwa launch"
    (launchPwaViaHost rbtHost regMail nativePlan 14 640 480)
expectErrContains "reject non-pwa manifest in buildPwaLaunchRequest" "not a pwa"
    (buildPwaLaunchRequest nativeApp planPersonal 800 600)

// Bad window dimensions & malformed PwaLaunch values
expectErr "reject zero width" (buildPwaLaunchRequest regMail planPersonal 0 600)
expectErr "reject negative height" (buildPwaLaunchRequest regMail planPersonal 800 -1)
expectErr "reject excessive width" (buildPwaLaunchRequest regMail planPersonal 20000 600)
expectErr "reject traversal storage root"
    (buildPwaLaunchRequest regMail (PwaLaunch ("https://mail.example.com/", [| "https://mail.example.com" |], "/profiles/../etc", true, "personal", 1)) 800 600)
expectErr "reject startUrl not in plan origins"
    (buildPwaLaunchRequest regMail (PwaLaunch ("https://evil.example.com/", [| "https://mail.example.com" |], "/profiles/pwa/mail.example.com/personal/gen1/pwa-storage", true, "personal", 1)) 800 600)
expectErr "reject poisoned origin in plan"
    (buildPwaLaunchRequest regMail (PwaLaunch ("https://mail.example.com/", [| "javascript:alert(1)" |], "/profiles/pwa/mail.example.com/personal/gen1/pwa-storage", true, "personal", 1)) 800 600)

// ============================================================================
// 7. AppManager/1-style PWA lifecycle: default -> extra -> reset -> regrant -> uninstall
// ============================================================================

let mgrReg = createRegistry ()
let appDef =
    expectOk "mgr register pwa:web-app"
        (registerApp mgrReg
            { AppId = "pwa:web-app"
              Name = "Web App"
              Runner = Pwa
              ArtifactRef = "https://www.sqlite.org/"
              DeclaredCaps = [| "Net"; "VfsScope"; "Fonts/1" |]
              OriginAllowlist = [| expectOk "mgr origin" (extractOrigin "https://www.sqlite.org/") |]
              MinimalChrome = true })

let pDefault = expectOk "mgr create default" (createProfile mgrReg "pwa:web-app" "default" "Default")
let pExtra1 = expectOk "mgr create extra-1" (createProfile mgrReg "pwa:web-app" "extra-1" "Profile 1")
checkEq "mgr 2 profiles" (listProfiles mgrReg "pwa:web-app").Length 2
check "mgr distinct storage" (pDefault.VfsRootPath <> pExtra1.VfsRootPath)

let (mgrHost, mgrLaunches) = makeMockHost "rbt-browser" true true 200
let launch1Plan = expectOk "mgr resolve default gen1" (resolveLaunch mgrReg "pwa:web-app" "default" 820 600)
let _ = expectOk "mgr launch default gen1" (launchPwaViaHost mgrHost appDef launch1Plan 1 820 600)
checkEq "mgr gen1 storage" mgrLaunches.[0].Req.StorageVfsRoot "/profiles/pwa/web-app/default/gen1/pwa-storage"
checkEq "mgr gen1 origins" mgrLaunches.[0].Req.AllowedOrigins [| "https://www.sqlite.org" |]

// Reset default: wipes gen1, bumps gen to 2, revokes netPolicy to off (fail-closed)
let wipesPre = getWipeCount mgrReg
let reset2 = expectOk "mgr reset default -> gen2" (resetProfile mgrReg "pwa:web-app" "default")
checkEq "mgr wipe count bumped" (getWipeCount mgrReg - wipesPre) 1
checkEq "mgr default gen2" reset2.Generation 2
checkEq "mgr default netPolicy off" reset2.NetPolicy "off"
check "mgr wiped gen1 root recorded" (Array.exists (fun s -> s = pDefault.VfsRootPath) (listWipedRoots mgrReg))
// Extra profile must be completely untouched
let extraAfterReset = (getProfile mgrReg "pwa:web-app" "extra-1").Value
checkEq "mgr extra-1 gen still 1" extraAfterReset.Generation 1
checkEq "mgr extra-1 net still allowed" extraAfterReset.NetPolicy "origins:https://www.sqlite.org"

// Post-reset default launch has empty allowlist -> fails closed on ALL origins
let launch2Plan = expectOk "mgr resolve default gen2" (resolveLaunch mgrReg "pwa:web-app" "default" 820 600)
let _ = expectOk "mgr launch default gen2 (fail-closed)" (launchPwaViaHost mgrHost appDef launch2Plan 2 820 600)
checkEq "mgr gen2 storage rotated" mgrLaunches.[1].Req.StorageVfsRoot "/profiles/pwa/web-app/default/gen2/pwa-storage"
checkEq "mgr gen2 allowedOrigins empty" mgrLaunches.[1].Req.AllowedOrigins.Length 0
check "mgr gen2 blocks own startUrl" (not (checkPwaPlanUrlAllowed launch2Plan "https://www.sqlite.org/"))

// Re-grant allowed origin -> gen2 now allows only declared origin
let _ = expectOk "mgr regrant default" (setProfileNetPolicy mgrReg "pwa:web-app" "default" "origins:https://www.sqlite.org")
let launch2Regranted = expectOk "mgr resolve default gen2 regranted" (resolveLaunch mgrReg "pwa:web-app" "default" 820 600)
check "mgr gen2 regranted allows sqlite" (checkPwaPlanUrlAllowed launch2Regranted "https://www.sqlite.org/docs.html")
check "mgr gen2 regranted still blocks other" (not (checkPwaPlanUrlAllowed launch2Regranted "https://example.org/"))

// Second reset bumps monotonically to gen 3
let reset3 = expectOk "mgr reset default -> gen3" (resetProfile mgrReg "pwa:web-app" "default")
checkEq "mgr default gen3" reset3.Generation 3
checkEq "mgr wipe count now 2" (getWipeCount mgrReg - wipesPre) 2

// Host swap for extra-1 works cleanly even after default was reset
let (altMgrHost, altMgrLaunches) = makeMockHost "alt-browser" true true 700
let extraPlan = expectOk "mgr resolve extra-1" (resolveLaunch mgrReg "pwa:web-app" "extra-1" 820 600)
let _ = expectOk "mgr launch extra-1 via alt-browser" (launchPwaViaHost altMgrHost appDef extraPlan 9 820 600)
checkEq "mgr extra-1 via alt host storage" altMgrLaunches.[0].Req.StorageVfsRoot "/profiles/pwa/web-app/extra-1/gen1/pwa-storage"
checkEq "mgr extra-1 via alt host gen" altMgrLaunches.[0].Req.Generation 1

// Uninstall wipes remaining 2 profiles
let wipesBeforeUninstall = getWipeCount mgrReg
let removed = expectOk "mgr uninstall pwa:web-app" (uninstallApp mgrReg "pwa:web-app")
checkEq "mgr uninstall removed 2 profiles" removed 2
checkEq "mgr uninstall recorded 2 wipes" (getWipeCount mgrReg - wipesBeforeUninstall) 2
check "mgr app removed" (getApp mgrReg "pwa:web-app").IsNone

// ============================================================================
// Summary
// ============================================================================

printfn "test_pwa_app_manager: %d passed, %d failed" passed failed
if failed > 0 then
    exit 1
