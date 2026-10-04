import sys, numpy as np
sys.path.insert(0, "C:/localdocs/ServUO-pub57/ml")
from uoduel.protocol import OBS_FIELDS, ACTIONS
X = {n: i for i, n in enumerate(OBS_FIELDS)}; A = {n: i for i, n in enumerate(ACTIONS)}
d = np.load(sys.argv[1]); obs, act = d["obs"], d["action"]
hp = obs[:, X["self_hp_frac"]]; k = np.round(obs[:, X["kill_norm"]], 1); s = np.round(obs[:, X["survive_norm"]], 1)
sh = np.isin(act, [A["cast_heal_self"], A["cast_greater_heal_self"]])
ally = np.isin(act, [i for n, i in A.items() if "_ally" in n])
hurt = obs[:, X["ally_hurt"]] > 0
print(f"{'pair':8s} {'decisions':>9s} {'self-heals':>10s} {'at>95%':>7s} {'rate@>95%':>9s} {'ally-heals':>10s} {'ally rate|hurt':>14s}")
for pk, ps in sorted(set(zip(k.tolist(), s.tolist()))):
    m = (k == pk) & (s == ps)
    w = m & (hp > 0.95)
    print(f"{pk:.1f}/{ps:.1f}  {m.sum():9d} {sh[m].sum():10d} {sh[w].sum():7d} {100*np.mean(sh[w]):8.2f}% {ally[m].sum():10d} {100*np.mean(ally[m & hurt]):13.2f}%")
