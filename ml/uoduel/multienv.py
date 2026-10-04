"""One VecEnv across several shards.

Eight lab shards have so far meant eight seeds, not eight times the throughput:
a bridge takes one client, and a trainer spoke to one bridge. That is the right
shape for comparing reward knobs and the wrong one for a run that needs tens of
millions of steps, which a model covering more than one kit will.

This is composition rather than a new protocol. Each shard keeps its own
DuelVecEnv, with its own slot table, and this class lays them side by side:
shard k owns slots [k*w, (k+1)*w). Nothing about an individual bridge changes,
so a checkpoint, a batch file and a shard are all exactly as usable alone as
they were before.

The one thing worth getting right is the order of operations in a step. Every
shard is sent its actions before any shard is asked for its reply, so all of
them simulate at once and a step costs the slowest shard, not the sum of them.
Asking each in turn would serialise eight simulators behind one socket read and
give back most of what the fleet is for.

A role and its frozen partners (env.py) are handed to every shard alike: the
frozen policy is one object, shared, and asked once per shard per step.
"""

from __future__ import annotations

import numpy as np
from stable_baselines3.common.vec_env import VecEnv

from .env import DuelVecEnv


class MultiShardVecEnv(VecEnv):
    def __init__(self, ports: list[int], envs_per_shard: int = 60, host: str = "127.0.0.1",
                 role: str | None = None, frozen: dict | None = None, ready: dict | None = None):
        if not ports:
            raise ValueError("at least one bridge port is required")
        if len(set(ports)) != len(ports):
            # Two children on one bridge would not fail: the second connection
            # replaces the first, and half the slots go permanently quiet.
            raise ValueError(f"duplicate bridge ports: {ports}")

        self.shards = [DuelVecEnv(num_envs=envs_per_shard, host=host, port=p, role=role, frozen=frozen, ready=ready)
                       for p in ports]
        self.width = envs_per_shard

        first = self.shards[0]
        super().__init__(envs_per_shard * len(ports), first.observation_space, first.action_space)

    @property
    def frozen(self) -> dict:
        return self.shards[0].frozen

    @frozen.setter
    def frozen(self, value: dict) -> None:
        for shard in self.shards:
            shard.frozen = value

    def _split(self, flat: np.ndarray) -> list[np.ndarray]:
        return [flat[k * self.width:(k + 1) * self.width] for k in range(len(self.shards))]

    # -- VecEnv API --------------------------------------------------------

    def reset(self):
        return np.concatenate([s.reset() for s in self.shards], axis=0)

    def step_async(self, actions: np.ndarray) -> None:
        flat = np.asarray(actions, dtype=np.int64).reshape(self.num_envs)
        for shard, part in zip(self.shards, self._split(flat)):
            shard.step_async(part)

    def step_wait(self):
        # Send everywhere, then listen everywhere. See the module docstring.
        for shard in self.shards:
            shard._dispatch()

        obs, rewards, dones, infos = [], [], [], []
        for shard in self.shards:
            o, r, d, i = shard._ingest()
            obs.append(o)
            rewards.append(r)
            dones.append(d)
            infos.extend(i)

        return (np.concatenate(obs, axis=0), np.concatenate(rewards, axis=0),
                np.concatenate(dones, axis=0), infos)

    def action_masks(self) -> np.ndarray:
        return np.concatenate([s.action_masks() for s in self.shards], axis=0)

    def close(self) -> None:
        for shard in self.shards:
            shard.close()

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
