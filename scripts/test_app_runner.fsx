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
    | Err e when e.Contains(substr) ->
        passed <- passed + 1
    | other ->
        failed <- failed + 1
        eprintfn "FAIL: %s expected Err containing %A, got %A" name substr other

// ============================================================================
// Capturing providers: every launch assertion below observes a real callback
// ============================================================================

type Capture =
    { Provider: Runner<int, int>
      Reqs: ResizeArray<LaunchRequest>
      Windows: ResizeArray<int> }

let captureVia (mk: (LaunchRequest -> int -> ArResult<int>) -> Runner<int, int>) (pidBase: int) : Capture =
    let reqs = ResizeArray<LaunchRequest>()
    let windows = ResizeArray<int>()
    let provider =
        mk (fun req window ->
            reqs.Add req
            windows.Add window
            Ok (pidBase + reqs.Count))
    { Provider = provider; Reqs = reqs; Windows = windows }

let captureCustom (requirement: string) (pidBase: int) : Capture =
    captureVia (fun cb -> createRunner requirement (fun m -> Ok m) cb) pidBase

let lastReq (c: Capture) : LaunchRequest = c.Reqs.[c.Reqs.Count - 1]

// Registers a cleanup on the request and returns its invocation counter.
let watch (req: LaunchRequest) : int ref =
    let n = ref 0
    req.OnRevoke (fun () -> n.Value <- n.Value + 1)
    n

type ManagedCall =
    { Elf: string
      CapRoot: string
      Token: int
      ManagedReq: LaunchRequest }

let captureManaged
    (mk: (LaunchRequest -> string -> string -> int -> ArResult<int>) -> Runner<int, int>)
    (pidBase: int)
    : Runner<int, int> * ResizeArray<ManagedCall> =
    let calls = ResizeArray<ManagedCall>()
    let provider =
        mk (fun req elf capRoot window ->
            calls.Add { Elf = elf; CapRoot = capRoot; Token = window; ManagedReq = req }
            Ok (pidBase + calls.Count))
    (provider, calls)

let native = captureVia (fun cb -> nativeRunner cb) 100

let flatpakCalls = ResizeArray<LaunchRequest * FlatpakSettings * int>()
let flatpakProvider : Runner<int, int> =
    flatpakRunner (fun req settings window ->
        flatpakCalls.Add ((req, settings, window))
        Ok (200 + flatpakCalls.Count))

let pwaCalls = ResizeArray<PwaLaunchRequest * int>()
let pwaHost : IPwaHost<int, int> =
    { HostId = "test-browser"
      SupportsMinimalChrome = true
      SupportsOriginLock = true
      LaunchPwa = fun req window ->
          pwaCalls.Add ((req, window))
          300 + pwaCalls.Count }
let pwaProvider : Runner<int, int> = pwaRunner pwaHost

let (dotnetProvider, dotnetCalls) = captureManaged (fun cb -> dotnetAotRunner cb) 400
let (beamProvider, beamCalls) = captureManaged (fun cb -> beamRunner cb) 500
let (jvmProvider, jvmCalls) = captureManaged (fun cb -> jvmRunner cb) 600
let (wasiProvider, wasiCalls) = captureManaged (fun cb -> wasiRunner cb) 700

checkEq "AppRunnerInterface constant" AppRunnerInterface "AppRunner/1"
checkEq "pwa provider requirement" (runnerRequirement pwaProvider) PwaRequirement
checkEq "custom provider requirement" (runnerRequirement (captureCustom "ToyVm/1" 0).Provider) "ToyVm/1"

let builtinRequirements =
    [| native.Provider; flatpakProvider; pwaProvider; dotnetProvider; beamProvider; jvmProvider; wasiProvider |]
    |> Array.map runnerRequirement
checkEq "7 distinct builtin requirements" (Array.distinct builtinRequirements).Length 7

// ============================================================================
// 1. Register all 7 providers and verify uniform AppManager operations
// ============================================================================

let reg : Registry<int, int> = createRegistry ()
checkEq "initial apps empty" (listApps reg).Length 0
checkEq "initial profiles empty" (listAllProfiles reg).Length 0
checkEq "initial wipe count 0" (getWipeCount reg) 0

let nativeApp : AppManifest =
    { AppId = "native:notes"
      Name = "Notes"
      Requirement = runnerRequirement native.Provider
      ArtifactRef = "Packages/1/pkg_notes.rbo"
      PackageVersion = None
      DeclaredCaps = [| "VfsScope"; "BlockLease"; "Fonts/1" |]
      OriginAllowlist = [||]
      MinimalChrome = false }

let flatpakApp : AppManifest =
    { AppId = "org.mozilla.firefox"
      Name = "Firefox"
      Requirement = runnerRequirement flatpakProvider
      ArtifactRef = "flatpak:org.mozilla.firefox/x86_64/stable"
      PackageVersion = None
      DeclaredCaps = [| "VfsScope"; "Net"; "Fonts/1"; "Audio/1" |]
      OriginAllowlist = [||]
      MinimalChrome = false }

let pwaApp : AppManifest =
    { AppId = "pwa:mail.example.com"
      Name = "Example Mail"
      Requirement = PwaRequirement
      ArtifactRef = "https://mail.example.com/inbox"
      PackageVersion = None
      DeclaredCaps = [| "Net"; "VfsScope"; "Fonts/1" |]
      OriginAllowlist = [| "https://MAIL.example.com:443"; "https://api.example.com" |]
      MinimalChrome = false } // intentionally false; the PWA provider must enforce true

let dotnetApp : AppManifest =
    { AppId = "dotnet:hello-aot"
      Name = "Hello NativeAOT"
      Requirement = runnerRequirement dotnetProvider
      ArtifactRef = "Packages/1/hello_aot.pkg"
      PackageVersion = None
      DeclaredCaps = [| "VfsScope"; "Fonts/1" |]
      OriginAllowlist = [||]
      MinimalChrome = false }

let beamApp : AppManifest =
    { AppId = "beam:telemetry"
      Name = "BEAM Telemetry"
      Requirement = runnerRequirement beamProvider
      ArtifactRef = "Packages/1/telemetry.beam"
      PackageVersion = None
      DeclaredCaps = [| "VfsScope"; "Net" |]
      OriginAllowlist = [||]
      MinimalChrome = false }

let jvmApp : AppManifest =
    { AppId = "jvm:calc-demo"
      Name = "JVM Calc"
      Requirement = runnerRequirement jvmProvider
      ArtifactRef = "Packages/1/calc_demo.jar"
      PackageVersion = None
      DeclaredCaps = [| "VfsScope" |]
      OriginAllowlist = [||]
      MinimalChrome = false }

let wasiApp : AppManifest =
    { AppId = "wasi:image-filter"
      Name = "WASI Filter"
      Requirement = runnerRequirement wasiProvider
      ArtifactRef = "Packages/1/image_filter.wasm"
      PackageVersion = None
      DeclaredCaps = [| "VfsScope" |]
      OriginAllowlist = [||]
      MinimalChrome = false }

let regNative = expectOk "register native" (registerApp reg native.Provider nativeApp)
let regFlatpak = expectOk "register flatpak" (registerApp reg flatpakProvider flatpakApp)
let regPwa = expectOk "register pwa" (registerApp reg pwaProvider pwaApp)
let regDotnet = expectOk "register dotnet" (registerApp reg dotnetProvider dotnetApp)
let regBeam = expectOk "register beam" (registerApp reg beamProvider beamApp)
let regJvm = expectOk "register jvm" (registerApp reg jvmProvider jvmApp)
let regWasi = expectOk "register wasi" (registerApp reg wasiProvider wasiApp)

checkEq "7 apps registered" (listApps reg).Length 7
expectErr "duplicate register rejected" (registerApp reg native.Provider nativeApp)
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
// 2. Native & managed runtime launches reach their own callbacks
// ============================================================================

let np = expectOk "native profile" (createProfileWithPolicy reg "native:notes" "default" "Default" [| "BlockLease"; "VfsScope" |] "off")
checkEq "createProfileWithPolicy is persistent" np.Mode PrivatePersistent
checkEq "native launch pid" (expectOk "native launch" (launch reg "native:notes" "default" 960 640 11)) 101
checkEq "native callback invoked once" native.Reqs.Count 1
checkEq "native window forwarded" native.Windows.[0] 11
let nativeReq1 = native.Reqs.[0]
checkEq "native artifact" nativeReq1.App.ArtifactRef "Packages/1/pkg_notes.rbo"
checkEq "native app id" nativeReq1.App.AppId "native:notes"
checkEq "native profile id" nativeReq1.Profile.ProfileId "default"
checkEq "native gen" nativeReq1.Profile.Generation 1
checkEq "native caps are the granted subset" nativeReq1.Profile.GrantedCaps [| "BlockLease"; "VfsScope" |]
checkEq "native vfs root is the profile root" nativeReq1.Profile.VfsRootPath np.VfsRootPath
checkEq "native dims" (nativeReq1.WinW, nativeReq1.WinH) (960, 640)
check "native request current" (nativeReq1.IsCurrent ())

let checkManaged (appId: string) (calls: ResizeArray<ManagedCall>) (firstPid: int) (elf: string) (artifact: string) =
    let p = expectOk ("create profile " + appId) (createProfile reg appId "default" "Default")
    checkEq (appId + " createProfile is persistent") p.Mode PrivatePersistent
    checkEq (appId + " pid") (expectOk ("launch " + appId) (launch reg appId "default" 1024 768 21)) firstPid
    checkEq (appId + " callback invoked once") calls.Count 1
    let c = calls.[0]
    checkEq (appId + " window forwarded") c.Token 21
    checkEq (appId + " elf") c.Elf elf
    checkEq (appId + " artifact") c.ManagedReq.App.ArtifactRef artifact
    check (appId + " cap root under profile root") (c.CapRoot.StartsWith(p.VfsRootPath + "/"))
    check (appId + " cap root suffix") (c.CapRoot.EndsWith("/default/gen1/cap"))
    check (appId + " cap root names app") (c.CapRoot.Contains(appId))
    checkEq (appId + " profileId") c.ManagedReq.Profile.ProfileId "default"
    checkEq (appId + " gen") c.ManagedReq.Profile.Generation 1

