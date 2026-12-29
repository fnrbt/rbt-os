/* Minimal freestanding ring-3 CoreCLR host for rbt-os.
 *
 * Loads libcoreclr.so through rbt-os's strict-W^X capability-backed dynamic
 * loader (rbt_musl_dl: /pkg first, then /usr/lib), resolves the three CoreCLR
 * hosting entry points (coreclr_initialize, coreclr_execute_assembly,
 * coreclr_shutdown), configures CoreCLR with strict W^X enabled and zero
 * ambient host Linux paths, executes the target managed assembly, and shuts
 * down cleanly.
 */
#define _POSIX_C_SOURCE 200809L
#include <dlfcn.h>
#include <dirent.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#ifndef RTLD_NOW
#define RTLD_NOW 2
#endif

#define CORECLR_PKG_DIR       "/pkg"
#define CORECLR_USRLIB_DIR    "/usr/lib"
#define CORECLR_DEFAULT_APP   "/pkg/app.dll"
#define CORECLR_TPA_BUF_CAP   65536U
#define CORECLR_PATH_BUF_CAP  512U

typedef int (*coreclr_initialize_fn)(
    const char *exe_path,
    const char *app_domain_friendly_name,
    int property_count,
    const char **property_keys,
    const char **property_values,
    void **host_handle,
    unsigned int *domain_id);

typedef int (*coreclr_execute_assembly_fn)(
    void *host_handle,
    unsigned int domain_id,
    int argc,
    const char **argv,
    const char *managed_assembly_path,
    unsigned int *exit_code);

typedef int (*coreclr_shutdown_fn)(
    void *host_handle,
    unsigned int domain_id);

static int has_dll_suffix(const char *name) {
    size_t n = strlen(name);
    return (n > 4U && strcmp(name + n - 4U, ".dll") == 0);
}

static void append_tpa_entry(char *buf, size_t cap, size_t *pos,
                             const char *dir, const char *name) {
    size_t dlen = strlen(dir);
    size_t nlen = strlen(name);
    size_t need = (*pos > 0U ? 1U : 0U) + dlen + 1U + nlen + 1U;
    if (*pos + need > cap) {
        return;
    }
    if (*pos > 0U) {
        buf[(*pos)++] = ':';
    }
    memcpy(buf + *pos, dir, dlen);
    *pos += dlen;
    buf[(*pos)++] = '/';
    memcpy(buf + *pos, name, nlen);
    *pos += nlen;
    buf[*pos] = '\0';
}

static void scan_tpa_dir(const char *dir, char *buf, size_t cap, size_t *pos) {
    DIR *dp = opendir(dir);
    if (dp == NULL) {
        return;
    }
    struct dirent *ent;
    while ((ent = readdir(dp)) != NULL) {
        if (ent->d_name[0] == '.') {
            continue;
        }
        if (has_dll_suffix(ent->d_name)) {
            append_tpa_entry(buf, cap, pos, dir, ent->d_name);
        }
    }
    closedir(dp);
}

static int is_host_builtin_lib(const char *path) {
    if (path == NULL) {
        return 0;
    }
    const char *base = strrchr(path, '/');
    base = (base != NULL) ? (base + 1) : path;
    return strcmp(base, "libc") == 0 ||
           strcmp(base, "libc.so") == 0 ||
           strcmp(base, "rbt_avalonia_shim") == 0 ||
           strcmp(base, "rbt_avalonia_shim.so") == 0 ||
           strcmp(base, "librbt_avalonia_shim") == 0 ||
           strcmp(base, "librbt_avalonia_shim.so") == 0 ||
           strcmp(base, "libpsl-native") == 0 ||
           strcmp(base, "libpsl-native.so") == 0 ||
           strcmp(base, "psl-native") == 0 ||
           strcmp(base, "psl-native.so") == 0;
}

/* Minimal freestanding libpsl-native compatibility shim for in-process
 * PowerShell 7.6.6 on rbt-os (zero fork/execve, zero libstdc++.so.6). */
#include <errno.h>
#include <sys/stat.h>
#include <unistd.h>

