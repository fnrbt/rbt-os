#!/usr/bin/env python3
"""EGL + GLES2 stencil oracle: masked writes, masked compares, scissored masked clears.

Renders to a private 32x24 RGBA8 D24S8 pbuffer and compares every pixel exactly.
The platform and driver are chosen by the caller; --renderer must match GL_RENDERER:

    EGL_PLATFORM=surfaceless python3 scripts/android_stencil.py --renderer virgl

Exits 0 only if the configuration, both images and cleanup are all correct.
"""
import argparse
import ctypes
from ctypes import POINTER, byref, c_char_p, c_float, c_int, c_ssize_t, c_ubyte, c_uint, c_void_p
import hashlib
import signal
import sys

WIDTH, HEIGHT = 32, 24
LEFT = 24  # Test 1 covers x < 24, which is NDC x < 0.5.
SCISSOR = (3, 2, 19, 15)  # x 3..21, y 2..16 inclusive, GL bottom-left origin.
TIMEOUT_SECONDS = 30

RED, GREEN, BLUE = b"\xff\x00\x00\xff", b"\x00\xff\x00\xff", b"\x00\x00\xff\xff"

EGL_SUCCESS, EGL_NONE = 0x3000, 0x3038
EGL_VENDOR, EGL_VERSION = 0x3053, 0x3054
EGL_HEIGHT, EGL_WIDTH = 0x3056, 0x3057
EGL_CONTEXT_CLIENT_VERSION, EGL_OPENGL_ES_API = 0x3098, 0x30A0
EGL_CONFIG_ID, EGL_CONFIG_CAVEAT = 0x3028, 0x3027
# Name: (attribute, required value). Bitmasks must contain the value; sizes must equal it.
CONFIG_MASKS = {
    "SURFACE_TYPE": (0x3033, 0x0001),  # EGL_PBUFFER_BIT
    "RENDERABLE_TYPE": (0x3040, 0x0004),  # EGL_OPENGL_ES2_BIT
}
CONFIG_EXACT = {
    "COLOR_BUFFER_TYPE": (0x303F, 0x308E),  # EGL_RGB_BUFFER
    "BUFFER_SIZE": (0x3020, 32),
    "RED_SIZE": (0x3024, 8),
    "GREEN_SIZE": (0x3023, 8),
    "BLUE_SIZE": (0x3022, 8),
    "ALPHA_SIZE": (0x3021, 8),
    "DEPTH_SIZE": (0x3025, 24),
    "STENCIL_SIZE": (0x3026, 8),
    "SAMPLE_BUFFERS": (0x3032, 0),
    "SAMPLES": (0x3031, 0),
}

GL_VENDOR, GL_RENDERER, GL_VERSION = 0x1F00, 0x1F01, 0x1F02
GL_DEPTH_BUFFER_BIT, GL_STENCIL_BUFFER_BIT, GL_COLOR_BUFFER_BIT = 0x0100, 0x0400, 0x4000
GL_CULL_FACE, GL_DEPTH_TEST, GL_STENCIL_TEST = 0x0B44, 0x0B71, 0x0B90
GL_DITHER, GL_BLEND, GL_SCISSOR_TEST = 0x0BD0, 0x0BE2, 0x0C11
GL_EQUAL, GL_ALWAYS, GL_KEEP, GL_REPLACE = 0x0202, 0x0207, 0x1E00, 0x1E01
GL_FRAGMENT_SHADER, GL_VERTEX_SHADER = 0x8B30, 0x8B31
GL_COMPILE_STATUS, GL_LINK_STATUS = 0x8B81, 0x8B82
GL_ARRAY_BUFFER, GL_STATIC_DRAW = 0x8892, 0x88E4
GL_TRIANGLES, GL_FLOAT, GL_UNSIGNED_BYTE, GL_RGBA = 0x0004, 0x1406, 0x1401, 0x1908
GL_FRAMEBUFFER, GL_FRAMEBUFFER_COMPLETE = 0x8D40, 0x8CD5
FRAMEBUFFER_STATE = {
    "FRAMEBUFFER_BINDING": (0x8CA6, 0),
    "RED_BITS": (0x0D52, 8),
    "GREEN_BITS": (0x0D53, 8),
    "BLUE_BITS": (0x0D54, 8),
    "ALPHA_BITS": (0x0D55, 8),
    "DEPTH_BITS": (0x0D56, 24),
    "STENCIL_BITS": (0x0D57, 8),
    "SAMPLE_BUFFERS": (0x80A8, 0),
    "SAMPLES": (0x80A9, 0),
}

