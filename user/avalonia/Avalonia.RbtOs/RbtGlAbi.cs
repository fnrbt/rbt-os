using System;
using System.Runtime.InteropServices;

namespace Avalonia.RbtOs;

/// <summary>
/// Exact EGL 1.5 constants matching <c>user/gpu-c/include/EGL/egl.h</c>.
/// </summary>
public static class RbtEglConstants
{
    public const uint EGL_FALSE = 0;
    public const uint EGL_TRUE = 1;

    public const int EGL_SUCCESS = 0x3000;
    public const int EGL_NOT_INITIALIZED = 0x3001;
    public const int EGL_BAD_ACCESS = 0x3002;
    public const int EGL_BAD_ALLOC = 0x3003;
    public const int EGL_BAD_ATTRIBUTE = 0x3004;
    public const int EGL_BAD_CONFIG = 0x3005;
    public const int EGL_BAD_CONTEXT = 0x3006;
    public const int EGL_BAD_CURRENT_SURFACE = 0x3007;
    public const int EGL_BAD_DISPLAY = 0x3008;
    public const int EGL_BAD_MATCH = 0x3009;
    public const int EGL_BAD_NATIVE_WINDOW = 0x300B;
    public const int EGL_BAD_PARAMETER = 0x300C;
    public const int EGL_BAD_SURFACE = 0x300D;

    public const int EGL_BUFFER_SIZE = 0x3020;
    public const int EGL_ALPHA_SIZE = 0x3021;
    public const int EGL_BLUE_SIZE = 0x3022;
    public const int EGL_GREEN_SIZE = 0x3023;
    public const int EGL_RED_SIZE = 0x3024;
    public const int EGL_DEPTH_SIZE = 0x3025;
    public const int EGL_STENCIL_SIZE = 0x3026;
    public const int EGL_SURFACE_TYPE = 0x3033;
    public const int EGL_NONE = 0x3038;
    public const int EGL_RENDERABLE_TYPE = 0x3040;
    public const int EGL_PBUFFER_BIT = 0x0001;
    public const int EGL_WINDOW_BIT = 0x0004;
    public const int EGL_OPENGL_ES2_BIT = 0x0004;
    public const int EGL_OPENGL_ES3_BIT = 0x0040;
    public const int EGL_HEIGHT = 0x3056;
    public const int EGL_WIDTH = 0x3057;
    public const int EGL_DRAW = 0x3059;
    public const int EGL_READ = 0x305A;
    public const int EGL_CONTEXT_CLIENT_VERSION = 0x3098;
    public const uint EGL_OPENGL_ES_API = 0x30A0;
}

/// <summary>
/// Exact OpenGL ES 2.0 constants matching <c>user/gpu-c/include/GLES2/gl2.h</c>.
/// </summary>
public static class RbtGl2Constants
{
    public const byte GL_FALSE = 0;
    public const byte GL_TRUE = 1;

    public const uint GL_DEPTH_BUFFER_BIT = 0x00000100;
    public const uint GL_STENCIL_BUFFER_BIT = 0x00000400;
    public const uint GL_COLOR_BUFFER_BIT = 0x00004000;

    public const uint GL_POINTS = 0x0000;
    public const uint GL_LINES = 0x0001;
    public const uint GL_LINE_LOOP = 0x0002;
    public const uint GL_LINE_STRIP = 0x0003;
    public const uint GL_TRIANGLES = 0x0004;
    public const uint GL_TRIANGLE_STRIP = 0x0005;
    public const uint GL_TRIANGLE_FAN = 0x0006;

    public const uint GL_NEVER = 0x0200;
    public const uint GL_LESS = 0x0201;
    public const uint GL_EQUAL = 0x0202;
    public const uint GL_LEQUAL = 0x0203;
    public const uint GL_GREATER = 0x0204;
    public const uint GL_NOTEQUAL = 0x0205;
    public const uint GL_GEQUAL = 0x0206;
    public const uint GL_ALWAYS = 0x0207;

