"""The world's fights, from Logs/RlWorld/fights.csv: what fought what, how it
ended, how hard, and who fell.

    world_report.py [path/to/fights.csv] [--since "YYYY-MM-DD HH:MM:SS"] [--top N]

Every row is one closed fight: the sides at the bell ("2 crews v 1 harpies"),
how many sides it grew to, who joined and as what, how many bodies the policy
drove, the verdict from the first victim's side, the note, the seconds, the
dead by side, the blows, and which policy was on (the exported model, a
client on the bridge, or none).
"""

from __future__ import annotations

import argparse
import collections
import csv
import sys


def sides_of(kind: str) -> list[str]:
    return [part.split(" ", 1)[1] if " " in part else part for part in kind.split(" v ")]


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("path", nargs="?", default="Logs/RlWorld/fights.csv")
    ap.add_argument("--since", default="")
    ap.add_argument("--top", type=int, default=20)
    args = ap.parse_args()

    with open(args.path, newline="", encoding="utf-8") as f:
        rows = [r for r in csv.DictReader(f) if not args.since or r["time"] >= args.since]

    if not rows:
        print("no fights")
        return 0

    n = len(rows)
    outcomes = collections.Counter(r["outcome"] for r in rows)
    notes = collections.Counter(f'{r["outcome"]} ({r["note"]})' for r in rows)
    blows = sum(int(r["blows"] or 0) for r in rows)
    secs = sum(float(r["seconds"] or 0) for r in rows)
    driven = sum(int(r["driven"] or 0) for r in rows)
    real = sum(1 for r in rows if int(r["blows"] or 0) >= 3)
    policy = collections.Counter(r["policy"] for r in rows)

    print(f"{n} fights from {rows[0]['time']} to {rows[-1]['time']}; policy {dict(policy)}")
    print(f"  outcomes: " + ", ".join(f"{k} {v}" for k, v in outcomes.most_common()))
    print(f"  {real} fights with three blows or more ({100.0 * real / n:.0f}%); "
          f"{blows / n:.1f} blows and {secs / n:.0f} s a fight; {driven / n:.1f} bodies driven a fight")
    print("  endings:")
    for k, v in notes.most_common(12):
        print(f"    {v:5d}  {k}")

    if "press" in rows[0]:
        press = sum(int(r["press"] or 0) for r in rows)
        stand = sum(int(r["stand"] or 0) for r in rows)
        flee = sum(int(r["flee"] or 0) for r in rows)
        barks = sum(int(r["barks"] or 0) for r in rows)
        print(f"  motives at the close: press {press}, stand {stand}, flee {flee} bodies; {barks} barks ({barks / n:.1f} a fight)")

    # By pairing of sides at the bell, order-free.
    by_kind: dict[str, list] = collections.defaultdict(lambda: [0, 0, 0, 0, 0, 0])
    dead_by: collections.Counter = collections.Counter()
    killed_by_pair: collections.Counter = collections.Counter()
    for r in rows:
        key = " v ".join(sorted(sides_of(r["kind"])))
        row = by_kind[key]
        row[0] += 1
        row[1 if r["outcome"] == "Win" else 2 if r["outcome"] == "Loss" else 3] += 1
        row[4] += int(r["blows"] or 0)
        for part in r["dead"].split():
            side, count = part.split(":")
            if int(count) > 0:
                dead_by[side] += int(count)
                row[5] += int(count)

    print(f"  by the sides at the bell (top {args.top}):")
    print(f"    {'sides':34} {'fights':>6} {'W':>4} {'L':>4} {'T':>4} {'blows/f':>8} {'dead/f':>7}")
    for key, row in sorted(by_kind.items(), key=lambda kv: -kv[1][0])[: args.top]:
        print(f"    {key:34} {row[0]:6d} {row[1]:4d} {row[2]:4d} {row[3]:4d} {row[4] / row[0]:8.1f} {row[5] / row[0]:7.2f}")

    print("  fallen by side: " + ", ".join(f"{k} {v}" for k, v in dead_by.most_common()))
    return 0


if __name__ == "__main__":
    sys.exit(main())
