# Linux Compartments, Service VM & Flatpak Architecture (`LinuxRun/1`)

Engineering design for running Linux apps, toolchains, and isolated workspaces on `rbt-os` without Qubes-style TemplateVMs, fragile `bind-dirs`, or ambient daemon authority. Implemented in [`user/linux/LinuxCompartments.fs`](../user/linux/LinuxCompartments.fs) and verified on the host by [`scripts/test_linux_compartments.fsx`](../scripts/test_linux_compartments.fsx).

---

## 1. Three Runtime Modes

Every Linux workload belongs to exactly one of three runtime modes enforced by `LinuxCompartments` (`LinuxRun/1`):

| Mode | Lifecycle & Storage | Decoration Policy | Allowed Role |
|---|---|---|---|
| **`SystemLinux`** *(Linux service VM)* | Shared immutable service VM in the default composition (`system-linux:immutable`); not kernel-privileged—any domain with the VM capability can host its own Linux service VM implementing the same interface; cannot be stopped, rolled back, or deleted via normal compartment RPCs | `ForceSsd = true`, `SYSTEM LINUX` (`#2F4858`) | **Podman + Flatpak only.** Hosts Flatpak desktop apps and doubles as the isolated Nix closure fetcher/builder. Rejects arbitrary shell sessions and `apt`/`dnf`/`apk`/`pacman`/`nix-env` mutations. |
| **`Persistent`** | Dedicated Linux VM with durable disk ref (`disk:<id>`) | `ForceSsd = true` (mandatory; guest cannot disable) | Long-lived developer or project workspaces with explicit `VfsScope` mounts, `NetPolicy`, and optional read-only `/nix/store` closures. |
| **`Ephemeral`** | Dedicated Linux VM with volatile `HvCow` overlay (`hvcow:<id>:gen<N>`) | `ForceSsd = true` (mandatory; disposable accent e.g. `#D97706`) | Disposable tasks (untrusted downloads, scratch builds, one-off browsing). Stopping or rolling back **automatically wipes** the overlay generation (`OverlayGen++`, `WipeCount++`) and revokes all ephemeral `VfsScope` grants. |

```mermaid
flowchart LR
    subgraph Host["rbt-os Host (Home & rbt-composit)"]
        UI["Dinah / Wisp\nLinux Manager UI"]
        Orch["LinuxRun/1 Orchestrator\n(user/linux/LinuxCompartments.fs)"]
        Pkg["Packages/1 Store\n(RO /nix/store closures)"]
        Comp["rbt-composit\n(Forced SSD title bars)"]
    end

    subgraph CK["Linux Service VM (Immutable, mode=SystemLinux)"]
        Podman["Podman\n(Nix closure fetcher)"]
        Flatpak["Flatpak Runtime\n(per-profile portals)"]
    end

    subgraph VM["Persistent / Ephemeral Linux VM"]
        Guest["Wayland client +\nselected toolchains"]
        HvCow["disk:<id> or\nHvCow volatile overlay"]
    end

    UI -->|"CapRpc LinuxRun/1"| Orch
    Orch -->|"sync_nix_closures"| Podman
    Podman -->|"SHA-256 verified closures"| Pkg
    Orch -->|"launch_flatpak / profiles"| Flatpak
    Orch -->|"ClosureRoMount allowlist\n(virtio-fs)"| Pkg
    Pkg -.->|"RO /nix/store slice"| Guest
    Guest <-->|"VsockWaylandTransport\n(12B RWL1 framing)"| Comp
    Flatpak <-->|"VsockWaylandTransport\n(12B RWL1 framing)"| Comp
    Orch --> HvCow
```

---

## 2. Why No Qubes TemplateVMs or `bind-dirs`

Qubes OS splits every VM into a mutable root filesystem copied from a heavy TemplateVM plus an ad-hoc `bind-dirs` overlay list to rescue state across template updates. That creates three persistent friction points:

1. **Duplicate distro management:** Users end up cloning and patching multiple multi-gigabyte Fedora/Debian templates just to install one extra compiler or browser.
2. **Fragile persistence hacks:** `bind-dirs` requires per-app manual path lists so config files survive reboot, frequently breaking silently on package upgrades.
3. **All-or-nothing updates:** Mutating a TemplateVM propagates state to every derived AppVM at once.

`rbt-os` replaces both mechanisms with two clean, capability-scoped primitives:

