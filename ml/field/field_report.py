"""The field's score from a field-encounters.csv: fights, verdicts, the
hands and the monsters that fell, per fight and per hand-in-the-fight.
Stand-offs (no blow for the quiet window) are counted apart.

    field_report.py field-<arm>.csv [more.csv ...]
"""
import csv
import sys
from collections import Counter


def load(path):
    with open(path, newline="") as f:
        return list(csv.DictReader(f))


def show(path):
    rows = load(path)
    if not rows:
        print(f"{path}: empty")
        return
    standoffs = [r for r in rows if r["note"] == "stand-off"]
    rows = [r for r in rows if r["note"] != "stand-off"]
    print(f"{path}")
    if not rows:
        print(f"  no fights; {len(standoffs)} stand-off(s)")
        return
    n = len(rows)
    verdict = Counter(r["outcome"] for r in rows)
    hands = sum(int(r["band"]) + max(0, int(r["joined"]) - int(r["kin"])) for r in rows)
    hands_dead = sum(int(r["band_dead"]) for r in rows)
    foes = sum(int(r["foes"]) + int(r["kin"]) for r in rows)
    foes_dead = sum(int(r["foes_dead"]) for r in rows)
    left = sum(int(r["foes_left"]) for r in rows)
    kin = sum(int(r["kin"]) for r in rows)
    secs = sum(float(r["seconds"]) for r in rows) / n
    blows = sum(int(r.get("blows", 0) or 0) for r in rows)
    print(f"  {n} fights ({len(standoffs)} stand-offs apart): {verdict.get('Win', 0)} won / {verdict.get('Loss', 0)} lost / "
          f"{verdict.get('Timeout', 0)} clock  ({100.0 * verdict.get('Win', 0) / n:.0f}% won); {secs:.0f}s mean, {blows / n:.0f} blows a fight")
    print(f"  hands in fights {hands}, fallen {hands_dead} ({100.0 * hands_dead / max(1, hands):.0f}% of them, {hands_dead / n:.2f} a fight)")
    print(f"  monsters in fights {foes}, fallen {foes_dead} ({100.0 * foes_dead / max(1, foes):.0f}%), left {left}, joined as kin {kin}")
    if foes_dead:
        print(f"  exchange: {hands_dead / foes_dead:.2f} hands per monster killed")
    by_shape = Counter((int(r["band"]), int(r["foes"]) + int(r["kin"])) for r in rows)
    for (b, f), c in sorted(by_shape.items()):
        sub = [r for r in rows if int(r["band"]) == b and int(r["foes"]) + int(r["kin"]) == f]
        w = sum(1 for r in sub if r["outcome"] == "Win")
        hd = sum(int(r["band_dead"]) for r in sub)
        fd = sum(int(r["foes_dead"]) for r in sub)
        print(f"    {b} hand(s) v {f}: {c} fights, {w} won, hands fallen {hd}, monsters fallen {fd}")


for p in sys.argv[1:]:
    show(p)
