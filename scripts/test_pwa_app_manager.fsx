#load "../user/packages/app_runner.fs"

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
// Mock PwaHost/1 implementations; launches are observed at the real host callback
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

let (rbtHost, rbtLaunches) = makeMockHost "rbt-browser" true true 100
let (altHost, altLaunches) = makeMockHost "alt-browser" true true 500
let rbtRunner : Runner<int, int> = pwaRunner rbtHost
let altRunner : Runner<int, int> = pwaRunner altHost
checkEq "pwa runner requirement" (runnerRequirement rbtRunner) PwaRequirement
checkEq "independent hosts satisfy the same requirement" (runnerRequirement altRunner) PwaRequirement

let reg : Registry<int, int> = createRegistry ()

let webAppOrigin = expectOk "derive builtin origin" (extractOrigin "https://www.sqlite.org/")
let webAppManifest : AppManifest =
    { AppId = "pwa:web-app"
      Name = "Web App"
      Requirement = PwaRequirement
      ArtifactRef = "https://www.sqlite.org/"
      PackageVersion = None
      DeclaredCaps = [| "Net"; "VfsScope"; "Fonts/1" |]
      OriginAllowlist = [| webAppOrigin |]
      MinimalChrome = false } // must be coerced to true

let regWebApp = expectOk "register pwa:web-app" (registerApp reg rbtRunner webAppManifest)
check "pwa:web-app MinimalChrome enforced" regWebApp.MinimalChrome
checkEq "pwa:web-app allowlist canonical" regWebApp.OriginAllowlist [| "https://www.sqlite.org" |]

let mailManifest : AppManifest =
    { AppId = "pwa:mail.example.com"
      Name = "Example Mail"
      Requirement = PwaRequirement
      ArtifactRef = "https://mail.example.com/inbox"
      PackageVersion = None
      DeclaredCaps = [| "Net"; "VfsScope"; "Fonts/1" |]
      OriginAllowlist = [| "https://MAIL.EXAMPLE.COM:443"; "https://api.example.com" |]
      MinimalChrome = true }

let regMail = expectOk "register pwa:mail.example.com" (registerApp reg rbtRunner mailManifest)
checkEq "mail allowlist sorted & canonical" regMail.OriginAllowlist [| "https://api.example.com"; "https://mail.example.com" |]

// Strict rejections
let regRejected (m: AppManifest) = registerApp reg rbtRunner m
expectErr "reject missing pwa: prefix" (regRejected { webAppManifest with AppId = "web-app" })
expectErr "reject empty pwa slug" (regRejected { webAppManifest with AppId = "pwa:" })
expectErr "reject non-http startUrl" (regRejected { webAppManifest with AppId = "pwa:bad-scheme"; ArtifactRef = "data:text/html,hi" })
expectErr "reject empty origin allowlist" (regRejected { webAppManifest with AppId = "pwa:empty-allow"; OriginAllowlist = [||] })
expectErr "reject startUrl outside allowlist" (regRejected { webAppManifest with AppId = "pwa:mismatch"; ArtifactRef = "https://other.example/" })
expectErr "reject origin entry with path" (regRejected { webAppManifest with AppId = "pwa:with-path"; OriginAllowlist = [| "https://www.sqlite.org/docs" |] })
expectErr "reject requirement the host does not provide" (regRejected { webAppManifest with AppId = "pwa:other-req"; Requirement = "ToyVm/1" })

// Defensive copy on registration
let mutSrc = [| "https://docs.example.com" |]
let docsManifest : AppManifest =
    { AppId = "pwa:docs.example.com"
      Name = "Docs"
      Requirement = PwaRequirement
      ArtifactRef = "https://docs.example.com/"
      PackageVersion = None
      DeclaredCaps = [| "Net" |]
      OriginAllowlist = mutSrc
      MinimalChrome = true }
let _ = expectOk "register docs" (registerApp reg rbtRunner docsManifest)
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

let mailPolicy = "origins:https://api.example.com,https://mail.example.com"
let netCaps = [| "Net"; "VfsScope" |]
let pPersonal = expectOk "mail personal profile" (createProfileWithPolicy reg "pwa:mail.example.com" "personal" "Personal" netCaps mailPolicy)
let pWork = expectOk "mail work profile" (createProfileWithPolicy reg "pwa:mail.example.com" "work" "Work" netCaps "origins:https://mail.example.com")

