# PostgreSQL 17 (`-DEXEC_BACKEND`) Porting Audit for `rbt-os`

**Date:** 2026-12-23
**Target:** Native zero-VM PostgreSQL 17 on `rbt-os` (`x86_64-linux-musl` ABI over capability-only ring-3 `rbt-os` primitives).
**Reference binary inspected:** Alpine Linux 3.21 `postgresql17-17.12-r0` (`/usr/libexec/postgresql/postgres`, 10,085,024 bytes, ephemeral `podman run --rm alpine:3.21` — no binary or tarball committed).
**Reference libc inspected:** `libc.musl-x86_64.so.1` from the Shared `rbt-libc` Builder branch `.cache/rbt-musl-sysroot/lib/libc.musl-x86_64.so.1` (1,151,424 bytes, **1,862** exported symbols via `nm -D --defined-only`, read-only inspection).

---

## 1. Executive Summary

- **Strong libc symbol coverage: 268 / 268 (100%).** Every strong C-library symbol referenced by Alpine 3.21 `postgres` 17.12 is already exported by our shared `libc.musl-x86_64.so.1` (**0** missing strong libc symbols).
- **External `DT_NEEDED` libraries (not yet staged):** Alpine's stock `postgres` links 9 optional/feature libraries totaling **274** symbols (plus 4 weak CRT/libgcc hooks). A minimal `rbt-os` source build configured with `--without-icu --without-ldap --without-libxml --without-lz4 --without-zstd --without-llvm --without-readline --without-zlib --without-openssl` (or keeping only `openssl` + `zlib`) drops the entire server dependency set down to `libc.musl-x86_64.so.1` (optionally `libcrypto`/`libssl`/`libz`).
- **Process model gap (`fork()` forbidden by design):** `user/libc/rbt_musl_bridge.c` explicitly returns `-ENOSYS` for `RBT_NR_FORK`, `RBT_NR_VFORK`, `RBT_NR_CLONE3`, `RBT_NR_EXECVE`, and non-`CLONE_THREAD` `RBT_NR_CLONE`. PostgreSQL **must** be built with `-DEXEC_BACKEND` and wired to `UserProcess` + `SharedRegion` (replacing `fork()`/`execv()` and SysV SHM/semaphores).
- **Relocation gap (`DT_RELR`):** Alpine 3.21 links `postgres` with `-Wl,-z,pack-relative-relocs` (`DT_RELR`, 3,880 bytes). `user/libc/rbt_dl.c` does not currently handle `DT_RELR` (handles `RELATIVE`, `DTPMOD64`, `DTPOFF64`, `GLOB_DAT`, `JUMP_SLOT`, `64`). Either omit `-Wl,-z,pack-relative-relocs` when building PG17 for `rbt-os`, or add `DT_RELR` decoding to `rbt_dl.c`.
- **Storage path:** `user/pgblockfs/` provides the zero-cache, zero-journal, 8 KiB-aligned, A/B double-buffered flat-extent block FS over `BlockLease` / `Block/1` for `PGDATA`.

---

## 2. Alpine 3.21 `postgresql17` Inspection

### 2.1 Binary & Package Metadata

| Item | Value |
| --- | --- |
| Package | `postgresql17-17.12-r0` (`x86_64-alpine-linux-musl`) |
| Server binary | `/usr/libexec/postgresql/postgres` (10,085,024 bytes, PIE, `BIND_NOW`, `DT_RELR`) |
| ELF interpreter | `/lib/ld-musl-x86_64.so.1` |
| `initdb` | `/usr/libexec/postgresql/initdb` (`DT_NEEDED`: `libpq.so.5`, `libicuuc.so.74`, `libc.musl-x86_64.so.1`) |
| `psql` | `/usr/libexec/postgresql/psql` (`DT_NEEDED`: `libpq.so.5`, `libreadline.so.8`, `libc.musl-x86_64.so.1`) |
| Configure flags (notable) | `--with-libxml --with-openssl --with-uuid=e2fs --with-llvm --with-perl --with-python --with-tcl --with-lz4 --with-zstd --with-ldap --with-system-tzdata=/usr/share/zoneinfo` |
| Linker flags (notable) | `-Wl,--as-needed,-O1,--sort-common -Wl,-z,pack-relative-relocs` |

### 2.2 `DT_NEEDED` Shared Libraries (`postgres`)