checkManaged "dotnet:hello-aot" dotnetCalls 401 "/runtimes/dotnet_aot_guest.elf" "Packages/1/hello_aot.pkg"
checkManaged "beam:telemetry" beamCalls 501 "/runtimes/beam_guest.elf" "Packages/1/telemetry.beam"
checkManaged "jvm:calc-demo" jvmCalls 601 "/runtimes/jvm_guest.elf" "Packages/1/calc_demo.jar"
checkManaged "wasi:image-filter" wasiCalls 701 "/runtimes/wasi_guest.elf" "Packages/1/image_filter.wasm"
checkEq "managed launches did not reach native callback" native.Reqs.Count 1

// ============================================================================
// 3. Flatpak multi-profile isolation (1 immutable install + isolated XDG/portal)
// ============================================================================

let fpPersonal = expectOk "fp personal" (createProfileWithPolicy reg "org.mozilla.firefox" "personal" "Personal" [| "Fonts/1"; "VfsScope" |] "off")
let fpWork = expectOk "fp work" (createProfileWithPolicy reg "org.mozilla.firefox" "work" "Work" [| "Fonts/1"; "Net"; "VfsScope" |] "off")

checkEq "firefox has 2 profiles" (listProfiles reg "org.mozilla.firefox").Length 2
checkEq "single firefox app install" (listApps reg |> Array.filter (fun a -> a.AppId = "org.mozilla.firefox")).Length 1

checkEq "fp personal pid" (expectOk "fp personal launch" (launch reg "org.mozilla.firefox" "personal" 1280 800 31)) 201
checkEq "fp work pid" (expectOk "fp work launch" (launch reg "org.mozilla.firefox" "work" 1280 800 32)) 202
let (fpReq1, fpSet1, fpWin1) = flatpakCalls.[0]
let (fpReq2, fpSet2, fpWin2) = flatpakCalls.[1]
checkEq "fp personal app id" fpReq1.App.AppId "org.mozilla.firefox"
checkEq "fp same appId" fpReq1.App.AppId fpReq2.App.AppId
checkEq "fp pid1" fpReq1.Profile.ProfileId "personal"
checkEq "fp pid2" fpReq2.Profile.ProfileId "work"
checkEq "fp windows forwarded" (fpWin1, fpWin2) (31, 32)
check "fp distinct xdg roots" (fpSet1.XdgVfsRoot <> fpSet2.XdgVfsRoot)
check "fp personal xdg suffix" (fpSet1.XdgVfsRoot.EndsWith("/org.mozilla.firefox/personal/gen1/xdg"))
check "fp work xdg suffix" (fpSet2.XdgVfsRoot.EndsWith("/org.mozilla.firefox/work/gen1/xdg"))
check "fp personal xdg under profile root" (fpSet1.XdgVfsRoot.StartsWith(fpPersonal.VfsRootPath + "/"))
check "fp work xdg under profile root" (fpSet2.XdgVfsRoot.StartsWith(fpWork.VfsRootPath + "/"))
check "fp distinct portal tags" (fpSet1.PortalGrantTag <> fpSet2.PortalGrantTag)
checkEq "fp portal1 tag" fpSet1.PortalGrantTag "portal:org.mozilla.firefox:personal:gen1"
checkEq "fp portal2 tag" fpSet2.PortalGrantTag "portal:org.mozilla.firefox:work:gen1"
checkEq "fp marking lbl1" fpSet1.MarkingLabel "FLATPAK:Personal"
checkEq "fp marking lbl2" fpSet2.MarkingLabel "FLATPAK:Work"
checkEq "fp marking rgb1" fpSet1.MarkingRgb DefaultFlatpakMarkingRgb
checkEq "fp marking rgb2" fpSet2.MarkingRgb DefaultFlatpakMarkingRgb
check "fp personal forceSsd true" fpSet1.ForceSsd
check "fp work forceSsd true" fpSet2.ForceSsd
let dirs1 = flatpakXdgDirs fpSet1.XdgVfsRoot
let dirs2 = flatpakXdgDirs fpSet2.XdgVfsRoot
checkEq "fp xdg dir count" dirs1.Length 4
check "fp xdg config isolated" (dirs1.[0] <> dirs2.[0])
check "fp xdg data isolated" (dirs1.[1] <> dirs2.[1])
check "fp xdg cache isolated" (dirs1.[2] <> dirs2.[2])
check "fp xdg state isolated" (dirs1.[3] <> dirs2.[3])
check "fp personal never sees Net" (not (Array.contains "Net" fpReq1.Profile.GrantedCaps))
checkEq "fp personal launched offline" fpReq1.Profile.NetPolicy "off"

// Ensure personal profile does NOT leak into work profile
check "fp personal != work vfs" (fpPersonal.VfsRootPath <> fpWork.VfsRootPath)

// ============================================================================
// 4. PWA multi-profile isolation (Personal vs Work vs no-Net-grant)
// ============================================================================

let bothOrigins = "origins:https://api.example.com,https://mail.example.com"
let pwaPersonal = expectOk "pwa personal" (createProfileWithPolicy reg "pwa:mail.example.com" "personal" "Personal" [| "Net"; "VfsScope" |] bothOrigins)
let pwaWork = expectOk "pwa work" (createProfileWithPolicy reg "pwa:mail.example.com" "work" "Work" [| "Net"; "VfsScope" |] "origins:https://mail.example.com")
let pwaUngranted = expectOk "pwa ungranted" (createProfile reg "pwa:mail.example.com" "ungranted" "Ungranted")

checkEq "pwa has 3 profiles" (listProfiles reg "pwa:mail.example.com").Length 3
checkEq "pwa personal netPolicy" pwaPersonal.NetPolicy bothOrigins
checkEq "pwa work attenuated netPolicy" pwaWork.NetPolicy "origins:https://mail.example.com"
checkEq "pwa createProfile default netPolicy" pwaUngranted.NetPolicy bothOrigins
checkEq "pwa createProfile grants no caps" pwaUngranted.GrantedCaps.Length 0

let launchPwa (name: string) (profileId: string) (window: int) : PwaLaunchRequest =
    let before = pwaCalls.Count
    checkEq (name + " pid") (expectOk name (launch reg "pwa:mail.example.com" profileId 1100 720 window)) (301 + before)
    checkEq (name + " host invoked once") pwaCalls.Count (before + 1)
    let (req, seenWindow) = pwaCalls.[before]
    checkEq (name + " window forwarded") seenWindow window
    req

let pwaReq1 = launchPwa "pwa personal launch" "personal" 41
let pwaReq2 = launchPwa "pwa work launch" "work" 42
checkEq "pwa start url1" pwaReq1.StartUrl "https://mail.example.com/inbox"
checkEq "pwa start url2" pwaReq2.StartUrl "https://mail.example.com/inbox"
checkEq "pwa personal origins" pwaReq1.AllowedOrigins [| "https://api.example.com"; "https://mail.example.com" |]
checkEq "pwa work attenuated origins" pwaReq2.AllowedOrigins [| "https://mail.example.com" |]
check "pwa distinct storage roots" (pwaReq1.StorageVfsRoot <> pwaReq2.StorageVfsRoot)
check "pwa personal storage suffix" (pwaReq1.StorageVfsRoot.EndsWith("/personal/gen1/pwa-storage"))
check "pwa work storage suffix" (pwaReq2.StorageVfsRoot.EndsWith("/work/gen1/pwa-storage"))
check "pwa personal storage under profile root" (pwaReq1.StorageVfsRoot.StartsWith(pwaPersonal.VfsRootPath + "/"))
check "pwa work storage under profile root" (pwaReq2.StorageVfsRoot.StartsWith(pwaWork.VfsRootPath + "/"))
check "pwa personal minimalChrome enforced" pwaReq1.MinimalChrome
check "pwa work minimalChrome enforced" pwaReq2.MinimalChrome
checkEq "pwa pid1" pwaReq1.ProfileId "personal"
checkEq "pwa pid2" pwaReq2.ProfileId "work"
checkEq "pwa gen1" pwaReq1.Generation 1
checkEq "pwa gen2" pwaReq2.Generation 1

// Personal can access api.example.com; Work is attenuated and cannot!
check "pwa personal allows mail" (checkPwaOriginAllowed pwaReq1.AllowedOrigins "https://mail.example.com/settings")
check "pwa personal allows api" (checkPwaOriginAllowed pwaReq1.AllowedOrigins "https://api.example.com/v1/messages")
check "pwa work allows mail" (checkPwaOriginAllowed pwaReq2.AllowedOrigins "https://mail.example.com/settings")
check "pwa work denies api (attenuated)" (not (checkPwaOriginAllowed pwaReq2.AllowedOrigins "https://api.example.com/v1/messages"))

// An origin policy alone is not network authority: the Net grant is required too.
let pwaReqUngranted = launchPwa "pwa ungranted launch" "ungranted" 43
checkEq "no Net grant means no origins" pwaReqUngranted.AllowedOrigins.Length 0
let _ = expectOk "pwa ungranted gets Net but policy off" (setProfileCaps reg "pwa:mail.example.com" "ungranted" [| "Net" |])
let _ = expectOk "pwa ungranted policy off" (setProfileNetPolicy reg "pwa:mail.example.com" "ungranted" "off")
checkEq "Net grant with policy off means no origins" (launchPwa "pwa Net but off" "ungranted" 44).AllowedOrigins.Length 0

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
// 6. resetProfile across ALL providers (generation bump + revocation + wipe)
// ============================================================================

