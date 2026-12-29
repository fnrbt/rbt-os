# Home App & `AppManager/1` Protocol

In `rbt-os`, **Home is not a special app type or kernel privilege.** It is simply an app that holds an **`AppManager/1`** capability. Every graphical process receives a window (`GpuPort`), and every launcher — root Desktop Home, a nested Mobile Home, or an ordinary app that hosts helpers — speaks the same **`AppManager/1`** capability protocol.

## 1. Terminology: `Package` → `Profile` → `Instance`

- **`Package`** — Immutable, content-addressed, inert bundle of code, assets, and manifest stored in `Packages/1` (`.rbo` bundles with `TrustedManagedRbo` provenance, or untrusted artifacts for ring-3 `UserProcess`), carrying **zero ambient authority and zero mutable state**. Every app is implemented as a `Package`.
- **`Profile`** (short for *app profile*) — A named, durable binding of a `Package` plus its attenuated capability grants (`Net`, `Fonts`, `BlockLease`, `VfsScope`, `Ring3`, `AppManager/1`, named `CapRpc` services) and presentation hints (`Label`, `Badge`, `DefaultW`, `DefaultH`). Two profiles (e.g. *Browser (Work)* and *Browser (Private)*) can run the exact same `Package` with completely different authority and storage.
- **`Instance`** — A live running process tree spawned for a `Profile` into a caller-supplied `GpuPort` surface.

## 2. Core Invariant: Home Is Defined by Holding `AppManager/1`

A Home app is simply a launcher/compositor granted an `AppManager/1` capability:

- **Root Home (`DesktopHome`)** receives only a generic **`BootEnv`** from the kernel (a single full-screen undecorated `Display` `GpuPort` plus generic root capabilities: `WebFactory`, `Fonts/1`, `Ring3Gate`, `WallClock`, optional `RecTrigger`, optional service targets). Root Home builds the root **`AppManager/1`** provider from its configured profiles.
- **Pass-through by default:** App Managers dynamically mint fresh pass-through `AppManager/1` lanes (`AppManager.mintClient` inside `serveLoop`) whenever a launched app requests `AppManager/1` permission, so nested Homes and shells can launch any app including another app requesting `AppManager/1`. They attenuate or hide apps only when there is an explicit policy reason (for example, `Containers` receives a least-privilege lane scoped only to activating `"browser"`).
- **Normal apps** do **not** receive `AppManager/1` unless they request it (or receive a minimal attenuated slice).
- **Recursive Home (`MobileHome`)** is an ordinary app that receives a **pass-through `AppManager/1` capability** by default (no direct access to `WebFactory`, `Ring3Gate`, `BrowserCa`, or any parent `LaunchRing`). It mints its own child `GpuPort`s dynamically and passes them to `AppManager.launch`.
- **Custom & private app trees:** Because `AppManager/1` is just an ordinary capability interface, any Home or normal app is free to **implement or wrap `AppManager/1` itself** — hiding upstream apps, exposing private apps from its own `Packages/1` + caps (invisible to the parent), or running sub-apps under itself without receiving an upstream `AppManager/1` at all.

### Virtualized OS Services by Convention (`ProfileStore/1`, `user/home/profile_services.fs`)

By convention, an app profile receives a thin bundle of virtualized OS service capabilities — never ambient host resources:

- **`Display`** — The single handed-in `GpuPort` surface assigned by the parent/Home.
- **`Blocks` (`BlockLease`)** — Raw 4 KiB storage blocks for databases, WAL stores, and caches.
- **`PrivateDir` (`VfsScope`)** — Scoped private file/directory area.
- **Project files** — The development editor receives only the files and build operation chosen by its project provider.
- **Embedded database** — A package can link `lib/database` and use its own schema. No database service or application-specific record protocol is required.
- **`Net`** — Interceptable network factory (`WebFactory` / `netsvc`), enabling per-profile VPN, firewall, mock, or capture proxies transparently.
- **`Fonts/1` & `Clock`** — Font catalog slice and monotonic/wall-clock access.

Because every service is an ordinary capability endpoint, any parent or recursive Home can intercept, wrap, mock, or virtualize any of them without kernel changes. From the app's perspective these are just normal OS services (the app knows nothing about profiles); persistence happens solely because `AppManager/1` binds durable backing grants to the `Profile` and re-hands session grants across launches (or swaps in RAM-backed ephemeral grants for private/incognito profiles). Durable profile storage follows the provider that created the profile (so resetting or uninstalling a recursive Home cleanly reclaims everything created under it).

## 3. `AppManager/1` Interface (`user/home/app_manager.fs`)