| Library | Size (bytes) | Missing Symbols from `postgres` | Symbol Version Tag | `rbt-os` Minimal Build? |
| --- | ---: | ---: | --- | --- |
| `libc.musl-x86_64.so.1` | 1,151,424 | **0** (268/268 resolved) | unversioned | **Required** (already built) |
| `libcrypto.so.3` + `libssl.so.3` | 4,498,768 + 798,424 | 126 | `OPENSSL_3.0.0` | Optional (omit with `--without-openssl`, or port later for TLS/SCRAM-SHA-256 — note PG17 SCRAM uses built-in HMAC/SHA256 fallback without OpenSSL) |
| `libxml2.so.2` | 1,076,192 | 64 | `LIBXML2_2.4.30`..`2.6.23` + 4 `__xml*` | Drop (`--without-libxml`) |
| `libicui18n.so.74` + `libicuuc.so.74` | 2,730,072 + 1,705,984 | 40 | unversioned `*_74` | Drop (`--without-icu`; use built-in `C` / `C.UTF-8` collation provider) |
| `libldap.so.2` | 323,008 | 17 | `OPENLDAP_2.200` | Drop (`--without-ldap`) |
| `liblz4.so.1` | 149,184 | 13 | unversioned (`LZ4*`/`LZ4F*`) | Drop (`--without-lz4`) |
| `libzstd.so.1` | 669,376 | 12 | unversioned (`ZSTD_*`) | Drop (`--without-zstd`) |
| `libz.so.1` | 104,280 | 2 | unversioned (`deflate`, `deflateInit2_`) | Drop (`--without-zlib`) |

### 2.3 Dynamic Symbol Audit Summary (`nm -Du`)

| Binary | Total `UND` | Resolved in `rbt` `libc.musl-x86_64.so.1` | Missing (External Libs + Weak CRT) | Missing Strong Libc |
| --- | ---: | ---: | ---: | ---: |
| `postgres` | **546** | **268** | **278** | **0** |
| `initdb` | **124** | **100** | **24** (15 `libpq.so.5` + 5 `libicuuc.so.74` + 4 weak CRT) | **0** |
| `psql` | **209** | **99** | **110** (`libpq.so.5` + `libreadline.so.8` + 4 weak CRT) | **0** |

The **4** weak toolchain hooks present in `postgres`, `initdb`, and `psql` are harmless optional CRT/libgcc hooks:
- `_ITM_deregisterTMCloneTable` (weak `NOTYPE`)
- `_ITM_registerTMCloneTable` (weak `NOTYPE`)
- `__deregister_frame_info` (weak `FUNC`)
- `__register_frame_info` (weak `FUNC`)

Key missing external-library symbol counts for `postgres`:
- `libcrypto.so.3` / `libssl.so.3` (`OPENSSL_3.0.0`): **126**
- `libxml2.so.2` (`LIBXML2_*` + `__xmlGenericError{,Context}`, `__xmlStructuredError{,Context}`): **64**
- `libicui18n.so.74` / `libicuuc.so.74` (`*_74`, including `uiter_setString_74`, `uiter_setUTF8_74`): **40**
- `libldap.so.2` (`OPENLDAP_2.200`): **17** (`ldap_count_entries`, `ldap_dn2domain`, `ldap_domain2hostlist`, `ldap_err2string`, `ldap_first_entry`, `ldap_free_urldesc`, `ldap_get_dn`, `ldap_get_option`, `ldap_initialize`, `ldap_memfree`, `ldap_msgfree`, `ldap_search_s`, `ldap_set_option`, `ldap_simple_bind_s`, `ldap_start_tls_s`, `ldap_unbind`, `ldap_url_parse`)
- `liblz4.so.1`: **13** (`LZ4_compressBound`, `LZ4_compress_default`, `LZ4_decompress_safe`, `LZ4_decompress_safe_partial`, `LZ4_versionNumber`, `LZ4F_compressBegin`, `LZ4F_compressBound`, `LZ4F_compressEnd`, `LZ4F_compressUpdate`, `LZ4F_createCompressionContext`, `LZ4F_freeCompressionContext`, `LZ4F_getErrorName`, `LZ4F_isError`)
- `libzstd.so.1`: **12** (`ZSTD_CCtx_reset`, `ZSTD_CCtx_setParameter`, `ZSTD_compress`, `ZSTD_compressBound`, `ZSTD_compressStream2`, `ZSTD_createCCtx`, `ZSTD_decompress`, `ZSTD_freeCCtx`, `ZSTD_getErrorName`, `ZSTD_isError`, `ZSTD_maxCLevel`, `ZSTD_minCLevel`)
- `libz.so.1`: **2** (`deflate`, `deflateInit2_`)

