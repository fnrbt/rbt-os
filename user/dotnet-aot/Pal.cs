// Direct P/Invoke bindings to rbt-os freestanding capability PAL (user/dotnet-pal/rbt_pal.c).
// Zero libc, zero POSIX, zero ambient filesystem paths.

using System.Runtime.InteropServices;

namespace RbtOs.DotNetAot
{
    [StructLayout(LayoutKind.Explicit, Size = 16)]
    public struct VfsStat
    {
        [FieldOffset(0)] public uint IsDir;
        [FieldOffset(4)] public uint Reserved;
        [FieldOffset(8)] public long Size;
    }

    [StructLayout(LayoutKind.Explicit, Size = 80)]
    public unsafe struct VfsDirent
    {
        [FieldOffset(0)] public uint IsDir;
        [FieldOffset(4)] public uint NameLen;
        [FieldOffset(8)] public long Size;
        [FieldOffset(16)] public byte Name0;
    }

    public static unsafe class Pal
    {
        // Default initial capability handles (matching user/dotnet-pal/rbt_pal.h).
        public const ulong PkgCapDefault = 1UL;
        public const ulong LogCapDefault = 2UL;
        public const ulong VfsCapDefault = 3UL;

        // VfsScope open rights bits (matching services/storage/vfs_scope.fs / rbt_pal.h).
        public const uint VfsRightRead = 1U << 0;
        public const uint VfsRightWrite = 1U << 1;

        // Positive error codes stored in %fs:8 errno slot (matching rbt_pal.h).
        public const int Ok = 0;
        public const int EPerm = 1;
        public const int ENoEnt = 2;
        public const int EAgain = 11;
        public const int ENoMem = 12;
        public const int EAcces = 13;
        public const int EInval = 22;
        public const int ENoSys = 38;
        public const int ERevoked = 130;

        private const string Lib = "rbt_pal";

        // Thread-local errno accessor backed by %fs:0 / %fs:8.
        [DllImport(Lib, EntryPoint = "rbt_pal_errno")]
        [SuppressGCTransition]
        public static extern int* ErrnoPtr();

        public static int LastError() => *ErrnoPtr();

        // Monotonic clock and cryptographic entropy.
        [DllImport(Lib, EntryPoint = "rbt_pal_clock_now_ns")]
        [SuppressGCTransition]
        public static extern int ClockNowNs(ulong* outNs);

        [DllImport(Lib, EntryPoint = "rbt_pal_get_random")]
        [SuppressGCTransition]
        public static extern int GetRandom(void* buf, nuint len);

        // Packages/1 content-addressed asset access (capability-scoped).
        [DllImport(Lib, EntryPoint = "rbt_pal_pkg_open_asset")]
        [SuppressGCTransition]
        public static extern long PkgOpenAsset(ulong pkgCap, ulong hashHi, ulong hashLo, ulong* outSize);

        [DllImport(Lib, EntryPoint = "rbt_pal_pkg_read_asset")]
        [SuppressGCTransition]
        public static extern long PkgReadAsset(long assetHandle, ulong offset, void* dst, nuint len);

        [DllImport(Lib, EntryPoint = "rbt_pal_pkg_close_asset")]
        [SuppressGCTransition]
        public static extern int PkgCloseAsset(long assetHandle);

        // Capability-scoped VfsScope operations (0x1014..0x101E).
        [DllImport(Lib, EntryPoint = "rbt_pal_vfs_open")]
        [SuppressGCTransition]
        public static extern long VfsOpen(ulong vfsCap, byte* relPath, nuint pathLen, uint openRights);

        [DllImport(Lib, EntryPoint = "rbt_pal_vfs_read")]
        [SuppressGCTransition]
        public static extern long VfsRead(ulong vfsCap, long fd, ulong offset, void* dst, nuint len);

        [DllImport(Lib, EntryPoint = "rbt_pal_vfs_write")]
        [SuppressGCTransition]
        public static extern long VfsWrite(ulong vfsCap, long fd, ulong offset, void* src, nuint len);

        [DllImport(Lib, EntryPoint = "rbt_pal_vfs_stat")]
        [SuppressGCTransition]
        public static extern int VfsStat(ulong vfsCap, byte* relPath, nuint pathLen, VfsStat* outStat);

        [DllImport(Lib, EntryPoint = "rbt_pal_vfs_close")]
        [SuppressGCTransition]
        public static extern int VfsClose(ulong vfsCap, long fd);

        [DllImport(Lib, EntryPoint = "rbt_pal_vfs_unlink")]
        [SuppressGCTransition]
        public static extern int VfsUnlink(ulong vfsCap, byte* relPath, nuint pathLen);

        [DllImport(Lib, EntryPoint = "rbt_pal_vfs_mkdir")]
        [SuppressGCTransition]
        public static extern int VfsMkdir(ulong vfsCap, byte* relPath, nuint pathLen);

        [DllImport(Lib, EntryPoint = "rbt_pal_vfs_list")]
        [SuppressGCTransition]
        public static extern long VfsList(
            ulong vfsCap,
            byte* relPath,
            nuint pathLen,
            VfsDirent* outEntries,
            nuint maxEntries,
            ulong* outTotal);

        [DllImport(Lib, EntryPoint = "rbt_pal_vfs_rename")]
        [SuppressGCTransition]
        public static extern int VfsRename(
            ulong vfsCap,
            byte* oldRelPath,
            nuint oldPathLen,
            byte* newRelPath,
            nuint newPathLen);

        [DllImport(Lib, EntryPoint = "rbt_pal_vfs_truncate")]
        [SuppressGCTransition]
        public static extern int VfsTruncate(ulong vfsCap, long fd, ulong newSize);

        // Capability-scoped log write (forwards to rbt_pal_write_log in crt_shim.c).
        [DllImport(Lib, EntryPoint = "rbt_pal_log")]
        [SuppressGCTransition]
        public static extern long Log(ulong logCap, void* buf, nuint len);

        // User process termination.
        [DllImport(Lib, EntryPoint = "rbt_pal_exit")]
        [SuppressGCTransition]
        public static extern void Exit(long code);
    }
}
