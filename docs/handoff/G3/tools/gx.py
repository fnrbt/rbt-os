import sys, re
D='/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackG3/genxml/'
order=['gen120.xml','gen110.xml','gen90.xml','gen80.xml','gen75.xml','gen70.xml','gen60.xml']
for name in sys.argv[1:]:
    for f in order:
        t=open(D+f).read()
        m=re.search(r'<(instruction|struct|register) name="%s"[^>]*>.*?</\1>'%re.escape(name), t, re.S)
        if m:
            print('==',f); print(m.group(0)); break
    else: print('NOTFOUND',name)
