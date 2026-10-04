"""The heal credit in a trace: after an ally cast (61-72), the reward over the next four decisions of
that body (the landing is one to four decisions on), split by the target's health at the cast --
hurt (< 0.9) against whole -- and against every other decision. The credit shows as a positive
mean after hurt-ally casts and nothing after whole ones."""
import sys, numpy as np
sys.path.insert(0, "C:/localdocs/ServUO-pub57/ml")
from uoduel.protocol import OBS_FIELDS, ACTIONS
X = {n: i for i, n in enumerate(OBS_FIELDS)}; A = {n: i for i, n in enumerate(ACTIONS)}
d = np.load(sys.argv[1]); obs, act, rew, slot, ep, done = d["obs"], d["action"], d["reward"], d["slot"], d["episode"], d["done"]
ally_hp = {k: obs[:, X[f"ally{k}_hp"]] for k in range(3)} if "ally0_hp" in X else None
hurt_any = obs[:, X["ally_hurt"]]
def target_hp(i):
    a = act[i]
    if a >= A["cast_heal_ally0"]:
        k = (a - A["cast_heal_ally0"]) % 3
        return ally_hp[k][i] if ally_hp else np.nan
    return 1.0 - hurt_any[i]  # the worst-hurt verbs: ally_hurt is the worst ally's missing share
def after(i, n=4):
    out = []; j = i + 1
    while j < len(act) and len(out) < n:
        if slot[j] == slot[i] and ep[j] == ep[i]:
            out.append(rew[j])
            if done[j]: break
        j += 1
    return out
ally = np.where((act >= A["cast_heal_ally"]) & (act <= A["cast_cure_ally2"]))[0]
groups = {"hurt ally (<0.9)": [], "whole ally": []}
for i in ally:
    hp = target_hp(i)
    if np.isnan(hp): continue
    r = after(i)
    if r: groups["hurt ally (<0.9)" if hp < 0.9 else "whole ally"].append(np.sum(r))
base = []
rng = np.random.default_rng(0)
for i in rng.choice(len(act), size=min(4000, len(act)), replace=False):
    if act[i] >= A["cast_heal_ally"]: continue
    r = after(i)
    if r: base.append(np.sum(r))
print(f"ally casts {len(ally)}; reward summed over the next four decisions:")
for k, v in groups.items():
    v = np.array(v); print(f"  after a cast on a {k:18s} n {len(v):5d}  mean {v.mean() if len(v) else float('nan'):+.3f}  positive {100*np.mean(v > 0.01) if len(v) else 0:.0f}%")
base = np.array(base); print(f"  after any other decision      n {len(base):5d}  mean {base.mean():+.3f}  positive {100*np.mean(base > 0.01):.0f}%")

# The cure credit: cures (self 31, worst-hurt ally 63, slot 70-72) by whether the target was poisoned at
# the cast, and the reward over the next four decisions.
cure_self = act == A["cast_cure_self"]
cure_ally = act == A["cast_cure_ally"]
cure_slot = (act >= A["cast_cure_ally0"]) & (act <= A["cast_cure_ally2"])
pois_self = obs[:, X["self_poisoned"]] > 0.5
pois_any = obs[:, X["ally_poisoned"]] > 0.5 if "ally_poisoned" in X else np.zeros(len(act), bool)
pois_slot = np.zeros(len(act), bool)
for k in range(3):
    f = f"ally{k}_poisoned"
    if f in X:
        pois_slot |= (act == A["cast_cure_ally0"] + k) & (obs[:, X[f]] > 0.5)
rows = [("cure self", cure_self, pois_self), ("cure ally (worst-hurt)", cure_ally, pois_any), ("cure ally by slot", cure_slot, pois_slot)]
print("cures: taken / on a poisoned target; reward over the next four decisions after a poisoned-target cure:")
for name, m, p in rows:
    idx = np.where(m)[0]
    pi = [i for i in idx if p[i]]
    r = [np.sum(after(i)) for i in pi if after(i)]
    print(f"  {name:24s} taken {len(idx):4d}  poisoned {len(pi):4d}  reward after mean {np.mean(r) if r else float('nan'):+.3f}  positive {100*np.mean(np.array(r) > 0.01) if r else 0:.0f}%")