EGL_PROTOTYPES = {
    "eglGetDisplay": (c_void_p, c_void_p),
    "eglInitialize": (c_uint, c_void_p, POINTER(c_int), POINTER(c_int)),
    "eglQueryString": (c_char_p, c_void_p, c_int),
    "eglBindAPI": (c_uint, c_uint),
    "eglChooseConfig": (c_uint, c_void_p, POINTER(c_int), POINTER(c_void_p), c_int, POINTER(c_int)),
    "eglGetConfigAttrib": (c_uint, c_void_p, c_void_p, c_int, POINTER(c_int)),
    "eglCreatePbufferSurface": (c_void_p, c_void_p, c_void_p, POINTER(c_int)),
    "eglQuerySurface": (c_uint, c_void_p, c_void_p, c_int, POINTER(c_int)),
    "eglCreateContext": (c_void_p, c_void_p, c_void_p, c_void_p, POINTER(c_int)),
    "eglMakeCurrent": (c_uint, c_void_p, c_void_p, c_void_p, c_void_p),
    "eglDestroyContext": (c_uint, c_void_p, c_void_p),
    "eglDestroySurface": (c_uint, c_void_p, c_void_p),
    "eglTerminate": (c_uint, c_void_p),
    "eglReleaseThread": (c_uint,),
}
GL_PROTOTYPES = {
    "glGetString": (c_char_p, c_uint),
    "glGetIntegerv": (None, c_uint, POINTER(c_int)),
    "glCheckFramebufferStatus": (c_uint, c_uint),
    "glEnable": (None, c_uint),
    "glDisable": (None, c_uint),
    "glViewport": (None, c_int, c_int, c_int, c_int),
    "glScissor": (None, c_int, c_int, c_int, c_int),
    "glClearColor": (None, c_float, c_float, c_float, c_float),
    "glClearDepthf": (None, c_float),
    "glClearStencil": (None, c_int),
    "glClear": (None, c_uint),
    "glStencilMask": (None, c_uint),
    "glStencilFunc": (None, c_uint, c_int, c_uint),
    "glStencilOp": (None, c_uint, c_uint, c_uint),
    "glCreateShader": (c_uint, c_uint),
    "glShaderSource": (None, c_uint, c_int, POINTER(c_char_p), POINTER(c_int)),
    "glCompileShader": (None, c_uint),
    "glGetShaderiv": (None, c_uint, c_uint, POINTER(c_int)),
    "glGetShaderInfoLog": (None, c_uint, c_int, POINTER(c_int), c_char_p),
    "glDeleteShader": (None, c_uint),
    "glCreateProgram": (c_uint,),
    "glAttachShader": (None, c_uint, c_uint),
    "glBindAttribLocation": (None, c_uint, c_uint, c_char_p),
    "glLinkProgram": (None, c_uint),
    "glGetProgramiv": (None, c_uint, c_uint, POINTER(c_int)),
    "glGetProgramInfoLog": (None, c_uint, c_int, POINTER(c_int), c_char_p),
    "glUseProgram": (None, c_uint),
    "glDeleteProgram": (None, c_uint),
    "glGenBuffers": (None, c_int, POINTER(c_uint)),
    "glBindBuffer": (None, c_uint, c_uint),
    "glBufferData": (None, c_uint, c_ssize_t, c_void_p, c_uint),
    "glDeleteBuffers": (None, c_int, POINTER(c_uint)),
    "glEnableVertexAttribArray": (None, c_uint),
    "glVertexAttribPointer": (None, c_uint, c_int, c_uint, c_ubyte, c_int, c_void_p),
    "glDrawArrays": (None, c_uint, c_int, c_int),
    "glReadPixels": (None, c_int, c_int, c_int, c_int, c_uint, c_uint, c_void_p),
}

VERTEX_SOURCE = b"attribute vec4 position; void main() { gl_Position = position; }"
RED_SOURCE = b"precision mediump float; void main() { gl_FragColor = vec4(1.0, 0.0, 0.0, 1.0); }"
GREEN_SOURCE = b"precision mediump float; void main() { gl_FragColor = vec4(0.0, 1.0, 0.0, 1.0); }"


class Failure(Exception):
    pass


def require(condition, message):
    if not condition:
        raise Failure(message)


