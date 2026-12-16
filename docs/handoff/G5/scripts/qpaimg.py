import sys, re, base64, os
qpa, case, out = sys.argv[1], sys.argv[2], sys.argv[3]
txt = open(qpa, errors='replace').read()
i = txt.find('#beginTestCaseResult ' + case + '\n')
if i < 0: sys.exit('no case')
j = txt.find('#endTestCaseResult', i)
seg = txt[i:j if j > 0 else None]
os.makedirs(out, exist_ok=True)
for k, m in enumerate(re.finditer(r'<Image Name="([^"]*)"[^>]*CompressionMode="PNG"[^>]*>(.*?)</Image>', seg, re.S)):
    open(f"{out}/{case.split('.')[-1]}_{k}_{m.group(1)}.png", 'wb').write(base64.b64decode(m.group(2)))
for m in re.finditer(r'<Text>(.*?)</Text>', seg, re.S):
    print(m.group(1)[:200])
