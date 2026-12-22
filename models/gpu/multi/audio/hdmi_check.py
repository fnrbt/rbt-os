#!/usr/bin/env python3
"""HDMI/DP playback verdict from the iDisp codec model (hda-intel-hdmi).

usage: hdmi_check.py GUEST_LOG QEMU_STDERR

The guest (Linux, or the fsc OS client) plays the pcmpat pattern to a
connected monitor and logs how many frames it sent:
    "MULTI-AUDIO INFO hdmi-pattern dev D frames N"   (Linux guest)
    "[HDA] hdmi-pattern frames N"                    (fsc OS)
At stream stop the codec logs
    "hda-intel-hdmi: playback seq S cvt 0xNN tag T fmt F frames A pattern ok K
     bad B tail T lead-zero Z sink X pin 0xNN port P ch C infoframe I"
Pass: one stream with K == N, B == 0, every pattern frame went to a sink
(X >= A: the route was live: converter DIGEN, pin out enabled and selecting
the converter, port audio-enabled by the display engine), the drain tail is
under 1 s, 2 channels, and the audio infoframe was being transmitted.
"""
import re
import sys

LINE = re.compile(r"hda-intel-hdmi: playback seq (\d+) cvt (0x[0-9a-f]+) tag (\d+) fmt (0x[0-9a-f]+) "
                  r"frames (\d+) pattern ok (\d+) bad (\d+) tail (\d+) lead-zero (\d+) "
                  r"sink (\d+) pin (0x[0-9a-f]+) port (-?\d+) ch (\d+) infoframe (\d+)")
WANT = re.compile(r"(?:MULTI-AUDIO INFO hdmi-pattern dev \d+|\[HDA\] hdmi-pattern) frames (\d+)")


def main():
    guest = open(sys.argv[1], errors="replace").read()
    codec = open(sys.argv[2], errors="replace").read()
    want = [int(m.group(1)) for m in WANT.finditer(guest)]
    streams = [m for m in LINE.finditer(codec) if int(m.group(6)) > 0]
    bad = 0

    def say(ok, msg):
        nonlocal bad
        print(("OK " if ok else "FAIL ") + msg)
        if not ok:
            bad = 1

    say(len(want) >= 1, f"guest played the pattern {len(want)} time(s)")
    say(len(streams) == len(want), f"codec saw {len(streams)} pattern stream(s), guest played {len(want)}")
    for n, m in zip(want, streams):
        frames, ok, nbad, tail = int(m.group(5)), int(m.group(6)), int(m.group(7)), int(m.group(8))
        sink, pin, port, ch, ifr = int(m.group(10)), m.group(11), int(m.group(12)), int(m.group(13)), int(m.group(14))
        tag = f"seq {m.group(1)} cvt {m.group(2)} pin {pin} port {port}"
        say(ok == n, f"{tag}: pattern ok {ok} of {n} sent")
        say(nbad == 0, f"{tag}: bad {nbad}")
        say(tail < 48000, f"{tag}: drain tail {tail} frames")
        say(sink >= frames and port >= 0, f"{tag}: to sink {sink} of {frames}")
        say(ch == 2, f"{tag}: converter channels {ch}")
        say(ifr == 1, f"{tag}: audio infoframe {'sent' if ifr else 'not sent'}")
    return bad


if __name__ == "__main__":
    sys.exit(main())
