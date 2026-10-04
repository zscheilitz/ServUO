"""Protocol 16 smoke: what a trace says about the party wire.

    smoke16_check.py trace.npz

Reports the party fields as observed (allies and enemies seen, barks heard),
the party verbs as chosen, and how the episodes ended, by body.
"""
import sys
from collections import Counter

import numpy as np

sys.path.insert(0, "C:/localdocs/ServUO-pub57/ml")
from uoduel.protocol import ACTIONS, OBS_INDEX as X  # noqa: E402

z = np.load(sys.argv[1], allow_pickle=True)
obs, act, agent, reward, done = z["obs"], z["action"], z["agent"], z["reward"], z["done"]
print("keys:", z.files, " decisions:", len(act), " episodes:", int(done.sum()), " agents:", len(set(agent)))

A = {n: i for i, n in enumerate(ACTIONS)}
party = act >= A["target_nearest"]
c = Counter(ACTIONS[int(a)] for a in act[party])
print("party verbs chosen:", dict(c) if c else "none", f"({party.mean() * 100:.2f}% of decisions)")

allies = obs[:, X["allies_alive_norm"]] * 7
enemies = obs[:, X["enemies_alive_norm"]] * 8
print(f"allies alive: mean {allies.mean():.2f}, max {allies.max():.0f}; decisions with an ally {(allies > 0).mean() * 100:.0f}%")
print(f"enemies alive: mean {enemies.mean():.2f}, max {enemies.max():.0f}; decisions with more than one enemy {(enemies > 1).mean() * 100:.0f}%")
print(f"enemies on me: mean {(obs[:, X['enemies_on_me_norm']] * 4).mean():.2f}; allies on my foe: mean {(obs[:, X['allies_on_foe_norm']] * 7).mean():.2f}")
print(f"foe on me {obs[:, X['foe_on_me']].mean() * 100:.0f}%, foe on ally {obs[:, X['foe_on_ally']].mean() * 100:.0f}%")

for k in range(3):
    p = obs[:, X[f"ally{k}_present"]]
    print(f"ally{k}: present {p.mean() * 100:.0f}%, hp mean {obs[p > 0, X[f'ally{k}_hp']].mean() if (p > 0).any() else 0:.2f}, "
          f"under attack {obs[p > 0, X[f'ally{k}_under_attack']].mean() * 100 if (p > 0).any() else 0:.0f}%, "
          f"caster {obs[p > 0, X[f'ally{k}_caster']].mean() * 100 if (p > 0).any() else 0:.0f}%")
for k in range(3):
    p = obs[:, X[f"enemy{k}_present"]]
    print(f"enemy{k}: present {p.mean() * 100:.0f}%, hp mean {obs[p > 0, X[f'enemy{k}_hp']].mean() if (p > 0).any() else 0:.2f}, "
          f"on me {obs[p > 0, X[f'enemy{k}_on_me']].mean() * 100 if (p > 0).any() else 0:.0f}%, "
          f"casting {obs[p > 0, X[f'enemy{k}_casting']].mean() * 100 if (p > 0).any() else 0:.0f}%")

kinds = ("focus", "help", "back", "push")
heard = sum(obs[:, X[f"bark0_{kk}"]] for kk in kinds)
print(f"a bark in slot 0: {heard.mean() * 100:.1f}% of decisions; kinds "
      + ", ".join(f"{kk} {obs[:, X[f'bark0_{kk}']].mean() * 100:.2f}%" for kk in kinds)
      + f"; from an ally {obs[heard > 0, X['bark0_ally']].mean() * 100 if (heard > 0).any() else 0:.0f}%"
      + f"; names my foe {obs[heard > 0, X['bark0_on_my_foe']].mean() * 100 if (heard > 0).any() else 0:.0f}%"
      + f"; age mean {obs[heard > 0, X['bark0_age']].mean() if (heard > 0).any() else 0:.2f}")

# endings by body: terminal reward on the done step
ends = Counter()
for i in np.nonzero(done)[0]:
    a = agent[i]
    t = a.split("/", 1)[1] if "/" in a else a
    r = float(reward[i])
    kind = "win" if r > 0.5 else "loss" if r < -0.9 else "draw/escape"
    ends[(t, kind)] += 1
for (t, kind), n in sorted(ends.items()):
    print(f"  {t:<24} {kind:<12} {n}")

# a party episode: agents with an ally at their first decision
first = {}
for i, a in enumerate(agent):
    first.setdefault(a, i)
in_party = [a for a, i in first.items() if allies[i] > 0]
print(f"agents that started with an ally: {len(in_party)} of {len(first)}")
