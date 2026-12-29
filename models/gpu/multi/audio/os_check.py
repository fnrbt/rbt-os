#!/usr/bin/env python3
"""Host-side verdict for the audio hook in OS mode (drivers/audio/hda.fs + harness/probes/hda_test.fs).

  os_check.py SERIAL_LOG QEMU_STDERR JACK_LOG [analog|display|both]

The OS prints "[HDA] ..." lines and "@@audio-phase X" markers on the serial
console; the codec model (hw/audio/hda-realtek-alc.c) logs one line per
stream at stop, which says what really reached the speaker / headphone and
which mic was recorded.  Both sides must agree:
  play-spk   96256 clipped mixed frames intact, all to the speaker, while
             recording the mic in full duplex, with no underrun
  play-hp    the un-mixed reference to the headphone during client GC churn
             (jack plugged over QMP; unsolicited auto-mute of the speaker)
  play-xrun  the client stalled: the driver counted underruns and kept the
             DMA running, so the codec saw silence inside the stream
             (bad frames) and the stream still ran its full length
  rec-int    capture from the internal mic (0x12), checked frame by frame
             in the OS
  rec-overrun  capture with no empty bufs: the driver counted overruns
  play-hdmi  (display, both) the pattern to the display sink: the display
             driver (GPU proc) enabled audio on the output and sent the ELD;
             the iDisp codec checks the frames (hdmi_check.py rules)
Prints one "OK|FAIL ..." line per check; exit 1 on any FAIL.
"""
import re
import sys

PLAY = re.compile(r"hda-realtek-alc: playback seq (\d+) cvt (0x\w+) tag \d+ fmt (0x\w+) frames (\d+) "
                  r"pattern ok (\d+) bad (\d+) tail (\d+) lead-zero (\d+) speaker (\d+) headphone (\d+) jack (\S+)")
CAP = re.compile(r"hda-realtek-alc: capture seq \d+ cvt (0x\w+) tag \d+ fmt (0x\w+) frames (\d+) "
                 r"pattern (\d+) source (0x\w+) jack (\S+)")
PHASE = re.compile(r"@@audio-phase (\S+)")
FRAMES = 94 * 1024


HDMI = re.compile(r"hda-intel-hdmi: playback seq (\d+) cvt (0x[0-9a-f]+) tag (\d+) fmt (0x[0-9a-f]+) "
                  r"frames (\d+) pattern ok (\d+) bad (\d+) tail (\d+) lead-zero (\d+) "
                  r"sink (\d+) pin (0x[0-9a-f]+) port (-?\d+) ch (\d+) infoframe (\d+)")


def disp_checks(serial, qerr, res):
    """Display sink: audio enabled by the GPU proc, ELD at the driver, every
    pattern frame at the codec through a live route with the infoframe."""
    on = re.search(r"\[AUDIO\] (.*) audio on, transcoder (\w), (\d+) bytes ELD", serial)
    res(on is not None, "display driver enabled audio on an output" + (f" ({on.group(1)}, transcoder {on.group(2)}, ELD {on.group(3)} bytes)" if on else ""))
    port = re.search(r"\[HDA\] display port (\d+) \(pin (0x\w+)\): monitor '([^']*)' eld (\d+) bytes, (\d+) SADs, (\w+)", serial)
    res(port is not None and int(port.group(4)) >= 20 and int(port.group(5)) >= 1,
        "audio driver got the ELD by message" + (f": port {port.group(1)} pin {port.group(2)} '{port.group(3)}' {port.group(4)} bytes {port.group(5)} SADs {port.group(6)}" if port else ""))
    want = re.search(r"\[HDA\] hdmi-pattern frames (\d+)", serial)
    streams = [m for m in HDMI.finditer(qerr) if int(m.group(6)) > 0]
    res(want is not None and len(streams) == 1, f"display pattern streams at the codec: {len(streams)} (want 1)")
    if want and streams:
        m, n = streams[0], int(want.group(1))
        frames, ok, nbad, tail = int(m.group(5)), int(m.group(6)), int(m.group(7)), int(m.group(8))
        sink, pin, cport, ch, ifr = int(m.group(10)), m.group(11), int(m.group(12)), int(m.group(13)), int(m.group(14))
        res(ok == n and nbad == 0, f"play-hdmi: pattern ok {ok}/{n} bad {nbad} drain-tail {tail}")
        res(sink >= frames and port is not None and cport == int(port.group(1)) and pin == port.group(2),
            f"play-hdmi: {sink}/{frames} frames to the sink on pin {pin} port {cport}")
        res(ch == 2 and ifr == 1, f"play-hdmi: {ch} channels, audio infoframe {'sent' if ifr else 'missing'}")
    m = re.search(r"\[HDA\] play hdmi: .* underruns (\d+)", serial)
    res(m is not None and int(m.group(1)) == 0, f"play-hdmi: underruns {m.group(1) if m else '?'}")


