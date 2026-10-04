# The scene encoder: entity tokens, attention and a pointer head

The observation has grown by appending scalars for twenty protocols. It works,
and the shape it has arrived at is a worse version of something the autonomous
driving field settled years ago. This note says what to replace it with, in what
order, and what each step costs.

This is a design note. Step 1's shard half is written (`RlScene.cs`); nothing
else here exists yet.

## The borrowed structure

Driving stacks encode a bird's-eye scene three ways, and the history matters
because it tells you which parts we should skip.

**Raster BEV** (ChauffeurNet and its generation) renders the world top-down into
a multi-channel image -- drivable area, lane centrelines, light states, agent
boxes, one channel per past timestep -- and runs a CNN over it. Arbitrary object
counts come free, weight sharing gives translation equivariance, unstructured
geometry just works. The costs are that most of the grid is empty, metric
precision is capped by the cell size, and object identity is smeared away by the
convolutions.

**Vectorized token sets** (VectorNet, LaneGCN, Wayformer, MTR, QCNet) make every
entity a token: an agent is a short polyline of its recent positions, a lane is a
polyline, each carries a type embedding. A shared per-token encoder runs first,
then global attention across all tokens. Budgets run to a few dozen agents and a
few hundred map polylines, masked. This is what prediction and planning use now,
because attention is permutation-invariant, handles variable counts natively,
keeps exact geometry and costs nothing on sparse scenes.

**Learned BEV from sensors** (BEVFormer, LSS, then UniAD and VAD end-to-end)
lifts camera features into a grid of BEV queries by attention. The part worth
noticing is that the raster here exists to absorb raw sensor data, and VAD's
argument is that once you have the scene you should go back to vectors to plan,
because the raster is wasteful downstream.

That decides our case. **We have no perception problem.** We are the simulator:
ground-truth, noise-free, fully-labelled state, no sensor to fuse and no map to
infer. So we skip the entire BEV-lift front end that most of the literature is
about, and land directly on the vectorized scene encoder -- tokens for the things
that act, and a small raster for the ground they stand on.

## What the shard has now

Verified against source, not assumed.

| piece | where | shape |
|---|---|---|
| observation width | `RlBridge.ObsDim` | 237 float, fixed |
| action width | `RlBridge.ActionDim` | 73 discrete verbs |
| wire version | `RlBridge.ProtocolVersion` | 20 |
| schema of record | `ml/uoduel/protocol.py` | `OBS_FIELDS`, `ACTIONS` |
| encoder | `RlTactic.Encode` | 27 appended blocks |
| party block | `RlTactic.EncodeParty` | 69 of the 237 |
| terrain block | `RlTactic.EncodeRays` + `EncodePath` | 19 of the 237 |
| slot counts | `RlParty` | `AllySlots` 3, `EnemySlots` 3, `HeardSlots` 3, `BarkKinds` 4 |
| ray reach | `RlTactic.RayReach` | 4 tiles, 8 bearings |
| in-process policy | `RlNet` | `rlnet-1`: two tanh layers, separate value trunk |
| trainer | `ml/train_ppo.py` | SB3 PPO, `--net-arch 128,128` |
| protocol migration | `train_ppo.grow` | append-only: new columns zero, new action rows at a prior |

The 237 account for themselves exactly: 12 self, 10 foe, 8 timers, 8 inventory,
10 context, 4 intoxication, 2 relative motion, 4 held spell, 4 own kit, 10 own
skills, 4 foe kit, 1 trance, 1 precast, 3 swing cycles, 32 foe history, 19
terrain, 1 open build, 7 rest of build, 1 stakes, 1 pace, 5 rest of sheet, 8
repertoire, 69 party, 2 motive, 3 bow, 5 ledger, 3 slot poison.

Inside that there is already a degenerate vector encoding -- three ally slots and
three enemy slots of six fields each, distance-sorted, plus three bark slots. The
pathologies are the textbook ones that drove the field to attention:

**Distance-sorted fixed slots.** Slot 0's weights learn "nearest ally"
statistics, and identity churns through the slots as bodies move. The net cannot
form a stable notion of *that* ally, because the index it arrives under is a
function of geometry that changes every step.

**Caps are structural.** `EncodeParty` counts up to seven living allies and eight
living enemies, then shows three of each. A nine-body world fight is mostly
invisible, and nothing about the encoding can be stretched without retraining
from a changed width.

**The action space multiplies by slot.** Protocol 19 added three ally-heal verbs
on a worst-hurt rule; protocol 20 added nine more, three spells across three
slots, so the net can pick the mage over the tank. Each of the nine trains
separately and none shares what "target an ally" means. Every future targeted
verb costs `AllySlots` logits.

**History is foe-only.** `foe_history` is 32 fields across four slots of one
body, and relative motion is two fields for the current foe. Nothing says whether
ally 2 is closing or fleeing, which is most of what you need to decide whether to
commit.

## The plan

Six steps, in payoff order. Each is separately shippable; none requires the next.

### 1. Entity tokens and one attention block

One token per entity in view, a shared linear projection, one multi-head
self-attention block, mean-pool to a scene vector that concatenates with the ego
vector. Replaces nothing yet -- it is added beside the flat observation, so a
protocol-20 policy keeps working.

Token budget `MaxTokens` 24, width `TokenDim` 46. Types: self, ally, enemy,
neutral, corpse, door, bark, waypoint. Everything gets one layout with a type
one-hot and zero-padded attributes, which is how VectorNet handles heterogeneous
entities and is what makes the schema extensible -- a new entity kind is a new
type embedding, not a protocol bump that appends scalars and shifts every index
after it.

The 46, by block:

| block | fields |
|---|---|
| geometry (9) | `dx`, `dy`, `dz` over 16; `dist` over 16; `bearing_sin`, `bearing_cos`; `vx`, `vy` over the pace cap; `closing` |
| type (8) | `is_self`, `is_ally`, `is_enemy`, `is_neutral`, `is_corpse`, `is_door`, `is_bark`, `is_waypoint` |
| body (11) | `hp_frac`, `mana_frac`, `stam_frac`, `sheet_known`, `poisoned`, `paralyzed`, `casting`, `bandaging`, `mounted`, `warmode`, `hp_max_norm` |
| relation (7) | `targets_me`, `targets_my_foe`, `targets_ally`, `is_my_foe`, `los`, `same_slab`, `in_my_reach` |
| kind (6) | `is_caster`, `is_ranged`, `is_creature`, `reach_norm`, `two_handed`, `door_locked` |
| event (5) | `age`, four `bark_kind` |

`same_slab` is where the plan met the code and lost. The field wanted to be
the pathfinder's word on every entity, which is what makes a visible body
actually fightable, but that is a graph query per entity per decision and the
encoder cannot afford it -- the plan to the one foe stays where it already is
(`EncodePath`). What is cheap and still true is whether the thing is on this
floor at all, within two z, which is the keep-perch case and most of what the
pathfinder would have said. A round-robin that resolves one extra entity's
reachability per tick and caches it would recover the rest, and is the obvious
later refinement.

`sheet_known` is load-bearing: mana and stamina are real for self and allies -- a
party knows its own sheet -- and zero for an enemy, where the screen shows only
the bar. Without the flag the net cannot tell a full-mana enemy from an unknown
one.

Two things stay out of the tokens deliberately. The ego blocks -- timers,
inventory, skills, build, repertoire, motive, ledger -- are genuinely global to
the deciding body and belong in a flat vector. And the terrain stays separate,
because it is grid-shaped (step 3).

