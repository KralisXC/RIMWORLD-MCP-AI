import json, sys
from pathlib import Path
p = Path(sys.argv[1])
b = p.read_bytes()
o = json.loads(b.decode('utf-16') if b.startswith(b'\xff\xfe') else b.decode('utf-8-sig'))
print('=== refs', o.get('assembly'))
print('references:', ', '.join(o.get('references', [])))
print('typeRefsByScope:', [(x['scope'], x['count']) for x in o.get('typeRefsByScope', [])[:25]])
print('callsByScope:', [(x['scope'], x['count']) for x in o.get('callsByScope', [])[:25]])
print('topCallTargets:')
for x in o.get('topCallTargets', [])[:80]:
    print(' ', x['count'], x['target'])
