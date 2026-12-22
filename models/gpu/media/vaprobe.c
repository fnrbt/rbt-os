// vaprobe: vainfo-like VAAPI capability dump for the fakegpu media harness
// (no X11/Wayland dependency).  Prints one line per profile/entrypoint:
//   [vaprobe] PROFILE <name> ENTRYPOINT <name> rc=0x.. packed=0x..
// and "[vaprobe] driver <vendor string>".  Exit 0 iff vaInitialize succeeded.
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <unistd.h>
#include <va/va.h>
#include <va/va_drm.h>
#include <va/va_str.h>

int main(int argc, char **argv) {
    const char *node = argc > 1 ? argv[1] : "/dev/dri/renderD128";
    int fd = open(node, O_RDWR);
    if (fd < 0) { printf("[vaprobe] FAIL open %s\n", node); return 1; }
    VADisplay dpy = vaGetDisplayDRM(fd);
    int maj = 0, min = 0;
    VAStatus st = vaInitialize(dpy, &maj, &min);
    if (st != VA_STATUS_SUCCESS) { printf("[vaprobe] FAIL vaInitialize: %s\n", vaErrorStr(st)); return 1; }
    printf("[vaprobe] va %d.%d driver %s\n", maj, min, vaQueryVendorString(dpy));
    int np = vaMaxNumProfiles(dpy), ne = vaMaxNumEntrypoints(dpy);
    VAProfile *profs = calloc(np, sizeof *profs);
    VAEntrypoint *eps = calloc(ne, sizeof *eps);
    vaQueryConfigProfiles(dpy, profs, &np);
    for (int i = 0; i < np; i++) {
        int n = 0;
        if (vaQueryConfigEntrypoints(dpy, profs[i], eps, &n) != VA_STATUS_SUCCESS) continue;
        for (int j = 0; j < n; j++) {
            VAConfigAttrib a[2] = { { VAConfigAttribRateControl, 0 }, { VAConfigAttribEncPackedHeaders, 0 } };
            vaGetConfigAttributes(dpy, profs[i], eps[j], a, 2);
            printf("[vaprobe] PROFILE %s ENTRYPOINT %s rc=0x%x packed=0x%x\n",
                   vaProfileStr(profs[i]), vaEntrypointStr(eps[j]), a[0].value, a[1].value);
        }
    }
    vaTerminate(dpy);
    close(fd);
    printf("[vaprobe] OK\n");
    return 0;
}
