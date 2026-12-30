#!/usr/bin/env bash
# Checks the accelerated lane rules, using the declarations extracted from
# user/win/gpu_worker_host.fs and user/render.fs. Needs no GPU.
set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
host=$root/user/win/gpu_worker_host.fs
render=$root/user/render.fs
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

# Print one top-level declaration and its indented body. Fail unless the file has
# exactly one with this name.
extract() {
    awk -v name="$2" '
        $0 ~ ("^(let (private )?|type )" name " ") { found++; on = 1; print; next }
        on && /^[ \t]+[^ \t]/ { print; next }
        { on = 0 }
        END {
            if (found != 1) {
                printf "%s: expected one declaration of %s, found %d\n", FILENAME, name, found > "/dev/stderr"
                exit 1
            }
        }' "$1"
}

{
    # Render.Port only stores its endpoints here, and in the OS they are integers too.
    echo 'type SendEndpoint = int64'
    echo 'type RecvEndpoint = int64'
    echo
    echo 'module Render ='
    for name in failed readback image completed pending maxReadbackExtent \
                readyWord0 readyWord1 readyWord2 readyWord3 profileMarker validProfileWord \
                ordinaryProfile strictPending refusedProfile announcedProfile \
                maxOutstanding free Port portFrom create createInstalled createAccelerated \
                acceleratedReady acceleratedProfile; do
        extract "$render" "$name" | sed 's/^/    /'
    done
    echo
    for name in maxReadback virglBackend maxChallengeSpawn startupChallenge echoesChallenge \
                acceleratedStartupFault replyShaped answersSerial acceleratedCompletionFault \
                acceleratedReadbackExtent putWord startupMessage; do
        extract "$host" "$name"
        echo
    done
    cat <<'EOF'
let minInt, maxInt = System.Int32.MinValue, System.Int32.MaxValue

// Every combination outside the accepted list must be refused.
let check name accepted actual =
    let expected, actual = Set.ofList accepted, Set.ofList actual
    if actual <> expected then
        failwithf "%s: wrongly accepted %A, wrongly refused %A" name
            (Set.toList (actual - expected)) (Set.toList (expected - actual))
    printfn "ok %s" name

let kinds =
    [ minInt; Render.pending; Render.failed; Render.readback; Render.image; Render.completed
      Render.completed + 1; maxInt ]
// Includes no backend (0), software (1) and an unknown one.
let backends = [ minInt; -1; 0; 1; virglBackend; virglBackend + 1; maxInt ]
let values = [ minInt; -1; 0; 1; maxReadback; maxReadback + 1; maxInt ]

// The announced values, written out here so that a change of the marker is noticed.
let marked = [ 0x56504700; 0x56504701; 0x56504702; 0x56504703 ]
// Every given word with any one bit changed, including the sign bit.
let corrupted given =
    [ for word in given do
        for bit in 0 .. 31 do
          yield word ^^^ (1 <<< bit) ]
// Legacy and unmarked values, the neighbours of the marked range, and corrupted ones.
let words =
    values @ marked @ [ 2; 3; 0x564F47FF; 0x565046FF; 0x56504704; 0x565047FF ] @ corrupted marked

let acceptedBy values fault =
    [ for kind in kinds do
        for backend in backends do
          for value in values do
            for sidecar in [ false; true ] do
              for virgl in [ false; true ] do
                if fault kind backend value sidecar virgl = "" then
                    yield (kind, backend, value, sidecar, virgl) ]

// ---- startup control ----

// The wire values are written out. A serial that does not fit yields no challenge.
let spawns =
    [ minInt; -1; 0; 1; 2; 0x1ffffffe; 0x1fffffff; 0x20000000; 0x20000001; 0x3fffffff
      0x40000001; maxInt ]
check "startup challenge"
    [ (1, 0x80000004); (2, 0x80000008); (0x1ffffffe, 0xfffffff8); (0x1fffffff, 0xfffffffc) ]
    [ for spawn in spawns do
        let challenge = startupChallenge spawn
        if challenge <> 0 then yield (spawn, challenge) ]

check "startup message"
    [ [ 0uy; 0uy; 0uy; 0uy; 0x04uy; 0uy; 0uy; 0x80uy ]
      [ 0uy; 0uy; 0uy; 0uy; 0xfcuy; 0xffuy; 0xffuy; 0xffuy ] ]
    [ for spawn in [ 1; 0x1fffffff ] do yield List.ofArray (startupMessage (startupChallenge spawn)) ]

let withMasks challenge = [ for mask in 0 .. 3 do yield challenge + mask ]

// The first word of the answer: replayed serials, stale and future challenges, this
// challenge with any one bit changed, and the legacy profile words. Render.failed is a
// well-formed answer to a batch, but never a successful startup. The value must be 0,
// so the legacy answer, which had the profile word there, is refused too.
for spawn in [ 1; 2; 0x12345678; 0x1fffffff ] do
    let challenge = startupChallenge spawn
    let own = withMasks challenge
    let others =
        [ for other in [ spawn - 1; spawn + 1; 1; 0x1fffffff ] do
            if other <> spawn then yield! withMasks (startupChallenge other) ]
    let echoes =
        own @ others @ corrupted own @ marked @ values @ [ 2; 3; spawn; spawn <<< 2 ]
    check (sprintf "startup of spawn %d" spawn)
        [ for echo in own do yield (echo, (Render.completed, virglBackend, 0, false, true)) ]
        [ for echo in List.distinct echoes do
            for answer in acceptedBy (values @ marked) (acceleratedStartupFault challenge echo) do
              yield (echo, answer) ]

// A host without a challenge accepts nothing, whatever the worker answers.
check "startup without a challenge" []
    [ for echo in words @ withMasks 0 @ withMasks minInt do
        for answer in acceptedBy values (acceleratedStartupFault 0 echo) do
          yield (echo, answer) ]

// ---- replies ----

// Other lanes, the control flags and a corrupted tag, against wrong lengths.
check "reply shape" [ (1u, 16) ]
    [ for tag in [ 0u; 1u; 2u; 8u; 0x201u; 0x801u; 0x80000001u; 0xffffffffu ] do
        for length in [ 0; 4; 8; 12; 15; 16; 17; 20; 32 ] do
          if replyShaped 1u tag length then yield (tag, length) ]

// The answer to a request or close repeats its serial. A challenge is never a serial,
// even if a corrupt lane were to expect one.
let challenges = List.collect (fun spawn -> withMasks (startupChallenge spawn)) [ 1; 2; 0x1fffffff ]
let serials = [ minInt; -1; 0; 1; 2; 3; 5; maxInt ] @ challenges
check "reply serial" [ (0, 0); (1, 1); (2, 2); (3, 3); (5, 5); (maxInt, maxInt) ]
    [ for serial in serials do
        for word in serials do
          if answersSerial serial word then yield (serial, word) ]

// ---- announcement and port ----

check "profile word" marked (List.filter Render.validProfileWord words)

// Every lane state, including strict lanes that are already ready, against every
// combination of right and wrong words. Yields the state that follows.
let states = [ Render.ordinaryProfile; Render.strictPending; Render.refusedProfile ] @ marked
let around word = [ word; word ^^^ 1; 0; -1; minInt; maxInt ]
let w0, w1, w2 = Render.readyWord0, Render.readyWord1, Render.readyWord2
check "announcement"
    ((Render.ordinaryProfile, w0, w1, w2, Render.readyWord3, Render.ordinaryProfile) ::
     [ for word in marked do yield (Render.strictPending, w0, w1, w2, word, word) ])
    [ for state in states do
        for a in around w0 do
          for b in around w1 do
            for c in around w2 do
              for d in words @ challenges do
                let next = Render.announcedProfile state a b c d
                if next <> Render.refusedProfile then yield (state, a, b, c, d, next) ]

// An ordinary lane, and announced lanes that are still pending.
check "new ports" []
    [ for name, port in
          [ "ordinary", Render.create 0L 0L
            "installed", Render.createInstalled 0L 0L
            "strict", Render.createAccelerated 0L 0L ] do
        if Render.acceleratedReady port || Render.acceleratedProfile port <> 0 then yield name ]

// Only a lane that is strict, ready and open is accelerated or shows a profile. One
// with a zero profile is still ready.
check "accelerated ports"
    [ (true, false, 0x56504700, true, 0); (true, false, 0x56504701, true, 1)
      (true, false, 0x56504702, true, 2); (true, false, 0x56504703, true, 3) ]
    [ for isReady in [ false; true ] do
        for isClosed in [ false; true ] do
          for state in states @ words do
            let port = Render.createAccelerated 0L 0L
            port.Ready <- isReady
            port.Closed <- isClosed
            port.Profile <- state
            let accelerated, flags = Render.acceleratedReady port, Render.acceleratedProfile port
            if accelerated || flags <> 0 then yield (isReady, isClosed, state, accelerated, flags) ]

// ---- completions ----

// A profile word is no value for a request or readback. As an image's value it is
// only a number, and so an ordinary ticket.
check "completion with a profile word"
    [ for word in marked do yield (Render.image, virglBackend, word, false, true) ]
    (acceptedBy marked acceleratedCompletionFault)

// A startup challenge is not even a ticket.
check "completion with a challenge" [] (acceptedBy challenges acceleratedCompletionFault)

check "completion"
    [ (Render.completed, virglBackend, 0, false, true)
      (Render.failed, virglBackend, 0, false, true)
      (Render.readback, virglBackend, 1, true, true)
      (Render.readback, virglBackend, maxReadback, true, true)
      // An image value is a ticket, so the readback limit does not apply.
      (Render.image, virglBackend, 1, false, true)
      (Render.image, virglBackend, maxReadback, false, true)
      (Render.image, virglBackend, maxReadback + 1, false, true)
      (Render.image, virglBackend, maxInt, false, true) ]
    (acceptedBy values acceleratedCompletionFault)

let extents = [ minInt; -1; 0; 1; Render.maxReadbackExtent; Render.maxReadbackExtent + 1; maxInt ]
check "readback extent" [ (0, 0) ]
    [ for width in extents do
        for height in extents do
          if acceleratedReadbackExtent width height then yield (width, height) ]
EOF
} > "$tmp/accelerated.fsx"

dotnet fsi --nologo --exec "$tmp/accelerated.fsx"
echo "PASS: accelerated lane rules"
