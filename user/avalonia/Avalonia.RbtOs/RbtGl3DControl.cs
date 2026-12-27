using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Avalonia.RbtOs;

/// <summary>
/// Active rendering backend used by <see cref="RbtGl3DControl"/>.
/// </summary>
public enum RbtGl3DBackendKind
{
    HardwareGles2,
    SoftwareFallback
}

/// <summary>
/// Telemetry snapshot published after every rendered 3D frame.
/// </summary>
public readonly record struct RbtGl3DFrameStats(
    long FrameCount,
    double Fps,
    double AngleRadians,
    int Width,
    int Height,
    RbtGl3DBackendKind Backend);

/// <summary>
/// Shared cube vertex/index geometry and MVP matrix math used identically by both the
/// hardware <c>libGLESv2.so.2</c> backend and the pure-managed software fallback.
/// </summary>
public static class RbtGl3DScene
{
    // Interleaved layout matching gles_3d_demo.c: float x, y, z, w, r, g, b, a (32 bytes/vertex).
    public const int FloatsPerVertex = 8;
    public const int VertexStrideBytes = FloatsPerVertex * sizeof(float);

    // 6 distinct face colors (R, G, B) tuned for clear depth readability.
    // Must be declared before CubeVertices so static initialization sees populated colors.
    public static readonly (float R, float G, float B)[] FaceColors =
    {
        (0.22f, 0.74f, 0.97f), // Front:  cyan-blue
        (0.98f, 0.57f, 0.24f), // Back:   amber-orange
        (0.20f, 0.83f, 0.60f), // Right:  emerald
        (0.96f, 0.45f, 0.71f), // Left:   rose
        (0.98f, 0.80f, 0.08f), // Top:    gold
        (0.58f, 0.48f, 0.97f)  // Bottom: indigo
    };

    public static readonly float[] CubeVertices = BuildCubeVertices();

    public static readonly ushort[] CubeTriangleIndices =
    {
        // Front (+Z)
        0, 1, 2, 0, 2, 3,
        // Back (-Z)
        4, 5, 6, 4, 6, 7,
        // Right (+X)
        8, 9, 10, 8, 10, 11,
        // Left (-X)
        12, 13, 14, 12, 14, 15,
        // Top (+Y)
        16, 17, 18, 16, 18, 19,
        // Bottom (-Y)
        20, 21, 22, 20, 22, 23
    };

    // 12 cube edges (24 indices) for GL_LINES wireframe rendering.
    public static readonly ushort[] CubeWireframeIndices =
    {
        0, 1, 1, 2, 2, 3, 3, 0,   // Front
        4, 5, 5, 6, 6, 7, 7, 4,   // Back
        0, 5, 1, 4, 2, 7, 3, 6    // Connecting pillars
    };

    public static void BuildMvp(float angleRadians, float aspect, Span<float> colMajor16)
    {
        if (colMajor16.Length < 16)
            throw new ArgumentException("Destination span must contain at least 16 floats.", nameof(colMajor16));

        var safeAspect = Math.Max(0.25f, aspect);
        var model = Matrix4x4.CreateRotationX(angleRadians * 0.63f) *
                    Matrix4x4.CreateRotationY(angleRadians);
        var view = Matrix4x4.CreateTranslation(0f, 0f, -3.2f);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 4f, safeAspect, 0.1f, 20f);
        var mvp = model * view * proj;

        // System.Numerics.Matrix4x4 is row-major with row vectors (v * M).
        // Transposing into column-major yields the exact GLSL column-vector MVP (uMvp * aPos).
        colMajor16[0] = mvp.M11; colMajor16[1] = mvp.M12; colMajor16[2] = mvp.M13; colMajor16[3] = mvp.M14;
        colMajor16[4] = mvp.M21; colMajor16[5] = mvp.M22; colMajor16[6] = mvp.M23; colMajor16[7] = mvp.M24;
        colMajor16[8] = mvp.M31; colMajor16[9] = mvp.M32; colMajor16[10] = mvp.M33; colMajor16[11] = mvp.M34;
        colMajor16[12] = mvp.M41; colMajor16[13] = mvp.M42; colMajor16[14] = mvp.M43; colMajor16[15] = mvp.M44;
    }

    public static Vector4 TransformClip(ReadOnlySpan<float> colMajor16, float x, float y, float z, float w = 1f) =>
        new(
            colMajor16[0] * x + colMajor16[4] * y + colMajor16[8] * z + colMajor16[12] * w,
            colMajor16[1] * x + colMajor16[5] * y + colMajor16[9] * z + colMajor16[13] * w,
            colMajor16[2] * x + colMajor16[6] * y + colMajor16[10] * z + colMajor16[14] * w,
            colMajor16[3] * x + colMajor16[7] * y + colMajor16[11] * z + colMajor16[15] * w);

    private static float[] BuildCubeVertices()
    {
        const float s = 0.72f;
        var data = new float[24 * FloatsPerVertex];
        int o = 0;

        void Push(float x, float y, float z, (float R, float G, float B) c)
        {
            data[o++] = x; data[o++] = y; data[o++] = z; data[o++] = 1f;
            data[o++] = c.R; data[o++] = c.G; data[o++] = c.B; data[o++] = 1f;
        }

        // Front (+Z)
        var f0 = FaceColors[0];
        Push(-s, -s, s, f0); Push(s, -s, s, f0); Push(s, s, s, f0); Push(-s, s, s, f0);
        // Back (-Z)
        var f1 = FaceColors[1];
        Push(s, -s, -s, f1); Push(-s, -s, -s, f1); Push(-s, s, -s, f1); Push(s, s, -s, f1);
        // Right (+X)
        var f2 = FaceColors[2];
        Push(s, -s, s, f2); Push(s, -s, -s, f2); Push(s, s, -s, f2); Push(s, s, s, f2);
        // Left (-X)
        var f3 = FaceColors[3];
        Push(-s, -s, -s, f3); Push(-s, -s, s, f3); Push(-s, s, s, f3); Push(-s, s, -s, f3);
        // Top (+Y)
        var f4 = FaceColors[4];
        Push(-s, s, s, f4); Push(s, s, s, f4); Push(s, s, -s, f4); Push(-s, s, -s, f4);
        // Bottom (-Y)
        var f5 = FaceColors[5];
        Push(-s, -s, -s, f5); Push(s, -s, -s, f5); Push(s, -s, s, f5); Push(-s, -s, s, f5);

        return data;
    }
}

