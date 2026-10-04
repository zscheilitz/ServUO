"""The field fine-tune's curve in world terms, from its encounter log:
per window of fights in order, the share won, hands and monsters fallen a
fight, stand-offs and blows.

    field_curve.py field-train-<name>.csv [window]
"""
import csv
import sys

path = sys.argv[1]
win = int(sys.argv[2]) if len(sys.argv) > 2 else 25

with open(path, newline="") as f:
    rows = list(csv.DictReader(f))

fights = [r for r in rows if r["note"] != "stand-off"]
print(f"{len(rows)} encounters, {len(fights)} fights, {len(rows) - len(fights)} stand-offs")
print(f"{'fights':>8} {'won%':>6} {'lost%':>6} {'hands/f':>8} {'foes/f':>7} {'blows/f':>8} {'secs':>6} {'band':>5} {'standoffs':>9}")

for i in range(0, len(fights), win):
    w = fights[i:i + win]
    if len(w) < max(5, win // 3):
        break
    n = len(w)
    won = sum(1 for r in w if r["outcome"] == "Win")
    lost = sum(1 for r in w if r["outcome"] == "Loss")
    hd = sum(int(r["band_dead"]) for r in w) / n
    fd = sum(int(r["foes_dead"]) for r in w) / n
    bl = sum(int(r.get("blows", 0) or 0) for r in w) / n
    sec = sum(float(r["seconds"]) for r in w) / n
    band = sum(int(r["band"]) for r in w) / n
    # stand-offs that fell between the first and last of this window, by id
    lo, hi = int(w[0]["id"]), int(w[-1]["id"])
    so = sum(1 for r in rows if r["note"] == "stand-off" and lo <= int(r["id"]) <= hi)
    print(f"{i + 1:>3}-{i + n:<4} {100.0 * won / n:>6.0f} {100.0 * lost / n:>6.0f} {hd:>8.2f} {fd:>7.2f} {bl:>8.0f} {sec:>6.0f} {band:>5.1f} {so:>9}")
