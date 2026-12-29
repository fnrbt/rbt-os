#!/usr/bin/env bash
# Host regression test and measurement of how waits, and signals without an output, are
# admitted without a CAPTURE. The pieces under test are extracted as they stand: the
# storage in GUEST and capture from split.c, the wait and signal cases of
# desktop_policy_checked and their helpers from split_policy.inc, desktop_admit and what
# it calls from split_desktop.inc, and the wait and signal cases of split_base_capture.
# split_capture.h is included whole. Needs only a C compiler: no engine build and no cache.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

# cut_between FILE FIRST LAST: the lines from the first match of FIRST up to the next
# match of LAST. Fails if either is gone, so that a moved piece cannot drop out unnoticed.
cut_between() {
    awk -v first="$2" -v last="$3" '
        !on && !done && $0 ~ first { on = 1; print; next }
        on { print; if ($0 ~ last) { on = 0; done = 1 } }
        END { if (!done) { print "wait_capture_test: not found: " first " .. " last > "/dev/stderr"; exit 1 } }' "$1"
}

# cut_shared_success FILE SERVICE: the case label of SERVICE and the "return STATUS_SUCCESS;"
# that it shares with the labels after it, without those labels. Fails if the label is gone,
# or if anything but labels and comments stands between it and that return.
cut_shared_success() {
    awk -v label="case $2:" '
        !on && (at = index($0, label)) { on = 1; $0 = substr($0, at + length(label)) }
        on { text = text $0 "\n"; if ($0 ~ /return[^;]*;/) exit }
        END {
            gsub(/\/\*([^*]|\*+[^*\/])*\*+\//, " ", text)
            gsub(/\/\/[^\n]*/, " ", text)
            gsub(/case[ \t]+[A-Za-z0-9_]+[ \t]*:/, " ", text)
            if (!on || text !~ /^[ \t\r\n]*return STATUS_SUCCESS;/) {
                print "wait_capture_test: not found: " label " .. return STATUS_SUCCESS;" > "/dev/stderr"
                exit 1
            }
            match(text, /return STATUS_SUCCESS;/)
            print "    " label
            print "        " substr(text, RSTART, RLENGTH)
        }' "$1"
}

{
    echo 'typedef struct {'
    cut_between "$here/split.c" '^    LARGE_INTEGER WaitTimeout;' '^    ULONG64 WaitHandles'
    echo '} GUEST;'
} > "$work/guest.inc"

policy=$here/split_policy.inc
base=$here/split_base_capture.inc
desktop=$here/split_desktop.inc
{
    cut_between "$here/split.c" '^static BOOLEAN capture[(]' '^}'
    cut_between "$policy" '^static NTSTATUS policy_reach[(]' '^}'
    cut_between "$policy" '^static BOOLEAN policy_in[(]' '^}'
    cut_between "$policy" '^static BOOLEAN policy_in_opt[(]' '^}'
    cut_between "$policy" '^static BOOLEAN policy_out_opt[(]' '^}'
    cut_between "$policy" '^static BOOLEAN policy_handle[(]' '^}'
    cut_between "$policy" '^static BOOLEAN policy_handle_opt[(]' '^}'
    cut_between "$policy" '^static BOOLEAN policy_pseudo[(]' '^}'
    cut_between "$policy" '^static NTSTATUS policy_wait_many[(]' '^}'
    cut_between "$policy" '^static NTSTATUS policy_handle_out[(]' '^}'
    # The signature and the switch are the test's, and so is the one service that is
    # neither wait nor signal. The other cases are the source's.
    echo 'static NTSTATUS desktop_policy_checked(GUEST *guest, ULONG service, const ULONG64 *args, ULONG count)'
    echo '{'
    echo '    (void)count;'
    echo '    switch (service) {'
    echo '    case SERVICE_TestAlert: return STATUS_SUCCESS;'
    cut_between "$policy" '^    case SERVICE_SetEvent:' '^        return policy_handle[(]args.0.[)]'
    cut_between "$policy" '^    case SERVICE_WaitForKeyedEvent:' '^        return policy_reach[(]policy_in[(]guest'
    echo '    default: return STATUS_ACCESS_DENIED;'
    echo '    }'
    echo '}'
    cut_between "$policy" '^#define POLICY_TRACE_SERVICES' '^}'
    cut_between "$policy" '^static NTSTATUS desktop_policy[(]' '^}'

    grep '^#define BASE_OUT ' "$base"
    cut_between "$base" '^static NTSTATUS base_large[(]' '^}'
    echo 'static NTSTATUS split_base_capture(CAPTURE *cap, ULONG service, ULONG64 *a, ULONG count)'
    echo '{'
    echo '    NTSTATUS status;'
    echo '    (void)count;'
    echo '    switch (service) {'
    echo '    case SERVICE_TestAlert: return STATUS_SUCCESS;'
    cut_shared_success "$base" SERVICE_ClearEvent
    cut_between "$base" '^    case SERVICE_SetEvent:' \
        '^        return split_buffer[(]cap, &a.1., sizeof.BOOLEAN., BASE_OUT'
    cut_between "$base" '^    case SERVICE_WaitForKeyedEvent:' \
        '^        return split_buffer[(]cap, &a.1., sizeof.LARGE_INTEGER., CAP_IN.;'
    echo '    default: return STATUS_NOT_SUPPORTED;'
    echo '    }'
    echo '}'

    cut_between "$desktop" '^static ULONG split_switches[(]' '^}'
    cut_between "$desktop" '^static NTSTATUS desktop_revoke[(]' '^}'
    cut_between "$desktop" '^static NTSTATUS desktop_capture[(]' '^}'
    cut_between "$desktop" '^#define CAPTURE_TRACE_LIMIT' '^}'
    cut_between "$desktop" '^static VOID desktop_trace_transfer[(]' '^}'
    cut_between "$desktop" '^static BOOLEAN desktop_direct[(]' '^}'
    cut_between "$desktop" '^static NTSTATUS desktop_admit_signal[(]' '^}'
    cut_between "$desktop" '^static NTSTATUS desktop_admit_wait[(]' '^}'
    cut_between "$desktop" '^static NTSTATUS desktop_admit[(]' '^}'
} > "$work/production.inc"

build() {
    local output=$1
    shift
    "${CC:-gcc}" -std=gnu11 -g -Wall -Wextra -Werror -Wno-multichar -fno-strict-aliasing "$@" \
        -I"$work" -I"$here" -o "$output" "$here/wait_capture_test.c"
}
build "$work/checked" -O1 -fsanitize=address,undefined -fno-sanitize-recover=all
"$work/checked"
# Sanitizers would distort the times.
build "$work/measured" -O2
"$work/measured" measure
