"""Rank the weapon round-robin.

The sweep is a square: every weapon meets every other on an identical chassis,
so unlike the class matrix a row total here is directly comparable to any other
row total -- same opponents, same order, same everything but what is in the hand.

Printed as a ranking plus the arithmetic that is supposed to predict it. The
point of the last three columns is to see where the model breaks: raw DPS says
the fast weapons win, and under subtractive armour they do not.
"""
import sys
import math

import pandas as pd

pd.set_option("display.width", 300)
pd.set_option("display.max_rows", 200)

from weapon_spec import SPEC

# ScaleDamageOld at GM Tactics, 100 strength, exceptional: x1.5 for tactics, then
# x1.4 for strength and quality together.
SCALE = 1.5 * 1.4

# Flat points a full plate suit takes off a landed hit, measured rather than
# derived -- the per-piece roll makes the closed form messy and the empirical
# number is what the fights actually saw.
PLATE = 10.0

df = pd.read_csv(sys.argv[1])
df["b"] = df["foe"].str.replace("^@", "", regex=True).str.split("/").str[0]
df["a"] = df["template"]

# A faulted cell is not a lost cell. The rig throws rather than fighting with an
# empty slot, so a template that cannot wear or hold its loadout produces zero
# wins and zero losses -- which a win-rate column renders as a blank, not as an
# error. Say so loudly instead.
if "faults" in df.columns and df["faults"].sum() > 0:
    bad = df[df["faults"] > 0]
    print(f"!! {int(bad['faults'].sum())} faulted trial(s) across "
          f"{bad['template'].nunique()} template(s): {', '.join(sorted(bad['template'].unique()))}")
    print("   Those rows are not results. Check the trials CSV note column." + chr(10))

rec = []
for _, r in df.iterrows():
    rec.append(dict(a=r["a"], b=r["b"], w=r["wins"], l=r["losses"], t=r["timeouts"],
                    kill=r["mean_kill_s"], dps_out=r["mean_dps_out"], dps_in=r["mean_dps_in"]))
    if r["a"] != r["b"]:
        # dps_out and dps_in are recorded for side A only, so the reflected cell
        # gets the win/loss swap and nothing else. Averaging a NaN back in would
        # halve every measured rate.
        rec.append(dict(a=r["b"], b=r["a"], w=r["losses"], l=r["wins"], t=r["timeouts"],
                        kill=r["mean_kill_s"], dps_out=float("nan"), dps_in=float("nan")))
f = pd.DataFrame(rec)
f["decided"] = f["w"] + f["l"]
f["dwr"] = f["w"] / f["decided"].replace(0, pd.NA)
f["stale"] = f["t"] / (f["w"] + f["l"] + f["t"])

n = int(df[["wins", "losses", "timeouts"]].sum(axis=1).mode().iloc[0])
mir = f[(f["a"] == f["b"]) & (f["decided"] >= 20)]
print(f"=== noise floor: {len(mir)} decided mirrors, mean {mir['dwr'].mean():.3f} "
      f"(true 0.5), max deviation {(mir['dwr'] - 0.5).abs().max():.3f}")
print(f"    1 sigma per cell at n={n} is {0.5 / math.sqrt(n):.3f}; a ROW pools "
      f"{len(f['a'].unique()) - 1} of them, so a row is good to about "
      f"{0.5 / math.sqrt(n * (len(f['a'].unique()) - 1)):.3f}.\n")

cross = f[f["a"] != f["b"]]
rank = cross.groupby("a").agg(dwr=("dwr", "mean"), stale=("stale", "mean"),
                              kill=("kill", "mean"),
                              dps_out=("dps_out", "mean")).sort_values("dwr", ascending=False)

rows = []
for name, r in rank.iterrows():
    w = name.replace("w-", "")
    skill, hands, spd, mn, mx = SPEC[w]
    # 80 stamina, not 100: full plate is -20 dexterity and stamina follows
    # dexterity, so no plate wearer in this sweep ever swings at its declared
    # 100. Using 200 here inflates every weapon by 11%.
    swing = 15000.0 / (180 * spd)
    avg = (mn + mx) / 2 * SCALE
    lo = mn * SCALE
    rows.append(dict(weapon=w, skill=skill, hands=hands, shield="yes" if hands == 1 else "-",
                     win_rate=round(r["dwr"], 3), stale=round(r["stale"], 2),
                     kill_s=round(r["kill"], 1), dps_seen=round(r["dps_out"], 2),
                     swing_s=round(swing, 2),
                     raw_dps=round(avg / swing, 1),
                     plate_dps=round(max(0.0, avg - PLATE) / swing, 1),
                     floor=round(lo, 1), ceiling=round(mx * SCALE, 1),
                     per_swing=round(max(0.0, avg - PLATE), 1)))
out = pd.DataFrame(rows)
print("=== weapon ranking: 31 opponents each, identical chassis ===")
print(out.to_string(index=False))

print("\n=== by hands ===")
print(out.groupby("hands").agg(weapons=("weapon", "count"), mean_wr=("win_rate", "mean")).round(3).to_string())
print("\n=== by skill ===")
print(out.groupby("skill").agg(weapons=("weapon", "count"), mean_wr=("win_rate", "mean")).round(3).to_string())

def spearman(x, y):
    """Rank correlation without scipy: Pearson on the ranks."""
    return x.rank().corr(y.rank())


PREDICTORS = ("dps_seen", "raw_dps", "plate_dps", "per_swing", "ceiling", "floor", "swing_s")

print("\n=== which model predicts the ranking? (rank correlation with win rate) ===")
print("    dps_seen is measured; the rest are arithmetic off the weapon's own numbers.")
for col in PREDICTORS:
    print(f"  {col:<10} {spearman(out['win_rate'], out[col]):+.3f}")

melee = out[out.skill != "Archery"]
print("\n  melee only (archery runs a different tactic and is not comparable):")
for col in PREDICTORS:
    print(f"  {col:<10} {spearman(melee['win_rate'], melee[col]):+.3f}")

one = out[(out.hands == 1) & (out.skill != "Archery")]
print("\n  one-handed melee only (the shield held constant):")
for col in PREDICTORS:
    print(f"  {col:<10} {spearman(one['win_rate'], one[col]):+.3f}")
