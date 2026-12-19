#!/usr/bin/env bash
# Exercise the real Linux audio judge without a QEMU boot.
set -euo pipefail

DEV_HOOK_DIR=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d "${TMPDIR:-.}/audio-verdict.XXXXXX")
trap 'rm -rf -- "$tmp"' EXIT
DEV=audio DEV_DIR="$tmp" DEV_GUEST_LOG="$tmp/guest.log" DMESG="$tmp/dmesg.txt" QEMU_STDERR="$tmp/qemu-stderr.log"
printf '%s\n' 'snd_hda_intel 0000:00:1f.3: bound 0000:00:02.0 (ops i915_audio_component_bind_ops)' >"$DMESG"
: >"$QEMU_STDERR"

write_log() {
    {
        printf '%s\n' 'MULTI-AUDIO OK driver snd_hda_intel' \
            'MULTI-AUDIO OK eld 36 entries (9 pins x 4 devices), 1 with a monitor' \
            'MULTI-AUDIO OK hdmi pcms 4' '@@codec-begin'
        cat "$DEV_HOOK_DIR/ref_codec_adl-s.txt"
        printf '\n%s\n' '@@codec-end' "$@"
    } >"$DEV_GUEST_LOG"
}

expect_verdict() {
    local arg=$1 expected_rc=$2 expected_summary=$3 diagnostic=$4 out rc=0
    out=$(DEV_ARG=$arg; source "$DEV_HOOK_DIR/host.sh" && dev_linux_check) || rc=$?
    if [[ $rc != "$expected_rc" || ${out##*$'\n'} != "$expected_summary"* || $out != *"$diagnostic"* ]]; then
        printf 'Expected %s with %s (rc=%s, opts=%s); got rc=%s:\n%s\n' \
            "$expected_summary" "$diagnostic" "$expected_rc" "$arg" "$rc" "$out" >&2
        exit 1
    fi
}

played='MULTI-AUDIO OK playback hw:0,3 hw_ptr +48000/1s'
done_ok='MULTI-AUDIO OK done'
exit_ok='@@multi end audio rc=0'
write_log "$played" "$done_ok" "$exit_ok"
expect_verdict '' 0 'audio OK:' ''

# Codec, driver, ELD and even completion are not evidence of playback.
write_log "$done_ok" "$exit_ok"
expect_verdict '' 1 'audio FAIL' 'guest: no successful HDMI playback'
expect_verdict 'play=0' 0 'audio OK:' ''

write_log 'MULTI-AUDIO OK playback hw:0,3' "$done_ok" "$exit_ok"
expect_verdict '' 1 'audio FAIL' 'guest: no successful HDMI playback'

write_log "$played" 'MULTI-AUDIO FAIL playback hw:0,3 rc=1' "$done_ok" "$exit_ok"
expect_verdict '' 1 'audio FAIL' 'MULTI-AUDIO FAIL playback hw:0,3 rc=1'

# Positive check markers do not override failure or truncation of the guest run.
write_log "$played" "$done_ok" '@@multi end audio rc=1'
expect_verdict '' 1 'audio FAIL' 'guest: no successful exit (@@multi end audio rc=1)'
write_log "$played" "$done_ok"
expect_verdict '' 1 'audio FAIL' 'guest: no successful exit'
write_log "$played" "$exit_ok"
expect_verdict '' 1 'audio FAIL' 'guest: no successful audio completion'

printf '%s\n' 'audio verdict fixtures passed'