checkEq "mail has 2 profiles" (listProfiles reg "pwa:mail.example.com").Length 2
check "distinct vfs roots" (pPersonal.VfsRootPath <> pWork.VfsRootPath)
checkEq "personal gen 1" pPersonal.Generation 1
checkEq "work gen 1" pWork.Generation 1

// net:full and wildcard rejected
expectErr "reject net:full on pwa" (setProfileNetPolicy reg "pwa:mail.example.com" "personal" "full")
expectErr "reject net wildcard on pwa" (setProfileNetPolicy reg "pwa:mail.example.com" "personal" "origins:*")
expectErrContains "reject out-of-allowlist origin" "not in app allowlist"
    (setProfileNetPolicy reg "pwa:mail.example.com" "work" "origins:https://evil.example.com")

// ============================================================================
// 5. Swappable PwaHost/1: same app, two hosts, two independent parent registries
// ============================================================================

let altReg : Registry<int, int> = createRegistry ()
let _ = expectOk "alt register mail" (registerApp altReg altRunner mailManifest)
let _ = expectOk "alt personal profile" (createProfileWithPolicy altReg "pwa:mail.example.com" "personal" "Personal" netCaps mailPolicy)

let pidA = expectOk "launch personal via rbt-browser" (launch reg "pwa:mail.example.com" "personal" 900 640 41)
checkEq "rbt launch did not reach alt host" altLaunches.Count 0
let pidB = expectOk "launch personal via alt-browser" (launch altReg "pwa:mail.example.com" "personal" 900 640 77)
let pidWorkA = expectOk "launch work via rbt-browser" (launch reg "pwa:mail.example.com" "work" 1024 720 42)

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
checkEq "both hosts receive identical MinimalChrome" reqA.MinimalChrome reqB.MinimalChrome
checkEq "both hosts receive identical ProfileId" reqA.ProfileId reqB.ProfileId
checkEq "both hosts receive identical Generation" reqA.Generation reqB.Generation
check "both hosts receive the personal gen1 storage"
    (reqA.StorageVfsRoot.EndsWith("/personal/gen1/pwa-storage") && reqB.StorageVfsRoot.EndsWith("/personal/gen1/pwa-storage"))
checkEq "host sees app id" reqA.AppId "pwa:mail.example.com"
checkEq "host sees title" reqA.Title "Example Mail"
checkEq "host sees start url" reqA.StartUrl "https://mail.example.com/inbox"
check "host sees minimal chrome" reqA.MinimalChrome
checkEq "rbt-browser got window token 41" rbtLaunches.[0].WindowToken 41
checkEq "alt-browser got window token 77" altLaunches.[0].WindowToken 77

// Personal vs work storage roots & origins passed through to host
check "host storage under profile root" (reqA.StorageVfsRoot.StartsWith(pPersonal.VfsRootPath + "/"))
check "host sees distinct storage roots for personal vs work" (reqA.StorageVfsRoot <> reqWork.StorageVfsRoot)
checkEq "host sees personal origins" reqA.AllowedOrigins [| "https://api.example.com"; "https://mail.example.com" |]
checkEq "host sees attenuated work origins" reqWork.AllowedOrigins [| "https://mail.example.com" |]
checkEq "work window dims passed through" (reqWork.WinW, reqWork.WinH) (1024, 720)
check "personal allows api" (checkPwaOriginAllowed reqA.AllowedOrigins "https://api.example.com/v1/threads")
check "work denies api" (not (checkPwaOriginAllowed reqWork.AllowedOrigins "https://api.example.com/v1/threads"))
check "work allows mail" (checkPwaOriginAllowed reqWork.AllowedOrigins "https://mail.example.com/inbox")

