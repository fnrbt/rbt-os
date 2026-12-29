#!/usr/bin/env python3
"""Linux verdict for the fakehid ACPI Embedded Controller.

Inputs: the guest log ([ecmon] lines from guest.sh / ecmon), the guest dmesg,
the model log (models/hid/Core/Ec.fs lines).  Every platform event the model
raised must be seen by Linux the way a laptop's would be:

  lid close/open     Lid Switch  EV_SW SW_LID 1/0
  ac off/on          netlink ac_adapter ACPI0003:00 80 <state>, power_supply
                     ADP1 online=0/1, BAT0 status Discharging / not Discharging;
                     _Q11 also notifies a present BAT0: netlink battery 80 1
  battery N          netlink battery PNP0C0A:00 80 1, BAT0 capacity=N
  battery remove     netlink battery 81 0, BAT0 present=0 (insert: 81 1, present=1)
  rate MW            netlink battery 80 1, BAT0 power_now=MW*1000
  key brightup/down  Video Bus   EV_KEY KEY_BRIGHTNESSUP/DOWN press+release
  key volup/voldown/mute  Intel HID events (INT33D5, intel-hid: Notify 0xC0
                     + HDEM) EV_KEY KEY_VOLUMEUP/DOWN/MUTE press+release
  key power          Power Button (PNP0C0C) EV_KEY KEY_POWER press+release,
                     netlink button/power PNP0C0C:00 80
plus: EC probed on 0x66/0x62 with the right GPE, interrupt (GPE) mode used,
every query the EC delivered ran its _Qxx (ec.c "Query(0xNN) started"),
EC RAM read by the OS (ec_sys) equals the model's, clean dmesg, model clean.

The last power_supply snapshot after each ac / battery / rate event's netlink
messages, before the next event's, must equal the model state; --json lists them
as power_samples [{cmd, model, power}] for ec_power_verdict.py.
"""
import argparse
import json
import re
import sys

KEY_POWER, KEY_BRIGHTNESSDOWN, KEY_BRIGHTNESSUP = 116, 224, 225
KEY_MUTE, KEY_VOLUMEDOWN, KEY_VOLUMEUP = 113, 114, 115
EV_KEY, EV_SW, SW_LID = 1, 5, 0


def read(path):
    try:
        with open(path, errors='replace') as f:
            return f.read()
    except OSError:
        return ''


def parse_ps(line):
    """'PS t=.. | ADP1 type=Mains online=1 | BAT0 ...' -> {name: {k: v}}"""
    out = {}
    for part in line.split('|')[1:]:
        f = part.split()
        if not f:
            continue
        kvs = out[f[0]] = {}
        key = None
        for w in f[1:]:
            if '=' in w:
                key, value = w.split('=', 1)
                kvs[key] = value
            elif key:
                kvs[key] += ' ' + w  # status=Not charging
    return out


def supply(ps, kind):
    for name, kv in ps.items():
        if kv.get('type') == kind:
            return kv
    return None


def model_events(mlog):
    events = []
    for l in mlog.splitlines():
        m = re.search(r"ec: event n=(\d+) t_ns=(\d+) cmd='([^']*)' q=(\S+) (.*)", l)
        if m:
            state = dict(kv.split('=', 1) for kv in m.group(5).split() if '=' in kv)
            events.append({'cmd': m.group(3), 'q': m.group(4), 'state': state})
    return events


def power_state(ac, bat):
    """The compared fields of a Mains and a Battery supply (None: unregistered)."""
    out = {'online': (ac or {}).get('online'), 'present': bat.get('present') if bat is not None else '0'}
    if out['present'] != '0':
        for k in ('capacity', 'capacity_level', 'status', 'energy_now', 'power_now', 'voltage_now'):
            out[k] = bat.get(k)
    return out