**Wire.** Only filled tokens go on the wire, and the trainer pads. A typical
fight has two to eight entities, so the common case is 8 x 46 against the
current 237 -- about 1.5x, not the 4.7x that padding to 24 would cost. The
protocol note in `protocol.py` is explicit that IPC cost was the design
constraint, and emitting a mostly-empty 1104-float block every step for every
agent would spend the fast clock's margin on JSON.

### 2. A target head that points at tokens

Factor the action into a verb and a target, where the target distribution is
attention over the entity tokens -- a pointer head. `cast_heal_ally0/1/2` collapse
back to one `cast_heal_ally` whose target is pointed at, and the nine slot verbs
of protocol 20 become three.

This is the step that pays immediately and it is separable from everything else:
a targeted verb costs one logit instead of `AllySlots`, the sharing means all
heal-targeting evidence trains one mechanism, and it generalises to entity counts
never seen in training. It needs step 1's tokens to point at, and nothing more.

The legality mask becomes two masks, verb and target, which is a real change to
the wire and to `Legal`. Worth noting as the only place in this plan where the
action contract changes rather than grows.

### 3. Terrain as a raster through a small CNN

A 21x21 ego-centric patch, six channels, three convolution layers, reduced to one
token that joins the entity set.

Channels: walkable, blocks-LOS, z-delta, door (and locked), hazard (water, lava,
swamp), road. The instinct to describe every tile in sight is right; the delivery
is what matters. Four hundred tiles as flat MLP inputs is the worst available
option -- no weight sharing, no translation equivariance, four hundred features
each learned from scratch. The same tiles as a raster through a tiny CNN learn
"there is a corner to cut north-east" once and apply it in every direction.

**The z problem is the real difficulty.** UO is not 2D. Multi-storey buildings,
bridges, banks, the keep's unreachable perch. A flat top-down projection leaks the
second floor into the ground-level mask. The patch must be rendered at the
body's z-slab -- what `StandZ` would accept from here, which is stricter than
`CheckMovement` and is the thing the walk grid already gets wrong in places.
Driving stacks have the same overpass problem and handle it poorly; we have an
exact answer available and should use it.

The eight rays become redundant once this lands. Keep them through one run as
cheap insurance, then retire them.

### 4. The path as a polyline

Keep the pathfinder, and widen its channel. No driving stack makes the net
rediscover the road network -- the route arrives from the router as tokens. Our
three path scalars from `EncodePath` are exactly that prior, and the first
eight steps of `m_Steps` as a polyline of waypoint tokens is information we
already compute and throw away. The give-up and detour behaviour is currently
inferring from three bits what the planner knows exactly.

### 5. Auxiliary prediction heads

This is where the borrowed structure pays most, and it is nearly free for us.
UniAD's result is that supervising perception and prediction as side tasks makes
the planning features markedly better and more sample-efficient. We can label the
future *exactly*: predict each enemy's position one and two seconds out, whether
it will swing or cast next, and incoming damage over the next second. Dense
supervised gradient on top of a sparse RL reward, from rollouts we already
generate.

Cost is a logging pass -- the targets are the next few steps of the same
trajectory, so they are available offline from a saved rollout with no new shard
work at all.

### 6. Rotation augmentation: C4, not D4

The square tile lattice has symmetry group D4, order eight: four rotations and
four reflections. The eight step verbs, the eight terrain rays and the token
geometry all map to themselves under it, so augmenting a batch through the group
and permuting the action labels is exact free data.

**Only the four rotations are sound.** `Strafe` is `(facing + 2) & 0x7` -- a fixed
90-degree turn in one handedness. Under a reflection, strafing one way becomes
strafing the other, and there is no verb for it; the augmented label would be
wrong. So this is a 4x multiplier as the action set stands, and an 8x one only if
a mirrored strafe verb is added. `approach` and `retreat` are relative and
unaffected.

Worth doing after step 3, because terrain-shaped behaviour is what gains most
from it.

## Sequencing around the training fleet

A protocol-20 run (`t-world-20e`, 40M steps) started 2026-10-02 11:41 on eight
labs, ports 2595 and 2612-2618, with the learner chained to an export stage.
While it runs:

- **`ml/` is frozen.** Editing it kills every phase after the current one.
  `protocol.py`, `env.py`, `train_ppo.py` and `export_policy.py` all wait.
- **The C# tree is safe to edit but not to deploy.** The fleet copied the tree at
  its `prep` stage and will not re-copy; compile-check with
  `-p:OutDir=scratch` and do not write the root `Scripts.dll`, do not restart
  pub57 or any lab.
- **`ProtocolVersion` must not move yet.** The handshake check in `client.py` is
  strict equality, so a bumped shard refuses every attached trainer. If another
  session re-runs `prep` against a bumped tree, the run dies.

So the order of work is forced: step 1's shard half now, as a pure addition that
changes no width and no version; the Python half and the wire bump when the run
drains; step 2 after that, since the pointer head needs both ends at once.

## The compatibility contract

`rlnet-1` is the live format: a JSON header carrying `obs_dim`, `action_dim`,
`hidden` (exactly two), `obs_fields` and `actions` by name, then flat float32 for
a policy trunk, an action head and a separate value trunk. `RlNet.Load` already
accepts a *narrower* file than the shard speaks -- an older protocol's fields are
a prefix, and verbs past its head are never taken -- and refuses a wider one.
Eight field names and eighteen action names are required by name for the intent
readout.

The scene encoder is a different computation, not a wider one, so it needs
`rlnet-2` with a `kind` discriminator. `RlNet` keeps both paths: pub57 is live on
an `rlnet-1` policy and the fleet trains `rlnet-1`, so the new format must be
purely additive until a scene policy actually beats the MLP on the nine scripted
bars.

The name-indexed header is the right foundation for this. Token fields get names
on the same terms, so a scene policy that predates a token field can still load.

## Cost

`RlNet` is hand-rolled matmul loops over float arrays, and every driven body on
pub57 decides in-process. Rough arithmetic per decision:

| net | multiply-adds |
|---|---|
| current MLP (237 -> 128 -> 128 -> 73, plus value trunk) | ~95k |
| 24 tokens, project to 64, one attention block, two FFN | ~700k |

That is roughly 7x, and it needs measuring on the live shard rather than
estimating. Two mitigations, both of which should be in the first implementation:

**Cap tokens low.** Sixteen is plenty for a UO fight and most of the cost is
linear in the count.

**Cache the observer-independent half.** Ten bodies in one fight all encode the
same ten entities, and `hp_frac`, `casting`, `bandaging`, `is_caster` and the
type one-hot are identical for every observer. Only the geometry and relation
blocks are per-observer. Projecting the shared half once per entity per tick and
adding the per-observer part recovers most of the difference.

`[rlnet check` already compares the shard's forward pass against the exporter's
on a file of observations. That harness extends to the scene encoder and is the
only thing that will catch a transposed attention weight, which otherwise
presents as a policy that merely looks a bit worse.

## What has been verified

Step 1 is built and on the wire in a separate tree, `C:\localdocs\ServUO-scene`,
deliberately not named `ServUO-lab*` so the fleet scripts' glob never reaches it.
Game port 2620, RL bridge 2621, live world and economy off, `Concurrency=8`.

**The schema.** `ml/check_scene_schema.py` parses `RlScene.Fields`, the `At*`
offset constants and `protocol.TOKEN_FIELDS` and checks all three agree --
every constant names the field at its offset, the type one-hot and the bark
one-hot land where they should, and the shard's names match the trainer's in
order. This is the same class of guard as `PROTOCOL_VERSION` for the flat
vector, and it is worth as much: a disagreement here is silent, and trains a
column of zeros or a shifted index.

