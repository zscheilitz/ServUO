"""Record what a policy does, decision by decision.

The batch summary says who won and how much damage moved. It cannot say *how*:
one checkpoint takes half the melee damage of seven others trained the same way,
from almost the same mean distance, and nothing in a per-fight average can show
a tactic that lives in the timing between two swings.

This runs a checkpoint exactly as evaluate.py does and writes every observation,
mask and chosen action to an .npz, tagged with the environment slot and an
episode counter so fights can be pulled apart again afterwards. With --role only
that side is traced; --frozen role=path drives the other. Protocol 15 adds the
intent read off the distribution, the value estimate and the level each
decision was played at, so the readout can be checked against how the fight
went.
"""

from __future__ import annotations

import argparse
import sys

import numpy as np

sys.path.insert(0, "ml")

from uoduel.env import DuelVecEnv
from uoduel.frozen import load_frozen, load_grown, parse_frozen
from uoduel.skill import Driver, levels_for


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--model", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--steps", type=int, default=400_000)
    ap.add_argument("--num-envs", type=int, default=60)
    ap.add_argument("--port", type=int, default=2595)
    ap.add_argument("--role", default="", help="bot or creature: the side this checkpoint plays (default: every agent)")
    ap.add_argument("--frozen", action="append", default=[], help="role=path, the checkpoint that plays the other side")
    ap.add_argument("--skill", default="argmax",
                    help="argmax (the bars' convention), shard (per agent, what the shard asks), or a level 0-10 for every agent; 10 is the trained distribution")
    ap.add_argument("--repertoire", default="", help="comma list of the repertoire flags on (default: all)")
    ap.add_argument("--motive", default="", help="k/s, the kill/survive pair dealt to every agent (protocol 17; default: the shard's, 0.5/0.5 on a lab)")
    ap.add_argument("--seed", type=int, default=0)
    ap.add_argument("--seconds", type=float, default=0.0, help="wall seconds to trace for (0: until --steps)")
    args = ap.parse_args()

    env = DuelVecEnv(num_envs=args.num_envs, port=args.port, role=args.role or None,
                     ready={"repertoire": args.repertoire, "motive_deal": (args.motive + ":1") if args.motive else ""})
    env.frozen = load_frozen(parse_frozen(args.frozen), env)
    model = load_grown(args.model, env)
    driver = Driver(model, args.num_envs, seed=args.seed)

    obs = env.reset()
    episode = np.zeros(args.num_envs, dtype=np.int64)
    O, A, S, E, D, R, N, I, V, K = [], [], [], [], [], [], [], [], [], []

    import time
    t0 = time.time()

    try:
        for _ in range(args.steps // args.num_envs):
            if args.seconds and time.time() - t0 > args.seconds:
                break

            masks = env.action_masks()
            levels = levels_for(args.skill, env, args.num_envs)
            actions, intents, values = driver.act(obs, masks, levels)
            env.set_intents(intents, values)

            # Only slots holding a live agent. An empty slot still carries its
            # last occupant's observation, and recording it would invent
            # decisions nobody made.
            live = np.array([a is not None for a in env._agent_of])
            # The agent ids, taken before the step clears the slots that
            # finish on it. The shard puts the body's template on the id
            # (RlTactic.NextId), which is how a build is known to be a build.
            names = np.array([a or "" for a in env._agent_of], dtype=object)

            try:
                nxt, rewards, dones, _ = env.step(actions)
            except TimeoutError:
                break

            idx = np.nonzero(live)[0]
            O.append(obs[idx]); A.append(actions[idx]); S.append(idx)
            E.append(episode[idx].copy()); D.append(dones[idx]); R.append(rewards[idx])
            N.append(names[idx]); I.append(intents[idx]); V.append(values[idx]); K.append(levels[idx])

            episode[dones] += 1
            obs = nxt
    finally:
        env.close()

    np.savez_compressed(args.out, obs=np.concatenate(O), action=np.concatenate(A),
                        slot=np.concatenate(S), episode=np.concatenate(E),
                        done=np.concatenate(D), reward=np.concatenate(R),
                        agent=np.concatenate(N).astype(str),
                        intent=np.concatenate(I), value=np.concatenate(V), skill=np.concatenate(K))
    print(f"traced {sum(len(a) for a in A):,} decisions to {args.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
