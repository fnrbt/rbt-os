# OS service blocks and authority

**No ambient authority.** A process can use only resources explicitly wired into it at construction or subsequently delegated to it in a message. This is a design requirement, not a claim that all existing kernel-mode code is isolated. Separate GC heaps and typed handles alone cannot confine code with unrestricted memory or hardware access.

## Core Process, Heap & Off-Heap Memory Model

RBT-OS is architected as a **dynamic graph/pipeline of Ring-0 F# processes** designed so kernel services and drivers are written in **idiomatic F# (with DUs, records, and pattern matching) with ZERO manual memory-freeing paths and ZERO error/bail paths tracking allocations to free**:

- **Tiny private Cheney two-space copying heaps per process**: Every driver and service runs in its own small managed F# heap. On MMU systems, `rtHeapTrim` unmaps/decommits the idle semispace after GC so the empty half consumes **no physical RAM** (`~1×` active heap, not `2×`). On no-MMU systems, **all heaps share one single global empty free half** (`(K + 1) × H`, `~1×` live heap memory instead of `2×`, via `Context.HeapBase` + `GcAcquireToSpaceHook`/`GcReleaseFromSpaceHook` + `os/staggered_heap.fs`), keeping kernel/driver code virtually identical across MMU and no-MMU targets.
- **Align process boundaries with data lifetimes**: Structure pipelines so each process collects at work-unit boundaries where the live set is minimal (mostly garbage), making simple `O(live)` Cheney copying fast without generational GC or write barriers — and let ephemeral/per-device processes simply exit on disconnect/completion (`O(1)` teardown).
- **Keep ALL bulk data (`> a few KiB`) strictly off-heap**: Never store framebuffers, wallpapers, packet payloads, firmware blobs, disk blocks, or DMA buffers as managed heap arrays. All off-heap buffers are **automatically reference-counted** and wrapped in managed handles whose **heap cleaner** automatically releases the underlying off-heap reference when the handle dies or the process exits.
- **Idiomatic F# drivers — NO manual free/bail paths**: Because managed objects are collected by the per-process Cheney GC and off-heap buffers are released by heap cleaners, drivers and kernel services must NOT hand-manage manual `free`/`release` cleanup chains on error/bail paths.
- **Scope of `[<NoAlloc>]`**: Reserve `[<NoAlloc>]` strictly for **ISRs, hardware trap/entry stubs, and the low-level scheduler/GC runtime internals** — do **NOT** force hardware driver processes (`xhci`, `bt_usb`, NIC/storage/audio/display drivers) to be `[<NoAlloc>]`.

## Source boundaries

`os/` owns kernel mechanisms, runtime and boot composition. The `os/files*.txt` lists describe whole images: they also select hardware implementations from `drivers/`, providers from `services/`, shared code from `lib/`, applications and policy from `user/`, and diagnostics from `harness/probes/`. Many of these still run as trusted code in the same image. A directory is not an isolation boundary.

For example, Home chooses a profile and delegates bounded blocks. Notes links the database into its own package and defines the schema there. Neither the kernel nor the profile host parses application records. The database depends on a client device, not on the partition scanner, lease allocator or JFS.

## Separately compiled actors

`tools/build/b` compiles each selected actor with its protocol and `lib/actor/Entry.fs`, without the kernel prelude. `osimg` links its private runtime and function table into the same EFI. Changing only the actor rebuilds that unit and relinks. `Actor.create ()` runs once per instance on a separate heap. Its closure stays in that heap. A missing actor is a failed bind, not a request for a kernel implementation.

* ACPI buttons (1): the worker owns the ACPI and input SPSC endpoints, takes and releases ACPI buffers, keeps paths locally and validates the actor’s scalar actions before using its grants.
* Compositor (2): each desktop owns its scene, focus, workspaces, placement, surface generations, occlusion and hosted frame pacing. The packaged shell uses the same versioned scene protocol. Hit tests and paint plans refer to local surface slots, never addresses. The graphics host validates the client lane and surface kind independently of token validity, retains the buffer grants and delivers events. Drawing targets are either scanout or an ordinary parent surface. A child can provide the same surface protocol to another child without forwarding capture, connector or GPU access.

