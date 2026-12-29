#!/usr/bin/env python3
"""Paired EC power verdict: RBT reports what Linux did, for the same power-only script.

  python3 -I models/hid/harness/ec_power_verdict.py LINUX_DIR OS_DIR

Use the linux and os phase directories from harness/multi/multi.sh ec:charge.

Linux: the power_samples of ec/verdict.json (ec_verdict.py checked them against
the model).  RBT: ec/model.log and serial.log, exactly one @AC and one @BAT line
between each [EC] query line and the next.  Both runs' own verdicts must pass.
"""
import argparse
import json
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from ec_verdict import model_events, parse_ps, power_state


def load(*path):
    with open(os.path.join(*path), errors='replace') as f:
        return f.read()


def compare(linux, rbt):
    verdict = json.loads(load(linux, 'ec', 'verdict.json'))
    for name, v in (('Linux', verdict), ('RBT', json.loads(load(rbt, 'ec', 'os-verdict.json')))):
        if v['pass'] is not True:
            raise ValueError('%s ec verdict did not pass' % name)
    samples = verdict['power_samples']
    mlog = load(rbt, 'ec', 'model.log')
    events = model_events(mlog[max(mlog.rfind('ec: model up'), 0):])
    if not samples or [(s['cmd'], s['model']) for s in samples] != [(e['cmd'], e['state']) for e in events]:
        raise ValueError('model events differ or none: %d Linux power samples, %d RBT events' % (len(samples), len(events)))
    # [boot, query, report, query, report, ...]
    parts = re.split(r'\[EC\] query (0x[0-9a-fA-F]{2}) n=\d+', load(rbt, 'serial.log'))
    if [q.lower() for q in parts[1::2]] != [e['q'].lower() for e in events]:
        raise ValueError('RBT queries are not one per model event, in order')
    ok = True
    for s, text in zip(samples, parts[2::2]):
        lines = re.findall(r'@(?:AC|BAT) .*', text)
        got = None
        if sorted(l.split()[0] for l in lines) == ['@AC', '@BAT']:
            kv = parse_ps('|' + '|'.join(lines))
            got = power_state(kv['@AC'], kv['@BAT'])
        same = got is not None and got == s['power'] and None not in got.values()
        ok = ok and same
        print("%s '%s'" % ('PASS' if same else 'FAIL', s['cmd']) +
              ('' if same else ': Linux %s, RBT %s' % (s['power'], got or lines)))
    return ok


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('linux', help='Linux phase directory')
    ap.add_argument('os', help='RBT phase directory')
    a = ap.parse_args()
    try:
        return 0 if compare(a.linux, a.os) else 1
    except (OSError, ValueError, KeyError) as e:
        print('FAIL %s: %s' % (type(e).__name__, e))
        return 1


if __name__ == '__main__':
    sys.exit(main())
