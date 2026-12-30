#!/usr/bin/env python3
"""Pack the immutable inputs of the F# Vulkan demos into one binary blob.

  VkAssets.py triangle VERT.spv FRAG.spv OUT.bin
  VkAssets.py cube OUT.bin

Header, seven little-endian uint64 (offsets are from the blob start):
  VS offset, VS size, FS offset, FS size, input offset, auxiliary offset,
  animation offset (0 for the triangle).  Every payload is 8-byte aligned.

  triangle: input = 6 x {float4 position, float4 color}; aux = 6 x uint16 index
  cube:     input = 1216-byte UBO {MVP, float4 pos[36], float4 uv00[36]};
            aux = 256x256 RGBA8; animation = 80 column-major float4x4 MVPs

The 80 cube matrices are the complete camera/rotation sequence of rbt_vkcube.c.
It depends only on the frame number, so it is evaluated here, once, and the
heap-free F# client needs no sin/cos/tan/sqrt at run time.  The arithmetic
follows upstream/linmath.h and compat/math.h operation by operation, rounding
to binary32 wherever the C code stores or computes a float.
"""
import hashlib
import math
import re
import struct
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
UPSTREAM = {
    "cube.vert.inc": "ff270ed086316cec8f7e64e089409ec292af1ab9252dbebabd67ddab4bf56e22",
    "cube.frag.inc": "4e07c655338d09e0741a755db827e89d365643cc8cbd5efbdfca9e40ea9e9016",
    "lunarg.ppm.h": "bc36823a68e23c073fd6f1efa05e86da555391510cf75c563d0e519b8b6b593a",
    "linmath.h": "e9b975a5ff53a416f1940099b13eddc0cdd978dce4a4016bb0415b686dac272f",
}
FLOAT = r"[-+]?[0-9]+\.[0-9]+f"
FRAMES = 80

# Statements of rbt_vkcube.c that animation() transcribes; drift is an error.
CAMERA_SOURCE = (
    "#define VK_W 512U",
    "#define VK_H 384U",
    "#define DEMO_FRAMES 80",
    "vec3 eye = { 0.0f, 3.0f, 5.0f };",
    "vec3 origin = { 0.0f, 0.0f, 0.0f };",
    "vec3 up = { 0.0f, 1.0f, 0.0f };",
    "mat4x4_perspective(proj_mat, (float)(45.0 * M_PI / 180.0), (float)VK_W / (float)VK_H, 0.1f, 100.0f);",
    "for (int c = 0; c < 4; c++) proj_mat[c][1] = -proj_mat[c][1];",
    "mat4x4_look_at(view_mat, eye, origin, up);",
    "mat4x4_mul(vp_mat, proj_mat, view_mat);",
    "float spin_rad = (float)((double)f * 4.5 * M_PI / 180.0);",
    "mat4x4_identity(model_mat);",
    "mat4x4_rotate(tmp, model_mat, 0.0f, 1.0f, 0.0f, spin_rad);",
    "mat4x4_mul(ud->mvp, vp_mat, tmp);",
)


def need(ok, message):
    if not ok:
        raise ValueError(message)


# ---- strict source extraction ----

def uncomment(text):
    return re.sub(r"/\*.*?\*/|//[^\n]*", " ", text, flags=re.S)


def source(name):
    return uncomment((HERE / name).read_text(encoding="utf-8"))


def upstream(name):
    data = (HERE / "upstream" / name).read_bytes()
    need(hashlib.sha256(data).hexdigest() == UPSTREAM[name], f"upstream/{name}: SHA-256 mismatch")
    return uncomment(data.decode("utf-8"))


def initializer(text, declaration):
    found = re.findall(re.escape(declaration) + r"\s*=\s*\{(.*?)\};", text, flags=re.S)
    need(len(found) == 1, f"expected exactly one '{declaration}'")
    return found[0]


def tokens(body, pattern, what):
    items = [item.strip() for item in body.split(",")]
    if items[-1] == "":  # C permits one trailing comma
        items.pop()
    need(items and all(re.fullmatch(pattern, item) for item in items), f"{what}: malformed initializer")
    return items


def floats(body, what):
    return [float(item[:-1]) for item in tokens(body, FLOAT, what)]