- **Flatpak inside the Linux service VM (`SystemLinux` mode)** for everyday desktop apps (`org.mozilla.firefox`, `org.libreoffice.LibreOffice`, `org.gimp.GIMP`, `org.videolan.VLC`, `org.gnome.TextEditor`) — **no compartment label, template clone, or VM setup required.** Users just click Launch, create named profiles, grant scoped portal directories, or reset a profile in one click.
- **Content-addressed host-side `/nix/store` (`Packages/1`)** for developer toolchains and optional compartment apps — zero template duplication, deterministic SHA-256 closures, and per-compartment `ClosureRoMount` allowlists.

---

## 3. Host-Side `Packages/1` Read-Only `/nix/store`

The curated Nix toolchain catalog (`core-cli`, `gcc-clang`, `rust`, `python`, `node`, `go`, `firefox`, `libreoffice`) defines:

- Deterministic, pure-F# FIPS 180-4 SHA-256 **closure hashes** over canonical metadata (`nix-closure-v1`, id, version, sorted unique store paths).
- Explicit **cache states**: `Cached`, `PendingPodmanFetch`, `Fetching`.
- **Fetch flow (`sync_nix_closures`):** Only the running immutable Linux service VM's Podman service fetches missing closures (`PendingPodmanFetch -> Fetching -> Cached`). Guests never hold ambient store-write authority; `grant_vfs` explicitly rejects read-write mounts under `/nix/store/`.
- **`ClosureRoMount` allowlist (`buildClosureAllowlist`):** Given `(shareNix: bool) (selected: string[])`, returns the sorted, deduplicated list of validated `/nix/store/...` paths to expose over Track 2's `virtio-fs` backend. Unknown or malformed toolchain IDs are ignored and never inject paths. When `shareNix = false`, the allowlist is empty (`[||]`).

---

## 4. Wayland in `rbt-composit` (Forced SSD + `RWL1` Framing)

All three VM kinds use the same Wayland listener on port 5000. A guest's
surface ID is meaningful only within its VM and connection. Home binds the
VM label and accent to each new window independently of the guest title.
Closing a connection retires only its windows and discards stale input.

For X11 applications, [include Xwayland and xwayland-satellite in the guest](../user/linux-guest/README.md)
and enable `opt/fsc/hv/x11=1`. Satellite manages X11 windows inside that VM.
The host receives Wayland toplevels, including viewport crop and scale requests,
over the same channel. Do not share an X server between VMs.

Every graphical window emitted by `SystemLinux`, `Persistent`, or `Ephemeral` guests crosses `VsockWaylandTransport` into `rbt-composit`:

- **12-byte `RWL1` wire framing:** Wayland stream bytes and buffer metadata travel over `virtio-vsock` framed with the fixed 12-byte `RWL1` header rather than exposing raw Unix sockets, X11, or shared host memory directly.
- **Enforced Server-Side Decorations (`ForceSsd = true`):** `Persistent` and `Ephemeral` compartments **must** carry `Marking = { Label; AccentRgb; ForceSsd = true }`. `rbt-composit` renders the compartment badge and accent color directly in the trusted title bar.
  - Guests cannot request client-side decorations (CSD) to spoof another compartment or the host shell.
  - `LinuxCompartments.setMarking` rejects `forceSsd = false`, and `enforceMarking` re-asserts `ForceSsd = true` on creation and startup across all three modes.

---

## 5. Linux Service VM Hardening (Podman + Flatpak Only)

The Linux service VM (`SystemLinux` mode in code) is intentionally minimal and locked down:

- **Immutable root:** `DiskRef = "system-linux:immutable"`, `NetPolicy = Off` by default, `ForceSsd = true`.
- **Allowlisted actions only:** `podman_pull`, `podman_fetch_closure`, `flatpak_run`, `flatpak_install`, `flatpak_update`, `sync_nix_closures`, `list_flatpaks`, `list_toolchains`.
- **Rejected mutations:** RPC verbs `shell`, `exec`, `exec_shell`, `apt`, `dnf`, `apk`, `pacman`, `pkg_install`, `nix_env_install`, and `arbitrary_pkg` fail immediately with `"System Linux allows Podman and Flatpak only"`.
- **Protected lifecycle:** Normal compartment RPCs cannot `stop`, `rollback`, `delete`, re-create, re-label, re-network, or attach arbitrary `VfsScope` mounts to `system-linux`.
- **Strict input validation:** Names, labels, VFS paths, `/nix/store/` paths, net allowlist endpoints, toolchain IDs, profile IDs, and reverse-DNS Flatpak App IDs (`^[a-zA-Z][a-zA-Z0-9_-]*(\.[a-zA-Z0-9_-]+){2,}$`) reject leading `-` flags, shell metacharacters, `..`/`.` traversal, control characters `< 0x20`, and DEL / non-ASCII `>= 0x7F`.

