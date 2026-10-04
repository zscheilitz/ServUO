# Protocol 17: the motive as an input

Started 2026-09-26 22:00 (the shard: "now is a good time for intensive
model training runs"). This is the plan for lowering into the model what the
world module does with masks and tilts (`Scripts/Custom/Combat/README.md`,
"Motives, the truce, the tags"), so that the scripted layer sets *what a body
is for* and the net decides *how*; what was built and what it measured is at
the end.

## Why

The t-field-b checkpoint was trained to win duels and party fights. In the
world it presses what cannot fight back and opens the range on what can, and
two of its bodies facing each other wait: 56% of 12,700 live fights closed as
stand-offs. The scaffold that fixed it is all scripted: a kill/survive rule
per kind decides press, stand or flee; press and flee tilt the logits and
mask hold, strafe and the wrong-way steps on the ticks a body can step; a
pressing body whose quarry has run is switched to the nearest enemy. It
works (67% of fights with three blows or more, 59% ending in a death), but it
is a proxy for one thing the net cannot see: its purpose. A net that sees it
learns to close directly, to flee only when the odds say so, to take the
sheep beside it when the goat has run, and to finish rather than pace, and
the masks come off.

## The observation

Two fields at the end of the vector (224 -> 226): `kill` and `survive`, the
weights the world already assigns per kind or tribe (`Motive=`, e.g. monsters
0.7/0.3, predators 0.5/0.5, prey 0.2/0.8), normalised to sum to one. Constant
through a fight unless the scripted layer changes them (a wound, hunger later).
Nothing else in the observation changes; the protocol-16 party fields (allies,
enemies, barks, the assist pointer) stay.

## The reward

Per body, per fight, the duel reward replaced by a mix:

    r = kill    * (damage dealt / foe hits at the bell  +  1.0 on the kill)
      + survive * (hits kept / hits at the bell         +  1.0 alive at the close)
      - time    * seconds / TimeoutSeconds

with `time` 0.3 to start. The shard's suggestion, watching pressed bodies
pace: the victor is paid less the longer it takes, the survivor is punished
less for the time it lasts. A fight that fizzles (released, stand-off) pays
the survive half only. Team credit as in protocol 16 (`RlDeathCost`, the
side's verdict to the fallen) stays for parties.

## Where it trains: contrived and spontaneous, both

Spontaneous fights are the true distribution -- terrain, numbers, mixed
kinds, interruptions, a third side arriving -- and the world module already
makes every one of them a training episode (`RlWorldFight` is an `RlFight`,
the bridge hands the trainer the bodies when it attaches). But they are
sparse per body-second, uneven (hunts dominate the count), slow at the real
clock, and the shard is shared with other threads that restart it. Contrived
fights give density, control and a repeatable bar. So:

1. **Arena and party, as before** (`ml/party`), for the fundamentals under
   the new reward, with `kill`/`survive` dealt at the handshake like the
   repertoire: 20% of episodes at 1/0, 20% at 0/1, the rest across the shipped
   pairs.
2. **The world copy on lab1** (`ml/world/prep-lab1.sh`: the tree mirrored in,
   pub57's latest backup as the world, LiveWorld on, the real clock or a mild
   fast clock), the trainer attached on the bridge, the scripted layer setting
   the inputs and the *masks off* (`MotiveWeight=0` and a `Compel=false` switch
   to add), so the net learns what the masks did. Every fight the world opens
   is an episode; the packs (`RlPacks`) make sure there are enough of them
   on the roads.
3. **pub57 itself**, last and briefly, for the distribution shift the copy
   cannot give (the economy's crews at work, the day's spawns): a trainer
   attached to port 2596 for an hour, evaluated only.

## The bar

`ml/world/world_report.py` on the world copy, eight minutes a window, the
scaffold's numbers as the line to beat *without the masks*: 67% of fights
with three blows or more, 39% stand-offs, 59% ending in a death, 10 blows a
fight; and for hostiles at 1/0, 18% stand-offs and 78% ending in a death.
The old bars (the nine scripted duel bars, the party bar) re-measured too,
since a tree sync moves them.

## Shard-side changes (made)

- `RlAgent.Encode`: the two fields at the end (`RlBridge.ObsDim` 226,
  `ProtocolVersion` 17); `RlAgent.Kill/Survive/SetOdds`; the reward's terms
  weighted (twice the kill weight on the kill half, twice the survive weight
  on the survive half, so 0.5/0.5 is the duel reward exactly) and the clock
  accrued per tick over the fight's timeout to the kill half.
- `RlBridge` handshake: `motive_deal` ("k/s:w,...", `RlBridge.MotiveDeal`,
  drawn per agent per fight by `DrawMotive`) and `time_cost` on the ready
  message, the shard's own (`CombatLab.RlMotiveDeal`, `RlTimeCost`) when the
  client says nothing and after it goes; the endings log gains
  `kill,survive`.
- `RlFight.OutcomeFor(team, alive)`: a verdict per side and body; the world
  fight's is its own (a side standing alone with an enemy fallen has won,
  its fallen included; a fallen body otherwise has lost; the rest the draw).
- `RlWorld`: `Compel=` (`motive compel on|off`, `RlNet.Compel`) so press and
  flee tilt without masking; `Motivate` hands each agent its pair.
- Python: `protocol.py` 17/226; `train_ppo.py --motive-deal --time-cost`;
  `evaluate.py`/`trace.py --motive k/s`.

## Commands, as run

    # lab1 as the reference (the tree mirrored, the site patch, an empty
    # world, the world module off), the batches, the smoke; then the fleet
    bash <scratchpad>/world17/prep-lab1-arena.sh
    bash <scratchpad>/world17/world17.sh fleet control a evala export
    # which is, for the training stage, through ml/party/multi_arm.sh:
    ml/.venv/Scripts/python.exe ml/train_ppo.py --ports 2595,2612,...,2618 --num-envs 240 --n-steps 64 \
        --init ml/runs/t-field-b/model --net-arch 128,128 --out ml/runs/t-world-a --steps 20000000 \
        --motive-deal "1/0:2,0/1:2,0.7/0.3:2,0.5/0.5:2,0.3/0.7:1,0.2/0.8:1" --time-cost 0.3
    ml/.venv/Scripts/python.exe ml/evaluate.py --model ml/runs/t-world-a/model --skill 10 --motive 1/0 ...
    ml/.venv/Scripts/python.exe ml/export_policy.py --model ml/runs/t-world-a/model --out ml/runs/t-world-a/policy.rlnet
    # the labs as copies of the live world, the masks off, the trainer on the bridges
    bash <scratchpad>/world17/prep-world-fleet.sh

Nothing in `ml/` is edited while a run is on (the rule that cost every later
phase once).

## What it measured (2026-09-26 22:00 - 2026-09-27 07:00)

**The control moved the question.** t-field-b, the net on pub57, had never
been scored on the arena after its field fine-tune. Grown onto 17 and run
on the fourteen duel bars it had collapsed: Halberd 252 of 1500 where
t-party-e had 1023, MageStr 601 (1054), OpenAll 10 (1204), OpenDumpDex 8
(1229). t-party-d on the same fleet held its old line (Halberd 1127,
MageStr 1157, OpenAll 1284), so the tree had not moved; the field
fine-tune had. Two runs followed on the world-A batch (the party block and
the eighteen bodies against the ten creatures under the policy on both
sides), 20M steps each, the deal 1/0 and 0/1 a fifth each, 0.7/0.3 and
0.5/0.5 a fifth each, 0.3/0.7 and 0.2/0.8 a tenth, the clock at 0.3:

| bar (argmax, 0.5/0.5) | t-field-b on 17 | t-world-a (from t-field-b) | t-party-d on 17 | t-world-b (from t-party-d) |
|---|---:|---:|---:|---:|
| Mage | 413 | 807 | - | 1028 |
| MageStr | 601 | 886 | 1157 | 1111 |
| Halberd | 252 | 731 | 1127 | 1100 |
| OpenHalberd | 168 | 636 | 1132 | 1049 |
| Archer | 106 | 345 | - | 693 |
| OpenAll | 10 | 976 | 1284 | 1213 |
| OpenDumpDex | 8 | 966 | - | 1212 |
| OpenMace | 104 | 550 | - | 1039 |
| N4v1 (noob four v the kits) | - | 1006 | (1334) | 1290 |
| G4v1 (gatherer four) | - | 221 | (323) | 336 |
| E8v8 | - | 114 of 600 | (149) | 139 of 600 |

(The bracketed party numbers are t-party-d's from protocol 16.) t-world-b
keeps the arena play it came from and is the world candidate.

**The pair is learned.** The motive ladder, sampled, each body dealt one
pair against the fifteen kits:

| body, pair | wins | deaths | draws |
|---|---:|---:|---:|
| t-world-b halberd 1/0 | 1244 | 153 | 103 |
| t-world-b halberd 0.7/0.3 | 1220 | 122 | 158 |
| t-world-b halberd 0.5/0.5 | 1141 | 111 | 248 |
| t-world-b halberd 0/1 | 805 | 132 | 563 |
| t-world-b mage-str 1/0 | 1102 | 127 | 271 |
| t-world-b mage-str 0/1 | 926 | 85 | 489 |
| t-world-b creatures 1/0 (of 280) | 99 | 102 | 79 |
| t-world-b creatures 0/1 (of 280) | 83 | 71 | 126 |
| t-world-a halberd 1/0 | 855 | 232 | 413 |
| t-world-a halberd 0/1 | 394 | 246 | 860 |

At 1/0 the halberd draws 7% of its fights and wins 83%; at 0/1 it draws
38%. The creature side moves the same way. That is the shard's question --
"check that the models will indeed fight to the death if given kill=1 and
survive=0" -- answered on the reward side by construction (a death pays
nothing at 1/0) and on the policy side by the ladder, with no mask.

**It does not carry into the world by itself.** Eight labs carrying the
live shard's world (the latest automatic backup, LiveWorld on, the packs on
the roads, the fast clock), eight-minute windows, `world_report.py` on each
lab's book:

