namespace RbtOs.PowerShell;

/// <summary>
/// Read-only <see cref="ICapVfs"/> backed by a POSIX directory (such as rbt-os's
/// capability-mounted <c>/pkg</c> bundle directory) for mounting a read-only
/// <c>pkg:\</c> PowerShell drive. All mutating operations fail with
/// <see cref="CapVfsError.Denied"/>, and path traversal outside the root is rejected.
/// </summary>
public sealed class ReadOnlyDirCapVfs : ICapVfs
{
    public const string DefaultPkgRoot = "/pkg";

    private readonly string _rootDir;
    private readonly string _rootPrefix;

    public ReadOnlyDirCapVfs(string rootDir = DefaultPkgRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDir);
        _rootDir = Path.GetFullPath(rootDir);
        _rootPrefix = _rootDir.EndsWith(Path.DirectorySeparatorChar)
            ? _rootDir
            : _rootDir + Path.DirectorySeparatorChar;
    }

    public string RootDirectory => _rootDir;
    public bool IsReadOnly => true;

    public CapVfsStat Stat(string relPath)
    {
        var full = ResolveSafePath(relPath);
        if (Directory.Exists(full))
            return new CapVfsStat(CapVfsKind.Dir, 0);
        if (File.Exists(full))
            return new CapVfsStat(CapVfsKind.File, new FileInfo(full).Length);
        throw new CapVfsException(CapVfsError.NotFound, $"Not found: '{relPath}'");
    }

    public IReadOnlyList<CapVfsEntry> List(string relPath)
    {
        var full = ResolveSafePath(relPath);
        if (File.Exists(full))
            throw new CapVfsException(CapVfsError.NotDirectory, $"Not a directory: '{relPath}'");
        if (!Directory.Exists(full))
            throw new CapVfsException(CapVfsError.NotFound, $"Not found: '{relPath}'");

        var entries = new List<CapVfsEntry>();
        foreach (var dir in Directory.EnumerateDirectories(full))
        {
            entries.Add(new CapVfsEntry(Path.GetFileName(dir), CapVfsKind.Dir, 0));
        }
        foreach (var file in Directory.EnumerateFiles(full))
        {
            long size = 0;
            try
            {
                size = new FileInfo(file).Length;
            }
            catch (IOException)
            {
            }
            entries.Add(new CapVfsEntry(Path.GetFileName(file), CapVfsKind.File, size));
        }
        entries.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return entries;
    }

    public byte[] Read(string relPath)
    {
        var full = ResolveSafePath(relPath);
        if (Directory.Exists(full))
            throw new CapVfsException(CapVfsError.IsDirectory, $"Is a directory: '{relPath}'");
        if (!File.Exists(full))
            throw new CapVfsException(CapVfsError.NotFound, $"Not found: '{relPath}'");
        return File.ReadAllBytes(full);
    }

    public void Write(string relPath, byte[] data) =>
        throw new CapVfsException(CapVfsError.Denied, $"Drive rooted at '{_rootDir}' is read-only.");

    public void Mkdir(string relPath) =>
        throw new CapVfsException(CapVfsError.Denied, $"Drive rooted at '{_rootDir}' is read-only.");

    public void Unlink(string relPath) =>
        throw new CapVfsException(CapVfsError.Denied, $"Drive rooted at '{_rootDir}' is read-only.");

    public void Rename(string oldRelPath, string newRelPath) =>
        throw new CapVfsException(CapVfsError.Denied, $"Drive rooted at '{_rootDir}' is read-only.");

    private string ResolveSafePath(string? relPath)
    {
        var segments = MemCapVfs.SplitAndValidate(relPath);
        if (segments.Length == 0)
            return _rootDir;

        var candidate = Path.GetFullPath(Path.Combine(_rootDir, Path.Combine(segments)));
        if (!string.Equals(candidate, _rootDir, StringComparison.Ordinal) &&
            !candidate.StartsWith(_rootPrefix, StringComparison.Ordinal))
        {
            throw new CapVfsException(CapVfsError.InvalidPath, $"Path escapes root '{_rootDir}': '{relPath}'");
        }
        return candidate;
    }
}
