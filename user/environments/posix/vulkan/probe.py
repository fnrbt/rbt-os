"""Run the shared Vulkan consumer natively or through RBT: probe.py OUT native|rbt"""

import ctypes
import os
from pathlib import Path
import subprocess
import sys
import traceback

HERE = Path(__file__).resolve().parent
SERVE = HERE / "../../graphics/serve.sh"
SCRATCH_BYTES = 4 << 20
ARENA_BYTES = 8 << 20

I64 = ctypes.c_int64
Submit = ctypes.CFUNCTYPE(I64, I64, I64, I64, I64)

# Exported by RBT's libvulkan.so.1, but never through a Vulkan proc lookup.
PRIVATE_PRESENT = b"rbt_window_present_vk_image"

# The libraries retain these pointers, so they live as long as the process.
KEEP = []


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def aligned(size):
    raw = ctypes.create_string_buffer(size + 63)
    KEEP.append(raw)
    return (ctypes.addressof(raw) + 63) & ~63


class Provider:
    """Render/1 over the pipes of a real provider process."""

    def __init__(self):
        env = dict(os.environ)
        env.pop("LD_LIBRARY_PATH", None)
        self.process = subprocess.Popen(
            ["bash", str(SERVE.resolve(strict=True))],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, env=env)
        self.calls = 0
        self.submissions = 0
        self.readbacks = 0
        self.broken = False

    def receive(self, size):
        data = self.process.stdout.read(size)
        require(len(data) == size, f"provider EOF: {len(data)} of {size} bytes")
        return data

    def submit(self, envelope, length, readback, capacity):
        self.calls += 1
        # ctypes turns an escaped exception into 0, which would mean success.
        if self.broken:
            return -1
        try:
            require(envelope and length > 0, "empty render envelope")
            self.process.stdin.write(ctypes.string_at(envelope, length))
            self.process.stdin.flush()
            result = int.from_bytes(self.receive(8), "little", signed=True)
            if result < 0:
                print(f"provider rejected submission: {result}", file=sys.stderr)
                return result
            if result > 0:
                require(readback and result <= capacity,
                        f"readback of {result} bytes exceeds capacity {capacity}")
                ctypes.memmove(readback, self.receive(result), result)
                self.readbacks += 1
            self.submissions += 1
            return result
        except BaseException:
            # The stream position is no longer known; refuse all further work.
            self.broken = True
            traceback.print_exc()
            return -1

    def finish(self):
        self.process.stdin.close()
        code = self.process.wait(timeout=30)
        trailing = self.process.stdout.read()
        require(code == 0, f"provider exited with {code}")
        require(not trailing, f"provider left {len(trailing)} unread bytes")
        require(not self.broken, "provider transport failed")
        require(self.submissions > 0, "no render submission reached the provider")
        require(self.readbacks >= 2, f"expected >=2 readbacks, got {self.readbacks}")

    def abort(self):
        if self.process.poll() is None:
            self.process.kill()
            self.process.wait()


def check_mapping(library):
    """Any other libvulkan*, including a host ICD, would invalidate the proof."""
    mapped = set()
    for line in Path("/proc/self/maps").read_text().splitlines():
        fields = line.split(maxsplit=5)
        if len(fields) == 6 and os.path.basename(fields[5]).startswith("libvulkan"):
            mapped.add(fields[5])
    require(mapped == {str(library.resolve())}, f"unexpected Vulkan mappings: {mapped}")


def symbol(library, name):
    """The dlsym address of an export; a missing one raises AttributeError."""
    return ctypes.cast(library[name], ctypes.c_void_p).value