Each desktop is one lifetime and one heap. Seat, delivery and drawing are internal compositor modules, not services that can be independently granted or restarted. The seat consumes wired device streams or parent-window events. Delivery orders control events and tracks receipts; removing a surface retires its pending events and projection together. Scene selection and drawing share geometry and damage, so the host never resubmits a stack for drawing. It checks slot membership and image bounds before executing commands and binds events to the owning client’s SPSC lane.

* Native window (3): an F# app gets configuration, local input and repaint opportunities. The app compiles with the Window and Canvas libraries, not the kernel prelude. Its adapter owns the two backing grants and the connection.
* Virtio GPU (4): device command construction, mode negotiation and presentation policy. The host validates device requests and retains the queue, DMA mappings and IRQs.
* PS/2 (5) and USB boot HID (6): separate device state machines. Their hosts own the controller ports and publish input to the wired seat.
* Touchpad (7): HID scan assembly, ELAN decoding and gesture recognition. The host forwards events to its assigned input links.
* Intel display (8): mode ranking, link training decisions and PLL selection. Register access stays with the hardware host.
* AMD display (9): Navi 22 aperture and discovery validation. The actor gets device facts, not a mapping of VRAM.
* NVMe (10): controller and namespace admission. The host owns queue memory, DMA and namespace publication.
* Virtio network (11): transport negotiation and device lifecycle. Packet data stays on the host’s data path.
* HDA (12): analog pin and playback/capture route selection. The host checks routes against the codec before programming it.
* Embedded controller (13): interrupt ownership, deferred queries and operation-region access plans. A blocked query never blocks a reverse AML access.

The launcher assigns the server side of each graphics connection its authority. A Window can have **one live top-level**, even if the client sends legacy requests. A WindowFactory can multiplex windows and owner-relative popups within the queue budget. Closing a window permits recreation with a new generation. Window clients get neither rendering nor scanout by implication. A hosted compositor uses its own Window for output and input and can serve its children without a factory from the parent. The root compositor alone gets physical output and input. Capture is independently wired.

Render accepts drawing commands and optional texture uploads. A single-use fence returns a completed BGRA image, not a device handle. VirGL reads back into private pages; only after detaching them from the device can the provider share those pages with a client. Each render connection supports one pending submission and two outstanding images. Presentation takes its own reference, so the application can release the image and close Render without invalidating a window’s contents. This is not direct device scanout.

These are separate compiler invocations and heaps, not separate schedulable processes. The host calls each instance synchronously with scalar words. Clients still communicate across processes with SPSC records and reference-counted buffers. The compositor actor schedules work; the host waits on endpoints and executes checked actions. Pixel and endpoint primitives and most hardware drivers still compile with the kernel. This separates trusted source and symbols; it does not sandbox arbitrary native code or a source file defining its own compiler intrinsics.

## Shared F# contracts

The kernel and separately compiled actors share `lib/protocols/Rbt.Contracts.fsproj`. Add ordinary value definitions as `Compile` items and annotated `Name.protocol.fs` files as `Protocol` items. Keep IPC adapters, hardware access and implementations outside the project. Build it directly with `dotnet build lib/protocols/Rbt.Contracts.fsproj`, or reference it from a .NET project. Native builds compile the same ordered sources into each isolated unit. Generated code stays in build directories.

A `[<Protocol>]` union generates `Name.<Type>Codec.encode` and `tryDecode` in the module containing the type. A `[<Capability>]` interface generates `client` and `dispatch`. Unit-returning methods send one way; mark non-unit methods `[<RequestReply>]` to wait for a reply. Use messages instead for asynchronous work. A rejected dispatch has not consumed its attachments: call `WireIpc.discard`. On delivery the recipient owns the received reference or channel. A buffer sender keeps its original reference; a successfully introduced channel leaves the sender.

