// Real C# NativeAOT freestanding ring-3 guest for rbt-os UserProcess.
// Compiled with Roslyn csc (/nostdlib) + Microsoft.DotNet.ILCompiler (ilc) 10.0.16.
//
// Exercises:
//   1. %fs TLS errno read/write sanity check.
//   2. Packages/1 (pkgCap=1): read + verify hello.txt and config.txt, reject unknown/wrong-cap/stale handle.
//   3. VfsScope (vfsCap=3, 0x1014..0x101E): mkdir, open, write, stat, read back, rename, truncate,
//      list, unlink, and confirm traversal ("../escape") and absolute path fail with RBT_EPERM.
//   4. Monotonic clock (rbt_pal_clock_now_ns) and CSPRNG (rbt_pal_get_random).
//   5. Log "[DOTNET-AOT] PASS\n" via rbt_pal_log (logCap=2) and exit cleanly with rbt_pal_exit(0).

using System.Runtime.InteropServices;

namespace RbtOs.DotNetAot
{
    public static unsafe class Program
    {
        // Real SHA-256 first-128-bit prefixes for provisioned Packages/1 assets
        // (matching os/pal_probe.fs and user/dotnet-pal/test_pal_guest.c).
        private const ulong PkgHelloHashHi = 0xF694CE8DD5ED3057UL;  // sha256("from-packages-1")
        private const ulong PkgHelloHashLo = 0x69B458AD8C5C2657UL;
        private const ulong PkgConfigHashHi = 0xFB7E1B4715060B78UL; // sha256("rbt-pal-w2-config")
        private const ulong PkgConfigHashLo = 0xBAF03003C07846C4UL;
        private const ulong PkgBogusHashHi = 0xDEADBEEFCAFEBABEUL;
        private const ulong PkgBogusHashLo = 0x0123456789ABCDEFUL;

        private static bool BytesEqual(byte* a, byte* b, int len)
        {
            for (int i = 0; i < len; i++)
            {
                if (a[i] != b[i])
                {
                    return false;
                }
            }
            return true;
        }

        private static void ZeroBytes(byte* dst, int len)
        {
            for (int i = 0; i < len; i++)
            {
                dst[i] = 0;
            }
        }

        private static bool AnyNonZero(byte* buf, int len)
        {
            for (int i = 0; i < len; i++)
            {
                if (buf[i] != 0)
                {
                    return true;
                }
            }
            return false;
        }