**The rows, live.** `ml/scene_probe.py` connects to a running shard, drives both
sides, and checks every row it receives. Across 77,808 rows from 400 steps of
3v3 party trials, poisoner-against-archer, and bots against orcs and trolls,
every invariant held: exactly one type bit per row, the self row always first
and always exactly one, the bearing a unit vector, `tok_dist` agreeing with the
offsets it was computed from, health in range, and -- the one that matters --
no row with `sheet_known` clear ever carrying a mana or stamina value. Scenes
ran 3 to 9 rows against a `MaxTokens` of 16, so nothing was truncated.

Eight fields were never non-zero, and all eight are accounted for:

| field | why |
|---|---|
| `tok_is_corpse`, `tok_is_door`, `tok_is_waypoint`, `tok_door_locked` | reserved by design; they arrive with steps 3 and 4 |
| `tok_dz`, `tok_is_neutral` | a lab arena is flat and has exactly two teams; these need the live world |
| `tok_mounted` | lab bots never ride |
| `tok_bandaging` | `Healing.cfg` has `Enabled=true`, and `CombatBandaging.InCombat` is true whenever a body has a living combatant, so `bandage_self` is illegal for the whole of a duel. The flat `self_bandaging` field has the same hole for the same reason. |

**Not yet verified.** `tok_dz` and `tok_is_neutral` want a run against the live
world rather than an arena, since that is the only place with floors above
floors and more than two sides. And nothing here exercises the encoder under
`RlNet`, which still reads `rlnet-1` and never sees a row.

## What it measured: the rows do not pay, at this scale

Step 1 was built, verified and trained. It lost. The numbers are on the canonical
Halberd bar, 1500 trials against a scripted foe, every arm trained to exactly
3,999,744 steps from scratch on an identical batch file with seed 0:

| arm | features | W | L | T | win |
|---|---|---|---|---|---|
| flat | 1365: the flat vector and the rows, slot-ordered | 307 | 1135 | 57 | **20.5%** |
| rows withheld | 237: the protocol-20 vector alone | 286 | 1164 | 50 | **19.1%** |
| scene | 256: attention over the rows, deep head | 44 | 1306 | 150 | **2.9%** |

The load-bearing row is the second. Withholding the entity rows **entirely**
costs 1.4 points against a 1.46-point standard error on the difference -- 0.96
sigma, which is nothing. The rows carry no signal the policy can exploit here,
so no reader architecture rescues them: the problem is the information, not the
attention. And the scene arm is not merely no better, it is seven times worse,
so the encoder actively costs.

A party bar (600 trials, 2v2 and 3v3, scripted foes) gave flat 9.3% and scene
5.8%, but it does not carry much weight: five of six matchups sit at the floor
for both arms, so about a hundred trials hold all the signal rather than six
hundred.

### What this does and does not license

It does **not** say entity tokens are worthless. It says that on lab duel and
small-party batches, at 4M steps from scratch, they add nothing measurable --
and that regime is one where the flat vector already covers the field. A duel
has two bodies, and `OBS_FIELDS` describes the foe in fourteen dedicated fields;
the party batches reach six. The shape the rows were meant to fix -- seven
allies counted and three shown, identity churning through distance-sorted slots
-- needs fights bigger than anything measured here. That regime exists on the
live world (RlWorld, N sides, the packs), and the measurement never went there.

So the finding is narrow and the conclusion is practical: **do not ship the set
encoder, and do not spend more on it until there is a measurement in the regime
it was designed for.** Building that measurement -- a world-scale bar with a
fixed opponent -- is the prerequisite for revisiting any of this, and is cheaper
than another encoder.

### What survives

The infrastructure is sound and verified, and none of it is wasted if the
question is reopened: `RlScene` builds the rows and its schema is cross-checked
against the trainer's (`ml/check_scene_schema.py`), the live rows hold every
invariant over 77,808 of them (`ml/scene_probe.py`), and `rlnet-2` round-trips
torch to numpy to C# at under 3e-06 with a policy that drives bodies in-process.
The protocol-21 wire is additive, so a shard speaking it is a superset of 20.

### What to do instead

Step 2, the pointer head, is the one piece this result does not damage -- and it
turns out not to need the rows at all. Its value was never extra information; it
was collapsing verb-times-slot into verb-plus-target, so that adding a targeted
verb costs one logit instead of `AllySlots` and all the targeting evidence
trains one mechanism. The three `ally{k}_*` blocks already in the flat vector are
enough to point at. That makes it buildable on the protocol-20 observation,
measurable on its own, and independent of everything above -- which is where the
next effort should go.

### Errors in the measurement, for the record

Four, all mine, three caught before they reached a reported number:

- The first A/B confounded attention with depth: the extractor put the flat
  vector through its own `Linear+Tanh` and a head, so the scene arm crossed four
  tanh layers to the action head where the control crossed two. `--scene-thin`
  fixes it.
- A batch keeper scoped to both shards queued **training** trials onto the shard
  running an evaluation, destroying one bar. A keeper must never touch a shard it
  is not responsible for.
- `cd <dir> && nohup ... &` backgrounds the `cd` with everything else, so the
  follow-up `lab.sh` calls ran from the session's own directory and reached
  **pub57**, the live shard, setting its CombatLab concurrency to 8. Restored to
  60. Use absolute paths for `lab.sh`, never a relative one after a backgrounded
  `cd`.
- Because of that, the thin arm trained at concurrency 60 against 48 env slots,
  so agents were dropped and held and its rollout was incoherent (win-ish 0.21
  against 0.42-0.53 for every other arm). Re-run at 8. The earlier guess that
  this was a conditioning problem with un-bounded `LayerNorm` output was wrong.

## The pointer head: built, verified, not established

Step 2 in its cheap form -- the nine ally-slot verbs computed from one shared
scorer instead of nine independent rows of `action_net`, with the action space,
the wire and the shard untouched (`--pointer` in train_ppo.py). The sharing is
not inferred, it is verified: swapping ally0's and ally1's seven observation
fields swaps their logits exactly, to 0.00e+00, which nine independent rows
could not do. Perturbing one ally moves only that ally's three logits. The
layout is derived from `ACTION_INDEX` and `OBS_INDEX` and asserts the
spell-major ordering rather than hardcoding it, and the optimiser is rebuilt
after `action_net` is replaced -- without which the head would silently never
train.

Measured against the rows-withheld arm, which is the matched control: same 237
features, same depth, the head is the only difference. Both at exactly
3,999,744 steps, seed 0, identical batch.

| bar | pointer | noro | diff | sigma |
|---|---|---|---|---|
| **Halberd 1v1 (control)** | 15.7% | 19.1% | **-3.4** | 2.46 |
| PartyHeal | 74.5% | 72.5% | +2.0 | 0.79 |
| PartyMid | 41.7% | 29.7% | +12.0 | 4.37 |

**The first row is a control, and it is why this is not a result.** In a 1v1 the
nine slot verbs are masked out, so the pointer head cannot influence a single
decision on the Halberd bar. The two checkpoints nevertheless differ there by
3.4 points at 2.46 sigma, and their timeout counts differ ninefold (457 against
50 of 1500). That is a measured, significant policy-level difference between the
two runs in a setting where the mechanism under test does nothing. So the party
gains cannot be cleanly credited to the head.

What the pattern does show is a differential: this checkpoint is worse at
duelling and better at party fighting, and the head only acts in party fights.
That is consistent with the head helping where it can act -- a pure "worse
policy" should be worse everywhere -- and it is also consistent with one run
landing at a different point on a duel-versus-party trade-off, which the
training batch contains both of. One run cannot separate those.

### Three seeds, and where the effect actually lives

