using System.Management.Automation;
using System.Management.Automation.Runspaces;
using RbtOs.PowerShell;
using Xunit;

namespace RbtOs.PowerShell.Tests;

public sealed class CapProviderTests
{
    private static Runspace CreateCapVfsRunspace(ICapVfs vfs, string driveName = "vfs")
    {
        CapVfsDriveRegistry.Register(driveName, vfs);
        var iss = InitialSessionState.CreateDefault();
        iss.Providers.Add(new SessionStateProviderEntry("CapVfs", typeof(CapVfsProvider), helpFileName: null));
        var rs = RunspaceFactory.CreateRunspace(iss);
        rs.Open();

        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = rs;
        ps.AddCommand("New-PSDrive")
            .AddParameter("Name", driveName)
            .AddParameter("PSProvider", "CapVfs")
            .AddParameter("Root", $"{driveName}:\\")
            .AddParameter("Scope", "Global");
        _ = ps.Invoke();
        Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error.Select(e => e.ToString())));
        return rs;
    }

    [Fact]
    public void CapVfsProvider_SupportsNavigationAndCrudWithoutPosix()
    {
        var vfs = new MemCapVfs();
        vfs.Mkdir("docs");
        vfs.WriteUtf8("docs/readme.txt", "hello rbt-os");
        vfs.WriteUtf8("hello.txt", "world");

        using var rs = CreateCapVfsRunspace(vfs, "vfs");
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = rs;

        // Get-ChildItem at root
        ps.AddScript("Get-ChildItem -Path 'vfs:\\' | Select-Object -ExpandProperty Name");
        var rootNames = ps.Invoke().Select(o => o.ToString()).ToArray();
        Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
        Assert.Equal(new[] { "docs", "hello.txt" }, rootNames);

        // Set-Location & Get-Item & Test-Path
        ps.Commands.Clear();
        ps.AddScript("Set-Location 'vfs:\\docs'; Test-Path 'readme.txt'");
        var exists = ps.Invoke();
        Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
        Assert.True((bool)exists[0].BaseObject);

        // New-Item (directory + file)
        ps.Commands.Clear();
        ps.AddScript(@"
            New-Item -Path 'vfs:\notes' -ItemType Directory | Out-Null
            New-Item -Path 'vfs:\notes\todo.txt' -ItemType File -Value 'boot CoreCLR' | Out-Null
            Get-Item -Path 'vfs:\notes\todo.txt'
        ");
        var created = ps.Invoke();
        Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
        var createdItem = Assert.IsType<CapVfsItemInfo>(created[0].BaseObject);
        Assert.Equal("todo.txt", createdItem.Name);
        Assert.Equal("boot CoreCLR", vfs.ReadUtf8("notes/todo.txt"));

        // Rename-Item
        ps.Commands.Clear();
        ps.AddScript("Rename-Item -Path 'vfs:\\notes\\todo.txt' -NewName 'done.txt'");
        _ = ps.Invoke();
        Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
        Assert.Equal("boot CoreCLR", vfs.ReadUtf8("notes/done.txt"));

        // Remove-Item
        ps.Commands.Clear();
        ps.AddScript("Remove-Item -Path 'vfs:\\notes\\done.txt'; Test-Path 'vfs:\\notes\\done.txt'");
        var afterRemove = ps.Invoke();
        Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
        Assert.False((bool)afterRemove[0].BaseObject);

        // Revoked capability fails cleanly
        vfs.Revoke();
        Assert.Throws<CapVfsException>(() => vfs.Stat("hello.txt"));
        CapVfsDriveRegistry.Unregister("vfs");
    }

    [Fact]
    public void CapRpcObject_ExposesDescribedMethodsAndPropertiesInPowerShell()
    {
        var rpc = new InMemoryCapRpcClient();
        var clockHandle = rpc.RegisterService(
            "Clock/1",
            (2, "nowMs", CapRpcKind.Empty, CapRpcKind.Word, _ => CapRpcValue.Word(1735000000000L)));

        var counter = 10L;
        var counterHandle = rpc.RegisterService(
            "Counter/1",
            (2, "value", CapRpcKind.Empty, CapRpcKind.Word, _ => CapRpcValue.Word(counter)),
            (3, "add", CapRpcKind.Word, CapRpcKind.Word, arg =>
            {
                counter += arg.WordValue;
                return CapRpcValue.Word(counter);
            }),
            (4, "clock", CapRpcKind.Empty, CapRpcKind.Object, _ => CapRpcValue.Object(clockHandle)),
            (5, "greet", CapRpcKind.Text, CapRpcKind.Text, arg => CapRpcValue.Text($"hi {arg.TextValue}")));

        var proxy = new CapRpcObject(rpc, counterHandle);
        Assert.Equal("Counter/1", proxy.InterfaceName);
        Assert.Equal(4, proxy.CachedMemberCount);

        using var rs = RunspaceFactory.CreateRunspace();
        rs.Open();
        rs.SessionStateProxy.SetVariable("svc", proxy);

        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = rs;
        ps.AddScript(@"
            [PSCustomObject]@{
                Interface = $svc.InterfaceName
                Initial   = $svc.value
                AfterAdd  = $svc.add(32)
                Greeting  = $svc.greet('rbt-os')
                NestedMs  = $svc.clock.nowMs
            }
        ");
        var results = ps.Invoke();
        Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
        var obj = Assert.Single(results);
        Assert.Equal("Counter/1", obj.Properties["Interface"].Value);
        Assert.Equal(10L, obj.Properties["Initial"].Value);
        Assert.Equal(42L, obj.Properties["AfterAdd"].Value);
        Assert.Equal("hi rbt-os", obj.Properties["Greeting"].Value);
        Assert.Equal(1735000000000L, obj.Properties["NestedMs"].Value);
    }

    [Fact]
    public void CapVfsProvider_SupportsGetSetAddClearContent()
    {
        var vfs = new MemCapVfs();
        using var rs = CreateCapVfsRunspace(vfs, "vfs");
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = rs;

        ps.AddScript("Set-Content -Path 'vfs:\\hello.txt' -Value 'hi'; Get-Content -Path 'vfs:\\hello.txt'");
        var single = ps.Invoke().Select(o => o.ToString()).ToArray();
        Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
        Assert.Equal(new[] { "hi" }, single);
        Assert.Equal("hi", vfs.ReadUtf8("hello.txt"));

        // Overwrite with multiple lines
        ps.Commands.Clear();
        ps.AddScript("Set-Content -Path 'vfs:\\hello.txt' -Value @('alpha','beta'); Get-Content -Path 'vfs:\\hello.txt'");
        var multi = ps.Invoke().Select(o => o.ToString()).ToArray();
        Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
        Assert.Equal(new[] { "alpha", "beta" }, multi);

        // Append line
        ps.Commands.Clear();
        ps.AddScript("Add-Content -Path 'vfs:\\hello.txt' -Value 'gamma'; Get-Content -Path 'vfs:\\hello.txt'");
        var appended = ps.Invoke().Select(o => o.ToString()).ToArray();
        Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
        Assert.Equal(new[] { "alpha", "beta", "gamma" }, appended);

        // Overwrite with shorter content (no stale trailing bytes)
        ps.Commands.Clear();
        ps.AddScript("Set-Content -Path 'vfs:\\hello.txt' -Value 'ok'; Get-Content -Path 'vfs:\\hello.txt'");
        var shorter = ps.Invoke().Select(o => o.ToString()).ToArray();
        Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
        Assert.Equal(new[] { "ok" }, shorter);
        Assert.Equal("ok", vfs.ReadUtf8("hello.txt"));

        // Clear-Content
        ps.Commands.Clear();
        ps.AddScript("Clear-Content -Path 'vfs:\\hello.txt'; Get-Content -Path 'vfs:\\hello.txt'");
        var cleared = ps.Invoke();
        Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
        Assert.Empty(cleared);
        Assert.Equal(string.Empty, vfs.ReadUtf8("hello.txt"));

        CapVfsDriveRegistry.Unregister("vfs");
    }

    [Fact]
    public void ReadOnlyDirCapVfs_ServesReadsAndRejectsMutationsAndTraversal()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"rbt-pkg-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        Directory.CreateDirectory(Path.Combine(tmp, "sub"));
        File.WriteAllText(Path.Combine(tmp, "app.txt"), "hello pkg");
        File.WriteAllText(Path.Combine(tmp, "sub", "info.txt"), "line1\nline2");

        try
        {
            var pkgVfs = new ReadOnlyDirCapVfs(tmp);
            using var rs = CreateCapVfsRunspace(pkgVfs, "pkg");
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = rs;

            ps.AddScript("Get-ChildItem -Path 'pkg:\\' | Select-Object -ExpandProperty Name");
            var names = ps.Invoke().Select(o => o.ToString()).ToArray();
            Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
            Assert.Equal(new[] { "app.txt", "sub" }, names);

            ps.Commands.Clear();
            ps.AddScript("Get-Content -Path 'pkg:\\sub\\info.txt'");
            var lines = ps.Invoke().Select(o => o.ToString()).ToArray();
            Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
            Assert.Equal(new[] { "line1", "line2" }, lines);

            // Mutations must fail with Denied
            Assert.Throws<CapVfsException>(() => pkgVfs.Write("new.txt", System.Text.Encoding.UTF8.GetBytes("x")));
            Assert.Throws<CapVfsException>(() => pkgVfs.Mkdir("dir"));
            Assert.Throws<CapVfsException>(() => pkgVfs.Unlink("app.txt"));
            Assert.Throws<CapVfsException>(() => pkgVfs.Rename("app.txt", "other.txt"));

            ps.Commands.Clear();
            ps.AddScript("Set-Content -Path 'pkg:\\app.txt' -Value 'blocked'");
            _ = ps.Invoke();
            Assert.True(ps.HadErrors);
            Assert.Equal("hello pkg", File.ReadAllText(Path.Combine(tmp, "app.txt")));

            ps.Commands.Clear();
            ps.Streams.Error.Clear();
            ps.AddScript("Set-Content -Path 'pkg:\\new.txt' -Value 'blocked'");
            _ = ps.Invoke();
            Assert.True(ps.HadErrors);
            Assert.False(File.Exists(Path.Combine(tmp, "new.txt")));

            ps.Commands.Clear();
            ps.Streams.Error.Clear();
            ps.AddScript("New-Item -Path 'pkg:\\dir' -ItemType Directory");
            _ = ps.Invoke();
            Assert.True(ps.HadErrors);

            ps.Commands.Clear();
            ps.Streams.Error.Clear();
            ps.AddScript("Remove-Item -Path 'pkg:\\app.txt'");
            _ = ps.Invoke();
            Assert.True(ps.HadErrors);
            Assert.True(File.Exists(Path.Combine(tmp, "app.txt")));

            // Path traversal must be rejected
            var ex = Assert.Throws<CapVfsException>(() => pkgVfs.Read("../outside.txt"));
            Assert.Equal(CapVfsError.InvalidPath, ex.Error);

            // NativePalCapVfs falls back cleanly on host
            var fallback = NativePalCapVfs.CreateOrFallback();
            Assert.IsType<MemCapVfs>(fallback);

            CapVfsDriveRegistry.Unregister("pkg");
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void CapRpcProvider_EnumeratesServicesMethodsAndContentAndResolvesDynamicProxy()
    {
        var rpc = new InMemoryCapRpcClient();
        var appsHandle = rpc.RegisterService(
            "AppManager/1",
            (2, "list", CapRpcKind.Empty, CapRpcKind.Text, _ => CapRpcValue.Text("browser\tBrowser\nlinux-mgr\tLinux Mgr")),
            (3, "activate", CapRpcKind.Text, CapRpcKind.Text, arg => CapRpcValue.Text($"activated:{arg.TextValue}")));
        var fontsHandle = rpc.RegisterService(
            "Fonts/1",
            (2, "list", CapRpcKind.Empty, CapRpcKind.Text, _ => CapRpcValue.Text("1\tNoto Sans\n2\tLiberation Mono")),
            (3, "match", CapRpcKind.Text, CapRpcKind.Text, arg => CapRpcValue.Text($"match:{arg.TextValue}")));
        var clockHandle = rpc.RegisterService(
            "Clock/1",
            (2, "uptimeMs", CapRpcKind.Empty, CapRpcKind.Word, _ => CapRpcValue.Word(12345L)));

        var names = new[] { "apps", "fonts", "clock" };
        var handles = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase)
        {
            ["apps"] = appsHandle,
            ["fonts"] = fontsHandle,
            ["clock"] = clockHandle
        };
        var rootHandle = rpc.RegisterService(
            "Environment/1",
            (2, "service", CapRpcKind.Word, CapRpcKind.Text, arg =>
                arg.WordValue >= 0 && arg.WordValue < names.Length
                    ? CapRpcValue.Text(names[arg.WordValue])
                    : CapRpcValue.Error(2)),
            (3, "resolve", CapRpcKind.Text, CapRpcKind.Object, arg =>
                arg.TextValue is not null && handles.TryGetValue(arg.TextValue, out var h)
                    ? CapRpcValue.Object(h)
                    : CapRpcValue.Error(2)));

        CapRpcDriveRegistry.Register("cap", rpc, rootHandle);
        try
        {
            var iss = InitialSessionState.CreateDefault();
            iss.Providers.Add(new SessionStateProviderEntry("CapRpc", typeof(CapRpcProvider), helpFileName: null));
            using var rs = RunspaceFactory.CreateRunspace(iss);
            rs.Open();
            rs.SessionStateProxy.SetVariable("cap", new CapRpcObject(rpc, rootHandle));

            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = rs;
            ps.AddCommand("New-PSDrive")
                .AddParameter("Name", "cap")
                .AddParameter("PSProvider", "CapRpc")
                .AddParameter("Root", "cap:\\")
                .AddParameter("Scope", "Global");
            _ = ps.Invoke();
            Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));

            // Get-ChildItem cap:\
            ps.Commands.Clear();
            ps.AddScript("Get-ChildItem 'cap:\\' | ForEach-Object { \"$($_.Name):$($_.Interface)\" }");
            var svcs = ps.Invoke().Select(o => o.ToString()).ToArray();
            Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
            Assert.Equal(new[] { "apps:AppManager/1", "fonts:Fonts/1", "clock:Clock/1" }, svcs);

            // DefaultDisplayPropertySet renders a compact table without PSParentPath clutter
            ps.Commands.Clear();
            ps.AddScript("Get-ChildItem 'cap:\\' | Out-String");
            var svcTable = ps.Invoke().Select(o => o.ToString()).Single();
            Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
            Assert.Contains("Interface", svcTable);
            Assert.Contains("Fonts/1", svcTable);
            Assert.DoesNotContain("PSParentPath", svcTable);

            // Get-ChildItem cap:\fonts
            ps.Commands.Clear();
            ps.AddScript("Get-ChildItem 'cap:\\fonts' | Select-Object -ExpandProperty Name");
            var methods = ps.Invoke().Select(o => o.ToString()).ToArray();
            Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
            Assert.Equal(new[] { "list", "match" }, methods);

            // Get-Item cap:\fonts returns live proxy
            ps.Commands.Clear();
            ps.AddScript("(Get-Item 'cap:\\fonts').match('monospace')");
            var matched = ps.Invoke().Select(o => o.ToString()).Single();
            Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
            Assert.Equal("match:monospace", matched);

            // Get-Content cap:\fonts\list & cap:\clock\uptimeMs
            ps.Commands.Clear();
            ps.AddScript("Get-Content 'cap:\\fonts\\list'");
            var fontLines = ps.Invoke().Select(o => o.ToString()).ToArray();
            Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
            Assert.Equal(new[] { "1\tNoto Sans", "2\tLiberation Mono" }, fontLines);

            ps.Commands.Clear();
            ps.AddScript("Get-Content 'cap:\\clock\\uptimeMs'");
            var uptime = ps.Invoke().Select(o => o.ToString()).Single();
            Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
            Assert.Equal("12345", uptime);

            // Dynamic Environment/1 resolution on $cap
            ps.Commands.Clear();
            ps.AddScript("[PSCustomObject]@{ Match = $cap.fonts.match('sans'); Act = $cap.apps.activate('linux-mgr'); Up = $cap.clock.uptimeMs }");
            var obj = Assert.Single(ps.Invoke());
            Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
            Assert.Equal("match:sans", obj.Properties["Match"].Value);
            Assert.Equal("activated:linux-mgr", obj.Properties["Act"].Value);
            Assert.Equal(12345L, obj.Properties["Up"].Value);
        }
        finally
        {
            CapRpcDriveRegistry.Unregister("cap");
        }
    }
}