---

## 6. Dinah / Wisp Linux Manager UI & `LinuxRun/1` RPC Contract

The Dinah/Wisp Linux Manager connects over `CapRpc` (`"LinuxRun/1"`, created by `LinuxCompartments.createService store allowMutate`) with zero ambient authority (read-only callers get `list`, `list_toolchains`, `list_flatpaks` and receive `CapRpc.denied` on mutating calls).

All **18** `LinuxRun/1` commands (tab-delimited arguments so display labels may include spaces; space-delimited fallback for simple single-arg commands):

| ID | Command | Arguments | Summary |
|---:|---|---|---|
| 2 | `list` | *(empty)* | List `SystemLinux`, `Persistent`, and `Ephemeral` compartments |
| 3 | `create_persistent` | `id`, `name`, `label`, `accentRgb`, `[shareNix]`, `[toolchains]` | Create durable VM compartment (`ForceSsd = true`) |
| 4 | `create_ephemeral` | `id`, `name`, `label`, `accentRgb`, `[shareNix]`, `[toolchains]` | Create disposable `HvCow` VM compartment (`ForceSsd = true`) |
| 5 | `start` | `id` | Start compartment and refresh `ClosureAllowlist` |
| 6 | `stop` | `id` | Stop VM (`Ephemeral` auto-wipes overlay and revokes grants) |
| 7 | `rollback` | `id` | Advance overlay generation (`Ephemeral` wipes grants) |
| 8 | `delete` | `id` | Delete stopped non-`SystemLinux` compartment |
| 9 | `set_toolchains` | `id`, `shareNix`, `[toolchains]` | Update selected curated toolchains and `ClosureAllowlist` |
| 10 | `set_net` | `id`, `off \| full \| allowlist:a,b` | Update egress policy |
| 11 | `set_marking` | `id`, `label`, `accentRgb`, `forceSsd` | Update badge/color (`forceSsd = false` rejected) |
| 12 | `grant_vfs` | `id`, `tag`, `path`, `ro \| rw` | Grant scoped `VfsScope` path (rejects RW `/nix/store`) |
| 13 | `revoke_vfs` | `id`, `tag` | Revoke `VfsScope` tag immediately |
| 14 | `list_toolchains` | *(empty)* | List curated Nix toolchains, cache state, and SHA-256 hash |
| 15 | `list_flatpaks` | *(empty)* | List Flatpak apps and per-profile launch/grant counts |
| 16 | `launch_flatpak` | `appId`, `[profileId]` | Launch Flatpak app inside `SystemLinux` (no compartment setup) |
| 17 | `new_flatpak_profile` | `appId`, `profileId`, `displayName` | Create isolated profile for a Flatpak app |
| 18 | `reset_flatpak_profile` | `appId`, `profileId` | Reset profile grants and launch counters |
| 19 | `sync_nix_closures` | `[all \| csv]` | Fetch pending closures via `SystemLinux` Podman service |

### UI Layout (Three Clean Tabs)

1. **Apps (Flatpak):** Everyday grid of Flatpak apps with **Launch**, **New Profile**, **Reset Profile**, and portal folder grants — no VM terminology or labels required.
2. **Compartments:** List of `Persistent` and `Ephemeral` VMs showing color badge, `SSD` lock indicator, disk/overlay generation, net policy pill, VFS grants, and **Start / Stop / Rollback / Delete** buttons (`SystemLinux` appears as a pinned read-only system status card).
3. **Toolchains (Nix):** Curated 8-item checklist showing cache badges (`Cached`, `Pending Fetch`, `Fetching`), closure size, SHA-256 prefix, and a single **Sync via Service VM** button triggering `sync_nix_closures`.

---

## 7. Next Integration Step (Wave 2/3 — Not Applied Here)

- Insert `user/linux/LinuxCompartments.fs` into `os/files.txt` after `os/containers_svc.fs` (once `CapRpc` and Track 1/2 `virtio-vsock` + `virtio-fs` backends merge).
- Wire `LinuxCompartments.buildClosureAllowlist` directly to Track 2's `ClosureRoMount` `virtio-fs` mount builder.
- Wire `LinuxCompartments.createService` into Home's `Environment/1` for the Dinah/Wisp Linux Manager UI.
