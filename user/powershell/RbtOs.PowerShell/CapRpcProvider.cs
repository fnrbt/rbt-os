using System.Collections;
using System.Management.Automation;
using System.Management.Automation.Provider;

namespace RbtOs.PowerShell;

/// <summary>
/// Pipeline item representing a live <c>CapRpc</c> service under <c>cap:\</c>.
/// </summary>
public sealed class CapRpcServiceInfo
{
    public required string Name { get; init; }
    public required string Interface { get; init; }
    public required int Members { get; init; }
    public required ulong Handle { get; init; }
    public required CapRpcObject Proxy { get; init; }

    public override string ToString() => $"{Name} ({Interface})";
}

/// <summary>
/// Pipeline item representing a described <c>CapRpc</c> method under <c>cap:\&lt;service&gt;</c>.
/// </summary>
public sealed class CapRpcMethodInfo
{
    public required string Service { get; init; }
    public required string Name { get; init; }
    public required int Id { get; init; }
    public required CapRpcKind Input { get; init; }
    public required CapRpcKind Output { get; init; }
    public string Signature => $"{Input} -> {Output}";

    public override string ToString() => $"{Service}.{Name}: {Signature}";
}

/// <summary>
/// <see cref="PSDriveInfo"/> binding a PowerShell drive (e.g. <c>cap:\</c>) directly to a
/// live <see cref="ICapRpcClient"/> <c>Environment/1</c> root capability.
/// </summary>
public sealed class CapRpcDriveInfo : PSDriveInfo
{
    private readonly Dictionary<string, CapRpcObject> _serviceCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    public ICapRpcClient Client { get; }
    public ulong RootHandle { get; }

    public CapRpcDriveInfo(PSDriveInfo driveInfo, ICapRpcClient client, ulong rootHandle = 0UL)
        : base(driveInfo)
    {
        Client = client ?? throw new ArgumentNullException(nameof(client));
        RootHandle = rootHandle;
    }

    public IReadOnlyList<string> ListServiceNames()
    {
        var svcSig = Client.Lookup(RootHandle, "service");
        if (!svcSig.HasValue)
            return Array.Empty<string>();

        var names = new List<string>();
        for (var i = 0; i < 65536; i++)
        {
            var reply = Client.Invoke(RootHandle, svcSig.Value.Id, CapRpcValue.Word(i));
            if (reply.Kind == CapRpcKind.Text && !string.IsNullOrEmpty(reply.TextValue))
            {
                names.Add(reply.TextValue);
                continue;
            }
            break;
        }
        return names;
    }

    public CapRpcObject? ResolveService(string name)
    {
        lock (_lock)
        {
            if (_serviceCache.TryGetValue(name, out var cached))
                return cached;
        }

        var resolveSig = Client.Lookup(RootHandle, "resolve");
        if (!resolveSig.HasValue)
            return null;

        var reply = Client.Invoke(RootHandle, resolveSig.Value.Id, CapRpcValue.Text(name));
        if (reply.Kind != CapRpcKind.Object)
            return null;

        var proxy = new CapRpcObject(Client, reply.HandleValue);
        lock (_lock)
            _serviceCache[name] = proxy;
        return proxy;
    }
}

/// <summary>
/// Registry mapping drive names (e.g. <c>cap</c>) to explicit <see cref="ICapRpcClient"/>
/// root capability bindings for <c>New-PSDrive -PSProvider CapRpc</c>.
/// </summary>
public static class CapRpcDriveRegistry
{
    private static readonly Dictionary<string, (ICapRpcClient Client, ulong RootHandle)> Grants =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Lock = new();

    public static void Register(string driveName, ICapRpcClient client, ulong rootHandle = 0UL)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(driveName);
        ArgumentNullException.ThrowIfNull(client);
        lock (Lock)
            Grants[driveName] = (client, rootHandle);
    }

    public static (ICapRpcClient Client, ulong RootHandle)? TryGet(string driveName)
    {
        lock (Lock)
            return Grants.TryGetValue(driveName, out var entry) ? entry : null;
    }

    public static void Unregister(string driveName)
    {
        lock (Lock)
            Grants.Remove(driveName);
    }
}