    public const uint GL_FRONT = 0x0404;
    public const uint GL_BACK = 0x0405;
    public const uint GL_FRONT_AND_BACK = 0x0408;
    public const uint GL_CW = 0x0900;
    public const uint GL_CCW = 0x0901;

    public const uint GL_CULL_FACE = 0x0B44;
    public const uint GL_DEPTH_TEST = 0x0B71;
    public const uint GL_SCISSOR_TEST = 0x0C11;
    public const uint GL_BLEND = 0x0BE2;

    public const uint GL_ZERO = 0;
    public const uint GL_ONE = 1;
    public const uint GL_SRC_ALPHA = 0x0302;
    public const uint GL_ONE_MINUS_SRC_ALPHA = 0x0303;
    public const uint GL_DST_ALPHA = 0x0304;
    public const uint GL_ONE_MINUS_DST_ALPHA = 0x0305;

    public const uint GL_FRAMEBUFFER = 0x8D40;
    public const uint GL_COLOR_ATTACHMENT0 = 0x8CE0;
    public const uint GL_DEPTH_ATTACHMENT = 0x8D00;
    public const uint GL_FRAMEBUFFER_COMPLETE = 0x8CD5;

    public const uint GL_NO_ERROR = 0;
    public const uint GL_INVALID_ENUM = 0x0500;
    public const uint GL_INVALID_VALUE = 0x0501;
    public const uint GL_INVALID_OPERATION = 0x0502;
    public const uint GL_OUT_OF_MEMORY = 0x0505;

    public const uint GL_BYTE = 0x1400;
    public const uint GL_UNSIGNED_BYTE = 0x1401;
    public const uint GL_SHORT = 0x1402;
    public const uint GL_UNSIGNED_SHORT = 0x1403;
    public const uint GL_INT = 0x1404;
    public const uint GL_UNSIGNED_INT = 0x1405;
    public const uint GL_FLOAT = 0x1406;

    public const uint GL_RGB = 0x1907;
    public const uint GL_RGBA = 0x1908;
    public const uint GL_BGRA_EXT = 0x80E1;

    public const uint GL_TEXTURE_2D = 0x0DE1;
    public const uint GL_TEXTURE_MAG_FILTER = 0x2800;
    public const uint GL_TEXTURE_MIN_FILTER = 0x2801;
    public const uint GL_TEXTURE_WRAP_S = 0x2802;
    public const uint GL_TEXTURE_WRAP_T = 0x2803;
    public const int GL_NEAREST = 0x2600;
    public const int GL_LINEAR = 0x2601;

    public const uint GL_ARRAY_BUFFER = 0x8892;
    public const uint GL_ELEMENT_ARRAY_BUFFER = 0x8893;
    public const uint GL_STATIC_DRAW = 0x88E4;
    public const uint GL_DYNAMIC_DRAW = 0x88E8;
    public const uint GL_STREAM_DRAW = 0x88E0;

    public const uint GL_FRAGMENT_SHADER = 0x8B30;
    public const uint GL_VERTEX_SHADER = 0x8B31;
    public const uint GL_COMPILE_STATUS = 0x8B81;
    public const uint GL_LINK_STATUS = 0x8B82;
    public const uint GL_INFO_LOG_LENGTH = 0x8B84;
}

/// <summary>
/// Constants matching rbt-os <c>Gpu/1</c> ABI in <c>user/dotnet-pal/rbt_pal.h</c>
/// and <c>user/gpu-c/src/rbt_gles2.c</c>.
/// </summary>
public static class RbtGpuAbi
{
    public const ulong DefaultGpuCap = 11UL;

    // rbt_gles2.c limits cached_pixels to 640x480x4 and MAX_BUF_BYTES to 64 KiB.
    public const int MaxReadbackWidth = 640;
    public const int MaxReadbackHeight = 480;
    public const int MaxBufferBytes = 65536;

    // rbt_pal_gpu_res_t target & format discriminators.
    public const int TargetBuffer = 0;
    public const int TargetTex2d = 2;

