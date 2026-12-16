#!/usr/bin/env python3
"""fsc OS verdict for the fakehid ACPI EC (os/ec.fs).

  discover  [EC] PNP0C09 <name>: data=0x62 cmd=0x66 gpe=<the SSDT's>
  sci       the EC SCI routed (FADT SCI_INT -> IOAPIC) and the GPE enabled,
            or the GPE handler registered with the ACPI service (owns the SCI)
  queries   the OS's query sequence equals the one the model delivered,
            which equals the platform events' queries, mostly via the SCI
  ram       the OS's final EC RAM dump equals the model's
  driver    [EC] status: timeouts=0, msg_dropped=0
  keys      (with the ACPI service in the EFI) every lid / hotkey event came
            out of the OS input rings (os/acpi_buttons.fs [KEYS] lines), in
            order: lid -> SW_LID 1/0 (after the initial state), brightness /
            power / volume / mute -> KEY 0x0Cxx down + up
  model     model PASS (no HWLINT), script done, nothing pending
"""
import argparse
import json
import re
import sys


def read(path):
    try:
        with open(path, errors='replace') as f:
            return f.read()
    except OSError:
        return ''


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('serial')
    ap.add_argument('model_log')
    ap.add_argument('--gpe', type=int, required=True)
    ap.add_argument('--json')
    ap.add_argument('--ssdt', help='the run\'s fakeec-ssdt.dsl: without a video bus (--no-video) the '
                    'brightness _Qxx only log, so no brightness keys are expected')
    a = ap.parse_args()
    ser = read(a.serial)
    mlog = read(a.model_log)
    starts = [m.start() for m in re.finditer(r'ec: model up', mlog)]
    if starts:
        mlog = mlog[starts[-1]:]
    res = []

    def check(n, ok, d):
        res.append((n, bool(ok), d))

    m = re.search(r'\[EC\] PNP0C09 (\S+): data=0x([0-9a-fA-F]+) cmd=0x([0-9a-fA-F]+) gpe=0x([0-9a-fA-F]+)', ser)
    ok = m and int(m.group(2), 16) == 0x62 and int(m.group(3), 16) == 0x66 and int(m.group(4), 16) == a.gpe
    check('discover', ok, m.group(0)[5:] if m else 'no [EC] PNP0C09 line')

    # either the driver routes the SCI itself, or the ACPI service owns the SCI
    # and the driver registered its GPE handler with it (GPE_REGISTER)
    s = re.search(r'\[EC\] sci: (.*)', ser)
    g = re.search(r'\[EC\] gpe (0x[0-9A-Fa-f]+): handler registered with the ACPI service', ser)
    if g:
        check('sci', int(g.group(1), 16) == a.gpe, 'GPE %s handler via the ACPI service' % g.group(1))
    else:
        check('sci', s and 'polling' not in s.group(1), s.group(1).strip() if s else 'no [EC] sci line (GPE not enabled)')

    events = re.findall(r"ec: event n=\d+ t_ns=\d+ cmd='[^']*' q=(\S+)", mlog)
    raised = [q for e in events for q in e.split(',')]
    delivered = re.findall(r'ec: query (0x[0-9a-f]{2}) delivered', mlog)
    osq = ['0x' + q.lower() for q in re.findall(r'\[EC\] query 0x([0-9a-fA-F]{2}) n=\d+', ser)]
    st = re.search(r'\[EC\] status: queries=(\d+) sci_queries=(\d+) irqs=(\d+) tx=(\d+) bursts=(\d+) timeouts=(\d+) msg_dropped=(\d+)', ser)
    viasci = int(st.group(2)) if st else 0
    qok = raised and raised == delivered == osq and viasci * 2 >= len(osq)
    check('queries', qok, 'raised=%d delivered=%d os=%d (%d via SCI, %d by the poll net)' %
          (len(raised), len(delivered), len(osq), viasci, len(osq) - viasci) +
          ('' if raised == delivered == osq else ' raised=%s os=%s' % (raised, osq)))

    oram = re.findall(r'\[EC\] ram ([0-9a-fA-F]{512})', ser)
    mram = re.findall(r'ec: ram ([0-9a-f]{512})', mlog)
    if oram and mram:
        o, e = oram[-1].lower(), mram[-1]
        diff = [i for i in range(256) if o[2 * i:2 * i + 2] != e[2 * i:2 * i + 2]]
        check('ram', not diff, 'OS EC RAM reads match the model' if not diff else
              'differs at ' + ', '.join('0x%02x os=%s ec=%s' % (i, o[2 * i:2 * i + 2], e[2 * i:2 * i + 2]) for i in diff[:6]))
    else:
        check('ram', False, 'no RAM dump (os=%s model=%s)' % (bool(oram), bool(mram)))

    check('driver', st and st.group(6) == '0' and st.group(7) == '0',
          st.group(0)[5:] if st else 'no [EC] status line')

    # lid / hotkeys through ACPI Notify -> input rings (needs the ACPI service)
    if '[KEYS] platform buttons' in ser:
        want_of = {'lid close': ['SW 0 1'], 'lid open': ['SW 0 0'],
                   'key brightup': ['KEY 0c6f 1', 'KEY 0c6f 0'], 'key brightdown': ['KEY 0c70 1', 'KEY 0c70 0'],
                   'key power': ['KEY 0c30 1', 'KEY 0c30 0'], 'key volup': ['KEY 0ce9 1', 'KEY 0ce9 0'],
                   'key voldown': ['KEY 0cea 1', 'KEY 0cea 0'], 'key mute': ['KEY 0ce2 1', 'KEY 0ce2 0']}
        if a.ssdt and 'LCD0, 0x86' not in read(a.ssdt):
            want_of['key brightup'] = []
            want_of['key brightdown'] = []
        cmds = re.findall(r"ec: event n=\d+ t_ns=\d+ cmd='([^']*)'", mlog)
        init = re.search(r'\[KEYS\] lid initial _LID=(-?\d+)', ser)
        want = (['SW 0 %d' % (0 if init.group(1) == '1' else 1)] if init and init.group(1) != '-1' else [])
        want += [w for c in cmds for w in want_of.get(c, [])]
        # events of the fixed power button (another device's test, e.g. the acpi
        # hook's system_powerdown) are not the EC's: skip what follows
        # "[KEYS] notify LNXPWRBN" up to the next notify line
        got, fixed = [], False
        for m2 in re.finditer(r'\[KEYS\] (notify (\S+)|input dev=\d+ (SW code=(\d+)|KEY code=0x([0-9a-fA-F]+)) value=(-?\d+))', ser):
            if m2.group(2):
                fixed = m2.group(2) == 'LNXPWRBN'
            elif not fixed:
                got.append(('SW %s %s' % (m2.group(4), m2.group(6))) if m2.group(4) else ('KEY %s %s' % (m2.group(5).lower(), m2.group(6))))
        check('keys', want and got == want,
              '%d lid/hotkey input events as expected (%s)' % (len(got), ', '.join(sorted(set(c for c in cmds if want_of.get(c)))))
              if got == want else 'want %s got %s' % (want, got))
    elif '[KEYS] no ACPI service' in ser:
        check('keys', True, 'skipped: no ACPI service in this EFI (lid/hotkeys need it)')

    summ = re.findall(r'(PASS|FAIL) ec: summary (.*)', mlog)
    hw = [l for l in mlog.splitlines() if 'HWLINT' in l and '[vfio-fakegpu]' not in l]
    pend = re.search(r'pending=(\d+)', summ[-1][1]) if summ else None
    done = 'script=done' in summ[-1][1] if summ else False
    check('model', summ and summ[-1][0] == 'PASS' and not hw and pend and pend.group(1) == '0' and done,
          (summ[-1][1] if summ else 'no summary') + (('; ' + hw[0]) if hw else ''))

    w = max(len(n) for n, _, _ in res)
    for n, ok, d in res:
        print('%-*s %s  %s' % (w, n, 'PASS' if ok else 'FAIL', d))
    allok = all(ok for _, ok, _ in res)
    if a.json:
        with open(a.json, 'w') as f:
            json.dump({'pass': allok, 'checks': [{'name': n, 'pass': ok, 'detail': d} for n, ok, d in res]}, f, indent=1)
    return 0 if allok else 1


if __name__ == '__main__':
    sys.exit(main())
