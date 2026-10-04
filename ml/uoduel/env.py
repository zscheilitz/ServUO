"""SB3 VecEnv over the shard bridge.

The impedance mismatch is width. SB3 wants a fixed number of environments; the
shard has a varying number of live agents as trials start and finish. The fix is
not padding -- it is arithmetic: a duel is two agents, so running the lab at
Concurrency=N produces exactly 2N agents in steady state. Set num_envs to 2N and
the slots stay full, with padding only ever needed in the moments at the very
start and end of a batch.

Slots are assigned by agent id and freed on termination, which is exactly the
autoreset contract SB3 already expects: a slot reporting done=True is a finished
episode, and the next agent to land in that slot is the next episode.

Known approximation: when an agent terminates, the replacement has usually not
been created yet in the same exchange, so the observation returned alongside
done=True is the terminal one rather than the true first state of the next
episode. SB3 only uses that value to start the next rollout segment, and episodes
here run in the hundreds of steps, so one slightly stale reset observation per
episode is a rounding error. The terminal observation itself is passed through
info["terminal_observation"] correctly, which is the one that affects the
bootstrap.

Roles (protocol 14). Every agent the shard sends carries a role, `bot` or
`creature`. An env built with a role slots only that role's agents: those are
the learner's. Agents of any other role never get a slot and never reach the
rollout; they are driven here, from a frozen checkpoint given per role, or told
to hold when there is none (a scripted opponent needs nothing from us). That is
what keeps a mob-bashing win out of the player model's gradient and a lost
duel out of the creature model's: one run trains one side, and the other side
is a fixed opponent that happens to be a policy.
"""

from __future__ import annotations

import numpy as np
from gymnasium import spaces
from stable_baselines3.common.vec_env import VecEnv

from .client import BridgeClient
from .protocol import ACTION_DIM, OBS_DIM