Each client receives a dedicated, attenuated `(Req: SendEndpoint, Resp: RecvEndpoint)` lane scoped to an explicit `AllowedIds: string[]` list:

- **`list() -> ProfileInfo[]`** — Returns `{ Id; Label; Badge; DefaultW; DefaultH }` for the profiles visible on this lane.
- **`launch(profileId, handedWindow: GpuPort, w, h) -> bool`** — Moves the caller's freshly created `GpuPort` (`gpuMovePort`) to the provider and sends its transferred endpoint tokens in a fixed-size IPC record. The provider validates `profileId` against `lane.AllowedIds`, reconstructs the `GpuPort`, lazily provisions the default `Profile` on first launch (see below), spawns the instance inside that handed-in window, and returns whether launch succeeded. The launched app can never create arbitrary top-level windows on its own.
- **`activate(profileId, argCode) -> bool`** — Optional hint asking the provider to focus or navigate an existing profile instance (for example, `Containers` clicking `[Open Web]` asks to activate `"browser"`).
- **`reset(profileId) -> bool`** — Bumps the profile's generation and clears its provisioned flag / durable state binding so the next launch transparently starts with a fresh default profile.
- **`createProfile(appId) -> int`** — Creates an additional independent `Profile` bound to the same `Package` (returning the new profile index/count `> 0`, or `0` on failure).

### Transparent First-Launch Provisioning

Desktop Home opens `<id>/default` on first use, creating it only if absent. Reset revokes sessions and removes the named volume. The next launch gets a new volume identity. Private and temporary stores stay in RAM.

For persistent profiles, run `dotnet fsi --define:HOST_TEST scripts/storage/app_disk.fsx apps.raw` to create a **new** GPT image. Boot with `-fw_cfg name=opt/fsc/app-blocks,string=1 -drive if=none,id=apps,file=apps.raw,format=raw -device nvme,drive=apps,serial=APPBLOCKS`. A missing or invalid requested store disables profile blocks; it is never silently formatted or replaced by temporary storage. This is separate from the JFS workspace disk.

## 4. Compositor Boundary (`services/graphics/gpu_comp.fs`, `os/os_panel.fs`)

- The **physical GPU process** (`gpuProc` in `services/graphics/gpu_comp.fs`, launched by `services/graphics/gpu_main.fs`) handles hardware scanout, capture, input routing, and presenting surfaces. It owns **no** `OsPanel`, **no** app catalog, and **no** showcase lanes.
- **`DesktopHome`** (`os/desktop_home.fs`) runs `gpuHostedDesktop` on the single undecorated full-screen `GpuPort` handed to it by the kernel, owns the dynamic `OsPanel` populated strictly from `AppManager.list`, and dynamically attaches each launched app's `GpuServerPort` into the first free compositor slot on demand.
- **`os/kernel.fs`** is locked down by `scripts/test_architecture.py` so it cannot reference demo/launcher modules (`DinahWispApp`, `DinahReplApp`, `MobileHome`, `ContainersSvc`, `AppCatalog`, `OsPanel`, `home-launcher`, `mBrowserLane`).

## 5. Dynamic `.rbo` `Package` Loading (`Packages/1` + `PkgAppHost`)

- **`user/packages/pkg_app_host.fs`** is a generic `RBP1` `.rbo` graphical app host (`magic = 0x31504252`, `entry = __managed_v1_app_pkg_1`) that loads any `TrustedManagedRbo` bundle resolved from `Packages/1` via `ManagedLink.prepareSingle` + `rtManagedOpenSized` and drives its `Init` / `Paint` / `Click` control-page ABI over a handed-in `GpuPort` and `ProfileStore/1` capability.
- Build **Notes (.rbo)** with `bash user/apps/pkg_notes/build.sh pkg_notes.rbo` and pass `-fw_cfg name=opt/fsc/pkg-notes,file=pkg_notes.rbo -fw_cfg name=opt/fsc/start-profile,string=pkg-notes` to Desktop Home. The package reads and commits its own counter through `ManagedBlocks`. The host supplies a 4 KiB transfer page, services bounded read/write/flush requests, and serializes each event against other windows of that profile. Notes updates the display after the last flush succeeds.
- The follow-up step peels the remaining built-in apps (`Containers`, `Dinah REPL`, `SSH Terminal`, `MobileHome`, `Browser` host, and `DesktopHome` itself) and shared libraries out of `os/files.txt` into `.rbo` packages resolved through `Packages/1`.

## 6. Three-Layer `App` / `Profile` / `AppRunner` Architecture (`user/packages/app_runner.fs`)