/// <summary>
/// Native PowerShell <see cref="NavigationCmdletProvider"/> + <see cref="IContentCmdletProvider"/>
/// exposing an rbt-os <c>Environment/1</c> <c>CapRpc</c> capability tree as a browsable
/// <c>cap:\</c> drive:
/// <list type="bullet">
///   <item><c>Get-ChildItem cap:\</c> lists bound services (<see cref="CapRpcServiceInfo"/>).</item>
///   <item><c>Get-ChildItem cap:\linux</c> reflects live <c>CapRpc.describe</c> methods.</item>
///   <item><c>Get-Item cap:\fonts</c> yields the dynamic <see cref="CapRpcObject"/> proxy.</item>
///   <item><c>Get-Content cap:\fonts\list</c> invokes zero-input methods into the pipeline.</item>
/// </list>
/// </summary>
[CmdletProvider("CapRpc", ProviderCapabilities.None)]
public sealed class CapRpcProvider : NavigationCmdletProvider, IContentCmdletProvider
{
    protected override PSDriveInfo NewDrive(PSDriveInfo drive)
    {
        if (drive is CapRpcDriveInfo already)
            return already;

        var bound = CapRpcDriveRegistry.TryGet(drive.Name)
            ?? throw new InvalidOperationException($"No ICapRpcClient capability registered for drive '{drive.Name}'.");
        return new CapRpcDriveInfo(drive, bound.Client, bound.RootHandle);
    }

    protected override bool IsValidPath(string path)
    {
        var parts = SplitSegments(NormalizeToRel(path));
        return parts.Length <= 2;
    }

    protected override bool ItemExists(string path)
    {
        var drive = GetDrive();
        var parts = SplitSegments(NormalizeToRel(path));
        if (parts.Length == 0)
            return true;

        var proxy = drive.ResolveService(parts[0]);
        if (proxy is null)
            return false;

        if (parts.Length == 1)
            return true;

        return parts.Length == 2 && proxy.ResolveMember(parts[1]).HasValue;
    }

    protected override bool IsItemContainer(string path)
    {
        var drive = GetDrive();
        var parts = SplitSegments(NormalizeToRel(path));
        if (parts.Length == 0)
            return true;
        return parts.Length == 1 && drive.ResolveService(parts[0]) is not null;
    }

    protected override void GetItem(string path)
    {
        var drive = GetDrive();
        var parts = SplitSegments(NormalizeToRel(path));
        if (parts.Length == 0)
        {
            WriteItemObject(new CapRpcObject(drive.Client, drive.RootHandle), FormatFullPath(string.Empty), true);
            return;
        }

        var proxy = drive.ResolveService(parts[0])
            ?? throw new InvalidOperationException($"CapRpc service '{parts[0]}' not found.");

        if (parts.Length == 1)
        {
            WriteItemObject(proxy, FormatFullPath(parts[0]), true);
            return;
        }

        var sig = proxy.ResolveMember(parts[1])
            ?? throw new InvalidOperationException($"CapRpc method '{parts[0]}.{parts[1]}' not found.");
        WriteItemObject(WrapDisplay(ToMethodInfo(parts[0], sig), "Id", "Name", "Input", "Output"), FormatFullPath($"{parts[0]}/{sig.Name}"), false);
    }