class DuelVecEnv(VecEnv):
    def __init__(self, num_envs: int = 32, host: str = "127.0.0.1", port: int = 2595,
                 role: str | None = None, frozen: dict | None = None,
                 ready: dict | None = None):
        observation_space = spaces.Box(low=-1.0, high=1.0, shape=(OBS_DIM,), dtype=np.float32)
        action_space = spaces.Discrete(ACTION_DIM)
        super().__init__(num_envs, observation_space, action_space)

        self.client = BridgeClient(host=host, port=port, ready=ready)
        self._connected = False

        self._obs = np.zeros((num_envs, OBS_DIM), dtype=np.float32)
        self._masks = np.zeros((num_envs, ACTION_DIM), dtype=bool)
        self._masks[:, 0] = True  # hold is always legal

        # The difficulty level the shard asks for each slot's agent (protocol
        # 15), and what the driver wants sent back with the next actions: an
        # intent index and a value per slot, or nothing. Training never sets
        # them; the evaluator and the trace do (uoduel/skill.py).
        self.skills = np.full(num_envs, 10, dtype=np.int64)
        self._intents: np.ndarray | None = None
        self._values: np.ndarray | None = None

        # slot bookkeeping
        self._slot_of: dict[str, int] = {}
        self._agent_of: list[str | None] = [None] * num_envs
        self._order: list[str] = []          # agent ids in the shard's send order
        self._actions = np.zeros(num_envs, dtype=np.int64)

        # The role this env slots, or None for every agent; and the frozen
        # policies that drive the others, by role. A frozen policy is anything
        # with SB3's predict(obs, action_masks=, deterministic=).
        self.role = role or None
        self.frozen = dict(frozen or {})
        self._foreign: dict[str, tuple[np.ndarray, np.ndarray, str]] = {}   # id -> obs, mask, role

    # -- plumbing ----------------------------------------------------------

    def _ensure(self) -> None:
        if not self._connected:
            self.client.connect()
            self._connected = True

    def _free_slot(self) -> int | None:
        for i, a in enumerate(self._agent_of):
            if a is None:
                return i
        return None

    def _ingest(self):
        """Pull one exchange and fold it into the slot table."""
        batch = self.client.recv()
        self._order = [a.agent_id for a in batch]

        rewards = np.zeros(self.num_envs, dtype=np.float32)
        dones = np.zeros(self.num_envs, dtype=bool)
        infos: list[dict] = [{} for _ in range(self.num_envs)]
        finished: list[int] = []

        for a in batch:
            if self.role is not None and a.role != self.role:
                # Not ours to learn from. Kept for the dispatch, where its
                # frozen policy answers for it; forgotten once it is done.
                if a.done:
                    self._foreign.pop(a.agent_id, None)
                else:
                    self._foreign[a.agent_id] = (np.asarray(a.obs, dtype=np.float32),
                                                 np.asarray(a.mask, dtype=bool), a.role)
                continue

            slot = self._slot_of.get(a.agent_id)

            if slot is None:
                slot = self._free_slot()
                if slot is None:
                    # More agents than slots. Dropping is correct rather than
                    # growing: the extra fights still run, they just do not
                    # contribute gradient, and a silently resized VecEnv would
                    # corrupt the rollout buffer mid-batch.
                    continue
                self._slot_of[a.agent_id] = slot
                self._agent_of[slot] = a.agent_id

            self._obs[slot] = np.asarray(a.obs, dtype=np.float32)
            self._masks[slot] = np.asarray(a.mask, dtype=bool)
            self.skills[slot] = a.skill
            rewards[slot] = a.reward

            if a.done:
                dones[slot] = True
                infos[slot]["terminal_observation"] = self._obs[slot].copy()
                finished.append(slot)

        for slot in finished:
            aid = self._agent_of[slot]
            if aid is not None:
                self._slot_of.pop(aid, None)
            self._agent_of[slot] = None

        # An empty slot is parked, not left on its last agent's observation.
        # It used to keep the terminal vector with reward zero and done
        # false until the next agent landed, which the learner read as a
        # real transition: a state, an action sampled from a full
        # distribution, nothing back. In a duel batch that was a few slots
        # for a few steps; a party batch (protocol 16) mixes two-body and
        # sixteen-body trials, so a slot table wide enough for the largest
        # is mostly empty most of the time. Zeros with hold as the only
        # legal action give the policy nothing to learn from there -- one
        # verb, no gradient, no entropy -- and cost only the forward pass.
        for slot, aid in enumerate(self._agent_of):
            if aid is None:
                self._obs[slot] = 0.0
                self._masks[slot] = False
                self._masks[slot, 0] = True

        return self._obs.copy(), rewards, dones, infos

    def _foreign_actions(self) -> dict[str, int]:
        """One batched prediction per frozen role for the agents it drives this step."""
        out: dict[str, int] = {}
        by_role: dict[str, list[str]] = {}

        for aid in self._order:
            entry = self._foreign.get(aid)
            if entry is not None and entry[2] in self.frozen:
                by_role.setdefault(entry[2], []).append(aid)

        for role, ids in by_role.items():
            obs = np.stack([self._foreign[i][0] for i in ids])
            masks = np.stack([self._foreign[i][1] for i in ids])
            # Sampled, not argmax: the partner plays the distribution it was
            # trained under, which is the opponent the learner will meet.
            actions, _ = self.frozen[role].predict(obs, action_masks=masks, deterministic=False)
            for i, a in zip(ids, np.asarray(actions).reshape(-1)):
                out[i] = int(a)

        return out

    def set_intents(self, intents: np.ndarray | None, values: np.ndarray | None) -> None:
        """What to send back with the next step's actions, per slot."""
        self._intents = None if intents is None else np.asarray(intents, dtype=np.int64).reshape(self.num_envs)
        self._values = None if values is None else np.asarray(values, dtype=np.float64).reshape(self.num_envs)

    def _dispatch(self) -> None:
        """Send one action per agent, in the order the shard sent them."""
        foreign = self._foreign_actions() if self._foreign else {}
        out = []
        intents: list[int] | None = [] if self._intents is not None else None
        values: list[float] | None = [] if self._values is not None else None
        for aid in self._order:
            slot = self._slot_of.get(aid)
            # A finished or unslotted agent is told to hold; it is about to be
            # torn down and its action cannot matter. A foreign agent holds too
            # unless a frozen policy answers for it.
            out.append(int(self._actions[slot]) if slot is not None else foreign.get(aid, 0))
            # A frozen partner's intent is nobody's business here: none.
            if intents is not None:
                intents.append(int(self._intents[slot]) if slot is not None else 0)
            if values is not None:
                values.append(float(self._values[slot]) if slot is not None else 0.0)
        self.client.send(out, intents, values)

    # -- VecEnv API --------------------------------------------------------

    def reset(self):
        self._ensure()
        obs, _, _, _ = self._ingest()
        return obs

    def step_async(self, actions: np.ndarray) -> None:
        self._actions = np.asarray(actions, dtype=np.int64).reshape(self.num_envs)

    def step_wait(self):
        self._dispatch()
        return self._ingest()

    def action_masks(self) -> np.ndarray:
        return self._masks.copy()

    def close(self) -> None:
        self.client.close()
        self._connected = False

    # -- required by VecEnv, unused here -----------------------------------

    def get_attr(self, attr_name, indices=None):
        return [getattr(self, attr_name, None)] * self.num_envs

    def set_attr(self, attr_name, value, indices=None):
        raise NotImplementedError

    def env_method(self, method_name, *args, indices=None, **kwargs):
        if method_name == "action_masks":
            m = self.action_masks()
            return [m[i] for i in range(self.num_envs)]
        raise NotImplementedError(method_name)

    def env_is_wrapped(self, wrapper_class, indices=None):
        return [False] * self.num_envs