let nativeCleanup = watch nativeReq1
let fpPersonalCleanup = watch fpReq1
let fpWorkCleanup = watch fpReq2
let managedReqs = [| dotnetCalls.[0]; beamCalls.[0]; jvmCalls.[0]; wasiCalls.[0] |] |> Array.map (fun c -> c.ManagedReq)
let managedCleanups = managedReqs |> Array.map watch
checkEq "cleanup does not run while current" (nativeCleanup.Value + fpPersonalCleanup.Value + fpWorkCleanup.Value) 0

let wipesBefore = getWipeCount reg
let rNative = expectOk "reset native" (resetProfile reg "native:notes" "default")
checkEq "native gen bumped" rNative.Generation 2
checkEq "native caps revoked" rNative.GrantedCaps.Length 0
checkEq "native netPolicy off" rNative.NetPolicy "off"
checkEq "reset keeps mode" rNative.Mode PrivatePersistent
check "native vfs rotated gen2" (rNative.VfsRootPath.EndsWith("/gen2"))
check "native old vfs != new vfs" (rNative.VfsRootPath <> np.VfsRootPath)
check "native old request stale" (not (nativeReq1.IsCurrent ()))
checkEq "native cleanup ran once" nativeCleanup.Value 1

let rFpPersonal = expectOk "reset fp personal" (resetProfile reg "org.mozilla.firefox" "personal")
checkEq "fp personal gen bumped" rFpPersonal.Generation 2
checkEq "fp personal caps revoked" rFpPersonal.GrantedCaps.Length 0
checkEq "fp personal netPolicy off" rFpPersonal.NetPolicy "off"
check "fp personal old request stale" (not (fpReq1.IsCurrent ()))
checkEq "fp personal cleanup ran once" fpPersonalCleanup.Value 1
// Work profile MUST be completely untouched!
let fpWorkAfter = (getProfile reg "org.mozilla.firefox" "work").Value
checkEq "fp work gen untouched" fpWorkAfter.Generation 1
checkEq "fp work caps untouched" fpWorkAfter.GrantedCaps [| "Fonts/1"; "Net"; "VfsScope" |]
check "fp work request still current" (fpReq2.IsCurrent ())
checkEq "fp work cleanup not run" fpWorkCleanup.Value 0
let _ = expectOk "fp personal launch after reset" (launch reg "org.mozilla.firefox" "personal" 1280 800 33)
let (fpReq3, fpSet3, _) = flatpakCalls.[flatpakCalls.Count - 1]
check "fp personal gen2 xdg" (fpSet3.XdgVfsRoot.EndsWith("/personal/gen2/xdg"))
checkEq "fp personal gen2 portal" fpSet3.PortalGrantTag "portal:org.mozilla.firefox:personal:gen2"
check "fp personal gen2 forceSsd" fpSet3.ForceSsd
check "fp personal gen2 request current" (fpReq3.IsCurrent ())
check "fp personal gen1 request stays stale" (not (fpReq1.IsCurrent ()))

// PWA reset: gen bumped, grants revoked, netPolicy = off, relaunch fails closed on ALL origins!
let rPwaPersonal = expectOk "reset pwa personal" (resetProfile reg "pwa:mail.example.com" "personal")
checkEq "pwa personal gen bumped" rPwaPersonal.Generation 2
checkEq "pwa personal netPolicy off" rPwaPersonal.NetPolicy "off"
let pwaResetReq = launchPwa "pwa personal launch post-reset" "personal" 45
checkEq "pwa post-reset gen" pwaResetReq.Generation 2
checkEq "pwa post-reset allowedOrigins empty" pwaResetReq.AllowedOrigins.Length 0
check "pwa post-reset storage gen2" (pwaResetReq.StorageVfsRoot.EndsWith("/personal/gen2/pwa-storage"))
check "pwa post-reset minimalChrome" pwaResetReq.MinimalChrome
check "pwa post-reset denies even own startUrl" (not (checkPwaOriginAllowed pwaResetReq.AllowedOrigins "https://mail.example.com/inbox"))

// Re-granting needs both the policy and the Net capability, within the declared allowlist
let _ = expectOk "pwa re-grant mail origin" (setProfileNetPolicy reg "pwa:mail.example.com" "personal" "origins:https://mail.example.com")
checkEq "pwa policy without Net stays offline" (launchPwa "pwa policy only" "personal" 46).AllowedOrigins.Length 0
let _ = expectOk "pwa re-grant Net" (setProfileCaps reg "pwa:mail.example.com" "personal" [| "Net" |])
let pwaRegranted = launchPwa "pwa relaunch after regrant" "personal" 47
check "pwa regranted allows mail" (checkPwaOriginAllowed pwaRegranted.AllowedOrigins "https://mail.example.com/inbox")
check "pwa regranted still denies api" (not (checkPwaOriginAllowed pwaRegranted.AllowedOrigins "https://api.example.com/v1"))

// Reset all 4 managed runtime profiles
for id in [| "dotnet:hello-aot"; "beam:telemetry"; "jvm:calc-demo"; "wasi:image-filter" |] do
    let r = expectOk ("reset " + id) (resetProfile reg id "default")
    checkEq (id + " gen2") r.Generation 2
    checkEq (id + " caps empty") r.GrantedCaps.Length 0
    checkEq (id + " net off") r.NetPolicy "off"
check "managed old requests all stale" (managedReqs |> Array.forall (fun r -> not (r.IsCurrent ())))
checkEq "managed cleanups each ran once" (managedCleanups |> Array.map (fun n -> n.Value)) [| 1; 1; 1; 1 |]

checkEq "7 wipes recorded" (getWipeCount reg - wipesBefore) 7
let wiped = listWipedRoots reg
checkEq "wiped roots length" wiped.Length 7
check "wiped contains native gen1" (Array.exists (fun s -> s = np.VfsRootPath) wiped)
check "wiped contains fp personal gen1" (Array.exists (fun s -> s = fpPersonal.VfsRootPath) wiped)
check "wiped contains pwa personal gen1" (Array.exists (fun s -> s = pwaPersonal.VfsRootPath) wiped)

// Double reset bumps to gen 3
let rNative3 = expectOk "reset native again" (resetProfile reg "native:notes" "default")
checkEq "native gen3" rNative3.Generation 3
checkEq "native cleanup not re-run by second reset" nativeCleanup.Value 1

// ============================================================================
// 7. Strict validation & fail-closed privilege attenuation checks
// ============================================================================

let regNativeAs (m: AppManifest) = registerApp reg native.Provider m
let regFlatpakAs (m: AppManifest) = registerApp reg flatpakProvider m
let regPwaAs (m: AppManifest) = registerApp reg pwaProvider m

// Invalid AppIds
expectErr "reject empty appId" (regNativeAs { nativeApp with AppId = "" })
expectErr "reject control char appId" (regNativeAs { nativeApp with AppId = "native:a\nb" })
expectErr "reject DEL appId" (regNativeAs { nativeApp with AppId = "native:a\x7fb" })
expectErr "reject traversal appId" (regNativeAs { nativeApp with AppId = "native:../etc" })
expectErr "reject slash appId" (regNativeAs { nativeApp with AppId = "native/notes" })
expectErr "reject leading dash appId" (regNativeAs { nativeApp with AppId = "-bad" })
expectErr "reject flatpak 2-segment id" (regFlatpakAs { flatpakApp with AppId = "org.firefox" })
expectErr "reject flatpak bare id" (regFlatpakAs { flatpakApp with AppId = "firefox" })
expectErr "reject flatpak trailing dot" (regFlatpakAs { flatpakApp with AppId = "org.mozilla.firefox." })
expectErr "reject flatpak digit start" (regFlatpakAs { flatpakApp with AppId = "1org.mozilla.firefox" })
expectErr "reject flatpak double dot" (regFlatpakAs { flatpakApp with AppId = "org.mozilla..firefox" })
expectErr "reject pwa missing prefix" (regPwaAs { pwaApp with AppId = "mail.example.com" })
expectErr "reject pwa empty slug" (regPwaAs { pwaApp with AppId = "pwa:" })
expectErr "reject pwa traversal" (regPwaAs { pwaApp with AppId = "pwa:../evil.com" })
expectErr "reject pwa space" (regPwaAs { pwaApp with AppId = "pwa:mail example.com" })

// Invalid PWA manifests
expectErr "reject pwa javascript startUrl" (regPwaAs { pwaApp with AppId = "pwa:js.test"; ArtifactRef = "javascript:alert(1)" })
expectErr "reject pwa data startUrl" (regPwaAs { pwaApp with AppId = "pwa:data.test"; ArtifactRef = "data:text/html,hi" })
expectErr "reject pwa file startUrl" (regPwaAs { pwaApp with AppId = "pwa:file.test"; ArtifactRef = "file:///etc/passwd" })
expectErr "reject pwa userinfo startUrl" (regPwaAs { pwaApp with AppId = "pwa:ui.test"; ArtifactRef = "https://good.com@evil.com/"; OriginAllowlist = [| "https://good.com" |] })
expectErr "reject pwa empty allowlist" (regPwaAs { pwaApp with AppId = "pwa:empty.test"; ArtifactRef = "https://empty.test/"; OriginAllowlist = [||] })
expectErr "reject pwa startUrl not in allowlist" (regPwaAs { pwaApp with AppId = "pwa:mismatch.test"; ArtifactRef = "https://other.test/"; OriginAllowlist = [| "https://allowed.test" |] })
expectErr "reject pwa origin with path" (regPwaAs { pwaApp with AppId = "pwa:path.test"; ArtifactRef = "https://path.test/app"; OriginAllowlist = [| "https://path.test/app" |] })
expectErr "reject non-pwa with origin allowlist" (regNativeAs { nativeApp with AppId = "native:bad"; OriginAllowlist = [| "https://example.com" |] })

