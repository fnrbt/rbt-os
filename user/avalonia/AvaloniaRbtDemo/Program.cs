using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.RbtOs;

namespace AvaloniaRbtDemo;

public static class Program
{
    public static int Main(string[] args)
    {
        var builder = BuildAvaloniaApp();
        var lifetime = new ClassicDesktopStyleApplicationLifetime();
        builder.SetupWithLifetime(lifetime);
        lifetime.MainWindow?.Show();
        return RbtOsPlatform.RunMainLoop();
    }

    public static AppBuilder BuildAvaloniaApp(IRbtOsSurfaceTransport? transport = null, int width = 960, int height = 640) =>
        AppBuilder.Configure<App>()
            .UseRbtOs(new RbtOsPlatformOptions
            {
                Transport = transport,
                Width = width,
                Height = height
            });
}
