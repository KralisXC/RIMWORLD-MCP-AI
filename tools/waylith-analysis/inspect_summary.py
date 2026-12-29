import json, sys
from pathlib import Path

raw = Path(sys.argv[1])
b = raw.read_bytes()
text = b.decode('utf-16') if b.startswith(b'\xff\xfe') else b.decode('utf-8-sig')
dec = json.JSONDecoder()
idx = 0
objs = []
while idx < len(text):
    while idx < len(text) and text[idx].isspace():
        idx += 1
    if idx >= len(text):
        break
    obj, end = dec.raw_decode(text, idx)
    objs.append(obj)
    idx = end

for o in objs:
    ns = o.get('namespaces') or []
    print('===', o.get('assembly'), 'v' + str(o.get('version')), 'tfm=' + str(o.get('targetFramework')), 'runtime=' + str(o.get('runtime')), 'kind=' + str(o.get('moduleKind')), 'entry=' + str(o.get('entryPoint')))
    print('  types=%s public=%s refs=%s' % (o.get('types'), o.get('publicOrNestedPublicTypes'), [r.get('name') or r.get('Name') for r in o.get('references', [])]))
    print('  top namespaces:', ', '.join('%s=%s' % (n['ns'], n['count']) for n in ns[:18]))
