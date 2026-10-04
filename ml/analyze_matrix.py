"""Read a CombatLab duel-matrix summary and check it before believing it."""
import sys
import pandas as pd

pd.set_option("display.width", 200)
pd.set_option("display.max_columns", 50)

path = sys.argv[1]
df = pd.read_csv(path)
df["foe_t"] = df["foe"].str.replace("^@", "", regex=True).str.split("/").str[0]
df["a"] = df["template"]
df["b"] = df["foe_t"]

print(f"cells={len(df)}  trials={df['trials'].sum()}  faults={df['faults'].sum()}")
print(f"win_rate range: {df['win_rate'].min():.3f} .. {df['win_rate'].max():.3f}")

print("\n=== SANITY 1: classes that never deal damage (as side A) ===")
out = df.groupby("a").agg(dps_out=("mean_dps_out", "mean"),
                          dps_in=("mean_dps_in", "mean"),
                          win=("win_rate", "mean")).sort_values("dps_out")
print(out.round(3).to_string())

print("\n=== SANITY 2: mirror diagonal (true win rate is 0.5 by construction) ===")
m = df[df["group"] == "mirror"][["a", "trials", "wins", "losses", "timeouts",
                                 "win_rate", "mean_kill_s", "mean_dps_out"]]
print(m.sort_values("win_rate").to_string(index=False))

print("\n=== SANITY 3: outcome mix overall ===")
tot = df[["wins", "losses", "timeouts", "faults"]].sum()
print((tot / tot.sum()).round(3).to_string())