Use positive `[<WireId(n)>]` values for stable case or method IDs; otherwise declaration order assigns them from one. Both ends must agree on the whole contract fingerprint, not just the operation number.

Records carry up to 64 bytes including a 12-byte header. Use immutable records, booleans, fixed-width integers and at most one `SharedBuffer` or `Channel<'T>` attachment. Channels reserve two additional words. Unsupported types fail generation. `scripts/Counter.protocol.fs` shows both contracts; `scripts/test_protocolgen.sh` runs without a guest.

## Wiring

A block owns private state, consumes explicit dependencies and provides services through endpoints. Describe each port by its protocol, direction, allowed operations, resource bounds, ownership and disconnect behavior. The same block can be instantiated twice with unrelated wiring. A missing port means the feature is unavailable, not permission to find another provider.

The small kernel establishes the initial graph and may retain the few top-level references needed to start it. Scheduling, protection and resource bookkeeping are kernel mechanisms, not a service directory. Hardware discovery belongs to a block given the relevant bus or discovery authority. Policy, device tables and service state belong to their owning instances, not mutable globals. No global lookup by name, implicit default device, process-wide copy of a service registry or privileged test shortcut. Constants and protocol definitions convey no authority.

A provider can multiplex clients, proxy a request or implement the protocol itself. Keep the client contract independent of the topology. For example, a block client can use a dedicated disk, partition, cache or copy-on-write overlay without learning a device number or gaining access to the parent volume. Advertise differences such as read-only access and flush guarantees explicitly. Isolate per-client queues, accounting, backpressure and cancellation; never let a client select another client's channel by supplying its ID.

## Delegation and lifetime

- A name, PID, serial, slot, address or generation is not permission. Generation protects against stale reuse. Authorization requires a grant bound to the holder or a protected endpoint that the recipient cannot forge. Validate at the boundary that performs the operation, not just in a client wrapper.
- Transfer or delegate only rights the sender holds and may pass on. Narrow operations, ranges, lifetime and quota as needed. Bind responses and events to the requesting connection or an explicitly transferred reply endpoint. Never trust a caller-supplied identity or reply-ring number as authority.
- Processes communicate by messages, not callbacks, shared mutable heap objects or addresses. Use small private GC heaps and out-of-heap, reference-counted bulk buffers. Pass grants to bounded regions with explicit read/write rights. A refcount tracks lifetime, not authorization. Define who retains ownership if enqueue fails, a request is cancelled or a peer exits.
- Keep kernel pointers, host physical addresses, device DMA addresses, guest physical addresses and guest IOVAs distinct. Use measured offsets and lengths. Translate only through the relevant mapping authority. Guest-provided addresses are data to validate, never grants to host RAM.
- On revocation or death, reject new work, settle or cancel outstanding operations, quiesce DMA and retire workers before recycling storage or channels. A timeout is not proof of retirement. Quarantine resources still in use. Reusing a PID or handle slot must not restore old rights.

## Example: a managed guest

A manager is an ordinary block, not a privileged singleton. Its client sees only delegated VMs. A management port for one guest need not grant creation, enumeration, or control of any other guest. Management messages are not on the I/O path.

A VMM receives a memory budget, CPU execution authority, boot image and selected service endpoints. The composer or a scoped storage provider resolves boot labels; the VMM cannot scan host partitions. A virtual disk backend receives only its block endpoint and a checked guest DMA view, not the address-space root, the whole disk inventory or the manager's control port. A headless guest receives no graphics or input connection. Virtual PCI enumeration describes the guest's configured devices, not the host bus.

## User components and compatibility

An image is not an instance. A composer may lend the same immutable executable pages to multiple instances. Each instance gets private writable data, a stack and bindings. Its local slot numbers have no meaning in another instance. Code may know the entire protocol and every slot number without gaining a single right. Sharing code is not sharing an address space; arbitrary native libraries in one address space must trust one another.