| arm | fights | 3+ blows | stand-offs | blows a fight |
|---|---:|---:|---:|---:|
| t-world-b, the net alone (`Compel=false`, weight 0) | 724 | 20% | 79% | 1.8 |
| t-world-b with the scaffold (compel, weight 4) | 198 | 60% | 26% | 13.6 |
| t-world-c, the net alone | 1578 | 33% | 60% | 4.6 |
| t-world-c with the scaffold | 374 | 70% | 14% | 12.5 |

t-world-c is t-world-b fine-tuned on the eight worlds themselves for 4M
steps (25 minutes; the trainer on the eight bridges, every fight the world
opens an episode, the pair set by the kind's rule, nothing masked on the
wire). The arena-learned pair does not transfer to the world's bodies --
the field's lesson again, a creature-speed self and the world's kinds --
and the world fine-tune moves it the right way at once: 20% to 33% real
fights, 79% to 60% stand-offs, and under the scaffold the best net yet.
The bar for retiring the masks (the scaffold's 67% and 39% without them)
was not met at 4M; t-world-d continues the world fine-tune for 20M.

**Longer is not better on the worlds, and the worlds drift.** t-world-d is
t-world-c continued for 20M steps on the same eight worlds (two hours of
the fast clock). In its own round, the net alone read 27% real fights and
65% stand-offs against t-world-c's 24% and 66% on the other two labs, and
under the scaffold 46% and 44% -- but by then the copies had run three
hours of the fast clock, weeks of game time, and t-world-c's own unmasked
number had fallen from 33% to 24% across the rounds on nothing but that.
A world copy's fight mix drifts within an hour: arms are compared in one
round on worlds built fresh from the backup, never across rounds. So the
three nets were run side by side under the scaffold on fresh worlds
(eight minutes, three labs, three labs, two):

| net, with the scaffold | fights | 3+ blows | stand-offs | blows a fight | ending in a death |
|---|---:|---:|---:|---:|---:|
| t-world-c (4M on the worlds) | 583 | 70% | 13% | 12.9 | 83% |
| t-world-b (the arena only) | 321 | 69% | 17% | 15.2 | 77% |
| t-world-d (24M on the worlds) | 582 | 59% | 31% | 10.9 | 66% |

The short world fine-tune is the one to keep; the long one drifted with the
world it trained on. t-world-c went to pub57 at 07:30 on 2026-09-27 with the
scaffold on (`Compel=true`, `MotiveWeight=4`): the net has the pair as an
input and the scripted layer still compels, which measured best. The masks
come off when a net alone reaches the scaffold's line; none did yet (best
33% real and 60% stand-offs against 67% and 39%).