> **Important caveat:** Symbol presence in `libc.musl-x86_64.so.1` does **not** guarantee the underlying syscall bridge handler in `user/libc/rbt_musl_bridge.c` is implemented. Section 3 details the exact runtime gaps.

---

## 3. Runtime Bridge Audit (`user/libc/rbt_musl_bridge.c`)

Cross-referencing the 82 core POSIX/PG runtime symbols used by `postgres` against `case RBT_NR_*` handlers in `user/libc/rbt_musl_bridge.c`:

### 3.1 Already Wired (Ready or Near-Ready)

- **File I/O:** `open`, `openat`, `close`, `read`, `write`, `readv`, `writev`, `pread64`, `pwrite64`, `lseek`, `ftruncate`, `truncate`, `fsync`, `fdatasync`, `stat`, `fstat`, `lstat`, `newfstatat`, `statfs`, `fstatfs`, `statx`, `unlink`, `unlinkat`, `rename`, `renameat`, `renameat2`, `mkdir`, `mkdirat`, `rmdir`, `getdents64`, `dup`, `dup2`, `dup3`, `fcntl`, `access`, `faccessat`, `getcwd`, `chdir`, `fchdir`.
- **Event / multiplexing:** `epoll_create1`, `epoll_ctl`, `epoll_wait`, `epoll_pwait`, `poll`, `ppoll`, `select`, `pselect6`, `pipe`, `pipe2`, `eventfd`, `eventfd2`.
- **Memory & anonymous shared backing:** `mmap`, `munmap`, `mprotect`, `brk`, `memfd_create`, `madvise`, `mlock`, `munlock`.
- **Networking (`Net/1`):** `socket`, `bind`, `listen`, `accept`, `accept4`, `connect`, `sendto`, `recvfrom`, `sendmsg`, `recvmsg`, `shutdown`, `setsockopt`, `getsockopt`, `getsockname`, `getpeername`.
- **Threads, sync, clocks, entropy, signals (intra-process):** `clone(CLONE_THREAD)`, `futex`, `clock_gettime`, `clock_getres`, `clock_nanosleep`, `gettimeofday`, `nanosleep`, `getrandom`, `rt_sigaction`, `rt_sigprocmask`, `rt_sigpending`, `rt_sigreturn`, `sigaltstack`, `tkill`, `tgkill`, `kill` (self/`pid==0`/`-1` only).
- **Dynamic loading:** `dlopen`, `dlsym`, `dlclose`, `dlerror` (needed only if extensions/PLs are loaded; `rbt_dl.c` needs `DT_RELR` if relr-linked).

### 3.2 Missing or Refused in `rbt_musl_bridge.c` (Must Hook or Configure Away)

