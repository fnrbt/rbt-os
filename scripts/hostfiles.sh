# Sourced (bash): the guest-side host files a test boots with -- OVMF images, the
# guest kernel and its modules, linux-firmware, busybox.  Under the build service
# (`tools/build/b run`, every gate, selftest and pool run) they come from b's
# pinned snapshot (HOSTFILES, OVMF_CODE, OVMF_VARS, OVMF_FD, OVMF_DIR, MODROOT,
# FW_DIR, KVER, VMLINUZ, BUSYBOX), so a distro update on the host cannot change a
# verdict and the remote pool boots exactly what this host would.  Inside a b run a
# missing variable is a hard error; outside one (manual runs) this host's own
# files are used, with a warning.
# This is the ONLY place that may name /usr/share/OVMF, /lib/firmware or
# /lib/modules literally (w refuses new literal uses in harness/scripts).
_hf() {   # _hf VAR fallback
    if [[ -z "${!1:-}" ]]; then
        if [[ -n "${B_PIN_DIR:-}" || "${B_STRICT:-0}" != 0 ]]; then
            echo "FATAL: $1 is not set in this b run (pinned host files missing; see tools/build/b host_env)" >&2
            exit 2
        fi
        printf -v "$1" '%s' "$2"
        [[ -n "${_HF_WARNED:-}" ]] || echo "hostfiles: not under tools/build/b: using this host's unpinned files" >&2
        _HF_WARNED=1
    fi
    export "$1"
}
# sock_dir DIR: a directory for DIR's UNIX sockets whose paths stay under the 108-byte
# limit.  Under b, B_SOCK_DIR (/run/user/UID/b/<run id>, removed with the run) gets a
# subdir per DIR; outside b, DIR itself when short, else ~/.cache/fsc-sock/<hash>.
# (12-16: per-tree selftest run dirs made 130+ byte QMP paths; QEMU refused to start.)
sock_dir() {
    local d=$1 h b
    if [[ -z "${B_SOCK_DIR:-}" && ${#d} -lt 80 ]]; then printf '%s\n' "$d"; return; fi
    h=$(printf '%s' "$d" | md5sum | cut -c1-10)
    b=${B_SOCK_DIR:-$HOME/.cache/fsc-sock}
    mkdir -p "$b/$h" && printf '%s\n' "$b/$h"
}
_hf KVER      "${KVER:-7.0.0-48-generic}"
_hf OVMF_CODE /usr/share/OVMF/OVMF_CODE_4M.fd
_hf OVMF_VARS /usr/share/OVMF/OVMF_VARS_4M.fd
_hf OVMF_FD   /usr/share/ovmf/OVMF.fd
_hf OVMF_DIR  "$(dirname "$OVMF_CODE")"
_hf FW_DIR    /lib/firmware
[[ -n "${MODROOT:-}" && -z "${MOD_DIR:-}" ]] && MOD_DIR="$MODROOT/lib/modules/$KVER"
_hf MOD_DIR   "/lib/modules/$KVER"