/// <summary>
/// Backend abstraction enabling hardware <c>libGLESv2.so.2</c> rendering on rbt-os
/// and deterministic pure-managed software rendering on host unit tests.
/// </summary>
public interface IRbtGl3DBackend : IDisposable
{
    RbtGl3DBackendKind BackendKind { get; }
    bool IsInitialized { get; }
    int Width { get; }
    int Height { get; }
    bool Initialize(int width, int height);
    bool Resize(int width, int height);
    void RenderFrame(float angleRadians, bool wireframe, bool useColor, Span<byte> bgraOut, int width, int height);
}

/// <summary>
/// Hardware OpenGL ES 2.0 backend targeting rbt-os <c>libEGL.so.1</c> + <c>libGLESv2.so.2</c>.
/// Renders offscreen to an EGL pbuffer surface and reads back <c>GL_BGRA_EXT</c> pixels into
/// the Avalonia <see cref="WriteableBitmap"/> buffer without disturbing the OS compositor window.
/// </summary>
public sealed unsafe class RbtGles2Backend : IRbtGl3DBackend
{
    // GLSL ES 1.00 shaders intentionally matching the subset compiled by user/gpu-c/src/glsl_tgsi.c.
    private const string VertexShaderSrc =
        "attribute vec4 aPos;\n" +
        "attribute vec4 aCol;\n" +
        "uniform mat4 uMvp;\n" +
        "varying vec4 vCol;\n" +
        "void main() {\n" +
        "  gl_Position = uMvp * aPos;\n" +
        "  vCol = aCol;\n" +
        "}\n";

    private const string FragmentShaderSrc =
        "precision mediump float;\n" +
        "varying vec4 vCol;\n" +
        "uniform vec4 uTint;\n" +
        "void main() {\n" +
        "  gl_FragColor = vCol * uTint;\n" +
        "}\n";

    private nint _display;
    private nint _config;
    private nint _context;
    private nint _surface;
    private uint _program;
    private uint _vs;
    private uint _fs;
    private uint _vbo;
    private uint _triIbo;
    private uint _lineIbo;
    private int _uMvp = -1;
    private int _uTint = -1;
    private int _aPos = -1;
    private int _aCol = -1;
    private int _width;
    private int _height;
    private bool _initialized;

    public RbtGl3DBackendKind BackendKind => RbtGl3DBackendKind.HardwareGles2;
    public bool IsInitialized => _initialized;
    public int Width => _width;
    public int Height => _height;

    public bool Initialize(int width, int height)
    {
        if (_initialized)
            return Resize(width, height);

        if (!RbtGlProbe.TryDetectRbtGles2(out _))
            return false;

        var clampedW = Math.Clamp(width, 16, RbtGpuAbi.MaxReadbackWidth);
        var clampedH = Math.Clamp(height, 16, RbtGpuAbi.MaxReadbackHeight);

        try
        {
            _display = RbtEglNative.GetDisplay(0);
            if (_display == 0 || RbtEglNative.Initialize(_display, out _, out _) == RbtEglConstants.EGL_FALSE)
            {
                Dispose();
                return false;
            }

            _ = RbtEglNative.BindAPI(RbtEglConstants.EGL_OPENGL_ES_API);

            int* cfgAttrs = stackalloc int[]
            {
                RbtEglConstants.EGL_RED_SIZE, 8,
                RbtEglConstants.EGL_GREEN_SIZE, 8,
                RbtEglConstants.EGL_BLUE_SIZE, 8,
                RbtEglConstants.EGL_ALPHA_SIZE, 8,
                RbtEglConstants.EGL_DEPTH_SIZE, 32,
                RbtEglConstants.EGL_SURFACE_TYPE, RbtEglConstants.EGL_PBUFFER_BIT,
                RbtEglConstants.EGL_RENDERABLE_TYPE, RbtEglConstants.EGL_OPENGL_ES2_BIT,
                RbtEglConstants.EGL_NONE
            };

            nint cfg = 0;
            if (RbtEglNative.ChooseConfig(_display, cfgAttrs, &cfg, 1, out var numCfg) == RbtEglConstants.EGL_FALSE ||
                numCfg < 1 || cfg == 0)
            {
                Dispose();
                return false;
            }
            _config = cfg;

            int* ctxAttrs = stackalloc int[]
            {
                RbtEglConstants.EGL_CONTEXT_CLIENT_VERSION, 2,
                RbtEglConstants.EGL_NONE
            };
            _context = RbtEglNative.CreateContext(_display, _config, 0, ctxAttrs);
            if (_context == 0)
            {
                Dispose();
                return false;
            }

            if (!CreateSurface(clampedW, clampedH))
            {
                Dispose();
                return false;
            }

            if (!CreateShadersAndBuffers())
            {
                Dispose();
                return false;
            }

            _initialized = true;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            Dispose();
            return false;
        }
    }

