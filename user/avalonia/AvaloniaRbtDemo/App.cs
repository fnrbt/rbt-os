using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.RbtOs;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace AvaloniaRbtDemo;

public sealed class App : Application
{
    public MainWindow? DemoWindow { get; private set; }

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Light;
    }

    public void SetDarkTheme(bool isDark)
    {
        RequestedThemeVariant = isDark ? ThemeVariant.Dark : ThemeVariant.Light;
        RbtOsPlatform.Current?.PlatformSettings.SetThemeVariant(
            isDark ? Avalonia.Platform.PlatformThemeVariant.Dark : Avalonia.Platform.PlatformThemeVariant.Light);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            DemoWindow = new MainWindow(this);
            desktop.MainWindow = DemoWindow;
        }
        base.OnFrameworkInitializationCompleted();
    }
}
