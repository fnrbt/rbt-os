using System.Text;

namespace RbtOs.PowerShell;

public enum CapVfsKind
{
    File,
    Dir
}

public readonly record struct CapVfsStat(CapVfsKind Kind, long Size);

public readonly record struct CapVfsEntry(string Name, CapVfsKind Kind, long Size);

/// <summary>
/// Error codes mirroring <c>services/storage/vfs_scope.fs</c> <c>ScopeError</c>.
/// </summary>
public enum CapVfsError
{
    Revoked,
    InvalidPath,
    Denied,
    QuotaExceeded,
    EntryLimitExceeded,
    NotFound,
    AlreadyExists,
    IsDirectory,
    NotDirectory,
    NotEmpty,
    BackendError
}

public sealed class CapVfsException : IOException
{
    public CapVfsError Error { get; }

    public CapVfsException(CapVfsError error, string message) : base(message)
    {
        Error = error;
    }
}

/// <summary>
/// Native capability-scoped VFS interface matching rbt-os <c>VfsScope</c>
/// with zero POSIX path wrapper or ambient filesystem authority.
/// </summary>
public interface ICapVfs
{
    bool IsReadOnly => false;
    CapVfsStat Stat(string relPath);
    IReadOnlyList<CapVfsEntry> List(string relPath);
    byte[] Read(string relPath);
    void Write(string relPath, byte[] data);
    void Mkdir(string relPath);
    void Unlink(string relPath);
    void Rename(string oldRelPath, string newRelPath);
}

/// <summary>
/// In-memory <see cref="ICapVfs"/> implementation enforcing subtree path normalization,
/// directory/file semantics, read/write rights, and revocation for unit/integration tests.
/// </summary>
public sealed class MemCapVfs : ICapVfs
{
    private sealed class Node
    {
        public CapVfsKind Kind { get; }
        public byte[] Data { get; set; } = Array.Empty<byte>();
        public Dictionary<string, Node> Children { get; } = new(StringComparer.Ordinal);

        public Node(CapVfsKind kind) => Kind = kind;
    }

    private readonly Node _root = new(CapVfsKind.Dir);
    private readonly bool _readOnly;
    private readonly object _lock = new();
    private bool _revoked;

    public MemCapVfs(bool readOnly = false)
    {
        _readOnly = readOnly;
    }

    public bool IsReadOnly => _readOnly;

    public void Revoke()
    {
        lock (_lock)
            _revoked = true;
    }

    public CapVfsStat Stat(string relPath)
    {
        lock (_lock)
        {
            EnsureLive();
            var segments = SplitAndValidate(relPath);
            var node = ResolveNode(segments);
            return new CapVfsStat(node.Kind, node.Kind == CapVfsKind.File ? node.Data.Length : 0);
        }
    }

