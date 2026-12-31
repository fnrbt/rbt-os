# `AppHost/1` — App + Persisted State Holder & Capability Interposition Architecture

In RBT-OS, **neither the desktop shell (`DesktopHome`), the mobile shell (`MobileHome`), nor a remote session shell (`ScopedRdpHome`) is special — and NONE of them hold raw app storage.**

Every shell is an unprivileged graphical app that receives two capabilities:
1. Its own **`Composit` surface slot** (`CompositSlot`), and
2. An **`AppHost/1` capability (`AppHostCap`)** — either direct or wrapped through composable capability interposition layers (`AppHostWrap`).

All installed app binaries (`PackageRead`), runner bindings (`NativeRbo` / `CRunner` / `NtRunner`), saved capability grants, and persisted app data (`Workspace` + optional `ScopedBlock` volumes) live strictly inside the **`AppHost`** (`RootAppHost` or an isolated nested `AppHost`), **never inside any Home shell**.

> **Related docs:** [home-protocol.md](home-protocol.md) · [dev-environment-and-toolchains.md](dev-environment-and-toolchains.md) · [trusted-code-and-loading.md](trusted-code-and-loading.md)

---

## 1. Separating `AppHost/1` from `Shell`

Traditional operating systems conflate the launcher UI, the user's mutable home directory, and process authority into one privileged shell session. RBT-OS cleanly splits the two concerns:

| Responsibility | `AppHost` (`RootAppHost` / Nested `AppHost`) | `Shell` (`DesktopHome`, `MobileHome`, `ScopedRdpHome`, `DevOverrideHome`) |
| --- | --- | --- |
| **Raw storage ownership** | Owns private `CasStore` (`PackageRead`), per-app persisted `Workspace` (`Vfs/1`), optional `ScopedBlock` pool, and persisted sub-storage pool | **ZERO raw storage access.** Cannot touch `CasStore`, any app's `Workspace`, or `ScopedBlock` |
| **App lifecycle & isolation** | Derives per-app `Launch.Root` budgets, enforces `GestureToken`s, attaches/detaches `Composit` surfaces, performs live cap revocation & `Vfs/1` RW→RO attenuation | Calls `AppHost/1` (`ListApps`, `Launch`, `Open`, `Pick`, `Stop`, `RevokeCap`, `AttenuateVfsReadOnly`, `ListRunning`) |
| **Presentation & ergonomics** | Zero UI policy — renders nothing on its own | Owns window layout, spring physics (`MobileHomeV2`), `Spine` titlebars, docks, switchers, and notifications |
| **Multi-shell & nested trees** | Can be passed recursively to child shells (shared state) OR allocate a private persisted sub-storage slot via `RequestSubStorage` for an independent nested `AppHost` | Wraps `AppHost/1` via `AppHostWrap` to filter apps, inject local tools, override dev builds, attenuate caps, or lock surfaces to a child `CompositSlot` |

---

## 2. Private Association Table & Zero-Leak Guarantee

Inside `RootAppHost`, installed apps are stored in a strictly private association table:

```text
app_id ──▶ {
    PackageRead      : Tier 1 immutable CoW CAS digest (SHA-256, pinned)
    Runner           : NativeRbo | CRunner | NtRunner | BuildArenaLocal
    Workspace        : Persisted Tier 2 CoW Vfs/1 volume (app-private state)
    ScopedBlock      : Optional persisted raw 4 KiB block volume (DB/WAL)
    SavedCapGrants   : Declared & user-approved AppCapKind[]
}
```

When `RootAppHost.toCap` mints an **`AppHost/1`** capability (`AppHostCap`), the caller receives **only** the capability closures:

| Method | Signature | Security Invariant |
| --- | --- | --- |
| `ListApps` | `() -> AppManifest[]` | Returns read-only manifests visible through this capability (never exposes internal storage handles) |
| `Launch` | `(appId, compositSlot, payloadCaps, gestureToken) -> Result<AppSessionHandle, AppHostError>` | Requires unforgeable, single-use, non-expired `Composit` `GestureToken`; derives child `Launch.Root` or attaches a 2nd surface to an already-running instance |
| `Open` | `(mimeOrApp, singleFileCap, compositSlot, gestureToken) -> Result<AppSessionHandle, AppHostError>` | Passes ONLY an attenuated single-file `VfsFileCap` (never a directory or sibling file) |
| `Pick` | `(filter, compositSlot, gestureToken) -> Result<VfsFileCap, AppHostError>` | Trusted Powerbox file picker returning one read-only `VfsFileCap` with zero sibling traversal |
| `Stop` | `(instanceId) -> Result<unit, AppHostError>` | Synchronously calls `Launch.revoke` + `Launch.quiesce`, detaches all surfaces, revokes payload caps (0 leaked handles), while **persisted `Workspace` & `ScopedBlock` survive** |
| `RevokeCap` | `(instanceId, capKind) -> Result<unit, AppHostError>` | Immediately blocks subsequent capability calls across all attached surfaces (`DeniedCapRevoked`) |
| `AttenuateVfsReadOnly` | `(instanceId) -> Result<unit, AppHostError>` | Live downgrades `Vfs/1` from `RW → RO` (`WriteAppFile` fails with `DeniedReadOnly`; `ReadAppFile` continues working) |
| `ListRunning` | `() -> RunningInstanceSummary[]` | Lists active instances, attached `CompositSlot`s, and effective caps visible to this wrapper |
| `RequestSubStorage` | `(slotName, PrivateDir \| ScopedBlock) -> Result<SubStorageGrant, AppHostError>` | Allocates or re-opens a persisted, isolated sub-storage slot inside the parent `AppHost`'s private pool for a nested `AppHost` / `WorkspaceManager` |

