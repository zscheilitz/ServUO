"""The difficulty slider: one policy played worse on purpose, by a number.

Stockfish's skill level does not pick the n-th best move by rank. Below full
strength it searches the top few, adds noise to each score in proportion to
(20 - level) and the score's gap to the best, and takes the argmax of the
perturbed scores: a move a pawn worse is chosen far less often than one a
centipawn worse. The rank version ignores the gap, and here that is the
difference between stepping north instead of northeast and stepping north
instead of releasing the held flamestrike -- both rank two.

So the slider does the same with the policy's own logits, which are its
score gaps: the top n legal actions by logit, sampled at a temperature that
rises as the level falls (near-uniform over four at zero), and the choice
committed to for k decisions. The commitment is the lever that matters. A
decision is half a second; a wrong one corrected at the next tick reads as
a twitch, not a mistake. Held for a second or two it becomes the bandage a
beat late and the release after the foe stepped out, which is what a weaker
player looks like: slower and less accurate, not jittery.

Level ten is the trained distribution itself, sampled, not the argmax. The
first ladder measured the halberd at 1096 of 1500 on the argmax and 1203 at
level eight, 1164 at six, 1132 at four; sampled from the distribution it was
trained under it scored 1244. PPO trains a stochastic policy and the argmax
of it is a different, worse player for a melee body -- it walks into the
same stand-off every time. The bars keep the argmax (`evaluate.py` default)
because fifteen protocols of bars were measured that way; a body played in
the world is played at a level, and ten is its best.

None of this touches training. The level comes per agent from the shard
(RlAgent.Skill, set by a persona) or globally from the command line; the
intent is read off the unperturbed distribution, so the body still says what
it wants when its hands are clumsy. The table is a starting point; the
levels are what the bars measure them to be.
"""

from __future__ import annotations

import numpy as np
import torch

from .intent import readout

# The argmax, as a level: what the bars are measured on.
ARGMAX = -1

# level -> (top n, temperature, decisions committed); ten is the whole
# distribution at temperature one, uncommitted.
#
# Re-spaced after the first two ladders (t-rep1, t-rep2). The first table
# put (2, 1.0, 1), (3, 1.5, 2) and (4, 2.0, 2) at eight, six and four, and
# all three scored within noise of the top for the halberd and the archer
# (the mage lost fifty to seventy at the lower two); (4, 4.0, 3) cost a
# fifth to a quarter of the bar and (4, uniform, 4) half to three
# quarters. So the top half of the old table was one level wearing three
# names, and the bottom had nowhere to go. Now the measured points sit at
# eight, six, four and two, with a level between each, and one and zero
# widen the draw past four verbs and hold it longer -- unmeasured, and
# meant to be near-random.
LEVELS: dict[int, tuple[int, float, int]] = {
    10: (0, 1.0, 1),
    9: (2, 0.5, 1),
    8: (2, 1.0, 1),
    7: (3, 1.5, 2),
    6: (4, 2.0, 2),
    5: (4, 3.0, 3),
    4: (4, 4.0, 3),
    3: (4, 6.0, 4),
    2: (4, 1.0e6, 4),
    1: (6, 1.0e6, 5),
    0: (8, 1.0e6, 6),
}


def levels_for(spec: str, env, num_envs: int) -> np.ndarray:
    """A --skill argument to a level per slot: `argmax` (the bars'
    convention), `shard` (per agent, what the shard asks -- what a body in
    the world gets), or one level for every agent."""
    if spec == "shard":
        return env.skills.copy()
    if spec == "argmax":
        return np.full(num_envs, ARGMAX, dtype=np.int64)
    return np.full(num_envs, int(spec), dtype=np.int64)


class Driver:
    """Chooses actions for a batch of slots from one MaskablePPO, at a level
    per slot, and reads the intent and value beside them."""

    def __init__(self, model, num_envs: int, seed: int = 0, draw_value: float = -0.75):
        self.model = model
        self.rng = np.random.default_rng(seed)
        self.draw_value = draw_value
        self._held = np.zeros(num_envs, dtype=np.int64)
        self._left = np.zeros(num_envs, dtype=np.int64)

    def act(self, obs: np.ndarray, masks: np.ndarray, levels: np.ndarray):
        """Returns (actions, intents, values) for the batch."""
        policy = self.model.policy
        levels = np.asarray(levels)
        with torch.no_grad():
            obs_t, _ = policy.obs_to_tensor(obs)
            dist = policy.get_distribution(obs_t, action_masks=masks)
            logits = dist.distribution.logits.cpu().numpy()
            probs = dist.distribution.probs.cpu().numpy()
            values = policy.predict_values(obs_t).cpu().numpy().reshape(-1)
            sampled = dist.sample().cpu().numpy().reshape(-1) if np.any(levels == 10) else None

        actions = np.argmax(logits, axis=1)
        intents = readout(probs, obs, values, self.draw_value)

        for i in range(len(obs)):
            level = int(levels[i])
            if level < 0 or level > 10:
                self._left[i] = 0
                continue
            n, tau, k = LEVELS[level]
            if n == 0:
                actions[i] = sampled[i]
                self._left[i] = 0
                continue
            if self._left[i] > 0 and masks[i, self._held[i]]:
                actions[i] = self._held[i]
                self._left[i] -= 1
                continue
            top = np.argsort(logits[i])[::-1][:n]
            top = top[masks[i, top]]
            if len(top) == 0:
                top = np.array([0])
            z = logits[i, top] / tau
            z = z - z.max()
            p = np.exp(z)
            p /= p.sum()
            a = int(self.rng.choice(top, p=p))
            actions[i] = a
            self._held[i] = a
            self._left[i] = k - 1

        return actions, intents, values
