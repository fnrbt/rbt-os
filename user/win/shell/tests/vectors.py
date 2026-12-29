"""Print targets.txt as C initializers {line, kind, text} for consumer.c: vectors.py targets.txt."""

import re
import sys

KINDS = ('no', 'app', 'document', 'web')

for number, line in enumerate(open(sys.argv[1], encoding='ascii', newline='\n'), 1):
    line = line.rstrip('\n')
    if not line or line.startswith('#'):
        continue
    kind, text = line.split(' ', 1)
    text = re.sub(r'<([^<>*]+)\*(\d+)>', lambda m: m[1] * int(m[2]), text)
    text = re.sub(r'<U\+([0-9A-F]{4})>', lambda m: chr(int(m[1], 16)), text)
    units = ','.join(str(ord(c)) for c in text + '\0')
    print(f'{{{number}, {KINDS.index(kind)}, (const WCHAR[]){{{units}}}}},')
