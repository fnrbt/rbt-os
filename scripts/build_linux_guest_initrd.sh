#!/usr/bin/env bash
set -euo pipefail

# Build a reproducible busybox+cpio initramfs containing the rbt-os Linux guest
# shims, session launcher, System Linux agent and rbt-guest-probe.
# Intended for Linux hosts with busybox, cpio, and gcc (e.g. vst).
#
# Usage: scripts/build_linux_guest_initrd.sh [OUTPUT_PATH]
# Optional: INCLUDE_XWAYLAND=1, LINUX_GUEST_ROOTFS=/path/to/trusted-rootfs
# Boot with rbt.session=1 rbt.kind=system|component|ephemeral [rbt.x11=1].

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
GUEST_DIR="$ROOT/user/linux-guest"
OUT="${1:-$ROOT/build/linux-guest-initrd.cpio.gz}"
OUT="$(realpath -m "$OUT")"

for tool in gcc busybox cpio gzip; do
    if ! command -v "$tool" >/dev/null 2>&1; then
        echo "missing required tool: $tool" >&2
        exit 1
    fi
done

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

STAGE="$WORK/root"
mkdir "$STAGE"
if [[ -n ${LINUX_GUEST_ROOTFS:-} ]]; then
    cp -a "$LINUX_GUEST_ROOTFS/." "$STAGE/"
fi
# Permit usr-merged images, but never install through an absolute host symlink.
for dir in bin sbin etc proc sys dev tmp nix/store run usr/bin usr/share/X11 lib lib64; do
    [[ $(realpath -m "$STAGE/$dir") == "$STAGE/"* ]] || {
        echo "rootfs directory escapes guest: $dir" >&2; exit 1;
    }
    mkdir -p "$STAGE/$dir"
done
chmod 1777 "$STAGE/tmp"
rm -f "$STAGE/init"
# Container exports can contain a regular /dev/console. Leaving that in
# the archive diverts PID 1's inherited stdout/stderr into a guest file.
if [[ -f $STAGE/dev/console ]]; then rm -f "$STAGE/dev/console"; fi

# Prefer static linking for standalone initramfs; fall back to dynamic if libc.a is absent.
CFLAGS=(-std=c11 -O2 -Wall -Wextra -Werror -pedantic)
LINK_FLAGS=()
if printf 'int main(void){return 0;}\n' | gcc -x c -static - -o "$WORK/static_check" >/dev/null 2>&1; then
    LINK_FLAGS=(-static)
fi

