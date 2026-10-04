"""What an archer actually did, from a trace (protocol 18).

The three things the field complained of, each as a number a run can be
scored on rather than a story:

  range      how far a body with a bow stood from its foe when it acted.
             Closing on a strong melee foe shows up as a small mean and a
             large share of decisions inside two tiles.

  wasted     the share of decisions where the bow's shot was ready and the
             body stepped anyway. The shard will not loose an arrow until
             the body has stood for one step's delay, so a step taken on a
             ready shot is a shot given up -- "running between shots".

  handoff    of the decisions where the body was the one being attacked AND
             an ally who can hurt the foe from where it stands was on it,
             the share spent moving rather than standing. High is the
             wanted behaviour: keep the foe walking, let the squadmate
             shoot.

    python ml/world/archer_check.py trace-a.npz [trace-b.npz ...]
"""
import sys
import os

import numpy as np

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))

from uoduel.protocol import ACTIONS, OBS_INDEX as X  # noqa: E402

# The verbs that move the body: the eight compass steps, the approach and
# the retreat and the strafe. Everything else leaves the feet where they are.
STEP_VERBS = [a for a in ACTIONS
              if a.startswith("step_") or a in ("approach", "retreat", "strafe")]
STEP_IDS = {ACTIONS.index(a) for a in STEP_VERBS}


def rows(path):
    z = np.load(path)
    return z["obs"], z["action"]


def report(path):
    obs, act = rows(path)
    bow = obs[:, X["bow"]] > 0.5
    n = int(bow.sum())

    if n == 0:
        print(f"{os.path.basename(path)}: no decisions with a bow in hand")
        return

    o = obs[bow]
    a = act[bow]
    moved = np.isin(a, list(STEP_IDS))

    # foe_distance_norm is the distance to the foe over sixteen (protocol 1).
    dist = o[:, X["foe_distance_norm"]] * 16.0
    ready = o[:, X["shot_ready"]] > 0.99
    onme = o[:, X["foe_on_me"]] > 0.5
    mates = o[:, X["ranged_allies_on_foe"]] > 0.0

    wasted = moved & ready

    # The handoff is a difference, not a rate: a net that simply moves a lot
    # would score well on "moved while a mate was shooting". What matters is
    # whether the mate's presence CHANGES what it does when it is the one
    # being attacked.
    hunted = onme
    hand = hunted & mates
    alone = hunted & ~mates
    handoff = moved[hand].mean() if hand.any() else float("nan")
    handalone = moved[alone].mean() if alone.any() else float("nan")
    lift = handoff - handalone

    print(f"{os.path.basename(path)}: {n:,} decisions with a bow")
    print(f"  range     mean {dist.mean():5.2f} tiles, {100.0 * (dist <= 2).mean():4.1f}% inside two, "
          f"{100.0 * (dist >= 6).mean():4.1f}% at six or more")
    print(f"  wasted    {100.0 * wasted.mean():4.1f}% of decisions stepped on a ready shot "
          f"({100.0 * ready.mean():4.1f}% were ready)")
    print(f"  handoff   {100.0 * handoff:4.1f}% moved while attacked WITH a shooter on the foe "
          f"({int(hand.sum()):,}), {100.0 * handalone:4.1f}% WITHOUT one ({int(alone.sum()):,})"
          f"  ->  lift {100.0 * lift:+5.1f} points")
    print(f"  moving    {100.0 * moved.mean():4.1f}% of all its decisions")


def main():
    if len(sys.argv) < 2:
        print(__doc__)
        return 1

    for path in sys.argv[1:]:
        report(path)

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
