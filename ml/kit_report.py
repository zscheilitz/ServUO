"""Price each skill kit against the control, per weapon.

    python ml/kit_report.py <CombatLabKits-summary.csv>

Every k-<Weapon>-<kit> template fights the same fifteen opponents, so a kit's row
is directly comparable to its own weapon's ctl row: same weapon, same gauntlet,
only four skill slots (and for some kits the stat line) different. The delta
column is that comparison and the z column is whether it is bigger than the
noise of two independent 450-fight samples.
"""
import math
import sys

import pandas as pd

pd.set_option("display.width", 220)
pd.set_option("display.max_rows", 200)

df = pd.read_csv(sys.argv[1])
df = df[df["template"].str.startswith("k-")]
parts = df["template"].str.split("-", n=2, expand=True)
df["weapon"] = parts[1]
df["kit"] = parts[2]
df["foe"] = df["foe"].str.replace("^@", "", regex=True).str.split("/").str[0]

if df["faults"].sum():
    bad = df[df["faults"] > 0]["template"].unique()
    print("!! faulted templates, not results: " + ", ".join(sorted(bad)) + "\n")

g = df.groupby(["weapon", "kit"]).agg(
    wins=("wins", "sum"), losses=("losses", "sum"), timeouts=("timeouts", "sum"),
    kill_s=("mean_kill_s", "mean"), potions=("mean_potions", "mean"),
    bandages=("mean_bandages", "mean"),
).reset_index()
g["decided"] = g["wins"] + g["losses"]
g["wr"] = g["wins"] / g["decided"]
g["stale"] = g["timeouts"] / (g["decided"] + g["timeouts"])

KIT_ORDER = ["ctl", "mag", "magi", "nomag", "nohl", "noprr", "pois", "mp",
             "actl", "amag", "amagi", "amagw"]
WEAPON_ORDER = ["WarHammer", "Halberd", "WarFork", "HammerPick", "Longsword", "Bow", "HeavyCrossbow"]

out = []
for w in WEAPON_ORDER:
    sub = g[g["weapon"] == w].set_index("kit")
    base = "ctl" if "ctl" in sub.index else "actl" if "actl" in sub.index else None
    if base is None:
        continue
    c = sub.loc[base]
    for k in KIT_ORDER:
        if k not in sub.index:
            continue
        r = sub.loc[k]
        d = r["wr"] - c["wr"]
        se = math.sqrt(r["wr"] * (1 - r["wr"]) / r["decided"] + c["wr"] * (1 - c["wr"]) / c["decided"])
        out.append(dict(weapon=w, kit=k, win_rate=round(r["wr"], 3),
                        delta=round(d, 3) if k != base else None,
                        z=round(d / se, 1) if k != base and se > 0 else None,
                        stale=round(r["stale"], 2), kill_s=round(r["kill_s"], 1),
                        potions=round(r["potions"], 1), bandages=round(r["bandages"], 2),
                        W=int(r["wins"]), L=int(r["losses"]), T=int(r["timeouts"])))
res = pd.DataFrame(out)
print("=== each kit against its own weapon's control, over the whole class roster ===")
print(res.to_string(index=False))

print("\n=== mean delta per kit across weapons (z >= 2 marked) ===")
summ = res[~res["kit"].isin(["ctl", "actl"])].groupby("kit").agg(mean_delta=("delta", "mean"),
                                                   weapons=("weapon", "count"),
                                                   significant=("z", lambda s: int((s.abs() >= 2).sum())))
print(summ.reindex([k for k in KIT_ORDER if k in summ.index]).round(3).to_string())

print("\n=== best kit per weapon ===")
best = res.loc[res.groupby("weapon")["win_rate"].idxmax()]
print(best[["weapon", "kit", "win_rate", "delta", "z"]].to_string(index=False))

print("\n=== per-opponent win rate, best kit vs ctl ===")
for w in WEAPON_ORDER:
    b = best[best["weapon"] == w]
    if b.empty:
        continue
    k = b.iloc[0]["kit"]
    sub = df[(df["weapon"] == w) & df["kit"].isin(["ctl", "actl", k])].copy()
    sub["wr"] = sub["wins"] / (sub["wins"] + sub["losses"]).replace(0, pd.NA)
    pv = sub.pivot_table(index="foe", columns="kit", values="wr")
    print("-- %s (best: %s)" % (w, k))
    print((pv * 100).round(0).T.to_string())