// Defensive copy: a host mutating its request changes neither registry nor later launches
reqA.AllowedOrigins.[0] <- "https://tampered.invalid"
checkEq "manifest unaffected by host mutation" (getApp reg "pwa:mail.example.com").Value.OriginAllowlist [| "https://api.example.com"; "https://mail.example.com" |]
checkEq "policy unaffected by host mutation" (getProfile reg "pwa:mail.example.com" "personal").Value.NetPolicy mailPolicy
let _ = expectOk "relaunch after host mutation" (launch reg "pwa:mail.example.com" "personal" 900 640 43)
checkEq "relaunch origins unaffected by host mutation" rbtLaunches.[rbtLaunches.Count - 1].Req.AllowedOrigins [| "https://api.example.com"; "https://mail.example.com" |]
checkEq "other parent unaffected by host mutation" reqB.AllowedOrigins [| "https://api.example.com"; "https://mail.example.com" |]

// Offline: the origin policy grants nothing without the Net capability
let _ = expectOk "no-Net profile" (createProfileWithPolicy reg "pwa:mail.example.com" "no-net" "No Net" [| "VfsScope" |] mailPolicy)
let _ = expectOk "no-Net launch" (launch reg "pwa:mail.example.com" "no-net" 900 640 44)
checkEq "no Net grant gives host no origins" rbtLaunches.[rbtLaunches.Count - 1].Req.AllowedOrigins.Length 0

// Revoking one host's runner leaves the other parent's binding working
let rbtBeforeRevoke = rbtLaunches.Count
revokeRunner rbtRunner
expectErr "revoked rbt-browser cannot launch" (launch reg "pwa:mail.example.com" "personal" 900 640 45)
checkEq "revoked rbt-browser host not invoked" rbtLaunches.Count rbtBeforeRevoke
checkEq "alt-browser still launches" (expectOk "alt after rbt revoke" (launch altReg "pwa:mail.example.com" "personal" 900 640 78)) 502

// ============================================================================
// 6. Fail-closed host capability rejections (malformed hosts denied at launch)
// ============================================================================

let checkHostRejected (name: string) (substr: string) (hostId: string) (minChrome: bool) (originLock: bool) =
    let (host, calls) = makeMockHost hostId minChrome originLock 900
    let r : Registry<int, int> = createRegistry ()
    let _ = expectOk (name + ": register") (registerApp r (pwaRunner host) mailManifest)
    let _ = expectOk (name + ": profile") (createProfileWithPolicy r "pwa:mail.example.com" "personal" "Personal" netCaps mailPolicy)
    expectErrContains name substr (launch r "pwa:mail.example.com" "personal" 800 600 10)
    checkEq (name + ": callback not invoked") calls.Count 0

checkHostRejected "reject host lacking SupportsOriginLock" "origin lock" "legacy-browser" true false
checkHostRejected "reject host lacking SupportsMinimalChrome" "minimal chrome" "tabbed-only" false true
checkHostRejected "reject empty host id" "host id" "" true true
checkHostRejected "reject whitespace host id" "host id" "bad host" true true
checkHostRejected "reject control char host id" "host id" "bad\nhost" true true

// ----------------------------------------------------------------------------
// Adversarial LaunchRequests. A pass-through provider captures genuine requests,
// then each case corrupts exactly one aspect.
// ----------------------------------------------------------------------------

let captured = ResizeArray<LaunchRequest>()
let captureRunner : Runner<int, int> =
    createRunner PwaRequirement (fun m -> Ok m) (fun req _ -> captured.Add req; Ok captured.Count)
let capReg : Registry<int, int> = createRegistry ()
let _ = expectOk "capture register" (registerApp capReg captureRunner regMail)
let _ = expectOk "capture personal" (createProfileWithPolicy capReg "pwa:mail.example.com" "personal" "Personal" netCaps mailPolicy)
let _ = expectOk "capture work" (createProfileWithPolicy capReg "pwa:mail.example.com" "work" "Work" netCaps "origins:https://mail.example.com")
let _ = expectOk "capture personal launch" (launch capReg "pwa:mail.example.com" "personal" 800 600 1)
let _ = expectOk "capture work launch" (launch capReg "pwa:mail.example.com" "work" 800 600 1)
let goodReq : LaunchRequest = captured.[0]
let workReq : LaunchRequest = captured.[1]

