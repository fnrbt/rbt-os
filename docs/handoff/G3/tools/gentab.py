# Resolve gen120 effective instruction set (with import/exclude) and emit a table.
import sys, xml.etree.ElementTree as ET
D='/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackG3/genxml/'
def load(fn, excl=frozenset()):
    r=ET.parse(D+fn).getroot()
    out={}
    for c in r:
        if c.tag=='import':
            ex={e.get('name') for e in c if e.tag=='exclude'}
            for k,v in load(c.get('name')).items():
                if k not in ex: out[k]=v
    for c in r:
        if c.tag=='instruction': out[c.get('name')]=(c,fn)
    return out
ins=load(sys.argv[1] if len(sys.argv)>1 else 'gen120.xml')
rows=[]
for name,(c,fn) in ins.items():
    f={x.get('name'):x for x in c if x.tag=='field'}
    def d(n):
        x=f.get(n); return None if x is None or x.get('default') is None else int(x.get('default'),0)
    def bits(n):
        x=f.get(n); 
        if x is None: return None
        hi,lo=map(int,x.get('bits').split(':')); return hi,lo
    ct=d('Command Type')
    lb=bits('DWord Length')
    lmask=((1<<(lb[0]-lb[1]+1))-1) if lb else 0
    length=c.get('length'); bias=c.get('bias')
    key=None
    if ct==0: key=('MI',d('MI Command Opcode'))
    elif ct==2: key=('2D',d('Instruction Target/Opcode') if d('Instruction Target/Opcode') is not None else d('Opcode'))
    elif ct==3: key=('3D',d('Command SubType'),d('3D Command Opcode'),d('3D Command Sub Opcode'))
    else: key=('?',ct)
    rows.append((str(key),name,lmask,bias,length,c.get('engine') or '',fn))
for r in sorted(rows): print(*r, sep='|')
