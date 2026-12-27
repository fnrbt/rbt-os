using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.RbtOs;

namespace AvaloniaRbtDemo;

/// <summary>
/// Multi-tab Avalonia 12.1.3 Fluent UI showcase running natively on rbt-os
/// <c>Surface/1</c> + unified <c>OsChan</c>.
/// </summary>
public sealed class MainWindow : Window
{
    private readonly App _app;
    private int _clickCount;

    public Button CounterButton { get; }
    public TextBlock CounterText { get; }
    public TextBox LiveTextBox { get; }
    public TextBlock LiveEchoText { get; }
    public CheckBox FeatureCheckBox { get; }
    public ToggleSwitch ThemeToggle { get; }
    public Slider ValueSlider { get; }
    public ProgressBar SyncedProgressBar { get; }
    public ComboBox PresetComboBox { get; }
    public RadioButton RadioAlpha { get; }
    public RadioButton RadioBeta { get; }
    public TabControl MainTabs { get; }
    public VectorCanvasControl VectorCanvas { get; }
    public RbtGl3DControl Gl3DViewport { get; }
    public Slider RotationSpeedSlider { get; }
    public ToggleSwitch ColorToggle { get; }
    public ToggleSwitch WireframeToggle { get; }
    public TextBlock GlStatsText { get; }

    public int ClickCount => _clickCount;

    public MainWindow(App app)
    {
        _app = app;
        Title = "Avalonia 12.1.3 on rbt-os (Surface/1)";
        Width = 960;
        Height = 640;
        Padding = new Thickness(20);

        CounterButton = new Button
        {
            Name = "CounterButton",
            Content = "Increment Counter (0)",
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(18, 10)
        };
        CounterText = new TextBlock
        {
            Name = "CounterText",
            Text = "Clicks: 0",
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold
        };
        CounterButton.Click += (_, _) =>
        {
            _clickCount++;
            CounterButton.Content = $"Increment Counter ({_clickCount})";
            CounterText.Text = $"Clicks: {_clickCount}";
        };

        LiveTextBox = new TextBox
        {
            Name = "LiveTextBox",
            Watermark = "Type using evdev input...",
            Width = 340,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        LiveEchoText = new TextBlock
        {
            Name = "LiveEchoText",
            Text = "Echo: (empty)",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139))
        };
        LiveTextBox.TextChanged += (_, _) =>
        {
            var value = LiveTextBox.Text;
            LiveEchoText.Text = string.IsNullOrEmpty(value) ? "Echo: (empty)" : $"Echo: {value}";
        };

        FeatureCheckBox = new CheckBox
        {
            Content = "Enable hardware-free Skia Bgra8888 surface",
            IsChecked = true
        };

        ThemeToggle = new ToggleSwitch
        {
            Name = "ThemeToggle",
            OnContent = "Dark Fluent Theme",
            OffContent = "Light Fluent Theme",
            IsChecked = false
        };
        ThemeToggle.IsCheckedChanged += (_, _) =>
        {
            _app.SetDarkTheme(ThemeToggle.IsChecked == true);
        };

