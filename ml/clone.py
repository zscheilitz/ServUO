"""Behaviour cloning: learn the scripted tactics by supervised learning.

Collect (observation, expert action) pairs from a demonstrator batch, fit the
policy network on them with cross-entropy, and save a checkpoint that train_ppo
can warm-start from. No reward, no exploration, no environment interaction on
the learner's part -- this is a classifier.

Why this exists: 12M steps of PPO reached 17 wins per 500 on the melee ladder
where the scripted tactic gets 140, and the residual gap is positional -- the
policy holds 1.56 tiles against the script's 1.14 on a reach-1 weapon, so many
of its swings never land. Holding a half-tile line is hard to find by sampling a
32-way distribution and easy to copy from something already doing it.

Two limits worth stating up front. Cloning cannot beat its demonstrator, so this
is a starting point and not the deliverable. And it suffers distribution shift:
the clone makes one small error, reaches a state the expert never visited, and
has nothing to say about it. The fix is DAgger -- run the clone, ask the expert
what it would have done in the states the clone actually reached, add those and
refit. That is unusually cheap here because the expert is a function we can call
on any state, unlike recorded human play.
"""

from __future__ import annotations

import argparse
import os
import sys

import numpy as np
import torch
from torch import nn

sys.path.insert(0, "ml")

from sb3_contrib import MaskablePPO
from sb3_contrib.common.maskable.policies import MaskableActorCriticPolicy

from uoduel.env import DuelVecEnv
from uoduel.protocol import ACTIONS


