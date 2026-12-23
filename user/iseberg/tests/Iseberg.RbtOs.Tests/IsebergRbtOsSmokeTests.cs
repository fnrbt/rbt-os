using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.RbtOs;
using SkiaSharp;
using Xunit;

namespace Iseberg.RbtOs.Tests;

public sealed class IsebergRbtOsSmokeTests
{
    private const int Width = 1024;
    private const int Height = 680;
    private const string SmokePngPath =
        "/home/dave/.gemini/antigravity-cli/brain/55df3d48-b86b-42c8-bbe9-8a4a1b3454d0/iseberg-host-smoke.png";

    [Fact]
    public void Iseberg_BootsInProcessPowerShell_ExecutesCommands_AndRendersFrame()
    {
        Environment.SetEnvironmentVariable("RBT_ISEBERG_OFFLINE", "1");

        using var transport = new InMemoryRbtOsSurfaceTransport(Width, Height);
        var builder = AppBuilder.Configure<App>()
            .UseRbtOs(new RbtOsPlatformOptions
            {
                Transport = transport,
                Width = Width,
                Height = Height
            })
            .LogToTrace();

        var lifetime = new ClassicDesktopStyleApplicationLifetime { Args = [] };
        builder.SetupWithLifetime(lifetime);

        var window = Assert.IsType<MainWindow>(lifetime.MainWindow);
        var runtime = RbtOsPlatform.Current!;
        Assert.NotNull(runtime);

        window.Show();

        // Pump until PowerShellSession.InitializeAsync completes (up to 30 seconds).
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!window.Editor.IsStarted && DateTime.UtcNow < deadline)
        {
            runtime.PumpFrame();
            Thread.Sleep(20);
        }
        Assert.True(window.Editor.IsStarted, "Iseberg WorkbenchControl did not finish initializing PowerShell.");

        var session = window.Workbench.SelectedSession;
        Assert.NotNull(session);
        Assert.NotNull(session!.SelectedFile);

        // Put a representative PowerShell snippet into the script editor for visual verification.
        session.SelectedFile!.Document.Text = """
            # Iseberg running natively on Avalonia.RbtOs 12.1.3
            function Get-Greeting {
                param([string]$Name = "rbt-os")
                return "Hello from PowerShell $($PSVersionTable.PSVersion) on $Name!"
            }

            $result = 1 + 2
            Write-Host (Get-Greeting) -ForegroundColor Cyan
            Write-Output "1 + 2 = $result"
            """;

        // Execute real commands in the in-process PowerShell 7.6.6 session.
        PumpUntilComplete(runtime, window.Editor.ExecuteAsync("1 + 2"));
        PumpUntilComplete(runtime, window.Editor.ExecuteAsync("$PSVersionTable.PSVersion.ToString()"));
        PumpUntilComplete(runtime, window.Editor.ExecuteAsync("'Iseberg on Avalonia.RbtOs OK!'"));

        // Ensure console output is flushed and repainted.
        for (var i = 0; i < 12; i++)
        {
            session.FlushOutput();
            runtime.PumpFrame();
            Thread.Sleep(15);
        }

        var consoleText = session.ConsoleDocument.Text;
        Assert.Contains("3", consoleText);
        Assert.Contains("7.6.6", consoleText);
        Assert.Contains("Iseberg on Avalonia.RbtOs OK!", consoleText);

        // Capture framebuffer and verify non-trivial rendered UI content.
        Assert.True(transport.PresentCount > 0, "Expected at least one MSG_PRESENT call.");
        var bgra = transport.SnapshotPixels();
        var distinct = CountDistinctColors(bgra, sampleStridePixels: 13);
        Assert.True(distinct >= 20, $"Expected rich Iseberg UI frame (>=20 distinct colors), got {distinct}.");

        // Write PNG for visual inspection.
        Directory.CreateDirectory(Path.GetDirectoryName(SmokePngPath)!);
        SaveBgraAsPng(bgra, Width, Height, SmokePngPath);
        Assert.True(File.Exists(SmokePngPath));
        Assert.True(new FileInfo(SmokePngPath).Length > 1024);

        // Clean shutdown.
        PumpUntilComplete(runtime, window.Editor.DisposeAsync().AsTask());
    }

    private static void PumpUntilComplete(RbtOsPlatformRuntime runtime, Task task, int timeoutSeconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            runtime.PumpFrame();
            Thread.Sleep(10);
        }
        Assert.True(task.IsCompleted, $"Task timed out after {timeoutSeconds}s.");
        task.GetAwaiter().GetResult();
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

    private static void SaveBgraAsPng(byte[] bgra, int width, int height, string path)
    {
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var bitmap = new SKBitmap(info);
        var dst = bitmap.GetPixels();
        System.Runtime.InteropServices.Marshal.Copy(bgra, 0, dst, width * height * 4);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Open(path, FileMode.Create, FileAccess.Write);
        data.SaveTo(fs);
    }
}
