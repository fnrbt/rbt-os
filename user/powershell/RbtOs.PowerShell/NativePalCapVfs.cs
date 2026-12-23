using System.Runtime.InteropServices;
using System.Text;

namespace RbtOs.PowerShell;

/// <summary>
/// Native ring-3 <see cref="ICapVfs"/> implementation P/Invoking rbt-os
/// <c>rbt_pal_vfs_*</c> capability syscalls through the statically linked host
/// self-handle (<c>rbt_avalonia_shim</c>) on <c>RBT_PAL_VFS_CAP_DEFAULT</c> (3).
/// </summary>
public sealed class NativePalCapVfs : ICapVfs
{
    public const ulong DefaultVfsCap = 3UL;

    private const string ShimLib = "rbt_avalonia_shim";
    private const uint VfsRightRead = 1U;
    private const uint VfsRightWrite = 2U;
    private const int MaxChunkBytes = 65536;
    private const int MaxListEntries = 64;

    // Positive error codes matching user/dotnet-pal/rbt_pal.h.
    private const int RbtEPerm = 1;
    private const int RbtENoEnt = 2;
    private const int RbtENoMem = 12;
    private const int RbtEAcces = 13;
    private const int RbtEInval = 22;
    private const int RbtERevoked = 130;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct NativeVfsStat
    {
        public uint IsDir;
        public uint Reserved;
        public long Size;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private unsafe struct NativeVfsDirent
    {
        public uint IsDir;
        public uint NameLen;
        public long Size;
        public fixed byte Name[64];
    }

    [DllImport(ShimLib, EntryPoint = "rbt_pal_errno", ExactSpelling = true)]
    private static extern unsafe int* NativeErrno();

    [DllImport(ShimLib, EntryPoint = "rbt_pal_vfs_open", ExactSpelling = true)]
    private static extern unsafe long NativeOpen(ulong vfsCap, byte* relPath, nuint pathLen, uint openRights);

    [DllImport(ShimLib, EntryPoint = "rbt_pal_vfs_read", ExactSpelling = true)]
    private static extern unsafe long NativeRead(ulong vfsCap, long fd, ulong offset, byte* dst, nuint len);

    [DllImport(ShimLib, EntryPoint = "rbt_pal_vfs_write", ExactSpelling = true)]
    private static extern unsafe long NativeWrite(ulong vfsCap, long fd, ulong offset, byte* src, nuint len);

    [DllImport(ShimLib, EntryPoint = "rbt_pal_vfs_stat", ExactSpelling = true)]
    private static extern unsafe int NativeStat(ulong vfsCap, byte* relPath, nuint pathLen, out NativeVfsStat outStat);

    [DllImport(ShimLib, EntryPoint = "rbt_pal_vfs_close", ExactSpelling = true)]
    private static extern int NativeClose(ulong vfsCap, long fd);

    [DllImport(ShimLib, EntryPoint = "rbt_pal_vfs_unlink", ExactSpelling = true)]
    private static extern unsafe int NativeUnlink(ulong vfsCap, byte* relPath, nuint pathLen);

    [DllImport(ShimLib, EntryPoint = "rbt_pal_vfs_mkdir", ExactSpelling = true)]
    private static extern unsafe int NativeMkdir(ulong vfsCap, byte* relPath, nuint pathLen);

    [DllImport(ShimLib, EntryPoint = "rbt_pal_vfs_list", ExactSpelling = true)]
    private static extern unsafe long NativeList(
        ulong vfsCap,
        byte* relPath,
        nuint pathLen,
        NativeVfsDirent* outEntries,
        nuint maxEntries,
        ulong* outTotal);

    [DllImport(ShimLib, EntryPoint = "rbt_pal_vfs_rename", ExactSpelling = true)]
    private static extern unsafe int NativeRename(
        ulong vfsCap,
        byte* oldRelPath,
        nuint oldPathLen,
        byte* newRelPath,
        nuint newPathLen);

    [DllImport(ShimLib, EntryPoint = "rbt_pal_vfs_truncate", ExactSpelling = true)]
    private static extern int NativeTruncate(ulong vfsCap, long fd, ulong newSize);

    private readonly ulong _vfsCap;

    public NativePalCapVfs(ulong vfsCap = DefaultVfsCap)
    {
        _vfsCap = vfsCap;
    }

    public ulong VfsCap => _vfsCap;

    /// <summary>
    /// Attempts to probe the native ring-3 <c>VfsScope</c> capability on <paramref name="vfsCap"/>.
    /// Returns <see langword="true"/> when running inside rbt-os CoreCLR with <c>rbt_pal_vfs_*</c> bound.
    /// </summary>
    public static unsafe bool TryProbe(ulong vfsCap = DefaultVfsCap)
    {
        try
        {
            return NativeStat(vfsCap, null, 0, out _) == 0;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// Returns a live <see cref="NativePalCapVfs"/> when running inside rbt-os,
    /// otherwise falls back cleanly to an in-memory <see cref="MemCapVfs"/>.
    /// </summary>
    public static ICapVfs CreateOrFallback(ulong vfsCap = DefaultVfsCap) =>
        TryProbe(vfsCap) ? new NativePalCapVfs(vfsCap) : new MemCapVfs();

    public unsafe CapVfsStat Stat(string relPath)
    {
        var pathBytes = NormalizePathBytes(relPath);
        fixed (byte* ptr = pathBytes)
        {
            var rc = NativeStat(_vfsCap, pathBytes.Length == 0 ? null : ptr, (nuint)pathBytes.Length, out var st);
            if (rc != 0)
                throw CreateException($"stat '{relPath}'");
            return new CapVfsStat(st.IsDir != 0 ? CapVfsKind.Dir : CapVfsKind.File, st.Size);
        }
    }

    public unsafe IReadOnlyList<CapVfsEntry> List(string relPath)
    {
        var pathBytes = NormalizePathBytes(relPath);
        var entries = new NativeVfsDirent[MaxListEntries];
        ulong total = 0;

        fixed (byte* pPath = pathBytes)
        fixed (NativeVfsDirent* pEntries = entries)
        {
            var count = NativeList(
                _vfsCap,
                pathBytes.Length == 0 ? null : pPath,
                (nuint)pathBytes.Length,
                pEntries,
                (nuint)entries.Length,
                &total);
            if (count < 0)
                throw CreateException($"list '{relPath}'");

            var list = new List<CapVfsEntry>((int)count);
            for (var i = 0; i < (int)count; i++)
            {
                var ent = entries[i];
                var nameLen = Math.Min((int)ent.NameLen, 56);
                var name = Encoding.ASCII.GetString(ent.Name, nameLen);
                list.Add(new CapVfsEntry(
                    name,
                    ent.IsDir != 0 ? CapVfsKind.Dir : CapVfsKind.File,
                    ent.Size));
            }
            return list;
        }
    }

    public unsafe byte[] Read(string relPath)
    {
        var pathBytes = NormalizePathBytes(relPath);
        if (pathBytes.Length == 0)
            throw new CapVfsException(CapVfsError.IsDirectory, "Cannot read root directory.");

        long fd;
        fixed (byte* pPath = pathBytes)
        {
            fd = NativeOpen(_vfsCap, pPath, (nuint)pathBytes.Length, VfsRightRead);
        }
        if (fd <= 0)
            throw CreateException($"open(R) '{relPath}'");

        try
        {
            using var ms = new MemoryStream();
            var chunk = new byte[MaxChunkBytes];
            ulong offset = 0;
            fixed (byte* pChunk = chunk)
            {
                while (true)
                {
                    var n = NativeRead(_vfsCap, fd, offset, pChunk, (nuint)chunk.Length);
                    if (n < 0)
                        throw CreateException($"read '{relPath}'");
                    if (n == 0)
                        break;
                    ms.Write(chunk, 0, (int)n);
                    offset += (ulong)n;
                    if (n < chunk.Length)
                        break;
                }
            }
            return ms.ToArray();
        }
        finally
        {
            _ = NativeClose(_vfsCap, fd);
        }
    }

    public unsafe void Write(string relPath, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var pathBytes = NormalizePathBytes(relPath);
        if (pathBytes.Length == 0)
            throw new CapVfsException(CapVfsError.IsDirectory, "Cannot write root directory.");

        long fd;
        fixed (byte* pPath = pathBytes)
        {
            fd = NativeOpen(_vfsCap, pPath, (nuint)pathBytes.Length, VfsRightRead | VfsRightWrite);
        }
        if (fd <= 0)
            throw CreateException($"open(RW) '{relPath}'");

        try
        {
            if (NativeTruncate(_vfsCap, fd, 0) != 0)
                throw CreateException($"truncate '{relPath}'");

            if (data.Length == 0)
                return;

            var offset = 0;
            fixed (byte* pData = data)
            {
                while (offset < data.Length)
                {
                    var toWrite = Math.Min(MaxChunkBytes, data.Length - offset);
                    var n = NativeWrite(_vfsCap, fd, (ulong)offset, pData + offset, (nuint)toWrite);
                    if (n < 0)
                        throw CreateException($"write '{relPath}'");
                    if (n == 0)
                        throw new CapVfsException(CapVfsError.BackendError, $"Zero-byte write to '{relPath}'.");
                    offset += (int)n;
                }
            }
        }
        finally
        {
            _ = NativeClose(_vfsCap, fd);
        }
    }

    public unsafe void Mkdir(string relPath)
    {
        var pathBytes = NormalizePathBytes(relPath);
        if (pathBytes.Length == 0)
            throw new CapVfsException(CapVfsError.AlreadyExists, "Root directory already exists.");

        fixed (byte* pPath = pathBytes)
        {
            if (NativeMkdir(_vfsCap, pPath, (nuint)pathBytes.Length) != 0)
                throw CreateException($"mkdir '{relPath}'");
        }
    }

    public unsafe void Unlink(string relPath)
    {
        var pathBytes = NormalizePathBytes(relPath);
        if (pathBytes.Length == 0)
            throw new CapVfsException(CapVfsError.Denied, "Cannot unlink root directory.");

        fixed (byte* pPath = pathBytes)
        {
            if (NativeUnlink(_vfsCap, pPath, (nuint)pathBytes.Length) != 0)
                throw CreateException($"unlink '{relPath}'");
        }
    }

    public unsafe void Rename(string oldRelPath, string newRelPath)
    {
        var oldBytes = NormalizePathBytes(oldRelPath);
        var newBytes = NormalizePathBytes(newRelPath);
        if (oldBytes.Length == 0 || newBytes.Length == 0)
            throw new CapVfsException(CapVfsError.Denied, "Cannot rename root directory.");

        fixed (byte* pOld = oldBytes)
        fixed (byte* pNew = newBytes)
        {
            if (NativeRename(_vfsCap, pOld, (nuint)oldBytes.Length, pNew, (nuint)newBytes.Length) != 0)
                throw CreateException($"rename '{oldRelPath}' -> '{newRelPath}'");
        }
    }

    private static byte[] NormalizePathBytes(string? relPath)
    {
        var segments = MemCapVfs.SplitAndValidate(relPath);
        if (segments.Length == 0)
            return Array.Empty<byte>();
        return Encoding.ASCII.GetBytes(string.Join('/', segments));
    }

    private static unsafe int GetLastErrno()
    {
        try
        {
            var p = NativeErrno();
            return p != null ? *p : RbtEInval;
        }
        catch
        {
            return RbtEInval;
        }
    }

    private static CapVfsException CreateException(string operation)
    {
        var err = GetLastErrno();
        var mapped = err switch
        {
            RbtENoEnt => CapVfsError.NotFound,
            RbtEPerm or RbtEAcces => CapVfsError.Denied,
            RbtERevoked => CapVfsError.Revoked,
            RbtENoMem => CapVfsError.QuotaExceeded,
            RbtEInval => CapVfsError.InvalidPath,
            _ => CapVfsError.BackendError
        };
        return new CapVfsException(mapped, $"VfsScope {operation} failed (errno={err}).");
    }
}