def bind(out, provider):
    """Install the host services; return the canonical root and the SDK facade."""
    # Appended, so nothing beside host.py can shadow the consumer or the binding.
    sys.path.append(str(Path(__file__).resolve().parents[2]))
    from host import bind_heap

    root = ctypes.CDLL(str(out / "librbt_posix.so.1"))
    # An mmap to keep mapped, or None when the heap is the embedded BSS.
    KEEP.append(bind_heap(root))
    import wait_host
    wait_host.install(root)
    facade = ctypes.CDLL(str(out / "libvulkan.so.1"))

    # Reachable by its explicit symbol; check_facade proves proc lookups hide it.
    require(symbol(facade, PRIVATE_PRESENT.decode()), "private present has a null address")

    submit = Submit(provider.submit)
    KEEP.extend((root, facade, submit))

    root.rbt_env_render.argtypes = [Submit, ctypes.c_void_p, I64]
    root.rbt_env_render.restype = I64
    root.rbt_env_bind_vulkan.argtypes = [I64, I64]
    root.rbt_env_bind_vulkan.restype = I64
    result = root.rbt_env_render(submit, aligned(SCRATCH_BYTES), SCRATCH_BYTES)
    require(result == 0, f"rbt_env_render: {result}")
    result = root.rbt_env_bind_vulkan(aligned(ARENA_BYTES), ARENA_BYTES)
    require(result == 0, f"rbt_env_bind_vulkan: {result}")
    return root, facade


def expect(result, wanted, what):
    require(result == wanted, f"{what}: expected {wanted}, got {result}")


def check_enumeration(instance):
    """Zero capacity with a real array: VK_INCOMPLETE and nothing written."""
    import vulkan as v
    from vulkan._vulkan import ffi, lib

    count = ffi.new("uint32_t*", 0)
    devices = ffi.new("VkPhysicalDevice[1]")
    guard = b"\xa5" * ffi.sizeof(devices)
    ffi.buffer(devices)[:] = guard
    expect(lib.vkEnumeratePhysicalDevices(instance, count, devices),
           v.VK_INCOMPLETE, "zero-capacity enumeration")
    expect(count[0], 0, "zero-capacity enumeration count")
    require(ffi.buffer(devices)[:] == guard, "zero-capacity enumeration wrote a handle")


def check_buffers(physical, device):
    """Stale handles, bind ranges and mapping rules on one 512-byte allocation."""
    import consumer
    import vulkan as v
    from vulkan._vulkan import ffi, lib

    null = ffi.NULL
    size, half = 512, 256
    usage = v.VK_BUFFER_USAGE_VERTEX_BUFFER_BIT
    info = v.VkBufferCreateInfo(
        sType=v.VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, size=half, usage=usage,
        sharingMode=v.VK_SHARING_MODE_EXCLUSIVE)

    with consumer.Scope() as scope:
        _, memory = consumer.create_buffer(
            scope, device, v.vkGetPhysicalDeviceMemoryProperties(physical), size, usage)

        # The replacement takes the freed table slot, but never the old handle.
        stale = consumer.handle(v.vkCreateBuffer(device, info, None), "VkBuffer")
        v.vkDestroyBuffer(device, stale, None)
        fresh = consumer.handle(v.vkCreateBuffer(device, info, None), "VkBuffer")
        scope.push(v.vkDestroyBuffer, device, fresh, None)
        require(stale != fresh, "destroyed buffer handle was reused")
        expect(lib.vkBindBufferMemory(device, stale, memory, 0),
               v.VK_ERROR_INITIALIZATION_FAILED, "bind of a destroyed buffer")
        expect(v.vkGetBufferMemoryRequirements(device, stale).size, 0,
               "requirements of a destroyed buffer")
        lib.vkDestroyBuffer(device, stale, null)
        expect(v.vkGetBufferMemoryRequirements(device, fresh).size, half,
               "fresh buffer after a stale destroy")

        # Aligned offsets: one crosses the end of the allocation, one starts there.
        for offset in (size - half + 64, size):
            expect(lib.vkBindBufferMemory(device, fresh, memory, offset),
                   v.VK_ERROR_INITIALIZATION_FAILED, f"out-of-range bind at {offset}")
        # A buffer binds only once, so this also proves every bind above did nothing.
        expect(lib.vkBindBufferMemory(device, fresh, memory, size - half),
               v.VK_SUCCESS, "valid bind after rejected binds")

        whole = v.VK_WHOLE_SIZE & 0xFFFFFFFFFFFFFFFF
        output = ffi.new("void**")

        def mapped(offset, length, what):
            output[0] = null
            expect(lib.vkMapMemory(device, memory, offset, length, 0, output),
                   v.VK_SUCCESS, what)
            require(output[0] != null, f"{what}: null pointer")
            return int(ffi.cast("uintptr_t", output[0]))

        def unmappable(offset, length, what):
            output[0] = null
            expect(lib.vkMapMemory(device, memory, offset, length, 0, output),
                   v.VK_ERROR_MEMORY_MAP_FAILED, what)
            require(output[0] == null, f"{what}: wrote a pointer")

        pattern = bytes((i * 7 + (i >> 8)) & 0xFF for i in range(size))
        base = mapped(0, whole, "whole-size map")
        ffi.buffer(output[0], size)[:] = pattern
        unmappable(0, whole, "map of mapped memory")
        lib.vkUnmapMemory(device, memory)

        unmappable(size, whole, "whole-size map at the end")
        unmappable(size + 64, whole, "whole-size map past the end")
        unmappable(68, size - 67, "map one byte past the end")

        # 68 is not a multiple of 64, so a rounded pointer cannot pass.
        for length in (whole, size - 68):
            address = mapped(68, length, "offset map after unmap")
            expect(address - base, 68, "mapped pointer offset")
            require(ffi.buffer(output[0], size - 68)[:] == pattern[68:],
                    "remapped bytes differ")
            lib.vkUnmapMemory(device, memory)


