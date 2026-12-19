"""Check actual stereo samples, not merely presence of an ALSA device or WAV."""
import struct
import sys

FRAMES = 32768
LIMIT = 48000 * 10 * 4
with open(sys.argv[1], "rb") as recording:
    header = recording.read(44)
    samples = recording.read(LIMIT + 1)
# QEMU's WAV backend writes this fixed PCM header. Some QEMU versions leave
# both size fields at the initial zero when the VM powers off. Independently
# bound and verify the actual payload, including the final patterned frame.
if len(header) != 44 or header[:4] != b"RIFF" or header[8:16] != b"WAVEfmt " or header[36:40] != b"data":
    raise SystemExit("not a QEMU PCM WAV")
if struct.unpack_from("<IHHIIHH", header, 16) != (16, 1, 2, 48000, 192000, 4, 16):
    raise SystemExit("expected 48 kHz stereo S16_LE")
if not FRAMES * 4 <= len(samples) <= LIMIT or len(samples) % 4:
    raise SystemExit(f"unexpected WAV length: {len(samples)} bytes")
sizes = (struct.unpack_from("<I", header, 4)[0], struct.unpack_from("<I", header, 40)[0])
if sizes not in ((0, 0), (len(samples) + 36, len(samples))):
    raise SystemExit(f"inconsistent RIFF/data lengths: {sizes}")

pattern = bytearray()
for n in range(FRAMES):
    left = (n * 3091 + 0x1234) & 0x7fff
    pattern += struct.pack("<HH", left, left ^ 0xa55a)
first = samples.find(pattern)
if first < 0 or first % 4:
    raise SystemExit("no complete sample-exact 32768-frame playback")
if any(samples[:first]) or any(samples[first + len(pattern):]):
    raise SystemExit("non-silent audio outside the granted playback")
print(f"HVSOUND-WAV-OK {FRAMES} stereo frames, stream starts at frame {first // 4}")