def check_spirv(code, what):
    need(len(code) >= 20 and len(code) % 4 == 0, f"{what}: bad SPIR-V size {len(code)}")
    words = struct.unpack(f"<{len(code) // 4}I", code)
    need(words[0] == 0x07230203, f"{what}: bad SPIR-V magic")
    need(words[1] in (0x10000, 0x10100, 0x10200, 0x10300), f"{what}: not SPIR-V 1.0-1.3 (Vulkan 1.1)")
    need(words[3] != 0 and words[4] == 0, f"{what}: bad SPIR-V bound/schema")
    at = 5
    while at < len(words):
        count = words[at] >> 16
        need(count != 0 and at + count <= len(words), f"{what}: truncated SPIR-V instruction")
        at += count
    return code


def spirv_inc(name):
    words = [int(item, 16) for item in tokens(upstream(name), r"0x[0-9a-fA-F]{8}", name)]
    return check_spirv(struct.pack(f"<{len(words)}I", *words), name)


# ---- binary32 arithmetic: compat/math.h ----

def f32(x):
    return struct.unpack("<f", struct.pack("<f", x))[0]


def wrap_pi(x):
    while x > math.pi:
        x -= 6.28318530717958647692
    while x < -math.pi:
        x += 6.28318530717958647692
    return x


def sinf(x):
    x = wrap_pi(x)
    x2 = x * x
    term = total = x
    for i in range(1, 10):
        term *= -x2 / float((2 * i) * (2 * i + 1))
        total += term
    return f32(total)


def cosf(x):
    x = wrap_pi(x)
    x2 = x * x
    term = total = 1.0
    for i in range(1, 10):
        term *= -x2 / float((2 * i - 1) * (2 * i))
        total += term
    return f32(total)


def tanf(x):
    c = cosf(x)
    return f32(sinf(x) / c) if abs(c) > f32(1e-7) else 0.0


def sqrtf(x):
    if x <= 0.0:
        return 0.0
    r = max(x, 1.0)
    for _ in range(16):
        r = f32(0.5 * f32(r + f32(x / r)))
    return r


# ---- binary32 arithmetic: upstream/linmath.h (m[column][row]) ----

def inner(a, b):
    p = 0.0
    for x, y in zip(a, b):
        p = f32(p + f32(y * x))
    return p


def scale(v, s):
    return [f32(x * s) for x in v]


def norm(v):
    return scale(v, f32(1.0 / sqrtf(inner(v, v))))


def cross(a, b):
    def term(i, j):
        return f32(f32(a[i] * b[j]) - f32(a[j] * b[i]))
    return [term(1, 2), term(2, 0), term(0, 1)]


def identity():
    return [[1.0 if i == j else 0.0 for j in range(4)] for i in range(4)]


def add(a, b):
    return [[f32(x + y) for x, y in zip(p, q)] for p, q in zip(a, b)]


def sub(a, b):
    return [[f32(x - y) for x, y in zip(p, q)] for p, q in zip(a, b)]


def mul(a, b):
    out = [[0.0] * 4 for _ in range(4)]
    for c in range(4):
        for r in range(4):
            for k in range(4):
                out[c][r] = f32(out[c][r] + f32(a[k][r] * b[c][k]))
    return out


def perspective(y_fov, aspect, n, f):
    a = f32(1.0 / tanf(f32(y_fov / 2.0)))
    depth = f32(f - n)
    m = [[0.0] * 4 for _ in range(4)]
    m[0][0] = f32(a / aspect)
    m[1][1] = a
    m[2][2] = -f32(f32(f + n) / depth)
    m[2][3] = -1.0
    m[3][2] = -f32(f32(f32(2.0 * f) * n) / depth)
    return m


def look_at(eye, center, up):
    f = norm([f32(c - e) for c, e in zip(center, eye)])
    s = norm(cross(f, up))
    t = cross(s, f)
    m = [[s[i], t[i], -f[i], 0.0] for i in range(3)] + [[0.0, 0.0, 0.0, 1.0]]
    move = [-eye[0], -eye[1], -eye[2], 0.0]
    for i in range(4):  # mat4x4_translate_in_place
        m[3][i] = f32(m[3][i] + inner([m[k][i] for k in range(4)], move))
    return m


def rotate(m, axis, angle):
    s, c = sinf(angle), cosf(angle)
    u = norm(axis)  # the axis is the unit Y vector, so linmath's length guard holds
    t = [[f32(u[i] * u[j]) if i < 3 and j < 3 else 0.0 for j in range(4)] for i in range(4)]
    skew = [[0.0, u[2], -u[1], 0.0], [-u[2], 0.0, u[0], 0.0], [u[1], -u[0], 0.0, 0.0], [0.0] * 4]
    skew = [scale(column, s) for column in skew]
    rest = [scale(column, c) for column in sub(identity(), t)]
    t = add(add(t, rest), skew)
    t[3][3] = 1.0
    return mul(m, t)