    public IReadOnlyList<CapVfsEntry> List(string relPath)
    {
        lock (_lock)
        {
            EnsureLive();
            var segments = SplitAndValidate(relPath);
            var node = ResolveNode(segments);
            if (node.Kind != CapVfsKind.Dir)
                throw new CapVfsException(CapVfsError.NotDirectory, $"Not a directory: '{relPath}'");

            return node.Children
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new CapVfsEntry(
                    kv.Key,
                    kv.Value.Kind,
                    kv.Value.Kind == CapVfsKind.File ? kv.Value.Data.Length : 0))
                .ToArray();
        }
    }

    public byte[] Read(string relPath)
    {
        lock (_lock)
        {
            EnsureLive();
            var segments = SplitAndValidate(relPath);
            var node = ResolveNode(segments);
            if (node.Kind != CapVfsKind.File)
                throw new CapVfsException(CapVfsError.IsDirectory, $"Is a directory: '{relPath}'");

            var copy = new byte[node.Data.Length];
            Buffer.BlockCopy(node.Data, 0, copy, 0, copy.Length);
            return copy;
        }
    }

    public void Write(string relPath, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        lock (_lock)
        {
            EnsureWritable();
            var segments = SplitAndValidate(relPath);
            if (segments.Length == 0)
                throw new CapVfsException(CapVfsError.IsDirectory, "Cannot write to root directory.");

            var parent = ResolveParent(segments, out var leaf);
            if (parent.Children.TryGetValue(leaf, out var existing))
            {
                if (existing.Kind == CapVfsKind.Dir)
                    throw new CapVfsException(CapVfsError.IsDirectory, $"Is a directory: '{relPath}'");
                existing.Data = data.ToArray();
            }
            else
            {
                var file = new Node(CapVfsKind.File) { Data = data.ToArray() };
                parent.Children[leaf] = file;
            }
        }
    }

    public void WriteUtf8(string relPath, string content) =>
        Write(relPath, Encoding.UTF8.GetBytes(content ?? string.Empty));

    public string ReadUtf8(string relPath) =>
        Encoding.UTF8.GetString(Read(relPath));

    public void Mkdir(string relPath)
    {
        lock (_lock)
        {
            EnsureWritable();
            var segments = SplitAndValidate(relPath);
            if (segments.Length == 0)
                throw new CapVfsException(CapVfsError.AlreadyExists, "Root directory already exists.");

            var parent = ResolveParent(segments, out var leaf);
            if (parent.Children.ContainsKey(leaf))
                throw new CapVfsException(CapVfsError.AlreadyExists, $"Entry already exists: '{relPath}'");

            parent.Children[leaf] = new Node(CapVfsKind.Dir);
        }
    }

    public void Unlink(string relPath)
    {
        lock (_lock)
        {
            EnsureWritable();
            var segments = SplitAndValidate(relPath);
            if (segments.Length == 0)
                throw new CapVfsException(CapVfsError.Denied, "Cannot unlink root directory.");

            var parent = ResolveParent(segments, out var leaf);
            if (!parent.Children.TryGetValue(leaf, out var target))
                throw new CapVfsException(CapVfsError.NotFound, $"Not found: '{relPath}'");
            if (target.Kind == CapVfsKind.Dir && target.Children.Count > 0)
                throw new CapVfsException(CapVfsError.NotEmpty, $"Directory not empty: '{relPath}'");

            parent.Children.Remove(leaf);
        }
    }

    public void Rename(string oldRelPath, string newRelPath)
    {
        lock (_lock)
        {
            EnsureWritable();
            var oldSegs = SplitAndValidate(oldRelPath);
            var newSegs = SplitAndValidate(newRelPath);
            if (oldSegs.Length == 0 || newSegs.Length == 0)
                throw new CapVfsException(CapVfsError.Denied, "Cannot rename root directory.");

            var oldParent = ResolveParent(oldSegs, out var oldLeaf);
            if (!oldParent.Children.TryGetValue(oldLeaf, out var target))
                throw new CapVfsException(CapVfsError.NotFound, $"Not found: '{oldRelPath}'");

            var newParent = ResolveParent(newSegs, out var newLeaf);
            if (newParent.Children.ContainsKey(newLeaf))
                throw new CapVfsException(CapVfsError.AlreadyExists, $"Destination exists: '{newRelPath}'");

            oldParent.Children.Remove(oldLeaf);
            newParent.Children[newLeaf] = target;
        }
    }

    private void EnsureLive()
    {
        if (_revoked)
            throw new CapVfsException(CapVfsError.Revoked, "VfsScope capability has been revoked.");
    }

    private void EnsureWritable()
    {
        EnsureLive();
        if (_readOnly)
            throw new CapVfsException(CapVfsError.Denied, "VfsScope capability is read-only.");
    }

    private Node ResolveNode(string[] segments)
    {
        var cur = _root;
        foreach (var seg in segments)
        {
            if (cur.Kind != CapVfsKind.Dir)
                throw new CapVfsException(CapVfsError.NotDirectory, $"Parent is not a directory: '{seg}'");
            if (!cur.Children.TryGetValue(seg, out var next))
                throw new CapVfsException(CapVfsError.NotFound, $"Not found: '{string.Join('/', segments)}'");
            cur = next;
        }
        return cur;
    }

    private Node ResolveParent(string[] segments, out string leaf)
    {
        leaf = segments[^1];
        var cur = _root;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (cur.Kind != CapVfsKind.Dir)
                throw new CapVfsException(CapVfsError.NotDirectory, $"Parent is not a directory: '{segments[i]}'");
            if (!cur.Children.TryGetValue(segments[i], out var next))
                throw new CapVfsException(CapVfsError.NotFound, $"Parent directory not found: '{segments[i]}'");
            cur = next;
        }
        if (cur.Kind != CapVfsKind.Dir)
            throw new CapVfsException(CapVfsError.NotDirectory, "Parent is not a directory.");
        return cur;
    }

    internal static string[] SplitAndValidate(string? relPath)
    {
        if (string.IsNullOrEmpty(relPath))
            return Array.Empty<string>();

        var normalized = relPath.Replace('\\', '/').Trim('/');
        if (normalized.Length == 0)
            return Array.Empty<string>();

        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 32)
            throw new CapVfsException(CapVfsError.InvalidPath, "Path depth exceeds VfsScope limit (32).");

        foreach (var part in parts)
        {
            if (part is "." or ".." || part.Length > 56 || part.Contains('\0'))
                throw new CapVfsException(CapVfsError.InvalidPath, $"Invalid VfsScope path segment: '{part}'");
        }
        return parts;
    }
}
