"""Protocol 20 smoke: what a trace says about the slot verbs and the ledger.

    smoke20_check.py trace.npz

The eight new fields (protocol 19's five, protocol 20's three) as observed,
the twelve ally verbs as taken -- the three worst-hurt ones and the nine on
a named slot -- and on whom: for a slot verb, that slot's health as the
observation carried it, which is the whole point of naming the slot. Then
whether the casts landed (the mana goes at the landing), the pairs dealt,
and the terminals by pair: a non-canonical value is one the ledger settled.
"""
import sys
from collections import Counter

import numpy as np

sys.path.insert(0, "C:/localdocs/ServUO-pub57/ml")
from uoduel.protocol import ACTIONS, ACTION_INDEX as A, OBS_DIM, OBS_INDEX as X  # noqa: E402

z = np.load(sys.argv[1], allow_pickle=True)
obs, act, reward, done, agent, slot, episode = (z[k] for k in ("obs", "action", "reward", "done", "agent", "slot", "episode"))
print("decisions:", len(act), " episodes:", int(done.sum()), " agents:", len(set(agent)),
      " obs width:", obs.shape[1], "(protocol", OBS_DIM, ")")

for n in ["ally_hurt", "ally_hurt_dist", "ally_poisoned", "allies_fallen", "enemies_fallen",
          "ally0_poisoned", "ally1_poisoned", "ally2_poisoned"]:
    col = obs[:, X[n]]
    print(f"  {n:16s} min {col.min():.2f} max {col.max():.2f} mean {col.mean():.3f} nonzero {np.mean(col != 0) * 100:.1f}%")

present = [obs[:, X[f"ally{k}_present"]] > 0.5 for k in range(3)]
print("slots filled: " + ", ".join(f"slot {k} {np.mean(p) * 100:.0f}%" for k, p in enumerate(present)))

rule_verbs = [A["cast_heal_ally"], A["cast_greater_heal_ally"], A["cast_cure_ally"]]
slot_verbs = list(range(A["cast_heal_ally0"], A["cast_cure_ally2"] + 1))
taken_rule = np.isin(act, rule_verbs)
taken_slot = np.isin(act, slot_verbs)
print(f"worst-hurt verbs taken on {taken_rule.sum()} decisions ({np.mean(taken_rule) * 100:.2f}%):",
      {ACTIONS[a]: int((act == a).sum()) for a in rule_verbs})
print(f"slot verbs taken on {taken_slot.sum()} decisions ({np.mean(taken_slot) * 100:.2f}%):",
      {ACTIONS[a]: int((act == a).sum()) for a in slot_verbs if (act == a).sum() > 0})
if taken_slot.any():
    idx = np.where(taken_slot)[0]
    k = (act[idx] - A["cast_heal_ally0"]) % 3
    hp = np.array([obs[i, X[f"ally{kk}_hp"]] for i, kk in zip(idx, k)])
    print(f"  the named slot's health when taken: whole (>90%) {np.mean(hp > 0.9) * 100:.0f}%, "
          f"under half {np.mean(hp < 0.5) * 100:.0f}%, mean {hp.mean():.2f}")
    # Was the named slot the worst-hurt of the three? The rule verb would
    # have picked that one; a slot verb that picks another is the net
    # choosing.
    worst = np.array([min(obs[i, X[f"ally{j}_hp"]] if obs[i, X[f"ally{j}_present"]] > 0.5 else 9.0 for j in range(3)) for i in idx])
    print(f"  named the worst-hurt slot on {np.mean(hp <= worst + 1e-6) * 100:.0f}% of them")

taken = taken_rule | taken_slot
mana = obs[:, X["self_mana_frac"]]
spent = seen = 0
for i in np.where(taken)[0]:
    j = i + 1
    steps = 0
    landed = False
    clean = True
    while j < len(act) and steps < 4 and clean and not landed:
        if slot[j] == slot[i]:
            steps += 1
            if mana[j] < mana[i] - 0.01:
                landed = True
            elif 18 <= act[j] <= 31 or act[j] == 52 or act[j] >= 61:
                clean = False
        j += 1
    if not done[i] and clean and steps > 0:
        seen += 1
        spent += landed
if seen:
    print(f"  landed (mana down within four decisions, no other cast between): {spent} of {seen} ({100.0 * spent / seen:.0f}%)")
self_heals = np.isin(act, [A["cast_heal_self"], A["cast_greater_heal_self"]])
self_hp = obs[:, X["self_hp_frac"]]
if self_heals.any():
    print(f"self heals taken on {self_heals.sum()} decisions; at full health (>95%) {np.mean(self_hp[self_heals] > 0.95) * 100:.0f}%")

kill = obs[:, X["kill_norm"]]
surv = obs[:, X["survive_norm"]]
pairs = Counter((round(float(k), 2), round(float(s), 2)) for k, s in zip(kill, surv))
print("pairs observed (kill, survive):", dict(pairs.most_common(8)))

last = {}
for i in np.where(~done)[0]:
    last[(int(slot[i]), int(episode[i]))] = i
idx = np.where(done)[0]
src = np.array([last.get((int(slot[i]), int(episode[i])), i) for i in idx])
term = reward[idx]
tk = np.round(kill[src], 2)
ts = np.round(surv[src], 2)
print(f"terminals: n {len(term)}, mean {term.mean():.3f}; by value:",
      dict(Counter(round(float(r), 2) for r in term).most_common(12)))
for pair in sorted(set(zip(tk, ts))):
    sel = (tk == pair[0]) & (ts == pair[1])
    if sel.sum() >= 5:
        print(f"  {pair[0]:.1f}/{pair[1]:.1f}  n {sel.sum():4d}  ", dict(Counter(round(float(r), 2) for r in term[sel]).most_common(7)))
live = reward[~done]
print(f"step rewards: mean {live.mean():.4f}, min {live.min():.3f}, max {live.max():.3f}")