        private static void VerifyPackagesAssets(ulong pkgCap)
        {
            ulong size = 0;

            // Unknown hash must fail with RBT_ENOENT.
            if (Pal.PkgOpenAsset(pkgCap, PkgBogusHashHi, PkgBogusHashLo, &size) != -1L ||
                Pal.LastError() != Pal.ENoEnt)
            {
                Pal.Exit(10);
            }

            // Wrong capability handle must fail with RBT_EPERM.
            if (Pal.PkgOpenAsset(0x99UL, PkgHelloHashHi, PkgHelloHashLo, &size) != -1L ||
                Pal.LastError() != Pal.EPerm)
            {
                Pal.Exit(11);
            }

            // Read and verify hello.txt ("from-packages-1", 15 bytes).
            const int expectedHelloLen = 15;
            byte* expectedHello = stackalloc byte[expectedHelloLen]
            {
                (byte)'f', (byte)'r', (byte)'o', (byte)'m', (byte)'-',
                (byte)'p', (byte)'a', (byte)'c', (byte)'k', (byte)'a', (byte)'g', (byte)'e', (byte)'s',
                (byte)'-', (byte)'1'
            };
            byte* assetBuf = stackalloc byte[32];
            ZeroBytes(assetBuf, 32);

            long helloHandle = Pal.PkgOpenAsset(pkgCap, PkgHelloHashHi, PkgHelloHashLo, &size);
            if (helloHandle <= 0L || size != expectedHelloLen)
            {
                Pal.Exit(12);
            }
            long nHello = Pal.PkgReadAsset(helloHandle, 0UL, assetBuf, 32);
            if (nHello != expectedHelloLen || !BytesEqual(assetBuf, expectedHello, expectedHelloLen))
            {
                Pal.Exit(13);
            }
            // EOF read returns 0; read past EOF returns -1 with RBT_EINVAL.
            if (Pal.PkgReadAsset(helloHandle, size, assetBuf, 4) != 0L)
            {
                Pal.Exit(14);
            }
            if (Pal.PkgReadAsset(helloHandle, size + 1UL, assetBuf, 1) != -1L ||
                Pal.LastError() != Pal.EInval)
            {
                Pal.Exit(15);
            }
            if (Pal.PkgCloseAsset(helloHandle) != 0)
            {
                Pal.Exit(16);
            }
            // Stale handle read must fail.
            if (Pal.PkgReadAsset(helloHandle, 0UL, assetBuf, 4) != -1L ||
                (Pal.LastError() != Pal.ENoEnt && Pal.LastError() != Pal.EInval))
            {
                Pal.Exit(17);
            }

            // Read and verify config.txt ("rbt-pal-w2-config", 17 bytes).
            const int expectedConfigLen = 17;
            byte* expectedConfig = stackalloc byte[expectedConfigLen]
            {
                (byte)'r', (byte)'b', (byte)'t', (byte)'-',
                (byte)'p', (byte)'a', (byte)'l', (byte)'-',
                (byte)'w', (byte)'2', (byte)'-',
                (byte)'c', (byte)'o', (byte)'n', (byte)'f', (byte)'i', (byte)'g'
            };
            ZeroBytes(assetBuf, 32);
            size = 0;

            long cfgHandle = Pal.PkgOpenAsset(pkgCap, PkgConfigHashHi, PkgConfigHashLo, &size);
            if (cfgHandle <= 0L || size != expectedConfigLen)
            {
                Pal.Exit(18);
            }
            long nCfg = Pal.PkgReadAsset(cfgHandle, 0UL, assetBuf, 32);
            if (nCfg != expectedConfigLen || !BytesEqual(assetBuf, expectedConfig, expectedConfigLen))
            {
                Pal.Exit(19);
            }
            if (Pal.PkgCloseAsset(cfgHandle) != 0)
            {
                Pal.Exit(20);
            }
        }