Three seeds per arm, every run at exactly 3,999,744 steps, paired by seed, with
the Halberd 1v1 bar as a control because the nine slot verbs are masked out in a
duel and the head cannot act there at all.

| | seed 0 | seed 1 | seed 2 |
|---|---|---|---|
| PartyMid difference | +12.0 | +21.8 | +9.8 |
| PartyHeal difference | +2.0 | +6.2 | -8.0 |
| Halberd difference (control) | -3.4 | +8.7 | +3.5 |

Control-corrected, the control subtracting the per-seed policy-level offset:

| | values | mean | p (df=2) |
|---|---|---|---|
| PartyMid | +15.4, +13.2, +6.4 | **+11.6** | **0.050** |
| PartyHeal | +5.4, -2.5, -11.5 | -2.9 | 0.62 |
| control alone | -3.4, +8.7, +3.5 | +2.9 | 0.49 |

The control is not distinguishable from zero, which is the check that the
correction is not manufacturing the result. PartyMid sits exactly on p = 0.05
with three seeds, which is suggestive and not a demonstration -- and the
two-seed version of this looked much tighter (+15.4, +13.2, spread 2.2) purely
by luck, which is the argument for not stopping at two.

**Where the effect lives.** PartyMid and PartyHeal differ in two ways at once
-- template mix and count parity -- so a 2x2 was run over the seed-0
checkpoints, which needs no training:

| | favourable counts | even counts |
|---|---|---|
| mage templates | +5.4 | +6.7 |
| mixed templates | +0.1 | **+15.4** |

Neither factor acts alone. Template mix helps at even counts (+6.7 to +15.4) and
does nothing at favourable counts (+5.4 to +0.1); count parity does nothing for
mage parties and matters enormously for mixed ones. It is an interaction: the
benefit appears only where melee-template parties meet even-strength opposition,
which is exactly where allies die and ally-healing decisions carry weight. In
easy fights nobody needs healing, and mage parties kite and take less sustained
damage. That is mechanistically coherent for what the head does, and it is one
seed per cell against cell noise of roughly five to seven points, so it is an
indication rather than a finding.

**Two bars were built badly before one worked.** Bar B eased the counts AND used
weak creature foes, putting both arms at 80% and blinding the cell; PartyHeal
ceilinged for the same reason. The rule, learned three times: ease the counts or
the opponent, never both. The cleanest bar of the whole exercise was mage-only
at even counts -- 59% base rate, zero timeouts of 600.

### The grid at three seeds: a template-conditional benefit

The single-bar result was ambiguous and the single-seed explanations for it were
wrong twice over, so the 2x2 was filled out to three seeds in every cell --
twelve paired measurements, each the pointer arm minus the rows-withheld arm,
each corrected by that seed's Halberd control.

| | favourable counts | even counts | row mean |
|---|---|---|---|
| mage-only parties | -2.9 | +1.3 | **-0.8** |
| mixed (melee) parties | +9.6 | +11.6 | **+10.6** |

Pooled by template condition, six observations each (three seeds x two count
regimes):

| condition | mean | sd |
|---|---|---|
| mage-only | **-0.8** | 6.9 |
| mixed templates | **+10.6** | 6.4 |

Difference **+11.4 points**, SE 3.8, t = 2.98 at df ~10, which clears p < 0.05.
The direction holds in 11 of the 12 cell-seeds, it survives in both count
regimes, and the control bar stays indistinguishable from zero (+2.9, p 0.49).

**So: the pointer head helps parties containing melee templates by about eleven
points, and does nothing for mage-only parties.** The mechanism fits what the
head does. `gm-halberd` carries Magery 100 for heals but fights in melee under
sustained damage, so which ally gets the heal matters; mages kite, take less
sustained damage, and heal less consequentially. A head that shares targeting
evidence across the nine slot verbs should pay off exactly where allies are
actually dying, and that is the cell pattern observed.

### The fourth seed: the pooled effect holds, the single-bar one does not

A fourth seed was run on the mixed/even cell and its control. It came in at
**+1.3**, well below the first three, which moves that cell from +11.6 to +9.1
and widens its spread:

| cell | n | values | mean |
|---|---|---|---|
| mage / favourable | 3 | +5.4, -2.6, -11.5 | -2.9 |
| mage / even | 3 | +6.7, -4.8, +2.1 | +1.3 |
| mixed / favourable | 3 | +0.1, +17.3, +11.5 | +9.6 |
| mixed / even | 4 | +15.4, +13.1, +6.4, +1.3 | **+9.1** |

Two consequences, pulling opposite ways.

**The single-bar result is no longer significant.** PartyMid alone at four seeds
is mean +9.05, sd 6.42, t = 2.82 at df 3, and df 3 needs |t| > 3.18. So it has
moved from exactly p = 0.050 at three seeds to roughly p = 0.07 at four. Leaning
on that number at three seeds was a mistake; it was always a single bar at the
threshold.

**The pooled template comparison survives.** Mage-only -0.8 (n=6) against mixed
+9.3 (n=7), difference **+10.1**, SE 3.81, t = 2.65 at df ~11, which still
clears p < 0.05. The four controls average +1.1 and remain indistinguishable
from zero. This is also the analysis that was pre-specified as primary before
any of it was seen, which is the only reason it is worth anything.

So the finding is the template-conditional one -- about ten points for parties
containing melee templates, nothing for mage-only parties -- and it rests on
pooling the grid, not on any one bar.

### The drift pattern: retracted

Earlier the rows-withheld arm appeared to decline monotonically with seed on
every party bar, and that was recorded here as a probable confound. **A fourth
seed removed it.** noro's PartyMid reads 29.7, 26.0, 22.3, **34.7** -- no trend.
Three strictly decreasing orderings is about 0.5% by chance, and that is
evidently what it was.

Two corrections worth keeping with it. The decline never held on the Halberd
control at all (19.1, 13.3, 20.1, 20.7), so "every bar" was wrong when it was
written -- it was the party bars only. And CPU contention could not have caused
it regardless: FastClock's pump advances virtual time in explicit StepMs
increments and runs `Timer.TimerThread.StepOnce`, both delta queues and
`Timer.Slice` after every step, with `Allowance()` only a ceiling that `fast
max` skips, so a loaded machine costs throughput and leaves the content of a
fight identical.

That makes four patterns asserted from three or fewer observations and
subsequently withdrawn in this exercise. The rule stands and deserves repeating:
**on this rig, three points are not a pattern.**

### The drift confound, which pairing only partly absorbs

The rows-withheld arm declines monotonically with seed number on every bar:
PartyHeal 72.5 / 68.7 / 63.7, PartyMid 29.7 / 26.0 / 22.3, mage-even 59.0 /
57.3 / 54.2. Three strictly decreasing orderings is about 0.5% by chance, so it
is systematic, and the architecture never changed. **The cause is unknown.**

CPU contention was the obvious hypothesis and it is wrong. FastClock's pump
advances virtual time in explicit StepMs increments and runs
`Timer.TimerThread.StepOnce`, both delta queues and `Timer.Slice` after every
single step; `Allowance()` is only a ceiling, and under `fast max` with
unbounded Speed that check is skipped entirely. Virtual time therefore never
outruns processing, so a loaded machine costs wall-clock throughput and leaves
the content of a fight identical. Whatever drives the decline, it is not the
machine being busy.

What remains: the keepers re-queued the training batch on a fixed 400-second
wall-clock timer, so a slower run received more top-ups spread differently
through its training, which could shift the mix of trial types a run actually
saw late on. That is a hypothesis, not a finding. Three strictly decreasing
orderings is also only about 0.5% by chance, which is unlikely but not
impossible with n=3.

