"""What the policy chose in the field, from a trace.npz: the verbs by
group and by name, the state it chose them in, and per body kind.

    field_trace.py trace.npz
"""
import sys
from collections import Counter

import numpy as np

sys.path.insert(0, "C:/localdocs/ServUO-pub57/ml")
from uoduel.protocol import ACTIONS, OBS_INDEX as X  # noqa: E402

z = np.load(sys.argv[1], allow_pickle=True)
obs, act, agent, rew, done = z["obs"], z["action"], z["agent"], z["reward"], z["done"]
A = {n: i for i, n in enumerate(ACTIONS)}
STEP = np.array([[0, -1], [1, -1], [1, 0], [1, 1], [0, 1], [-1, 1], [-1, 0], [-1, -1]], dtype=np.float32)


def group(o, a):
    a = int(a)
    if a == A["approach"]:
        return "close"
    if a == A["retreat"]:
        return "open"
    if 1 <= a <= 8:
        d = float(o[[X["foe_dx_norm"], X["foe_dy_norm"]]] @ STEP[a - 1])
        return "close" if d > 0.02 else "open" if d < -0.02 else "lateral"
    if a == A["strafe"]:
        return "lateral"
    if a == A["attack"] or a == A["throw_explosion"] or A["cast_magic_arrow"] <= a <= A["cast_paralyze"] or a == A["release"]:
        return "offence"
    if a in (A["bandage_self"], A["drink_heal"], A["drink_cure"], A["drink_refresh"], A["meditate"], A["cast_magic_reflect"]) or A["cast_heal_self"] <= a <= A["cast_cure_self"]:
        return "recover"
    if a == 0:
        return "hold"
    if a >= A["bark_focus"]:
        return "bark"
    if a >= A["target_nearest"]:
        return "target"
    return "other"


kinds = np.array([str(n).split("/")[-1].split(":")[0] for n in agent])
print(f"decisions {len(act):,}; bodies {Counter(kinds)}; episodes ended {int(done.sum())}; mean reward per decision {rew.mean():+.4f}, per ended episode {rew.sum() / max(1, done.sum()):+.3f}")

for kind in sorted(set(kinds)):
    m = kinds == kind
    o, a = obs[m], act[m]
    g = Counter(group(o[i], a[i]) for i in range(len(a)))
    n = len(a)
    print(f"\n{kind}: {n:,} decisions, {len(set(agent[m]))} bodies")
    print("  groups: " + ", ".join(f"{k} {100.0 * v / n:.1f}%" for k, v in g.most_common()))
    names = Counter(ACTIONS[int(x)] for x in a)
    print("  verbs:  " + ", ".join(f"{k} {100.0 * v / n:.1f}%" for k, v in names.most_common(12)))
    print(f"  state:  self hp {o[:, X['self_hp_frac']].mean():.2f}, foe hp {o[:, X['foe_hp_frac']].mean():.2f}, "
          f"dist {o[:, X['foe_distance_norm']].mean() * 16:.1f} tiles, foe on me {o[:, X['foe_on_me']].mean() * 100:.0f}%, "
          f"allies {o[:, X['allies_alive_norm']].mean() * 7:.1f}, enemies {o[:, X['enemies_alive_norm']].mean() * 8:.1f}, "
          f"self speed {o[:, X['self_speed_norm']].mean():.2f}")
    near = o[:, X["foe_distance_norm"]] * 16 <= 2.0
    if near.any():
        gn = Counter(group(o[i], a[i]) for i in np.nonzero(near)[0])
        print(f"  within 2 tiles ({100.0 * near.mean():.0f}% of decisions): " + ", ".join(f"{k} {100.0 * v / near.sum():.1f}%" for k, v in gn.most_common()))
    # what an episode looked like: first and last self/foe hp
    ends = np.nonzero(done[m])[0]
    if len(ends):
        print(f"  at episode end: self hp {o[ends, X['self_hp_frac']].mean():.2f}, foe hp {o[ends, X['foe_hp_frac']].mean():.2f}, reward {rew[m][ends].mean():+.3f}")