def load(library, prototypes, error_name, no_error, check_result):
    """Bind prototypes, checking the API error state after every call."""
    api = ctypes.CDLL(library)
    get_error = getattr(api, error_name)
    get_error.restype, get_error.argtypes = c_uint, []

    def check(result, function, _arguments):
        error = get_error()
        require(error == no_error, f"{function.__name__}: error 0x{error:04x}")
        require(result or not check_result, f"{function.__name__}: returned {result!r}")
        return result

    for name, (result, *arguments) in prototypes.items():
        function = getattr(api, name)
        function.restype, function.argtypes, function.errcheck = result, arguments, check
    return api


def get_int(function, *arguments):
    value = c_int(-1)
    function(*arguments, byref(value))
    return value.value


def attributes(*values):
    return (c_int * (len(values) + 1))(*values, EGL_NONE)


def choose_config(egl, display):
    """eglChooseConfig sizes are minimums, so select an exact match from its results."""
    wanted = {**CONFIG_MASKS, **CONFIG_EXACT}
    request = attributes(*(value for pair in wanted.values() for value in pair))
    count = get_int(egl.eglChooseConfig, display, request, None, 0)
    require(count > 0, "no EGL config satisfies the request")
    configs = (c_void_p * count)()
    count = get_int(egl.eglChooseConfig, display, request, configs, count)
    for config in configs[:count]:
        actual = {name: get_int(egl.eglGetConfigAttrib, display, config, attribute)
                  for name, (attribute, _) in wanted.items()}
        if (all(actual[name] & bits == bits for name, (_, bits) in CONFIG_MASKS.items())
                and all(actual[name] == value for name, (_, value) in CONFIG_EXACT.items())):
            actual["CONFIG_ID"] = get_int(egl.eglGetConfigAttrib, display, config, EGL_CONFIG_ID)
            actual["CONFIG_CAVEAT"] = get_int(egl.eglGetConfigAttrib, display, config, EGL_CONFIG_CAVEAT)
            print("EGL config:", " ".join(f"{name}=0x{value:x}" if name.endswith(("TYPE", "CAVEAT"))
                                          else f"{name}={value}" for name, value in actual.items()))
            return config
    raise Failure(f"none of {count} EGL configs is exactly RGBA8 D24S8 single-sample")


def create_context(egl, cleanup):
    display = egl.eglGetDisplay(None)  # EGL_DEFAULT_DISPLAY
    cleanup.append((egl.eglReleaseThread,))
    major, minor = c_int(), c_int()
    egl.eglInitialize(display, byref(major), byref(minor))
    cleanup.append((egl.eglTerminate, display))
    print("EGL_VENDOR:", egl.eglQueryString(display, EGL_VENDOR).decode(errors="replace"))
    print("EGL_VERSION:", egl.eglQueryString(display, EGL_VERSION).decode(errors="replace"))
    egl.eglBindAPI(EGL_OPENGL_ES_API)
    config = choose_config(egl, display)

    surface = egl.eglCreatePbufferSurface(
        display, config, attributes(EGL_WIDTH, WIDTH, EGL_HEIGHT, HEIGHT))
    cleanup.append((egl.eglDestroySurface, display, surface))
    size = tuple(get_int(egl.eglQuerySurface, display, surface, name) for name in (EGL_WIDTH, EGL_HEIGHT))
    require(size == (WIDTH, HEIGHT), f"pbuffer is {size}, expected {(WIDTH, HEIGHT)}")

    context = egl.eglCreateContext(display, config, None, attributes(EGL_CONTEXT_CLIENT_VERSION, 2))
    cleanup.append((egl.eglDestroyContext, display, context))
    egl.eglMakeCurrent(display, surface, surface, context)
    cleanup.append((egl.eglMakeCurrent, display, None, None, None))


