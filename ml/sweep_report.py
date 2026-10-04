"""Report a gauntlet sweep: one family of templates against a fixed set of foes.

Not the same shape as the class matrix and deliberately not run through the same
script. The matrix is a square with a mirror diagonal, so it can be reflected and
it calibrates itself. A gauntlet is a rectangle: every row meets the same
opponents, which makes row totals directly comparable -- the property the matrix
does not have -- but there is no mirror in it, so the noise floor has to come
from the binomial rather than from the data.
"""
import sys
import math

import pandas as pd

pd.set_option("display.width", 260)
pd.set_option("display.max_columns", 80)
pd.set_option("display.max_rows", 200)

df = pd.read_csv(sys.argv[1])
df["foe"] = df["foe"].str.replace("^@", "", regex=True).str.split("/").str[0]

# A row's identity is the template plus whatever else the batch varied. The pet
# ladder varies pet= on one template, so without it every row collapses to one.
df["row"] = df["template"]
if "pet" in df.columns and df["pet"].notna().any():
    df["row"] = df["template"] + df["pet"].fillna("").map(lambda p: "+" + p if p else " (alone)")

df["decided"] = df["wins"] + df["losses"]
df["dwr"] = df["wins"] / df["decided"].replace(0, pd.NA)
df["stale"] = df["timeouts"] / df["trials"]

n = int(df["trials"].mode().iloc[0])
sigma = 0.5 / math.sqrt(n)
print(f"{len(df)} cells, {n} fights each. Binomial 1 sigma at n={n} is {sigma:.3f}, "
      f"so a cell is a real edge past about {0.5 + 2 * sigma:.2f}.\n")

rank = df.groupby("row").agg(
    fights=("trials", "sum"),
    win_rate=("win_rate", "mean"),
    decided_wr=("dwr", "mean"),
    stalemate=("stale", "mean"),
    kill_s=("mean_kill_s", "mean"),
    dmg_taken=("mean_dmg_taken", "mean"),
).sort_values("decided_wr", ascending=False)
print("=== pooled over the whole gauntlet (same opponents every row) ===")
print(rank.round(3).to_string())

print("\n=== decided win rate per opponent ===")
cell = df.pivot_table(index="row", columns="foe", values="dwr").reindex(rank.index)
print((cell * 100).round(0).fillna(-1).astype(int).replace(-1, " -").to_string())

print("\n=== stalemate rate per opponent ===")
st = df.pivot_table(index="row", columns="foe", values="stale").reindex(rank.index)
print((st * 100).round(0).fillna(-1).astype(int).replace(-1, " -").to_string())
