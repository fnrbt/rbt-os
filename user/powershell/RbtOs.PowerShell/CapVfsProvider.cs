using System.Management.Automation;
using System.Management.Automation.Provider;
using System.Text;

namespace RbtOs.PowerShell;

/// <summary>
/// Rich item emitted by <see cref="CapVfsProvider"/> into PowerShell pipelines.
/// </summary>
public sealed class CapVfsItemInfo
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public required CapVfsKind Kind { get; init; }
    public required long Size { get; init; }
    public bool IsContainer => Kind == CapVfsKind.Dir;
    public string Mode => IsContainer ? "d----" : "-a---";

    public override string ToString() => FullPath;
}

/// <summary>
/// <see cref="PSDriveInfo"/> binding a PowerShell drive (e.g. <c>vfs:\</c>) directly to an
/// explicit <see cref="ICapVfs"/> capability grant with zero POSIX wrapper.
/// </summary>
public sealed class CapVfsDriveInfo : PSDriveInfo
{
    public ICapVfs Vfs { get; }

    public CapVfsDriveInfo(PSDriveInfo driveInfo, ICapVfs vfs)
        : base(driveInfo)
    {
        Vfs = vfs ?? throw new ArgumentNullException(nameof(vfs));
    }
}

/// <summary>
/// Registry mapping drive roots to explicit <see cref="ICapVfs"/> capability grants
/// when mounting via <c>New-PSDrive -PSProvider CapVfs</c> in an in-process runspace.
/// </summary>
public static class CapVfsDriveRegistry
{
    private static readonly Dictionary<string, ICapVfs> Grants = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Lock = new();

    public static void Register(string driveName, ICapVfs vfs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(driveName);
        ArgumentNullException.ThrowIfNull(vfs);
        lock (Lock)
            Grants[driveName] = vfs;
    }

    public static ICapVfs? TryGet(string driveName)
    {
        lock (Lock)
            return Grants.TryGetValue(driveName, out var vfs) ? vfs : null;
    }

    public static void Unregister(string driveName)
    {
        lock (Lock)
            Grants.Remove(driveName);
    }
}

/// <summary>
/// Native PowerShell <see cref="NavigationCmdletProvider"/> backed directly by rbt-os
/// <see cref="ICapVfs"/> (<c>VfsScope</c>). Supports <c>Get-ChildItem</c>, <c>Get-Item</c>,
/// <c>Test-Path</c>, <c>New-Item</c>, <c>Remove-Item</c>, <c>Rename-Item</c>, and
/// <c>Set-Location</c> over capability-scoped <c>vfs:\</c> drives with no POSIX wrapper.
/// </summary>
[CmdletProvider("CapVfs", ProviderCapabilities.ShouldProcess)]
public sealed class CapVfsProvider : NavigationCmdletProvider
{
    protected override PSDriveInfo NewDrive(PSDriveInfo drive)
    {
        if (drive is CapVfsDriveInfo already)
            return already;

        var vfs = CapVfsDriveRegistry.TryGet(drive.Name)
            ?? throw new InvalidOperationException($"No ICapVfs capability registered for drive '{drive.Name}'.");
        return new CapVfsDriveInfo(drive, vfs);
    }

    protected override bool IsValidPath(string path)
    {
        try
        {
            _ = MemCapVfs.SplitAndValidate(NormalizeToRel(path));
            return true;
        }
        catch (CapVfsException)
        {
            return false;
        }
    }

    protected override bool ItemExists(string path)
    {
        var vfs = GetVfs();
        var rel = NormalizeToRel(path);
        try
        {
            _ = vfs.Stat(rel);
            return true;
        }
        catch (CapVfsException ex) when (ex.Error == CapVfsError.NotFound)
        {
            return false;
        }
    }

    protected override bool IsItemContainer(string path)
    {
        var vfs = GetVfs();
        var rel = NormalizeToRel(path);
        try
        {
            return vfs.Stat(rel).Kind == CapVfsKind.Dir;
        }
        catch (CapVfsException ex) when (ex.Error == CapVfsError.NotFound)
        {
            return false;
        }
    }

    protected override void GetItem(string path)
    {
        var vfs = GetVfs();
        var rel = NormalizeToRel(path);
        var st = vfs.Stat(rel);
        var name = string.IsNullOrEmpty(rel) ? string.Empty : rel.Split('/')[^1];
        WriteItemObject(ToItemInfo(name, rel, st.Kind, st.Size), FormatFullPath(rel), st.Kind == CapVfsKind.Dir);
    }

    protected override void GetChildItems(string path, bool recurse)
    {
        var vfs = GetVfs();
        var rel = NormalizeToRel(path);
        var st = vfs.Stat(rel);
        if (st.Kind != CapVfsKind.Dir)
        {
            var leaf = rel.Split('/')[^1];
            WriteItemObject(ToItemInfo(leaf, rel, st.Kind, st.Size), FormatFullPath(rel), false);
            return;
        }

        foreach (var entry in vfs.List(rel))
        {
            var childRel = string.IsNullOrEmpty(rel) ? entry.Name : $"{rel}/{entry.Name}";
            var isDir = entry.Kind == CapVfsKind.Dir;
            WriteItemObject(ToItemInfo(entry.Name, childRel, entry.Kind, entry.Size), FormatFullPath(childRel), isDir);
            if (recurse && isDir)
                GetChildItems(childRel, true);
        }
    }