def check_context(gl, renderer):
    strings = {}
    for name, value in (("GL_VENDOR", GL_VENDOR), ("GL_RENDERER", GL_RENDERER), ("GL_VERSION", GL_VERSION)):
        raw = gl.glGetString(value)
        require(raw, f"{name} is missing")
        strings[name] = raw.decode(errors="replace")
        print(f"{name}: {strings[name]}")
    require(renderer.casefold() in strings["GL_RENDERER"].casefold(),
            f"GL_RENDERER {strings['GL_RENDERER']!r} does not contain {renderer!r}")
    require(strings["GL_VERSION"].startswith("OpenGL ES "), "context is not OpenGL ES")

    status = gl.glCheckFramebufferStatus(GL_FRAMEBUFFER)
    require(status == GL_FRAMEBUFFER_COMPLETE, f"framebuffer status 0x{status:04x}")
    actual = {name: get_int(gl.glGetIntegerv, value) for name, (value, _) in FRAMEBUFFER_STATE.items()}
    print("GL framebuffer:", " ".join(f"{name}={value}" for name, value in actual.items()))
    for name, (_, expected) in FRAMEBUFFER_STATE.items():
        require(actual[name] == expected, f"GL_{name} is {actual[name]}, expected {expected}")


def check_built(get_status, get_log, handle, status, label):
    if not get_int(get_status, handle, status):
        log = ctypes.create_string_buffer(4096)
        get_log(handle, len(log), None, log)
        raise Failure(f"{label} failed: {log.value.decode(errors='replace').strip()}")


def create_program(gl, fragment_source, cleanup):
    program = gl.glCreateProgram()
    require(program, "glCreateProgram returned 0")
    cleanup.append((gl.glDeleteProgram, program))
    for kind, source, label in ((GL_VERTEX_SHADER, VERTEX_SOURCE, "vertex shader compile"),
                                (GL_FRAGMENT_SHADER, fragment_source, "fragment shader compile")):
        shader = gl.glCreateShader(kind)
        require(shader, "glCreateShader returned 0")
        cleanup.append((gl.glDeleteShader, shader))
        gl.glShaderSource(shader, 1, (c_char_p * 1)(source), None)
        gl.glCompileShader(shader)
        check_built(gl.glGetShaderiv, gl.glGetShaderInfoLog, shader, GL_COMPILE_STATUS, label)
        gl.glAttachShader(program, shader)
    gl.glBindAttribLocation(program, 0, b"position")
    gl.glLinkProgram(program)
    check_built(gl.glGetProgramiv, gl.glGetProgramInfoLog, program, GL_LINK_STATUS, "program link")
    return program


def quad(right):
    """Two CCW triangles covering NDC x -1..right over the full height."""
    a, b, c, d = (-1, -1, 0, 1), (right, -1, 0, 1), (right, 1, 0, 1), (-1, 1, 0, 1)
    return a + b + c + a + c + d


class Scene:
    def __init__(self, gl, cleanup):
        self.gl = gl
        self.red = create_program(gl, RED_SOURCE, cleanup)
        self.green = create_program(gl, GREEN_SOURCE, cleanup)
        vertices = quad(1) + quad(2 * LEFT / WIDTH - 1)
        data = (c_float * len(vertices))(*vertices)
        buffer = c_uint()
        gl.glGenBuffers(1, byref(buffer))
        cleanup.append((gl.glDeleteBuffers, 1, byref(buffer)))
        gl.glBindBuffer(GL_ARRAY_BUFFER, buffer)
        gl.glBufferData(GL_ARRAY_BUFFER, ctypes.sizeof(data), data, GL_STATIC_DRAW)
        gl.glEnableVertexAttribArray(0)
        gl.glVertexAttribPointer(0, 4, GL_FLOAT, 0, 0, None)
        gl.glViewport(0, 0, WIDTH, HEIGHT)
        for capability in (GL_DITHER, GL_BLEND, GL_DEPTH_TEST, GL_CULL_FACE, GL_SCISSOR_TEST):
            gl.glDisable(capability)

    def reset(self, stencil):
        """Clear every plane to opaque blue and the given stencil, then enable the stencil test."""
        gl = self.gl
        gl.glDisable(GL_STENCIL_TEST)
        gl.glStencilMask(0xFF)
        gl.glClearColor(0, 0, 1, 1)
        gl.glClearDepthf(1)
        gl.glClearStencil(stencil)
        gl.glClear(GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT | GL_STENCIL_BUFFER_BIT)
        gl.glEnable(GL_STENCIL_TEST)

    def draw(self, program, compare, reference, read_mask, write_mask=0, passed=GL_KEEP, left_only=False):
        gl = self.gl
        gl.glStencilFunc(compare, reference, read_mask)
        gl.glStencilMask(write_mask)
        gl.glStencilOp(GL_KEEP, GL_KEEP, passed)
        gl.glUseProgram(program)
        gl.glDrawArrays(GL_TRIANGLES, 6 if left_only else 0, 6)

    def masked_draws(self):
        self.reset(0xA9)
        # Only the low nibble is written: A9 becomes A3, not F3.
        self.draw(self.red, GL_ALWAYS, 0xF3, 0xFF, write_mask=0x0F, passed=GL_REPLACE, left_only=True)
        # The read mask must apply to both operands: 73 & 0F equals A3 & 0F.
        self.draw(self.green, GL_EQUAL, 0x73, 0x0F)
        # Passes only where the first draw ignored its write mask.
        self.draw(self.red, GL_EQUAL, 0xF3, 0xFF)

    def masked_scissored_clear(self):
        gl = self.gl
        self.reset(0xA5)
        gl.glEnable(GL_SCISSOR_TEST)
        gl.glScissor(*SCISSOR)
        gl.glStencilMask(0x0F)
        gl.glClearStencil(0xC9)
        gl.glClear(GL_STENCIL_BUFFER_BIT)  # A5 becomes A9 inside the scissor.
        gl.glDisable(GL_SCISSOR_TEST)
        self.draw(self.green, GL_EQUAL, 0xA9, 0xFF)
        # Passes only where the clear ignored the write mask.
        self.draw(self.red, GL_EQUAL, 0xC9, 0xFF)