    public bool Resize(int width, int height)
    {
        if (!_initialized)
            return Initialize(width, height);

        var clampedW = Math.Clamp(width, 16, RbtGpuAbi.MaxReadbackWidth);
        var clampedH = Math.Clamp(height, 16, RbtGpuAbi.MaxReadbackHeight);
        if (clampedW == _width && clampedH == _height)
            return true;

        var oldSurface = _surface;
        _surface = 0;
        if (oldSurface != 0)
            _ = RbtEglNative.DestroySurface(_display, oldSurface);

        return CreateSurface(clampedW, clampedH);
    }

    public void RenderFrame(float angleRadians, bool wireframe, bool useColor, Span<byte> bgraOut, int width, int height)
    {
        if (!_initialized || bgraOut.Length < width * height * 4)
            return;

        if (width != _width || height != _height)
        {
            if (!Resize(width, height))
                return;
        }

        Span<float> mvp = stackalloc float[16];
        RbtGl3DScene.BuildMvp(angleRadians, (float)_width / Math.Max(1, _height), mvp);

        RbtGl2Native.Viewport(0, 0, _width, _height);
        RbtGl2Native.Enable(RbtGl2Constants.GL_DEPTH_TEST);
        RbtGl2Native.DepthFunc(RbtGl2Constants.GL_LESS);
        RbtGl2Native.ClearColor(0.06f, 0.09f, 0.16f, 1.0f);
        RbtGl2Native.ClearDepthf(1.0f);
        RbtGl2Native.Clear(RbtGl2Constants.GL_COLOR_BUFFER_BIT | RbtGl2Constants.GL_DEPTH_BUFFER_BIT);

        RbtGl2Native.UseProgram(_program);
        fixed (float* mvpPtr = mvp)
        {
            RbtGl2Native.UniformMatrix4fv(_uMvp, 1, RbtGl2Constants.GL_FALSE, mvpPtr);
        }

        if (useColor)
            RbtGl2Native.Uniform4f(_uTint, 1.0f, 1.0f, 1.0f, 1.0f);
        else
            RbtGl2Native.Uniform4f(_uTint, 0.72f, 0.76f, 0.84f, 1.0f);

        RbtGl2Native.BindBuffer(RbtGl2Constants.GL_ARRAY_BUFFER, _vbo);
        if (_aPos >= 0)
        {
            RbtGl2Native.EnableVertexAttribArray((uint)_aPos);
            RbtGl2Native.VertexAttribPointer((uint)_aPos, 4, RbtGl2Constants.GL_FLOAT, RbtGl2Constants.GL_FALSE, RbtGl3DScene.VertexStrideBytes, 0);
        }
        if (_aCol >= 0)
        {
            RbtGl2Native.EnableVertexAttribArray((uint)_aCol);
            RbtGl2Native.VertexAttribPointer((uint)_aCol, 4, RbtGl2Constants.GL_FLOAT, RbtGl2Constants.GL_FALSE, RbtGl3DScene.VertexStrideBytes, 16);
        }

        if (wireframe)
        {
            RbtGl2Native.BindBuffer(RbtGl2Constants.GL_ELEMENT_ARRAY_BUFFER, _lineIbo);
            RbtGl2Native.DrawElements(RbtGl2Constants.GL_LINES, RbtGl3DScene.CubeWireframeIndices.Length, RbtGl2Constants.GL_UNSIGNED_SHORT, 0);
        }
        else
        {
            RbtGl2Native.BindBuffer(RbtGl2Constants.GL_ELEMENT_ARRAY_BUFFER, _triIbo);
            RbtGl2Native.DrawElements(RbtGl2Constants.GL_TRIANGLES, RbtGl3DScene.CubeTriangleIndices.Length, RbtGl2Constants.GL_UNSIGNED_SHORT, 0);
        }

        RbtGl2Native.Finish();

        fixed (byte* dst = bgraOut)
        {
            RbtGl2Native.ReadPixels(0, 0, _width, _height, RbtGl2Constants.GL_BGRA_EXT, RbtGl2Constants.GL_UNSIGNED_BYTE, dst);
        }
    }

