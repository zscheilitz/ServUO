"""A self-heal cast on a whole body: held and released when hurt (the T2A precast), or landed whole (waste)?
Per slot, after each self heal/gheal cast at hp > 0.95: within the next 8 decisions of that slot,
a hold_cast marks it held; a release (32) marks the landing, read with the hp then; no release but
mana down marks a landing on completion. Waste = landed (either way) with hp > 0.95 at the landing."""
import sys, numpy as np
sys.path.insert(0, "C:/localdocs/ServUO-pub57/ml")
from uoduel.protocol import OBS_FIELDS, ACTIONS
X = {n: i for i, n in enumerate(OBS_FIELDS)}; A = {n: i for i, n in enumerate(ACTIONS)}
d = np.load(sys.argv[1]); obs, act, slot, ep = d["obs"], d["action"], d["slot"], d["episode"]
hp = obs[:, X["self_hp_frac"]]; mana = obs[:, X["self_mana_frac"]]
casts = np.where(np.isin(act, [A["cast_heal_self"], A["cast_greater_heal_self"]]) & (hp > 0.95))[0]
held = landed_whole = landed_hurt = unknown = 0
for i in casts:
    j = i + 1; steps = 0; h = False; outcome = None
    while j < len(act) and steps < 8 and outcome is None:
        if slot[j] == slot[i] and ep[j] == ep[i]:
            steps += 1
            if act[j] == A["hold_cast"]: h = True
            elif act[j] == A["release"]: outcome = "whole" if hp[j] > 0.95 else "hurt"
            elif 18 <= act[j] <= 31 or act[j] >= 61: outcome = "recast"
            elif not h and mana[j] < mana[i] - 0.01 and steps >= 2: outcome = "whole" if hp[j] > 0.95 else "hurt"
        j += 1
    held += h
    if outcome == "whole": landed_whole += 1
    elif outcome == "hurt": landed_hurt += 1
    else: unknown += 1
n = len(casts)
print(f"self-heal casts on a whole body: {n}; held (hold_cast after) {held} ({100*held/max(1,n):.0f}%); "
      f"landed whole {landed_whole} ({100*landed_whole/max(1,n):.0f}%), landed hurt {landed_hurt} ({100*landed_hurt/max(1,n):.0f}%), unresolved {unknown}")