let withApp (f: AppManifest -> AppManifest) : LaunchRequest = { goodReq with App = f goodReq.App }
let withProfile (f: ProfileSpec -> ProfileSpec) : LaunchRequest = { goodReq with Profile = f goodReq.Profile }
let withDims (w: int) (h: int) : LaunchRequest = { goodReq with WinW = w; WinH = h }

// Baseline: without this the rejections below could all pass vacuously.
let built = expectOk "genuine request builds" (buildPwaLaunchRequest goodReq)
checkEq "built app id" built.AppId "pwa:mail.example.com"
checkEq "built origins" built.AllowedOrigins [| "https://api.example.com"; "https://mail.example.com" |]
checkEq "built dims" (built.WinW, built.WinH) (800, 600)
check "built storage under profile root" (built.StorageVfsRoot.StartsWith(goodReq.Profile.VfsRootPath + "/"))
check "built minimal chrome" built.MinimalChrome

// Window dimensions
expectErr "reject zero width" (buildPwaLaunchRequest (withDims 0 600))
expectErr "reject negative height" (buildPwaLaunchRequest (withDims 800 -1))
expectErr "reject excessive width" (buildPwaLaunchRequest (withDims 20000 600))

// Identity mismatches
expectErr "reject non-pwa requirement" (buildPwaLaunchRequest (withApp (fun a -> { a with Requirement = "ToyVm/1" })))
expectErr "reject malformed pwa app id" (buildPwaLaunchRequest (withApp (fun a -> { a with AppId = "pwa:../evil" })))
expectErr "reject app/profile mismatch via app" (buildPwaLaunchRequest (withApp (fun a -> { a with AppId = "pwa:other.example.com" })))
expectErr "reject app/profile mismatch via profile" (buildPwaLaunchRequest (withProfile (fun p -> { p with AppId = "pwa:other.example.com" })))
expectErr "reject traversal profile id" (buildPwaLaunchRequest (withProfile (fun p -> { p with ProfileId = "../work" })))
expectErr "reject zero generation" (buildPwaLaunchRequest (withProfile (fun p -> { p with Generation = 0 })))
expectErr "reject inactive profile" (buildPwaLaunchRequest (withProfile (fun p -> { p with Active = false })))

// Storage roots
expectErr "reject traversal storage root" (buildPwaLaunchRequest (withProfile (fun p -> { p with VfsRootPath = "/profiles/../etc" })))
expectErr "reject relative storage root" (buildPwaLaunchRequest (withProfile (fun p -> { p with VfsRootPath = "profiles/x" })))
expectErr "reject empty storage root" (buildPwaLaunchRequest (withProfile (fun p -> { p with VfsRootPath = "" })))
expectErr "reject storage root of another profile" (buildPwaLaunchRequest (withProfile (fun p -> { p with VfsRootPath = workReq.Profile.VfsRootPath })))
expectErr "reject storage root outside profiles" (buildPwaLaunchRequest (withProfile (fun p -> { p with VfsRootPath = "/etc" })))

// URLs and origins
expectErr "reject startUrl not in allowlist" (buildPwaLaunchRequest (withApp (fun a -> { a with ArtifactRef = "https://evil.example.com/" })))
expectErr "reject javascript startUrl" (buildPwaLaunchRequest (withApp (fun a -> { a with ArtifactRef = "javascript:alert(1)" })))
expectErr "reject userinfo startUrl" (buildPwaLaunchRequest (withApp (fun a -> { a with ArtifactRef = "https://mail.example.com@evil.com/" })))
expectErr "reject empty allowlist" (buildPwaLaunchRequest (withApp (fun a -> { a with OriginAllowlist = [||] })))
expectErr "reject poisoned allowlist" (buildPwaLaunchRequest (withApp (fun a -> { a with OriginAllowlist = [| "javascript:alert(1)" |] })))
expectErr "reject poisoned origin in policy" (buildPwaLaunchRequest (withProfile (fun p -> { p with NetPolicy = "origins:javascript:alert(1)" })))
expectErr "reject startUrl not in policy origins" (buildPwaLaunchRequest (withProfile (fun p -> { p with NetPolicy = "origins:https://api.example.com" })))