build_bin() {
    local src="$1"
    local dst="$2"
    gcc "${CFLAGS[@]}" "${@:3}" "${LINK_FLAGS[@]}" "$GUEST_DIR/$src" -o "$WORK/$dst"
    install -m755 "$WORK/$dst" "$STAGE/bin/$dst"
    if [[ ${#LINK_FLAGS[@]} == 0 ]]; then install_libs "$WORK/$dst"; fi
}

# Only trusted host executables are inspected. Install resolved dependencies
# under the requested SONAME, not a host-specific path from LD_LIBRARY_PATH.
install_libs() {
    local deps name arrow src rest dst
    if ! deps=$(LC_ALL=C ldd "$1" 2>&1); then
        [[ $deps == *"not a dynamic executable"* ]] && return
        echo "$deps" >&2; exit 1
    fi
    while read -r name arrow src rest; do
        if [[ $arrow == '=>' ]]; then
            [[ $src == /* ]] || { echo "unresolved dependency $name for $1" >&2; exit 1; }
            dst="/lib/$name"
        elif [[ $name == /* ]]; then
            src="$name"
            dst="$name"
        else
            continue
        fi
        if [[ ! -e $STAGE$dst ]]; then
            install -Dm755 "$src" "$STAGE$dst"
        fi
    done <<<"$deps"
}
build_bin rbt_guest_launch.c rbt-guest-launch
build_bin rbt_wl_shim.c rbt-wl-shim -DRBT_WL_PASTE
build_bin rbt_portal_shim.c rbt-portal-shim
build_bin rbt_system_linux_agent.c rbt-system-linux-agent
build_bin rbt_guest_probe.c rbt-guest-probe

# Copy busybox and create minimal applet symlinks.
BB_BIN="$(command -v busybox)"
install -m755 "$BB_BIN" "$STAGE/bin/busybox"
install_libs "$BB_BIN"
for app in sh mount umount mkdir ls cat echo poweroff sleep dmesg insmod chmod rm; do
    if [[ ! -e $STAGE/bin/$app && ! -L $STAGE/bin/$app ]]; then
        ln -s /bin/busybox "$STAGE/bin/$app"
    fi
done

if [[ ${INCLUDE_XWAYLAND:-0} == 1 ]]; then
    for tool in xwayland-satellite Xwayland xkbcomp; do
        src=$(command -v "$tool") || { echo "missing X11 guest dependency: $tool" >&2; exit 1; }
        install -m755 "$src" "$STAGE/usr/bin/$tool"
        install_libs "$src"
    done
    xwayland-satellite --test-listenfd-support
    # Xwayland resolves the server's local username for SI:localuser
    # authorization. A bare initramfs otherwise rejects even same-UID clients.
    if [[ ! -e $STAGE/etc/passwd && ! -L $STAGE/etc/passwd ]]; then
        printf 'root:x:0:0:root:/root:/bin/sh\n' >"$STAGE/etc/passwd"
    fi
    if [[ ! -e $STAGE/usr/share/X11/xkb && ! -L $STAGE/usr/share/X11/xkb ]]; then
        cp -aL /usr/share/X11/xkb "$STAGE/usr/share/X11/xkb"
    fi
fi

# Optionally bundle vsock + virtiofs kernel modules for modular guest kernels.
MOD_ROOT=""
if [ -n "${KMOD_DIR:-}" ]; then
    MOD_ROOT="$KMOD_DIR"
elif [ "${INCLUDE_KMODS:-0}" = "1" ]; then
    MOD_ROOT="/lib/modules/${KVER:-$(uname -r)}"
fi
if [ -n "$MOD_ROOT" ]; then
    mkdir -p "$STAGE/lib/modules"
    for mod in \
        kernel/net/vmw_vsock/vsock.ko \
        kernel/net/vmw_vsock/vmw_vsock_virtio_transport_common.ko \
        kernel/net/vmw_vsock/vmw_vsock_virtio_transport.ko \
        kernel/drivers/virtio/virtio_dma_buf.ko \
        kernel/drivers/gpu/drm/virtio/virtio-gpu.ko \
        kernel/drivers/char/hw_random/virtio-rng.ko \
        kernel/drivers/nvdimm/nd_virtio.ko \
        kernel/drivers/nvdimm/virtio_pmem.ko \
        kernel/drivers/nvdimm/nd_pmem.ko \
        kernel/drivers/dax/dax_pmem.ko \
        kernel/sound/virtio/virtio_snd.ko \
        kernel/fs/fuse/virtiofs.ko \
        kernel/fs/overlayfs/overlay.ko; do
        if [[ $mod == */overlay.ko && ! -x $STAGE/usr/bin/podman ]]; then continue; fi
        dst="$STAGE/lib/modules/$(basename "$mod")"
        if [ -f "$MOD_ROOT/$mod" ]; then
            cp "$MOD_ROOT/$mod" "$dst"
        elif [ -f "$MOD_ROOT/$mod.zst" ]; then
            zstd -dq -c "$MOD_ROOT/$mod.zst" >"$dst"
        else
            echo "warning: module not found: $MOD_ROOT/$mod(.zst)" >&2
        fi
    done
fi

cat >"$STAGE/init" <<'EOF'
#!/bin/sh
export PATH=/bin:/usr/bin:/sbin:/usr/sbin
mount -t proc proc /proc
mount -t sysfs sysfs /sys
mount -t devtmpfs devtmpfs /dev 2>/dev/null || true
mkdir -p /nix/store

for m in vsock.ko vmw_vsock_virtio_transport_common.ko vmw_vsock_virtio_transport.ko virtio_dma_buf.ko virtio-gpu.ko virtio-rng.ko nd_virtio.ko virtio_pmem.ko nd_pmem.ko dax_pmem.ko virtio_snd.ko virtiofs.ko; do
    if [ -f "/lib/modules/$m" ]; then
        insmod "/lib/modules/$m" || echo "[LINUX-GUEST-INIT] insmod $m failed"
    fi
done

# rbt.component-exchange=1 only opts this guest into starting its local portal
# transport. It is not authority: the host worker enforces the actual grant.
# Ambiguous kind or exchange options leave the portal off.
parse_options() {
    mode=probe
    x11=0
    portal=0
    export RBT_LINUX_KIND=ephemeral
    export RBT_GPU_PROFILE=venus
    kind_count=0
    exchange_count=0
    exchange=
    for opt in "$@"; do
        case "$opt" in
            rbt.session=1) mode=session ;;
            rbt.kind=*) RBT_LINUX_KIND=${opt#rbt.kind=}; kind_count=$((kind_count + 1)) ;;
            rbt.gpu=*) RBT_GPU_PROFILE=${opt#rbt.gpu=} ;;
            rbt.x11=1) x11=1 ;;
            rbt.component-exchange|rbt.component-exchange=*)
                exchange=${opt#rbt.component-exchange}
                exchange_count=$((exchange_count + 1)) ;;
        esac
    done
    if [ "$mode" = session ] && [ "$RBT_LINUX_KIND" = component ] &&
       [ "$kind_count" = 1 ] && [ "$exchange_count" = 1 ] && [ "$exchange" = "=1" ]; then
        portal=1
    fi
}

# The socket file appears at bind(), before listen(). Wait for the kernel to
# report it as accepting (__SO_ACCEPTCON), without consuming a connection.
portal_ready() {
    [ -S "$portal_socket" ] || return 1
    while read -r p_num p_refs p_proto p_flags p_type p_state p_inode p_path; do
        if [ "$p_flags" = 00010000 ] && [ "$p_path" = "$portal_socket" ]; then return 0; fi
    done </proc/net/unix
    return 1
}

# Only called after with_portal saw the path vacant and started its own child.
portal_stop() {
    kill "$portal_pid" 2>/dev/null
    wait "$portal_pid" 2>/dev/null
    if [ -S "$portal_socket" ]; then rm -f "$portal_socket"; fi
    unset RBT_PORTAL_SOCKET
}

# with_portal CLIENT COMMAND [ARG...]: run COMMAND, with the portal client
# listening for its whole lifetime if parse_options approved one.
with_portal() {
    portal_client=$1
    shift
    unset RBT_PORTAL_SOCKET
    if [ "$portal" != 1 ]; then
        "$@"
        return $?
    fi
    case "$(ls -ld "$XDG_RUNTIME_DIR")" in
        drwx------*) ;;
        *) echo "[LINUX-GUEST-INIT] portal needs a private runtime directory"; return 1 ;;
    esac
    portal_socket=$XDG_RUNTIME_DIR/rbt-portal.sock
    if [ -e "$portal_socket" ] || [ -L "$portal_socket" ]; then
        echo "[LINUX-GUEST-INIT] stale portal socket: $portal_socket"
        return 1
    fi
    "$portal_client" --listen "$portal_socket" &
    portal_pid=$!
    portal_tries=50
    until portal_ready; do
        portal_tries=$((portal_tries - 1))
        if [ "$portal_tries" -le 0 ] || ! kill -0 "$portal_pid" 2>/dev/null; then
            echo "[LINUX-GUEST-INIT] portal client did not become ready"
            portal_stop
            return 1
        fi
        # Fractional sleep is a BusyBox build option.
        sleep 0.1 2>/dev/null || sleep 1
    done
    export RBT_PORTAL_SOCKET="$portal_socket"
    "$@"
    portal_status=$?
    portal_stop
    return "$portal_status"
}

