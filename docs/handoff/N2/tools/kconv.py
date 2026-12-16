# Mechanical int-address -> KPtr conversion of F# OS code, per function.
# usage: kconv.py FILE FUNC:var1,var2 [FUNC:...]   (FUNC = 'let NAME' prefix; '*' = whole file)
import sys,re
def arg_end(s,i):
    # s[i]=='(' -> index after matching ')'
    d=0
    for j in range(i,len(s)):
        if s[j]=='(': d+=1
        elif s[j]==')':
            d-=1
            if d==0: return j+1
    raise ValueError("unbalanced")
def conv(text,P):
    P=set(P)
    changed=True
    # let X = V + E  -> kAdd ; X becomes a pointer
    while changed:
        changed=False
        for m in re.finditer(r"let (mutable )?(\w+) = (\w+) \+ (.+)$",text,re.M):
            if m.group(3) in P and m.group(2) not in P:
                P.add(m.group(2)); changed=True
        for m in re.finditer(r"let (mutable )?(\w+) = (\w+)$",text,re.M):
            if m.group(3) in P and m.group(2) not in P:
                P.add(m.group(2)); changed=True
    text=re.sub(r"(let (?:mutable )?\w+ = )(\w+) \+ (.+)$",lambda m: m.group(1)+("kAdd %s (%s)"%(m.group(2),m.group(3)) if m.group(2) in P else m.group(2)+" + "+m.group(3)),text,flags=re.M)
    text=re.sub(r"(\w+ <- )(\w+) \+ (.+)$",lambda m: m.group(1)+("kAdd %s (%s)"%(m.group(2),m.group(3)) if m.group(2) in P and m.group(1).split()[0] in P else m.group(2)+" + "+m.group(3)),text,flags=re.M)
    out=[];i=0
    while i<len(text):
        m=re.compile(r"ptr(Read|Write)(8|16|32|64) ").match(text,i)
        if m and (i==0 or not (text[i-1].isalnum() or text[i-1]=='_')):
            j=m.end(); kind=m.group(1); w=m.group(2)
            fn=("kRd" if kind=="Read" else "kWr")+w
            if text[j]=='(':
                e=arg_end(text,j); inner=text[j+1:e-1]
                mm=re.match(r"(\w+) \+ (.+)$",inner,re.S)
                if mm and mm.group(1) in P:
                    out.append("%s %s (%s)"%(fn,mm.group(1),conv_inner(mm.group(2),P))); i=e; continue
            mm=re.compile(r"(\w+)\b").match(text,j)
            if mm and mm.group(1) in P:
                out.append("%s %s 0"%(fn,mm.group(1))); i=mm.end(); continue
            out.append(text[i:j]); i=j; continue
        if text[i]=='(':
            e=arg_end(text,i); inner=text[i+1:e-1]
            mm=re.match(r"(\w+) \+ (.+)$",inner,re.S)
            if mm and mm.group(1) in P and '\n' not in inner:
                out.append("(kAdd %s (%s))"%(mm.group(1),conv_inner(mm.group(2),P))); i=e; continue
            out.append("("+conv_inner(inner,P)+")"); i=e; continue
        out.append(text[i]); i+=1
    return "".join(out)
def conv_inner(t,P): return conv(t,P) if ('ptr' in t or '(' in t) else t
if __name__=="__main__":
    p=sys.argv[1]; s=open(p).read()
    for spec in sys.argv[2:]:
        fn,vs=spec.split(":"); P=vs.split(",")
        if fn=="*": s=conv(s,P); continue
        m=re.search(r"^let %s\b.*$"%re.escape(fn),s,re.M)
        assert m,fn
        n=re.search(r"^\S",s[m.end()+1:],re.M)
        end=m.end()+1+(n.start() if n else len(s)-m.end()-1)
        s=s[:m.start()]+conv(s[m.start():end],P)+s[end:]
    open(p,'w').write(s)
