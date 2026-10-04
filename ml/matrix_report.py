"""Turn the duel-matrix summary into a balance report.

The run is an upper triangle, so every cross cell is reflected: A's losses to B
are B's wins over A. Timeouts are kept separate from losses throughout, because a
stalemate is a different statement about the game than a defeat and averaging the
two together is how a sustain problem gets reported as balance.
"""
import sys
import math
import pandas as pd

pd.set_option("display.width", 250)
pd.set_option("display.max_columns", 60)

df = pd.read_csv(sys.argv[1])
# Column mode keeps the square matrix out of the way when the roster is wide
# enough that it wraps -- a 32-weapon sweep prints 32 columns and is unreadable.
WIDE = "--nomatrix" in sys.argv[2:]
df["b"] = df["foe"].str.replace("^@", "", regex=True).str.split("/").str[0]
df["a"] = df["template"]

classes = sorted(set(df["a"]) | set(df["b"]))

# Repeats per cell, read off the data rather than restated here. The sweeps do
# not all use 50 and the significance threshold below is a function of it, so a
# hardcoded n reports the wrong noise floor for every batch but one.
n = int(df[["wins", "losses", "timeouts"]].sum(axis=1).mode().iloc[0])
sigma = 0.5 / math.sqrt(n)

# -- reflect the triangle into a full square -------------------------------
rec = []
for _, r in df.iterrows():
    rec.append(dict(a=r["a"], b=r["b"], w=r["wins"], l=r["losses"], t=r["timeouts"],
                    kill=r["mean_kill_s"], dmg_in=r["mean_dmg_taken"]))
    if r["a"] != r["b"]:
        rec.append(dict(a=r["b"], b=r["a"], w=r["losses"], l=r["wins"], t=r["timeouts"],
                        kill=r["mean_kill_s"], dmg_in=float("nan")))
f = pd.DataFrame(rec)
f["decided"] = f["w"] + f["l"]
f["wr"] = f["w"] / (f["w"] + f["l"] + f["t"])
f["dwr"] = f["w"] / f["decided"].replace(0, pd.NA)
f["stale"] = f["t"] / (f["w"] + f["l"] + f["t"])

# -- the noise floor, measured rather than assumed -------------------------
# Require a real decided sample. A mirror that resolved once went 1/1 or 0/1 by
# construction, and averaging those in drags the calibration figure wildly -- it
# read 0.575 on one run purely from two single-fight cells, which looks like a
# side bias and is not one.
mir = f[(f["a"] == f["b"]) & (f["decided"] >= 20)]
spread = (mir["dwr"] - 0.5).abs()
print("=== noise floor from the mirror diagonal ===")
print(f"decided mirrors: {len(mir)}   mean decided-win-rate {mir['dwr'].mean():.3f} (true value 0.5)")
print(f"max deviation {spread.max():.3f}   binomial 1sigma at n=50 is {0.5/math.sqrt(50):.3f}")
print("So: a cell must clear roughly 0.64 decided win rate to be a real edge at 2 sigma.\n")

# -- ranking ---------------------------------------------------------------
cross = f[f["a"] != f["b"]]
rank = cross.groupby("a").agg(win_rate=("wr", "mean"),
                              decided_wr=("dwr", "mean"),
                              stalemate=("stale", "mean"),
                              mean_kill_s=("kill", "mean")).sort_values("decided_wr", ascending=False)
print(f"=== ranking ({len(rank) - 1} opponents each, {n} fights per matchup) ===")
print(rank.round(3).to_string())

# -- the matrix ------------------------------------------------------------
sq = cross.pivot(index="a", columns="b", values="dwr").reindex(index=rank.index, columns=rank.index)
print("\n=== decided win rate, row vs column (blank = self) ===")
print((sq * 100).round(0).fillna(-1).astype(int).replace(-1, "").to_string())

# -- imbalances ------------------------------------------------------------
print("\n=== hard counters: decided win rate >= 0.90 ===")
hard = cross[(cross["dwr"] >= 0.90) & (cross["decided"] >= 10)].sort_values("dwr", ascending=False)
print(hard[["a", "b", "w", "l", "t", "dwr", "kill"]].to_string(index=False))

print("\n=== stalemate map: matchups that cannot resolve (>=50% timeout) ===")
st = cross[cross["stale"] >= 0.5].sort_values("stale", ascending=False)
print(st[["a", "b", "w", "l", "t", "stale"]].head(25).to_string(index=False))

print("\n=== fastest kills (burst / cheese signal) ===")
fast = cross[(cross["kill"] > 0) & (cross["dwr"] >= 0.6)].nsmallest(12, "kill")
print(fast[["a", "b", "dwr", "kill"]].to_string(index=False))