session() {
    export XDG_RUNTIME_DIR=/run/rbt
    mkdir -p /dev/shm "$XDG_RUNTIME_DIR" || return 1
    chmod 0700 "$XDG_RUNTIME_DIR" || return 1
    chmod 1777 /tmp /dev/shm || return 1
    # Wave M6 Crostini default: Mesa Venus (Vulkan capset=4) + Zink (GL over Venus)
    # + sommelier/cross-domain zero-copy Wayland (capset=5). VirGL is opt-in compat only.
    if [ "${RBT_GPU_PROFILE:-venus}" != "virgl-compat" ]; then
        export VK_ICD_FILENAMES=/usr/share/vulkan/icd.d/virtio_icd.json
        export MESA_LOADER_DRIVER_OVERRIDE=zink
        export GALLIUM_DRIVER=zink
        export SOMMELIER_DRM_DEVICE=/dev/dri/renderD128
        export SOMMELIER_GLAMOR=0
        export RBT_CROSS_DOMAIN_WAYLAND=1
    fi
    case "$RBT_LINUX_KIND" in
        system|ephemeral|component) ;;
        *) echo "[LINUX-GUEST-INIT] invalid rbt.kind"; return 1 ;;
    esac
    if [ "$RBT_LINUX_KIND" = system ] && [ -f /opt/rbt-posix-sdk.tar ]; then
        # No systemd in this initramfs. Give the OCI runtime its own devpts,
        # cgroup hierarchy (including pids), and a mount for overlay storage.
        if [ -f /lib/modules/overlay.ko ]; then
            insmod /lib/modules/overlay.ko || return 1
        fi
        mkdir -p /dev/pts /sys/fs/cgroup /var/lib/containers /var/tmp || return 1
        mount -t devpts devpts /dev/pts || return 1
        mount -t cgroup2 none /sys/fs/cgroup || return 1
        mount -t tmpfs tmpfs /var/lib/containers || return 1
        # Loading an OCI archive stages its layers again. The initramfs
        # root may already be near its size limit from the archive itself.
        mount -t tmpfs -o mode=1777 tmpfs /var/tmp || return 1
        podman load -i /opt/rbt-posix-sdk.tar || return 1
        /bin/busybox rm /opt/rbt-posix-sdk.tar
    fi
    if [ -x /bin/rbt-guest-session ]; then
        set -- /bin/rbt-guest-session
    elif [ "$RBT_LINUX_KIND" = system ]; then
        set -- /bin/rbt-system-linux-agent --vsock-connect-host 5002
    else
        echo "[LINUX-GUEST-INIT] $RBT_LINUX_KIND requires /bin/rbt-guest-session"
        return 1
    fi
    if [ "$x11" = 1 ]; then
        [ -x /usr/bin/xwayland-satellite ] && [ -x /usr/bin/Xwayland ] || {
            echo "[LINUX-GUEST-INIT] rbt.x11=1 requires INCLUDE_XWAYLAND=1"
            return 1
        }
        with_portal /bin/rbt-portal-shim /bin/rbt-guest-launch --x11 -- "$@"
    else
        with_portal /bin/rbt-portal-shim /bin/rbt-guest-launch -- "$@"
    fi
}

parse_options $(cat /proc/cmdline)
if [ "$mode" = session ]; then
    session
else
    echo "[LINUX-GUEST-INIT] starting rbt-guest-probe"
    /bin/rbt-guest-probe
fi
echo "[LINUX-GUEST-INIT] $mode exit=$?"

poweroff -f || sleep 5
EOF
chmod 0755 "$STAGE/init"

mkdir -p "$(dirname "$OUT")"
(
    cd "$STAGE"
    find . -print0 | LC_ALL=C sort -z | cpio --null -o -H newc --owner=0:0 2>/dev/null | gzip -9n >"$OUT"
)

echo "built initrd: $OUT ($(wc -c <"$OUT") bytes)"