Pairing absorbs this where both arms drift together, which they do on mage-even
(the pointer arm declines 62.3 / 61.2 / 59.8 alongside it). They diverge on
PartyMid. So the confound is mitigated and not eliminated, and any future seed
series on this rig should hold the machine's load constant across runs rather
than filling idle shards opportunistically the way this one did.

### Three conclusions withdrawn along the way

Worth recording because the pattern is the lesson, not the individual errors:

1. **A matchup-level story** -- "helps against macers, hurts against katanas,
   in both bars" -- built on cells of 100 trials whose resolved subsets were as
   small as 11 to 35 fights, giving cell errors of plus or minus 15 to 20
   points. It did not replicate on a second seed.
2. **An interaction** -- "the effect needs both mixed templates and even counts"
   -- which rested on one seed per cell. A second seed moved the
   mixed/favourable cell from +0.1 to +17.3 and the interaction dissolved into a
   main effect.
3. **A tight two-seed estimate** -- PartyMid corrected at +15.4 and +13.2,
   spread 2.2, which looked like a clean signal. The third seed came in at +6.4
   and the spread widened to 9.0.

Each looked clean at the time. Each was a small sample dressed as a pattern. The
working rule that came out of it: **no cell with fewer than three seeds should be
interpreted at all**, and cell spreads here run 9 to 17 points.

**Verdict: not established, and worth finishing properly.** Unlike the set
encoder, nothing here argues against the mechanism: the structural property is
verified, it costs nothing on the wire or in the shard, and both party bars lean
the right way. Three or more seeds per arm would settle it, and the control bar
should be run every time, because it measures the noise floor for the pair being
compared rather than assuming one.

The honest sequence, for the record: the control was built after the +12.0 was
seen, not before -- but the reading of it was committed to before it returned.

## How to measure an architecture change here

The hard part of this work was not the encoder, it was getting an instrument
that could see anything. Five training runs and four bars, and most of what was
learned is about measurement.

**One training run per arm cannot support a claim about a few points.** Every
arm here was a single run at seed 0. The rows-withheld arm beat the
rows-included arm by 15.3 points on one bar (5.6 sigma) and lost to it by 1.4 on
another -- the two bars disagree in sign, which is direct evidence that the
between-run component is comparable to or larger than the architecture effect
being chased. Those differences conflate the architecture with PPO
stochasticity, data order, and shard timing. **Three or more seeds per arm, or
no claim about anything under ~10 points.** What survived here did so only
because two variants lost by ~16 points at ~11 sigma, which no amount of run
variance explains.

**A bar at a floor or a ceiling measures nothing.** The first party bar floored
the baseline at 9.3%, with five of six matchups at zero, so a hundred trials of
six hundred carried all the signal. The second ceilinged it at 81.2%, four of
six at 90-100%. Both were useless, and the second was useless in a way that
looks like success. Calibrate against the BASELINE until it sits in the 25-75%
band, and tune difficulty against the baseline only, never against the arm under
test.

**Timeouts are not losses, and a bar full of them measures the wrong thing.**
Adding bodies to tanky opponents does not make a fight harder, it makes it
unresolvable: halberds against five orcs came out 20% win with 80 of 100 timing
out, which measures whether a fight finishes. Check the timeout column before
believing a win rate.

**Match the bar to the mechanism.** The canonical Halberd and Mage bars are
1v1, so the nine ally-slot verbs are never legal in them -- those bars cannot
measure an ally-targeting head at all, whatever it does. Only bodies with Magery
can cast the ally heals, so the bar for that mechanism is mage-heavy by
necessity rather than by convenience.

**The training return is not a result, and on this batch it is barely a
signal.** Most of the training batch is self-play with one policy on both sides,
so return sits near zero and win-ish near 0.45 whatever the policy learns.
`evaluate.py` says so in its own docstring. The one time a training curve was
worth reading it was diagnosing a bug, not an architecture: an arm stuck at
win-ish 0.21 while every other sat at 0.42-0.53 turned out to be training
against a shard at concurrency 60 with 48 env slots, so most agents were dropped
and held.

**Operational traps that cost real measurements here.** A batch keeper scoped to
two shards queued training trials onto the shard running an evaluation and
destroyed that bar; the result looked plausible and was only caught because the
numbers came back byte-identical to an earlier file, `ls -t` having handed over a
stale summary. Always check a summary is newer than the run that was supposed to
produce it -- `ml/bars_pointer.sh` refuses to report one that is not. And
`cd <dir> && nohup ... &` backgrounds the `cd` with everything else, so later
relative `lab.sh` calls run from the session's own directory; that reached the
live pub57 shard and changed its concurrency. Call `lab.sh` by absolute path.

## Against the deployed model: the head-to-head bar

Every number above is against a scripted ladder. The question that matters for
deployment is a different one -- what the new checkpoint does against the
policy actually running on pub57 -- and the lab had no bar for it, so one was
built (2026-10-03): `ml/h2h.py`, `Config/CombatLabH2H.txt`, `ml/h2h_v1.sh`,
`ml/h2h_sum.py`.

**How it works.** A lab trial has a side under test (team 1) and an opposing
side (team 2), and the observation carries which one an agent is on (`team`,
field 39: 0.0 on team 1, 1.0 on team 2). So one evaluator holds two checkpoints
and routes every agent's step to the one that owns its side; both sides are on
the wire, nothing is scripted, and the shard scores team 1 as it always has.
Both sides take the argmax, the bars' convention -- the env's frozen-partner
path samples while the model under test takes the argmax, an asymmetry a
head-to-head cannot carry. A checkpoint older than the protocol is fed the
first 237 columns of the packed row, which is exactly the observation it was
trained on (the flat vector is laid first), so the deployed `t-world-20d` plays
unaltered. The bar is eight matchups of a hundred -- halberd and mage, mirror
and cross, as duels and as 3v3 -- and it is run twice with the checkpoints
swapped, because the arena's two sides are not symmetric: the deployed
halberds took 37 of a hundred 3v3s against the control's mages from team 1 and
4 from team 2. Only the sum over both orders is a score.

**Deployed `t-world-20d` against the two 4M arms, both orders summed, 1600
trials a pairing.** `s21-noro` is the rows-withheld control, `s21-ptr` the
pointer head, both seed 0, both 4M from scratch; 20d is the end of a lineage
of 40M-step stages and has seen roughly fifty times the training.

| matchup (20d plays / 4M plays) | 20d v noro | 20d v ptr |
|---|---|---|
| duel, halberd mirror | 40 - 12, 148 T | 30 - 3, 167 T |
| duel, mage mirror | 184 - 13 | 130 - 63 |
| duel, 20d mage / 4M halberd | 197 - 0 | 85 - 0, 115 T |
| duel, 20d halberd / 4M mage | 84 - 67, 49 T | 113 - 82 |
| 3v3, halberd mirror | 3 - 0, 197 T | 0 - 0, 200 T |
| 3v3, mage mirror | **38 - 160** | 134 - 60 |
| 3v3, 20d mage / 4M halberd | 189 - 1 | 200 - 0 |
| 3v3, 20d halberd / 4M mage | **41 - 154** | **56 - 142** |
| total, 20d share of decided | 65.6% (776 - 407, 413 T) | 68.1% (748 - 350, 502 T) |