    private bool CreateSurface(int w, int h)
    {
        int* surfAttrs = stackalloc int[]
        {
            RbtEglConstants.EGL_WIDTH, w,
            RbtEglConstants.EGL_HEIGHT, h,
            RbtEglConstants.EGL_NONE
        };
        _surface = RbtEglNative.CreatePbufferSurface(_display, _config, surfAttrs);
        if (_surface == 0)
            return false;

        if (RbtEglNative.MakeCurrent(_display, _surface, _surface, _context) == RbtEglConstants.EGL_FALSE)
        {
            _ = RbtEglNative.DestroySurface(_display, _surface);
            _surface = 0;
            return false;
        }

        _width = w;
        _height = h;
        return true;
    }

    private bool CreateShadersAndBuffers()
    {
        _vs = CompileShader(RbtGl2Constants.GL_VERTEX_SHADER, VertexShaderSrc);
        _fs = CompileShader(RbtGl2Constants.GL_FRAGMENT_SHADER, FragmentShaderSrc);
        if (_vs == 0 || _fs == 0)
            return false;

        _program = RbtGl2Native.CreateProgram();
        RbtGl2Native.AttachShader(_program, _vs);
        RbtGl2Native.AttachShader(_program, _fs);
        RbtGl2Native.LinkProgram(_program);
        RbtGl2Native.GetProgramiv(_program, RbtGl2Constants.GL_LINK_STATUS, out var linked);
        if (linked == 0)
            return false;

        _uMvp = GetUniformLocation("uMvp");
        _uTint = GetUniformLocation("uTint");
        _aPos = GetAttribLocation("aPos");
        _aCol = GetAttribLocation("aCol");

        uint* ids = stackalloc uint[3];
        RbtGl2Native.GenBuffers(3, ids);
        _vbo = ids[0];
        _triIbo = ids[1];
        _lineIbo = ids[2];

        fixed (float* vPtr = RbtGl3DScene.CubeVertices)
        {
            RbtGl2Native.BindBuffer(RbtGl2Constants.GL_ARRAY_BUFFER, _vbo);
            RbtGl2Native.BufferData(
                RbtGl2Constants.GL_ARRAY_BUFFER,
                RbtGl3DScene.CubeVertices.Length * sizeof(float),
                vPtr,
                RbtGl2Constants.GL_STATIC_DRAW);
        }

        fixed (ushort* tPtr = RbtGl3DScene.CubeTriangleIndices)
        {
            RbtGl2Native.BindBuffer(RbtGl2Constants.GL_ELEMENT_ARRAY_BUFFER, _triIbo);
            RbtGl2Native.BufferData(
                RbtGl2Constants.GL_ELEMENT_ARRAY_BUFFER,
                RbtGl3DScene.CubeTriangleIndices.Length * sizeof(ushort),
                tPtr,
                RbtGl2Constants.GL_STATIC_DRAW);
        }

        fixed (ushort* lPtr = RbtGl3DScene.CubeWireframeIndices)
        {
            RbtGl2Native.BindBuffer(RbtGl2Constants.GL_ELEMENT_ARRAY_BUFFER, _lineIbo);
            RbtGl2Native.BufferData(
                RbtGl2Constants.GL_ELEMENT_ARRAY_BUFFER,
                RbtGl3DScene.CubeWireframeIndices.Length * sizeof(ushort),
                lPtr,
                RbtGl2Constants.GL_STATIC_DRAW);
        }

        return true;
    }

    private static uint CompileShader(uint type, string source)
    {
        var shader = RbtGl2Native.CreateShader(type);
        if (shader == 0)
            return 0;

        var utf8 = Encoding.ASCII.GetBytes(source + '\0');
        fixed (byte* srcPtr = utf8)
        {
            byte* p = srcPtr;
            RbtGl2Native.ShaderSource(shader, 1, &p, null);
        }

        RbtGl2Native.CompileShader(shader);
        RbtGl2Native.GetShaderiv(shader, RbtGl2Constants.GL_COMPILE_STATUS, out var ok);
        if (ok == 0)
        {
            RbtGl2Native.DeleteShader(shader);
            return 0;
        }
        return shader;
    }

    private int GetUniformLocation(string name)
    {
        var bytes = Encoding.ASCII.GetBytes(name + '\0');
        fixed (byte* ptr = bytes)
            return RbtGl2Native.GetUniformLocation(_program, ptr);
    }

    private int GetAttribLocation(string name)
    {
        var bytes = Encoding.ASCII.GetBytes(name + '\0');
        fixed (byte* ptr = bytes)
            return RbtGl2Native.GetAttribLocation(_program, ptr);
    }

