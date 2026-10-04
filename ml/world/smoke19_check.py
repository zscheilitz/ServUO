"""Protocol 19 smoke: what a trace says about the ledger and the ally verbs.

    smoke19_check.py trace.npz

The five new fields as observed (their ranges, and how often an ally in
reach is hurt), the three ally verbs as taken (how often, and at what ally
health -- a heal on a whole ally is legal, so the split says whether the
net is choosing or the prior is), and the terminals as settled: a win paid
below the full 2k where allies fell, a loss charged below the full 2s
where enemies were killed.
"""
import sys
from collections import Counter

import numpy as np

sys.path.insert(0, "C:/localdocs/ServUO-pub57/ml")
from uoduel.protocol import ACTIONS, ACTION_INDEX as A, OBS_DIM, OBS_INDEX as X  # noqa: E402

z = np.load(sys.argv[1], allow_pickle=True)
obs, act, reward, done, agent = z["obs"], z["action"], z["reward"], z["done"], z["agent"]
print("decisions:", len(act), " episodes:", int(done.sum()), " agents:", len(set(agent)),
      " obs width:", obs.shape[1], "(protocol", OBS_DIM, ")")

names = ["ally_hurt", "ally_hurt_dist", "ally_poisoned", "allies_fallen", "enemies_fallen"]
for n in names:
    col = obs[:, X[n]]
    print(f"  {n:16s} min {col.min():.2f} max {col.max():.2f} mean {col.mean():.3f} nonzero {np.mean(col != 0) * 100:.1f}%")

in_reach = obs[:, X["ally_hurt_dist"]] < 1.0
hurt = obs[:, X["ally_hurt"]]
print(f"an ally in reach on {np.mean(in_reach) * 100:.1f}% of decisions; of those, hurt (>10% down) on "
      f"{np.mean(hurt[in_reach] > 0.1) * 100:.1f}%")

ally_verbs = [A["cast_heal_ally"], A["cast_greater_heal_ally"], A["cast_cure_ally"]]
taken = np.isin(act, ally_verbs)
print(f"ally verbs taken on {taken.sum()} decisions ({np.mean(taken) * 100:.2f}%):",
      {ACTIONS[a]: int((act == a).sum()) for a in ally_verbs})
if taken.any():
    h = hurt[taken]
    print(f"  ally health when taken: whole (<10% down) {np.mean(h < 0.1) * 100:.0f}%, "
          f"under half {np.mean(h > 0.5) * 100:.0f}%, mean down {h.mean():.2f}")
# Did the cast start? A creature's cast never fizzles, so the mana on the
# next decision of the same slot says whether the verb did anything.
slot = z["slot"]
mana = obs[:, X["self_mana_frac"]]
spent = 0
seen = 0
for i in np.where(taken)[0]:
    j = i + 1
    while j < len(act) and slot[j] != slot[i]:
        j += 1
    # Within four decisions, with no other cast verb taken between: the
    # mana goes at the landing (CheckSequence), not at the words.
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

# The terminal row's observation is a snapshot of a body that may be gone
# (zeros), so the episode's pair and its ledger are read off its last live
# row instead.
episode = z["episode"]
last = {}
for i in np.where(~done)[0]:
    last[(int(slot[i]), int(episode[i]))] = i
idx = np.where(done)[0]
src = np.array([last.get((int(slot[i]), int(episode[i])), i) for i in idx])
term = reward[idx]
tk = kill[src]
ts = surv[src]
fallen = obs[src, X["allies_fallen"]]
killed = obs[src, X["enemies_fallen"]]
print(f"terminals: n {len(term)}, mean {term.mean():.3f}; by value:",
      dict(Counter(round(float(r), 2) for r in term).most_common(12)))
# By pair: a canonical value (2k for a win, 2s for a loss, 2k times the
# draw's -0.75) is one nobody's ledger touched; anything else is a settled
# one. The terminal row also carries the last shaping credit, so a win can
# read above 2k.
for pair in sorted(set(zip(np.round(tk, 2), np.round(ts, 2)))):
    sel = (np.round(tk, 2) == pair[0]) & (np.round(ts, 2) == pair[1])
    if sel.sum() < 5:
        continue
    print(f"  {pair[0]:.1f}/{pair[1]:.1f}  n {sel.sum():4d}  ",
          dict(Counter(round(float(r), 2) for r in term[sel]).most_common(7)))
live = reward[~done]
print(f"step rewards: mean {live.mean():.4f}, min {live.min():.3f}, max {live.max():.3f}")