**Reading it.** The deployed model owns the duels, as fifty times the training
on a duel-heavy diet should; a 4M arm from scratch was never going to be a
deployable replacement, and the duel rows say nothing about the pointer head.
The party rows are the finding. Both 4M arms' mage parties beat the deployed
halberd parties three to one from either side of the arena, and the control's
mage party beats the deployed mage party **four to one** (160 - 38). The
deployed policy learned its party play from the world's fights; the 4M arms
learned theirs from 3v3 self-play in the lab, and in the lab's 3v3 regime that
shows. It is the first measurement that says 20d has a party weakness a
lab-trained policy does not -- with the caveat that this is the regime the 4M
arms trained in and 20d did not, so it is a weakness in the lab's 3v3, not yet
a demonstrated one in the world.

The pointer arm's mage party, by contrast, loses the mirror to 20d (60 - 134)
where the control's wins it. One seed, one pairing; by this document's own
rule it is not interpreted until the direct pointer-against-control
head-to-head lands, which is running.

The halberd 3v3 mirror timed out 397 times in 400 across both pairings. Melee
parties under either policy stand off; in the world the same stand-off (56% of
live fights) is what the motives and `Compel` were added for, and the lab
applies no tilt, so this is the net alone.

**What follows from it.** Two arms were started the moment the bar reported,
warm-started from 20d itself so the next comparison is budget-matched:
`s21-w20d-ptr` (`--pointer --init t-world-20d`) and `s21-w20d-flat`
(`--flat-only --init t-world-20d`), seed 0, 4M steps, the s21 batch, concurrent
on two shards. The pointer warm start adopts 20d's plain head exactly (the 64
ordinary verbs' rows copied; raw logits and value identical to 20d to 0.00e+00
before training) and gives the fresh slot scorer an output bias equal to the
mean of 20d's slot-verb biases (+8.79), so those verbs start near the prior
20d had for them -- a verb that starts far below the head's top logit is never
explored, the protocol-16 lesson. When they land: this bar against 20d in both
orders for each, the direct pair, and the scripted bars with the Halberd
control.

### The direct pair, seed 0: the mirrors carry the information

`s21-ptr` against `s21-noro`, same budget, same batch, same seed, both orders:

| matchup (ptr plays / noro plays) | ptr - noro | T |
|---|---|---|
| duel, halberd mirror | 4 - 0 | 196 |
| duel, mage mirror | 115 - 68 | 17 |
| duel, ptr mage / noro halberd | 200 - 0 | 0 |
| duel, ptr halberd / noro mage | 0 - 95 | 105 |
| 3v3, halberd mirror | 0 - 0 | 200 |
| 3v3, mage mirror | **21 - 177** | 2 |
| 3v3, ptr mage / noro halberd | 200 - 0 | 0 |
| 3v3, ptr halberd / noro mage | 0 - 90 | 110 |

The cross matchups are 200 - 0 both ways -- between these two policies a mage
beats a halberd whoever drives it -- so they say nothing about the arms and
the total (55.7% to the pointer) is an artefact of them. The mirrors are the
measurement: the pointer arm's mage wins the duel mirror (63%) and its mage
*party* loses the 3v3 mirror **nine to one**. That is the same cell the
scripted bars put at +1.3 for the pointer head and the same cell in which the
control beat 20d four to one while the pointer arm lost to it. A scripted bar
measures a policy against a fixed opponent; a self-play mirror measures it
against a policy of the same strength that has learned the same regime, and
they disagree here. One seed -- and the next section is what one seed was
worth.

### The direct pair at four seeds: a coin flip with large margins

Seeds 1 to 3 of both arms, measured the same way, both orders each (1600
trials a seed). The pointer arm's share of the decided fights in each mirror:

| mirror | seed 0 | seed 1 | seed 2 | seed 3 | mean |
|---|---|---|---|---|---|
| 3v3 mage | 10.6% (21-177) | 61.7% (121-75) | 8.7% (17-179) | 65.7% (130-68) | 36.7%, sd 30 |
| duel mage | 62.8% (115-68) | 41.6% (79-111) | 23.0% (45-151) | 90.7% (166-17) | 54.5%, sd 29 |
| 3v3 halberd | 200 T | 56.4% (31-24, 145 T) | 200 T | 194 T | stand-off |
| duel halberd | 196 T | 86.3% (107-17) | 197 T | 191 T | stand-off |

The 3v3 mage mirror that read nine to one against the pointer head at seed 0
reads nine to one against it again at seed 2 and roughly two to one *for* it
at seeds 1 and 3. Mean 36.7%, standard deviation 30 points across four seeds:
t = -0.9 against an even split, nothing. The duel mirror does the same with
the signs shuffled. This is the fifth pattern in this document asserted from
too few observations and withdrawn by the next ones, and it is the same
lesson in a sharper form: a self-play mirror between two independently trained
policies is decided by *which style each seed converged to*, and the margins
are 90/10 either way. That makes it a very loud instrument and a nearly
useless one for an architecture question at four seeds. It does not refute the
scripted-bar result (pooled, pre-specified, controlled, p < 0.05) and it does
not support it; it measures something else.

Two controls were run to put numbers on that, both orders where it matters:
the deployed model against itself (the arena's side asymmetry and the noise
floor with no policy difference at all), and the rows-withheld control at seed
0 against itself at seed 1 (same architecture, same budget, different seed --
the mirror's swing when there is no architecture to measure). They are below.


### The two controls: the arena's side, and the seed

**The deployed model against itself** (800 trials; both orders are the same
experiment, so one suffices). Identical weights on both sides, and team 1 won
**151 to 286** of the decided fights, 34.6%. The 3v3 mage mirror went 32 to 65
against team 1 with nothing but the side differing; the cross matchups put it
plainly -- team 1's mages against team 2's halberds 39 to 39, team 1's halberds
against team 2's mages 7 to 85. The arena hands side 2 roughly two-to-one
odds. The both-orders fold cancels that exactly, and it is why no single-order
row in this document is read on its own.

**The control arm's seed 0 against its seed 1**, both orders, 1600 trials. Same
architecture, same budget, same batch, nothing different but the seed:

| mirror | seed 0 - seed 1 | T |
|---|---|---|
| 3v3 mage | **185 - 14** | 0 |
| duel mage | **36 - 164** | 0 |
| 3v3 halberd | 0 - 0 | 200 |
| duel halberd | 4 - 1 | 195 |

Seed 0's mage party beats seed 1's thirteen to one; seed 1's mage beats seed
0's in the duel four to one. There is no architecture here to measure, and the
mirrors swing 93/7 anyway. That is the instrument's noise floor, and the four
seeds of the pointer pair above (10.6, 61.7, 8.7, 65.7% in the 3v3 mage
mirror) sit inside it. A self-play mirror between independently trained
policies measures which converged style beats which, and it says so at
ninety-to-ten; it cannot see an architecture change behind that at any seed
count this rig will reach in an evening. The scripted bars with the Halberd
control remain the instrument for the head; the head-to-head bar is for the
question it was built for -- what a candidate does against the policy that is
actually deployed -- and even there only the both-orders sum, and only against
this noise.

### The pointer head in-process: `rlnet-3`

A pointer model cannot ship as `rlnet-1`: the nine slot-verb logits are not a
linear function of the latent. So the shard learned a third format
(2026-10-03): `ml/export_pointer.py` writes `rlnet-1`'s layout with the plain
head's 64 rows in the head's place, then after the value head the spell
embedding and the two scorer layers; `RlPointerNet.cs` scores the nine
(spell, slot) pairs from the second hidden layer, the embedding and the named
ally's seven fields -- resolved by name from the header, so the head does not
depend on where the ally blocks sit -- and `RlNet.cs` dispatches on the
header, reading the file as `rlnet-1` up to the last tensor. The exporter's
numpy reference agrees with the checkpoint's torch forward pass to 5e-06 on
the raw logits; the shard's boot self-check (`CombatLab.RlNetSelfCheck`
against `<policy>.check`) ran the C# transcription on 64 observations and
agreed with that reference to 1.9e-06 on logits and 2.1e-07 on value, with the
masked argmax identical on every row. The scene tree compiles clean with it;
pub57 has none of it and does not need it until a pointer model has won.