def animation():
    proj = perspective(f32(45.0 * math.pi / 180.0), f32(512.0 / 384.0), f32(0.1), 100.0)
    for column in proj:  # Vulkan clip space: flip Y
        column[1] = -column[1]
    view_proj = mul(proj, look_at([0.0, 3.0, 5.0], [0.0] * 3, [0.0, 1.0, 0.0]))
    out = b""
    for frame in range(FRAMES):
        spin = f32(float(frame) * 4.5 * math.pi / 180.0)
        mvp = mul(view_proj, rotate(identity(), [0.0, 1.0, 0.0], spin))
        out += struct.pack("<16f", *(x for column in mvp for x in column))
    return out


# ---- blobs ----

def pack(vs, fs, inputs, auxiliary, frames=b""):
    blob = bytearray(56)

    def place(data):
        offset = len(blob)
        blob.extend(data)
        blob.extend(bytes(-len(blob) % 8))
        return offset

    header = [place(vs), len(vs), place(fs), len(fs), place(inputs), place(auxiliary),
              place(frames) if frames else 0]
    struct.pack_into("<7Q", blob, 0, *header)
    return bytes(blob)


def triangle(vert, frag):
    text = source("vk_3d_demo.c")
    body = initializer(text, "static const vk_vert_t g_vk_verts[6]")
    records = re.findall(r"\{([^{}]*)\}", body)
    need(re.fullmatch(r"[\s,]*", re.sub(r"\{[^{}]*\}", "", body)), "g_vk_verts: malformed initializer")
    vertices = [floats(record, "g_vk_verts") for record in records]
    need(len(vertices) == 6 and all(len(v) == 8 for v in vertices), "g_vk_verts: expected 6 x 8 floats")
    body = initializer(text, "static const uint16_t g_vk_indices[6]")
    indices = [int(item) for item in tokens(body, r"[0-9]+", "g_vk_indices")]
    need(indices == [0, 1, 2, 3, 4, 5], "g_vk_indices: expected 0..5")
    return pack(check_spirv(Path(vert).read_bytes(), vert), check_spirv(Path(frag).read_bytes(), frag),
                b"".join(struct.pack("<8f", *v) for v in vertices), struct.pack("<6H", *indices))


def texture():
    body = initializer(upstream("lunarg.ppm.h"), "static unsigned char lunarg_ppm[]")
    ppm = bytes(int(item, 16) for item in tokens(body, r"0x[0-9a-fA-F]{2}", "lunarg_ppm"))
    magic = b"P6\n256 256\n255\n"
    need(ppm.startswith(magic), "lunarg_ppm: unexpected P6 header")
    rgb = ppm[len(magic):]
    need(len(rgb) == 256 * 256 * 3, f"lunarg_ppm: unexpected pixel size {len(rgb)}")
    rgba = bytearray(b"\xff" * (256 * 256 * 4))
    for channel in range(3):
        rgba[channel::4] = rgb[channel::3]
    return bytes(rgba)


def cube():
    upstream("linmath.h")  # pins the formulas transcribed above
    text = source("rbt_vkcube.c")
    flat = " ".join(text.split())
    for statement in CAMERA_SOURCE:
        need(statement in flat, f"rbt_vkcube.c changed; missing: {statement}")
    xyz = floats(initializer(text, "static const float g_vertex_buffer_data[]"), "g_vertex_buffer_data")
    uv = floats(initializer(text, "static const float g_uv_buffer_data[]"), "g_uv_buffer_data")
    need(len(xyz) == 36 * 3 and len(uv) == 36 * 2, "cube geometry: expected 36 vertices")
    frames = animation()
    ubo = frames[:64]
    ubo += b"".join(struct.pack("<4f", *xyz[i:i + 3], 1.0) for i in range(0, 108, 3))
    ubo += b"".join(struct.pack("<4f", *uv[i:i + 2], 0.0, 0.0) for i in range(0, 72, 2))
    need(len(ubo) == 1216 and len(frames) == FRAMES * 64, "cube: internal layout error")
    return pack(spirv_inc("cube.vert.inc"), spirv_inc("cube.frag.inc"), ubo, texture(), frames)


def main(args):
    if len(args) == 4 and args[0] == "triangle":
        blob = triangle(args[1], args[2])
    elif len(args) == 2 and args[0] == "cube":
        blob = cube()
    else:
        sys.exit("usage: VkAssets.py triangle VERT.spv FRAG.spv OUT.bin | cube OUT.bin")
    Path(args[-1]).write_bytes(blob)


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except (OSError, ValueError) as error:
        sys.exit(f"VkAssets: {error}")