    protected override void GetChildItems(string path, bool recurse)
    {
        var drive = GetDrive();
        var parts = SplitSegments(NormalizeToRel(path));
        if (parts.Length == 0)
        {
            foreach (var name in drive.ListServiceNames())
            {
                var proxy = drive.ResolveService(name);
                if (proxy is null)
                    continue;
                var info = new CapRpcServiceInfo
                {
                    Name = name,
                    Interface = proxy.InterfaceName,
                    Members = proxy.CachedMemberCount,
                    Handle = proxy.Handle,
                    Proxy = proxy
                };
                WriteItemObject(WrapDisplay(info, "Name", "Interface", "Members", "Handle"), FormatFullPath(name), true);
                if (recurse)
                    GetChildItems(name, true);
            }
            return;
        }

        var svcProxy = drive.ResolveService(parts[0])
            ?? throw new InvalidOperationException($"CapRpc service '{parts[0]}' not found.");

        if (parts.Length == 1)
        {
            foreach (var sig in drive.Client.DescribeMembers(svcProxy.Handle))
            {
                WriteItemObject(WrapDisplay(ToMethodInfo(parts[0], sig), "Id", "Name", "Input", "Output"), FormatFullPath($"{parts[0]}/{sig.Name}"), false);
            }
            return;
        }

        var methodSig = svcProxy.ResolveMember(parts[1])
            ?? throw new InvalidOperationException($"CapRpc method '{parts[0]}.{parts[1]}' not found.");
        WriteItemObject(WrapDisplay(ToMethodInfo(parts[0], methodSig), "Id", "Name", "Input", "Output"), FormatFullPath($"{parts[0]}/{methodSig.Name}"), false);
    }

    protected override void GetChildNames(string path, ReturnContainers returnContainers)
    {
        var drive = GetDrive();
        var parts = SplitSegments(NormalizeToRel(path));
        if (parts.Length == 0)
        {
            if (returnContainers == ReturnContainers.ReturnAllContainers)
            {
                foreach (var name in drive.ListServiceNames())
                    WriteItemObject(name, FormatFullPath(name), true);
            }
            return;
        }

        if (parts.Length == 1)
        {
            var svcProxy = drive.ResolveService(parts[0]);
            if (svcProxy is null)
                return;
            foreach (var sig in drive.Client.DescribeMembers(svcProxy.Handle))
                WriteItemObject(sig.Name, FormatFullPath($"{parts[0]}/{sig.Name}"), false);
        }
    }

    protected override bool HasChildItems(string path)
    {
        var drive = GetDrive();
        var parts = SplitSegments(NormalizeToRel(path));
        if (parts.Length == 0)
            return drive.ListServiceNames().Count > 0;
        if (parts.Length == 1)
        {
            var proxy = drive.ResolveService(parts[0]);
            return proxy is not null && proxy.CachedMemberCount > 0;
        }
        return false;
    }

    public IContentReader GetContentReader(string path)
    {
        var drive = GetDrive();
        var parts = SplitSegments(NormalizeToRel(path));
        if (parts.Length != 2)
            throw new InvalidOperationException($"Get-Content on cap:\\ requires a service\\method path, got '{path}'.");

        var proxy = drive.ResolveService(parts[0])
            ?? throw new InvalidOperationException($"CapRpc service '{parts[0]}' not found.");
        var sig = proxy.ResolveMember(parts[1])
            ?? throw new InvalidOperationException($"CapRpc method '{parts[0]}.{parts[1]}' not found.");

        if (sig.Input != CapRpcKind.Empty)
            throw new InvalidOperationException($"CapRpc method '{parts[0]}.{sig.Name}' expects input kind {sig.Input}; call it on (Get-Item cap:\\{parts[0]}) or $cap.{parts[0]}.");

        var reply = drive.Client.Invoke(proxy.Handle, sig.Id, CapRpcValue.Empty);
        var obj = reply.Kind == CapRpcKind.Object
            ? new CapRpcObject(drive.Client, reply.HandleValue)
            : reply.ToClrObject();

        var lines = obj switch
        {
            null => Array.Empty<string>(),
            string s when s.Length == 0 => Array.Empty<string>(),
            string s => s.Replace("\r\n", "\n").TrimEnd('\n').Split('\n'),
            _ => new[] { obj.ToString() ?? string.Empty }
        };
        return new LinesContentReader(lines);
    }

    public object? GetContentReaderDynamicParameters(string path) => null;

    public IContentWriter GetContentWriter(string path) =>
        throw new NotSupportedException("CapRpc drives are read-only for Set-Content; invoke mutating methods via $cap.<service>.<method>(...).");

    public object? GetContentWriterDynamicParameters(string path) => null;

    public void ClearContent(string path) =>
        throw new NotSupportedException("Clear-Content is not supported on CapRpc drives.");

