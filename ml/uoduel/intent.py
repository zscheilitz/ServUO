"""What the policy means, read off its own head.

The policy is an MLP with a categorical head and a value head; every tick it
computes a distribution over the fifty-three verbs and an estimate of how the
fight ends, and until protocol 15 the client kept the argmax and threw the
rest away. Grouping the distribution's mass by what the verbs do to the
range -- close, open, hold ground, hurt, mend -- and reading it beside the
value estimate gives a label for what the body is up to a tick before it
does it, which is what a bark layer needs: the bot that is about to run says
so as it turns.

It is a readout, not a learned signal, and honest for that reason: nothing
is optimised through it, so it cannot learn to bluff. The thresholds are
thresholds; trace.py records the label beside the action so they can be
checked against how fights actually end.

Nothing here reaches the foe's observation. A free channel between two
learners becomes a bluffing channel, and a human already reads warmode, a
run and a cast animation.
"""

from __future__ import annotations

import numpy as np

from .protocol import ACTION_INDEX as A
from .protocol import INTENTS, OBS_INDEX as X

# The eight step verbs, in protocol order (n, ne, e, se, s, sw, w, nw), as
# unit-ish vectors in the shard's screen frame: x east, y south.
STEP_VECTORS = np.array([[0, -1], [1, -1], [1, 0], [1, 1], [0, 1], [-1, 1], [-1, 0], [-1, -1]], dtype=np.float32)

INTENT = {name: i for i, name in enumerate(INTENTS)}

_HARM_CASTS = slice(A["cast_magic_arrow"], A["cast_paralyze"] + 1)   # 18..28
_SELF_CASTS = slice(A["cast_heal_self"], A["cast_cure_self"] + 1)     # 29..31
_ALLY_CASTS = slice(A["cast_heal_ally"], A["cast_cure_ally2"] + 1)    # 61..72, protocols 19 and 20
_POTIONS = slice(A["drink_heal"], A["drink_refresh"] + 1)             # 14..16
_STEPS = slice(A["step_n"], A["step_nw"] + 1)                         # 1..8


def masses(probs: np.ndarray, obs: np.ndarray) -> dict[str, np.ndarray]:
    """Probability mass by what the verb does, per row."""
    dx = obs[:, X["foe_dx_norm"]]
    dy = obs[:, X["foe_dy_norm"]]
    bearing = np.stack([dx, dy], axis=1)
    dots = bearing @ STEP_VECTORS.T                    # (n, 8): toward the foe > 0
    steps = probs[:, _STEPS]
    toward = (steps * (dots > 0.02)).sum(axis=1)
    away = (steps * (dots < -0.02)).sum(axis=1)
    aside = (steps * (np.abs(dots) <= 0.02)).sum(axis=1)

    held_harm = obs[:, X["held_harmful"]]
    release = probs[:, A["release"]]

    return {
        "close": probs[:, A["approach"]] + toward,
        "open": probs[:, A["retreat"]] + away,
        "lateral": probs[:, A["strafe"]] + aside,
        "offence": probs[:, A["attack"]] + probs[:, A["throw_explosion"]]
        + probs[:, _HARM_CASTS].sum(axis=1) + release * held_harm,
        "recover": probs[:, A["bandage_self"]] + probs[:, _POTIONS].sum(axis=1)
        + probs[:, _SELF_CASTS].sum(axis=1) + probs[:, _ALLY_CASTS].sum(axis=1) + probs[:, A["meditate"]]
        + probs[:, A["cast_magic_reflect"]] + release * (1.0 - held_harm),
        "hold": probs[:, A["hold"]],
    }


def readout(probs: np.ndarray, obs: np.ndarray, values: np.ndarray, draw_value: float = -0.75) -> np.ndarray:
    """One intent index per row.

    prep        the pre-fight window is open: buying, precasting
    recover     mending dominates: bandage, potion, heal, trance, reflect
    finish      pressing with the foe under thirty percent
    last_stand  pressing at under thirty percent itself, expecting to lose
    chase       closing on a foe that is opening the range
    press       closing or hurting, otherwise
    flee        opening the range and expecting worse than a draw
    kite        opening the range and expecting at least one
    hold        keeping its ground
    """
    m = masses(probs, obs)
    n = len(obs)
    aggressive = m["close"] + m["offence"]
    passive = m["hold"] + m["lateral"]
    stacked = np.stack([aggressive, m["open"], m["recover"], passive], axis=1)
    dominant = np.argmax(stacked, axis=1)       # 0 aggressive, 1 open, 2 recover, 3 passive

    foe_hp = obs[:, X["foe_hp_frac"]]
    self_hp = obs[:, X["self_hp_frac"]]
    opening = (obs[:, X["close_rate"]] < -0.1) & (obs[:, X["foe_move_rate"]] > 0.2)
    losing = values < draw_value

    out = np.full(n, INTENT["hold"], dtype=np.int64)
    out[dominant == 0] = INTENT["press"]
    out[(dominant == 0) & (m["close"] > m["offence"]) & opening] = INTENT["chase"]
    out[(dominant == 0) & (self_hp < 0.3) & losing] = INTENT["last_stand"]
    out[(dominant == 0) & (foe_hp < 0.3)] = INTENT["finish"]
    out[(dominant == 1) & ~losing] = INTENT["kite"]
    out[(dominant == 1) & losing] = INTENT["flee"]
    out[dominant == 2] = INTENT["recover"]
    out[obs[:, X["precast_left"]] > 0] = INTENT["prep"]
    return out