        private static void VerifyVfsScope(ulong vfsCap)
        {
            const int traversalLen = 9;
            byte* traversal = stackalloc byte[traversalLen]
            {
                (byte)'.', (byte)'.', (byte)'/',
                (byte)'e', (byte)'s', (byte)'c', (byte)'a', (byte)'p', (byte)'e'
            };
            const int absPathLen = 11;
            byte* absPath = stackalloc byte[absPathLen]
            {
                (byte)'/', (byte)'e', (byte)'t', (byte)'c', (byte)'/',
                (byte)'p', (byte)'a', (byte)'s', (byte)'s', (byte)'w', (byte)'d'
            };
            const int dirPathLen = 3;
            byte* dirPath = stackalloc byte[dirPathLen] { (byte)'a', (byte)'o', (byte)'t' };
            const int oldPathLen = 12;
            byte* oldPath = stackalloc byte[oldPathLen]
            {
                (byte)'a', (byte)'o', (byte)'t', (byte)'/',
                (byte)'n', (byte)'o', (byte)'t', (byte)'e', (byte)'.', (byte)'t', (byte)'x', (byte)'t'
            };
            const int newPathLen = 15;
            byte* newPath = stackalloc byte[newPathLen]
            {
                (byte)'a', (byte)'o', (byte)'t', (byte)'/',
                (byte)'r', (byte)'e', (byte)'n', (byte)'a', (byte)'m', (byte)'e', (byte)'d',
                (byte)'.', (byte)'t', (byte)'x', (byte)'t'
            };
            const int payloadLen = 24;
            byte* payload = stackalloc byte[payloadLen]
            {
                (byte)'d', (byte)'o', (byte)'t', (byte)'n', (byte)'e', (byte)'t', (byte)'-',
                (byte)'n', (byte)'a', (byte)'t', (byte)'i', (byte)'v', (byte)'e', (byte)'a', (byte)'o', (byte)'t', (byte)'-',
                (byte)'v', (byte)'f', (byte)'s', (byte)'-', (byte)'o', (byte)'k', (byte)'!'
            };
            const int truncatedLen = 16; // "dotnet-nativeaot"
            const int expectedNameLen = 11; // "renamed.txt"
            byte* expectedName = newPath + 4;

            byte* ioBuf = stackalloc byte[64];
            VfsStat st = default;
            VfsDirent entry = default;

            // Traversal and absolute path must fail with RBT_EPERM.
            if (Pal.VfsOpen(vfsCap, traversal, traversalLen, Pal.VfsRightRead) != -1L ||
                Pal.LastError() != Pal.EPerm)
            {
                Pal.Exit(30);
            }
            if (Pal.VfsStat(vfsCap, traversal, traversalLen, &st) != -1 ||
                Pal.LastError() != Pal.EPerm)
            {
                Pal.Exit(31);
            }
            if (Pal.VfsOpen(vfsCap, absPath, absPathLen, Pal.VfsRightRead) != -1L ||
                Pal.LastError() != Pal.EPerm)
            {
                Pal.Exit(32);
            }

            // Create subdirectory "aot".
            if (Pal.VfsMkdir(vfsCap, dirPath, dirPathLen) != 0)
            {
                Pal.Exit(33);
            }

            // Create and write "aot/note.txt".
            long fd = Pal.VfsOpen(vfsCap, oldPath, oldPathLen, Pal.VfsRightRead | Pal.VfsRightWrite);
            if (fd <= 0L)
            {
                Pal.Exit(34);
            }
            long wrote = Pal.VfsWrite(vfsCap, fd, 0UL, payload, payloadLen);
            if (wrote != payloadLen)
            {
                Pal.Exit(35);
            }

            // Stat "aot/note.txt".
            if (Pal.VfsStat(vfsCap, oldPath, oldPathLen, &st) != 0 ||
                st.IsDir != 0U || st.Size != payloadLen)
            {
                Pal.Exit(36);
            }

            // Read back and verify full payload.
            ZeroBytes(ioBuf, 64);
            long rd = Pal.VfsRead(vfsCap, fd, 0UL, ioBuf, 64);
            if (rd != payloadLen || !BytesEqual(ioBuf, payload, payloadLen))
            {
                Pal.Exit(37);
            }

            if (Pal.VfsClose(vfsCap, fd) != 0)
            {
                Pal.Exit(38);
            }

            // Rename "aot/note.txt" -> "aot/renamed.txt".
            if (Pal.VfsRename(vfsCap, oldPath, oldPathLen, newPath, newPathLen) != 0)
            {
                Pal.Exit(39);
            }
            // Old path must now fail with RBT_ENOENT.
            if (Pal.VfsStat(vfsCap, oldPath, oldPathLen, &st) != -1 ||
                Pal.LastError() != Pal.ENoEnt)
            {
                Pal.Exit(40);
            }

            // Open renamed file, truncate to 16 bytes, stat, read back and verify.
            long rfd = Pal.VfsOpen(vfsCap, newPath, newPathLen, Pal.VfsRightRead | Pal.VfsRightWrite);
            if (rfd <= 0L)
            {
                Pal.Exit(41);
            }
            if (Pal.VfsTruncate(vfsCap, rfd, truncatedLen) != 0)
            {
                Pal.Exit(42);
            }
            if (Pal.VfsStat(vfsCap, newPath, newPathLen, &st) != 0 ||
                st.IsDir != 0U || st.Size != truncatedLen)
            {
                Pal.Exit(43);
            }
            ZeroBytes(ioBuf, 64);
            rd = Pal.VfsRead(vfsCap, rfd, 0UL, ioBuf, 64);
            if (rd != truncatedLen || !BytesEqual(ioBuf, payload, truncatedLen))
            {
                Pal.Exit(44);
            }
            if (Pal.VfsClose(vfsCap, rfd) != 0)
            {
                Pal.Exit(45);
            }

            // List "aot" directory (expect exactly 1 entry: "renamed.txt").
            ulong total = 0;
            long listed = Pal.VfsList(vfsCap, dirPath, dirPathLen, &entry, 1, &total);
            if (listed != 1L || total != 1UL || entry.IsDir != 0U ||
                entry.NameLen != expectedNameLen ||
                entry.Size != truncatedLen ||
                !BytesEqual(&entry.Name0, expectedName, expectedNameLen))
            {
                Pal.Exit(46);
            }

            // Unlink file and empty directory, verify ENOENT.
            if (Pal.VfsUnlink(vfsCap, newPath, newPathLen) != 0)
            {
                Pal.Exit(47);
            }
            if (Pal.VfsStat(vfsCap, newPath, newPathLen, &st) != -1 ||
                Pal.LastError() != Pal.ENoEnt)
            {
                Pal.Exit(48);
            }
            if (Pal.VfsUnlink(vfsCap, dirPath, dirPathLen) != 0)
            {
                Pal.Exit(49);
            }
        }