---

## 3. Recursive Passing to `MobileHome` & Multi-Surface Attach Semantics

Because `DesktopHome` holds an `AppHost/1` capability, it can launch **`MobileHome`** (`MobileHomeV2`) as an ordinary window inside `DesktopHome` and pass the **same** `AppHost/1` wrapped with `AppHostWrap.bindCompositor mobileSubComposit`:

```text
RootAppHost (owns private CasStore + per-app Workspaces + ScopedBlocks)
   │
   ├──▶ DesktopHome  [AppHost/1 |> bindCompositor(desktop-composit)]
   │        │
   │        └── launches MobileHome as a normal window, passing:
   │            [AppHost/1 |> bindCompositor(mobile-subcomposit)]
   │                 │
   │                 └── MobileHomeV2 (spring UI, 0 raw storage)
   │                     taps rbt-web & Notes ──▶ attaches 2nd surface
   │                     strictly inside slot=mobile-subcomposit!
```

### Shared-Instance / Surface-Attach Semantics
If `rbt-web` (or `Notes` / `Files`) is already running in `DesktopHome` and the user taps `rbt-web` inside the nested `MobileHome` window:
1. `MobileHome` calls `Launch("rbt-web", ...)` through its bound `AppHost/1`.
2. `bindCompositor(mobile-subcomposit)` unconditionally overrides the target slot to `mobile-subcomposit` — even if buggy or hostile code passes `desktop-composit`, the surface can **never** escape the phone viewport.
3. `RootAppHost` detects the live `rbt-web` instance (`InstanceId = #1`), attaches a **second `AttachedSurface`** (`SlotId = "mobile-subcomposit"`, `IsSharedAttach = true`) to that same instance and same persisted `Workspace`.
4. Bookmarks written in `DesktopHome` (`"https://rbt.os/apphost"`) and notes written in `Notes` (`"persisted in AppHost private area"`) appear **immediately** inside `MobileHome` — and edits from `MobileHome` are immediately visible in `DesktopHome` with **zero state corruption** (no dual-writer conflict on a database or profile lock!).

---

## 4. Capability Interposition Wrappers (`AppHostWrap`)

Because `AppHost/1` is an ordinary capability interface (`AppHostCap`), any parent shell or broker can compose pure interposition wrappers (`AppHostCap -> AppHostCap`) without kernel privileges or special OS modes:

| Wrapper | Semantics | Fail-Closed Guarantee |
| --- | --- | --- |
| `filterApps predicate` | Removes matching apps from `ListApps()` and `ListRunning()` | `Launch`, `Open`, `Stop`, `RevokeCap`, and `AttenuateVfsReadOnly` on hidden apps immediately return `Error (DeniedByFilter ...)` |
| `injectApps extraEntries` | Appends local/custom/`BuildArena` apps into `ListApps()` and launches them locally | Injected apps stay invisible to the parent shell and bind cleanly to the wrapper's `Launch.Root` |
| `overrideApp appId replacement` | Swaps one `appId` strictly inside this wrapper | Parent `DesktopHome` and sibling shells keep launching the untouched stable build |
| `bindCompositor forcedSlot` | Ignores caller's slot argument on `Launch`/`Open`/`Pick` and forces `forcedSlot` | Child shell can **never** pop windows onto the parent desktop |
| `denyCapabilities blockedCaps` | Strips specified caps from `DeclaredCaps` and every returned `AppSessionHandle` | `ProbeCap` returns `DeniedByCapAttenuation`; stripping `VfsRwCap` forces read-only writes (`DeniedReadOnly`) |
| `denySubStorage` | Disables `RequestSubStorage` for untrusted/guest shells | Always returns `DeniedSubStoragePolicy` |

### Production Composition Recipes

