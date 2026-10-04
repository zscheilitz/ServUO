"""Export a MaskablePPO checkpoint for the shard to run in-process (RlNet.cs).

A body in the world does not want a Python process on the other end of a
socket: the trainer attaches for a run and goes away, and a fight on the live
shard has to have its policy whether or not anybody started an evaluator. The
policy is two tanh layers and a linear head over a fixed observation vector,
so it is exported flat and the shard does the forward pass itself.

    export_policy.py --model ml/runs/t-field-b/model --out ml/runs/t-field-b/policy.rlnet

The file: a 4-byte little-endian header length, the UTF-8 JSON header (sizes,
the observation field and action names so the shard resolves indices by name,
where it came from), then the weights as float32 little-endian in a fixed
order: policy_net.0 (weight [h1, obs], bias), policy_net.2 (weight [h2, h1],
bias), action_net (weight [act, h2], bias), value_net.0, value_net.2, and the
value head (weight [1, h2], bias). Weights are row-major as PyTorch stores
them: out rows, in columns.

--check writes a companion file of N random observations with a random legal
mask and the logits and value the Python policy gives them, which `[rlnet
check` on the shard reads back and compares; the observations are drawn from
a trace (--trace, an npz from trace.py) when one is given, so the check runs
on the distribution the net will see, else uniform in [-1, 1].
"""

from __future__ import annotations

import argparse
import datetime as dt
import io
import json
import struct
import sys
import zipfile

import numpy as np
import torch

sys.path.insert(0, "ml")

from uoduel.protocol import ACTIONS, OBS_FIELDS


ORDER = [
    "mlp_extractor.policy_net.0.weight", "mlp_extractor.policy_net.0.bias",
    "mlp_extractor.policy_net.2.weight", "mlp_extractor.policy_net.2.bias",
    "action_net.weight", "action_net.bias",
    "mlp_extractor.value_net.0.weight", "mlp_extractor.value_net.0.bias",
    "mlp_extractor.value_net.2.weight", "mlp_extractor.value_net.2.bias",
    "value_net.weight", "value_net.bias",
]


def load_state(path: str) -> tuple[dict, dict]:
    if not path.endswith(".zip"):
        path = path + ".zip"
    with zipfile.ZipFile(path) as z:
        data = json.loads(z.read("data"))
        sd = torch.load(io.BytesIO(z.read("policy.pth")), map_location="cpu")
    return data, {k: v.detach().cpu().numpy().astype(np.float32) for k, v in sd.items()}


def forward(sd: dict, obs: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    """The same arithmetic the shard does, for the check file."""
    h = np.tanh(obs @ sd[ORDER[0]].T + sd[ORDER[1]])
    h = np.tanh(h @ sd[ORDER[2]].T + sd[ORDER[3]])
    logits = h @ sd[ORDER[4]].T + sd[ORDER[5]]
    v = np.tanh(obs @ sd[ORDER[6]].T + sd[ORDER[7]])
    v = np.tanh(v @ sd[ORDER[8]].T + sd[ORDER[9]])
    value = (v @ sd[ORDER[10]].T + sd[ORDER[11]]).reshape(-1)
    return logits.astype(np.float32), value.astype(np.float32)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--model", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--check", default="", help="companion file of observations with the policy's logits and value")
    ap.add_argument("--trace", default="", help="trace.py npz to draw the check observations from")
    ap.add_argument("--n", type=int, default=64)
    args = ap.parse_args()

    data, sd = load_state(args.model)
    missing = [k for k in ORDER if k not in sd]
    if missing:
        print("missing tensors:", missing)
        return 2

    obs_dim = sd[ORDER[0]].shape[1]
    h1 = sd[ORDER[0]].shape[0]
    h2 = sd[ORDER[2]].shape[0]
    act = sd[ORDER[4]].shape[0]
    if obs_dim != len(OBS_FIELDS) or act != len(ACTIONS):
        print(f"checkpoint is {obs_dim} x {act}, protocol is {len(OBS_FIELDS)} x {len(ACTIONS)}")
        return 2

    header = {
        "format": "rlnet-1",
        "obs_dim": obs_dim,
        "action_dim": act,
        "hidden": [h1, h2],
        "activation": "tanh",
        "obs_fields": OBS_FIELDS,
        "actions": ACTIONS,
        "model": args.model,
        "exported": dt.datetime.now().isoformat(timespec="seconds"),
        "sb3": data.get("_stable_baselines3_version", ""),
    }
    hb = json.dumps(header).encode("utf-8")
    with open(args.out, "wb") as f:
        f.write(struct.pack("<I", len(hb)))
        f.write(hb)
        for k in ORDER:
            f.write(np.ascontiguousarray(sd[k], dtype="<f4").tobytes())
    n_params = sum(int(sd[k].size) for k in ORDER)
    print(f"wrote {args.out}: {obs_dim} -> {h1} -> {h2} -> {act} (+ value), {n_params} parameters")

    if args.check:
        rng = np.random.default_rng(0)
        if args.trace:
            tr = np.load(args.trace)
            key = "obs" if "obs" in tr else [k for k in tr.files if k.endswith("obs")][0]
            pool = tr[key].reshape(-1, obs_dim).astype(np.float32)
            pick = rng.choice(len(pool), size=min(args.n, len(pool)), replace=False)
            obs = pool[pick]
        else:
            obs = rng.uniform(-1.0, 1.0, size=(args.n, obs_dim)).astype(np.float32)
        masks = rng.random((len(obs), act)) < 0.6
        masks[:, 0] = True
        logits, value = forward(sd, obs)

        # The reference is the exported arithmetic; the checkpoint's own
        # forward pass agrees with it to float error, checked here so the
        # check file cannot drift from what SB3 would have said.
        from sb3_contrib import MaskablePPO
        model = MaskablePPO.load(args.model, device="cpu")
        with torch.no_grad():
            t = torch.as_tensor(obs)
            dist = model.policy.get_distribution(t)
            ref = dist.distribution.logits.cpu().numpy()
            ref_v = model.policy.predict_values(t).cpu().numpy().reshape(-1)
        # Categorical normalises logits (subtracts logsumexp); compare shapes up to that shift.
        shift = (ref - logits).mean(axis=1, keepdims=True)
        gap = float(np.abs(ref - logits - shift).max())
        vgap = float(np.abs(ref_v - value).max())
        print(f"check vs SB3: logits agree to {gap:.2e} (up to the categorical shift), value to {vgap:.2e}")

        with open(args.check, "wb") as f:
            ch = json.dumps({"n": int(len(obs)), "obs_dim": obs_dim, "action_dim": act}).encode("utf-8")
            f.write(struct.pack("<I", len(ch)))
            f.write(ch)
            for i in range(len(obs)):
                f.write(np.ascontiguousarray(obs[i], dtype="<f4").tobytes())
                f.write(masks[i].astype(np.uint8).tobytes())
                f.write(np.ascontiguousarray(logits[i], dtype="<f4").tobytes())
                f.write(struct.pack("<f", float(value[i])))
        print(f"wrote {args.check}: {len(obs)} rows")

    return 0


if __name__ == "__main__":
    sys.exit(main())
