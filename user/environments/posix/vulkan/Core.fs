/// Vulkan 1.0 object model shared by the POSIX Vulkan modules: loader binding,
/// handle identity, child lifetime, and instance/device/queue entry points.
/// Structure offsets follow the Khronos LP64 ABI.
module VulkanCore

open EnvironmentRuntime

// ---------------------------------------------------------------------------
// Shared state. Managed execution is serialized except during native calls;
// `busy` covers the span of a native submission or release.
// ---------------------------------------------------------------------------

let mutable busy : bool = false
/// Sticky: once the render lane is lost, no new device can be created.
let mutable lost : bool = false
/// Private wait storage: a 64-byte line holding the 32-bit futex word, then 32
/// eight-byte clock slots, one per concurrent waiter. Never part of the heap.
let mutable waitBase : int64 = 0L
/// Host-visible heap, which starts directly after the wait storage.
let mutable arena : int64 = 0L
let mutable capacity : int64 = 0L
/// Ticket of the vkQueueSubmit call now executing commands, else zero. Tickets
/// come from `fresh`, so a later submission always has a greater one.
let mutable currentSubmission : int64 = 0L
/// Greatest ticket the application has seen complete through vkWaitForFences.
/// The one queue is ordered, so every earlier submission is complete as well.
let mutable observedSubmission : int64 = 0L

/// The compositor window, held from the device's first present until its end.
let mutable private windowLease : WindowLease option = None
let mutable private lastHandle : int64 = 0L
let mutable private children : int64 = 0L
let mutable private activeInstance : int64 = 0L
let mutable private activePhysical : int64 = 0L
let mutable private activeDevice : int64 = 0L
let mutable private activeQueue : int64 = 0L

// ---------------------------------------------------------------------------
// Guest structure access
// ---------------------------------------------------------------------------

let r (addr: int64) (offset: int) : int =
    ptrRead32 (addr + int64 offset)

let p (addr: int64) (offset: int) : int64 =
    ptrRead64 (addr + int64 offset)

let w (addr: int64) (offset: int) (value: int) : unit =
    ptrWrite32 (addr + int64 offset) value

let wp (addr: int64) (offset: int) (value: int64) : unit =
    ptrWrite64 (addr + int64 offset) value

/// True for a non-null structure with the expected sType and no pNext chain.
let header (addr: int64) (stype: int) : bool =
    addr <> 0L && r addr 0 = stype && p addr 8 = 0L

// ---------------------------------------------------------------------------
// Handles and lifetime
// ---------------------------------------------------------------------------

let fresh () : int64 =
    lastHandle <- lastHandle + 1L
    lastHandle

let own () : unit =
    children <- children + 1L

let drop () : unit =
    if children > 0L then
        children <- children - 1L

let validInstance (inst: int64) : bool =
    inst <> 0L && inst = activeInstance

let physicalValid (pd: int64) : bool =
    pd <> 0L && pd = activePhysical

let validDevice (dev: int64) : bool =
    dev <> 0L && dev = activeDevice

let validQueue (q: int64) : bool =
    q <> 0L && q = activeQueue

/// Takes the window for the active device unless it already holds it. The caller
/// holds busy, which keeps the device alive. False when another owner has it.
let claimWindow () : bool =
    match windowLease with
    | Some _ -> true
    | None ->
        match tryClaimWindow () with
        | Some lease ->
            windowLease <- Some lease
            true
        | None -> false

let private surrenderWindow () : unit =
    match windowLease with
    | Some lease ->
        windowLease <- None
        releaseWindow lease
    | None -> ()

// ---------------------------------------------------------------------------
// Capability
// ---------------------------------------------------------------------------

let private dimensionFits (d: int64) (storage: int64) : bool =
    let bytes : int64 = d * d * 4L
    bytes + 2048L <= scratchCapacity () && bytes <= storage

let private dimensionFor (storage: int64) : int =
    let mutable d : int64 = 4096L
    while d > 0L && not (dimensionFits d storage) do
        d <- d / 2L
    int d

/// Largest power-of-two image edge, at most 4096, that fits both the render
/// scratch window and the arena. Zero when no image fits.
let maxDim () : int =
    dimensionFor capacity

let private hardwareReady () : bool =
    arena <> 0L && renderReady () && maxDim () > 0

/// Private loader entry: installs the exclusive arena once.
/// The first 320 bytes become wait storage; the heap needs at least 64 more.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_env_bind_vulkan")>]
let bindVulkan (arenaAddress: int64) (bytes: int64) : int64 =
    if arena <> 0L || not (renderReady ()) then -3L
    elif arenaAddress <= 0L || (arenaAddress &&& 63L) <> 0L then -3L
    elif bytes < 384L || bytes > 2147483648L then -3L
    elif arenaAddress > 9223372036854775807L - bytes then -3L
    elif not (separateFromScratch arenaAddress bytes) then -3L
    elif dimensionFor (bytes - 320L) = 0 then -3L
    else
        ptrWrite32 arenaAddress 0
        waitBase <- arenaAddress
        arena <- arenaAddress + 320L
        capacity <- bytes - 320L
        0L

// ---------------------------------------------------------------------------
// Validation helpers
// ---------------------------------------------------------------------------

// There are no layers or extensions, so every property list is empty.
let private emptyList (pCount: int64) : int64 =
    if pCount = 0L then -3L
    else
        w pCount 0 0
        0L

// VkInstanceCreateInfo and VkDeviceCreateInfo place these counts identically.
let private checkNames (info: int64) : int64 =
    if r info 32 <> 0 then -6L
    elif r info 48 <> 0 then -7L
    else 0L