    public void Dispose()
    {
        if (!_initialized && _display == 0)
            return;

        _initialized = false;
        try
        {
            if (_vbo != 0 || _triIbo != 0 || _lineIbo != 0)
            {
                uint* ids = stackalloc uint[] { _vbo, _triIbo, _lineIbo };
                RbtGl2Native.DeleteBuffers(3, ids);
                _vbo = _triIbo = _lineIbo = 0;
            }
            if (_program != 0) { RbtGl2Native.DeleteProgram(_program); _program = 0; }
            if (_fs != 0) { RbtGl2Native.DeleteShader(_fs); _fs = 0; }
            if (_vs != 0) { RbtGl2Native.DeleteShader(_vs); _vs = 0; }
            if (_display != 0)
            {
                if (_surface != 0) { _ = RbtEglNative.DestroySurface(_display, _surface); _surface = 0; }
                if (_context != 0) { _ = RbtEglNative.DestroyContext(_display, _context); _context = 0; }
                _ = RbtEglNative.Terminate(_display);
                _display = 0;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _display = 0;
            _surface = 0;
            _context = 0;
        }
    }
}

/// <summary>
/// Pure-managed software 3D rasterizer fallback used automatically when rbt-os
/// <c>libGLESv2.so.2</c> is absent (for example during host unit tests).
/// Uses the exact same cube geometry and MVP matrix math as <see cref="RbtGles2Backend"/>.
/// </summary>
public sealed class RbtGl3DSoftwareBackend : IRbtGl3DBackend
{
    private float[] _zBuffer = Array.Empty<float>();
    private int _width;
    private int _height;
    private bool _initialized;

    public RbtGl3DBackendKind BackendKind => RbtGl3DBackendKind.SoftwareFallback;
    public bool IsInitialized => _initialized;
    public int Width => _width;
    public int Height => _height;

    public bool Initialize(int width, int height)
    {
        return Resize(width, height);
    }

    public bool Resize(int width, int height)
    {
        var w = Math.Clamp(width, 16, RbtGpuAbi.MaxReadbackWidth);
        var h = Math.Clamp(height, 16, RbtGpuAbi.MaxReadbackHeight);
        if (_initialized && w == _width && h == _height)
            return true;

        _width = w;
        _height = h;
        _zBuffer = new float[w * h];
        _initialized = true;
        return true;
    }

    public void RenderFrame(float angleRadians, bool wireframe, bool useColor, Span<byte> bgraOut, int width, int height)
    {
        if (!_initialized)
            Initialize(width, height);

        if (width != _width || height != _height)
            Resize(width, height);

        var w = _width;
        var h = _height;
        if (bgraOut.Length < w * h * 4)
            return;

        Array.Fill(_zBuffer, 1.0f);

        // Background gradient (dark slate blue) matching hardware clear aesthetics.
        for (var y = 0; y < h; y++)
        {
            var t = (float)y / Math.Max(1, h - 1);
            var r = (byte)(14 + t * 14);
            var g = (byte)(21 + t * 22);
            var b = (byte)(38 + t * 30);
            var row = y * w * 4;
            for (var x = 0; x < w; x++)
            {
                var i = row + x * 4;
                bgraOut[i] = b;
                bgraOut[i + 1] = g;
                bgraOut[i + 2] = r;
                bgraOut[i + 3] = 255;
            }
        }

        // Subtle reference grid lines on the viewport.
        const byte gridB = 64, gridG = 48, gridR = 34;
        for (var gx = 32; gx < w; gx += 32)
        {
            for (var gy = 0; gy < h; gy += 2)
                BlendPixel(bgraOut, w, h, gx, gy, gridR, gridG, gridB);
        }
        for (var gy = 32; gy < h; gy += 32)
        {
            for (var gx = 0; gx < w; gx += 2)
                BlendPixel(bgraOut, w, h, gx, gy, gridR, gridG, gridB);
        }

        Span<float> mvp = stackalloc float[16];
        RbtGl3DScene.BuildMvp(angleRadians, (float)w / Math.Max(1, h), mvp);

        var verts = RbtGl3DScene.CubeVertices;
        Span<Vector3> screenPos = stackalloc Vector3[24];
        Span<Vector3> vertCol = stackalloc Vector3[24];

        for (var i = 0; i < 24; i++)
        {
            var o = i * RbtGl3DScene.FloatsPerVertex;
            var clip = RbtGl3DScene.TransformClip(mvp, verts[o], verts[o + 1], verts[o + 2], verts[o + 3]);
            var invW = clip.W > 1e-4f ? 1f / clip.W : 1f;
            var ndcX = clip.X * invW;
            var ndcY = clip.Y * invW;
            var ndcZ = clip.Z * invW;
            screenPos[i] = new Vector3(
                (ndcX * 0.5f + 0.5f) * (w - 1),
                (1f - (ndcY * 0.5f + 0.5f)) * (h - 1),
                ndcZ * 0.5f + 0.5f);
            vertCol[i] = new Vector3(verts[o + 4], verts[o + 5], verts[o + 6]);
        }

        if (wireframe)
        {
            var lines = RbtGl3DScene.CubeWireframeIndices;
            for (var i = 0; i + 1 < lines.Length; i += 2)
            {
                var p0 = screenPos[lines[i]];
                var p1 = screenPos[lines[i + 1]];
                var cr = useColor ? (byte)56 : (byte)226;
                var cg = useColor ? (byte)189 : (byte)232;
                var cb = useColor ? (byte)248 : (byte)240;
                DrawLine(bgraOut, w, h, p0, p1, cr, cg, cb);
            }
            return;
        }

        var tris = RbtGl3DScene.CubeTriangleIndices;
        var lightDir = Vector3.Normalize(new Vector3(0.45f, 0.72f, 0.90f));
        for (var i = 0; i + 2 < tris.Length; i += 3)
        {
            var i0 = tris[i];
            var i1 = tris[i + 1];
            var i2 = tris[i + 2];
            var p0 = screenPos[i0];
            var p1 = screenPos[i1];
            var p2 = screenPos[i2];

            // Simple screen-space normal/shading approximation from rotated face corners.
            var e1 = new Vector3(p1.X - p0.X, -(p1.Y - p0.Y), -(p1.Z - p0.Z) * w);
            var e2 = new Vector3(p2.X - p0.X, -(p2.Y - p0.Y), -(p2.Z - p0.Z) * w);
            var nrm = Vector3.Cross(e1, e2);
            var nLen = nrm.Length();
            if (nLen < 1e-4f)
                continue;
            nrm /= nLen;
            // Cull back faces (CCW winding in right-handed NDC).
            if (nrm.Z <= 0f)
                continue;

            var diffuse = 0.35f + 0.65f * Math.Clamp(Vector3.Dot(nrm, lightDir), 0f, 1f);
            var baseCol = vertCol[i0];
            byte cr, cg, cb;
            if (useColor)
            {
                cr = (byte)Math.Clamp(baseCol.X * diffuse * 255f, 0f, 255f);
                cg = (byte)Math.Clamp(baseCol.Y * diffuse * 255f, 0f, 255f);
                cb = (byte)Math.Clamp(baseCol.Z * diffuse * 255f, 0f, 255f);
            }
            else
            {
                var lum = (byte)Math.Clamp((0.28f + 0.66f * diffuse) * 255f, 0f, 255f);
                cr = lum;
                cg = (byte)Math.Min(255, lum + 6);
                cb = (byte)Math.Min(255, lum + 16);
            }

            FillTriangle(bgraOut, w, h, p0, p1, p2, cr, cg, cb);
        }
    }