An adapter takes image bytes and explicit bindings. A symbol name identifies an import **within that binding set**, not a service to search for. An adapter must not consult a system loader, filesystem, type registry or process-wide fallback. A compatibility environment that needs path search or assembly identity can be supplied a resolver as an ordinary dependency. Its namespace belongs to that instance.

The x86-64 experiment accepts freestanding ELF shared objects and fixed-base PE DLLs with one `run` export and one `emit` import. These are build-time adapters, not general Linux or Windows runtimes. The local call to `emit` crosses into a message transport; the guest sees no kernel handle. A send snapshots a checked word from a private 12-byte record (local slot, four-byte payload length, nonnegative value). No guest address is accepted. This interface does not grant shared writable buffers or imply that arbitrary zero-copy payloads are safe.

Rebuild with `bash user/components/build.sh`. Use `bash user/components/build.sh --check` to exercise both format readers and compare the embedded images. Run `tools/build/b run bash scripts/test_components.sh` for independent ring-3 instances, missing grants, malformed records, write/execute protection and recovery. The test requires NX and uses the opt-in `opt/fsc/components` boot setting.

## Change rule

When changing a component, trace its inputs through helpers, startup, failure and restart. Replace implicit access along the affected path, migrate callers and remove the old lookup. Moving a global into a wrapper or passing a universal context object does not fix the dependency. Record remaining unrelated violations separately; do not make them a precedent.

Test the real protocol from the same kind of client used in production. Exercise two independently wired instances, absent and insufficient grants, stale or foreign handles, a denied operation with no side effects, and peer death with work outstanding. Check that the other client continues and that resources are released exactly once. For multiplexers, run the same client against dedicated and shared providers.

## Universal Non-Specialness, Recursive Composition, Authority-Split Contracts, and Pure-PIC v4 `.rbo` Modules

Every subsystem in RBT-OS — the compositor, VMM, Settings app, driver loader, and compatibility environments — obeys **universal non-specialness**:

1. **No privileged singletons or backdoors**: A VMM, Settings app, compositor, or driver loader receives only explicit capabilities (`MemRegionCap`, `MemBudgetCap`, `CompositorCap`, `SurfaceCap`, `PciSlotCap`, `Firmware`, etc.). No component discovers host hardware, scans storage, or acquires ambient rights by name or PID.
2. **Recursive composition**: Any consumer of an `Environment` or capability set can also be wrapped by an interposer that narrows, audits, records, or virtualizes those same contracts (e.g., nested compositors over `CompositorCap`/`SurfaceCap`, recursive Settings environments, out-of-VMM VirtIO 1.2 PCI backends wired through `PciSlotCap`/`ShmWindowCap`).
3. **Authority-split `Rbt.Contracts`**: Contracts in `lib/protocols/Rbt.Contracts.fsproj` separate distinct authorities into minimal, composable interfaces (e.g., `AudioStream` vs. `AudioControl`, `Battery` vs. `Backlight` vs. `PowerPolicy`, `Net` vs. `Vpn`, `InputPrefs`, `Theme`, `Notify`, `Clipboard`, `GrantAudit`, `GenerationControl`, `DeviceWatch`, `Compartment`) with ProtocolGen ABI fingerprinting and enum bounds checks.
4. **On-demand Pure-PIC v4 `.rbo` modules**: Non-boot-critical hardware drivers (`driver-rtw88.rbo`, `driver-usb-nic.rbo`, etc.) and shared GPU/app code (`Rbt.Gpu.rbo`, `Composit.rbo`) compile as immutable Pure-PIC v4 `.rbo` modules mapped once into the shared code region (`PML4[50]`), loaded on demand by the non-special `driver-loader` service only when matching hardware or packages are present, with private per-instance Cheney heaps and zero shared writable state.

