"""The party bars, policy beside script, by foe.

    party_report.py <name>

Reads the summary CSVs party.sh kept beside its results (summary-<tag>.csv:
G4v1, N4v1, One4, E8v8, M8v8 for the policy; the same tags with -ctl for the
scripts) and prints win / loss / timeout per cell, the policy's side against
the scripted side's, then the endings logs for how the party's own bodies
fared -- who died, who ran -- and how often each bark was said.
"""
import csv
import glob
import os
import sys
from collections import Counter, defaultdict

name = sys.argv[1] if len(sys.argv) > 1 else "t-party-a"
HERE = os.path.dirname(os.path.abspath(__file__))


def cells(path):
    out = {}
    if not os.path.exists(path):
        return out
    with open(path, newline="") as f:
        for r in csv.DictReader(f):
            key = (r["template"], r["foe"])
            out[key] = (int(r["trials"]), int(r["wins"]), int(r["losses"]), int(r["timeouts"]), int(r["draws"]))
    return out


def short(s):
    s = s.lstrip("@")
    s = s.split("/", 1)[0]
    parts = s.split("+")
    if len(parts) > 1:
        kinds = Counter(p.split("-", 1)[0] for p in parts)
        return "+".join(f"{n}x{k}" for k, n in kinds.items())
    return s


def table(tag):
    pol = cells(os.path.join(HERE, f"summary-{tag}.csv"))
    ctl = cells(os.path.join(HERE, f"summary-{tag}-ctl.csv"))
    if not pol and not ctl:
        return
    print(f"\n== {tag}: policy | script   (win / loss / timeout of n)")
    keys = sorted(set(pol) | set(ctl), key=lambda k: (k[0], k[1]))
    tp = [0, 0, 0, 0]
    tc = [0, 0, 0, 0]
    for k in keys:
        p = pol.get(k)
        c = ctl.get(k)
        ps = f"{p[1]:3d}/{p[2]:3d}/{p[3]:3d} of {p[0]:3d}" if p else " " * 18
        cs = f"{c[1]:3d}/{c[2]:3d}/{c[3]:3d} of {c[0]:3d}" if c else " " * 18
        print(f"  {short(k[0]):<28} v {short(k[1]):<28} {ps} | {cs}")
        for t, v in ((tp, p), (tc, c)):
            if v:
                t[0] += v[0]; t[1] += v[1]; t[2] += v[2]; t[3] += v[3]
    print(f"  {'TOTAL':<59} {tp[1]:3d}/{tp[2]:3d}/{tp[3]:3d} of {tp[0]:3d} | {tc[1]:3d}/{tc[2]:3d}/{tc[3]:3d} of {tc[0]:3d}")


for tag in ("G4v1", "N4v1", "One4", "E8v8", "M8v8"):
    table(tag)

# the endings, per body, from the party stage's logs across the fleet
ends = defaultdict(Counter)
barks = Counter()
labs = ["C:/localdocs/ServUO-lab"] + [f"C:/localdocs/ServUO-lab{i}" for i in range(2, 9)]
n = 0
for lab in labs:
    for path in glob.glob(os.path.join(lab, "Logs", "CombatLab", f"rl-endings-{name}-party.csv")):
        with open(path, newline="") as f:
            for r in csv.DictReader(f):
                if r.get("party", "1") in ("", "1") and r.get("foes", "1") in ("", "1"):
                    continue
                t = r["template"].split(":", 1)[0]
                ends[(t, f"{r.get('party', '?')}v{r.get('foes', '?')}")][r["ending"]] += 1
                n += 1
if n:
    print(f"\n== endings of the party fights ({n} agent-fights), by body and shape")
    for (t, shape), c in sorted(ends.items(), key=lambda kv: (kv[0][1], kv[0][0])):
        tot = sum(c.values())
        print(f"  {t:<22} {shape:<6} " + "  ".join(f"{k} {v * 100 // tot:3d}%" for k, v in c.most_common()) + f"   (n={tot})")

for lab in labs:
    for path in glob.glob(os.path.join(lab, "Logs", "CombatLab", "*-trials.csv")):
        if os.path.getmtime(path) < os.path.getmtime(os.path.join(HERE, f"results-{name}.txt")) - 3 * 3600 if os.path.exists(os.path.join(HERE, f"results-{name}.txt")) else True:
            continue
        with open(path, errors="replace") as f:
            for line in f:
                for part in line.replace(";", ",").split(","):
                    if part.startswith("bark."):
                        k, v = part.split("=", 1)
                        try:
                            barks[k] += int(v)
                        except ValueError:
                            pass
if barks:
    print("\n== barks said in the evaluation batches:", dict(barks))