## The warm start: a regression, and what a fine-tune costs

Both arms warm-started from `t-world-20d` saved at exactly 3,999,744 steps
(2026-10-03 23:17 and 23:24) and were measured four ways at once: against 20d
in both orders, against each other in both orders, and on the scripted PartyMid
bar with the Halberd ladder as the control. 20d itself was then put on the same
two scripted bars on the same shard, because its 50% Halberd figure came from
the fleet's labs and this comparison needed the number from here.

| | 20d | w20d-flat | w20d-ptr | 4M from scratch (noro / ptr, seed 0) |
|---|---|---|---|---|
| HalberdEvalAll, 1500 | **60.5%** (908 W, 274 T) | 16.3% (245 W, 500 T) | 8.5% (128 W, 283 T) | 19.1% / 20.5% |
| PartyMid, 600 | **39.0%** (234 W, 158 T) | 24.5% | 20.5% | 29.7% / 41.7% |
| head-to-head v 20d, both orders, 20d's share of decided | -- | 65.1% (680 - 365) | **87.7%** (891 - 125) | 65.6% / 68.1% |
| w-ptr v w-flat, both orders | -- | 53.0% (592 - 526) | 47.0% | -- |

**Four million steps of fine-tuning on the scene batch took the deployed
policy from 60% to 16% on the duel ladder and from 39% to 25% on the party
bar.** The pointer arm fell further on every instrument (8.5%, 20.5%, 87.7%
against), and its direct pair against the flat arm is 47%, which after the
controls above is noise. The difference between the two warm arms is one seed
and is not read; the regression is the finding, and it is not subtle.

So the deployed model beats every policy built in this exercise -- the two 4M
arms from scratch at 66-68% of decided fights, the two warm arms at 65% and
88% -- and nothing here is a candidate for pub57.

**Why a warm start lost ground.** The arms were initialised to 20d exactly
(the flat arm by name-matched copy; the pointer arm with its plain head
adopted row for row and its raw logits and value identical before the first
update) and then trained on `CombatLabSceneTrain`: two duel templates, four
party lines, two creature lines, self-play throughout. 20d's lineage trained on
the 243,000-line `Multi18Mixed` batch -- eighteen templates, the scripted
ladder on one side and the policy on the other, self-play across all eighteen
-- alongside the live world. The Halberd rows say what happened: the warm
arms lose outright to the alchemist, the archers, the poisoner and every mage
(w-ptr 0 of 100 against gm-alchy, 0 against gm-bowman), templates that are
not in the scene batch at all and that 20d beats 80-93% of the time. That is
forgetting through a narrow diet, and 4M steps is enough for it. Two other
suspects stand behind it: a warm start was made without `--critic-warmup`, so
the first updates ran on a critic fitted to the world's returns rather than
this batch's; and the learning rate is the constant 3e-4 the from-scratch runs
use, which a converged policy may not survive.

**Three single-factor arms were started at 00:11** (2026-10-04), each
`--flat-only --init t-world-20d`, seed 0, 4M steps, differing from the first
warm pair in exactly one thing: `s21-w20d-flat-diet` trains on
`CombatLabWarmDiet.txt` (12,000 lines sampled from Multi18Mixed interleaved
with two copies of the scene batch's party and creature lines, shuffled so the
queue is a mixture and not a curriculum); `s21-w20d-flat-cw` keeps the scene
batch and adds `--critic-warmup 500000` (the actor frozen while the critic
re-fits); `s21-w20d-flat-lr` keeps the scene batch at `--lr 5e-5`. Each is to
be measured on the same two scripted bars and against 20d in both orders.
The pointer head waits on this: there is no point measuring a head on top of
a fine-tune that costs forty points on the ladder, and whichever factor
restores 20d's duel strength is the recipe the pointer pair reruns under.

**On the party weakness.** 20d's own PartyMid rows locate the weakness the
head-to-head exposed: its mage party loses **0 of 100** to three scripted
katanas and 0 of 100 to three scripted macers, while beating the trolls 90-0;
its halberd party against three katanas times out 89 times in 100. The
from-scratch 4M arms, trained in 3v3 self-play, take 16-19% of those same
mage-against-melee rows and their mage parties beat 20d's three and four to
one. A policy trained on the world's fights has not learned what a lab mage
party does against three swordsmen, which is a real gap in the deployed
policy and a cheap one to close -- those are lab lines -- once a fine-tune
recipe exists that does not forget the ladder while learning them.

### The three arms: it was the learning rate

All three saved at 4M actor steps (2026-10-04, 02:05-02:20) and were measured
the same way as the first warm pair, on the same shards, 20d's own numbers
from the night before as the reference. One seed each.

| arm (flat head, from 20d, 4M) | HalberdEvalAll | PartyMid | v 20d both orders, 20d's share |
|---|---|---|---|
| 20d itself | 60.5% | 39.0% | -- |
| first warm pair, lr 3e-4, scene batch | 16.3% | 24.5% | 65.1% |
| `-diet`: fleet-like batch, lr 3e-4 | 20.7% (624 T) | 25.2% | 55.7% |
| `-cw`: scene batch, critic warm-up 500k, lr 3e-4 | 38.4% | 24.0% | 73.0% |
| **`-lr`: scene batch, lr 5e-5** | **51.7%** | **37.3%** | **49.2%** (532 - 550) |

The learning rate is the factor. At 5e-5 the fine-tune kept 52 of 20d's 60
points on the duel ladder and 37 of its 39 on the party bar, and against 20d
itself it is even over 1600 trials -- with the party rows won outright (its
mage party against 20d's halberds 197 - 0, against 20d's mages 154 - 45) and
the duels narrowly lost (the mage mirror 47 - 138, the crosses even). The
diet did not help at 3e-4 -- the mixed batch produced a policy that times out
624 duels in 1500 -- and the critic warm-up recovered less than half the
ladder. A converged policy under PPO at the from-scratch learning rate is
pushed off its optimum within the first few hundred thousand steps whatever it
is fed; at a sixth of that rate it moves slowly enough to learn the new lines
without losing the old ones. The thirty-five-point gap between 16.3% and 51.7%
is far outside the nine-to-seventeen-point seed spread seen in this exercise,
so the direction is not in doubt; the exact magnitudes are one seed each and
are not.

**`s21-w20d-flat-lr` is the first policy built here that is not a regression
from 20d**: even head-to-head overall, nine points behind on the duel ladder,
and clearly ahead in the lab's party regime, which is the gap the head-to-head
bar found in 20d in the first place. It is a plausible deployment candidate
after a fresh-world round, which this tree cannot run; that is the fleet's
instrument.

**Next, under that recipe.** The pointer head gets its budget-matched test
from a strong init: `s21-w20d-ptr-lr-s0` (`--pointer --lr 5e-5`, seed 0,
paired with the existing flat arm) and a second seed of both
(`s21-w20d-ptr-lr-s1`, `s21-w20d-flat-lr-s1`); and one more point on the
learning-rate curve, `s21-w20d-flat-lr2-s0` at 2e-5, to see whether the nine
points left on the ladder are the rate or the batch. Four shards, four arms,
the same measurement after.

### Cycle 3: the pair under the recipe, and two candidates

Four arms from 20d at 4M steps, all saved by 04:55 (2026-10-04), measured on
the same two scripted bars and against 20d in both orders. With the earlier
`flat-lr` that is six low-rate fine-tunes in all; 20d's own row is the one
measured on these shards.

