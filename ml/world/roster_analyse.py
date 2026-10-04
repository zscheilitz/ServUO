import re, sys
from collections import Counter, defaultdict
rx = re.compile(r"^(\d+)\t\s+\[(\d+) ([^\]]+)\] (.+?) at (-?\d+),(-?\d+) hp (\d+)/(\d+) policy (\S+)/(\S+) (\S+)(?: on (.+?) at (\d+) tile\(s\))?\s*$")
rows = []
bad = 0
for line in open(sys.argv[1], encoding="utf-8", errors="replace"):
    m = rx.match(line.rstrip("\n"))
    if not m:
        bad += 1
        continue
    poll, team, side, name, x, y, hp, hpmax, intent, motive, verb, foe, dist = m.groups()
    rows.append(dict(poll=int(poll), side=side, name=name, hp=int(hp), hpmax=int(hpmax), intent=intent, motive=motive, verb=verb, foe=foe, dist=int(dist) if dist else None))
print(f"{len(rows)} samples ({bad} unparsed), {len(set(r['poll'] for r in rows))} polls")
mageish = re.compile(r"mage|lich|gazer|wizard|healer|archmage|shaman|daemon|necro|priest|sorcer|magi\b|bone knight|wisp", re.I)
mages = [r for r in rows if mageish.search(r["name"]) or mageish.search(r["side"])]
print(f"caster-ish bodies: {len(mages)} samples; names: {dict(Counter(r['name'] for r in mages).most_common(10))}")
heals = [r for r in rows if r["verb"] in ("cast_heal_self", "cast_greater_heal_self", "cast_cure_self")]
print(f"self-cast heal/cure samples: {len(heals)} of {len(rows)} ({100*len(heals)/max(1,len(rows)):.1f}%)")
for r in heals[:40]:
    print(f"  p{r['poll']:3d} {r['name']:28s} hp {r['hp']:3d}/{r['hpmax']:3d} ({100*r['hp']/max(1,r['hpmax']):3.0f}%) {r['verb']:24s} {r['intent']}/{r['motive']} foe {r['foe']} at {r['dist']}")
whole = [r for r in heals if r["hp"] >= 0.95 * r["hpmax"]]
print(f"  at >=95% hp: {len(whole)}; at >=80%: {sum(1 for r in heals if r['hp'] >= 0.8 * r['hpmax'])}")
print("verbs among caster-ish bodies:", dict(Counter(r["verb"] for r in mages).most_common(14)))
print("intent among caster-ish bodies:", dict(Counter(r["intent"] for r in mages).most_common(6)))
print("verbs, everyone:", dict(Counter(r["verb"] for r in rows).most_common(14)))
# a body's run of the same verb: how long a mage keeps one heal verb across polls
runs = defaultdict(int)
prev = {}
for r in rows:
    key = (r["name"], r["side"])
    if r["verb"].startswith("cast_") and prev.get(key) == r["verb"]:
        runs[r["verb"]] += 1
    prev[key] = r["verb"]
print("consecutive-poll repeats of a cast verb:", dict(runs))
