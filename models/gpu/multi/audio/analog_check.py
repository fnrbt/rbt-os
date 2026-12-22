#!/usr/bin/env python3
"""Host-side verdict for the audio hook's analog part (ALC256, darp8).

  analog_check.py GUEST_LOG QEMU_STDERR DMESG JACK_LOG

The codec (hw/audio/hda-realtek-alc.c) logs one line per stream at stop:
  hda-realtek-alc: playback seq N cvt 0x02 tag 1 fmt 0x0011 frames F pattern ok K
      bad B tail T lead-zero Z speaker S headphone H jack J
  hda-realtek-alc: capture seq N cvt 0x08 tag 1 fmt 0x0011 frames F pattern P
      source 0xNN jack J
Playback lines with the same seq are one stream (every converter bound to
its tag: Linux drives the speaker and headphone DACs from one stream).
Streams are matched, in order, to the guest's "@@audio-phase play-*/rec-*"
markers.  "bad" counts mismatches followed by good data; "tail" counts
mismatches after the last good frame (the drain tail: the DMA reads past the
application's last write, as real hardware does).  Every one of the PLAY_FRAMES
frames the guest wrote must arrive intact.  Prints one "OK|FAIL ..." line per check; exit 1 on any FAIL.
"""
import re
import sys

PLAY = re.compile(r"hda-realtek-alc: playback seq (\d+) cvt (0x\w+) tag \d+ fmt (0x\w+) frames (\d+) "
                  r"pattern ok (\d+) bad (\d+) tail (\d+) lead-zero (\d+) speaker (\d+) headphone (\d+) jack (\S+)")
CAP = re.compile(r"hda-realtek-alc: capture seq \d+ cvt (0x\w+) tag \d+ fmt (0x\w+) frames (\d+) "
                 r"pattern (\d+) source (0x\w+) jack (\S+)")
PHASE = re.compile(r"^@@audio-phase (\S+)")

WANT_PLAY = {          # phase -> (route that must get >= 90% of the frames, route that must get 0)
    "spk": ("speaker", "headphone"),
    "hp": ("headphone", "speaker"),
    "spk2": ("speaker", "headphone"),
}
PLAY_FRAMES = 96000   # analog.sh: pcmpat gen 96000
WANT_SRC = {"int": "0x12", "hs-ctia": "0x19", "hs-omtp": "0x19"}


def main():
    guest, qerr, dmesg, jacklog = (open(p, errors="replace").read() for p in sys.argv[1:5])
    bad = 0

    def res(ok, msg):
        nonlocal bad
        print(("OK " if ok else "FAIL ") + msg)
        bad |= not ok

    res(re.search(r"ALC256: picked fixup .*for PCI SSID 1558:7716", dmesg) is not None,
        "Linux picked the darp8 quirk (PCI SSID 1558:7716)")
    phases = [m.group(1) for l in guest.splitlines() if (m := PHASE.match(l.strip()))]
    plays = [p[5:] for p in phases if p.startswith("play-")]
    recs = [p[4:] for p in phases if p.startswith("rec-")]
    streams = {}
    for m in PLAY.finditer(qerr):
        streams.setdefault(int(m.group(1)), []).append(m.groups()[1:])
    plines = [streams[k] for k in sorted(streams)]
    clines = [m.groups() for m in CAP.finditer(qerr)]
    res(len(plines) == len(plays), f"playback streams {len(plines)} for {len(plays)} play phases")
    for ph, cvts in zip(plays, plines):
        got = {"speaker": 0, "headphone": 0}
        frames = 0
        for cvt, fmt, fr, okf, badf, tail, lz, spk, hp, jk in cvts:
            fr, okf, badf, tail = int(fr), int(okf), int(badf), int(tail)
            frames = max(frames, fr)
            res(okf == PLAY_FRAMES and badf == 0 and tail < 48000,
                f"play-{ph}: cvt {cvt} fmt {fmt}: {fr} frames, pattern ok {okf}/{PLAY_FRAMES} "
                f"bad {badf} drain-tail {tail}")
            got["speaker"] += int(spk)
            got["headphone"] += int(hp)
        want, zero = WANT_PLAY.get(ph, ("speaker", "headphone"))
        res(got[want] >= 0.9 * frames and got[zero] == 0,
            f"play-{ph}: {len(cvts)} converter(s); routed to {want} ({got[want]}), "
            f"{zero} {got[zero]} (jack {cvts[0][-1]})")
    res(len(clines) == len(recs), f"capture streams {len(clines)} for {len(recs)} rec phases")
    for ph, g in zip(recs, clines):
        cvt, fmt, frames, pat, src, jk = g
        want = WANT_SRC.get(ph)
        res(src == want and int(pat) == int(frames) and int(frames) >= 90000,
            f"rec-{ph}: cvt {cvt} source {src} (want {want}), {pat}/{frames} pattern frames (jack {jk})")
    wakes = re.findall(r"intel-hda: codec 0 wake while link in reset: .* pme_status (\d)", qerr)
    res(len(wakes) >= 1 and all(w == "1" for w in wakes),
        f"plug while runtime-suspended: codec 0 woke the controller ({len(wakes)} wake(s), PME)")
    jl = [l for l in jacklog.splitlines() if l.strip()]
    res(bool(jl) and all(l.endswith("-> ok") for l in jl), f"jack relay: {len(jl)} qom-set, all ok")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
