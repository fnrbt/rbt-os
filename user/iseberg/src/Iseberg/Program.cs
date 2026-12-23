using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.RbtOs;
using System.Runtime.CompilerServices;

namespace Iseberg;

internal static class Program
{
    public const int DefaultWidth = 1024;
    public const int DefaultHeight = 680;

    [STAThread]
    public static int Main(string[] args)
    {
        var checkRuntime = args is ["--check-runtime"];
        try
        {
#if ISEBERG_COMPACT
            PowerShellInstallation.Find().Register();
#endif
            if (checkRuntime)
            {
                CheckRuntime();
                return 0;
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.IO.IOException or
            UnauthorizedAccessException or System.Reflection.ReflectionTypeLoadException)
        {
            Console.Error.WriteLine(exception);
            if (checkRuntime) return 1;
            StartupFailureApp.Message = exception.Message;
            var failLifetime = new ClassicDesktopStyleApplicationLifetime();
            AppBuilder.Configure<StartupFailureApp>()
                .UseRbtOs(CreatePlatformOptions())
                .LogToTrace()
                .SetupWithLifetime(failLifetime);
            failLifetime.MainWindow?.Show();
            return 1;
        }
        return StartDesktop(args);
    }

    private static RbtOsPlatformOptions CreatePlatformOptions(IRbtOsSurfaceTransport? transport = null, int width = DefaultWidth, int height = DefaultHeight)
    {
        if (transport is null && Environment.GetEnvironmentVariable("RBT_ISEBERG_HEADLESS") == "1")
            transport = new InMemoryRbtOsSurfaceTransport(width, height);

        return new RbtOsPlatformOptions
        {
            Transport = transport,
            Width = width,
            Height = height
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StartDesktop(string[] args)
    {
        var builder = BuildAvaloniaApp();
        var lifetime = new ClassicDesktopStyleApplicationLifetime { Args = args };
        builder.SetupWithLifetime(lifetime);
        lifetime.MainWindow?.Show();
        return RbtOsPlatform.RunMainLoop();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CheckRuntime() => RuntimeCheck.RunAsync().GetAwaiter().GetResult();

    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(null, DefaultWidth, DefaultHeight);

    public static AppBuilder BuildAvaloniaApp(IRbtOsSurfaceTransport? transport, int width = DefaultWidth, int height = DefaultHeight)
    {
        return AppBuilder.Configure<App>()
            .UseRbtOs(CreatePlatformOptions(transport, width, height))
            .LogToTrace();
    }
}
