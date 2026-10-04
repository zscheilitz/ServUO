"""Protocol 17 smoke: what a trace says about the motive wire.

    smoke17_check.py trace.npz

The two new fields as observed (the pair dealt, constant through a fight),
the terminal rewards by their sign (at 1/0 a death pays nothing and a draw
minus one and a half, a win two), and the per-step rewards' scale.
"""
import sys
from collections import Counter

import numpy as np

sys.path.insert(0, "C:/localdocs/ServUO-pub57/ml")
from uoduel.protocol import ACTIONS, OBS_DIM, OBS_INDEX as X  # noqa: E402

z = np.load(sys.argv[1], allow_pickle=True)
obs, act, agent, reward, done = z["obs"], z["action"], z["agent"], z["reward"], z["done"]
print("keys:", z.files, " decisions:", len(act), " episodes:", int(done.sum()), " agents:", len(set(agent)),
      " obs width:", obs.shape[1], "(protocol", OBS_DIM, ")")

kill = obs[:, X["kill_norm"]]
surv = obs[:, X["survive_norm"]]
pairs = Counter((round(float(k), 2), round(float(s), 2)) for k, s in zip(kill, surv))
print("pairs observed (kill, survive):", dict(pairs.most_common(8)))
print(f"kill + survive = 1 on {np.mean(np.abs(kill + surv - 1.0) < 1e-6) * 100:.1f}% of decisions"
      f" (parked slots read 0/0: {np.mean((kill == 0) & (surv == 0)) * 100:.1f}%)")

term = reward[done]
print(f"terminal rewards: n {len(term)}, mean {term.mean():.3f}; by value:",
      dict(Counter(round(float(r), 2) for r in term).most_common(10)))
live = reward[~done]
print(f"step rewards: mean {live.mean():.4f}, min {live.min():.3f}, max {live.max():.3f}, "
      f"negative on {np.mean(live < 0) * 100:.0f}% of steps (the clock)")