        ValueSlider = new Slider
        {
            Minimum = 0,
            Maximum = 100,
            Value = 62,
            Width = 360,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        SyncedProgressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 62,
            Width = 360,
            Height = 14,
            ShowProgressText = true,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        ValueSlider.ValueChanged += (_, e) =>
        {
            SyncedProgressBar.Value = e.NewValue;
        };

        PresetComboBox = new ComboBox
        {
            Width = 240,
            ItemsSource = new[] { "Surface/1 (960x640)", "OsChan CHN1", "Zero Fontconfig" },
            SelectedIndex = 0
        };

        RadioAlpha = new RadioButton { GroupName = "mode", Content = "Capability-only PAL", IsChecked = true };
        RadioBeta = new RadioButton { GroupName = "mode", Content = "Host In-Memory Transport" };

        VectorCanvas = new VectorCanvasControl
        {
            MinHeight = 400
        };

        Gl3DViewport = new RbtGl3DControl
        {
            Name = "Gl3DViewport",
            Width = 480,
            Height = 320,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        RotationSpeedSlider = new Slider
        {
            Name = "RotationSpeedSlider",
            Minimum = 0.0,
            Maximum = 5.0,
            Value = 1.2,
            Width = 240,
            HorizontalAlignment = HorizontalAlignment.Left
        };

        ColorToggle = new ToggleSwitch
        {
            Name = "ColorToggle",
            OnContent = "Color",
            OffContent = "Monochrome",
            IsChecked = true
        };

        WireframeToggle = new ToggleSwitch
        {
            Name = "WireframeToggle",
            OnContent = "Wireframe",
            OffContent = "Solid",
            IsChecked = false
        };

        GlStatsText = new TextBlock
        {
            Name = "GlStatsText",
            Text = "Backend: initializing | Frames: 0 | FPS: 0.0",
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeight.SemiBold,
            FontSize = 13
        };

        RotationSpeedSlider.ValueChanged += (_, e) =>
        {
            Gl3DViewport.RotationSpeed = e.NewValue;
        };
        ColorToggle.IsCheckedChanged += (_, _) =>
        {
            Gl3DViewport.ColorEnabled = ColorToggle.IsChecked == true;
        };
        WireframeToggle.IsCheckedChanged += (_, _) =>
        {
            Gl3DViewport.Wireframe = WireframeToggle.IsChecked == true;
        };
        Gl3DViewport.FrameRendered += (_, stats) =>
        {
            var mode = stats.Backend == RbtGl3DBackendKind.HardwareGles2 ? "GLESv2 (Gpu/1)" : "Software Fallback";
            GlStatsText.Text = $"Backend: {mode} | Frames: {stats.FrameCount} | FPS: {stats.Fps:F1} | {stats.Width}×{stats.Height}";
        };

        MainTabs = new TabControl
        {
            Items =
            {
                BuildControlsTab(),
                BuildVectorTab(),
                BuildHardware3DTab(),
                BuildRuntimeTab()
            }
        };

        var header = new StackPanel
        {
            Spacing = 4,
            Margin = new Thickness(0, 0, 0, 14),
            Children =
            {
                new TextBlock
                {
                    Text = "Avalonia.RbtOs Showcase",
                    FontSize = 24,
                    FontWeight = FontWeight.Bold
                },
                new TextBlock
                {
                    Text = "Native Surface/1 (Bgra8888) + OsChan evdev ABI • Zero Wayland • Zero X11 • Zero Fontconfig",
                    FontSize = 13,
                    Opacity = 0.75
                }
            }
        };

        Content = new DockPanel
        {
            Children =
            {
                SetDock(header, Dock.Top),
                MainTabs
            }
        };
    }

    private TabItem BuildControlsTab()
    {
        var panel = new StackPanel
        {
            Spacing = 14,
            Margin = new Thickness(8, 16, 8, 8),
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 16,
                    Children = { CounterButton, CounterText }
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 16,
                    Children = { LiveTextBox, LiveEchoText }
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 24,
                    Children = { FeatureCheckBox, ThemeToggle }
                },
                new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        new TextBlock { Text = "Slider synchronized with ProgressBar:", FontWeight = FontWeight.SemiBold },
                        ValueSlider,
                        SyncedProgressBar
                    }
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 24,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        PresetComboBox,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 16,
                            Children = { RadioAlpha, RadioBeta }
                        }
                    }
                }
            }
        };

        return new TabItem { Header = "Controls", Content = panel };
    }

    private TabItem BuildVectorTab()
    {
        var border = new Border
        {
            Margin = new Thickness(4, 14, 4, 4),
            CornerRadius = new CornerRadius(12),
            Child = VectorCanvas
        };
        return new TabItem { Header = "Vector Canvas", Content = border };
    }

    private TabItem BuildHardware3DTab()
    {
        var controlsBar = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(8, 12, 8, 8),
            Children =
            {
                new StackPanel
                {
                    Spacing = 4,
                    Margin = new Thickness(0, 0, 24, 0),
                    Children =
                    {
                        new TextBlock { Text = "Rotation Speed (rad/s):", FontWeight = FontWeight.SemiBold, FontSize = 12 },
                        RotationSpeedSlider
                    }
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 18,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 24, 0),
                    Children = { ColorToggle, WireframeToggle }
                },
                GlStatsText
            }
        };

        var viewportFrame = new Border
        {
            Margin = new Thickness(8, 4, 8, 8),
            CornerRadius = new CornerRadius(12),
            ClipToBounds = true,
            Background = new SolidColorBrush(Color.FromRgb(14, 21, 38)),
            Child = Gl3DViewport
        };

        var layout = new DockPanel
        {
            Children =
            {
                SetDock(controlsBar, Dock.Top),
                viewportFrame
            }
        };

        return new TabItem { Header = "Hardware 3D", Content = layout };
    }

    private TabItem BuildRuntimeTab()
    {
        var info = RbtOsPlatform.Current?.Transport.Info ?? default;
        var gcBytes = GC.GetTotalMemory(forceFullCollection: false);
        var rows = new (string Label, string Value)[]
        {
            ("Framework", RuntimeInformation.FrameworkDescription),
            ("OS Architecture", RuntimeInformation.ProcessArchitecture.ToString()),
            ("Processor Count", Environment.ProcessorCount.ToString()),
            ("GC Total Memory", $"{gcBytes / 1024.0:F1} KiB ({gcBytes:N0} bytes)"),
            ("Surface/1 Dimensions", $"{info.Width} × {info.Height}"),
            ("Surface/1 Stride", $"{info.Stride} bytes/row (Bgra8888)"),
            ("Surface/1 Size", $"{info.SizeBytes:N0} bytes"),
            ("Font Backend", $"{RbtOsFontManagerImpl.DefaultFamily} (embedded TTF, zero Fontconfig)"),
            ("Display Server", "None (direct rbt-os Surface/1 + OsChan CHN1)")
        };

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("220,*"),
            RowSpacing = 10,
            Margin = new Thickness(12, 16, 12, 12)
        };

        for (var i = 0; i < rows.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var k = new TextBlock { Text = rows[i].Label, FontWeight = FontWeight.SemiBold, Opacity = 0.8 };
            var v = new TextBlock { Text = rows[i].Value };
            Grid.SetRow(k, i);
            Grid.SetColumn(k, 0);
            Grid.SetRow(v, i);
            Grid.SetColumn(v, 1);
            grid.Children.Add(k);
            grid.Children.Add(v);
        }

        return new TabItem { Header = "Runtime", Content = grid };
    }

    private static T SetDock<T>(T control, Dock dock) where T : Control
    {
        DockPanel.SetDock(control, dock);
        return control;
    }
}