    public const int FormatBgra8 = 1;
    public const int FormatRgba8 = 2;
    public const int FormatR8 = 3;
    public const int FormatDepth32F = 4;

    // rbt_pal_gpu_event_t event kinds.
    public const uint EventNone = 0U;
    public const uint EventKey = 1U;
    public const uint EventPointerMove = 2U;
    public const uint EventPointerBtn = 3U;
    public const uint EventCloseRequested = 4U;
    public const uint EventFocus = 5U;
    public const uint EventWheel = 6U;
}

/// <summary>
/// Exact 36-byte <c>rbt_pal_gpu_res_t</c> ABI structure.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RbtGpuRes
{
    public int ClientResId;
    public int Target;
    public int Format;
    public int Bind;
    public int Width;
    public int Height;
    public int ByteSize;
    public int UploadOffset;
    public int UploadBytes;
}

/// <summary>
/// Exact 20-byte <c>rbt_pal_gpu_caps_t</c> ABI structure.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RbtGpuCaps
{
    public uint Ready;
    public uint MaxResources;
    public uint MaxSubmitBytes;
    public uint Width;
    public uint Height;
}

/// <summary>
/// Exact 16-byte <c>rbt_pal_gpu_event_t</c> ABI structure.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RbtGpuEvent
{
    public uint Kind;
    public uint Mods;
    public int Code;
    public int Value;
}

/// <summary>
/// P/Invoke bindings to rbt-os <c>libEGL.so.1</c> (<c>user/gpu-c/src/rbt_egl.c</c>).
/// </summary>
public static unsafe class RbtEglNative
{
    public const string LibraryName = "libEGL.so.1";

    [DllImport(LibraryName, EntryPoint = "eglGetError")]
    public static extern int GetError();

    [DllImport(LibraryName, EntryPoint = "eglGetDisplay")]
    public static extern nint GetDisplay(nint displayId);

    [DllImport(LibraryName, EntryPoint = "eglInitialize")]
    public static extern uint Initialize(nint dpy, out int major, out int minor);

    [DllImport(LibraryName, EntryPoint = "eglTerminate")]
    public static extern uint Terminate(nint dpy);

    [DllImport(LibraryName, EntryPoint = "eglBindAPI")]
    public static extern uint BindAPI(uint api);

    [DllImport(LibraryName, EntryPoint = "eglChooseConfig")]
    public static extern uint ChooseConfig(nint dpy, int* attribList, nint* configs, int configSize, out int numConfig);

    [DllImport(LibraryName, EntryPoint = "eglGetConfigAttrib")]
    public static extern uint GetConfigAttrib(nint dpy, nint config, int attribute, out int value);

    [DllImport(LibraryName, EntryPoint = "eglCreateContext")]
    public static extern nint CreateContext(nint dpy, nint config, nint shareContext, int* attribList);

    [DllImport(LibraryName, EntryPoint = "eglDestroyContext")]
    public static extern uint DestroyContext(nint dpy, nint ctx);

    [DllImport(LibraryName, EntryPoint = "eglCreateWindowSurface")]
    public static extern nint CreateWindowSurface(nint dpy, nint config, nint win, int* attribList);

    [DllImport(LibraryName, EntryPoint = "eglCreatePbufferSurface")]
    public static extern nint CreatePbufferSurface(nint dpy, nint config, int* attribList);

    [DllImport(LibraryName, EntryPoint = "eglDestroySurface")]
    public static extern uint DestroySurface(nint dpy, nint surface);

    [DllImport(LibraryName, EntryPoint = "eglMakeCurrent")]
    public static extern uint MakeCurrent(nint dpy, nint draw, nint read, nint ctx);

    [DllImport(LibraryName, EntryPoint = "eglSwapBuffers")]
    public static extern uint SwapBuffers(nint dpy, nint surface);

    [DllImport(LibraryName, EntryPoint = "eglQuerySurface")]
    public static extern uint QuerySurface(nint dpy, nint surface, int attribute, out int value);
}