// A requirement must be satisfied by the provider actually bound to the app
expectErr "reject native app bound to flatpak provider" (registerApp reg flatpakProvider { nativeApp with AppId = "org.example.native" })
expectErr "reject pwa app bound to native provider" (registerApp reg native.Provider { pwaApp with AppId = "pwa:wrong.test" })
expectErr "reject unknown requirement" (regNativeAs { nativeApp with AppId = "native:unknown"; Requirement = "NoSuchRunner/1" })
expectErr "reject requirement case variation" (regNativeAs { nativeApp with AppId = "native:case"; Requirement = nativeApp.Requirement.ToUpperInvariant() + "x" })
checkEq "rejected registrations left no apps" (listApps reg).Length 7

// Invalid ProfileIds
expectErr "reject empty profileId" (createProfile reg "native:notes" "" "Empty")
expectErr "reject traversal profileId" (createProfile reg "native:notes" "../work" "Bad")
expectErr "reject slash profileId" (createProfile reg "native:notes" "a/b" "Bad")
expectErr "reject dot profileId" (createProfile reg "native:notes" "a.b" "Bad")
expectErr "reject control char profileId" (createProfile reg "native:notes" "p\r1" "Bad")
expectErr "reject leading dash profileId" (createProfile reg "native:notes" "-priv" "Bad")
expectErr "reject duplicate profileId" (createProfile reg "native:notes" "default" "Dup")
expectErr "reject traversal profileId with mode" (createProfileWithMode reg "native:notes" "../work" "Bad" Disposable)
expectErr "reject duplicate profileId with mode" (createProfileWithMode reg "native:notes" "default" "Dup" Disposable)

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

// Inactive profile & invalid dimensions never reach the provider
let jvmBefore = jvmCalls.Count
let _ = expectOk "deactivate jvm" (setProfileActive reg "jvm:calc-demo" "default" false)
expectErrContains "reject inactive profile launch" "inactive"
    (launch reg "jvm:calc-demo" "default" 800 600 1)
let _ = expectOk "reactivate jvm" (setProfileActive reg "jvm:calc-demo" "default" true)
expectErr "reject zero window width" (launch reg "jvm:calc-demo" "default" 0 600 1)
expectErr "reject negative window height" (launch reg "jvm:calc-demo" "default" 800 -10 1)
expectErr "reject absurd window width" (launch reg "jvm:calc-demo" "default" 99999 600 1)
expectErr "reject unknown app launch" (launch reg "jvm:missing" "default" 800 600 1)
expectErr "reject unknown profile launch" (launch reg "jvm:calc-demo" "missing" 800 600 1)
expectErr "reject another app's profile" (launch reg "jvm:calc-demo" "personal" 800 600 1)
checkEq "rejected launches never invoked provider" jvmCalls.Count jvmBefore
let _ = expectOk "jvm launches again" (launch reg "jvm:calc-demo" "default" 800 600 1)
checkEq "accepted launch invoked provider" jvmCalls.Count (jvmBefore + 1)

// Root validation and app-id-based collision resistance
check "traversal vfs root invalid" (not (isValidVfsRoot "/profiles/../etc"))
let rootReg : Registry<int, int> = createRegistry ()
let _ = expectOk "root reg pwa" (registerApp rootReg pwaProvider pwaApp)
let _ = expectOk "root reg native twin" (registerApp rootReg native.Provider { nativeApp with AppId = "mail.example.com" })
let rootPwa = expectOk "root pwa profile" (createProfile rootReg "pwa:mail.example.com" "personal" "Personal")
let rootNative = expectOk "root native profile" (createProfile rootReg "mail.example.com" "personal" "Personal")
check "prefixed and bare app ids never share a root" (rootPwa.VfsRootPath <> rootNative.VfsRootPath)
check "generated roots are valid" (isValidVfsRoot rootPwa.VfsRootPath && isValidVfsRoot rootNative.VfsRootPath)

// ============================================================================
// 8. A provider the registry has never heard of, bound independently twice
// ============================================================================

let toyApp : AppManifest =
    { AppId = "toy:sample"
      Name = "Toy Sample"
      Requirement = "ToyVm/1"
      ArtifactRef = "Packages/1/toy.bin"
      PackageVersion = None
      DeclaredCaps = [| "Net"; "VfsScope" |]
      OriginAllowlist = [||]
      MinimalChrome = false }

let toyA = captureCustom "ToyVm/1" 1000
let toyB = captureCustom "ToyVm/1" 2000
let parentA : Registry<int, int> = createRegistry ()
let parentB : Registry<int, int> = createRegistry ()
let setupToy (name: string) (r: Registry<int, int>) (c: Capture) =
    let _ = expectOk (name + " register") (registerApp r c.Provider toyApp)
    let _ = expectOk (name + " profile") (createProfileWithPolicy r "toy:sample" "main" "Main" [| "Net"; "VfsScope" |] "full")
    ()
setupToy "parent A" parentA toyA
setupToy "parent B" parentB toyB

checkEq "parent A dispatches to its binding" (expectOk "toy A launch" (launch parentA "toy:sample" "main" 640 480 61)) 1001
checkEq "parent A launch did not reach B" toyB.Reqs.Count 0
checkEq "parent B dispatches to its binding" (expectOk "toy B launch" (launch parentB "toy:sample" "main" 640 480 62)) 2001
checkEq "each binding called once" (toyA.Reqs.Count, toyB.Reqs.Count) (1, 1)
checkEq "each binding got its window" (toyA.Windows.[0], toyB.Windows.[0]) (61, 62)
let toyReqA = lastReq toyA
let toyReqB = lastReq toyB
let cleanA = watch toyReqA
let cleanB = watch toyReqB

let _ = expectOk "reset in parent A" (resetProfile parentA "toy:sample" "main")
check "parent A request stale" (not (toyReqA.IsCurrent ()))
check "parent B request unaffected by A reset" (toyReqB.IsCurrent ())
checkEq "only A cleanup ran" (cleanA.Value, cleanB.Value) (1, 0)
checkEq "parent B profile generation untouched" (getProfile parentB "toy:sample" "main").Value.Generation 1

let _ = expectOk "toy A relaunch" (launch parentA "toy:sample" "main" 640 480 63)
let toyReqA2 = lastReq toyA
let cleanA2 = watch toyReqA2
revokeRunner toyA.Provider
check "revoking A makes A request stale" (not (toyReqA2.IsCurrent ()))
checkEq "revoking A runs cleanup" cleanA2.Value 1
let callsAtRevoke = toyA.Reqs.Count
expectErr "revoked provider cannot launch" (launch parentA "toy:sample" "main" 640 480 64)
checkEq "revoked provider callback not invoked" toyA.Reqs.Count callsAtRevoke
revokeRunner toyA.Provider
checkEq "double revoke runs no cleanup twice" (cleanA.Value, cleanA2.Value) (1, 1)
let lateCleanup = watch toyReqA2
checkEq "cleanup added after revoke runs immediately" lateCleanup.Value 1
check "revoking A leaves B current" (toyReqB.IsCurrent ())
checkEq "revoking A leaves B cleanup pending" cleanB.Value 0
let _ = expectOk "B still launches after A revoked" (launch parentB "toy:sample" "main" 640 480 65)

// One provider shared by two parents: parents stay isolated, revocation reaches both
let shared = captureCustom "ToyVm/1" 3000
let sharedP1 : Registry<int, int> = createRegistry ()
let sharedP2 : Registry<int, int> = createRegistry ()
setupToy "shared parent 1" sharedP1 shared
setupToy "shared parent 2" sharedP2 shared
let _ = expectOk "shared launch 1" (launch sharedP1 "toy:sample" "main" 640 480 1)
let sharedReq1 = lastReq shared
let _ = expectOk "shared launch 2" (launch sharedP2 "toy:sample" "main" 640 480 2)
let sharedReq2 = lastReq shared
let sharedClean1 = watch sharedReq1
let sharedClean2 = watch sharedReq2
let _ = expectOk "shared parent 1 uninstall" (uninstallApp sharedP1 "toy:sample")
check "uninstall in one parent isolated" (not (sharedReq1.IsCurrent ()) && sharedReq2.IsCurrent ())
revokeRunner shared.Provider
check "provider revocation reaches remaining parent" (not (sharedReq2.IsCurrent ()))
checkEq "shared cleanups ran once each" (sharedClean1.Value, sharedClean2.Value) (1, 1)

// Mismatched custom requirements are denied without consulting the provider
let mutable validatorCalls = 0
let strictToy : Runner<int, int> =
    createRunner "ToyVm/2"
        (fun m -> validatorCalls <- validatorCalls + 1; Ok m)
        (fun _ _ -> Ok 1)
let mismatchReg : Registry<int, int> = createRegistry ()
expectErr "requirement version mismatch denied" (registerApp mismatchReg strictToy toyApp)
checkEq "mismatch never reaches provider validator" validatorCalls 0
checkEq "mismatch leaves registry empty" (listApps mismatchReg).Length 0

// Provider validation can refuse an app
let refusing : Runner<int, int> = createRunner "ToyVm/1" (fun _ -> Err "unsupported artifact") (fun _ _ -> Ok 1)
expectErr "provider refusal blocks registration" (registerApp mismatchReg refusing toyApp)
checkEq "provider refusal leaves registry empty" (listApps mismatchReg).Length 0

// The registry's own path safety holds for custom providers that accept anything
let lax = captureCustom "ToyVm/1" 0
expectErr "custom provider: traversal appId" (registerApp mismatchReg lax.Provider { toyApp with AppId = "toy:../etc" })
expectErr "custom provider: slash appId" (registerApp mismatchReg lax.Provider { toyApp with AppId = "toy/a" })
expectErr "custom provider: empty appId" (registerApp mismatchReg lax.Provider { toyApp with AppId = "" })
expectErr "custom provider: invalid cap name" (registerApp mismatchReg lax.Provider { toyApp with DeclaredCaps = [| "../Net" |] })

// ============================================================================
// 9. Providers cannot widen a manifest or mutate registry state through arrays
// ============================================================================