def verify(gl, name, is_green):
    """Compare every pixel exactly. Rows run bottom to top, as glReadPixels returns them."""
    size = WIDTH * HEIGHT * 4
    pixels = (c_ubyte * size).from_buffer_copy(b"\x5a" * size)  # Exposes unwritten bytes.
    gl.glReadPixels(0, 0, WIDTH, HEIGHT, GL_RGBA, GL_UNSIGNED_BYTE, pixels)
    image = bytes(pixels)
    actual = [image[offset:offset + 4] for offset in range(0, size, 4)]
    expected = [GREEN if is_green(x, y) else BLUE for y in range(HEIGHT) for x in range(WIDTH)]
    bad = [index for index in range(len(expected)) if actual[index] != expected[index]]
    print(f"{name}: {'FAIL' if bad else 'PASS'} sha256={hashlib.sha256(image).hexdigest()} "
          f"green={actual.count(GREEN)}/{len(actual)} (expected {expected.count(GREEN)}) "
          f"blue={actual.count(BLUE)} red={actual.count(RED)}")
    for index in bad[:8]:
        y, x = divmod(index, WIDTH)
        print(f"  x={x} y={y}: got {actual[index].hex()}, expected {expected[index].hex()}", file=sys.stderr)
    return f"{name}: {len(bad)} of {len(expected)} pixels differ" if bad else None


def run(renderer, cleanup):
    egl = load("libEGL.so.1", EGL_PROTOTYPES, "eglGetError", EGL_SUCCESS, True)
    gl = load("libGLESv2.so.2", GL_PROTOTYPES, "glGetError", 0, False)
    create_context(egl, cleanup)
    check_context(gl, renderer)
    scene = Scene(gl, cleanup)

    scene.masked_draws()
    first = verify(gl, "masked draws", lambda x, y: x < LEFT)
    scene.masked_scissored_clear()
    left, bottom, width, height = SCISSOR
    second = verify(gl, "masked scissored clear",
                    lambda x, y: left <= x < left + width and bottom <= y < bottom + height)
    return [failure for failure in (first, second) if failure]


def nonempty(value):
    if not value.strip():
        raise argparse.ArgumentTypeError("must not be empty")
    return value.strip()


def main():
    parser = argparse.ArgumentParser(description="EGL + GLES2 stencil oracle")
    parser.add_argument("--renderer", required=True, type=nonempty,
                        help="case-insensitive substring that GL_RENDERER must contain")
    options = parser.parse_args()
    sys.stdout.reconfigure(line_buffering=True)
    # The default action ends the process even if a driver call never returns.
    signal.signal(signal.SIGALRM, signal.SIG_DFL)
    signal.alarm(TIMEOUT_SECONDS)

    cleanup, failures = [], []
    try:
        failures += run(options.renderer, cleanup)
    except (Failure, OSError, AttributeError) as error:
        failures.append(str(error))
    finally:
        for function, *arguments in reversed(cleanup):
            try:
                function(*arguments)
            except Failure as error:
                failures.append(f"cleanup: {error}")
    for failure in failures:
        print(f"FAIL: {failure}", file=sys.stderr)
    if not failures:
        print("PASS: android stencil")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
