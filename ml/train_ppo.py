"""Phase 1: pre-train the combat policy against scripted opponents.

Fixed templates, scripted duel-* foes, no build decisions. The point is a
competent controller -- which is the prerequisite for everything after it, since
a build head trained against an incompetent controller just learns which build
survives a flailer.

Run the shard first with RlEnabled=true, then this, then queue the batch:

    echo "batch Config/CombatLabPretrain.txt" >> Logs/CombatLab/control.txt
"""

from __future__ import annotations

import argparse
import sys
import time

sys.path.insert(0, "ml")

from sb3_contrib import MaskablePPO
from sb3_contrib.common.maskable.policies import MaskableActorCriticPolicy
from stable_baselines3.common.callbacks import BaseCallback

from uoduel.env import DuelVecEnv


_GROW_RNG = None


def grow(src: dict, dst: dict, new_action_logit: float = 0.0, reset_actions: tuple = (),
         width_noise: float = 0.0) -> dict:
    """Fit an older checkpoint into the current network shapes.

    A protocol bump appends observation fields and actions; it does not reorder
    the ones that exist. So a checkpoint from the previous protocol is still
    right about every input and output it knew, and only the new columns of the
    first layer and the new rows of the action head are unknown. The columns
    start at zero: a new field contributes nothing until the gradient says
    otherwise. A new action's row is zero too, and its bias is new_action_logit,
    which is the prior on taking it wherever the mask allows it. Everything the
    old model learned is kept.

    Without this a protocol change threw away nine bodies' worth of training,
    and the clone that replaced it could not know the new actions at all -- the
    demonstrators never take them.

    A WIDER NET is the other thing this fits, and it needs the opposite of
    zero. A hidden unit whose incoming and outgoing weights are both zero is
    dead for good: the gradient reaching it is its outgoing weights times the
    error, which is zero, and the gradient reaching those outgoing weights is
    its activation times the error, which is also zero. So every entry that
    is new because a HIDDEN layer grew gets small noise instead --
    width_noise as a fraction of the weights the checkpoint already has, so
    the function barely moves and the units can learn. New observation
    columns and new action rows still start at zero, because those are new
    facts and new choices, not new capacity.
    """
    import torch

    global _GROW_RNG
    if _GROW_RNG is None:
        _GROW_RNG = torch.Generator().manual_seed(0)

    out = {}
    grew = []
    for key, target in dst.items():
        have = src.get(key)
        if have is None or have.shape == target.shape:
            out[key] = have if have is not None else target
            continue
        if have.dim() != target.dim() or any(h > t for h, t in zip(have.shape, target.shape)):
            raise ValueError(f"{key}: cannot grow {tuple(have.shape)} into {tuple(target.shape)}")
        t = torch.zeros_like(target)
        if key == "action_net.bias":
            t.fill_(new_action_logit)
        noised = 0
        if width_noise > 0.0:
            # Which grown axes are hidden units? Every one except the
            # observation axis of a first layer and the action axis of the
            # head: those are new facts and new choices, and start at zero.
            axes, exempt_axes = [], []
            for ax, (h, w) in enumerate(zip(have.shape, target.shape)):
                if h == w:
                    continue
                if (key.endswith(".0.weight") and ax == 1) or (key.startswith("action_net") and ax == 0):
                    exempt_axes.append(ax)
                else:
                    axes.append(ax)
            if axes:
                fresh = torch.zeros(target.shape, dtype=torch.bool)
                for ax in axes:
                    idx = [slice(None)] * target.dim()
                    idx[ax] = slice(have.shape[ax], target.shape[ax])
                    fresh[tuple(idx)] = True
                # A new observation field contributes nothing and a new action
                # is its prior alone: wherever one of those meets new capacity,
                # zero wins over the noise.
                for ax in exempt_axes:
                    idx = [slice(None)] * target.dim()
                    idx[ax] = slice(have.shape[ax], target.shape[ax])
                    fresh[tuple(idx)] = False
                scale = float(have.float().std()) if have.numel() > 1 else 1.0
                noised = int(fresh.sum())
                t[fresh] = torch.randn(noised, generator=_GROW_RNG) * (width_noise * scale)
        t[tuple(slice(0, n) for n in have.shape)] = have
        out[key] = t
        grew.append(f"{key} {tuple(have.shape)}->{tuple(target.shape)}"
                    + (f" (+{noised} noised)" if noised else ""))
    if grew:
        print("grown: " + ", ".join(grew), flush=True)
    # Actions the checkpoint knew but got wrong by construction -- protocol 4's
    # release, with its prior of 12 -- go back to the new-action state: no
    # input weights, the new-action logit as bias.
    for i in reset_actions:
        out["action_net.weight"] = out["action_net.weight"].clone()
        out["action_net.bias"] = out["action_net.bias"].clone()
        out["action_net.weight"][i].zero_()
        out["action_net.bias"][i] = new_action_logit
    if reset_actions:
        print(f"reset action rows {list(reset_actions)} to logit {new_action_logit}", flush=True)
    return out