// Rejecting and clipping are both safe; admitting the widened manifest is not.
let checkConfined (name: string) (validate: AppManifest -> ArResult<AppManifest>) =
    let r : Registry<int, int> = createRegistry ()
    let provider : Runner<int, int> = createRunner "ToyVm/1" validate (fun _ _ -> Ok 1)
    let source = { toyApp with DeclaredCaps = [| "Net"; "VfsScope" |] }
    let _ = registerApp r provider source
    let confined (m: AppManifest) =
        m.AppId = "toy:sample"
        && m.Requirement = "ToyVm/1"
        && m.OriginAllowlist.Length = 0
        && Array.forall (fun c -> c = "Net" || c = "VfsScope") m.DeclaredCaps
    check (name + ": stored manifest confined") (Array.forall confined (listApps r))
    checkEq (name + ": caller manifest untouched") source.DeclaredCaps [| "Net"; "VfsScope" |]
    expectErr (name + ": widened cap not grantable")
        (createProfileWithPolicy r "toy:sample" "main" "Main" [| "Ring3" |] "off")

checkConfined "widen caps" (fun m -> Ok { m with DeclaredCaps = Array.append m.DeclaredCaps [| "Ring3" |] })
checkConfined "widen caps in place" (fun m -> m.DeclaredCaps.[0] <- "Ring3"; Ok m)
checkConfined "widen origins" (fun m -> Ok { m with OriginAllowlist = [| "https://evil.example.com" |] })
checkConfined "change app id" (fun m -> Ok { m with AppId = "native:notes" })
checkConfined "change requirement" (fun m -> Ok { m with Requirement = "Other/1" })

// Validator retains the array it returned and mutates it after registration
let retained = ResizeArray<string[]>()
let retainReg : Registry<int, int> = createRegistry ()
let retaining : Runner<int, int> =
    createRunner "ToyVm/1"
        (fun m ->
            let caps = Array.copy m.DeclaredCaps
            retained.Add caps
            Ok { m with DeclaredCaps = caps })
        (fun _ _ -> Ok 1)
let _ = expectOk "retaining provider register" (registerApp retainReg retaining toyApp)
for caps in retained do caps.[0] <- "Ring3"
checkEq "retained validator array is not live" (getApp retainReg "toy:sample").Value.DeclaredCaps [| "Net"; "VfsScope" |]

// A launched provider mutates every array it was handed
let mutator = captureCustom "ToyVm/1" 0
let mutReg : Registry<int, int> = createRegistry ()
setupToy "mutator" mutReg mutator
let _ = expectOk "mutator launch 1" (launch mutReg "toy:sample" "main" 640 480 1)
(lastReq mutator).App.DeclaredCaps.[0] <- "Ring3"
(lastReq mutator).Profile.GrantedCaps.[0] <- "Ring3"
checkEq "request mutation leaves app intact" (getApp mutReg "toy:sample").Value.DeclaredCaps [| "Net"; "VfsScope" |]
checkEq "request mutation leaves profile intact" (getProfile mutReg "toy:sample" "main").Value.GrantedCaps [| "Net"; "VfsScope" |]
let _ = expectOk "mutator launch 2" (launch mutReg "toy:sample" "main" 640 480 1)
checkEq "next request has pristine declared caps" (lastReq mutator).App.DeclaredCaps [| "Net"; "VfsScope" |]
checkEq "next request has pristine granted caps" (lastReq mutator).Profile.GrantedCaps [| "Net"; "VfsScope" |]
let gotProfile = (getProfile mutReg "toy:sample" "main").Value
gotProfile.GrantedCaps.[0] <- "Ring3"
checkEq "getProfile defensive copy" (getProfile mutReg "toy:sample" "main").Value.GrantedCaps [| "Net"; "VfsScope" |]
let callerCaps = [| "Net"; "VfsScope" |]
let _ = expectOk "set caps from caller array" (setProfileCaps mutReg "toy:sample" "main" callerCaps)
callerCaps.[0] <- "Ring3"
checkEq "setProfileCaps defensive copy" (getProfile mutReg "toy:sample" "main").Value.GrantedCaps [| "Net"; "VfsScope" |]

// ============================================================================
// 10. Request currency: policy, activity, uninstall/reinstall, release, failure
// ============================================================================

let life = captureCustom "ToyVm/1" 0
let lifeReg : Registry<int, int> = createRegistry ()
setupToy "life" lifeReg life
let _ = expectOk "life sibling" (createProfileWithPolicy lifeReg "toy:sample" "sibling" "Sibling" [| "VfsScope" |] "off")
let _ = expectOk "life sibling launch" (launch lifeReg "toy:sample" "sibling" 640 480 1)
let siblingReq = lastReq life
let siblingClean = watch siblingReq

let launchMain (name: string) : LaunchRequest * int ref =
    let _ = expectOk name (launch lifeReg "toy:sample" "main" 640 480 1)
    let req = lastReq life
    check (name + " current") (req.IsCurrent ())
    (req, watch req)

let checkRevoked (name: string) (req: LaunchRequest, cleanup: int ref) =
    check (name + ": request stale") (not (req.IsCurrent ()))
    checkEq (name + ": cleanup ran once") cleanup.Value 1
    check (name + ": sibling profile still current") (siblingReq.IsCurrent ())
    checkEq (name + ": sibling cleanup pending") siblingClean.Value 0

let beforeCaps = launchMain "launch before cap revocation"
let _ = expectOk "revoke Net cap" (setProfileCaps lifeReg "toy:sample" "main" [| "VfsScope" |])
checkRevoked "cap revocation" beforeCaps
let beforePolicy = launchMain "launch before policy change"
checkEq "relaunch sees reduced caps" (fst beforePolicy).Profile.GrantedCaps [| "VfsScope" |]
let _ = expectOk "policy off" (setProfileNetPolicy lifeReg "toy:sample" "main" "off")
checkRevoked "policy change" beforePolicy
let beforeInactive = launchMain "launch before deactivation"
checkEq "relaunch sees policy off" (fst beforeInactive).Profile.NetPolicy "off"
let _ = expectOk "deactivate" (setProfileActive lifeReg "toy:sample" "main" false)
checkRevoked "deactivation" beforeInactive
let _ = expectOk "reactivate" (setProfileActive lifeReg "toy:sample" "main" true)
checkRevoked "reactivation does not resurrect" beforeInactive

// Several cleanups and several instances of one profile
let (multi1, multi1Clean) = launchMain "multi launch 1"
let multi1Clean2 = watch multi1
let (multi2, multi2Clean) = launchMain "multi launch 2"
check "second instance does not revoke first" (multi1.IsCurrent ())
multi1.Release ()
let releasedCounts = (multi1Clean.Value, multi1Clean2.Value)
check "release leaves other instance current" (multi2.IsCurrent ())
checkEq "release leaves other instance cleanup pending" multi2Clean.Value 0
multi1.Release () // idempotent
let _ = expectOk "reset after release" (resetProfile lifeReg "toy:sample" "main")
checkEq "released instance is detached from later revocation" (multi1Clean.Value, multi1Clean2.Value) releasedCounts
check "released instance stale after reset" (not (multi1.IsCurrent ()))
checkEq "live instance cleaned up by reset" multi2Clean.Value 1

// Uninstall then reinstall the same identity: the old request must not come back
let beforeUninstall = launchMain "launch before uninstall"
let _ = expectOk "life uninstall" (uninstallApp lifeReg "toy:sample")
check "uninstall stales main" (not ((fst beforeUninstall).IsCurrent ()))
checkEq "uninstall cleans main once" (snd beforeUninstall).Value 1
check "uninstall stales sibling" (not (siblingReq.IsCurrent ()))
checkEq "uninstall cleans sibling once" siblingClean.Value 1
let lifeCalls = life.Reqs.Count
expectErr "launch after uninstall" (launch lifeReg "toy:sample" "main" 640 480 1)
checkEq "launch after uninstall not dispatched" life.Reqs.Count lifeCalls

let _ = expectOk "life reinstall" (registerApp lifeReg life.Provider toyApp)
expectErr "reinstall does not restore profiles" (launch lifeReg "toy:sample" "main" 640 480 1)
let _ = expectOk "life recreate profile" (createProfileWithPolicy lifeReg "toy:sample" "main" "Main" [| "VfsScope" |] "off")
let (reinstalled, reinstalledClean) = launchMain "launch after reinstall"
check "pre-uninstall request stays stale" (not ((fst beforeUninstall).IsCurrent ()))
(fst beforeUninstall).Release ()
check "stale release does not touch new instance" (reinstalled.IsCurrent ())
checkEq "stale release does not run new cleanup" reinstalledClean.Value 0
let _ = expectOk "reset reinstalled" (resetProfile lifeReg "toy:sample" "main")
checkEq "stale release did not detach new instance" reinstalledClean.Value 1

// A failed launch is revoked and cleaned up, and does not poison the profile
let failReqs = ResizeArray<LaunchRequest>()
let failCleanup = ref 0
let mutable failNext = true
let flaky : Runner<int, int> =
    createRunner "ToyVm/1" (fun m -> Ok m) (fun req _ ->
        failReqs.Add req
        req.OnRevoke (fun () -> failCleanup.Value <- failCleanup.Value + 1)
        if failNext then Err "guest failed" else Ok 77)
let failReg : Registry<int, int> = createRegistry ()
let _ = expectOk "flaky register" (registerApp failReg flaky toyApp)
let _ = expectOk "flaky profile" (createProfile failReg "toy:sample" "main" "Main")
expectErrContains "provider failure surfaces" "guest failed" (launch failReg "toy:sample" "main" 640 480 1)
checkEq "failed launch cleanup ran once" failCleanup.Value 1
check "failed launch request stale" (not (failReqs.[0].IsCurrent ()))
failNext <- false
checkEq "profile launches after failure" (expectOk "flaky retry" (launch failReg "toy:sample" "main" 640 480 1)) 77
check "retry request current" (failReqs.[1].IsCurrent ())
check "failed request stays stale after retry" (not (failReqs.[0].IsCurrent ()))
checkEq "retry did not re-run failed cleanup" failCleanup.Value 1
let _ = expectOk "flaky reset" (resetProfile failReg "toy:sample" "main")
checkEq "reset cleans only the live retry" failCleanup.Value 2

