"""Run a trained policy and let the shard score it.

The training callback's "win-ish" is return > 0, which counts a favourable
timeout the same as a kill. That is fine as a progress signal and useless as a
result, so evaluation reads the shard's own Win/Loss/Timeout column instead --
the same accounting the scripted-tactic baseline was measured with, which is what
makes the two comparable.

Deterministic by default: the question at evaluation time is what the policy
believes, not how wide its distribution is.

With --role the checkpoint plays one side only, and --frozen role=path names
the checkpoint that plays the other (uoduel/frozen.py): the cross-tables of the
split models, a PvP body against a creature model, are one evaluator holding
both.

Protocol 15: --skill plays every agent at one level of the difficulty slider
(uoduel/skill.py; the default is whatever the shard asks per agent, ten unless
a persona says otherwise), --repertoire fixes the verbs the shard deals every
agent, and the intent readout goes back with every action either way.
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
    ap.add_argument("--steps", type=int, default=400_000)
    ap.add_argument("--num-envs", type=int, default=128)
    ap.add_argument("--port", type=int, default=2595)
    ap.add_argument("--stochastic", action="store_true", help="the same as --skill 10: sampled from the trained distribution")
    ap.add_argument("--role", default="", help="bot or creature: the side this checkpoint plays (default: every agent)")
    ap.add_argument("--frozen", action="append", default=[], help="role=path, the checkpoint that plays the other side")
    ap.add_argument("--skill", default="argmax",
                    help="argmax (the bars' convention), shard (per agent, what the shard asks), or a level 0-10 for every agent; 10 is the trained distribution")
    ap.add_argument("--repertoire", default="", help="comma list of the repertoire flags on (default: all)")
    ap.add_argument("--motive", default="", help="k/s, the kill/survive pair dealt to every agent (protocol 17; default: the shard's, 0.5/0.5 on a lab)")
    ap.add_argument("--seed", type=int, default=0)
    args = ap.parse_args()

    env = DuelVecEnv(num_envs=args.num_envs, port=args.port, role=args.role or None,
                     ready={"repertoire": args.repertoire, "motive_deal": (args.motive + ":1") if args.motive else ""})
    env.frozen = load_frozen(parse_frozen(args.frozen), env)
    model = load_grown(args.model, env)
    driver = Driver(model, args.num_envs, seed=args.seed)
    skill = "10" if args.stochastic else args.skill

    obs = env.reset()
    done_count = 0

    try:
        for step in range(args.steps // args.num_envs):
            masks = env.action_masks()
            levels = levels_for(skill, env, args.num_envs)
            actions, intents, values = driver.act(obs, masks, levels)
            env.set_intents(intents, values)
            try:
                obs, rewards, dones, _ = env.step(actions)
            except TimeoutError:
                # The batch drained and the shard has nothing more to send. That
                # is the normal end of an evaluation, not a failure -- the summary
                # CSV is already written. A closed connection still raises.
                print(f"bridge idle after {done_count} episodes; batch finished", flush=True)
                break
            done_count += int(dones.sum())

            if step % 200 == 0:
                print(f"step {step * args.num_envs:8d}  episodes {done_count:6d}", flush=True)
    finally:
        env.close()

    print(f"\ndone: {done_count} episodes. Read the batch summary CSV for outcomes.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