| Syscall / Feature | Bridge Status | Impact on PostgreSQL 17 | Recommended Action |
| --- | --- | --- | --- |
| `fork`, `vfork`, `clone3`, `clone` (non-thread), `execve` | Explicitly returns `-ENOSYS` | Postmaster cannot fork backends | Build PG17 with **`-DEXEC_BACKEND`** and wire `internal_forkexec` to `UserProcess.spawn` |
| `shmget`, `shmat`, `shmctl`, `shmdt` | No `RBT_NR_*` case (`-ENOSYS`) | Default `shared_memory_type = sysv` fails | Replace `PGSharedMemoryCreate` / `PGSharedMemoryReAttach` with `UserProcess.createSharedRegion` + `mapSharedRegion` (or `mmap` + `memfd_create` / POSIX `shm_open`) and `dynamic_shared_memory_type = mmap` |
| `semget`, `semop`, `semctl` | No `RBT_NR_*` case (`-ENOSYS`) | Default SysV semaphores fail | Configure `PREFERRED_SEMAPHORES=UNNAMED_POSIX` (`sem_init` / futexes inside `SharedRegion`) |
| `wait4` / `waitpid` | No `RBT_NR_*` case (`-ENOSYS`) | Postmaster child reaping (`reaper()`) | Wire to `UserProcess` child exit notification channel / table |
| `kill` (cross-PID) | Only handles `pid==0`, self, `-1` | `PMSignal`, `SendProcSignal`, `pg_ctl stop`, cancel requests | Wire cross-process `kill(pid, sig)` to `UserProcess` signal delivery IPC (only `SIGUSR1`, `SIGUSR2`, `SIGTERM`, `SIGINT`, `SIGQUIT`, `SIGALRM` needed) |
| `setitimer` / `alarm` | No `RBT_NR_*` case (`-ENOSYS`) | `statement_timeout`, `deadlock_timeout`, `lock_timeout` | Implement minimal `ITIMER_REAL` via a helper thread using `clock_nanosleep` + `tgkill(SIGALRM)` (or PG `latch` timer fallback) |
| `socketpair` | Returns `-ENOSYS` | Used by libpq/tests or optional IPC | Use `pipe2` for postmaster death pipe (`postmaster_alive_fds`) and `epoll` self-pipe; or add AF_UNIX local pair shim |
| `mremap` | Returns `-ENOSYS` | Not required by core PG17 | Ignore (unused in PG17 core paths) |
| `fallocate` / `sync_file_range` | No `RBT_NR_*` case | WAL pre-allocation / checkpoint writeback hints | PG17 falls back cleanly to zero-write + `fsync`/`fdatasync`; `PgBlockFs` already pre-allocates 16 MiB contiguous slabs on `ftruncate` |
| `setsid` | No `RBT_NR_*` case | Daemonizing postmaster | No-op returning `getpid()` for foreground postmaster |
| `flock` | No `RBT_NR_*` case | Advisory lock checks | Rely on `open(O_CREAT|O_EXCL)` for `postmaster.pid` or single-owner `BlockLease` capability |

---

## 4. Concrete Hook List to Boot Native Zero-VM PostgreSQL 17 on `rbt-os`

### 4.1 Process Model (`-DEXEC_BACKEND` over `UserProcess` + `SharedRegion`)

PostgreSQL 17 already has full `-DEXEC_BACKEND` scaffolding (`src/backend/postmaster/launch_backend.c`, `src/include/storage/backendid.h`, `PGShmemHeader`, `save_backend_variables` / `restore_backend_variables`) because Windows lacks `fork()`.

1. **Compile flags:** Build PG17 from source with:
   ```sh
   CFLAGS="-DEXEC_BACKEND -O2 -fno-plt" \
   LDFLAGS="-Wl,-z,now" \   # omit -Wl,-z,pack-relative-relocs until rbt_dl.c supports DT_RELR
   ./configure \
     --host=x86_64-linux-musl \
     --without-icu --without-ldap --without-libxml \
     --without-lz4 --without-zstd --without-llvm \
     --without-readline --without-zlib --without-openssl \
     --disable-rpath
   ```
   Set `PREFERRED_SEMAPHORES=UNNAMED_POSIX` (process-shared futex semaphores in `SharedRegion`).
2. **`postmaster_forkexec()` / `internal_forkexec()` hook:**
   - Replace `fork()`/`execv()` in `src/backend/postmaster/launch_backend.c` with a call into `rbt_pal_spawn_process` backed by `os/user_process.fs` `UserProcess.spawn`.
   - Pass child role & parameter offset via argv (e.g. `postgres --forkchild=<type> --rbt-params=<slot>`), matching upstream `EXEC_BACKEND`'s `BackendParameters` struct.
   - Map the postmaster's `SharedRegion` (`os/user_process.fs`: `createSharedRegion` + `mapSharedRegion`) into each spawned backend at a **fixed canonical user VA** (e.g., inside `userWindowBase`, matching `UsedShmemSegAddr`) so raw pointers inside PG shared memory remain identical across every backend process.
3. **`BackendParameters` / `write_backend_variables()`:**
   - Store `BackendParameters` (client socket cap/fd handle, `CancelKey`, `MyProcNumber`, `Shmem` region cap/VA, `postmaster_alive_fds`) in a dedicated 1-page `SharedRegion` slot instead of writing a temp file under `pg_stat_tmp`/`.s.PGSQL`.