To keep **`AppManager/1`** completely runner-agnostic — so Desktop Home, Mobile Home, and the App Store treat native apps, Flatpaks, PWAs, and ring-3 language runtimes identically — `user/packages/app_runner.fs` (`module AppRunner`) splits launch and lifecycle management into three pure, zero-global-mutable layers:

1. **`App` (`AppManifest`)** — Immutable declaration of a single installed app: `(AppId, Name, Runner, ArtifactRef, DeclaredCaps, OriginAllowlist, MinimalChrome)`. One immutable install exists per `AppId`, regardless of how many profiles use it.
2. **`Profile` (`ProfileSpec`)** — Runner-agnostic stateful record: `(ProfileId, AppId, DisplayName, Generation, VfsRootPath, NetPolicy, GrantedCaps, Active)`. Any app on **any** runner can have multiple isolated profiles (for example, *Personal* and *Work*). Calling `resetProfile` behaves uniformly across every runner: it bumps `Generation`, revokes all `GrantedCaps`, resets `NetPolicy` to `"off"`, records the old VFS root as wiped, and rotates `VfsRootPath` to `.../gen<N>`.
3. **`AppRunner` (`LaunchPlan` projection)** — Concrete capability projection produced from `(AppManifest, ProfileSpec, WindowW, WindowH)` by `projectLaunch` / `Registry.resolveLaunch`:

| `RunnerKind` | `LaunchPlan` | Isolation & Security Invariants |
|---|---|---|
| `Native` | `NativeLaunch(pkgRef, profileId, gen)` | Content-addressed `.rbo` package from `Packages/1`; per-profile `ProfileStore/1` backing root `/profiles/native/<appId>/<profileId>/gen<N>`. |
| `Flatpak` (`FlatpakRunner`) | `FlatpakLaunch(flatpakAppId, profileId, xdgVfsRoot, portalGrantTag, markingLabel, markingRgb, forceSsd)` | Strict reverse-DNS App ID; **1 immutable install** + per-profile isolated `XDG_*` root (`/profiles/flatpak/<appId>/<profileId>/gen<N>/xdg` with `config`/`data`/`cache`/`state`) and `VfsScope` portal grant tag; server-side title-bar marking enforced with `forceSsd = true`. |
| `Pwa` (`PwaRunner`) | `PwaLaunch(startUrl, allowedOrigins, storageVfsRoot, minimalChrome, profileId, gen)` | `pwa:<host>` App ID; strict `http://` or `https://` start URL; origin-attenuated `Net` allowlist strictly bounded by `OriginAllowlist` (fail-closed on cross-origin, scheme downgrade, port mismatch, subdomain/suffix spoof, userinfo `@`, backslash `\`, percent-encoding in authority, non-`http(s)` schemes such as `javascript:`/`data:`/`file:`, and malformed URLs); isolated per-profile storage root (`/profiles/pwa/<host>/<profileId>/gen<N>/pwa-storage`); `minimalChrome = true` always enforced. |
| `DotnetAot`, `Beam`, `Jvm`, `Wasi` | `Ring3RuntimeLaunch(runtimeKind, elfArtifact, pkgRef, vfsCapRoot, profileId, gen)` | Unified launcher projection for untrusted ring-3 `UserProcess` language runtimes (`/runtimes/dotnet_aot_guest.elf`, `/runtimes/beam_guest.elf`, `/runtimes/jvm_guest.elf`, `/runtimes/wasi_guest.elf`) with immutable `pkgRef` and isolated per-profile capability root `/profiles/<runtime>/<appId>/<profileId>/gen<N>/cap`. |

### Registry API & Fail-Closed Guarantees

`AppRunner.Registry` provides the runner-agnostic backing store for `AppManager/1`:

- `registerApp`, `uninstallApp`, `getApp`, `listApps` (defensive copies; `uninstallApp` wipes every profile owned by that app).
- `createProfile`, `createProfileWithPolicy`, `resetProfile`, `getProfile`, `listProfiles`, `listAllProfiles`, `setProfileCaps`, `setProfileNetPolicy`, `setProfileActive`.
- `resolveLaunch` / `projectLaunch` (validates active flag, matching `AppId`, window bounds, valid VFS root, and capability ceiling `GrantedCaps ⊆ DeclaredCaps`).
- `checkPwaOriginAllowed` / `checkPwaPlanUrlAllowed` (strict canonical origin equality; poisoned allowlist entries and malformed candidate URLs always return `false`).
- Host tests: `dotnet fsi --define:HOST_TEST scripts/test_app_runner.fsx`.