// Widening beyond the manifest
expectErr "reject policy widened to undeclared origin" (buildPwaLaunchRequest (withProfile (fun p -> { p with NetPolicy = mailPolicy + ",https://evil.example.com" })))
expectErr "reject policy widened to full" (buildPwaLaunchRequest (withProfile (fun p -> { p with NetPolicy = "full" })))
expectErr "reject wildcard policy" (buildPwaLaunchRequest (withProfile (fun p -> { p with NetPolicy = "origins:*" })))
expectErr "reject undeclared granted cap" (buildPwaLaunchRequest (withProfile (fun p -> { p with GrantedCaps = [| "Net"; "Ring3" |] })))
check "minimal chrome cannot be dropped"
    (match buildPwaLaunchRequest (withApp (fun a -> { a with MinimalChrome = false })) with
     | Ok r -> r.MinimalChrome
     | Err _ -> true)

// Offline requests build with no origins at all
checkEq "policy off builds offline" (expectOk "build policy off" (buildPwaLaunchRequest (withProfile (fun p -> { p with NetPolicy = "off" })))).AllowedOrigins.Length 0
checkEq "missing Net builds offline" (expectOk "build no Net" (buildPwaLaunchRequest (withProfile (fun p -> { p with GrantedCaps = [| "VfsScope" |] })))).AllowedOrigins.Length 0

// Profile lifetime on PWA requests. Keep after the cases above: it ends goodReq and workReq.
let sameToken (a: LaunchRequest) (b: LaunchRequest) : bool =
    sameProfileToken a.ProfileToken b.ProfileToken
check "personal and work tokens differ" (not (sameToken goodReq workReq))
check "record update keeps the token" (sameToken goodReq (withDims 1024 768))
let personalEnded = ref 0
let workEnded = ref 0
goodReq.OnProfileRevoke (fun () -> personalEnded.Value <- personalEnded.Value + 1)
workReq.OnProfileRevoke (fun () -> workEnded.Value <- workEnded.Value + 1)
let relaunchPersonal (name: string) : LaunchRequest =
    let _ = expectOk name (launch capReg "pwa:mail.example.com" "personal" 800 600 1)
    captured.[captured.Count - 1]
let _ = expectOk "capture policy change" (setProfileNetPolicy capReg "pwa:mail.example.com" "personal" "origins:https://mail.example.com")
check "policy change revokes the pwa launch" (not (goodReq.IsCurrent ()))
check "policy change keeps the pwa token" (sameToken goodReq (relaunchPersonal "capture relaunch after policy change"))
checkEq "policy change fires no profile callback" (personalEnded.Value, workEnded.Value) (0, 0)
let _ = expectOk "capture reset personal" (resetProfile capReg "pwa:mail.example.com" "personal")
checkEq "pwa reset fires only the personal callback" (personalEnded.Value, workEnded.Value) (1, 0)
check "pwa reset issues a new token" (not (sameToken goodReq (relaunchPersonal "capture relaunch after reset")))
let _ = expectOk "capture uninstall" (uninstallApp capReg "pwa:mail.example.com")
checkEq "pwa uninstall fires only the work callback" (personalEnded.Value, workEnded.Value) (1, 1)

// The same start-URL rule holds through real dispatch
let (startHost, startLaunches) = makeMockHost "rbt-browser" true true 800
let startReg : Registry<int, int> = createRegistry ()
let _ = expectOk "start register" (registerApp startReg (pwaRunner startHost) mailManifest)
let _ = expectOk "start api-only profile" (createProfileWithPolicy startReg "pwa:mail.example.com" "api-only" "Api Only" netCaps "origins:https://api.example.com")
expectErr "launch rejects startUrl outside granted origins" (launch startReg "pwa:mail.example.com" "api-only" 800 600 1)
expectErr "launch rejects bad dimensions" (launch startReg "pwa:mail.example.com" "api-only" 0 600 1)
checkEq "rejected launches never reach host" startLaunches.Count 0