/// <summary>
/// P/Invoke bindings to rbt-os <c>libGLESv2.so.2</c> (<c>user/gpu-c/src/rbt_gles2.c</c>).
/// </summary>
public static unsafe class RbtGl2Native
{
    public const string LibraryName = "libGLESv2.so.2";

    [DllImport(LibraryName, EntryPoint = "glGetError")]
    public static extern uint GetError();

    [DllImport(LibraryName, EntryPoint = "glViewport")]
    public static extern void Viewport(int x, int y, int width, int height);

    [DllImport(LibraryName, EntryPoint = "glScissor")]
    public static extern void Scissor(int x, int y, int width, int height);

    [DllImport(LibraryName, EntryPoint = "glClearColor")]
    public static extern void ClearColor(float red, float green, float blue, float alpha);

    [DllImport(LibraryName, EntryPoint = "glClearDepthf")]
    public static extern void ClearDepthf(float d);

    [DllImport(LibraryName, EntryPoint = "glClear")]
    public static extern void Clear(uint mask);

    [DllImport(LibraryName, EntryPoint = "glEnable")]
    public static extern void Enable(uint cap);

    [DllImport(LibraryName, EntryPoint = "glDisable")]
    public static extern void Disable(uint cap);

    [DllImport(LibraryName, EntryPoint = "glDepthFunc")]
    public static extern void DepthFunc(uint func);

    [DllImport(LibraryName, EntryPoint = "glDepthMask")]
    public static extern void DepthMask(byte flag);

    [DllImport(LibraryName, EntryPoint = "glCullFace")]
    public static extern void CullFace(uint mode);

    [DllImport(LibraryName, EntryPoint = "glFrontFace")]
    public static extern void FrontFace(uint mode);

    [DllImport(LibraryName, EntryPoint = "glBlendFunc")]
    public static extern void BlendFunc(uint sfactor, uint dfactor);

    [DllImport(LibraryName, EntryPoint = "glGenBuffers")]
    public static extern void GenBuffers(int n, uint* buffers);

    [DllImport(LibraryName, EntryPoint = "glDeleteBuffers")]
    public static extern void DeleteBuffers(int n, uint* buffers);

    [DllImport(LibraryName, EntryPoint = "glBindBuffer")]
    public static extern void BindBuffer(uint target, uint buffer);

    [DllImport(LibraryName, EntryPoint = "glBufferData")]
    public static extern void BufferData(uint target, nint size, void* data, uint usage);

    [DllImport(LibraryName, EntryPoint = "glCreateShader")]
    public static extern uint CreateShader(uint type);

    [DllImport(LibraryName, EntryPoint = "glDeleteShader")]
    public static extern void DeleteShader(uint shader);

    [DllImport(LibraryName, EntryPoint = "glShaderSource")]
    public static extern void ShaderSource(uint shader, int count, byte** @string, int* length);

    [DllImport(LibraryName, EntryPoint = "glCompileShader")]
    public static extern void CompileShader(uint shader);

    [DllImport(LibraryName, EntryPoint = "glGetShaderiv")]
    public static extern void GetShaderiv(uint shader, uint pname, out int @params);

    [DllImport(LibraryName, EntryPoint = "glGetShaderInfoLog")]
    public static extern void GetShaderInfoLog(uint shader, int bufSize, out int length, byte* infoLog);

    [DllImport(LibraryName, EntryPoint = "glCreateProgram")]
    public static extern uint CreateProgram();

    [DllImport(LibraryName, EntryPoint = "glDeleteProgram")]
    public static extern void DeleteProgram(uint program);

    [DllImport(LibraryName, EntryPoint = "glAttachShader")]
    public static extern void AttachShader(uint program, uint shader);

    [DllImport(LibraryName, EntryPoint = "glLinkProgram")]
    public static extern void LinkProgram(uint program);

    [DllImport(LibraryName, EntryPoint = "glGetProgramiv")]
    public static extern void GetProgramiv(uint program, uint pname, out int @params);

