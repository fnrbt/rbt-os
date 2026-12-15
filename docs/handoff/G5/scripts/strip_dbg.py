import sys,re
src,dst=sys.argv[1],sys.argv[2]
L=open(src).read().split('\n'); out=[]; i=0
while i<len(L):
    l=L[i]; s=l.strip()
    if re.match(r'member val (Dbg\w+|Trail)\b',s) or 'DbgWritten <- d.St.DbgWritten + 1L' in s or 'DbgThreads <- d.St.DbgThreads +' in s or 'st.Trail.' in s or 'e.Render.Trail' in s:
        i+=1; continue
    m=re.match(r'(\s*)if (d\.St\.DbgMsgs\.Length|d\.St\.DbgRt = ""|d\.St\.DbgCover\.Length|d\.St\.Draws <= 400L)',l)
    if m:
        ind=len(m.group(1)); i+=1
        while i<len(L) and (L[i].strip()=='' or len(L[i])-len(L[i].lstrip())>ind): i+=1
        continue
    if re.match(r'd\.St\.Dbg\w+ <- ',s): i+=1; continue
    out.append(l); i+=1
t='\n'.join(out)
assert 'Dbg' not in t and 'Trail' not in t and 'DBG' not in t, [x for x in out if 'Dbg' in x or 'Trail' in x]
open(dst,'w').write(t)