    protected override void GetChildNames(string path, ReturnContainers returnContainers)
    {
        var vfs = GetVfs();
        var rel = NormalizeToRel(path);
        foreach (var entry in vfs.List(rel))
        {
            var isDir = entry.Kind == CapVfsKind.Dir;
            if (returnContainers == ReturnContainers.ReturnAllContainers || !isDir)
                WriteItemObject(entry.Name, FormatFullPath(string.IsNullOrEmpty(rel) ? entry.Name : $"{rel}/{entry.Name}"), isDir);
        }
    }

    protected override bool HasChildItems(string path)
    {
        var vfs = GetVfs();
        var rel = NormalizeToRel(path);
        try
        {
            return vfs.Stat(rel).Kind == CapVfsKind.Dir && vfs.List(rel).Count > 0;
        }
        catch (CapVfsException)
        {
            return false;
        }
    }

    protected override void NewItem(string path, string? itemTypeName, object? newItemValue)
    {
        var vfs = GetVfs();
        var rel = NormalizeToRel(path);
        var isDir = string.Equals(itemTypeName, "Directory", StringComparison.OrdinalIgnoreCase)
            || string.Equals(itemTypeName, "Container", StringComparison.OrdinalIgnoreCase);

        if (!ShouldProcess(FormatFullPath(rel), isDir ? "Create directory" : "Create file"))
            return;

        if (isDir)
        {
            vfs.Mkdir(rel);
            WriteItemObject(ToItemInfo(GetLeaf(rel), rel, CapVfsKind.Dir, 0), FormatFullPath(rel), true);
        }
        else
        {
            var bytes = newItemValue switch
            {
                byte[] b => b,
                string s => Encoding.UTF8.GetBytes(s),
                null => Array.Empty<byte>(),
                _ => Encoding.UTF8.GetBytes(newItemValue.ToString() ?? string.Empty)
            };
            vfs.Write(rel, bytes);
            WriteItemObject(ToItemInfo(GetLeaf(rel), rel, CapVfsKind.File, bytes.Length), FormatFullPath(rel), false);
        }
    }

    protected override void RemoveItem(string path, bool recurse)
    {
        var vfs = GetVfs();
        var rel = NormalizeToRel(path);
        if (!ShouldProcess(FormatFullPath(rel), "Remove item"))
            return;

        var st = vfs.Stat(rel);
        if (st.Kind == CapVfsKind.Dir && recurse)
        {
            foreach (var child in vfs.List(rel))
            {
                var childRel = string.IsNullOrEmpty(rel) ? child.Name : $"{rel}/{child.Name}";
                RemoveItem(childRel, true);
            }
        }
        vfs.Unlink(rel);
    }

    protected override void RenameItem(string path, string newName)
    {
        var vfs = GetVfs();
        var oldRel = NormalizeToRel(path);
        var parent = GetParentRel(oldRel);
        var newRel = string.IsNullOrEmpty(parent) ? newName : $"{parent}/{newName}";

        if (!ShouldProcess(FormatFullPath(oldRel), $"Rename to {newName}"))
            return;

        vfs.Rename(oldRel, newRel);
        var st = vfs.Stat(newRel);
        WriteItemObject(ToItemInfo(GetLeaf(newRel), newRel, st.Kind, st.Size), FormatFullPath(newRel), st.Kind == CapVfsKind.Dir);
    }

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

    private ICapVfs GetVfs()
    {
        if (PSDriveInfo is CapVfsDriveInfo capDrive)
            return capDrive.Vfs;

        if (PSDriveInfo != null)
        {
            var registered = CapVfsDriveRegistry.TryGet(PSDriveInfo.Name);
            if (registered != null)
                return registered;
        }

        throw new InvalidOperationException("CapVfsProvider requires a CapVfsDriveInfo or registered ICapVfs capability.");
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
        var driveName = PSDriveInfo?.Name ?? "vfs";
        return string.IsNullOrEmpty(rel) ? $"{driveName}:\\" : $"{driveName}:\\{rel.Replace('/', '\\')}";
    }

    private CapVfsItemInfo ToItemInfo(string name, string rel, CapVfsKind kind, long size) => new()
    {
        Name = name,
        FullPath = FormatFullPath(rel),
        Kind = kind,
        Size = size
    };

    private static string GetLeaf(string rel)
    {
        if (string.IsNullOrEmpty(rel))
            return string.Empty;
        var idx = rel.LastIndexOf('/');
        return idx < 0 ? rel : rel[(idx + 1)..];
    }

    private static string GetParentRel(string rel)
    {
        if (string.IsNullOrEmpty(rel))
            return string.Empty;
        var idx = rel.LastIndexOf('/');
        return idx < 0 ? string.Empty : rel[..idx];
    }
}
