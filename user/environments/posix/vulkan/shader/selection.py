"""Shader module ownership and entry point selection checks, before any submission."""
import struct

OP_ENTRY_POINT, OP_FUNCTION_END = 15, 56
MAIN, ALT = "main", "altX"


def require(ok, what):
    if not ok:  # not `assert`, which python -O removes
        raise AssertionError(what)


def attempt(what, error, call, *args):
    """Return call(*args), or None if it raises the required error type."""
    try:
        result = call(*args)
    except Exception as got:
        if error is not None and isinstance(got, error):
            return None
        wanted = error.__name__ if error else "success"
        raise AssertionError(f"{what}: expected {wanted}, got {got!r}") from got
    require(error is None, f"{what}: unexpectedly accepted")
    require(result, f"{what}: returned a null handle")
    return result


def find(code, wanted):
    """(offset, size) of each instruction with the wanted opcode."""
    found, at = [], 20
    while at < len(code):
        word, = struct.unpack_from("<I", code, at)
        size = (word >> 16) * 4
        require(0 < size <= len(code) - at, f"input SPIR-V is malformed at byte {at}")
        if word & 0xFFFF == wanted:
            found.append((at, size))
        at += size
    return found


def with_alt(code, alt_first):
    """Clone the sole entry point declaration under ALT, beside the original."""
    entries = find(code, OP_ENTRY_POINT)
    require(len(entries) == 1, f"input has {len(entries)} entry points, expected 1")
    (at, size), = entries
    entry = code[at:at + size]
    require(entry[12:20] == MAIN.encode() + bytes(4), "input entry point is not main")
    cut = at if alt_first else at + size
    return code[:cut] + entry[:12] + ALT.encode() + entry[16:] + code[cut:]


def without_end(code):
    ends = find(code, OP_FUNCTION_END)
    require(ends, "input has no OpFunctionEnd")
    at, size = ends[-1]
    return code[:at] + code[at + size:]


def check(vk, device, vsCode, fsCode, createPipeline):
    shaders, pipelines = [], []
    mismatch = vk.VkErrorFeatureNotPresent

    def create(code):
        buffer = bytearray(code)
        try:
            module = vk.vkCreateShaderModule(device, vk.VkShaderModuleCreateInfo(
                sType=vk.VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                codeSize=len(code), pCode=buffer), None)
            shaders.append(module)
            return module
        finally:
            buffer[:] = b"\xff" * len(buffer)  # the driver must own a copy by now

    def link(*args):
        pipeline = createPipeline(*args)
        pipelines.append(pipeline)
        return pipeline

    def shader(what, code, error=None):
        return attempt(f"{what} module", error, create, code)

    def pipeline(what, vs, vsName, fs, fsName, error=None):
        return attempt(f"{what} pipeline ({vsName!r}, {fsName!r})", error,
                       link, vs, vsName, fs, fsName)

    try:
        for stage, code in (("vertex", vsCode), ("fragment", fsCode)):
            shader(f"{stage} bad magic", bytes([code[0] ^ 1]) + code[1:],
                   vk.VkErrorInitializationFailed)
            shader(f"{stage} missing OpFunctionEnd", without_end(code),
                   vk.VkErrorInitializationFailed)

        vs, fs = shader("vertex", vsCode), shader("fragment", fsCode)
        pairs = [("single entry", vs, fs)]
        pipeline("single entry", vs, MAIN, fs, MAIN)
        for alt_first in (True, False):
            what = f"{ALT if alt_first else MAIN} declared first"
            pair = (shader(f"vertex, {what}", with_alt(vsCode, alt_first)),
                    shader(f"fragment, {what}", with_alt(fsCode, alt_first)))
            pairs.append((what, *pair))
            for vsName in (MAIN, ALT):
                for fsName in (MAIN, ALT):
                    pipeline(what, pair[0], vsName, pair[1], fsName)

        for what, v, f in pairs:
            pipeline(f"{what}, transposed stages", f, MAIN, v, MAIN, mismatch)
            pipeline(f"{what}, fragment as vertex", f, MAIN, f, MAIN, mismatch)
            pipeline(f"{what}, vertex as fragment", v, MAIN, v, MAIN, mismatch)
            # Wrong case, extra suffix, truncated to a prefix, extra prefix.
            for wrong in ("Main", "mainX", "mai", "Xmain"):
                pipeline(f"{what}, wrong vertex name", v, wrong, f, MAIN, mismatch)
                pipeline(f"{what}, wrong fragment name", v, MAIN, f, wrong, mismatch)

        # The error for a stale handle is the driver's choice. Nothing is created between
        # destruction and reuse, so the handle value cannot have been recycled.
        _, staleVs, staleFs = pairs[-1]
        for stale in (staleVs, staleFs):
            shaders.remove(stale)
            vk.vkDestroyShaderModule(device, stale, None)
        pipeline("destroyed vertex module", staleVs, MAIN, fs, MAIN, vk.VkError)
        pipeline("destroyed fragment module", vs, MAIN, staleFs, MAIN, vk.VkError)
        pipeline("live modules after all rejections", vs, MAIN, fs, MAIN)
    finally:
        for handle in pipelines:
            vk.vkDestroyPipeline(device, handle, None)
        for handle in shaders:
            vk.vkDestroyShaderModule(device, handle, None)