    private void FillTriangle(Span<byte> bgra, int w, int h, Vector3 p0, Vector3 p1, Vector3 p2, byte r, byte g, byte b)
    {
        var minX = Math.Clamp((int)MathF.Floor(MathF.Min(p0.X, MathF.Min(p1.X, p2.X))), 0, w - 1);
        var maxX = Math.Clamp((int)MathF.Ceiling(MathF.Max(p0.X, MathF.Max(p1.X, p2.X))), 0, w - 1);
        var minY = Math.Clamp((int)MathF.Floor(MathF.Min(p0.Y, MathF.Min(p1.Y, p2.Y))), 0, h - 1);
        var maxY = Math.Clamp((int)MathF.Ceiling(MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y))), 0, h - 1);

        var area = Edge(p0.X, p0.Y, p1.X, p1.Y, p2.X, p2.Y);
        if (MathF.Abs(area) < 1e-4f)
            return;
        var invArea = 1f / area;

        for (var y = minY; y <= maxY; y++)
        {
            var py = y + 0.5f;
            var rowIdx = y * w;
            for (var x = minX; x <= maxX; x++)
            {
                var px = x + 0.5f;
                var w0 = Edge(p1.X, p1.Y, p2.X, p2.Y, px, py) * invArea;
                var w1 = Edge(p2.X, p2.Y, p0.X, p0.Y, px, py) * invArea;
                var w2 = 1f - w0 - w1;
                if (w0 < 0f || w1 < 0f || w2 < 0f)
                    continue;

                var z = w0 * p0.Z + w1 * p1.Z + w2 * p2.Z;
                var zIdx = rowIdx + x;
                if (z >= _zBuffer[zIdx] || z < 0f || z > 1f)
                    continue;

                _zBuffer[zIdx] = z;
                var o = zIdx * 4;
                bgra[o] = b;
                bgra[o + 1] = g;
                bgra[o + 2] = r;
                bgra[o + 3] = 255;
            }
        }
    }

    private void DrawLine(Span<byte> bgra, int w, int h, Vector3 p0, Vector3 p1, byte r, byte g, byte b)
    {
        var x0 = (int)MathF.Round(p0.X);
        var y0 = (int)MathF.Round(p0.Y);
        var x1 = (int)MathF.Round(p1.X);
        var y1 = (int)MathF.Round(p1.Y);
        var dx = Math.Abs(x1 - x0);
        var dy = -Math.Abs(y1 - y0);
        var sx = x0 < x1 ? 1 : -1;
        var sy = y0 < y1 ? 1 : -1;
        var err = dx + dy;

        for (var step = 0; step < w + h + 4; step++)
        {
            if ((uint)x0 < (uint)w && (uint)y0 < (uint)h)
            {
                var o = (y0 * w + x0) * 4;
                bgra[o] = b;
                bgra[o + 1] = g;
                bgra[o + 2] = r;
                bgra[o + 3] = 255;
                // Slightly thicken wireframe stroke for crisp visibility.
                if (x0 + 1 < w)
                {
                    var o2 = o + 4;
                    bgra[o2] = b;
                    bgra[o2 + 1] = g;
                    bgra[o2 + 2] = r;
                    bgra[o2 + 3] = 255;
                }
            }
            if (x0 == x1 && y0 == y1)
                break;
            var e2 = 2 * err;
            if (e2 >= dy) { err += dy; x0 += sx; }
            if (e2 <= dx) { err += dx; y0 += sy; }
        }
    }

    private static float Edge(float ax, float ay, float bx, float by, float px, float py) =>
        (px - ax) * (by - ay) - (py - ay) * (bx - ax);

    private static void BlendPixel(Span<byte> bgra, int w, int h, int x, int y, byte r, byte g, byte b)
    {
        if ((uint)x >= (uint)w || (uint)y >= (uint)h)
            return;
        var o = (y * w + x) * 4;
        bgra[o] = (byte)((bgra[o] * 3 + b) >> 2);
        bgra[o + 1] = (byte)((bgra[o + 1] * 3 + g) >> 2);
        bgra[o + 2] = (byte)((bgra[o + 2] * 3 + r) >> 2);
    }

    public void Dispose()
    {
        _initialized = false;
        _zBuffer = Array.Empty<float>();
        _width = 0;
        _height = 0;
    }
}

