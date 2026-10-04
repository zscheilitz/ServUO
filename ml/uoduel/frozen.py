"""Frozen partners: checkpoints that play the role a run is not training.

    frozen = load_frozen({"bot": "ml/runs/t-any-open9/model"}, env)

A partner may predate the protocol the shard now speaks -- the PvP model was
saved at 141 fields and the creature runs send 142 -- so a checkpoint whose
width does not match is grown into a fresh policy over the env's spaces with
the same zero-padding the trainer uses for a warm start (train_ppo.grow), and
plays with its old weights on the old columns and nothing on the new. Only
predict is ever called on it; the tiny rollout buffer is SB3's constructor
insisting on one.
"""

from __future__ import annotations

import sys

from sb3_contrib import MaskablePPO
from sb3_contrib.common.maskable.policies import MaskableActorCriticPolicy


def parse_frozen(specs: list[str] | None) -> dict[str, str]:
    """`role=path` strings, as given on a command line, to a role -> path dict."""
    out: dict[str, str] = {}
    for spec in specs or []:
        for part in spec.split(","):
            if not part.strip():
                continue
            if "=" not in part:
                raise ValueError(f"--frozen wants role=path, got {part!r}")
            role, path = part.split("=", 1)
            out[role.strip()] = path.strip()
    return out


def load_grown(path: str, env, label: str = "model") -> MaskablePPO:
    """The checkpoint at path, grown onto the env's spaces if it predates them.

    The evaluator and the trace use it for the model under test as well, so
    a checkpoint from the previous protocol can be scored on the current one
    -- what the shard's new rules did to the old model before any training.
    """
    init = MaskablePPO.load(path, device="cpu")
    if init.observation_space.shape == env.observation_space.shape \
            and init.action_space.n == env.action_space.n:
        return init

    if "ml" not in sys.path:
        sys.path.insert(0, "ml")
    from train_ppo import grow

    arch = getattr(init.policy, "net_arch", None)
    model = MaskablePPO(MaskableActorCriticPolicy, env, n_steps=8, batch_size=8, device="cpu",
                        policy_kwargs=dict(net_arch=arch) if arch else {})
    model.policy.load_state_dict(grow(init.policy.state_dict(), model.policy.state_dict(), 0.0, ()))
    print(f"{label}: {path} grown {init.observation_space.shape[0]}->{env.observation_space.shape[0]} fields, "
          f"{init.action_space.n}->{env.action_space.n} actions", flush=True)
    return model


def load_frozen(paths: dict[str, str], env) -> dict[str, MaskablePPO]:
    return {role: load_grown(path, env, f"frozen {role}") for role, path in paths.items()}