class Progress(BaseCallback):
    """Episode return is the number that matters; SB3's default logger only
    reports it for Monitor-wrapped envs, which a bridge-backed VecEnv is not."""

    def __init__(self, every: int = 2048):
        super().__init__()
        self.every = every
        self.returns: list[float] = []
        self._acc = None
        self._t0 = None
        self._n0 = 0

    def _on_step(self) -> bool:
        import numpy as np

        if self._acc is None:
            self._acc = np.zeros(self.training_env.num_envs, dtype=float)
            # Clock starts on the first real step so the wait for a batch to be
            # queued is not charged against throughput.
            self._t0 = time.perf_counter()
            self._n0 = self.num_timesteps

        self._acc += self.locals["rewards"]
        dones = self.locals["dones"]

        for i, d in enumerate(dones):
            if d:
                self.returns.append(float(self._acc[i]))
                self._acc[i] = 0.0

        if self.num_timesteps % self.every == 0 and self.returns:
            tail = self.returns[-100:]
            mean = sum(tail) / len(tail)
            wins = sum(1 for r in tail if r > 0) / len(tail)
            el = max(1e-9, time.perf_counter() - self._t0)
            rate = (self.num_timesteps - self._n0) / el
            print(f"steps {self.num_timesteps:8d}  episodes {len(self.returns):5d}  "
                  f"return(100) {mean:+.3f}  win-ish {wins:.2f}  "
                  f"{rate:,.0f} agent-steps/s", flush=True)
            self.logger.record("duel/steps_per_sec", rate)
            self.logger.record("duel/ep_return", mean)
            self.logger.record("duel/win_rate", wins)

        return True


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--steps", type=int, default=200_000)
    ap.add_argument("--num-envs", type=int, default=32)
    ap.add_argument("--port", type=int, default=2595)
    ap.add_argument("--out", default="ml/runs/pretrain")
    ap.add_argument("--n-steps", type=int, default=256)
    # Tried 0.002 on the theory that residual action noise was walking the bot out
    # of its own weapon reach. It was not: distance got worse, 1.50 -> 2.48 tiles,
    # and dps_out fell from 1.20 to 0.71. The standing-off is a converged
    # preference, so lowering entropy only commits to it harder. Left at 0.01.
    ap.add_argument("--ent-coef", type=float, default=0.01)
    # Must be read together with CombatLab.RlFrameSkip. A 150s episode is 1500 lab
    # ticks, so at frame-skip 5 it is 300 decisions, and 0.999 has a horizon of
    # 1000 -- the terminal reward reaches the opening states at 0.74 of its value.
    # At the 0.995 this defaulted to, over the 1500 undecimated steps it was
    # trained on, that factor was 0.0005: the win bonus, the loss penalty and the
    # draw penalty were all numerically inert, and every policy trained here was
    # really optimising "be ahead on health 20 seconds from now". Raising gamma
    # without raising frame skip is not enough -- 0.999 over 1500 steps still only
    # carries 0.22, and the advantage estimates get noisy long before that helps.
    ap.add_argument("--gamma", type=float, default=0.999)
    # Unseeded runs made the first reward ablation worthless. Five arms with
    # visually identical training curves evaluated at 7, 25, 26, 75 and 76 wins
    # per 400, and two runs of the *same* reward landed at 76 and 7 -- so every
    # apparent effect of a knob was within the spread of changing nothing. Seed
    # so arms can be paired, and never read a single unpaired arm as a result.
    ap.add_argument("--seed", type=int, default=0)
    # Warm start from a checkpoint, normally a behaviour clone. Only the policy
    # weights are taken; optimiser state and schedules start fresh.
    ap.add_argument("--init", default=None)
    # Fraction of the checkpoint own weight scale given to the entries that
    # are new because a hidden layer grew. Zero leaves them dead; see grow().
    ap.add_argument("--grow-width-noise", type=float, default=0.1)
    # A clone arrives with a trained actor and an untrained critic. Letting PPO
    # update the actor straight away means its first gradients come from
    # advantages computed against a random value function, which is a reliable
    # way to wreck the thing that was just cloned. Fit the critic alone first.
    ap.add_argument("--critic-warmup", type=int, default=0)
    # Several bridges under one learner, e.g. "2595,2612,2613". --num-envs is
    # then per shard. Eight shards had only ever meant eight seeds; a model that
    # has to cover more than one body needs the fleet's throughput in one run.
    ap.add_argument("--ports", default="")
    # Hidden layer widths, e.g. "128,128". The default 64,64 reached a ceiling of
    # about 1375 in one body; it is not obviously enough for seven.
    ap.add_argument("--net-arch", default="")
    # Logit given to any action the --init checkpoint predates. Protocol 4 set
    # this to 12 for `release`, so that a grown model released at once rather
    # than let spells lapse. It did release at once: after 27M steps it had
    # held for zero decisions in every body, because a prior that strong is
    # never sampled against. Zero, where the mask decides what competes.
    ap.add_argument("--new-action-logit", type=float, default=0.0)
    # Action names whose rows in the --init checkpoint are discarded, e.g. "release".
    ap.add_argument("--reset-actions", default="")
    # The side this run trains, `bot` or `creature` (protocol 14); every agent
    # when empty. Agents of the other role never enter the rollout: --frozen
    # role=path names the checkpoint that plays them inside the env, or they
    # hold where the batch has them scripted. One model for both sides let a
    # mob-bashing win and a lost duel pull on the same weights.
    ap.add_argument("--role", default="")
    ap.add_argument("--frozen", action="append", default=[])
    # Protocol 15: the repertoire the shard deals each agent each fight while
    # this client is attached. --repertoire-drop is the chance each of the
    # eight flags is off (0.25: a full set three fights in a hundred, one
    # flag off in four); --repertoire fixes the set instead. Neither has any
    # random part in the actions -- the difficulty slider is the evaluator's
    # and never trains -- this is the mask, observable, so the policy learns
    # to play a body that does not know a verb.
    ap.add_argument("--repertoire-drop", type=float, default=0.0)
    ap.add_argument("--repertoire", default="")
    # Protocol 17: the motives the shard deals each agent each fight while
    # this client is attached, "k/s:weight,..." (e.g. "1/0:2,0/1:2,0.7/0.3:2,
    # 0.5/0.5:2,0.3/0.7:1,0.2/0.8:1"), and what a whole fight's length costs
    # a body that is all kill (0.3: a fight run to the clock costs an all-kill
    # body 0.3, a half-and-half body 0.15, an all-survive body nothing).
    # Empty and zero are the shard's own settings; on a lab those are 0.5/0.5
    # for everyone and no clock, which is the duel reward as it was.
    ap.add_argument("--motive-deal", default="")
    ap.add_argument("--time-cost", type=float, default=0.0)
    ap.add_argument("--lr", type=float, default=3e-4,
                    help="learning rate (constant); a warm start from a converged policy wants less, 5e-5")
    args = ap.parse_args()

    from uoduel.frozen import load_frozen, parse_frozen

    ready = {"repertoire_drop": args.repertoire_drop, "repertoire": args.repertoire,
             "motive_deal": args.motive_deal, "time_cost": args.time_cost}

    if args.ports:
        from uoduel.multienv import MultiShardVecEnv
        env = MultiShardVecEnv([int(p) for p in args.ports.split(",")], envs_per_shard=args.num_envs,
                               role=args.role or None, ready=ready)
    else:
        env = DuelVecEnv(num_envs=args.num_envs, port=args.port, role=args.role or None, ready=ready)

    env.frozen = load_frozen(parse_frozen(args.frozen), env)

    kwargs = {}
    if args.net_arch:
        kwargs["policy_kwargs"] = dict(net_arch=[int(w) for w in args.net_arch.split(",")])

    model = MaskablePPO(
        MaskableActorCriticPolicy,
        env,
        n_steps=args.n_steps,
        batch_size=env.num_envs * args.n_steps // 4,
        learning_rate=args.lr,
        ent_coef=args.ent_coef,
        gamma=args.gamma,
        seed=args.seed,
        gae_lambda=0.95,
        clip_range=0.2,
        verbose=0,
        tensorboard_log=args.out,
        **kwargs,
    )

    if args.init:
        init = MaskablePPO.load(args.init, device="cpu")
        from uoduel.protocol import ACTION_INDEX
        reset = tuple(ACTION_INDEX[a] for a in args.reset_actions.split(",") if a)
        grown = grow(init.policy.state_dict(), model.policy.state_dict(), args.new_action_logit, reset,
                     width_noise=args.grow_width_noise)
        model.policy.load_state_dict(grown)
        print(f"warm start from {args.init}", flush=True)

    actor = list(model.policy.mlp_extractor.policy_net.parameters()) + list(model.policy.action_net.parameters())
    cb = Progress()

    try:
        if args.critic_warmup > 0:
            for prm in actor:
                prm.requires_grad_(False)
            print(f"critic warm-up: {args.critic_warmup:,} steps, actor frozen", flush=True)
            model.learn(total_timesteps=args.critic_warmup, callback=cb)
            for prm in actor:
                prm.requires_grad_(True)
            print("critic warm-up done, actor unfrozen", flush=True)

        model.learn(total_timesteps=args.steps, callback=cb,
                    reset_num_timesteps=args.critic_warmup <= 0)
    finally:
        model.save(args.out + "/model")
        env.close()
        print(f"saved {args.out}/model.zip")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