// Authority revoked while the provider callback is still running
let midReg : Registry<int, int> = createRegistry ()
let midReqs = ResizeArray<LaunchRequest>()
let midCleanup = ref 0
let midRunner : Runner<int, int> =
    createRunner "ToyVm/1" (fun m -> Ok m) (fun req _ ->
        midReqs.Add req
        req.OnRevoke (fun () -> midCleanup.Value <- midCleanup.Value + 1)
        let _ = resetProfile midReg "toy:sample" "main"
        Ok 5)
let _ = expectOk "mid register" (registerApp midReg midRunner toyApp)
let _ = expectOk "mid profile" (createProfile midReg "toy:sample" "main" "Main")
let _ = launch midReg "toy:sample" "main" 640 480 1
checkEq "mid-launch provider invoked" midReqs.Count 1
check "mid-launch reset leaves request stale" (not (midReqs.[0].IsCurrent ()))
checkEq "mid-launch reset runs cleanup once" midCleanup.Value 1

// ============================================================================
// 11. Disposable profiles: a fresh isolated root for every launch
// ============================================================================

let disp = captureCustom "ToyVm/1" 0
let dispReg : Registry<int, int> = createRegistry ()
setupToy "disposable" dispReg disp
let dispProfile = expectOk "disposable profile" (createProfileWithMode dispReg "toy:sample" "scratch" "Scratch" Disposable)
let modePrivate = expectOk "explicit private profile" (createProfileWithMode dispReg "toy:sample" "kept" "Kept" PrivatePersistent)
checkEq "disposable mode recorded" dispProfile.Mode Disposable
checkEq "disposable mode stored" (getProfile dispReg "toy:sample" "scratch").Value.Mode Disposable
checkEq "private mode recorded" modePrivate.Mode PrivatePersistent

let _ = expectOk "kept launch 1" (launch dispReg "toy:sample" "kept" 640 480 1)
let keptRoot1 = (lastReq disp).Profile.VfsRootPath
let _ = expectOk "kept launch 2" (launch dispReg "toy:sample" "kept" 640 480 1)
checkEq "persistent root stable across launches" (lastReq disp).Profile.VfsRootPath keptRoot1
checkEq "persistent root is the profile root" keptRoot1 modePrivate.VfsRootPath

let dispReqs =
    Array.init 4 (fun i ->
        let before = disp.Reqs.Count
        let _ = expectOk (sprintf "disposable launch %d" i) (launchDisposable dispReg "toy:sample" "scratch" 640 480 (80 + i))
        checkEq (sprintf "disposable launch %d dispatched once" i) disp.Reqs.Count (before + 1)
        checkEq (sprintf "disposable launch %d window" i) disp.Windows.[before] (80 + i)
        lastReq disp)
let dispRoots = dispReqs |> Array.map (fun r -> r.Profile.VfsRootPath)
checkEq "disposable roots unique" (Array.distinct dispRoots).Length 4
check "disposable roots valid" (Array.forall isValidVfsRoot dispRoots)
check "disposable roots do not nest"
    (dispRoots |> Array.forall (fun a -> dispRoots |> Array.forall (fun b -> a = b || not (b.StartsWith(a + "/")))))
check "disposable roots avoid persistent root" (not (Array.contains keptRoot1 dispRoots))
check "disposable requests carry identity" (dispReqs |> Array.forall (fun r -> r.Profile.AppId = "toy:sample" && r.Profile.ProfileId = "scratch"))
let dispCleanups = dispReqs |> Array.map watch
dispReqs.[0].Release ()
check "releasing one disposable leaves others current" (dispReqs.[1..] |> Array.forall (fun r -> r.IsCurrent ()))
checkEq "releasing one disposable leaves others' cleanup pending" (dispCleanups.[1..] |> Array.map (fun n -> n.Value)) [| 0; 0; 0 |]
let _ = expectOk "disposable launch after release" (launchDisposable dispReg "toy:sample" "scratch" 640 480 1)
check "released root is not reused" (not (Array.contains (lastReq disp).Profile.VfsRootPath dispRoots))
let dispLast = lastReq disp
let _ = expectOk "reset disposable" (resetProfile dispReg "toy:sample" "scratch")
check "reset stales all disposables" (Array.append dispReqs [| dispLast |] |> Array.forall (fun r -> not (r.IsCurrent ())))
checkEq "reset cleans live disposables once" (dispCleanups.[1..] |> Array.map (fun n -> n.Value)) [| 1; 1; 1 |]
let _ = expectOk "disposable launch after reset" (launchDisposable dispReg "toy:sample" "scratch" 640 480 1)
let dispAfterReset = (lastReq disp).Profile.VfsRootPath
check "root after reset is fresh" (not (Array.contains dispAfterReset (Array.append dispRoots [| dispLast.Profile.VfsRootPath |])))
expectErr "disposable bad dimensions" (launchDisposable dispReg "toy:sample" "scratch" 0 480 1)
expectErr "disposable unknown profile" (launchDisposable dispReg "toy:sample" "missing" 640 480 1)
let dispFinal = lastReq disp
let dispFinalCleanup = watch dispFinal
let _ = expectOk "disposable uninstall" (uninstallApp dispReg "toy:sample")
check "uninstall stales disposable" (not (dispFinal.IsCurrent ()))
checkEq "uninstall cleans disposable once" dispFinalCleanup.Value 1

// ============================================================================
// 12. Uninstall app removes app + wipes all its profiles uniformly
// ============================================================================

let wipesPreUninstall = getWipeCount reg
let removedCount = expectOk "uninstall firefox" (uninstallApp reg "org.mozilla.firefox")
checkEq "uninstall firefox removed 2 profiles" removedCount 2
check "firefox gone from getApp" (getApp reg "org.mozilla.firefox").IsNone
checkEq "firefox profiles empty" (listProfiles reg "org.mozilla.firefox").Length 0
checkEq "uninstall bumped wipe count by 2" (getWipeCount reg - wipesPreUninstall) 2
check "uninstall stales firefox requests" (not (fpReq2.IsCurrent ()) && not (fpReq3.IsCurrent ()))
checkEq "uninstall runs work cleanup once" fpWorkCleanup.Value 1
checkEq "uninstall does not re-run personal cleanup" fpPersonalCleanup.Value 1
checkEq "6 apps remain" (listApps reg).Length 6
expectErr "uninstall missing app" (uninstallApp reg "org.mozilla.firefox")
// Other apps untouched
check "pwa still registered" (getApp reg "pwa:mail.example.com").IsSome
checkEq "pwa still has 3 profiles" (listProfiles reg "pwa:mail.example.com").Length 3

// ============================================================================
// 13. Profile lifetime: OnProfileRevoke and ProfileToken follow the generation
// ============================================================================

// Registers a profile-lifetime callback and returns its invocation counter.
let watchProfile (req: LaunchRequest) : int ref =
    let n = ref 0
    req.OnProfileRevoke (fun () -> n.Value <- n.Value + 1)
    n

let launchToy (name: string) (r: Registry<int, int>) (c: Capture) (profileId: string) : LaunchRequest =
    let before = c.Reqs.Count
    let _ = expectOk name (launch r "toy:sample" profileId 640 480 1)
    checkEq (name + " dispatched once") c.Reqs.Count (before + 1)
    lastReq c

let sameToken (a: LaunchRequest) (b: LaunchRequest) : bool =
    sameProfileToken a.ProfileToken b.ProfileToken

let gen = captureCustom "ToyVm/1" 0
let genReg : Registry<int, int> = createRegistry ()
setupToy "generation" genReg gen
let _ = expectOk "generation sibling" (createProfile genReg "toy:sample" "sibling" "Sibling")
let genSibling = launchToy "generation sibling launch" genReg gen "sibling"
let genSiblingWatch = watchProfile genSibling

// Release drops the launch's own cleanup but not the profile callback
let gen1 = launchToy "generation launch 1" genReg gen "main"
let gen1Clean = watch gen1
let gen1Watch = watchProfile gen1
gen1.Release ()
checkEq "release does not fire profile callback" gen1Watch.Value 0
let gen2 = launchToy "generation launch 2" genReg gen "main"
let gen2Clean = watch gen2
let gen2Watch = watchProfile gen2
check "token equals itself" (sameToken gen1 gen1)
check "token persists after release" (sameToken gen1 gen2)
check "sibling profile has a different token" (not (sameToken gen1 genSibling))

// Every policy change revokes the launch but keeps the generation
let checkGenerationKept (name: string) (change: unit -> ArResult<ProfileSpec>) : int ref =
    let req = launchToy (name + ": launch before") genReg gen "main"
    let cleanup = watch req
    let profileWatch = watchProfile req
    let _ = expectOk name (change ())
    check (name + ": launch revoked") (not (req.IsCurrent ()))
    checkEq (name + ": launch cleanup ran once") cleanup.Value 1
    checkEq (name + ": profile callback pending") profileWatch.Value 0
    let _ = expectOk (name + ": active for relaunch") (setProfileActive genReg "toy:sample" "main" true)
    let after = launchToy (name + ": relaunch") genReg gen "main"
    check (name + ": token unchanged") (sameToken req after)
    profileWatch

let capsWatch = checkGenerationKept "generation caps change" (fun () -> setProfileCaps genReg "toy:sample" "main" [| "VfsScope" |])
let netWatch = checkGenerationKept "generation net change" (fun () -> setProfileNetPolicy genReg "toy:sample" "main" "off")
let activeWatch = checkGenerationKept "generation deactivation" (fun () -> setProfileActive genReg "toy:sample" "main" false)
checkEq "policy changes revoked the earlier launch" gen2Clean.Value 1
checkEq "earlier profile callbacks still pending" (gen1Watch.Value, gen2Watch.Value) (0, 0)

