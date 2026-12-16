import sys
M=[("((field * 8) * 1<bytes>)","(field * 8<bytes>)"),
("((i * 8) * 1<bytes>)","(i * 8<bytes>)"),
("((e + 4) * 1<bytes>)","(e + 4<bytes>)"),
("(e * 1<bytes>)","e"),
("        let e = 2048 + hdaRirbRpos * 8\n","        let e = 2048<bytes> + hdaRirbRpos * 8<bytes>\n"),
("((hdaCorbWpos * 4) * 1<bytes>)","(hdaCorbWpos * 4<bytes>)"),
("((i * 16 + 8) * 1<bytes>)","(i * 16<bytes> + 8<bytes>)"),
("((i * 16 + 12) * 1<bytes>)","(i * 16<bytes> + 12<bytes>)"),
("((i * 16) * 1<bytes>)","(i * 16<bytes>)"),
("((i * audPeriodBytes) * 1<bytes>)","(i * audPeriodSize)"),
("(((n % audPeriods) * audPeriodBytes) * 1<bytes>)","((n % audPeriods) * audPeriodSize)"),
("((p * audPeriodBytes) * 1<bytes>)","(p * audPeriodSize)"),
("((stIndex s * 8) * 1<bytes>)","(stIndex s * 8<bytes>)"),
("((20 + i) * 1<bytes>)","(20<bytes> + i * 1<bytes>)"),
("(stRingBytes * 1<bytes>)","stRingSize"),
("(audPeriodBytes * 1<bytes>)","audPeriodSize"),
("((i * 4 + 2) * 1<bytes>)","(i * 4<bytes> + 2<bytes>)"),
("((i * 4) * 1<bytes>)","(i * 4<bytes>)"),
("let audPeriodBytes = 4096\n","let audPeriodSize = 4096<bytes>\nlet audPeriodBytes = int audPeriodSize      // for the int APIs (bufAlloc, SD registers)\n"),
("let stRingBytes = audPeriodBytes * audPeriods\n","let stRingSize = audPeriodSize * audPeriods\nlet stRingBytes = int stRingSize\n"),
]
for f in sys.argv[1:]:
    s=open(f).read()
    for a,b in M: s=s.replace(a,b)
    open(f,'w').write(s)
    if '* 1<bytes>)' in s.replace('i * 1<bytes>)',''): print("left", f)
