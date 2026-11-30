"""Vérifie que chaque texte affiché (L.T / L.F dans le code, attributs de MainWindow.xaml) est traduit
dans DashboardPC/Lang/en.json et de.json, et que les {0}, {1:0}... sont conservés.
Usage : python tools/check-translations.py [--list]"""
import json, re, sys, pathlib
import xml.etree.ElementTree as ET
root = pathlib.Path(__file__).resolve().parent.parent / 'DashboardPC'

def read_literal(src, i):
    verb = src[i] == '@'
    j = i + (2 if verb else 1); out = ''
    while True:
        c = src[j]
        if verb:
            if c == '"':
                if src[j+1] == '"': out += '"'; j += 2; continue
                return out
        else:
            if c == '\\':
                n = src[j+1]; out += {'n': '\n', 't': '\t', 'r': '\r', '"': '"', '\\': '\\', '0': '\0'}.get(n, '\\' + n); j += 2; continue
            if c == '"': return out
        out += c; j += 1

keys = {}
for f in sorted(root.rglob('*.cs')):
    if 'obj' in f.parts or 'bin' in f.parts: continue
    src = f.read_text(encoding='utf-8')
    for m in re.finditer(r'\bL\.[TF]\(\s*(@?")', src):
        keys.setdefault(read_literal(src, m.start(1)), f.name)
for el in ET.parse(root / 'UI' / 'MainWindow.xaml').iter():
    for a in ('Text', 'Content', 'Header', 'ToolTip', 'Title'):
        v = el.get(a)
        if v and not v.startswith('{') and re.search(r'[A-Za-zÀ-ÿ]{2}', v): keys.setdefault(v, 'MainWindow.xaml')
for k in ('Dashboard PC',): keys.pop(k, None)

if '--list' in sys.argv:
    print(json.dumps(list(keys), ensure_ascii=False, indent=1)); sys.exit(0)

fail = 0
ph = lambda s: sorted(set(re.findall(r'\{(\d+)', s.replace('{{', '').replace('}}', ''))))
for lang in ('en', 'de'):
    d = json.loads((root / 'Lang' / f'{lang}.json').read_text(encoding='utf-8'))
    missing = [k for k in keys if not d.get(k)]
    bad = [k for k in keys if d.get(k) and ph(k) != ph(d[k])]
    extra = [k for k in d if k not in keys]
    print(f'{lang} : {len(keys)} textes, {len(missing)} sans traduction, {len(bad)} avec des {{0}} différents, {len(extra)} inutilisés')
    for k in missing[:20]: print('   manquant :', repr(k))
    for k in bad[:20]: print('   {0} :', repr(k))
    fail += len(missing) + len(bad)
sys.exit(1 if fail else 0)