let private checkApplication (app: int64) : int64 =
    if app = 0L then 0L
    elif not (header app 0) then -3L
    else
        let version : int = r app 44
        // Bits 12 and up hold variant, major and minor; 1024 is 1.0.
        if version = 0 || (version >>> 12) = 1024 then 0L
        else -9L

// VkPhysicalDeviceFeatures is 55 consecutive VkBool32 values.
let private featuresDisabled (features: int64) : bool =
    let mutable ok : bool = true
    if features <> 0L then
        let mutable i : int = 0
        while ok && i < 55 do
            if r features (i * 4) <> 0 then ok <- false
            i <- i + 1
    ok

// Compares IEEE-754 bits: +0.0 through 1.0 are ordered as integers. Negative
// zero is also accepted; NaN, infinities and other negatives are not.
let private validPriority (bits: int) : bool =
    (bits >= 0 && bits <= 0x3F800000) || (bits &&& 0x7FFFFFFF) = 0

let private validQueueInfo (info: int64) : bool =
    if not (header info 2) then false
    elif r info 16 <> 0 || r info 20 <> 0 || r info 24 <> 1 then false
    else
        let priorities : int64 = p info 32
        priorities <> 0L && validPriority (r priorities 0)

let private checkDeviceInfo (info: int64) : int64 =
    if not (header info 3) || r info 16 <> 0 then -3L
    else
        let names : int64 = checkNames info
        if names <> 0L then names
        elif not (featuresDisabled (p info 64)) then -8L
        elif r info 20 <> 1 || not (validQueueInfo (p info 24)) then -3L
        else 0L

// ---------------------------------------------------------------------------
// Instance
// ---------------------------------------------------------------------------

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkEnumerateInstanceExtensionProperties")>]
let vkEnumerateInstanceExtensionProperties (pLayerName: int64) (pCount: int64) (pProperties: int64) : int64 =
    if pLayerName <> 0L then -6L
    else emptyList pCount

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkEnumerateInstanceLayerProperties")>]
let vkEnumerateInstanceLayerProperties (pCount: int64) (pProperties: int64) : int64 =
    emptyList pCount

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCreateInstance")>]
let vkCreateInstance (pCreateInfo: int64) (pAllocator: int64) (pInstance: int64) : int64 =
    if pInstance = 0L then -3L
    else
        wp pInstance 0 0L
        if pAllocator <> 0L || activeInstance <> 0L then -3L
        elif not (header pCreateInfo 1) || r pCreateInfo 16 <> 0 then -3L
        else
            let names : int64 = checkNames pCreateInfo
            let application : int64 = checkApplication (p pCreateInfo 24)
            if names <> 0L then names
            elif application <> 0L then application
            else
                activeInstance <- fresh ()
                wp pInstance 0 activeInstance
                0L

/// Refused while the instance still has a device.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkDestroyInstance")>]
let vkDestroyInstance (instance: int64) (pAllocator: int64) : int64 =
    if validInstance instance && pAllocator = 0L && activeDevice = 0L then
        activePhysical <- 0L
        activeInstance <- 0L
    0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkEnumeratePhysicalDevices")>]
let vkEnumeratePhysicalDevices (instance: int64) (pCount: int64) (pDevices: int64) : int64 =
    if not (validInstance instance) || pCount = 0L then -3L
    elif not (hardwareReady ()) then
        w pCount 0 0
        0L
    elif pDevices = 0L then
        w pCount 0 1
        0L
    elif r pCount 0 = 0 then
        5L // VK_INCOMPLETE; the count already reads zero.
    else
        if activePhysical = 0L then
            activePhysical <- fresh ()
        wp pDevices 0 activePhysical
        w pCount 0 1
        0L

// ---------------------------------------------------------------------------
// Device and queue
// ---------------------------------------------------------------------------

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkEnumerateDeviceExtensionProperties")>]
let vkEnumerateDeviceExtensionProperties (physicalDevice: int64) (pLayerName: int64) (pCount: int64) (pProperties: int64) : int64 =
    if not (physicalValid physicalDevice) then -3L
    elif pLayerName <> 0L then -6L
    else emptyList pCount

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkEnumerateDeviceLayerProperties")>]
let vkEnumerateDeviceLayerProperties (physicalDevice: int64) (pCount: int64) (pProperties: int64) : int64 =
    if not (physicalValid physicalDevice) then -3L
    else emptyList pCount

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCreateDevice")>]
let vkCreateDevice (physicalDevice: int64) (pCreateInfo: int64) (pAllocator: int64) (pDevice: int64) : int64 =
    if pDevice = 0L then -3L
    else
        wp pDevice 0 0L
        if not (physicalValid physicalDevice) || pAllocator <> 0L then -3L
        elif lost then -4L
        elif activeDevice <> 0L || busy || not (hardwareReady ()) then -3L
        else
            let checkedInfo : int64 = checkDeviceInfo pCreateInfo
            if checkedInfo <> 0L then checkedInfo
            else
                activeDevice <- fresh ()
                activeQueue <- fresh ()
                wp pDevice 0 activeDevice
                0L

/// Refused while child objects are live or native work is in flight.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkDestroyDevice")>]
let vkDestroyDevice (device: int64) (pAllocator: int64) : int64 =
    if validDevice device && pAllocator = 0L && children = 0L && not busy then
        activeQueue <- 0L
        activeDevice <- 0L
        currentSubmission <- 0L
        observedSubmission <- 0L
        surrenderWindow ()
    0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkGetDeviceQueue")>]
let vkGetDeviceQueue (device: int64) (queueFamilyIndex: int64) (queueIndex: int64) (pQueue: int64) : int64 =
    if pQueue <> 0L then
        if validDevice device && int queueFamilyIndex = 0 && int queueIndex = 0 then
            wp pQueue 0 activeQueue
        else
            wp pQueue 0 0L
    0L