def check_image_formats(physical, device):
    """RGBA16F images are neither advertised nor created; BGRA8 is the control."""
    import consumer
    import vulkan as v
    from vulkan._vulkan import ffi, lib

    null = ffi.NULL
    usage = v.VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | v.VK_IMAGE_USAGE_TRANSFER_SRC_BIT

    def query(image_format):
        properties = ffi.new("VkImageFormatProperties*")
        ffi.buffer(properties)[:] = b"\xff" * ffi.sizeof("VkImageFormatProperties")
        result = lib.vkGetPhysicalDeviceImageFormatProperties(
            physical, image_format, v.VK_IMAGE_TYPE_2D, v.VK_IMAGE_TILING_OPTIMAL,
            usage, 0, properties)
        return result, properties

    def create(image_format):
        info = v.VkImageCreateInfo(
            sType=v.VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
            imageType=v.VK_IMAGE_TYPE_2D, format=image_format,
            extent=v.VkExtent3D(width=64, height=48, depth=1),
            mipLevels=1, arrayLayers=1, samples=v.VK_SAMPLE_COUNT_1_BIT,
            tiling=v.VK_IMAGE_TILING_OPTIMAL, usage=usage,
            sharingMode=v.VK_SHARING_MODE_EXCLUSIVE,
            initialLayout=v.VK_IMAGE_LAYOUT_UNDEFINED)
        output = ffi.new("VkImage*")
        return lib.vkCreateImage(device, ffi.addressof(info), null, output), output[0]

    rgba16f, bgra = v.VK_FORMAT_R16G16B16A16_SFLOAT, v.VK_FORMAT_B8G8R8A8_UNORM
    with consumer.Scope() as scope:
        features = v.vkGetPhysicalDeviceFormatProperties(physical, rgba16f)
        expect((features.linearTilingFeatures, features.optimalTilingFeatures), (0, 0),
               "RGBA16F image features")
        result, properties = query(rgba16f)
        expect(result, v.VK_ERROR_FORMAT_NOT_SUPPORTED, "RGBA16F image format query")
        require(not any(ffi.buffer(properties)[:]), "RGBA16F image limits advertised")
        result, image = create(rgba16f)
        if image != null:
            scope.push(v.vkDestroyImage, device, image, None)
        expect(result, v.VK_ERROR_FORMAT_NOT_SUPPORTED, "RGBA16F image creation")
        require(image == null, "rejected RGBA16F image has a handle")

        # Identical requests apart from the format, so only the format was refused.
        result, properties = query(bgra)
        expect(result, v.VK_SUCCESS, "BGRA8 image format query")
        require(properties.maxExtent.width >= 64 and properties.maxExtent.height >= 48,
                "BGRA8 image limits too small")
        result, image = create(bgra)
        expect(result, v.VK_SUCCESS, "BGRA8 image creation")
        require(image != null, "BGRA8 image has a null handle")
        scope.push(v.vkDestroyImage, device, image, None)