/// <summary>
/// Hardware-accelerated 3D viewport <see cref="Control"/> for Avalonia on rbt-os.
/// Targets rbt-os <c>libEGL.so.1</c> + <c>libGLESv2.so.2</c> via P/Invoke when available,
/// and seamlessly falls back to <see cref="RbtGl3DSoftwareBackend"/> when absent.
/// </summary>
public sealed class RbtGl3DControl : Control
{
    public static readonly StyledProperty<double> RotationSpeedProperty =
        AvaloniaProperty.Register<RbtGl3DControl, double>(nameof(RotationSpeed), 1.2);

    public static readonly StyledProperty<bool> WireframeProperty =
        AvaloniaProperty.Register<RbtGl3DControl, bool>(nameof(Wireframe), false);

    public static readonly StyledProperty<bool> ColorEnabledProperty =
        AvaloniaProperty.Register<RbtGl3DControl, bool>(nameof(ColorEnabled), true);

    public static readonly StyledProperty<bool> AutoAnimateProperty =
        AvaloniaProperty.Register<RbtGl3DControl, bool>(nameof(AutoAnimate), true);

    private IRbtGl3DBackend? _backend;
    private WriteableBitmap? _bitmap;
    private byte[] _pixelBuffer = Array.Empty<byte>();
    private int _renderWidth;
    private int _renderHeight;
    private double _angleRadians = 0.45;
    private long _frameCount;
    private double _currentFps;
    private readonly Stopwatch _fpsWatch = new();
    private long _fpsWindowFrames;
    private DispatcherTimer? _animTimer;
    private bool _disposed;

    public RbtGl3DControl() : this(forceSoftwareFallback: false) { }

    public RbtGl3DControl(bool forceSoftwareFallback)
    {
        ForceSoftwareFallback = forceSoftwareFallback;
        ClipToBounds = true;
    }

    public bool ForceSoftwareFallback { get; }

    public double RotationSpeed
    {
        get => GetValue(RotationSpeedProperty);
        set => SetValue(RotationSpeedProperty, value);
    }

    public bool Wireframe
    {
        get => GetValue(WireframeProperty);
        set => SetValue(WireframeProperty, value);
    }

    public bool ColorEnabled
    {
        get => GetValue(ColorEnabledProperty);
        set => SetValue(ColorEnabledProperty, value);
    }

    public bool AutoAnimate
    {
        get => GetValue(AutoAnimateProperty);
        set => SetValue(AutoAnimateProperty, value);
    }

    public RbtGl3DBackendKind BackendKind => _backend?.BackendKind ?? RbtGl3DBackendKind.SoftwareFallback;
    public bool IsBackendInitialized => _backend?.IsInitialized ?? false;
    public long FrameCount => _frameCount;
    public double CurrentFps => _currentFps;
    public double CurrentAngle => _angleRadians;
    public int LastFrameWidth => _renderWidth;
    public int LastFrameHeight => _renderHeight;

    public RbtGl3DFrameStats LastFrameStats =>
        new(_frameCount, _currentFps, _angleRadians, _renderWidth, _renderHeight, BackendKind);

    public event EventHandler<RbtGl3DFrameStats>? FrameRendered;

    static RbtGl3DControl()
    {
        WireframeProperty.Changed.AddClassHandler<RbtGl3DControl>((c, _) => c.OnRenderParameterChanged());
        ColorEnabledProperty.Changed.AddClassHandler<RbtGl3DControl>((c, _) => c.OnRenderParameterChanged());
        AutoAnimateProperty.Changed.AddClassHandler<RbtGl3DControl>((c, _) => c.UpdateTimerState());
    }

    private void OnRenderParameterChanged()
    {
        if (!_disposed && _frameCount > 0)
            RenderOneFrame(0.0);
    }

