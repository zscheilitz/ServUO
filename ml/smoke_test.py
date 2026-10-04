"""Prove the bridge end to end with a random masked policy.

Not a training run. This answers three questions that have to be settled before
any learning code is worth writing: does the wire format survive a real fight,
does the mask ever close completely, and do episodes actually terminate.
"""

from __future__ import annotations

import argparse
import collections
import random
import sys
import time

sys.path.insert(0, "ml")

from uoduel.client import BridgeClient
from uoduel.protocol import ACTION_INDEX, ACTIONS, OBS_FIELDS, OBS_INDEX


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--steps", type=int, default=400)
    ap.add_argument("--port", type=int, default=2595)
    ap.add_argument("--policy", choices=("random", "greedy"), default="random")
    args = ap.parse_args()

    dist_i = OBS_INDEX["foe_distance_norm"]
    approach = ACTION_INDEX["approach"]
    attack = ACTION_INDEX["attack"]

    def choose(a) -> int:
        """Random is the wire test; greedy is the reward test.

        A uniform policy walks the duellists apart and never trades damage, so it
        proves the transport while leaving the reward path at exactly zero -- and
        a reward channel that is silently broken looks identical to one that is
        simply never exercised. Close and swing, and any non-zero total confirms
        damage is being observed and credited.
        """
        if args.policy == "random":
            return random.choice([i for i, ok in enumerate(a.mask) if ok])

        far = a.obs[dist_i] * 16.0 > 1.0

        if far and a.mask[approach]:
            return approach
        if a.mask[attack]:
            return attack

        return 0

    taken: collections.Counter[str] = collections.Counter()
    episodes = 0
    total_reward = 0.0
    agents_seen = 0
    agent_steps = [0]
    abs_reward = [0.0, 0.0, 0.0]
    nonzero = [0]
    obs_lo = [float("inf")] * len(OBS_FIELDS)
    obs_hi = [float("-inf")] * len(OBS_FIELDS)

    t0 = [None]

    with BridgeClient(port=args.port) as c:
        print(f"connected; protocol handshake ok, {len(OBS_FIELDS)} obs fields")

        for step in range(args.steps):
            batch = c.recv()

            if not batch:
                c.send([])
                continue

            # Clock starts on the first step that actually has agents, so the
            # idle wait for the batch to be queued is not counted as throughput.
            if t0[0] is None:
                t0[0] = time.perf_counter()
            agent_steps[0] += len(batch)
            agents_seen = max(agents_seen, len(batch))
            actions = []

            for a in batch:
                legal = [i for i, ok in enumerate(a.mask) if ok]
                # The shard guarantees index 0 is always legal, so an empty list
                # here is a bug on the shard side, not a situation to handle.
                assert legal, f"agent {a.agent_id} had a fully closed mask"

                pick = choose(a)
                actions.append(pick)
                taken[ACTIONS[pick]] += 1

                total_reward += a.reward
                abs_reward[0] += abs(a.reward)
                if a.reward < abs_reward[1]: abs_reward[1] = a.reward
                if a.reward > abs_reward[2]: abs_reward[2] = a.reward
                if a.reward: nonzero[0] += 1
                episodes += int(a.done)

                for i, v in enumerate(a.obs):
                    obs_lo[i] = min(obs_lo[i], v)
                    obs_hi[i] = max(obs_hi[i], v)

            c.send(actions)

            if step % 100 == 0:
                print(f"step {step:5d}  agents {len(batch):3d}  episodes {episodes:4d}")

    print(f"\nsteps {args.steps}  max concurrent agents {agents_seen}  "
          f"terminations {episodes}  summed reward {total_reward:.4f}")
    print(f"per-agent reward: sum|r| {abs_reward[0]:.2f}  min {abs_reward[1]:.4f}  "
          f"max {abs_reward[2]:.4f}  non-zero steps {nonzero[0]}")

    print("\ntop actions actually taken:")
    for name, n in taken.most_common(12):
        print(f"  {name:24s} {n}")

    dead = [OBS_FIELDS[i] for i in range(len(OBS_FIELDS))
            if obs_lo[i] == obs_hi[i] and obs_lo[i] in (0.0, float("inf"))]
    print(f"\nobservation fields that never varied ({len(dead)}):")
    print("  " + (", ".join(dead) if dead else "(none)"))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