**What the world fine-tune cost on the arena** (t-world-c against t-world-b,
argmax, 0.5/0.5): Halberd 992 against 1100, OpenHalberd 1042 against 1049,
MageStr 900 against 1111, Mage 810 against 1028, OpenAll 1021 against 1213,
OpenDumpDex 1065 against 1212, OpenMace 953 against 1039, Archer 703
against 693, OpenDumpStr 412 against 1001. Fifty to two hundred on most
bodies, six hundred on the one that dumps strength: a price, not the
collapse the field fine-tune of t-party-e was (Halberd 252). The world's
bodies and the arena's pull the same weights in different directions; a
model per role (the protocol-14 split) is the answer if the arena bars are
to be kept whole.

**On pub57 itself** (the real clock, the scaffold on, the first thirty
minutes after the deploy, 07:29-08:00): 190 fights, 61% with three blows
or more, 18% stand-offs, 10.1 blows a fight, 81% ending in a death, no
exceptions. t-field-b under the same scaffold the evening before read 68%,
12% and 11.2 over two hours; the morning's world is not the evening's and
190 fights is a short book, so the two nets measure the same on the live
shard under the scaffold. What the change bought is elsewhere: the pair is
in the net (the ladder), the duel bars are back from t-field-b's collapse
(Halberd 992 against 252), and the world module now trains on the world.