    public object? ClearContentDynamicParameters(string path) => null;

    protected override string GetChildName(string path) =>
        base.GetChildName(path?.Replace('\\', Path.DirectorySeparatorChar) ?? string.Empty);

    protected override string GetParentPath(string path, string? root) =>
        base.GetParentPath(
            path?.Replace('\\', Path.DirectorySeparatorChar) ?? string.Empty,
            root?.Replace('\\', Path.DirectorySeparatorChar));

    protected override string MakePath(string parent, string child) =>
        base.MakePath(
            parent?.Replace('\\', Path.DirectorySeparatorChar) ?? string.Empty,
            child?.Replace('\\', Path.DirectorySeparatorChar) ?? string.Empty);

    protected override string NormalizeRelativePath(string path, string basePath) =>
        base.NormalizeRelativePath(
            path?.Replace('\\', Path.DirectorySeparatorChar) ?? string.Empty,
            basePath?.Replace('\\', Path.DirectorySeparatorChar) ?? string.Empty);

    private CapRpcDriveInfo GetDrive()
    {
        if (PSDriveInfo is CapRpcDriveInfo capDrive)
            return capDrive;

        if (PSDriveInfo != null)
        {
            var bound = CapRpcDriveRegistry.TryGet(PSDriveInfo.Name);
            if (bound.HasValue)
                return new CapRpcDriveInfo(PSDriveInfo, bound.Value.Client, bound.Value.RootHandle);
        }

        throw new InvalidOperationException("CapRpcProvider requires a CapRpcDriveInfo or registered ICapRpcClient.");
    }

    private string NormalizeToRel(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        var cleaned = path.Replace('\\', '/');
        var drivePrefix = PSDriveInfo != null ? $"{PSDriveInfo.Name}:" : string.Empty;
        if (!string.IsNullOrEmpty(drivePrefix) &&
            cleaned.StartsWith(drivePrefix, StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[drivePrefix.Length..];
        }
        else if (cleaned.IndexOf(':') is > 0 and var colon && !cleaned[..colon].Contains('/'))
        {
            cleaned = cleaned[(colon + 1)..];
        }

        return cleaned.Trim('/');
    }

    private string FormatFullPath(string rel)
    {
        var driveName = PSDriveInfo?.Name ?? "cap";
        return string.IsNullOrEmpty(rel) ? $"{driveName}:\\" : $"{driveName}:\\{rel.Replace('/', '\\')}";
    }

    private static string[] SplitSegments(string rel) =>
        string.IsNullOrEmpty(rel)
            ? Array.Empty<string>()
            : rel.Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static CapRpcMethodInfo ToMethodInfo(string service, CapRpcSignature sig) => new()
    {
        Service = service,
        Name = sig.Name,
        Id = sig.Id,
        Input = sig.Input,
        Output = sig.Output
    };

    private static PSObject WrapDisplay(object item, params string[] defaultProperties)
    {
        var ps = PSObject.AsPSObject(item);
        ps.Members.Remove("PSStandardMembers");
        var std = new PSMemberSet(
            "PSStandardMembers",
            new PSMemberInfo[] { new PSPropertySet("DefaultDisplayPropertySet", defaultProperties) });
        ps.Members.Add(std);
        return ps;
    }

    private sealed class LinesContentReader : IContentReader
    {
        private readonly string[] _lines;
        private int _index;

        public LinesContentReader(string[] lines) => _lines = lines;

        public IList Read(long readCount)
        {
            if (_index >= _lines.Length)
                return Array.Empty<string>();
            var count = readCount <= 0
                ? _lines.Length - _index
                : (int)Math.Min(readCount, _lines.Length - _index);
            var slice = new string[count];
            Array.Copy(_lines, _index, slice, 0, count);
            _index += count;
            return slice;
        }

        public void Seek(long offset, SeekOrigin origin)
        {
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _index + offset,
                SeekOrigin.End => _lines.Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            _index = (int)Math.Clamp(target, 0, _lines.Length);
        }

        public void Close() { }
        public void Dispose() { }
    }
}