4. **Child reaping (`waitpid`) & signaling (`kill`):**
   - Route `waitpid(-1, &status, WNOHANG)` to `UserProcess` exit-code ring/channel maintained by the postmaster's parent `Domain`.
   - Route cross-process `kill(pid, sig)` (`SIGUSR1` for latch wakeup / recovery / conflict, `SIGTERM` for fast cancel, `SIGINT` for query cancel, `SIGQUIT` for immediate stop) through a capability-scoped `UserProcess` signal IPC endpoint.
5. **Single-backend bootstrap (`initdb` / `--single`):**
   - First milestone: boot `postgres --single -D /pgdata postgres` (no postmaster spawn, no TCP, zero cross-process signals needed!) to prove `PgBlockFs` + `rbt-musl` + SQL executor end-to-end before turning on multi-backend `EXEC_BACKEND`.

### 4.2 Storage Layer (`PgBlockFs` over `BlockLease` / `Block/1`)

Wire PG17's `src/backend/storage/file/fd.c` (virtual file descriptor layer used by `md.c`, `xlog.c`, `pg_control`, `slru.c`) to `user/pgblockfs/pgblockfs.h` backed by a single `BlockLease.SessionGrant` (exposed via `Block/1` as `pgblk_dev_t`):

| PostgreSQL VFS Operation | `PgBlockFs` Hook | Notes |
| --- | --- | --- |
| `BasicOpenFile` / `PathNameOpenFile` | `pgfs_open` | Map `O_RDONLY`/`O_WRONLY`/`O_RDWR`/`O_CREAT`/`O_TRUNC`/`O_EXCL` |
| `FileClose` | `pgfs_close` | |
| `FileRead` / `pg_pread` | `pgfs_pread` | 8 KiB-aligned `shared_buffers` DMA directly from `BlockLease` (zero page cache) |
| `FileWrite` / `pg_pwrite` | `pgfs_pwrite` | Steady-state overwrites issue **0** metadata writes & **0** flushes |
| `FileSize` / `stat` / `fstat` | `pgfs_fstat` / `pgfs_stat` | |
| `FileTruncate` / `pg_ftruncate` | `pgfs_ftruncate` | Pre-extends `pg_wal/*` into single contiguous 16 MiB slabs |
| `FileSync` / `pg_fsync` / `pg_fdatasync` | `pgfs_fsync` | Flushes `BlockLease` + commits A/B superblock/table only if dirty |
| `durable_rename` | `pgfs_rename` | Atomic A/B flip (WAL recycling + `global/pg_control` swap) |
| `durable_unlink` | `pgfs_unlink` | |
| `MakePGDirectory` | `pgfs_mkdir` | Lightweight prefix/dir marker |
| `AllocateDir` / `ReadDir` | `pgfs_readdir` | Prefix scan over flat path table |

Additional `postgresql.conf` tuning for `rbt-os`:
- `fsync = on` (safe and cheap: A/B double-buffered metadata only flips on structural changes).
- `wal_level = minimal` (or `replica` when streaming is enabled).
- `wal_sync_method = fdatasync` (or `fsync` — both route to `pgfs_fsync`).
- `data_checksums = on` (uses CRC32C, same algorithm as `PgBlockFs`).
- `max_wal_size = 64MB`, `min_wal_size = 32MB` (2–4 contiguous 16 MiB slabs).
- `dynamic_shared_memory_type = mmap` (or `none` for single-user bootstrap).
- `shared_buffers = 16MB` (or 32MB+ depending on guest RAM; page-aligned so `pgfs_pread`/`pgfs_pwrite` stay on the zero-copy DMA path).
- `huge_pages = off`.
- `max_connections = 16`, `max_worker_processes = 2`, `max_parallel_workers = 0` (initial boot profile).
- Note on `PGDATA` path limit: `PgBlockFs` uses `PGFS_MAX_PATH = 128` bytes relative to `PGDATA` (comfortably holds `base/16384/16385`, `pg_wal/000000010000000000000001`, `pg_wal/archive_status/<24hex>.ready`, `global/pg_control`, etc.).

### 4.3 Networking (`Net/1` PAL Sockets for TCP 5432)

