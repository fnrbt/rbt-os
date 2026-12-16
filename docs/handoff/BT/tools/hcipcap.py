#!/usr/bin/env python3
"""Dump HCI traffic from a usbmon (linktype 220) pcap of a btusb device.
usage: hcipcap.py file.pcap [--from SECONDS] [--grep HEX-OPCODE-OR-EVENT]"""
import struct, sys
EV = {0x01:'InqComplete',0x02:'InqResult',0x03:'ConnComplete',0x04:'ConnRequest',0x05:'DisconnComplete',
      0x06:'AuthComplete',0x07:'RemoteName',0x08:'EncChange',0x0b:'RemoteFeatures',0x0c:'RemoteVersion',
      0x0e:'CmdComplete',0x0f:'CmdStatus',0x13:'NumCompleted',0x16:'PinCodeReq',0x17:'LinkKeyReq',
      0x18:'LinkKeyNotify',0x22:'InqResultRssi',0x23:'RemoteExtFeatures',0x2f:'ExtInqResult',0x31:'IoCapReq',
      0x32:'IoCapResp',0x33:'UserConfirmReq',0x36:'SspComplete',0x3d:'RemoteHostFeatures',0x3e:'LE',0xff:'Vendor'}
def main():
    a = sys.argv[1:]; path = a[0]
    t0 = None; frm = float(a[a.index('--from')+1]) if '--from' in a else 0.0
    d = open(path, 'rb').read(); off = 24
    while off + 16 <= len(d):
        ts, tu, incl, orig = struct.unpack_from('<IIII', d, off); off += 16
        pkt = d[off:off+incl]; off += incl
        if len(pkt) < 64: continue
        typ = chr(pkt[8]); xt = pkt[9]; ep = pkt[10]; status = struct.unpack_from('<i', pkt, 28)[0]
        setup = pkt[40:48]; data = pkt[64:]
        t = ts + tu/1e6
        if t0 is None: t0 = t
        rt = t - t0
        if rt < frm: continue
        if xt == 2 and typ == 'S' and setup[0] == 0x20 and len(data) >= 3:
            op = data[0] | data[1] << 8
            print(f'{rt:10.6f} CMD  {op:04x} {data[3:].hex()}')
        elif xt == 1 and typ == 'C' and ep & 0x80 and len(data) >= 2 and status == 0:
            e = data[0]; p = data[2:]
            extra = ''
            if e == 0x0e and len(p) >= 4: extra = f' op={p[1]|p[2]<<8:04x} st={p[3]:02x}'
            if e == 0x0f and len(p) >= 4: extra = f' st={p[0]:02x} op={p[2]|p[3]<<8:04x}'
            if e == 0x3e and p: extra = f' sub={p[0]:02x}'
            print(f'{rt:10.6f} EVT  {e:02x} {EV.get(e,"?")}{extra} {p.hex()[:120]}')
        elif xt == 3 and len(data) > 0 and ((typ == 'S' and not ep & 0x80) or (typ == 'C' and ep & 0x80 and status == 0)):
            print(f'{rt:10.6f} ACL{"<" if ep & 0x80 else ">"} {data.hex()[:120]}')
main()