// Reset fires each callback once, after the cleanups of all the profile's launches
let endOrder = ResizeArray<string>()
let orderA = launchToy "order launch A" genReg gen "main"
let orderB = launchToy "order launch B" genReg gen "main"
orderA.OnProfileRevoke (fun () -> endOrder.Add "profile")
orderA.OnRevoke (fun () -> endOrder.Add "launch")
orderB.OnRevoke (fun () -> endOrder.Add "launch")
let _ = expectOk "generation reset" (resetProfile genReg "toy:sample" "main")
checkEq "profile callback runs after launch cleanups" (endOrder.ToArray()) [| "launch"; "launch"; "profile" |]
checkEq "reset fires released and revoked launches' callbacks once" (gen1Watch.Value, gen2Watch.Value) (1, 1)
checkEq "reset fires callbacks from before policy changes once" (capsWatch.Value, netWatch.Value, activeWatch.Value) (1, 1, 1)
checkEq "released launch cleanup never runs" gen1Clean.Value 0
checkEq "reset leaves sibling callback pending" genSiblingWatch.Value 0
check "reset leaves sibling launch current" (genSibling.IsCurrent ())

// A stale request cannot subscribe
let staleWatch = watchProfile gen2
checkEq "stale subscription does not run immediately" staleWatch.Value 0

let resetGen = launchToy "launch after generation reset" genReg gen "main"
let resetGenWatch = watchProfile resetGen
check "reset issues a new token" (not (sameToken gen1 resetGen))
let siblingAgain = launchToy "sibling relaunch after reset" genReg gen "sibling"
check "sibling token survives another profile's reset" (sameToken genSibling siblingAgain)

// Uninstall ends every profile of the app; reinstall starts new lifetimes
let _ = expectOk "generation uninstall" (uninstallApp genReg "toy:sample")
checkEq "uninstall fires each profile callback once" (resetGenWatch.Value, genSiblingWatch.Value) (1, 1)
setupToy "generation reinstall" genReg gen
let reinstalledGen = launchToy "launch after generation reinstall" genReg gen "main"
let reinstalledGenWatch = watchProfile reinstalledGen
check "reinstall token differs from last installed generation" (not (sameToken resetGen reinstalledGen))
check "reinstall token differs from first generation" (not (sameToken gen1 reinstalledGen))
let _ = expectOk "reset after generation reinstall" (resetProfile genReg "toy:sample" "main")
checkEq "reinstalled callback fires once" reinstalledGenWatch.Value 1
checkEq "ended main generations never fire again" (gen1Watch.Value, gen2Watch.Value, resetGenWatch.Value) (1, 1, 1)
checkEq "uninstalled sibling never fires again" genSiblingWatch.Value 1
checkEq "stale subscription never runs" staleWatch.Value 0

// A failed launch ends only itself
let failWatchReqs = ResizeArray<LaunchRequest>()
let failWatch = ref 0
let failingRunner : Runner<int, int> =
    createRunner "ToyVm/1" (fun m -> Ok m) (fun req _ ->
        failWatchReqs.Add req
        req.OnProfileRevoke (fun () -> failWatch.Value <- failWatch.Value + 1)
        if failWatchReqs.Count = 1 then Err "guest failed" else Ok 1)
let failWatchReg : Registry<int, int> = createRegistry ()
let _ = expectOk "failing register" (registerApp failWatchReg failingRunner toyApp)
let _ = expectOk "failing profile" (createProfile failWatchReg "toy:sample" "main" "Main")
expectErrContains "failing launch" "guest failed" (launch failWatchReg "toy:sample" "main" 640 480 1)
checkEq "failed launch does not fire profile callback" failWatch.Value 0
let _ = expectOk "launch after failure" (launch failWatchReg "toy:sample" "main" 640 480 1)
check "failed launch and retry share a token" (sameToken failWatchReqs.[0] failWatchReqs.[1])
let _ = expectOk "reset after failure" (resetProfile failWatchReg "toy:sample" "main")
checkEq "reset fires both launches' callbacks once" failWatch.Value 2

// Two registries share one runner, with identical profile labels and generations
let twin = captureCustom "ToyVm/1" 0
let twinReg1 : Registry<int, int> = createRegistry ()
let twinReg2 : Registry<int, int> = createRegistry ()
setupToy "twin 1" twinReg1 twin
setupToy "twin 2" twinReg2 twin
let twin1 = launchToy "twin 1 launch" twinReg1 twin "main"
let twin2 = launchToy "twin 2 launch" twinReg2 twin "main"
checkEq "twin profiles look identical" twin1.Profile twin2.Profile
check "twin tokens differ" (not (sameToken twin1 twin2) && not (sameToken twin2 twin1))
check "twin 1 token persists" (sameToken twin1 (launchToy "twin 1 relaunch" twinReg1 twin "main"))
check "twin 2 token persists" (sameToken twin2 (launchToy "twin 2 relaunch" twinReg2 twin "main"))
let twin1Watch = watchProfile twin1
let twin2Watch = watchProfile twin2
let _ = expectOk "twin 1 reset" (resetProfile twinReg1 "toy:sample" "main")
checkEq "twin 1 reset fires only its own callback" (twin1Watch.Value, twin2Watch.Value) (1, 0)
let _ = expectOk "twin 2 reset" (resetProfile twinReg2 "toy:sample" "main")
checkEq "twin 2 reset fires only its own callback" (twin1Watch.Value, twin2Watch.Value) (1, 1)
let twin1Next = launchToy "twin 1 launch after reset" twinReg1 twin "main"
let twin2Next = launchToy "twin 2 launch after reset" twinReg2 twin "main"
checkEq "twin profiles look identical after reset" twin1Next.Profile twin2Next.Profile
check "twin tokens still differ after reset" (not (sameToken twin1Next twin2Next))

// Revoking the shared runner ends the launches, not the profile generations
let twin1NextClean = watch twin1Next
let twin2NextClean = watch twin2Next
let twin1NextWatch = watchProfile twin1Next
let twin2NextWatch = watchProfile twin2Next
revokeRunner twin.Provider
check "runner revocation ends both launches" (not (twin1Next.IsCurrent ()) && not (twin2Next.IsCurrent ()))
checkEq "runner revocation runs launch cleanups" (twin1NextClean.Value, twin2NextClean.Value) (1, 1)
checkEq "runner revocation does not fire profile callbacks" (twin1NextWatch.Value, twin2NextWatch.Value) (0, 0)
let _ = expectOk "reset after runner revocation" (resetProfile twinReg1 "toy:sample" "main")
checkEq "reset still fires after runner revocation" (twin1NextWatch.Value, twin2NextWatch.Value) (1, 0)
let _ = expectOk "uninstall after runner revocation" (uninstallApp twinReg2 "toy:sample")
checkEq "uninstall still fires after runner revocation" (twin1NextWatch.Value, twin2NextWatch.Value) (1, 1)
let _ = expectOk "uninstall after reset" (uninstallApp twinReg1 "toy:sample")
checkEq "uninstall does not re-fire reset callbacks" (twin1Watch.Value, twin1NextWatch.Value) (1, 1)
checkEq "launch cleanups ran once overall" (twin1NextClean.Value, twin2NextClean.Value) (1, 1)

// ============================================================================
// 14. profileLifetime: the parent arms generation cleanup without a launch
// ============================================================================

let cold = captureCustom "ToyVm/1" 0
let coldReg : Registry<int, int> = createRegistry ()
check "lifetime of missing app is None" (profileLifetime coldReg "toy:sample" "main").IsNone
setupToy "cold" coldReg cold
check "lifetime of missing profile is None" (profileLifetime coldReg "toy:sample" "missing").IsNone
check "lifetime of profile under another app is None" (profileLifetime coldReg "toy:other" "main").IsNone

let coldLifetime (name: string) : ProfileSpec * ProfileToken * ((unit -> unit) -> unit) =
    match profileLifetime coldReg "toy:sample" "main" with
    | Some l ->
        passed <- passed + 1
        l
    | None -> failwithf "FAIL: %s expected Some, got None" name

let arm (subscribe: (unit -> unit) -> unit) : int ref =
    let n = ref 0
    subscribe (fun () -> n.Value <- n.Value + 1)
    n

// Reset before any launch
let (coldSpec1, coldToken1, coldArm1) = coldLifetime "cold generation 1"
checkEq "lifetime spec matches profile" coldSpec1 (getProfile coldReg "toy:sample" "main").Value
coldSpec1.GrantedCaps.[0] <- "Ring3"
checkEq "lifetime spec is a defensive copy" (getProfile coldReg "toy:sample" "main").Value.GrantedCaps [| "Net"; "VfsScope" |]
let coldWatch1 = arm coldArm1
let coldWatch1b = arm coldArm1
checkEq "arming does not fire" (coldWatch1.Value, coldWatch1b.Value) (0, 0)
let coldReentrant = ref 0
coldArm1 (fun () -> coldArm1 (fun () -> coldReentrant.Value <- coldReentrant.Value + 1))
let _ = expectOk "cold reset before launch" (resetProfile coldReg "toy:sample" "main")
checkEq "reset before launch reached no runner" cold.Reqs.Count 0
checkEq "reset before launch fires each callback once" (coldWatch1.Value, coldWatch1b.Value) (1, 1)

// Rearm: the old subscribe function stays bound to the ended generation
let coldStale = arm coldArm1
checkEq "stale registration does not run immediately" coldStale.Value 0
let (coldSpec2, coldToken2, coldArm2) = coldLifetime "cold generation 2"
checkEq "rearmed spec has next generation" coldSpec2.Generation 2
check "rearmed token differs" (not (sameProfileToken coldToken1 coldToken2))
let coldOrder = ResizeArray<string>()
let coldWatch2 = arm coldArm2
coldArm2 (fun () -> coldOrder.Add "profile")