def main():
    import os
    # the jack log exists only with the analog codec (QMP relay)
    serial, qerr, jacklog = (open(p, errors="replace").read() if os.path.exists(p) else ""
                             for p in sys.argv[1:4])
    mode = sys.argv[4] if len(sys.argv) > 4 else "analog"
    serial = serial.replace("\r", "")
    bad = 0

    def res(ok, msg):
        nonlocal bad
        print(("OK " if ok else "FAIL ") + msg)
        bad |= not ok

    hda = [l for l in serial.splitlines() if "[HDA]" in l]
    res(any(" display 0x8086" in l for l in hda), "OS found the display codec (HDMI pins)")
    res(any("driver running, irq msi" in l for l in hda), "controller-owner proc runs on MSI")
    res(any("TEST PASS" in l for l in hda), "OS test client: TEST PASS")
    for l in hda:
        if "FAIL" in l:
            res(False, l.strip())
    # buf capabilities: both audio procs hand bufs over explicitly
    # (ringSendBuf / bufTake, bufCapStrict); any [BUFCAP] line of theirs
    # (implicit transfer or STRICT denial) is a protocol bug
    pids = set(re.findall(r"\[HDA\] (?:driver|test) pid=(\d+)", serial))
    cap = [l for l in serial.splitlines()
           if "[BUFCAP]" in l and re.search(r" pid=(\d+)", l) and re.search(r" pid=(\d+)", l).group(1) in pids]
    res(len(pids) == 2 and not cap,
        f"buf capabilities: driver + client pids {sorted(pids)}, {len(cap)} [BUFCAP] line(s) of theirs"
        + (": " + cap[0].strip() if cap else ""))
    if mode in ("display", "both"):
        disp_checks(serial, qerr, res)
    if mode == "display":
        return 1 if bad else 0
    res(any("analog 0x10ec0256" in l for l in hda), "OS found the ALC256 (analog codec)")
    m = re.search(r"\[HDA\] duplex capture checked=(\d+) bad=0 periods=48 returned=8/8", serial)
    res(m is not None and int(m.group(1)) >= 47 * 1024,
        f"duplex: {m.group(1) if m else 0} mic frames matched and both playback queues returned their periods")

    m = re.search(r"\[HDA\] play xrun: .* underruns (\d+)", serial)
    xruns = int(m.group(1)) if m else 0
    res(xruns > 0, f"driver counted {xruns} underrun period(s) while the client stalled")
    m = re.search(r"\[HDA\] record overrun: overruns (\d+)", serial)
    res(m is not None and int(m.group(1)) > 0, f"driver counted capture overruns ({m.group(1) if m else 0})")
    for l in hda:
        if l.startswith("[HDA] gc ") or l.startswith("[HDA] play "):
            print("INFO " + l)
    phases = [m.group(1) for m in PHASE.finditer(serial)]
    plays = [p[5:] for p in phases if p.startswith("play-") and p != "play-hdmi"]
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
            if ph == "xrun":
                # 20 periods intact, then the gap: everything after it is
                # shifted (bad/tail); the DMA ran on through the silence
                need = (40 + xruns) * 1024
                res(xruns > 0 and okf == 20 * 1024 and badf + tail > 0 and fr >= need - 1024,
                    f"play-xrun: cvt {cvt}: {fr} frames (want >= {need - 1024}: 40 periods + "
                    f"{xruns} underrun periods of silence), {okf} before the gap")
            else:
                res(okf == FRAMES and badf == 0,
                    f"play-{ph}: cvt {cvt} fmt {fmt}: pattern ok {okf}/{FRAMES} bad {badf} drain-tail {tail}")
            got["speaker"] += int(spk)
            got["headphone"] += int(hp)
        want, zero = ("headphone", "speaker") if ph == "hp" else ("speaker", "headphone")
        res(got[want] >= 0.9 * frames and got[zero] == 0,
            f"play-{ph}: routed to {want} ({got[want]}), {zero} {got[zero]} (jack {cvts[0][-1]})")
    res(len(clines) == len(recs), f"capture streams {len(clines)} for {len(recs)} rec phases")
    for ph, g in zip(recs, clines):
        cvt, fmt, frames, pat, src, jk = g
        res(src == "0x12" and int(pat) == int(frames),
            f"rec-{ph}: cvt {cvt} source {src} (want 0x12), {pat}/{frames} pattern frames")
    jl = [l for l in jacklog.splitlines() if l.strip()]
    res(len(jl) == 2 and all(l.endswith("-> ok") for l in jl), f"jack relay: {len(jl)} qom-set, all ok")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