def model_power(st):
    """power_state a model state must produce (capacity_level is Linux's own)."""
    out = {'online': st['ac'], 'present': st['bat']}
    if st['bat'] == '0':
        return out
    bst = int(st['state'], 0)  # _BST: bit 0 discharging, bit 1 charging
    if bst & 1:
        status = 'Not charging' if st['ac'] == '1' else 'Discharging'
    elif bst & 2:
        status = 'Charging' if st['rate'] != '0' else 'Not charging'
    else:
        status = 'Full' if st['remaining'] == st['full'] else 'Not charging'
    out.update(capacity=st['pct'], status=status, energy_now=str(int(st['remaining']) * 1000),
               power_now=str(int(st['rate']) * 1000), voltage_now=str(int(st['voltage']) * 1000))
    return out


def laptop_checks(a, glines, mlog, events, check):
    """EC + fake ADL-P GPU.  The model log is QEMU's stderr: EC and GPU lines
    in one ordered stream, so each panel/PWM change is tied to an EC event."""
    bls = [l for l in glines if l.startswith('backlight ')]
    native = any(l.split()[1] == 'intel_backlight' for l in bls)
    check('backlight', native, 'backlight devices: %s' % (', '.join(l.split()[1] for l in bls) or 'none'))
    # stream: ('ev', cmd) | ('gpu', line)
    stream = []
    for l in mlog.splitlines():
        m = re.search(r"ec: event n=\d+ t_ns=\d+ cmd='([^']*)'", l)
        if m:
            stream.append(('ev', m.group(1)))
        elif '[vfio-fakegpu]' in l:
            stream.append(('gpu', l))
    lidacts = [l for l in glines if l.startswith('LIDACT ')]
    bl = [l for l in glines if l.startswith('BL ')]
    # lid
    bad = []
    nlid = 0
    for i, (k, c) in enumerate(stream):
        if k != 'ev' or c not in ('lid close', 'lid open'):
            continue
        nlid += 1
        nxt = next((j for j in range(i + 1, len(stream)) if stream[j][0] == 'ev'), len(stream))
        later = [g for kk, g in stream[i + 1:] if kk == 'gpu']
        window = [g for kk, g in stream[i + 1:nxt] if kk == 'gpu']
        if c == 'lid close':
            if not any(re.search(r'i915 pps\d power-down', g) for g in window):
                bad.append('lid close: no panel power-down before the next event')
            elif not any('panel off' in g for g in later):
                bad.append('lid close: power-down never completed (no "panel off")')
        else:
            if not any(re.search(r'i915 pps\d power-up', g) for g in window):
                bad.append('lid open: no panel power-up before the next event')
            elif not any('panel on' in g for g in later):
                bad.append('lid open: power-up never completed (no "panel on")')
    rcbad = [l for l in lidacts if ' rc=0' not in l]
    check('lid-panel', nlid and not bad and not rcbad and len(lidacts) == nlid,
          ('%d lid events: eDP DPMS from the session -> i915 panel power sequence in the model' % nlid)
          if not (bad or rcbad) and len(lidacts) == nlid else
          '; '.join(bad + [r[:80] for r in rcbad] + ([] if len(lidacts) == nlid else ['%d LIDACT for %d lid events' % (len(lidacts), nlid)])))
    # brightness: the i-th key event -> the i-th BL line -> a PWM duty of that % before the next event
    bad = []
    keys = [i for i, (k, c) in enumerate(stream) if k == 'ev' and c in ('key brightup', 'key brightdown')]
    if len(bl) != len(keys):
        bad.append('%d brightness keys, %d session backlight writes' % (len(keys), len(bl)))
    duties = []
    for n, i in enumerate(keys[:len(bl)]):
        m = re.search(r'pct=([\d.]+) rc=(-?\d+)', bl[n])
        if not m or m.group(2) != '0':
            bad.append('write failed: ' + bl[n][:80])
            continue
        pct = float(m.group(1))
        nxt = next((j for j in range(i + 1, len(stream)) if stream[j][0] == 'ev'), len(stream))
        ds = [100.0 * int(x) / int(y) for kk, g in stream[i + 1:nxt] if kk == 'gpu'
              for x, y in re.findall(r'i915 backlight controller=\d+ pwm=on(?: active-low)? duty=(\d+)/(\d+)', g) if int(y)]
        duties += ds
        if not any(abs(d - pct) <= 1.0 for d in ds):
            bad.append('%s -> %.1f%%: model PWM duty %s' % (stream[i][1], pct, ' '.join('%.1f%%' % d for d in ds) or 'unchanged'))
    check('brightness', keys and not bad,
          '%d keys -> intel_backlight -> PWM duty %s' % (len(keys), ' '.join('%.1f%%' % d for d in duties))
          if not bad else '; '.join(bad))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--serial', required=True, help='guest log with [ecmon] lines')
    ap.add_argument('--dmesg', required=True)
    ap.add_argument('--model-log', required=True)
    ap.add_argument('--gpe', type=int, required=True)
    ap.add_argument('--video-node', default='S70', help='QEMU node name of the display function')
    ap.add_argument('--laptop', action='store_true',
                    help='EC + fake ADL-P GPU: video bus on the iGPU, lid -> eDP DPMS, keys -> intel_backlight PWM')
    ap.add_argument('--json')
    a = ap.parse_args()

    glines = [l.split('[ecmon] ', 1)[1].strip() for l in read(a.serial).splitlines() if '[ecmon] ' in l]
    dmesg = read(a.dmesg)
    mlog = read(a.model_log)
    # judge the last model instance in the log
    starts = [m.start() for m in re.finditer(r'ec: model up', mlog)]
    if starts:
        mlog = mlog[starts[-1]:]
    results = []

    def check(name, ok, detail):
        results.append((name, bool(ok), detail))

    # ---- probe
    gpe_hex = '0x%x' % a.gpe
    m_ports = re.search(r'EC_CMD/EC_SC=0x66, EC_DATA=0x62', dmesg)
    m_gpe = re.search(r'ACPI: EC: GPE=(0x[0-9a-f]+)', dmesg)
    unblocked = 'ACPI: EC: interrupt unblocked' in dmesg and 'ACPI: EC: event unblocked' in dmesg
    check('probe', m_ports and m_gpe and m_gpe.group(1) == gpe_hex and unblocked,
          'EC_CMD/EC_SC=0x66 EC_DATA=0x62 GPE=%s' % (m_gpe.group(1) if m_gpe else 'none') +
          ('' if not m_gpe or m_gpe.group(1) == gpe_hex else ' (want %s)' % gpe_hex) +
          (', interrupt+event unblocked' if unblocked else ', EC never left polling mode'))

    # ---- ACPI devices bound
    acpi = {}
    for l in glines:
        m = re.match(r'acpi (\S+) hid=(\S+) path=(\S+) status=(\S*) driver=(\S*)', l)
        if m:
            acpi.setdefault(m.group(2), []).append((m.group(1), m.group(3), m.group(4), m.group(5)))
    want = {'PNP0C09': ('acpi-ec',), 'PNP0C0D': ('acpi-button', 'button'), 'PNP0C0C': ('acpi-button', 'button'),
            'ACPI0003': ('ac',), 'PNP0C0A': ('acpi-battery', 'battery'), 'LNXVIDEO': None,
            'INT33D5': ('intel-hid',)}
    bad = []
    for hid, drv in want.items():
        devs = acpi.get(hid, [])
        if not devs:
            bad.append('%s missing' % hid)
        elif drv and not any(d[3] in drv for d in devs):
            bad.append('%s driver=%s' % (hid, ','.join(d[3] or '-' for d in devs)))
    check('acpi', not bad, '; '.join(bad) or 'EC, lid, power button, AC, battery, video bus, Intel HID enumerated and bound')

    # ---- video bus on the display function's node
    vid = acpi.get('LNXVIDEO', [])
    vd = re.search(r'ACPI: video: Video Device \[%s\] \(multi-head: (\w+)' % re.escape(a.video_node), dmesg)
    check('video', vd and any(d[1].endswith('.%s_' % a.video_node) for d in vid),
          'LNXVIDEO at %s, acpi_video bound (multi-head: %s)' % (','.join(d[1] for d in vid) or 'none', vd.group(1) if vd else 'no'))

    # ---- input devices
    inputs = [l for l in glines if l.startswith('input ')]
    have_lid = any('name="Lid Switch"' in l for l in inputs)
    have_pwr = any('name="Power Button"' in l and 'PNP0C0C' in l for l in inputs)
    have_vid = any('name="Video Bus"' in l for l in inputs)
    have_hid = any('name="Intel HID events"' in l for l in inputs)
    check('inputs', have_lid and have_pwr and have_vid and have_hid,
          'Lid Switch=%s Power Button(PNP0C0C)=%s Video Bus=%s Intel HID events=%s' % (have_lid, have_pwr, have_vid, have_hid))

    # ---- events
    events = model_events(mlog)
    try:
        cur = next(i for i, l in enumerate(glines) if l.startswith('trigger'))
    except StopIteration:
        cur = 0
    ev_fail = []
    seen = []
    plans = []

    def find(pred, start):
        for i in range(start, len(glines)):
            if pred(glines[i]):
                return i
        return None

    def ev(dev, typ, code, val):
        pat = re.compile(r'EV t=\S+ dev="%s".* type=%d code=%d value=%d$' % (re.escape(dev), typ, code, val))
        return lambda l: bool(pat.match(l))

    def nl(cls, bus, typ, data=None):
        def p(l):
            f = l.split()
            return (len(f) >= 6 and f[0] == 'NL' and f[2] == cls and f[3] == bus and int(f[4], 16) == typ
                    and (data is None or int(f[5], 16) == data))
        return p

    def ps(fn):
        def p(l):
            if not l.startswith('PS '):
                return False
            try:
                return fn(parse_ps(l))
            except (KeyError, TypeError, ValueError):
                return False
        return p

    def bat(ps_):
        return supply(ps_, 'Battery')

    for e in events:
        c, st = e['cmd'], e['state']
        steps = []
        nanchor = 1  # leading steps that anchor the event, in any order
        if c == 'lid close':
            steps = [('SW_LID=1', ev('Lid Switch', EV_SW, SW_LID, 1))]
        elif c == 'lid open':
            steps = [('SW_LID=0', ev('Lid Switch', EV_SW, SW_LID, 0))]
        elif c in ('ac off', 'ac on'):
            on = 1 if c == 'ac on' else 0
            steps = [('netlink ac_adapter 80 %d' % on, nl('ac_adapter', 'ACPI0003:00', 0x80, on)),
                     ('ADP1 online=%d' % on, ps(lambda p, on=on: supply(p, 'Mains')['online'] == str(on)))]
            if st.get('bat') != '0':
                nanchor = 2
                steps.insert(1, ('netlink battery 80 1', nl('battery', 'PNP0C0A:00', 0x80, 1)))
                steps.append(('BAT0 %sDischarging' % ('not ' if on else ''),
                              ps(lambda p, on=on: (bat(p)['status'] != 'Discharging') == bool(on))))
        elif c.startswith('battery ') and c.split()[1].isdigit():
            n = int(c.split()[1])
            steps = [('netlink battery 80 1', nl('battery', 'PNP0C0A:00', 0x80, 1)),
                     ('BAT0 capacity=%d' % n, ps(lambda p, n=n: bat(p)['capacity'] == str(n)))]
        elif c == 'battery remove':
            steps = [('netlink battery 81 0', nl('battery', 'PNP0C0A:00', 0x81, 0)),
                     ('BAT0 present=0 or unregistered', ps(lambda p: bat(p) is None or bat(p)['present'] == '0'))]
        elif c == 'battery insert':
            steps = [('netlink battery 81 1', nl('battery', 'PNP0C0A:00', 0x81, 1)),
                     ('BAT0 present=1', ps(lambda p: bat(p)['present'] == '1'))]
        elif c.startswith('rate '):
            mw = int(c.split()[1])
            steps = [('netlink battery 80 1', nl('battery', 'PNP0C0A:00', 0x80, 1)),
                     ('BAT0 power_now=%d' % (mw * 1000),
                      ps(lambda p, mw=mw: bat(p).get('status') != 'Discharging' or bat(p)['power_now'] == str(mw * 1000)))]
        elif c in ('key brightup', 'key brightdown'):
            k = KEY_BRIGHTNESSUP if c.endswith('up') else KEY_BRIGHTNESSDOWN
            steps = [('Video Bus key %d down' % k, ev('Video Bus', EV_KEY, k, 1)),
                     ('Video Bus key %d up' % k, ev('Video Bus', EV_KEY, k, 0))]
        elif c in ('key volup', 'key voldown', 'key mute'):
            k = {'key volup': KEY_VOLUMEUP, 'key voldown': KEY_VOLUMEDOWN, 'key mute': KEY_MUTE}[c]
            steps = [('Intel HID events key %d down' % k, ev('Intel HID events', EV_KEY, k, 1)),
                     ('Intel HID events key %d up' % k, ev('Intel HID events', EV_KEY, k, 0))]
        elif c == 'key power':
            steps = [('KEY_POWER down', lambda l: 'dev="Power Button"' in l and 'PNP0C0C' in l and
                      l.endswith('type=1 code=116 value=1')),
                     ('KEY_POWER up', lambda l: 'dev="Power Button"' in l and 'PNP0C0C' in l and
                      l.endswith('type=1 code=116 value=0')),
                     ('netlink button/power 80', nl('button/power', 'PNP0C0C:00', 0x80))]
        else:
            steps = []
        plans.append((c, st, steps[:nanchor], steps[nanchor:]))
    # Pass 1: anchor each event on its first observation (ac: both netlink
    # messages, either order), in order, consuming them: (first, last) line.
    # Pass 2: the rest of its observations must come before the next event's
    # anchor (state read back promptly, not by some later event's refresh).
    anchors = []
    for c, st, first, rest in plans:
        hits = [find(pred, cur) for _, pred in first]
        if not hits or None in hits:
            anchors.append(None)
            ev_fail += ["'%s': no %s" % (c, label) for (label, _), i in zip(first, hits) if i is None]
            continue
        anchors.append((min(hits), max(hits)))
        cur = max(hits) + 1
    power_samples, power_bad = [], []
    for k, (c, st, first, rest) in enumerate(plans):
        end = next((x[0] for x in anchors[k + 1:] if x is not None), len(glines))
        if c.startswith(('ac ', 'battery ', 'rate ')):
            snaps = [l for l in glines[anchors[k][1]:end] if l.startswith('PS ')] if anchors[k] else []
            last = parse_ps(snaps[-1]) if snaps else None
            got = power_state(supply(last, 'Mains'), bat(last)) if snaps else None
            power_samples.append({'cmd': c, 'model': st, 'power': got})
            try:
                want = model_power(st)
                diff = ['%s=%s want %s' % (f, got.get(f), v) for f, v in want.items() if got.get(f) != v] if got else ['no PS']
            except (KeyError, ValueError) as e:
                diff = ['bad model state: %r' % e]
            if diff:
                power_bad.append("'%s': %s" % (c, ', '.join(diff)))
        if anchors[k] is None:
            continue
        start, ok = anchors[k][1], True
        for label, pred in rest:
            i = find(pred, start)
            if i is None or i >= end:
                ev_fail.append("'%s': no %s%s" % (c, label, '' if i is None else ' before the next event'))
                ok = False
                break
            start = i
        if ok:
            seen.append(c)
    done = 'ec: script done' in mlog
    check('events', events and not ev_fail and done,
          ('%d/%d platform events seen by Linux (%s)' % (len(seen), len(events), ', '.join(sorted(set(seen)))))
          if not ev_fail else '; '.join(ev_fail[:4]) + (' (+%d more)' % (len(ev_fail) - 4) if len(ev_fail) > 4 else '')
          + ('' if done else '; model script not done'))
    if power_samples:
        check('power', not power_bad, '; '.join(power_bad) or
              '%d final power_supply snapshots equal the model state' % len(power_samples))

    if a.laptop:
        laptop_checks(a, glines, mlog, events, check)

    # ---- queries: every delivered query ran its _Qxx
    delivered = re.findall(r'ec: query (0x[0-9a-f]{2}) delivered', mlog)
    started = [q.lower() for q in re.findall(r'Query\((0x[0-9a-fA-F]{2})\) started', dmesg)]
    expected = []
    for e in events:
        expected += e['q'].split(',')
    qok = sorted(delivered) == sorted(started) == sorted(expected)
    check('queries', qok and expected,
          'raised=%d delivered=%d linux_started=%d' % (len(expected), len(delivered), len(started)) +
          ('' if qok else ' raised=%s delivered=%s linux=%s' % (expected, delivered, started)))

    # ---- interrupt mode
    gname = 'gpe%02X' % a.gpe
    g = [l for l in glines if l.startswith('irq %s ' % gname)]
    count = int(g[-1].split()[2]) if g else 0
    sci = re.search(r'sci=(\d+)', mlog)
    check('irq', count > 0, '%s count=%d (model raised %s SCIs)' % (gname, count, sci.group(1) if sci else '?'))

    # ---- EC RAM as the OS reads it
    gram = [l.split()[1] for l in glines if l.startswith('RAM ') and len(l.split()) > 1]
    mram = re.findall(r'ec: ram ([0-9a-f]{512})', mlog)
    if gram and mram:
        diff = [i for i in range(256) if gram[-1][2 * i:2 * i + 2] != mram[-1][2 * i:2 * i + 2]]
        check('ram', not diff, 'EC RAM via ec_sys matches the model' if not diff else
              'differs at ' + ', '.join('0x%02x os=%s ec=%s' % (i, gram[-1][2 * i:2 * i + 2], mram[-1][2 * i:2 * i + 2])
                                        for i in diff[:6]))
    else:
        check('ram', False, 'no RAM dump (guest=%s model=%s)' % (bool(gram), bool(mram)))

    # ---- dmesg
    bad_re = re.compile(r'ACPI Error|ACPI BIOS Error|ACPI Warning|Firmware Bug|FW_BUG|EC: .*timeout|'
                        r'stale EC events|IRQ storm|GPE storm|'
                        r'AE_[A-Z_]+|battery: .*failed|_BIX|_BST evaluation|video.*failed', re.I)
    # QEMU's i440fx DSDT has no PCI-root _OSC; Linux reports that at info level
    # on every pc boot, with or without the EC.
    root_osc = re.compile(r'acpi PNP0A03:00: _OSC: platform retains control of PCIe features \(AE_ERROR\)$')
    bad_lines = [l for l in dmesg.splitlines() if bad_re.search(l) and 'Query(' not in l and not root_osc.search(l)]
    check('dmesg', not bad_lines, 'clean' if not bad_lines else bad_lines[0].strip()[-150:] +
          (' (+%d more)' % (len(bad_lines) - 1) if len(bad_lines) > 1 else ''))

    # ---- model
    summ = re.findall(r'(PASS|FAIL) ec: summary (.*)', mlog)
    hw = [l for l in mlog.splitlines() if 'HWLINT' in l and '[vfio-fakegpu]' not in l]
    pend = re.search(r'pending=(\d+)', summ[-1][1]) if summ else None
    check('model', summ and summ[-1][0] == 'PASS' and not hw and pend and pend.group(1) == '0',
          (summ[-1][1] if summ else 'no summary') + (('; ' + hw[0]) if hw else ''))

    width = max(len(n) for n, _, _ in results)
    for n, ok, d in results:
        print('%-*s %s  %s' % (width, n, 'PASS' if ok else 'FAIL', d))
    allok = all(ok for _, ok, _ in results)
    if a.json:
        with open(a.json, 'w') as f:
            json.dump({'pass': allok, 'checks': [{'name': n, 'pass': ok, 'detail': d} for n, ok, d in results],
                       'power_samples': power_samples}, f, indent=1)
    return 0 if allok else 1


if __name__ == '__main__':
    sys.exit(main())