1. **Scoped RDP / Remote Pair Session (`ScopedRdpHome`)**:
   ```fsharp
   rootAppHostCap
   |> AppHostWrap.filterApps (fun m -> m.AppId <> "vault" && m.AppId <> "banking")
   |> AppHostWrap.injectApps [| buildArenaToolEntry |]
   |> AppHostWrap.denyCapabilities [| ClipboardCap |]
   |> AppHostWrap.bindCompositor rdpVirtualComposit
   |> AppHostWrap.denySubStorage
   ```
   - `Vault` and `Banking` have zero visibility and fail closed on direct `Launch`/`Open`.
   - `BuildArena Tool` is injected locally into the session.
   - `rbt-web` opens strictly into `rdp-virtual` with `ClipboardCap` stripped while `DesktopHome`'s own `rbt-web` surface retains `ClipboardCap`.

2. **Kiosk / Guest Shell**:
   ```fsharp
   rootAppHostCap
   |> AppHostWrap.filterApps (fun m -> m.AppId = "rbt-web")
   |> AppHostWrap.denyCapabilities [| ClipboardCap; VfsRwCap; NotifyCap |]
   |> AppHostWrap.bindCompositor kioskComposit
   |> AppHostWrap.denySubStorage
   ```

3. **Coding-Agent Desktop**:
   ```fsharp
   rootAppHostCap
   |> AppHostWrap.filterApps (fun m -> m.AppId = "rbt-files" || m.AppId = "rbt-web")
   |> AppHostWrap.injectApps [| agentTestRunner; buildArenaInspector |]
   |> AppHostWrap.denyCapabilities [| ClipboardCap; TrustCap |]
   |> AppHostWrap.bindCompositor agentVirtualComposit
   |> AppHostWrap.denySubStorage
   ```

4. **Dev Override Shell (`DevOverrideHome`)**:
   ```fsharp
   rootAppHostCap
   |> AppHostWrap.overrideApp "rbt-web" rbtWebDevEntry
   |> AppHostWrap.bindCompositor devComposit
   ```
   - Tests `rbt-web-dev` (`dev-canary-0.9`) safely alongside stable `rbt-web` (`stable-1.0`) on `DesktopHome` with zero interference.

---

## 5. Nested `WorkspaceManager` `AppHost`s (Work vs Personal Isolation)

When a user wants **completely isolated persisted state** (e.g., *Work* vs *Personal* profiles, or a disposable client workspace) rather than shared apps, a nested `WorkspaceManager` does **not** reuse the parent's app workspaces. Instead it calls `AppHostWrap.spawnIsolatedAppHost`:

1. Requests a persisted `PrivateDir` (and optional `ScopedBlock`) slot from the parent `AppHost` via `RequestSubStorage("work-workspace", PrivateDir)`.
2. Derives an isolated `Launch.Root` and instantiates an independent inner `RootAppHost` whose per-app workspaces live strictly inside `"apps/<appId>/..."` of that sub-storage slot.
3. Launching `rbt-web` inside `WorkWorkspaceHost` stores `"https://corp.internal/q4-roadmap"` completely separate from `Personal`'s `"https://rbt.os/apphost"`.
4. Shutting down `WorkWorkspaceHost` revokes its `Launch.Root` with **0 leaked handles**, while the parent's persisted sub-storage pool retains the slot. Re-spawning `WorkWorkspaceHost` on `"work-workspace"` immediately recovers both persisted `Workspace` files and `ScopedBlock` blocks!

---

## 6. Reference Implementation & Verification

Implemented in pure F# (zero C, zero Python, zero BCL in core):
- **`AppHost1.fs`** — `AppHostCap` (`AppHost/1`), `GestureAuthority`, `VfsFileCap`, `ScopedBlockVolume`, `RootAppHost`, and `AppHostWrap`.
- **`RecursiveHomeWiring.fs`** — Live wiring of `DesktopHome`, `MobileHome` (`MobileHomeV2`), `ScopedRdpHome`, `DevOverrideHome`, and `WorkWorkspaceHost`.
- **`tests/test_apphost_recursive.fsx`** — Comprehensive FSI verification suite proving all 4 scenarios, gesture-token enforcement, Powerbox `Pick`/`Open`, zero storage leak to shells, live `RevokeCap` & `AttenuateVfsReadOnly`, shared persistence across `DesktopHome ↔ MobileHome`, isolated persistence + restart survival across `Personal` vs `Work`, and 0 leaked handles.
- **Freestanding `rbtc --kernel --define ADDR64 --define RBT`**: Compiles `AppHost1.fs` + `RecursiveHomeWiring.fs` + `MobileHomeV2.fs` + `DevStorage.fs` cleanly with **0 undefined symbols**.