// Native apps cannot be routed to a PWA host, nor built into a PWA request
let nativeReqs = ResizeArray<LaunchRequest>()
let nativeProvider : Runner<int, int> = nativeRunner (fun req _ -> nativeReqs.Add req; Ok 1)
let nativeApp : AppManifest =
    { AppId = "native:notes"
      Name = "Notes"
      Requirement = runnerRequirement nativeProvider
      ArtifactRef = "Packages/1/notes.rbo"
      PackageVersion = None
      DeclaredCaps = [| "VfsScope" |]
      OriginAllowlist = [||]
      MinimalChrome = false }
expectErr "reject native app on pwa runner" (registerApp startReg (pwaRunner startHost) nativeApp)
let _ = expectOk "reg native" (registerApp startReg nativeProvider nativeApp)
let _ = expectOk "native prof" (createProfile startReg "native:notes" "default" "Default")
let _ = expectOk "native launch" (launch startReg "native:notes" "default" 640 480 14)
checkEq "native callback invoked" nativeReqs.Count 1
checkEq "native launch did not reach pwa host" startLaunches.Count 0
expectErr "reject native request in buildPwaLaunchRequest" (buildPwaLaunchRequest nativeReqs.[0])

// ============================================================================
// 7. AppManager/1-style PWA lifecycle: default -> extra -> reset -> regrant -> uninstall
// ============================================================================

let mgrReg : Registry<int, int> = createRegistry ()
let (mgrHost, mgrLaunches) = makeMockHost "rbt-browser" true true 200
let mgrRunner : Runner<int, int> = pwaRunner mgrHost
let sqlitePolicy = "origins:https://www.sqlite.org"
let _ = expectOk "mgr register pwa:web-app" (registerApp mgrReg mgrRunner { webAppManifest with MinimalChrome = true })

let pDefault = expectOk "mgr create default" (createProfile mgrReg "pwa:web-app" "default" "Default")
let pExtra1 = expectOk "mgr create extra-1" (createProfile mgrReg "pwa:web-app" "extra-1" "Profile 1")
checkEq "mgr default is persistent" pDefault.Mode PrivatePersistent
checkEq "mgr default policy covers declared origin" pDefault.NetPolicy sqlitePolicy
let _ = expectOk "mgr grant default Net" (setProfileCaps mgrReg "pwa:web-app" "default" netCaps)
let _ = expectOk "mgr grant extra-1 Net" (setProfileCaps mgrReg "pwa:web-app" "extra-1" netCaps)
checkEq "mgr 2 profiles" (listProfiles mgrReg "pwa:web-app").Length 2
check "mgr distinct storage" (pDefault.VfsRootPath <> pExtra1.VfsRootPath)

let mgrLaunch (name: string) (profileId: string) : PwaLaunchRequest =
    let before = mgrLaunches.Count
    let _ = expectOk name (launch mgrReg "pwa:web-app" profileId 820 600 1)
    checkEq (name + " host invoked once") mgrLaunches.Count (before + 1)
    mgrLaunches.[before].Req

let gen1 = mgrLaunch "mgr launch default gen1" "default"
check "mgr gen1 storage" (gen1.StorageVfsRoot.EndsWith("/default/gen1/pwa-storage"))
checkEq "mgr gen1 origins" gen1.AllowedOrigins [| "https://www.sqlite.org" |]

// Reset default: wipes gen1, bumps gen to 2, revokes netPolicy to off (fail-closed)
let wipesPre = getWipeCount mgrReg
let reset2 = expectOk "mgr reset default -> gen2" (resetProfile mgrReg "pwa:web-app" "default")
checkEq "mgr wipe count bumped" (getWipeCount mgrReg - wipesPre) 1
checkEq "mgr default gen2" reset2.Generation 2
checkEq "mgr default netPolicy off" reset2.NetPolicy "off"
checkEq "mgr default caps revoked" reset2.GrantedCaps.Length 0
check "mgr wiped gen1 root recorded" (Array.exists (fun s -> s = pDefault.VfsRootPath) (listWipedRoots mgrReg))
// Extra profile must be completely untouched
let extraAfterReset = (getProfile mgrReg "pwa:web-app" "extra-1").Value
checkEq "mgr extra-1 gen still 1" extraAfterReset.Generation 1
checkEq "mgr extra-1 net still allowed" extraAfterReset.NetPolicy sqlitePolicy
checkEq "mgr extra-1 caps still granted" extraAfterReset.GrantedCaps netCaps