        private static void VerifyClockAndEntropy()
        {
            ulong t1 = 0;
            ulong t2 = 0;
            if (Pal.ClockNowNs(&t1) != 0 || t1 == 0UL)
            {
                Pal.Exit(50);
            }
            if (Pal.ClockNowNs(&t2) != 0 || t2 < t1)
            {
                Pal.Exit(51);
            }

            byte* rng1 = stackalloc byte[16];
            byte* rng2 = stackalloc byte[16];
            ZeroBytes(rng1, 16);
            ZeroBytes(rng2, 16);
            if (Pal.GetRandom(rng1, 16) != 0 || !AnyNonZero(rng1, 16))
            {
                Pal.Exit(52);
            }
            if (Pal.GetRandom(rng2, 16) != 0 || !AnyNonZero(rng2, 16))
            {
                Pal.Exit(53);
            }
            if (BytesEqual(rng1, rng2, 16))
            {
                Pal.Exit(54);
            }
        }

        [UnmanagedCallersOnly(EntryPoint = "dotnet_aot_main")]
        public static void Main(ulong pkgCap)
        {
            // 1. Verify %fs TLS errno slot initialized by crt_shim.c.
            *Pal.ErrnoPtr() = 7;
            if (Pal.LastError() != 7)
            {
                Pal.Exit(1);
            }
            *Pal.ErrnoPtr() = Pal.Ok;

            // 2. Packages/1 asset reads (hello.txt + config.txt).
            ulong effectivePkgCap = pkgCap != 0UL ? pkgCap : Pal.PkgCapDefault;
            VerifyPackagesAssets(effectivePkgCap);

            // 3. VfsScope create/write/stat/read/rename/truncate/list/unlink + traversal rejection.
            VerifyVfsScope(Pal.VfsCapDefault);

            // 4. Monotonic clock + CSPRNG bytes.
            VerifyClockAndEntropy();

            // 5. Log pass marker via capability log handle and exit 0.
            const int msgLen = 18;
            byte* msg = stackalloc byte[msgLen]
            {
                (byte)'[', (byte)'D', (byte)'O', (byte)'T', (byte)'N', (byte)'E', (byte)'T', (byte)'-',
                (byte)'A', (byte)'O', (byte)'T', (byte)']', (byte)' ',
                (byte)'P', (byte)'A', (byte)'S', (byte)'S', (byte)'\n'
            };
            long logged = Pal.Log(Pal.LogCapDefault, msg, msgLen);
            if (logged != msgLen)
            {
                Pal.Exit(60);
            }
            Pal.Exit(0);
        }
    }
}
