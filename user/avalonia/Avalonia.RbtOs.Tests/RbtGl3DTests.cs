using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.RbtOs;
using AvaloniaRbtDemo;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Avalonia.RbtOs.Tests;

public sealed class RbtGl3DTests
{
    [Fact]
    public void GpuAndEglGl2Abi_StructsAndConstantsMatchHeaders()
    {
        // Matches user/dotnet-pal/rbt_pal.h _Static_assert checks
        Assert.Equal(36, Marshal.SizeOf<RbtGpuRes>());
        Assert.Equal(0, Marshal.OffsetOf<RbtGpuRes>(nameof(RbtGpuRes.ClientResId)).ToInt32());
        Assert.Equal(4, Marshal.OffsetOf<RbtGpuRes>(nameof(RbtGpuRes.Target)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<RbtGpuRes>(nameof(RbtGpuRes.Format)).ToInt32());
        Assert.Equal(12, Marshal.OffsetOf<RbtGpuRes>(nameof(RbtGpuRes.Bind)).ToInt32());
        Assert.Equal(16, Marshal.OffsetOf<RbtGpuRes>(nameof(RbtGpuRes.Width)).ToInt32());
        Assert.Equal(20, Marshal.OffsetOf<RbtGpuRes>(nameof(RbtGpuRes.Height)).ToInt32());
        Assert.Equal(24, Marshal.OffsetOf<RbtGpuRes>(nameof(RbtGpuRes.ByteSize)).ToInt32());
        Assert.Equal(28, Marshal.OffsetOf<RbtGpuRes>(nameof(RbtGpuRes.UploadOffset)).ToInt32());
        Assert.Equal(32, Marshal.OffsetOf<RbtGpuRes>(nameof(RbtGpuRes.UploadBytes)).ToInt32());

        Assert.Equal(20, Marshal.SizeOf<RbtGpuCaps>());
        Assert.Equal(16, Marshal.SizeOf<RbtGpuEvent>());

        Assert.Equal(11UL, RbtGpuAbi.DefaultGpuCap);
        Assert.Equal(640, RbtGpuAbi.MaxReadbackWidth);
        Assert.Equal(480, RbtGpuAbi.MaxReadbackHeight);
        Assert.Equal(65536, RbtGpuAbi.MaxBufferBytes);

        // EGL constants from include/EGL/egl.h
        Assert.Equal(0x3000, RbtEglConstants.EGL_SUCCESS);
        Assert.Equal(0x3038, RbtEglConstants.EGL_NONE);
        Assert.Equal(0x3098, RbtEglConstants.EGL_CONTEXT_CLIENT_VERSION);
        Assert.Equal(0x30A0u, RbtEglConstants.EGL_OPENGL_ES_API);
        Assert.Equal(0x0001, RbtEglConstants.EGL_PBUFFER_BIT);
        Assert.Equal(0x0004, RbtEglConstants.EGL_OPENGL_ES2_BIT);

        // GLES2 constants from include/GLES2/gl2.h
        Assert.Equal(0x0001u, RbtGl2Constants.GL_LINES);
        Assert.Equal(0x0004u, RbtGl2Constants.GL_TRIANGLES);
        Assert.Equal(0x0B71u, RbtGl2Constants.GL_DEPTH_TEST);
        Assert.Equal(0x0201u, RbtGl2Constants.GL_LESS);
        Assert.Equal(0x1403u, RbtGl2Constants.GL_UNSIGNED_SHORT);
        Assert.Equal(0x1406u, RbtGl2Constants.GL_FLOAT);
        Assert.Equal(0x1908u, RbtGl2Constants.GL_RGBA);
        Assert.Equal(0x80E1u, RbtGl2Constants.GL_BGRA_EXT);
        Assert.Equal(0x8B31u, RbtGl2Constants.GL_VERTEX_SHADER);
        Assert.Equal(0x8B30u, RbtGl2Constants.GL_FRAGMENT_SHADER);
    }

    [Fact]
    public void GlAndEglPInvokeBindings_DeclareExactNativeLibrariesAndEntryPoints()
    {
        var expectedEgl = new[]
        {
            "eglGetError", "eglGetDisplay", "eglInitialize", "eglTerminate", "eglBindAPI",
            "eglChooseConfig", "eglGetConfigAttrib", "eglCreateContext", "eglDestroyContext",
            "eglCreateWindowSurface", "eglCreatePbufferSurface", "eglDestroySurface",
            "eglMakeCurrent", "eglSwapBuffers", "eglQuerySurface"
        };
        var eglAttrs = typeof(RbtEglNative)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Select(m => m.GetCustomAttribute<DllImportAttribute>())
            .Where(a => a != null)
            .Cast<DllImportAttribute>()
            .ToArray();

        Assert.All(eglAttrs, a => Assert.Equal("libEGL.so.1", a.Value));
        foreach (var entry in expectedEgl)
            Assert.Contains(eglAttrs, a => a.EntryPoint == entry);

        var expectedGl = new[]
        {
            "glGetError", "glViewport", "glClearColor", "glClearDepthf", "glClear",
            "glEnable", "glDisable", "glDepthFunc", "glGenBuffers", "glDeleteBuffers",
            "glBindBuffer", "glBufferData", "glCreateShader", "glDeleteShader",
            "glShaderSource", "glCompileShader", "glGetShaderiv", "glCreateProgram",
            "glDeleteProgram", "glAttachShader", "glLinkProgram", "glGetProgramiv",
            "glUseProgram", "glGetUniformLocation", "glGetAttribLocation",
            "glUniform4f", "glUniformMatrix4fv", "glEnableVertexAttribArray",
            "glVertexAttribPointer", "glDrawArrays", "glDrawElements",
            "glReadPixels", "glFinish", "glFlush"
        };
        var glAttrs = typeof(RbtGl2Native)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Select(m => m.GetCustomAttribute<DllImportAttribute>())
            .Where(a => a != null)
            .Cast<DllImportAttribute>()
            .ToArray();

        Assert.All(glAttrs, a => Assert.Equal("libGLESv2.so.2", a.Value));
        foreach (var entry in expectedGl)
            Assert.Contains(glAttrs, a => a.EntryPoint == entry);
    }

    [Fact]
    public void Gles2Backend_GracefullyFallsBackWhenRbtOsGlesAbsentOnHost()
    {
        var detected = RbtGlProbe.TryDetectRbtGles2(out var reason);
        Assert.False(string.IsNullOrWhiteSpace(reason));

        if (!detected)
        {
            using var hw = new RbtGles2Backend();
            Assert.False(hw.Initialize(320, 240));
            Assert.False(hw.IsInitialized);
        }

        var control = new RbtGl3DControl();
        Assert.True(control.EnsureBackendInitialized(320, 240));
        Assert.True(control.IsBackendInitialized);
        Assert.Equal(detected ? RbtGl3DBackendKind.HardwareGles2 : RbtGl3DBackendKind.SoftwareFallback, control.BackendKind);
        control.DisposeBackend();
        Assert.False(control.IsBackendInitialized);
    }

    [Fact]
    public void Gl3DScene_GeometryIndicesAndMvpMatrixAreValid()
    {
        var vertexCount = RbtGl3DScene.CubeVertices.Length / RbtGl3DScene.FloatsPerVertex;
        Assert.Equal(24, vertexCount);
        Assert.Equal(32, RbtGl3DScene.VertexStrideBytes);
        Assert.Equal(36, RbtGl3DScene.CubeTriangleIndices.Length);
        Assert.Equal(24, RbtGl3DScene.CubeWireframeIndices.Length);
        Assert.All(RbtGl3DScene.CubeTriangleIndices, idx => Assert.InRange(idx, 0, vertexCount - 1));
        Assert.All(RbtGl3DScene.CubeWireframeIndices, idx => Assert.InRange(idx, 0, vertexCount - 1));

        Span<float> mvp = stackalloc float[16];
        RbtGl3DScene.BuildMvp(0.5f, 4f / 3f, mvp);
        for (var i = 0; i < 16; i++)
            Assert.False(float.IsNaN(mvp[i]) || float.IsInfinity(mvp[i]));

        var clip = RbtGl3DScene.TransformClip(mvp, 0f, 0f, 0f, 1f);
        Assert.True(clip.W > 0f);
    }

    [Fact]
    public void SoftwareBackend_LifecycleAndRenderingModesProduceDistinctPixels()
    {
        using var backend = new RbtGl3DSoftwareBackend();
        Assert.False(backend.IsInitialized);
        Assert.True(backend.Initialize(160, 120));
        Assert.True(backend.IsInitialized);
        Assert.Equal(160, backend.Width);
        Assert.Equal(120, backend.Height);

        var solidColor = new byte[160 * 120 * 4];
        var solidMono = new byte[160 * 120 * 4];
        var wireframe = new byte[160 * 120 * 4];
        var rotated = new byte[160 * 120 * 4];

        backend.RenderFrame(0.45f, wireframe: false, useColor: true, solidColor, 160, 120);
        backend.RenderFrame(0.45f, wireframe: false, useColor: false, solidMono, 160, 120);
        backend.RenderFrame(0.45f, wireframe: true, useColor: true, wireframe, 160, 120);
        backend.RenderFrame(1.45f, wireframe: false, useColor: true, rotated, 160, 120);

        Assert.True(CountDistinctColors(solidColor, 3) >= 10);
        Assert.True(CountDiffPixels(solidColor, solidMono) > 500, "Color vs Monochrome should differ significantly.");
        Assert.True(CountDiffPixels(solidColor, wireframe) > 500, "Solid vs Wireframe should differ significantly.");
        Assert.True(CountDiffPixels(solidColor, rotated) > 500, "Rotating cube should update rendered pixels.");

        // Verify resize clamps cleanly to rbt_gles2.c readback limit (640x480)
        Assert.True(backend.Resize(1024, 768));
        Assert.Equal(RbtGpuAbi.MaxReadbackWidth, backend.Width);
        Assert.Equal(RbtGpuAbi.MaxReadbackHeight, backend.Height);

        backend.Dispose();
        Assert.False(backend.IsInitialized);
    }

    [Fact]
    public void RbtGl3DControl_LifecycleParametersAndTelemetryWork()
    {
        var control = new RbtGl3DControl(forceSoftwareFallback: true)
        {
            AutoAnimate = false,
            RotationSpeed = 2.0
        };
        var events = new List<RbtGl3DFrameStats>();
        control.FrameRendered += (_, s) => events.Add(s);

        var s1 = control.AdvanceFrame(0.0);
        Assert.Equal(1, s1.FrameCount);
        Assert.Equal(RbtGl3DBackendKind.SoftwareFallback, s1.Backend);
        var frame1 = control.SnapshotLastFrame();
        Assert.NotEmpty(frame1);

        var angleBefore = control.CurrentAngle;
        var s2 = control.AdvanceFrame(0.25);
        Assert.Equal(2, s2.FrameCount);
        Assert.Equal(angleBefore + 0.5, control.CurrentAngle, precision: 6);
        var frame2 = control.SnapshotLastFrame();
        Assert.True(CountDiffPixels(frame1, frame2) > 200);

        // Changing ColorEnabled and Wireframe triggers immediate re-render
        control.ColorEnabled = false;
        Assert.Equal(3, control.FrameCount);
        var frameMono = control.SnapshotLastFrame();
        Assert.True(CountDiffPixels(frame2, frameMono) > 200);

        control.Wireframe = true;
        Assert.Equal(4, control.FrameCount);
        var frameWire = control.SnapshotLastFrame();
        Assert.True(CountDiffPixels(frameMono, frameWire) > 200);

        Assert.Equal(4, events.Count);

        control.DisposeBackend();
        Assert.False(control.IsBackendInitialized);
        var countAfterDispose = control.FrameCount;
        _ = control.AdvanceFrame(0.5);
        Assert.Equal(countAfterDispose, control.FrameCount);
    }

    [Fact]
    public void AvaloniaRbtDemo_Hardware3DTab_WiresLiveControlsAndRenders()
    {
        var (transport, window, runtime) = RbtOsPlatformTests.EnsureDemoInitialized();

        window.Show();
        var prevTab = window.MainTabs.SelectedIndex;
        try
        {
            window.MainTabs.SelectedIndex = 2; // Hardware 3D tab
            window.Gl3DViewport.AutoAnimate = false;

            for (var i = 0; i < 4; i++)
                runtime.PumpFrame();

            Assert.True(window.Gl3DViewport.FrameCount >= 1);
            Assert.Contains("Frames:", window.GlStatsText.Text);
            Assert.Contains("FPS:", window.GlStatsText.Text);

            var pixelsInitial = transport.SnapshotPixels();
            Assert.True(CountDistinctColors(pixelsInitial, 13) >= 20);

            // Adjust rotation speed via Slider and advance frame
            window.RotationSpeedSlider.Value = 3.5;
            Assert.Equal(3.5, window.Gl3DViewport.RotationSpeed, precision: 6);
            _ = window.Gl3DViewport.AdvanceFrame(0.25);
            for (var i = 0; i < 3; i++)
                runtime.PumpFrame();

            var pixelsRotated = transport.SnapshotPixels();
            Assert.True(CountDiffPixels(pixelsInitial, pixelsRotated) > 1000, "3D viewport rotation should update rendered Surface/1 frame.");

            // Toggle Color -> Monochrome and Solid -> Wireframe
            window.ColorToggle.IsChecked = false;
            window.WireframeToggle.IsChecked = true;
            Assert.False(window.Gl3DViewport.ColorEnabled);
            Assert.True(window.Gl3DViewport.Wireframe);
            for (var i = 0; i < 3; i++)
                runtime.PumpFrame();

            var pixelsWire = transport.SnapshotPixels();
            Assert.True(CountDiffPixels(pixelsRotated, pixelsWire) > 1000, "Wireframe toggle should update rendered Surface/1 frame.");
        }
        finally
        {
            window.MainTabs.SelectedIndex = prevTab;
            for (var i = 0; i < 2; i++)
                runtime.PumpFrame();
        }
    }

    private static int CountDistinctColors(byte[] bgra, int sampleStridePixels)
    {
        var seen = new HashSet<uint>();
        var step = sampleStridePixels * 4;
        for (var i = 0; i + 3 < bgra.Length; i += step)
        {
            seen.Add(BitConverter.ToUInt32(bgra, i));
            if (seen.Count >= 512)
                break;
        }
        return seen.Count;
    }

    private static int CountDiffPixels(byte[] a, byte[] b)
    {
        var len = Math.Min(a.Length, b.Length);
        var diff = 0;
        for (var i = 0; i + 3 < len; i += 4)
        {
            if (a[i] != b[i] || a[i + 1] != b[i + 1] || a[i + 2] != b[i + 2] || a[i + 3] != b[i + 3])
                diff++;
        }
        return diff;
    }
}