    public bool EnsureBackendInitialized(int width = 320, int height = 240)
    {
        if (_disposed)
            return false;

        var clampedW = Math.Clamp(width, 64, RbtGpuAbi.MaxReadbackWidth);
        var clampedH = Math.Clamp(height, 64, RbtGpuAbi.MaxReadbackHeight);

        if (_backend is { IsInitialized: true })
            return _backend.Resize(clampedW, clampedH);

        if (!ForceSoftwareFallback)
        {
            var gles = new RbtGles2Backend();
            if (gles.Initialize(clampedW, clampedH))
            {
                _backend = gles;
                return true;
            }
            gles.Dispose();
        }

        var soft = new RbtGl3DSoftwareBackend();
        if (soft.Initialize(clampedW, clampedH))
        {
            _backend = soft;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Advances the rotation simulation by <paramref name="deltaSeconds"/> and renders a frame.
    /// Useful for both the animation loop and deterministic unit testing.
    /// </summary>
    public RbtGl3DFrameStats AdvanceFrame(double deltaSeconds)
    {
        if (_disposed)
            return LastFrameStats;

        return RenderOneFrame(Math.Max(0.0, deltaSeconds));
    }

    /// <summary>
    /// Returns a copy of the most recently rendered <c>Bgra8888</c> frame buffer.
    /// </summary>
    public byte[] SnapshotLastFrame()
    {
        var copy = new byte[_pixelBuffer.Length];
        Buffer.BlockCopy(_pixelBuffer, 0, copy, 0, _pixelBuffer.Length);
        return copy;
    }

    public void DisposeBackend()
    {
        StopTimer();
        _bitmap?.Dispose();
        _bitmap = null;
        _backend?.Dispose();
        _backend = null;
        _pixelBuffer = Array.Empty<byte>();
        _renderWidth = 0;
        _renderHeight = 0;
        _disposed = true;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _disposed = false;
        var target = ResolveTargetSize();
        EnsureBackendInitialized(target.Width, target.Height);
        UpdateTimerState();
        if (_frameCount == 0)
            RenderOneFrame(0.0);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopTimer();
        base.OnDetachedFromVisualTree(e);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_disposed)
            return;

        if (_bitmap == null || _frameCount == 0)
            RenderOneFrame(0.0);

        if (_bitmap != null)
        {
            var dest = new Rect(0, 0, Math.Max(1, Bounds.Width), Math.Max(1, Bounds.Height));
            context.DrawImage(_bitmap, new Rect(0, 0, _bitmap.PixelSize.Width, _bitmap.PixelSize.Height), dest);
        }
    }

    private (int Width, int Height) ResolveTargetSize()
    {
        var w = Bounds.Width >= 64 ? (int)Math.Round(Bounds.Width) : 320;
        var h = Bounds.Height >= 64 ? (int)Math.Round(Bounds.Height) : 240;
        return (Math.Clamp(w, 64, RbtGpuAbi.MaxReadbackWidth), Math.Clamp(h, 64, RbtGpuAbi.MaxReadbackHeight));
    }

    private RbtGl3DFrameStats RenderOneFrame(double deltaSeconds)
    {
        var (w, h) = ResolveTargetSize();
        if (!EnsureBackendInitialized(w, h) || _backend == null)
            return LastFrameStats;

        _angleRadians += RotationSpeed * deltaSeconds;
        var byteLen = checked(w * h * 4);
        if (_pixelBuffer.Length != byteLen || _renderWidth != w || _renderHeight != h)
        {
            _pixelBuffer = new byte[byteLen];
            _renderWidth = w;
            _renderHeight = h;
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(
                new PixelSize(w, h),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Opaque);
        }

        _backend.RenderFrame((float)_angleRadians, Wireframe, ColorEnabled, _pixelBuffer, w, h);

        if (_bitmap != null)
        {
            using var fb = _bitmap.Lock();
            var srcRowBytes = w * 4;
            for (var y = 0; y < h; y++)
            {
                Marshal.Copy(_pixelBuffer, y * srcRowBytes, fb.Address + y * fb.RowBytes, srcRowBytes);
            }
        }

        _frameCount++;
        if (!_fpsWatch.IsRunning)
            _fpsWatch.Start();

        _fpsWindowFrames++;
        var elapsedSec = _fpsWatch.Elapsed.TotalSeconds;
        if (elapsedSec >= 0.25)
        {
            _currentFps = _fpsWindowFrames / elapsedSec;
            _fpsWindowFrames = 0;
            _fpsWatch.Restart();
        }
        else if (deltaSeconds > 1e-6)
        {
            _currentFps = 1.0 / deltaSeconds;
        }

        var stats = LastFrameStats;
        FrameRendered?.Invoke(this, stats);
        InvalidateVisual();
        return stats;
    }

    private void UpdateTimerState()
    {
        if (AutoAnimate && !_disposed)
        {
            if (_animTimer == null)
            {
                _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
                _animTimer.Tick += (_, _) => RenderOneFrame(1.0 / 60.0);
            }
            if (!_animTimer.IsEnabled)
                _animTimer.Start();
        }
        else
        {
            StopTimer();
        }
    }

    private void StopTimer()
    {
        if (_animTimer != null)
        {
            _animTimer.Stop();
            _animTimer = null;
        }
    }
}