    [DllImport(LibraryName, EntryPoint = "glGetProgramInfoLog")]
    public static extern void GetProgramInfoLog(uint program, int bufSize, out int length, byte* infoLog);

    [DllImport(LibraryName, EntryPoint = "glUseProgram")]
    public static extern void UseProgram(uint program);

    [DllImport(LibraryName, EntryPoint = "glGetUniformLocation")]
    public static extern int GetUniformLocation(uint program, byte* name);

    [DllImport(LibraryName, EntryPoint = "glGetAttribLocation")]
    public static extern int GetAttribLocation(uint program, byte* name);

    [DllImport(LibraryName, EntryPoint = "glBindAttribLocation")]
    public static extern void BindAttribLocation(uint program, uint index, byte* name);

    [DllImport(LibraryName, EntryPoint = "glUniform1f")]
    public static extern void Uniform1f(int location, float v0);

    [DllImport(LibraryName, EntryPoint = "glUniform4f")]
    public static extern void Uniform4f(int location, float v0, float v1, float v2, float v3);

    [DllImport(LibraryName, EntryPoint = "glUniform1i")]
    public static extern void Uniform1i(int location, int v0);

    [DllImport(LibraryName, EntryPoint = "glUniformMatrix4fv")]
    public static extern void UniformMatrix4fv(int location, int count, byte transpose, float* value);

    [DllImport(LibraryName, EntryPoint = "glEnableVertexAttribArray")]
    public static extern void EnableVertexAttribArray(uint index);

    [DllImport(LibraryName, EntryPoint = "glDisableVertexAttribArray")]
    public static extern void DisableVertexAttribArray(uint index);

    [DllImport(LibraryName, EntryPoint = "glVertexAttribPointer")]
    public static extern void VertexAttribPointer(uint index, int size, uint type, byte normalized, int stride, nint pointer);

    [DllImport(LibraryName, EntryPoint = "glDrawArrays")]
    public static extern void DrawArrays(uint mode, int first, int count);

    [DllImport(LibraryName, EntryPoint = "glDrawElements")]
    public static extern void DrawElements(uint mode, int count, uint type, nint indices);

    [DllImport(LibraryName, EntryPoint = "glReadPixels")]
    public static extern void ReadPixels(int x, int y, int width, int height, uint format, uint type, void* pixels);

    [DllImport(LibraryName, EntryPoint = "glFinish")]
    public static extern void Finish();

    [DllImport(LibraryName, EntryPoint = "glFlush")]
    public static extern void Flush();
}

/// <summary>
/// Runtime probe for the rbt-os <c>libEGL.so.1</c> and <c>libGLESv2.so.2</c> (as distinct from
/// host Mesa libraries). By default it looks for the VirGL3D libraries by name; a trusted loader
/// can instead bind the POSIX environment's images with <see cref="BindPosixEnvironment"/>.
/// </summary>
public static class RbtGlProbe
{
    public const string RbtGlesExportMarker = "rbt_gles_set_surface";

    private const string PosixStartExport = "rbt_env_start";

    private static readonly string[] s_eglExports =
    {
        "eglGetDisplay", "eglInitialize", "eglCreatePbufferSurface", "eglMakeCurrent",
    };

    private static readonly string[] s_glesExports =
    {
        "glClearColor", "glClear", "glReadPixels", "glGetError",
    };

    private static readonly object s_bindLock = new object();
    private static volatile bool s_posixBound;

