import sys, xml.etree.ElementTree as ET
D='/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackG3/genxml/'
def load(fn):
    r=ET.parse(D+fn).getroot(); out={}
    for c in r:
        if c.tag=='import':
            ex={e.get('name') for e in c if e.tag=='exclude'}
            for k,v in load(c.get('name')).items():
                if k not in ex: out[k]=v
    for c in r:
        if c.tag=='instruction': out[c.get('name')]=c
    return out
ins=load('gen120.xml')
rows=[]
for name,c in ins.items():
    mask=0; val=0; lmask=0; ct=None
    for f in c:
        if f.tag!='field' or f.get('dword')!='0': continue
        hi,lo=map(int,f.get('bits').split(':'))
        m=((1<<(hi-lo+1))-1)<<lo
        if f.get('name')=='DWord Length': lmask=m; continue
        if f.get('default') is not None and f.get('name') not in ('DWord Length',):
            # only opcode-ish fields
            n=f.get('name')
            if any(s in n.lower() for s in ('opcode','command type','subtype','pipeline','client')):
                mask|=m; val|=int(f.get('default'),0)<<lo
                if n=='Command Type': ct=int(f.get('default'),0)
    if ct not in (2,3): continue
    if name=='3DSTATE_DEPTH_BOUNDS' and lmask==0: lmask=0xff  # gen120.xml omits its DWord Length field
    eng=c.get('engine') or ''
    ef=(1 if 'render' in eng else 0)|(2 if 'blitter' in eng else 0)|(4 if 'video' in eng else 0)
    if ef==0: ef=7
    rows.append((val,mask,lmask,int(c.get('bias')),ef,name))
rows.sort()
print('let private cmd3d =')
print('    [|')
for v,m,l,b,e,n in rows:
    print('       struct (0x%08xu, 0x%08xu, 0x%xu, %d, %d) // %s'%(m,v,l,b,e,n))
print('    |]')
