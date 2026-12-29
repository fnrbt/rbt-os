#!/usr/bin/env bash
# Exercise the generated guest /init's portal option parsing and launcher with
# the real portal shim, unprivileged and confined to a temporary directory.
#
# Usage: bash scripts/test_linux_portal_init.sh /private/compiled/shim
set -euo pipefail

[[ $# == 1 && -f $1 && -x $1 ]] || { echo "usage: $0 COMPILED_PORTAL_SHIM" >&2; exit 2; }
shim=$(realpath -- "$1")
root=$(cd "$(dirname "$0")/.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

fail() {
    echo "FAIL: $*" >&2
    [[ ! -s $work/output ]] || cat "$work/output" >&2
    exit 1
}

# Only these functions leave the heredoc; no mounts, poweroff or /run paths.
for fn in parse_options portal_ready portal_stop with_portal; do
    sed -n "/^$fn() {\$/,/^}\$/p" "$root/scripts/build_linux_guest_initrd.sh" >"$work/function"
    [[ -s $work/function ]] || fail "cannot extract $fn"
    cat "$work/function" >>"$work/run.sh"
done
cat >>"$work/run.sh" <<'EOF'
client=$1
cmdline=$2
shift 2
parse_options $cmdline
with_portal "$client" "$@"
EOF

# Stands where the guest session would run and records what it can see.
cat >"$work/session.sh" <<'EOF'
sock=${RBT_PORTAL_SOCKET-unset}
if [ -S "$sock" ]; then
    listening=$(awk -v p="$sock" '$4 == "00010000" && $8 == p' /proc/net/unix | wc -l)
    echo "$sock mode=$(stat -c %a "$sock") listening=$listening"
else
    echo "$sock entries=$(ls -A "$XDG_RUNTIME_DIR")"
fi >"$SESSION_LOG"
exit 7
EOF

new_runtime() {
    runtime=$(mktemp -d "$work/rt.XXXXXX")
    chmod 0700 "$runtime"
}

# launch CMDLINE: sets status and seen (empty if the session never ran).
launch() {
    rm -f "$work/seen"
    status=0
    XDG_RUNTIME_DIR=$runtime SESSION_LOG=$work/seen RBT_PORTAL_SOCKET=/inherited \
        timeout 60 "${shell[@]}" "$work/run.sh" "$shim" "$1" sh "$work/session.sh" \
        </dev/null >"$work/output" 2>&1 || status=$?
    seen=
    if [[ -e $work/seen ]]; then seen=$(<"$work/seen"); fi
}

gone() {
    [[ ! -e $1 && ! -L $1 ]] || fail "socket left behind: $1"
    if grep -qF -- "$1" /proc/net/unix; then fail "client still listening: $1"; fi
}

expect_portal() {
    new_runtime
    launch "$1"
    local sock=$runtime/rbt-portal.sock
    [[ $seen == "$sock mode=600 listening=1" ]] || fail "[$1] session saw: $seen"
    [[ $status == 7 ]] || fail "[$1] session status became $status"
    gone "$sock"
}

expect_no_portal() {
    new_runtime
    launch "$1"
    [[ $seen == "unset entries=" ]] || fail "[$1] session saw: $seen"
    [[ $status == 7 ]] || fail "[$1] session status became $status"
    [[ -z $(ls -A "$runtime") ]] || fail "[$1] runtime directory was modified"
}

expect_refused() {
    launch "$approved"
    [[ $status == 1 && -z $seen ]] || fail "$1: status=$status session saw: $seen"
}

approved='rbt.session=1 rbt.kind=component rbt.component-exchange=1'

check_shell() {
    expect_portal "$approved"
    expect_portal 'console=hvc0 rbt.component-exchange=1 rbt.x11=1 rbt.kind=component rbt.session=1'

    local cmdline
    while IFS= read -r cmdline; do
        expect_no_portal "$cmdline"
    done <<'EOF'

rbt.session=1
rbt.kind=component rbt.component-exchange=1
rbt.session=0 rbt.kind=component rbt.component-exchange=1
rbt.session=1 rbt.component-exchange=1
rbt.session=1 rbt.kind= rbt.component-exchange=1
rbt.session=1 rbt.kind=system rbt.component-exchange=1
rbt.session=1 rbt.kind=ephemeral rbt.component-exchange=1
rbt.session=1 rbt.kind=components rbt.component-exchange=1
rbt.session=1 rbt.kind=component
rbt.session=1 rbt.kind=component rbt.component-exchange
rbt.session=1 rbt.kind=component rbt.component-exchange=
rbt.session=1 rbt.kind=component rbt.component-exchange=0
rbt.session=1 rbt.kind=component rbt.component-exchange=11
rbt.session=1 rbt.kind=component rbt.kind=component rbt.component-exchange=1
rbt.session=1 rbt.kind=system rbt.kind=component rbt.component-exchange=1
rbt.session=1 rbt.kind=component rbt.kind=system rbt.component-exchange=1
rbt.session=1 rbt.kind=component rbt.component-exchange=1 rbt.component-exchange=1
rbt.session=1 rbt.kind=component rbt.component-exchange=0 rbt.component-exchange=1
rbt.session=1 rbt.kind=component rbt.component-exchange=1 rbt.component-exchange=0
EOF

    # A stale path is refused and left untouched.
    new_runtime
    echo keep >"$runtime/rbt-portal.sock"
    expect_refused "stale file"
    [[ $(<"$runtime/rbt-portal.sock") == keep ]] || fail "stale file was modified"
    new_runtime
    ln -s missing "$runtime/rbt-portal.sock"
    expect_refused "stale symlink"
    [[ -L $runtime/rbt-portal.sock ]] || fail "stale symlink was removed"

    new_runtime
    chmod 0755 "$runtime"
    expect_refused "public runtime directory"
    gone "$runtime/rbt-portal.sock"

    # Too long for sun_path, so the real client exits without binding.
    new_runtime
    runtime=$runtime/$(printf '%0120d' 0)
    mkdir -m 0700 "$runtime"
    expect_refused "client startup failure"
    gone "$runtime/rbt-portal.sock"
}

shell=(sh)
check_shell
if command -v busybox >/dev/null 2>&1; then
    shell=(busybox sh)
    check_shell
    echo "PASS: Linux guest portal init (sh, busybox sh)"
else
    echo "PASS: Linux guest portal init (sh only; busybox not found)"
fi
