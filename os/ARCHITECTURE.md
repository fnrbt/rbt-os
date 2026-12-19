# OS service blocks and authority

**No ambient authority.** A process can use only resources explicitly wired into it at construction or subsequently delegated to it in a message. This is a design requirement, not a claim that all existing kernel-mode code is isolated. Separate GC heaps and typed handles alone cannot confine code with unrestricted memory or hardware access.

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
