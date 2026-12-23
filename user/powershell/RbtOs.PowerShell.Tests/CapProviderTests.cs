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
}
