# Developer Environment, 3-Tier CoW Storage, and Toolchains

Architecture of RBT-OS's developer platform: a **3-tier copy-on-write (CoW) storage capability stack** bound to `Launch.Root` lifetimes, a **2-stage supply-chain-safe toolchain pipeline**, three toolchain adaptation tiers (from native `rbt_c` builds to Podman/Nix Linux compartments), and **shell-free native coding agents**.

> **Architectural context:** Developer toolchains, caches, build scripts, and coding agents follow the exact same deep-OS capability rules as drivers and apps — zero ambient filesystem, zero ambient network during builds, and zero unmanaged scratch clutter. See [Pushing the Capability Model Deep into the OS](trusted-code-and-loading.md#6-pushing-the-capability-model-deep-into-the-os-itself) and [packages-and-toolchains.md](packages-and-toolchains.md).

---

## 1. Three-Tier CoW Storage Capabilities + `Launch.Root` Lifetimes

Traditional developer machines collapse immutable toolchains, downloaded dependencies, human source code, and gigabytes of build scratch (`node_modules/`, `target/`, `bin/`, `obj/`) into one mutable home directory — breaking deduplication, snapshots, security, and cleanup.

`rbt-os` (`DevStorage.fs`, 100% pure F#, zero C/BCL, freestanding `rbtc --kernel` clean) splits developer storage into **three disjoint capability tiers** tied directly to `Launch.Root` lifetimes:

| Tier | Capability Role | Mutability & Scope | What Lives Here | Reclamation / Lifecycle |
| --- | --- | --- | --- | --- |
| **Tier 1: `PackageRead` (Immutable CoW CAS)** | Role `16` (`PackageRead`) | Immutable, read-only per-closure grants; FIPS 180-4 SHA-256 chunked (`4 KiB`) + tree DAG | Versioned immutable toolchains (`rbtc`, `dotnet`, `rust`, `go`, `node`, `python` — replacing `rustup`/`nvm`/`pyenv`/`mise`), lockfile dependency caches, OCI layers, `/nix/store` objects, zero-copy shared `.text` `SharedBuffer`s | **Race-free root-based mark-and-sweep CAS GC** over 4 live root sets (below) |
| **Tier 2: `Workspace` (Snapshottable CoW Volume)** | Role `4` (`Vfs/1`) | Persistent per-project CoW volume | **Human source files and lockfiles only** — rejects build/cache pollution (`node_modules/`, `target/`, `bin/`, `obj/`) via `WorkspacePollutionRejected` | Atomic **`O(1)` CoW snapshots**, structural diffs, and instant **`O(1)` rollback** for humans and coding agents |
| **Tier 3: `BuildArena` (Ephemeral Scratch)** | Role `17` (`BuildArena`) | Quota-bounded CoW scratch tree bound via `Launch.schedule` to a build/compartment `Launch.Root` | Intermediate artifacts (`target/`, `obj/`, `node_modules/`, compiler caches, native build intermediates) | **`O(1)` bulk slab reclamation** when `Launch.Root` ends (`ReclaimOps = 1`, `FileUnlinksPerformed = 0`, zero CAS pollution); explicit `promoteToCas` promotes verified final outputs to Tier 1 |

### Race-Free Root-Based CAS Garbage Collection
Tier 1 CAS reclamation (`casRunGc`) never races with active builds or live processes because every reachable object is anchored in four explicit root sets:
1. **Pinned `OsGenerations`** (active, previous, and trial OS/driver closures)
2. **Installed `AppStore` profiles** (native `.rbo` apps, WinGet `RPK1` bundles, Linux compartments)
3. **Active `Workspace` lockfile closures** (pinned dependencies for checked-out projects)
4. **Live `Launch.Root` / `SharedBuffer` leases** (running compilers, dev shells, and build compartments)

When a build compartment exits, its `Launch.Root` lease drops: any unpinned ephemeral closures become eligible for CAS GC, while outputs explicitly promoted via `promoteToCas` (for example into an `AppStoreProfileRoot`) survive intact.

---

## 2. Two-Stage Supply-Chain-Safe Toolchain Model

Package managers frequently mix network fetches with arbitrary code execution (`build.rs`, `postinstall`, MSBuild targets, `setup.py`). `ToolchainAdapters.fs` enforces a strict capability split between **fetching** and **building**:

```text
  Stage A: Network-ONLY Fetcher (0 code execution)
    • Holds capability-scoped Net/1 (NetFetchCap with explicit NetAllow host allowlist)
    • Parses real lockfiles (packages.lock.json, Cargo.lock, flake.lock, OCI manifests)
    • Verifies cryptographic digests (SHA-512 Base64 / SHA-256 hex / sha256-<b64>)
      BEFORE unpacking or committing a single byte into Tier 1 CoW CAS
    • Emits an attenuated, read-only PackageRead (role 16) closure
                          │
                          ▼
  Stage B: Network-FREE Build Compartment (NetDeny)
    • Receives ONLY:
        1. Persistent Workspace (Vfs/1, source + lockfiles)
        2. Read-only PackageRead (role 16) lockfile + toolchain closure
        3. Quota-bounded ephemeral BuildArena (role 17, bound to Launch.Root)
        4. NetPolicy = NetDeny (zero outbound/inbound sockets)
    • Runs compilers, proc-macros, MSBuild, or native build scripts safely offline
    • Explicit promoteToCas seals verified build outputs into Tier 1 CAS
    • On exit, Launch.Root reclaims the entire BuildArena in O(1)
```

Because Stage A executes zero untrusted build code and Stage B holds zero network capability (`NetDeny`), a compromised build hook cannot exfiltrate source/secrets or silently pull unpinned network code, and a compromised build cannot pollute the immutable CAS or leave persistent state behind after `Launch.Root` teardown.

---

## 3. Toolchain Adaptation Tiers

RBT-OS meets each language ecosystem where it is instead of forcing every build system into a single compatibility hack:

| Tier | Ecosystems | Execution & Storage Pattern |
| --- | --- | --- |
| **Tier 1 — Native CAS + `BuildArena` + `rbt_c`** | **F# (`rbtc`), Go, `.NET`, Rust, BEAM (Erlang/Elixir), JVM** | Immutable versioned toolchains and lockfile dependencies live in Tier 1 `PackageRead` CAS (zero-copy shared `.text`); compilation runs inside a Stage B network-free `rbt_c` ring-3 process writing scratch outputs strictly into its `BuildArena`. |
| **Tier 2 — Modern Lockfiles in CAS + Network-Free `BuildArena`** | **JS/TS (`pnpm`, Bun, Deno), Python (`uv` + wheels)** | Stage A verifies lockfile wheels/tarballs into Tier 1 CAS; Stage B mounts the immutable closure read-only alongside a network-free `BuildArena` so any `postinstall` or native addon compilation stays bounded, offline, and O(1)-reclaimable. |
| **Tier 3 — Podman Linux / Nix Compartment over CoW CAS + `virtio-fs`** | **`autotools`, `cmake`, `meson`, OCaml `opam`, `node-gyp`, Python `sdist`/ML, Nix `stdenv`** | `composeDevCompartment` composes **OCI/Podman base layers** + **attenuated `/nix/store` closures** over `virtio-fs` + persistent `Workspace` + `Launch.Root`-bound `BuildArena` + explicit `NetPolicy` (`NetDeny` for builds, allowlisted `NetAllow` for interactive dev). Developers can run `nix shell` seamlessly inside Podman compartments backed by the exact same deduplicated Tier 1 CAS, then promote clean verified binaries into CAS via `promoteToCas`. |

---

## 4. Native RBT-OS Coding Agents (No POSIX Shell Needed)

Conventional coding agents shell out to an ambient `bash` with full access to `~/.ssh`, `~/.config`, and the internet. On RBT-OS, native coding agents operate directly through **typed capabilities** — requiring **no POSIX shell at all**:

- **Typed `Vfs/1` workspace grant:** read, structured search, and edit source files strictly inside the project's Tier 2 `Workspace` volume (never touching host credentials, unrelated repos, or OS state).
- **Atomic CoW checkpoints & rollback:** every agent turn or speculative refactor can take an instant `O(1)` CoW snapshot of `Workspace`, inspect structural diffs, and roll back atomically on test failure — without `git stash` hacks or stale build artifacts polluting the tree.
- **Structured build & test grants:** agents invoke Stage B compilers and test runners via explicit capability endpoints with isolated `BuildArena`s (`NetDeny`), receiving structured diagnostics and exit status rather than raw shell pipelines.
- **Opt-in POSIX compartment only when required:** if a legacy repository genuinely requires POSIX build scripts (`configure`, `Makefile`, `opam`, `nix`), the user/launcher grants an explicit Tier 3 Podman Linux compartment backed by the same `Workspace`, attenuated CAS closure, and ephemeral `BuildArena`.

---

## 5. Self-Hosting RBT-OS Development (OS-in-a-Window to Atomic Reboot)

All of the primitives above — 3-tier CoW storage, Pure-PIC zero-copy `.text`, signed `OsGeneration` driver closures, parent->child `PackageRead` (role 16) attenuation, `Launch.Root` cascade teardown, and A/B trial boot — compose into a **4-step self-hosting OS development loop** that requires no external Linux host or dual-boot recovery USB:

```text
  [1] Edit in CoW Workspace  ──►  [2] Build Candidate OsGeneration (CAS + BuildArena)
                                               │
                                               ▼
  [4] Atomic switchGeneration ◄──  [3] Launch OS-in-a-Window (child Launch.Root)
      & Reboot (1-step rollback)       • Panic? Close window -> O(1) reap, crash log
```

1. **Edit RBT-OS in its own clean CoW `Workspace`:** develop kernel, driver, or userspace changes inside a persistent Tier 2 `Workspace` using the native editor or a shell-free coding agent, taking an instant `O(1)` CoW snapshot before large refactors.
2. **Build a candidate `OsGeneration` offline (`CAS` + `BuildArena`):** invoke the pinned `rbtc` toolchain from Tier 1 immutable CoW CAS inside a Stage B network-free `BuildArena` to produce a lean candidate `BOOTX64.EFI`, userspace packages, and signed `RPK1` driver closure. Promote the verified signed `OsGeneration` into Tier 1 CoW CAS via `promoteToCas` and drop the `BuildArena` in `O(1)`.
3. **Launch the candidate `OsGeneration` as an OS-in-a-Window (`hv_native` / `startGeneration` / recursive `DesktopHome`):** run the candidate directly inside a window under a child `Launch.Root`:
   - Userspace-only changes run directly inside a nested recursive `DesktopHome` / `UserProcess` lane; kernel changes boot inside a native RBT guest VM (`hv_native` / `startGeneration`).
   - The parent OS injects an attenuated **`PackageRead` (role 16)** driver/package scope so unchanged immutable `.text` pages are shared zero-copy from Tier 1 CAS.
   - Test live side-by-side with your running desktop. If the candidate kernel or driver panics, simply close the window: `Launch.Root` deterministically reaps the child VM/process tree and its leases, captures the serial/crash log, and leaves both the running host OS and the installed boot generation completely untouched.
4. **Atomic promote & reboot (`switchGeneration` / `rollbackGeneration`):** once the candidate is green inside the window, atomically promote it to the inactive A/B boot slot (`switchGeneration`) and reboot onto bare metal. The boot selector treats the new generation as a trial until the desktop confirms health, preserving deterministic **1-step offline rollback (`rollbackGeneration`)** to the previous known-good generation.

---

## 6. Coding Agent Quick-Reference

Copy-pasteable onboarding card for LLM coding agents operating on RBT-OS:

```markdown
# RBT-OS Coding Agent Rules
1. Workspace = clean CoW source + lockfiles only (`Vfs/1`); take an O(1) CoW snapshot before large edits and never write `node_modules/`/`target/`/`obj/` into `Workspace`.
2. Toolchains & dependencies live in immutable CoW CAS (`PackageRead`, role 16); build outputs & scratch go in your ephemeral `BuildArena` (role 17, O(1)-reclaimed when `Launch.Root` ends).
3. Edit files via structured `Vfs/1` tools (zero ambient POSIX shell); script capability calls & automation in **Dinah**:
   - Scoped capability call (lexical release):
     `using(env.resolve("packages"), pkgs -> pkgs.count())`
   - Pipelined capability query (single batch):
     `var n = pipe(env).resolve("packages").count().wait()`
   - Headless demo / UI automation:
     `demo-launch "dinah-repl"; demo-wait 350; demo-revoke "dinah-repl"`
4. Use the jailed Podman Linux compartment **only** when a repo requires POSIX build scripts (`make`/`cmake`/`meson`/`opam`/`nix`).
5. For architecture, protocols, and status details, read `docs/INDEX.md`.
```

---

## 7. Verification Status

| Component | Status | Evidence |
| --- | --- | --- |
| **3-Tier CoW Storage (`DevStorage.fs`: CAS + `Workspace` + `BuildArena` + `Launch.Root` GC)** | **Built & verified (staging)** | `dev-storage-caps`: 100% pure F# (zero C, zero BCL), freestanding `rbtc --kernel` clean; verifies chunked SHA-256 deduplication, 4-root race-free CAS GC, `Workspace` pollution rejection + `O(1)` snapshot/rollback, and `O(1)` `BuildArena` bulk slab reclamation (`ReclaimOps = 1`, `FileUnlinksPerformed = 0`). |
| **2-Stage Lockfile Adapters & `composeDevCompartment` (`ToolchainAdapters.fs`)** | **Built & verified (staging)** | Verifies Stage A `NetAllow` digest-checked ingestion (`packages.lock.json`, `Cargo.lock`, `flake.lock`, OCI manifests), Stage B `NetDeny` isolation, Podman OCI + `/nix/store` `virtio-fs` composition, and `promoteToCas` preservation across compartment exit + CAS GC. |
| **Self-hosting building blocks (Pure-PIC `.rbo`, signed `OsGeneration` drivers, recursive `DesktopHome`, A/B trial boot & offline rollback)** | **Built & verified** | Pure-PIC v4 `.rbo` (54/54 PASS), `RPK1`/`OsGeneration` + parent->child `PackageRead` role 16 driver injection (81/81 PASS), nested `DesktopHome`, and installed A/B slot trial boot + offline rollback (`test_installed_boot.py`). |
| **End-to-end OS-in-a-Window (`hv_native` / `startGeneration`) + `switchGeneration`/`rollbackGeneration` self-hosting wiring** | **Next / In progress** | Connecting `DevStorage.fs` / `ToolchainAdapters.fs` into Desktop Home's `Development` workflow and wiring native RBT guest boot (`hv_native`) directly to candidate `OsGeneration` closures in Tier 1 CAS. |
