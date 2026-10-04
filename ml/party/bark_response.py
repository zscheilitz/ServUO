"""What the barks were, and whether anybody answered them.

    bark_response.py trace.npz

From a sampled trace of party fights: how often each bark was said and in
what state the speaker was; and what a listener did in the decisions
after hearing one -- the share of closing, opening, mending and holding
verbs with a fresh bark in its ear against the same share with none.
"""
import sys
from collections import Counter

import numpy as np

sys.path.insert(0, "C:/localdocs/ServUO-pub57/ml")
from uoduel.protocol import ACTIONS, OBS_INDEX as X  # noqa: E402

z = np.load(sys.argv[1], allow_pickle=True)
obs, act, agent = z["obs"], z["action"], z["agent"]
A = {n: i for i, n in enumerate(ACTIONS)}
n = len(act)
fights = len(set(agent))
print(f"decisions {n:,}  agents {fights}")

# -- said
kinds = ("focus", "help", "back", "push")
said = Counter(ACTIONS[int(a)] for a in act if a >= A["bark_focus"])
print("barks said:", dict(said), f"-- {sum(said.values()) / max(1, fights):.2f} per agent-fight")
for k in kinds:
    m = act == A["bark_" + k]
    if m.any():
        print(f"  bark_{k:<6} n={int(m.sum()):5d}  speaker hp {obs[m, X['self_hp_frac']].mean():.2f}  foe hp {obs[m, X['foe_hp_frac']].mean():.2f}  "
              f"foe on me {obs[m, X['foe_on_me']].mean() * 100:.0f}%  enemies on me {(obs[m, X['enemies_on_me_norm']] * 4).mean():.2f}  "
              f"allies on foe {(obs[m, X['allies_on_foe_norm']] * 7).mean():.2f}  dist {obs[m, X['foe_distance_norm']].mean() * 16:.1f}")
targets = Counter(ACTIONS[int(a)] for a in act if A["target_nearest"] <= a <= A["target_attacker"])
print("target verbs:", dict(targets))

# -- heard
heard_any = sum(obs[:, X[f"bark0_{k}"]] for k in kinds) > 0
fresh = heard_any & (obs[:, X["bark0_age"]] < 0.3) & (obs[:, X["bark0_ally"]] > 0)
print(f"decisions with a bark in slot 0: {heard_any.mean() * 100:.1f}%; fresh (under 3 s) from an ally: {fresh.mean() * 100:.2f}%")

steps_toward = lambda o, a: None  # noqa: E731
STEP = np.array([[0, -1], [1, -1], [1, 0], [1, 1], [0, 1], [-1, 1], [-1, 0], [-1, -1]], dtype=np.float32)


def groups(o, a):
    """closing / opening / lateral / offence / recover / hold / bark / target, one-hot per decision."""
    out = np.zeros((len(a), 8), dtype=np.float32)
    bearing = o[:, [X["foe_dx_norm"], X["foe_dy_norm"]]]
    for i, act_i in enumerate(a):
        act_i = int(act_i)
        if act_i == A["approach"]:
            out[i, 0] = 1
        elif act_i == A["retreat"]:
            out[i, 1] = 1
        elif 1 <= act_i <= 8:
            d = float(bearing[i] @ STEP[act_i - 1])
            out[i, 0 if d > 0.02 else 1 if d < -0.02 else 2] = 1
        elif act_i == A["strafe"]:
            out[i, 2] = 1
        elif act_i == A["attack"] or act_i == A["throw_explosion"] or A["cast_magic_arrow"] <= act_i <= A["cast_paralyze"] or act_i == A["release"]:
            out[i, 3] = 1
        elif act_i in (A["bandage_self"], A["drink_heal"], A["drink_cure"], A["drink_refresh"], A["meditate"], A["cast_magic_reflect"]) or A["cast_heal_self"] <= act_i <= A["cast_cure_self"]:
            out[i, 4] = 1
        elif act_i == 0:
            out[i, 5] = 1
        elif act_i >= A["bark_focus"]:
            out[i, 6] = 1
        elif act_i >= A["target_nearest"]:
            out[i, 7] = 1
    return out


g = groups(obs, act)
names = ("close", "open", "lateral", "offence", "recover", "hold", "bark", "target")
base = ~heard_any
print(f"{'listener verbs':<28}" + "".join(f"{nm:>9}" for nm in names))
print(f"{'no bark heard':<28}" + "".join(f"{v * 100:8.1f}%" for v in g[base].mean(axis=0)))
for k in kinds:
    m = fresh & (obs[:, X[f"bark0_{k}"]] > 0)
    if m.sum() >= 50:
        print(f"{'fresh ' + k + ' from an ally':<28}" + "".join(f"{v * 100:8.1f}%" for v in g[m].mean(axis=0)) + f"   n={int(m.sum())}")
m = heard_any & (obs[:, X["bark0_ally"]] == 0) & (obs[:, X["bark0_age"]] < 0.3)
if m.sum() >= 50:
    print(f"{'fresh bark from an enemy':<28}" + "".join(f"{v * 100:8.1f}%" for v in g[m].mean(axis=0)) + f"   n={int(m.sum())}")

# a focus bark naming my foe vs not
m1 = fresh & (obs[:, X["bark0_focus"]] > 0) & (obs[:, X["bark0_on_my_foe"]] > 0)
m2 = fresh & (obs[:, X["bark0_focus"]] > 0) & (obs[:, X["bark0_on_my_foe"]] == 0)
for label, m in (("focus names my foe", m1), ("focus names another", m2)):
    if m.sum() >= 30:
        print(f"{label:<28}" + "".join(f"{v * 100:8.1f}%" for v in g[m].mean(axis=0)) + f"   n={int(m.sum())}")