// Armed state survives policy changes and matches the first launch
let _ = expectOk "cold caps change" (setProfileCaps coldReg "toy:sample" "main" [| "VfsScope" |])
let _ = expectOk "cold net change" (setProfileNetPolicy coldReg "toy:sample" "main" "full")
let _ = expectOk "cold deactivate" (setProfileActive coldReg "toy:sample" "main" false)
check "lifetime available while inactive" (profileLifetime coldReg "toy:sample" "main").IsSome
let _ = expectOk "cold reactivate" (setProfileActive coldReg "toy:sample" "main" true)
checkEq "policy changes do not fire armed callback" coldWatch2.Value 0
let coldWatch2Late = arm coldArm2
let coldReq = launchToy "cold first launch" coldReg cold "main"
check "first launch carries the armed token" (sameProfileToken coldToken2 coldReq.ProfileToken)
checkEq "first launch uses the armed root" coldReq.Profile.VfsRootPath coldSpec2.VfsRootPath
let (_, coldToken2Again, _) = coldLifetime "cold generation 2 again"
check "repeated lookup returns the same token" (sameProfileToken coldToken2 coldToken2Again)
coldReq.OnRevoke (fun () -> coldOrder.Add "launch")

// Uninstall
let _ = expectOk "cold uninstall" (uninstallApp coldReg "toy:sample")
checkEq "uninstall runs armed callback after launch cleanup" (coldOrder.ToArray()) [| "launch"; "profile" |]
checkEq "uninstall fires rearmed callbacks once" (coldWatch2.Value, coldWatch2Late.Value) (1, 1)
check "lifetime after uninstall is None" (profileLifetime coldReg "toy:sample" "main").IsNone

// Uninstall before any launch of a reinstalled profile
setupToy "cold reinstall" coldReg cold
let (_, coldToken3, coldArm3) = coldLifetime "cold reinstalled generation"
check "reinstalled token differs" (not (sameProfileToken coldToken2 coldToken3))
let coldWatch3 = arm coldArm3
let coldStale2 = arm coldArm2
let _ = expectOk "cold uninstall before launch" (uninstallApp coldReg "toy:sample")
checkEq "uninstall before launch fires once" coldWatch3.Value 1
checkEq "ended generations never fire again" (coldWatch1.Value, coldWatch1b.Value, coldWatch2.Value) (1, 1, 1)
checkEq "stale registrations never run" (coldStale.Value, coldStale2.Value, coldReentrant.Value) (0, 0, 0)

// ============================================================================
// 15. PackageVersion: informational, exact, and never the runner's to change
// ============================================================================

let versionA = "1.2.3-rc.1+build~7"
let versionB = "2.0.0"
let storedVersion (r: Registry<int, int>) (appId: string) : string option = (getApp r appId).Value.PackageVersion

// Launches privately and disposably, and checks what the runner's callback was given
let checkLaunchVersion
    (name: string)
    (r: Registry<int, int>)
    (reqs: unit -> LaunchRequest[])
    (appId: string)
    (generation: int)
    (expected: string option) =
    let launchOne (kind: string) (mode: InstanceMode) (start: unit -> ArResult<int>) =
        let before = (reqs ()).Length
        let _ = expectOk (name + " " + kind) (start ())
        let seen = reqs ()
        checkEq (name + " " + kind + " dispatched once") seen.Length (before + 1)
        let req = seen.[before]
        checkEq (name + " " + kind + " version") req.App.PackageVersion expected
        checkEq (name + " " + kind + " mode") req.Profile.Mode mode
        checkEq (name + " " + kind + " generation") req.Profile.Generation generation
    launchOne "persistent" PrivatePersistent (fun () -> launch r appId "default" 640 480 1)
    launchOne "disposable" Disposable (fun () -> launchDisposable r appId "default" 640 480 1)

// Every packaged runner, versioned and not, on both sides of a generation reset
let nativeReqs () = native.Reqs.ToArray()
let flatpakReqs () = flatpakCalls.ToArray() |> Array.map (fun (req, _, _) -> req)
let managedReqsOf (calls: ResizeArray<ManagedCall>) () = calls.ToArray() |> Array.map (fun c -> c.ManagedReq)
let packaged : (Runner<int, int> * AppManifest * (unit -> LaunchRequest[]))[] =
    [| (native.Provider, nativeApp, nativeReqs)
       (flatpakProvider, flatpakApp, flatpakReqs)
       (dotnetProvider, dotnetApp, managedReqsOf dotnetCalls)
       (beamProvider, beamApp, managedReqsOf beamCalls)
       (jvmProvider, jvmApp, managedReqsOf jvmCalls)
       (wasiProvider, wasiApp, managedReqsOf wasiCalls) |]
for version in [| Some versionA; None |] do
    let versionReg : Registry<int, int> = createRegistry ()
    for (provider, app, reqs) in packaged do
        let name = sprintf "%s version %A" app.AppId version
        let registered = expectOk (name + " register") (registerApp versionReg provider { app with PackageVersion = version })
        checkEq (name + " returned by register") registered.PackageVersion version
        checkEq (name + " returned by getApp") (storedVersion versionReg app.AppId) version
        let _ = expectOk (name + " profile") (createProfile versionReg app.AppId "default" "Default")
        checkLaunchVersion (name + " before reset") versionReg reqs app.AppId 1 version
        let _ = expectOk (name + " reset") (resetProfile versionReg app.AppId "default")
        checkLaunchVersion (name + " after reset") versionReg reqs app.AppId 2 version
        checkEq (name + " stored after reset") (storedVersion versionReg app.AppId) version
    checkEq (sprintf "listApps versions %A" version)
        (listApps versionReg |> Array.map (fun a -> a.PackageVersion)) (Array.create packaged.Length version)

// Versioned and unversioned apps keep their own versions in one registry
let mixedReg : Registry<int, int> = createRegistry ()
let _ = expectOk "mixed versioned" (registerApp mixedReg native.Provider { nativeApp with PackageVersion = Some versionA })
let _ = expectOk "mixed unversioned" (registerApp mixedReg flatpakProvider flatpakApp)
let mixedPwa = expectOk "mixed pwa" (registerApp mixedReg pwaProvider { pwaApp with PackageVersion = Some versionB })
checkEq "pwa validation keeps version" mixedPwa.PackageVersion (Some versionB)
checkEq "listApps keeps each version"
    (listApps mixedReg |> Array.map (fun a -> a.PackageVersion)) [| Some versionA; None; Some versionB |]

// One app at two versions, as separate installs side by side
let sideA : Registry<int, int> = createRegistry ()
let sideB : Registry<int, int> = createRegistry ()
let installVersion (name: string) (r: Registry<int, int>) (version: string option) : ProfileSpec =
    let _ = expectOk (name + " register") (registerApp r native.Provider { nativeApp with PackageVersion = version })
    expectOk (name + " profile") (createProfile r nativeApp.AppId "default" "Default")
let sideProfileA = installVersion "side A" sideA (Some versionA)
let sideProfileB = installVersion "side B" sideB (Some versionB)
checkEq "version does not affect the profile" sideProfileA sideProfileB
checkLaunchVersion "side A" sideA nativeReqs nativeApp.AppId 1 (Some versionA)
let sideReqA = lastReq native
checkLaunchVersion "side B" sideB nativeReqs nativeApp.AppId 1 (Some versionB)

// Registering another version is still a duplicate; replacing one takes an uninstall
expectErrContains "second version of an installed app" "already registered"
    (registerApp sideA native.Provider { nativeApp with PackageVersion = Some versionB })
checkEq "refused version changes nothing" (storedVersion sideA nativeApp.AppId) (Some versionA)
let _ = expectOk "side A uninstall" (uninstallApp sideA nativeApp.AppId)
let _ = installVersion "side A reinstall" sideA (Some versionB)
checkLaunchVersion "side A reinstalled" sideA nativeReqs nativeApp.AppId 2 (Some versionB)
checkEq "earlier request keeps its version" sideReqA.App.PackageVersion (Some versionA)
let _ = expectOk "side A second uninstall" (uninstallApp sideA nativeApp.AppId)
let _ = installVersion "side A unversioned" sideA None
checkLaunchVersion "side A unversioned" sideA nativeReqs nativeApp.AppId 3 None

// A validator sees the version but must return it unchanged
let registerAnswering (source: string option) (answer: string option) : Registry<int, int> * ArResult<AppManifest> * string option =
    let r : Registry<int, int> = createRegistry ()
    let seen : string option ref = ref None
    let provider : Runner<int, int> =
        createRunner "ToyVm/1"
            (fun m ->
                seen.Value <- m.PackageVersion
                Ok { m with PackageVersion = answer })
            (fun _ _ -> Ok 1)
    let result = registerApp r provider { toyApp with PackageVersion = source }
    (r, result, seen.Value)

let checkVersionForgery (name: string) (source: string option) (answer: string option) =
    let (r, result, seen) = registerAnswering source answer
    checkEq (name + ": validator sees the version") seen source
    expectErrContains (name + ": refused") "runner changed app identity" result
    checkEq (name + ": nothing registered") (listApps r).Length 0

checkVersionForgery "substitute version" (Some versionA) (Some versionB)
checkVersionForgery "substitute version case" (Some versionA) (Some (versionA.ToUpperInvariant()))
checkVersionForgery "truncate version" (Some versionA) (Some "1.2.3")
checkVersionForgery "remove version" (Some versionA) None
checkVersionForgery "inject version" None (Some versionA)
checkVersionForgery "inject empty version" None (Some "")

// Compared by text: an equal version in a new string is unchanged
let (rebuiltReg, rebuiltResult, _) = registerAnswering (Some versionA) (Some (String(versionA.ToCharArray())))
let _ = expectOk "equal version accepted" rebuiltResult
checkEq "equal version stored" (storedVersion rebuiltReg "toy:sample") (Some versionA)

// ============================================================================
// Summary
// ============================================================================

printfn "test_app_runner: %d passed, %d failed" passed failed
if failed > 0 then
    exit 1