| arm (from 20d, 4M, scene batch) | lr | seed | Halberd | PartyMid | 20d's share, head-to-head |
|---|---|---|---|---|---|
| 20d itself | -- | -- | 60.5% | 39.0% | -- |
| flat | 5e-5 | 0 | 51.7% | 37.3% | 49.2% |
| **pointer** | 5e-5 | 0 | **72.2%** | 30.3% | 47.0% |
| flat | 5e-5 | 1 | 55.4% | 20.3% | 53.0% |
| pointer | 5e-5 | 1 | 57.1% | 35.2% | 52.9% |
| flat | 2e-5 | 0 | **67.1%** | 30.5% | 46.2% |

**The recipe holds.** Every low-rate arm is within four points of even against
20d over 1600 trials, where the 3e-4 arms lost 65-88% of decided fights, and
two of the six beat 20d on the duel ladder by seven and twelve points -- the
scene batch's two self-play duel lines are ladder-relevant, and at this rate
the policy learns them without forgetting the other thirteen templates. The
party rows against 20d go the same way for all six: the arm's mage party beats
20d's halberd party 168-198 to 4-28, and beats 20d's mage party in five of six
arms (the sixth, pointer seed 0, 90-107). The duels go narrowly to 20d (its
mage wins the mirror 55-73% against five of the six).

**The pointer head under the recipe: not resolved.** Paired by seed, pointer
minus flat: Halberd +20.5 and +1.7, PartyMid -7.0 and +14.9, head-to-head
share -2.2 and -0.1. The Halberd bar is 1v1, where the head is masked out, so
a twenty-point gap there between two arms from the same weights is the
fine-tune's own run variance -- the control-corrected PartyMid differences are
-27.5 and +13.2, and by this document's rule two seeds whose spread is forty
points say nothing. What the two pointer arms do show is that the head costs
nothing that can be seen: both are as good against 20d as the flat arms, and
seed 0 holds the best ladder score of the exercise. The from-scratch grid
(pooled, pre-specified, twelve-plus-one cells, p < 0.05 for mixed parties)
remains the only measurement that resolved the head, and its +10 points was
on 4M policies at 20% on the ladder; whether it survives on a 60-70% policy
is a question for a seed series under this recipe, four or more seeds per arm,
which is a day of shard time rather than a night.

**Two candidates and the gate.** `s21-w20d-flat-lr2-s0` (67.1 / 30.5 / 46.2,
an `rlnet-1` policy pub57 can load today) and `s21-w20d-ptr-lr-s0` (72.2 /
30.3 / 47.0, `rlnet-3`, which pub57 does not have) are each even with 20d
head-to-head, ahead of it on the duel ladder, behind it on the scripted party
bar (where every fine-tune lost the halberd-party rows 20d wins -- turtles
64% to 3-40%, orcs 77% to 21-62% -- while fixing the mage-party zeros to
8-27%), and ahead of it in party-against-party. Both are exported with their
check files. **Neither is deployed.** The standing rule for pub57 is a
fresh-world round and the bars before a model ships, and the round is the
fleet's instrument -- the world labs, `headtohead5.sh`, the scaffold -- which
these trees do not have and which belongs to the thread running the fleet.
Lab bars have not predicted world behaviour before (the stand-offs that
motivated the motives were invisible in the arena), and a fine-tune that
reshapes party play on a batch with no world in it is exactly the case the
gate exists for. The recommendation is to put `flat-lr2-s0` through the round
against 20d; if it holds, it is a better duelist and a better party than the
incumbent at the cost of its scripted-party rows, and the pointer candidate
follows once `rlnet-3` is in pub57's tree.

## Step 5, taken: prediction heads on the policy latent

The plan's fifth step, brought forward on 2026-10-04 at the user's direction,
with the targets widened to what was asked for: **the foe's next events, each
ally's next verb, and the damage this body is about to take.** Everything
below is measured under the recipe from the night before -- warm start from
20d, learning rate 5e-5, 4M steps, the scene batch -- paired by seed with the
flat-head controls, so the heads are the only difference between arms.

**The heads** (`train_ppo.py --aux`, `make_aux_policy`) sit on the policy
trunk's second hidden layer, not the critic's, because the point is to shape
the representation the action head reads. Three of them: the foe's events over
the next decision as one logit per kind (swing, harmful cast, self cast,
release, potion, bandage; several may fire, so it is multi-label), each ally
slot's next verb as a 73-way head shared across the three slots and
conditioned on the slot's own seven fields (the pointer head's trick -- one
set of weights learns "the hurt caster is about to heal" wherever that ally
sits), and the damage taken over the next four decisions as a regression,
fifty points to one unit. They are trained by `AuxCallback` on each rollout
after PPO has used it: the update runs at the start of the next rollout on a
copy of the last one's observations, so PPO's own step still sees exactly the
on-policy data it collected and the heads see every rollout once. Two epochs
at the policy's batch size, weight 0.5, clipped like the policy. At export
nothing changes: `rlnet-1` and `rlnet-3` name their tensors and the heads are
not among them, so an `--aux` model ships as whatever head it was trained
with and the prediction is free at inference. That is the whole case for it.

**The targets** travel in a per-agent `aux` block that `RlTactic.WriteJson`
adds after `done`: `fv`, the foe events recorded since the last exchange as a
bit per kind; `av`, the verb each ally slot's body last executed, resolved
through a weak table from the slot's `Mobile` to its `RlAgent` (-1 for an
empty slot or a body not under the policy); `dt`, the body's cumulative damage
taken, differenced on the client. The message carrying obs_{t+1} describes
the step after obs_t, and the callback runs before the rollout buffer stores
obs_t, so a target lands on the row it belongs to without any shifting.
Parked slots (no agent, zeros) are skipped; a damage target whose horizon runs
off the end of the rollout without a terminal is dropped rather than
truncated. Nothing enters the observation, the mask or the action space, so
the protocol stays at 21 and a client that ignores unknown keys is unaffected.
An offline test drives the bookkeeping on a fabricated rollout with an agent
change mid-way and checks the differenced damage, the horizon sums, the
validity mask, and that one update moves the heads and the policy trunk and
leaves the action head and the value net untouched.

**The smoke** (120k steps on the first shard): 74% of slot-steps carried
targets; the foe-event loss fell from 0.69 to 0.49, the ally-verb top-1 from
2% to 9% against a 73-way target (chance 1.4%), the damage error halved.
Ally verbs are hard from a single frame -- the loss is barely under uniform at
80k steps -- which is itself a reading on how much of what an ally will do is
not in the current observation. The arms' logs carry these losses every 25
rollouts, so the full runs say how far one frame goes. Throughput is about
two thirds of a flat arm's (the extra epochs), 4M steps in under three hours.

**Arms** (`s21-w20d-aux-lr-s0`, `-s1`) started 15:22, paired with
`s21-w20d-flat-lr-s0` and `-s1`, with controls at seeds 2 and 3 training
alongside so the series can go to four seeds. Measurement as before: the two
scripted bars, and 20d in both orders (`aux_measure_v1.sh`).

## What we are not taking

The sensor-fusion and BEV-lift front end, because we have ground truth. Online
map construction, because we are the map. Trajectory-space output with a tracking
controller, because our actions are discrete verbs on a tick -- closer to a
game-playing agent than to a vehicle. And the hard safety filter over the learned
planner has no analogue we want; the scripted logit tilt in `RlMotives` is
already the softer version of that idea, and the standing lesson from protocol 18
is that a mask beats the net every time, which is a reason to use fewer of them,
not more.
