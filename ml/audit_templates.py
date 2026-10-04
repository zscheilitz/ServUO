"""Check every LabTemplate declares the skill its weapon actually uses.

This shard reassigns weapons to skills -- Kryss and Dagger are Swords, Fencing is
the polearm skill -- and a template that declares the wrong one is not an error
anywhere. The bot equips the weapon, swings it, and simply fights at zero skill.
The matrix still produces a clean, plausible, fully self-consistent balance table,
which is exactly what makes it dangerous.

Run it against a shard root after any weapon change:

    python ml/audit_templates.py C:/localdocs/ServUO-pub57
"""
import glob, io, os, re, sys

root = sys.argv[1] if len(sys.argv) > 1 else '.'

parent, skill = {}, {}
for f in glob.glob(os.path.join(root, 'Scripts/Items/Equipment/Weapons/**/*.cs'), recursive=True):
    src = io.open(f, encoding='utf-8', errors='ignore').read()
    for m in re.finditer(r'public\s+(?:abstract\s+)?class\s+(\w+)\s*:\s*(\w+)', src):
        parent[m.group(1)] = m.group(2)
    for m in re.finditer(r'public\s+(?:abstract\s+)?class\s+(\w+)[^{]*\{', src):
        seg = src[m.end():]
        dm = re.search(r'override\s+SkillName\s+DefSkill\s*\{[^}]*?SkillName\.(\w+)', seg, re.S)
        if dm and seg.index(dm.group(0)) < 4000:
            skill[m.group(1)] = dm.group(1)


def weapon_skill(cls, depth=0):
    """Walk up the base chain -- most weapons inherit DefSkill rather than declare it."""
    while cls and depth < 12:
        if cls in skill:
            return skill[cls]
        cls = parent.get(cls)
        depth += 1
    return '?'


tpl = io.open(os.path.join(root, 'Scripts/Custom/Combat/LabTemplate.cs'), encoding='utf-8').read()
bad = []
for m in re.finditer(r'(Gm|Noob)\("([\w-]+)",\s*"[\w-]+",\s*"(\w+)"', tpl):
    name, wep = m.group(2), m.group(3)
    if wep == 'none':
        continue
    need = weapon_skill(wep)
    if '.Skill(SkillName.%s,' % need not in tpl[m.end():m.end() + 1400]:
        got = re.search(r'\.Skill\(SkillName\.(Swords|Fencing|Macing|Archery),', tpl[m.end():m.end() + 1400])
        bad.append((name, wep, got.group(1) if got else 'none', need))

for name, wep, got, need in bad:
    print('MISMATCH  %-14s %-14s declares %-8s needs %s' % (name, wep, got, need))

print('%s: %s' % (root, 'clean' if not bad else '%d mismatched' % len(bad)))
sys.exit(1 if bad else 0)