def collect(env: DuelVecEnv, steps: int):
    """Pull demonstrator transitions off the bridge."""
    obs_buf, act_buf = [], []
    env.reset()

    # reset() consumed the first batch without answering it. The bridge is
    # lockstep, so leaving it unanswered stalls the shard for the whole
    # RlStepTimeoutMs before anything else is sent.
    env.client.send([0] * len(env._order))

    while len(obs_buf) < steps:
        batch = env.client.recv()
        # The shard ignores whatever we send back in demo mode -- the scripted
        # tactic has already acted -- but the protocol is lockstep, so a reply is
        # still required or the simulation stalls.
        env.client.send([0] * len(batch))

        for a in batch:
            demo = a.info.get("demo")
            if demo is None:
                continue
            obs_buf.append(a.obs)
            act_buf.append(int(demo))

        if len(obs_buf) % 50_000 < len(batch):
            print(f"  collected {len(obs_buf):,}", flush=True)

    return np.asarray(obs_buf, dtype=np.float32), np.asarray(act_buf, dtype=np.int64)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--samples", type=int, default=500_000)
    ap.add_argument("--epochs", type=int, default=8)
    ap.add_argument("--num-envs", type=int, default=128)
    ap.add_argument("--port", type=int, default=2595)
    ap.add_argument("--out", default="ml/runs/clone/model")
    # Refit on demonstrations already collected, instead of re-running the batch.
    ap.add_argument("--data", default=None)
    # Exponent on inverse class frequency for the loss weights. 0 is plain
    # cross-entropy. The first halberd clone showed why it is needed: 91% of
    # expert decisions are hold, so the unweighted fit reached 96% accuracy while
    # recalling drink_refresh 0% and greater heal 17% -- it copied the idle hands
    # and not the decisions that win fights.
    ap.add_argument("--class-weight", type=float, default=0.0)
    # Hidden layer widths, e.g. "128,128". Must match the --net-arch the PPO run
    # is given: the warm start copies a state dict, and a mismatch fails loudly
    # rather than quietly dropping the layers that do not fit.
    ap.add_argument("--net-arch", default="")
    # Start from a trained checkpoint instead of random weights, and fit the
    # demonstrations on top at --lr. A clone from scratch on the cheese-combo
    # demos would learn to precast and forget every other body; p5 warm-started
    # and nudged at a tenth of the usual rate keeps what PPO learned and adds
    # the one behaviour PPO never sampled.
    ap.add_argument("--init", default=None)
    ap.add_argument("--lr", type=float, default=1e-3)
    args = ap.parse_args()

    kwargs = {}
    if args.net_arch:
        kwargs["policy_kwargs"] = dict(net_arch=[int(w) for w in args.net_arch.split(",")])

    env = DuelVecEnv(num_envs=args.num_envs, port=args.port)
    model = MaskablePPO(MaskableActorCriticPolicy, env, verbose=0, device="cpu", **kwargs)

    if args.init:
        init = MaskablePPO.load(args.init, device="cpu")
        model.policy.load_state_dict(init.policy.state_dict())
        print(f"warm start from {args.init}, lr {args.lr}")

    if args.data:
        d = np.load(args.data)
        X, y = d["X"], d["y"]
        print(f"loaded {len(y):,} demonstrator samples from {args.data}")
    else:
        print(f"collecting {args.samples:,} demonstrator samples...")
        X, y = collect(env, args.samples)
        env.close()

        # Collection is the slow half and the samples do not depend on how they
        # are fitted, so keep them for refits with different weights or epochs.
        out_dir = os.path.dirname(args.out) or "."
        os.makedirs(out_dir, exist_ok=True)
        np.savez_compressed(os.path.join(out_dir, "demos.npz"), X=X, y=y)
        print(f"saved demonstrations to {out_dir}/demos.npz")

    counts = np.bincount(y, minlength=len(ACTIONS))
    top = np.argsort(counts)[::-1][:8]
    print("\nexpert action mix:")
    for i in top:
        if counts[i]:
            print(f"  {ACTIONS[i]:22s} {counts[i]:7d}  {counts[i]/len(y):.1%}")

    # Hold out the tail rather than a random tenth. Samples arrive episode by
    # episode, and consecutive decisions inside one fight are near-duplicates,
    # so a random split puts the twin of every validation sample in the training
    # set and reports memorisation as generalisation.
    cut = int(len(X) * 0.9)
    Xt, yt = torch.as_tensor(X[:cut]), torch.as_tensor(y[:cut])
    Xv, yv = torch.as_tensor(X[cut:]), torch.as_tensor(y[cut:])

    majority = np.bincount(y[cut:], minlength=len(ACTIONS)).max() / max(1, len(y) - cut)
    print(f"holdout {len(yv):,} samples; always-majority accuracy {majority:.3f}")

    opt = torch.optim.Adam(model.policy.parameters(), lr=args.lr)
    n_c = np.bincount(y[:cut], minlength=len(ACTIONS)).astype(np.float64)

    if args.class_weight > 0:
        seen = n_c > 0
        w = np.zeros_like(n_c)
        w[seen] = (n_c.sum() / n_c[seen]) ** args.class_weight
        # Normalised so the average sample still weighs 1, which keeps the loss
        # on the same scale as an unweighted fit and the learning rate meaningful.
        w *= n_c.sum() / (w * n_c).sum()
        lossf = nn.CrossEntropyLoss(weight=torch.as_tensor(w, dtype=torch.float32))
        print(f"class weights ^{args.class_weight}: hold {w[0]:.2f}, "
              f"max {w.max():.1f} ({ACTIONS[int(w.argmax())]})")
    else:
        lossf = nn.CrossEntropyLoss()
    n, bs = len(Xt), 4096

    def logits_of(xb):
        latent_pi, _ = model.policy.mlp_extractor(model.policy.extract_features(xb))
        return model.policy.action_net(latent_pi)

    print(f"\nfitting {n:,} samples, {args.epochs} epochs")
    for ep in range(args.epochs):
        perm = torch.randperm(n)
        tot = correct = 0
        acc_loss = 0.0

        for i in range(0, n, bs):
            idx = perm[i:i + bs]
            xb, yb = Xt[idx], yt[idx]

            latent_pi, _ = model.policy.mlp_extractor(model.policy.extract_features(xb))
            logits = model.policy.action_net(latent_pi)

            loss = lossf(logits, yb)
            opt.zero_grad()
            loss.backward()
            opt.step()

            acc_loss += loss.item() * len(idx)
            correct += (logits.argmax(1) == yb).sum().item()
            tot += len(idx)

        with torch.no_grad():
            pv = torch.cat([logits_of(Xv[i:i + bs]).argmax(1) for i in range(0, len(Xv), bs)])
        val_acc = (pv == yv).float().mean().item()

        print(f"  epoch {ep + 1}  loss {acc_loss / tot:.4f}  train-acc {correct / tot:.3f}"
              f"  val-acc {val_acc:.3f}", flush=True)

    # Accuracy is dominated by whatever the expert does most, which is exactly
    # the decision that matters least. Recall per action is the number that says
    # whether the clone learned when to step, bandage or drink.
    print()
    print("holdout recall by expert action:")
    for i in np.argsort(np.bincount(y[cut:], minlength=len(ACTIONS)))[::-1][:10]:
        mask = yv == int(i)
        if mask.sum() == 0:
            continue
        print(f"  {ACTIONS[i]:22s} n={int(mask.sum()):7d}  recall {(pv[mask] == int(i)).float().mean().item():.3f}")

    model.save(args.out)
    print(f"\nsaved {args.out}.zip -- warm-start with train_ppo.py")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
