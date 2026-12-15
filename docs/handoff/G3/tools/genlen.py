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
        n=f.get('name')
        if n in ('DWord Length','Length'): lmask=m; continue
        if f.get('default') is not None and any(s in n for s in ('Opcode','Command Type','SubType','Subtype','Pipeline','Client')):
            mask|=m; val|=int(f.get('default'),0)<<lo
            if n=='Command Type': ct=int(f.get('default'),0)
    if ct != 3 or lmask==0 or c.get('length') is None: continue
    var = any(g.tag=='group' and g.get('count')=='0' for g in c.iter())
    rows.append((val,mask,lmask,int(c.get('bias')),int(c.get('length')),var,name))
rows.sort()
print('''
/// GENERATED (trackG3/tools/genlen.py) from gen120.xml: the spec length of
/// every type-3 instruction with a length field: (name ->
/// length-field mask, bias, length in dwords, variable).  Fixed-length
/// commands must carry exactly length - bias in the field; variable-length
/// ones at least that.  Used by Cs to lint malformed / desynced headers.
let specLength : System.Collections.Generic.Dictionary<string, struct (uint32 * int * int * bool)> =
    let d = System.Collections.Generic.Dictionary<string, struct (uint32 * int * int * bool)>()
    for struct (name, lmask, bias, len, var) in
        [|''')
for v,m,l,b,n,var,nm in rows:
    print('            struct ("%s", 0x%xu, %d, %d, %s)'%(nm,l,b,n,'true' if var else 'false'))
print('        |] do d.[name] <- struct (lmask, bias, len, var)')
print('    d')
