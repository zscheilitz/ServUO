# t-world-20d

The combat policy this branch ships, and the one on the live shard it was
built for since 2026-10-01. `Config/RlWorld.cfg` points `Model=` at the
`policy.rlnet` beside this file; `model.zip` is the Stable-Baselines3
checkpoint the export came from, for a warm start (`ml/RETRAINING.md`).

| | |
|---|---|
| Protocol | 20 (`ml/uoduel/protocol.py`: `PROTOCOL_VERSION = 20`) |
| Observation | 237 fields |
| Actions | 73 verbs, masked by legality |
| Net | MaskablePPO (sb3-contrib), MLP 128 x 128, tanh |
| Export | `rlnet-1` (`ml/export_policy.py`): JSON header, then float32 weights, 414 KB |
| Trained | 2026-09-29 .. 10-01, 40M steps from `t-world-20c`, which was 40M from `t-world-20b`, 160M from the incumbent `t-world-c`; the lineage runs back through `t-world-b` (protocol 17) to `t-party-d` (protocol 16) |
| Diet | the mixed diet: duel and party batches on arena labs beside live-world copies with the motive deal and the time cost (`ml/world/PROTOCOL-20.md`, "The run" and "Stage D") |
| Reward | protocol 19's ledger (terminals weighed by allies fallen and enemies killed) plus stage D's heal credit (a heal on an ally pays the share it restored, survive-weighted) |

## What it measured

Arena bars, 1500 trials each against the fifteen scripted foes, argmax
(`ml/world/PROTOCOL-20.md`, stage D table; W/L/T):

| bar | t-world-c (incumbent) | t-world-20d |
|---|---|---|
| Mage | 831 / 515 / 150 | 842 / 387 / 270 |
| Halberd | 807 / 303 / 390 | 747 / 324 / 429 |
| OpenAll | 1039 / 162 / 299 | 1152 / 121 / 227 |
| OpenDumpStr | 403 / 687 / 408 | 756 / 454 / 290 |
| the four, wins | 3080 | 3497 |

Fresh-world round (eight-minute windows on live-world copies, both arms the
same round): with the scaffold 46% real fights, 8.9 blows a fight, 35%
stand-offs over 1,216 fights, against the incumbent's 53%, 10.2, 31% over
579; alone (no tilt, no mask) 35% / 6.3 / 45% against 34% / 5.2 / 51%. It
drives a busier world than the incumbent, at a slightly lower ratio.
Measured again a week later on a fresh shard: HalberdEvalAll 60.5%,
PartyMid 39.0% (`Scripts/Custom/Combat/DESIGN-scene-encoder.md`).

Known weaknesses, measured: self-heals on a whole body (0.8% of decisions
against the incumbent's 0.25%); a mage party loses to a melee party of
scripted katanas or macers; the stand-off share rises with every
world-heavy stage. Every candidate trained after it, from scratch or
warm, lost to it head to head until the fine-tune recipe in
`ml/RETRAINING.md` was found.

## The rules it was measured under

T2A, with the pre-AoS combat fixes under this branch and **without** the
pre-AoS player damage halving, the anatomy damage bonus or the lumberjacking
bonus on axes (`Config/Combat.cfg`, all three false; the training shard
removed them, its ruleset records the departure). With the halving on, which
is stock and the era's rule, a grandmaster melee duel in a crafted suit does
not resolve inside the lab's 150-second clock; with the bonuses on, the
scripted melee bodies hit a third harder than the policy ever saw and it
reads 12% against them where the shard reads about 50%.

With all three keys off the bars still do not reproduce on this branch (the
1500-trial `CombatLabHalberdEvalAll`: policy 428 W / 762 L / 310 T against
the shard's 747 / 324 / 429, the scripted control 768 wins against about
1055; the 400-trial melee-only `CombatLabHalberdEval`: policy 10%, scripted
halberd 20%), because
the training shard's remaining combat rules live in modules this branch does
not carry: a drunk potion costs a swing, potions intoxicate, running in
armour costs stamina, thrown potions are throttled. The numbers above are the
shard's; `NPC-AI.md` names the rules.

## Loading an older or newer policy

`RlNet` reads a policy whose observation is narrower than the shard's off
the front of the observation (appended fields are never reordered), so a
protocol bump on the shard does not strand this file. A policy wider than
the shard's observation is refused.