Wire `src/backend/libpq/pqcomm.c` via `user/libc/rbt_posix_net.h` (`rbt_posix_net_*`):
- Set `listen_addresses = '0.0.0.0'` (or `'127.0.0.1'`), `port = 5432`, and **`unix_socket_directories = ''`** (avoids requiring `AF_UNIX` bind/listen on initial boot).
- `pg_hba.conf`: start with `host all all 0.0.0.0/0 trust` or `scram-sha-256` (PG17 ships built-in SHA-256/HMAC when `--without-openssl` is set).
- `WaitEventSet` in `src/backend/storage/ipc/latch.c` uses `epoll_create1` / `epoll_ctl` / `epoll_wait` (already wired in `user/libc/rbt_musl_bridge.c`).
- Pass accepted client `Net/1` socket capability handle into the spawned `EXEC_BACKEND` worker through `BackendParameters` (no `fork()` fd inheritance needed).
- Note: `rbt_posix_net_*` supports TCP `socket`, `bind`, `listen`, `accept`, `connect`, `send`/`recv`, `setsockopt`/`getsockopt`, `shutdown`, `close`, and `getaddrinfo`. Ensure `TCP_NODELAY` and `SO_REUSEADDR` are accepted (no-op or real) in `rbt_posix_net_setsockopt`.

### 4.4 Minimal `/proc`, Signal, Locale, Timezone, and ICU Notes

- **`/proc`:** PG17 does **not** require `/proc` for normal startup or queries. Only optional self-path lookup (`find_my_exec` via `/proc/self/exe`) checks it — pass explicit `argv[0]` / absolute path in `UserProcess.spawn` (already handled by PG's `find_my_exec` fallback).
- **User/passwd (`getpwuid` / `geteuid`):** PG17 refuses to start as `uid == 0`! Return a fixed non-root UID (e.g., `uid = euid = 70`, `gid = egid = 70`, matching Alpine's `postgres` user) in `rbt_musl_bridge.c` or a tiny `getpwuid` `/etc/passwd` entry (`postgres:x:70:70::/pgdata:/bin/sh`).
- **Signals:** Needed set for multi-backend operation:
  - `SIGUSR1` (latch wakeup, procsignal, recovery conflicts)
  - `SIGUSR2` (postmaster shutdown notify)
  - `SIGTERM` (smart/fast backend terminate)
  - `SIGINT` (statement cancel)
  - `SIGQUIT` (immediate crash-restart abort)
  - `SIGALRM` (timeouts via `ITIMER_REAL` timer thread)
  - `SIGPIPE` (`SIG_IGN` on network writes)
  - `SIGCHLD` (child exit wakeup for postmaster)
- **Locale & ICU:** Build with `--without-icu` and initialize cluster with `initdb --encoding=UTF8 --locale=C --locale-provider=builtin` (PG17 introduced the built-in `C.UTF-8` collation provider — zero ICU libraries, zero ~30 MiB `icudt74l.dat` required!).
- **Timezone:** Either omit system tzdata (configure without `--with-system-tzdata` so PG17 ships/uses its compact bundled `UTC` / minimal zoneinfo) or stage only `UTC` under `/usr/share/zoneinfo/UTC`.
- **Shared memory size:** `PGDATA` + `shared_buffers` (`16MB`) + fixed shmem structs (`~8MB` for `max_connections=16`) fits comfortably inside a single `SharedRegion` of **32 MiB** (8,192 × 4 KiB pages).

---

## 5. Recommended Bring-Up Order

1. **Host verification (done):** `user/pgblockfs/` unit tests + ASan/UBSan + freestanding C11 compile check.
2. **Stage 1 (`postgres --single`):** Cross-compile minimal PG17 (`-DEXEC_BACKEND`, `--without-{icu,ldap,libxml,lz4,zstd,llvm,readline,zlib,openssl}`, `PREFERRED_SEMAPHORES=UNNAMED_POSIX`, no `-z pack-relative-relocs`) with `fd.c` wired to `PgBlockFs` over a `BlockLease` volume; run `initdb --no-sync` or bootstrap SQL script and verify `CREATE TABLE` / `INSERT` / `SELECT` + remount persistence.
3. **Stage 2 (`postmaster` + TCP 5432):** Wire `launch_backend.c` to `UserProcess.spawn` + fixed-VA `SharedRegion`, wire `waitpid` / cross-PID `kill` IPC, set `unix_socket_directories = ''`, and connect from host/guest `psql` over `Net/1` port `5432`.
4. **Stage 3 (crash & soak):** Verify `pg_wal` recycling, `pg_control` atomic swap, and mid-commit A/B superblock recovery on a real `rbt-os` `BlockLease` partition.