void Native_OpenLog(const char *ident, int option, int facility) {
    (void)ident; (void)option; (void)facility;
}
void Native_SysLog(int priority, const char *message) {
    (void)priority; (void)message;
}
void Native_CloseLog(void) {}
int32_t GetCurrentProcessId(void) { return (int32_t)getpid(); }
int32_t GetCurrentThreadId(void) { return (int32_t)getpid(); }
int32_t GetPPid(int32_t pid) { (void)pid; return (int32_t)getppid(); }
int32_t GetComputerName(char *buf, size_t len) {
    const char *name = "rbt-os";
    size_t n = 6U;
    if (buf == NULL || len <= n) { errno = EINVAL; return -1; }
    memcpy(buf, name, n + 1U);
    return 0;
}
const char *GetPwUid(uint32_t uid) { return uid == 0U ? "root" : "rbt"; }
const char *GetGrGid(uint32_t gid) { return gid == 0U ? "root" : "rbt"; }
const char *GetUserFromPid(int32_t pid) { (void)pid; return "rbt"; }
int32_t IsDirectory(const char *path) {
    struct stat st;
    if (path == NULL || stat(path, &st) != 0) return 0;
    return S_ISDIR(st.st_mode) ? 1 : 0;
}
int32_t IsFile(const char *path) {
    struct stat st;
    if (path == NULL || stat(path, &st) != 0) return 0;
    return S_ISREG(st.st_mode) ? 1 : 0;
}
int32_t IsSymLink(const char *path) {
    struct stat st;
    if (path == NULL || lstat(path, &st) != 0) return 0;
    return S_ISLNK(st.st_mode) ? 1 : 0;
}
int32_t IsExecutable(const char *path) {
    struct stat st;
    if (path == NULL || stat(path, &st) != 0) return 0;
    return (st.st_mode & 0111U) != 0U ? 1 : 0;
}
int32_t IsSameFileSystemItem(const char *p1, const char *p2) {
    struct stat s1, s2;
    if (p1 == NULL || p2 == NULL) return 0;
    if (stat(p1, &s1) != 0 || stat(p2, &s2) != 0) return 0;
    return (s1.st_dev == s2.st_dev && s1.st_ino == s2.st_ino) ? 1 : 0;
}
int32_t GetLinkCount(const char *path, uint32_t *count) {
    struct stat st;
    if (path == NULL || count == NULL || lstat(path, &st) != 0) return -1;
    *count = (uint32_t)st.st_nlink;
    return 0;
}
const char *GetFileOwner(const char *path) { (void)path; return "rbt"; }
int32_t GetErrorCategory(int32_t err) { (void)err; return 0; }
char *FollowSymLink(const char *path) { (void)path; errno = EINVAL; return NULL; }
int32_t CreateHardLink(const char *oldpath, const char *newpath) {
    (void)oldpath; (void)newpath; errno = ENOSYS; return -1;
}
int32_t CreateSymLink(const char *target, const char *linkpath) {
    (void)target; (void)linkpath; errno = ENOSYS; return -1;
}
int32_t ForkAndExecProcess(const char *path, char *const argv[], char *const envp[],
                           const char *cwd, int32_t *stdin_fd, int32_t *stdout_fd,
                           int32_t *stderr_fd, int32_t *child_pid) {
    (void)path; (void)argv; (void)envp; (void)cwd;
    (void)stdin_fd; (void)stdout_fd; (void)stderr_fd; (void)child_pid;
    errno = ENOSYS; return -1;
}
int32_t KillProcess(int32_t pid, int32_t sig) {
    (void)pid; (void)sig; errno = ENOSYS; return -1;
}
int32_t WaitPid(int32_t pid, int32_t options, int32_t *status) {
    (void)pid; (void)options; (void)status; errno = ENOSYS; return -1;
}
int32_t SetDate(void *tm_ptr) { (void)tm_ptr; errno = ENOSYS; return -1; }
int32_t GetInodeData(const char *path, uint64_t *dev, uint64_t *ino) {
    struct stat st;
    if (path == NULL || lstat(path, &st) != 0) return -1;
    if (dev != NULL) *dev = (uint64_t)st.st_dev;
    if (ino != NULL) *ino = (uint64_t)st.st_ino;
    return 0;
}

extern void *rbt_musl_dlopen(const char *filename, int flags);

/* Route P/Invoke probes for the statically linked rbt_avalonia_shim straight
 * to the host self-handle so rbt_surface_* resolves without an extra .so. */
void *dlopen(const char *filename, int flags) {
    if (is_host_builtin_lib(filename)) {
        return rbt_musl_dlopen(NULL, flags);
    }
    void *h = rbt_musl_dlopen(filename, flags);
    if (h == NULL && filename != NULL) {
        size_t len = strlen(filename);
        if (len > 0U && len + 4U < CORECLR_PATH_BUF_CAP &&
            (len < 3U || strcmp(filename + len - 3U, ".so") != 0)) {
            char with_so[CORECLR_PATH_BUF_CAP];
            memcpy(with_so, filename, len);
            memcpy(with_so + len, ".so", 4U);
            h = rbt_musl_dlopen(with_so, flags);
        }
    }
    return h;
}

static void *open_coreclr_so(void) {
    const char *candidates[] = {
        "/pkg/libcoreclr.so",
        "/usr/lib/libcoreclr.so",
        "libcoreclr.so",
        NULL
    };
    for (int i = 0; candidates[i] != NULL; i++) {
        (void)dlerror();
        void *h = dlopen(candidates[i], RTLD_NOW);
        if (h != NULL) {
            return h;
        }
    }
    return NULL;
}