**Both at once (the shard's question: can one model learn the arena and the
field?).** t-world-m is t-world-b trained 20M steps with one learner on four
labs running the world-A batch and four carrying the live world with the
masks off (`mixed.sh`, 66 minutes at 5.5k agent-steps a second). It keeps
most of the arena the world-only fine-tune lost -- OpenDumpStr 953 against
t-world-c's 412 and t-world-b's 1001, Mage 992 against 810 and 1028, OpenAll
1105 against 1021 and 1213, Halberd 1002 against 992 and 1100, the archers
up (745 and 724) -- and on fresh worlds in one round it reads the same as
t-world-c with the net alone (34% real fights and 60% stand-offs, both) and
ten points behind it under the scaffold (51% against 61%; the round as a
whole read lower than the morning's, since the labs' code now carries the
step clock). So the mixed diet is the recipe: the arena is not lost when
the world is learned beside it rather than after it, and the world is
learned as well as by the world alone. Capacity was not the limit at 20M;
a wider net is the next lever only if a longer mixed run plateaus.
t-world-c stays on pub57, having measured best under the scaffold in every
round; t-world-m is the base for the next run.

**Two lab lessons.** A relative `net load ml/runs/x/policy.rlnet` on a lab
resolves against the lab's own directory and fails silently (the lab keeps
the net it had): absolute paths only. And the tree's castle watch
(`Scripts/Custom/Castles/CastleWatch.Report`) sums its guards' steps in a
checked 32-bit `Sum` every quarter of an hour; three hours of the fast
clock overflowed it and crashed five labs at once, taking the trainer
down at 4.4M steps. The lab copies carry a lab-only patch (long sums)
beside the site patch.

## What retires, in order

The compulsion masks first (they are the crudest), then the cosine tilt and
the flee rule, then the hunt's switch (the enlistment stays scripted: what
counts as available prey is a world rule), then the Lanchester sum, once the
value head under `kill` is a usable estimate of the odds. What never
retires: who is an enemy, when a fight exists, the truce, facing, the tags.