def check_facade(provider, root, facade):
    """Procedure scopes and addresses, capability rejection and edge cases."""
    import consumer
    import vulkan as v
    import wait_host
    from vulkan._vulkan import ffi, lib

    null = ffi.NULL

    def proc(lookup, scope, name):
        """Look up a command, prove which code it names, and return it callable."""
        pointer = lookup(scope, name.encode())
        require(pointer != null, f"{name} did not resolve")
        address = int(ffi.cast("uintptr_t", pointer))
        canonical = symbol(root, f"rbt_{name}")
        require(address == canonical,
                f"{name} resolved to {address:#x}, not rbt_{name} at {canonical:#x}")
        require(address != symbol(facade, name), f"{name} resolved to its facade veneer")
        return ffi.cast(ffi.typeof(getattr(lib, name)), pointer)

    def absent(lookup, scope, *names):
        for name in (null, b"vkRbtUnknown", b"vkCreateSwapchainKHR", PRIVATE_PRESENT, *names):
            require(lookup(scope, name) == null, f"{name} resolved out of scope")

    instance_proc = lib.vkGetInstanceProcAddr
    device_proc = lib.vkGetDeviceProcAddr

    absent(instance_proc, null, b"vkCreateDevice", b"vkDestroyInstance", b"vkQueueSubmit")
    create_instance = proc(instance_proc, null, "vkCreateInstance")
    app = v.VkApplicationInfo(
        sType=v.VK_STRUCTURE_TYPE_APPLICATION_INFO,
        pApplicationName="rbt-probe", apiVersion=v.VK_MAKE_VERSION(1, 0, 0))

    def instance_info(**extra):
        return v.VkInstanceCreateInfo(
            sType=v.VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, pApplicationInfo=app, **extra)

    extension = dict(enabledExtensionCount=1, ppEnabledExtensionNames=["VK_RBT_unsupported"])
    output = ffi.new("VkInstance*")
    info = instance_info(**extension)
    expect(create_instance(ffi.addressof(info), null, output),
           v.VK_ERROR_EXTENSION_NOT_PRESENT, "unsupported instance extension")
    info = instance_info()
    expect(create_instance(ffi.addressof(info), null, output), v.VK_SUCCESS, "vkCreateInstance")
    instance = output[0]
    require(instance != null, "null instance")
    absent(instance_proc, instance)
    # From here on, lookups go through the returned pointers themselves.
    instance_proc = proc(instance_proc, instance, "vkGetInstanceProcAddr")
    absent(instance_proc, instance)
    check_enumeration(instance)

    physical = v.vkEnumeratePhysicalDevices(instance)[0]
    require(not v.vkGetPhysicalDeviceFeatures(physical).geometryShader,
            "geometryShader advertised")
    family = v.vkGetPhysicalDeviceQueueFamilyProperties(physical)[0]
    require(family.queueFlags & v.VK_QUEUE_GRAPHICS_BIT, "queue family 0 lacks graphics")

    queue_info = v.VkDeviceQueueCreateInfo(
        sType=v.VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
        queueFamilyIndex=0, queueCount=1, pQueuePriorities=[1.0])

    def device_info(**extra):
        return v.VkDeviceCreateInfo(
            sType=v.VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO,
            queueCreateInfoCount=1, pQueueCreateInfos=[queue_info], **extra)

    create_device = proc(instance_proc, instance, "vkCreateDevice")
    output = ffi.new("VkDevice*")
    features = v.VkPhysicalDeviceFeatures(geometryShader=v.VK_TRUE)
    info = device_info(pEnabledFeatures=features)
    expect(create_device(physical, ffi.addressof(info), null, output),
           v.VK_ERROR_FEATURE_NOT_PRESENT, "unsupported geometryShader")
    info = device_info(**extension)
    expect(create_device(physical, ffi.addressof(info), null, output),
           v.VK_ERROR_EXTENSION_NOT_PRESENT, "unsupported device extension")
    info = device_info()
    expect(create_device(physical, ffi.addressof(info), null, output),
           v.VK_SUCCESS, "vkCreateDevice")
    device = output[0]
    require(device != null, "null device")

    out_of_scope = (b"vkCreateInstance", b"vkCreateDevice", b"vkEnumeratePhysicalDevices")
    absent(device_proc, device, *out_of_scope)
    # Both routes must give the same address; later device lookups call it.
    proc(device_proc, device, "vkGetDeviceProcAddr")
    device_proc = proc(instance_proc, instance, "vkGetDeviceProcAddr")
    absent(device_proc, device, *out_of_scope)

    buffer_info = v.VkBufferCreateInfo(
        sType=v.VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, size=256,
        usage=v.VK_BUFFER_USAGE_VERTEX_BUFFER_BIT, sharingMode=v.VK_SHARING_MODE_EXCLUSIVE)
    buffer, needs = ffi.new("VkBuffer*"), ffi.new("VkMemoryRequirements*")
    measure = proc(device_proc, device, "vkGetBufferMemoryRequirements")
    expect(proc(device_proc, device, "vkCreateBuffer")(
        device, ffi.addressof(buffer_info), null, buffer), v.VK_SUCCESS, "vkCreateBuffer")
    measure(device, buffer[0], needs)
    expect(needs.size, 256, "looked-up buffer requirements")
    # Also an instance-level lookup of a device command.
    proc(instance_proc, instance, "vkDestroyBuffer")(device, buffer[0], null)
    measure(device, buffer[0], needs)
    expect(needs.size, 0, "requirements after the looked-up destroy")

    looked_up, direct = ffi.new("VkQueue*"), ffi.new("VkQueue*")
    proc(device_proc, device, "vkGetDeviceQueue")(device, 0, 0, looked_up)
    lib.vkGetDeviceQueue(device, 0, 0, direct)
    require(looked_up[0] != null and looked_up[0] == direct[0], "queue handles differ")
    expect(proc(device_proc, device, "vkDeviceWaitIdle")(device),
           v.VK_SUCCESS, "vkDeviceWaitIdle")

    destroy_device = proc(device_proc, device, "vkDestroyDevice")
    destroy_instance = proc(instance_proc, instance, "vkDestroyInstance")
    calls = provider.calls
    try:
        check_buffers(physical, device)
        check_image_formats(physical, device)
        expect(provider.calls, calls, "render submissions after the edge checks")
        # Last, because waiting on real work may legitimately reach the provider.
        queue = consumer.handle(v.vkGetDeviceQueue(device, 0, 0), "VkQueue")
        wait_host.check(v, device, queue)
    finally:
        destroy_device(device, null)
        destroy_instance(instance, null)
    # RBT refuses to destroy a device that still owns objects.
    require(device_proc(device, b"vkDestroyDevice") == null, "device outlived its destruction")


def run_rbt(out):
    provider = Provider()
    try:
        root, facade = bind(out, provider)
        # Imported only now: the binding opens libvulkan.so.1 at import time.
        check_facade(provider, root, facade)
        check_mapping(out / "libvulkan.so.1")
        import consumer
        pixels = consumer.run(out, True, lambda: provider.calls)
        check_mapping(out / "libvulkan.so.1")
        provider.finish()
    finally:
        provider.abort()
    print(f"rbt: {provider.submissions} submissions, {provider.readbacks} readbacks")
    return pixels


def main():
    if len(sys.argv) != 3 or sys.argv[2] not in ("native", "rbt"):
        sys.exit("usage: probe.py OUT native|rbt")
    out, mode = Path(sys.argv[1]), sys.argv[2]
    require(out.is_absolute(), "OUT must be absolute")
    if mode == "native":
        import consumer
        pixels = consumer.run(out, False)
    else:
        pixels = run_rbt(out)
    (out / f"{mode}.bgra").write_bytes(pixels)


if __name__ == "__main__":
    main()