    /// <summary>
    /// Routes this assembly's EGL and GLES imports to already loaded POSIX environment images.
    /// Call once, before any EGL or GLES P/Invoke. The handles are borrowed: the caller keeps
    /// them loaded for the process lifetime and has verified that they form one closure.
    /// </summary>
    /// <exception cref="ArgumentException">The handles are not a root and its two facades.</exception>
    /// <exception cref="InvalidOperationException">The assembly's imports are already bound.</exception>
    public static void BindPosixEnvironment(nint root, nint egl, nint gles)
    {
        lock (s_bindLock)
        {
            if (s_posixBound)
                throw new InvalidOperationException("The POSIX environment is already bound.");

            RequireHandle(root, nameof(root));
            RequireHandle(egl, nameof(egl));
            RequireHandle(gles, nameof(gles));
            if (root == egl || root == gles || egl == gles)
                throw new ArgumentException("The root, EGL and GLES handles must be distinct.");

            // Symbol lookup also searches a library's dependencies, so both facades must
            // reach the root's own entry point.
            nint start = RequireExport(root, PosixStartExport, nameof(root));
            RequireSameStart(egl, start, nameof(egl));
            RequireSameStart(gles, start, nameof(gles));

            // For the same reason, a root exporting these names would hide a wrong facade.
            RejectExports(root, s_eglExports, nameof(root));
            RejectExports(root, s_glesExports, nameof(root));
            foreach (string name in s_eglExports)
                RequireExport(egl, name, nameof(egl));
            foreach (string name in s_glesExports)
                RequireExport(gles, name, nameof(gles));

            // Throws InvalidOperationException if the assembly already has a resolver.
            NativeLibrary.SetDllImportResolver(
                typeof(RbtGlProbe).Assembly,
                (name, _, _) => name switch
                {
                    RbtEglNative.LibraryName => egl,
                    RbtGl2Native.LibraryName => gles,
                    _ => 0,
                });
            s_posixBound = true;
        }
    }

    /// <summary>
    /// Detects the provider only; the caller still has to initialize EGL and create a context.
    /// </summary>
    public static bool TryDetectRbtGles2(out string reason)
    {
        if (s_posixBound)
        {
            reason = "rbt-os POSIX environment EGL + GLES bound by loader (rendering not probed)";
            return true;
        }

        nint glesHandle = 0;
        nint eglHandle = 0;
        try
        {
            if (!NativeLibrary.TryLoad(RbtGl2Native.LibraryName, out glesHandle))
            {
                reason = $"{RbtGl2Native.LibraryName} not found";
                return false;
            }

            // Distinguish rbt-os's VirGL3D libGLESv2.so.2 from any host system Mesa library.
            if (!NativeLibrary.TryGetExport(glesHandle, RbtGlesExportMarker, out _))
            {
                reason = $"{RbtGl2Native.LibraryName} lacks rbt-os export '{RbtGlesExportMarker}'";
                return false;
            }

            if (!NativeLibrary.TryLoad(RbtEglNative.LibraryName, out eglHandle))
            {
                reason = $"{RbtEglNative.LibraryName} not found";
                return false;
            }

            if (!NativeLibrary.TryGetExport(eglHandle, "eglCreatePbufferSurface", out _))
            {
                reason = $"{RbtEglNative.LibraryName} lacks eglCreatePbufferSurface";
                return false;
            }

            reason = "rbt-os libEGL.so.1 + libGLESv2.so.2 available";
            return true;
        }
        finally
        {
            // P/Invoke takes its own references. Free ignores a null handle.
            NativeLibrary.Free(eglHandle);
            NativeLibrary.Free(glesHandle);
        }
    }

    private static void RequireHandle(nint handle, string parameter)
    {
        if (handle == 0)
            throw new ArgumentException("The library handle is null.", parameter);
    }

    private static nint RequireExport(nint library, string name, string parameter)
    {
        if (!NativeLibrary.TryGetExport(library, name, out nint address) || address == 0)
            throw new ArgumentException($"The library lacks export '{name}'.", parameter);
        return address;
    }

    private static void RequireSameStart(nint library, nint start, string parameter)
    {
        if (RequireExport(library, PosixStartExport, parameter) != start)
            throw new ArgumentException(
                $"The library resolves a different '{PosixStartExport}' than the root.", parameter);
    }

    private static void RejectExports(nint library, string[] names, string parameter)
    {
        foreach (string name in names)
        {
            if (NativeLibrary.TryGetExport(library, name, out _))
                throw new ArgumentException($"The root must not export '{name}'.", parameter);
        }
    }
}