int main(int argc, char **argv) {
    const char *managed_app = (argc > 1 && argv[1] != NULL && argv[1][0] != '\0')
                                  ? argv[1]
                                  : CORECLR_DEFAULT_APP;

    int app_argc = (argc > 2) ? (argc - 2) : 0;
    const char **app_argv = (app_argc > 0) ? (const char **)(argv + 2) : NULL;

    /* Build TRUSTED_PLATFORM_ASSEMBLIES strictly from capability-mounted /pkg and /usr/lib. */
    static char tpa_buf[CORECLR_TPA_BUF_CAP];
    size_t tpa_pos = 0U;
    tpa_buf[0] = '\0';
    scan_tpa_dir(CORECLR_PKG_DIR, tpa_buf, sizeof(tpa_buf), &tpa_pos);
    scan_tpa_dir(CORECLR_USRLIB_DIR, tpa_buf, sizeof(tpa_buf), &tpa_pos);

    if (tpa_pos == 0U && has_dll_suffix(managed_app)) {
        size_t len = strlen(managed_app);
        if (len + 1U <= sizeof(tpa_buf)) {
            memcpy(tpa_buf, managed_app, len + 1U);
            tpa_pos = len;
        }
    }

    static const char *const app_paths = CORECLR_PKG_DIR ":" CORECLR_USRLIB_DIR;
    static char exe_path[CORECLR_PATH_BUF_CAP];
    snprintf(exe_path, sizeof(exe_path), "%s/coreclr-host.elf", CORECLR_PKG_DIR);

    void *lib = open_coreclr_so();
    if (lib == NULL) {
        const char *err = dlerror();
        fprintf(stderr, "coreclr-host: dlopen(libcoreclr.so) failed: %s\n",
                err != NULL ? err : "(unknown error)");
        return 1;
    }

    (void)dlerror();
    coreclr_initialize_fn init_fn =
        (coreclr_initialize_fn)(uintptr_t)dlsym(lib, "coreclr_initialize");
    coreclr_execute_assembly_fn exec_fn =
        (coreclr_execute_assembly_fn)(uintptr_t)dlsym(lib, "coreclr_execute_assembly");
    coreclr_shutdown_fn shutdown_fn =
        (coreclr_shutdown_fn)(uintptr_t)dlsym(lib, "coreclr_shutdown");

    if (init_fn == NULL || exec_fn == NULL || shutdown_fn == NULL) {
        const char *err = dlerror();
        fprintf(stderr, "coreclr-host: missing CoreCLR entry point: %s\n",
                err != NULL ? err : "(symbol not found)");
        (void)dlclose(lib);
        return 2;
    }
    const char *prop_keys[] = {
        "TRUSTED_PLATFORM_ASSEMBLIES",
        "APP_PATHS",
        "NATIVE_DLL_SEARCH_DIRECTORIES",
        "DOTNET_EnableWriteXorExecute",
        "DOTNET_EnableDiagnostics",
        "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"
    };
    const char *prop_values[] = {
        tpa_buf,
        app_paths,
        app_paths,
        "1",
        "0",
        "1"
    };
    const int prop_count = (int)(sizeof(prop_keys) / sizeof(prop_keys[0]));

    /* Also export DOTNET_* knobs and writable XDG/HOME defaults. */
    (void)setenv("DOTNET_EnableWriteXorExecute", "1", 1);
    (void)setenv("DOTNET_EnableDiagnostics", "0", 1);
    (void)setenv("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT", "1", 1);
    (void)setenv("HOME", "/tmp", 0);
    (void)setenv("TMPDIR", "/tmp", 0);
    (void)setenv("XDG_CONFIG_HOME", "/tmp/.config", 0);
    (void)setenv("XDG_DATA_HOME", "/tmp/.local/share", 0);
    (void)setenv("XDG_CACHE_HOME", "/tmp/.cache", 0);

    void *host_handle = NULL;
    unsigned int domain_id = 0U;
    int hr = init_fn(exe_path,
                     "rbt-os",
                     prop_count,
                     prop_keys,
                     prop_values,
                     &host_handle,
                     &domain_id);
    if (hr < 0) {
        fprintf(stderr, "coreclr-host: coreclr_initialize failed: 0x%08x\n",
                (unsigned int)hr);
        (void)dlclose(lib);
        return 3;
    }

    unsigned int exit_code = 0U;
    hr = exec_fn(host_handle, domain_id, app_argc, app_argv, managed_app, &exit_code);
    if (hr < 0) {
        fprintf(stderr, "coreclr-host: coreclr_execute_assembly(%s) failed: 0x%08x\n",
                managed_app, (unsigned int)hr);
        (void)shutdown_fn(host_handle, domain_id);
        (void)dlclose(lib);
        return 4;
    }

    int shut_hr = shutdown_fn(host_handle, domain_id);
    if (shut_hr < 0) {
        fprintf(stderr, "coreclr-host: coreclr_shutdown failed: 0x%08x\n",
                (unsigned int)shut_hr);
    }

    (void)dlclose(lib);
    return (int)exit_code;
}