// Post-reset default launch has empty allowlist -> fails closed on ALL origins
let gen2 = mgrLaunch "mgr launch default gen2 (fail-closed)" "default"
check "mgr gen2 storage rotated" (gen2.StorageVfsRoot.EndsWith("/default/gen2/pwa-storage"))
checkEq "mgr gen2 allowedOrigins empty" gen2.AllowedOrigins.Length 0
check "mgr gen2 blocks own startUrl" (not (checkPwaOriginAllowed gen2.AllowedOrigins "https://www.sqlite.org/"))

// Re-grant allowed origin and Net -> gen2 now allows only the declared origin
let _ = expectOk "mgr regrant default policy" (setProfileNetPolicy mgrReg "pwa:web-app" "default" sqlitePolicy)
checkEq "mgr policy alone stays offline" (mgrLaunch "mgr launch policy only" "default").AllowedOrigins.Length 0
let _ = expectOk "mgr regrant default Net" (setProfileCaps mgrReg "pwa:web-app" "default" netCaps)
let gen2Regranted = mgrLaunch "mgr launch default gen2 regranted" "default"
check "mgr gen2 regranted allows sqlite" (checkPwaOriginAllowed gen2Regranted.AllowedOrigins "https://www.sqlite.org/docs.html")
check "mgr gen2 regranted still blocks other" (not (checkPwaOriginAllowed gen2Regranted.AllowedOrigins "https://example.org/"))

// Second reset bumps monotonically to gen 3
let reset3 = expectOk "mgr reset default -> gen3" (resetProfile mgrReg "pwa:web-app" "default")
checkEq "mgr default gen3" reset3.Generation 3
checkEq "mgr wipe count now 2" (getWipeCount mgrReg - wipesPre) 2

// Extra-1 still launches from its own gen1 storage after default was reset
let extraReq = mgrLaunch "mgr launch extra-1" "extra-1"
check "mgr extra-1 storage" (extraReq.StorageVfsRoot.EndsWith("/extra-1/gen1/pwa-storage"))
checkEq "mgr extra-1 gen" extraReq.Generation 1
checkEq "mgr extra-1 origins" extraReq.AllowedOrigins [| "https://www.sqlite.org" |]

// Uninstall wipes remaining 2 profiles
let wipesBeforeUninstall = getWipeCount mgrReg
let removed = expectOk "mgr uninstall pwa:web-app" (uninstallApp mgrReg "pwa:web-app")
checkEq "mgr uninstall removed 2 profiles" removed 2
checkEq "mgr uninstall recorded 2 wipes" (getWipeCount mgrReg - wipesBeforeUninstall) 2
check "mgr app removed" (getApp mgrReg "pwa:web-app").IsNone
let mgrCallsAtUninstall = mgrLaunches.Count
expectErr "mgr launch after uninstall" (launch mgrReg "pwa:web-app" "extra-1" 820 600 1)

// Reinstall bound to a different host: old profiles and grants do not return
let (swapHost, swapLaunches) = makeMockHost "alt-browser" true true 700
let _ = expectOk "mgr reinstall on alt host" (registerApp mgrReg (pwaRunner swapHost) webAppManifest)
checkEq "mgr reinstall has no profiles" (listProfiles mgrReg "pwa:web-app").Length 0
expectErr "mgr stale profile not launchable" (launch mgrReg "pwa:web-app" "extra-1" 820 600 1)
let _ = expectOk "mgr recreate extra-1" (createProfileWithPolicy mgrReg "pwa:web-app" "extra-1" "Profile 1" netCaps sqlitePolicy)
checkEq "mgr reinstalled app uses new host" (expectOk "mgr launch on alt host" (launch mgrReg "pwa:web-app" "extra-1" 820 600 9)) 701
checkEq "mgr new host got window" swapLaunches.[0].WindowToken 9
checkEq "mgr old host not invoked after uninstall" mgrLaunches.Count mgrCallsAtUninstall

// ============================================================================
// Summary
// ============================================================================

printfn "test_pwa_app_manager: %d passed, %d failed" passed failed
if failed > 0 then
    exit 1
