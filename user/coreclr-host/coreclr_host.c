/* Minimal freestanding ring-3 CoreCLR host for rbt-os.
 *
 * Loads libcoreclr.so through rbt-os's strict-W^X capability-backed dynamic
 * loader (rbt_musl_dl: /pkg first, then /usr/lib), resolves the three CoreCLR
 * hosting entry points (coreclr_initialize, coreclr_execute_assembly,
 * coreclr_shutdown), configures CoreCLR with strict W^X enabled and zero
 * ambient host Linux paths, executes the target managed assembly, and shuts
 * down cleanly.
 */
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
#define CORECLR_TPA_BUF_CAP   16384U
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
