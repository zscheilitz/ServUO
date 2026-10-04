# RL bridge

Trains a policy against real ServUO combat by driving `LabBot`s through the
CombatLab harness. The shard is the server; the trainer connects to it.

    ml/uoduel/protocol.py   wire contract -- observation layout, action set, version
    ml/uoduel/client.py     socket client (handshake, one exchange per step)
    ml/smoke_test.py        random / greedy policy, for proving the wire
    ml/analyze_matrix.py    sanity checks on a duel-matrix summary
    ml/matrix_report.py     balance report from a duel-matrix summary

Shard side: `Scripts/Custom/Combat/RlBridge.cs` (transport) and `RlTactic.cs`
(observation encoding, action execution, legality mask). The `rl` tactic is
registered like any other, so it drops into an ordinary batch file.

## One exchange per step

A duel step is 100ms of virtual time and the lab runs 60 trials at once, so a
per-agent round trip would be 120 socket exchanges to simulate one step -- about
120ms of wall clock per 100ms of game time, which would spend the entire benefit
of the fast clock on IPC. Every agent submits during the drive pass and
`CombatLab.Tick` flushes once at the end, so the bridge costs O(1) per step.

Lockstep is deliberate. Under `FastClock` the main loop drives the clock, so
blocking on the policy blocks virtual time: the simulation cannot run ahead of
the learner, and a slow learner makes the run slower rather than wrong.

## Running it

    # 1. shard, with RlEnabled=true in Config/CombatLab.cfg
    ServUO.exe

    # 2. trainer
    ml/.venv/Scripts/python.exe -u ml/smoke_test.py --policy greedy

    # 3. fights, via the control channel
    echo "batch Config/CombatLabRlLong.txt" >> Logs/CombatLab/control.txt

Order matters: with no trainer attached the `rl` tactic holds, and a batch queued
first burns trials on bots doing nothing. That is intentional -- there is no
scripted fallback, because a fallback would contaminate the measurement this rig
exists to produce.

## Validated so far

Smoke tests against 60 concurrent agents:

| Check | Result |
|---|---|
| Handshake, version/dim negotiation | ok |
| 60 agents, one exchange per step | ok |
| Mask never fully closed | ok (index 0 always legal) |
| Terminal transitions on timeout | ok, 112 terminations in 700 steps |
| Reward channel | `sum|r|` 83.5, min -1.274, max +1.274 |
| Disconnect / step timeout | falls back to hold, shard survives |

The summed reward across all agents is **0.0000**, and that is the correct
answer rather than a dead channel: a duel is zero-sum, so one side's damage term
is the other's, and the terminal +1/-1 cancels pairwise. The per-agent numbers
above are the ones that show the channel is live -- the symmetry of min and max
is the mirror matchup showing through.

A uniform random policy scores zero damage and all timeouts (mean separation
12.2 tiles -- it walks the duellists apart). The greedy close-and-swing control
produces 13W/17L with no timeouts at mean distance 0.35, which is what makes the
random result readable as "bad policy" rather than "broken rig".

## The discount horizon has to match the episode

The single most expensive mistake made here. The lab drives at 10Hz, so a 150
second duel is 1500 steps, and the first runs used `gamma=0.995` -- an effective
horizon of 200 steps, or **20 seconds of a 150 second fight**.

That makes every terminal reward inert. The win bonus, the loss penalty and the
draw penalty all arrive at the end of the episode, so their value at the states
that actually decide whether to engage is scaled by `0.995^1500 = 0.0005`. What
the policy was really being trained on was the dense health-differential shaping
alone, whose objective is "be ahead on health twenty seconds from now".

For a policy that loses the damage trade, the optimum of *that* objective is to
disengage, and disengaging is what eleven million steps of PPO found. Adding a
draw penalty to close the hole did not work, and could not have: it is a terminal
reward, and terminal rewards were the thing that was invisible.

It is worse than it looks, because the reward scored the demonstrator below the
runaway. Health-bar differential over one 20 second horizon, from the evaluation
CSVs:

| vs | scripted expert | RL policy |
|---|---:|---:|
| gm-halberd | -0.419 | -0.370 |
| gm-macer | -0.434 | -0.355 |

Against the two hardest opponents the scripted tactic -- which wins 85 fights in
400 where the policy won 12 -- looks *worse* under this reward than the policy
that runs away, because it stands and trades. Behaviour cloning from that
demonstrator would have been unwound by the first few thousand PPO steps.

The fix is two changes that have to be made together:

- **`CombatLab.RlFrameSkip=5`.** One decision per 500ms rather than per 100ms,
  with positioning actions held across the skipped ticks so movement speed is
  unchanged. A 150s episode becomes 300 decisions. UO swing timers are 2-4s, so
  nothing is given up. It is also *faster*: 4,180 decisions/s against the old
  11,424 steps/s is 2,041 game-seconds per second against 1,142, because the
  bridge round-trip, not the simulation, was the bottleneck.
- **`--gamma 0.999`.** Horizon 1000 steps against an episode of 300, so the
  terminal reaches the opening states at 0.74 of its value.

Neither alone is enough. `0.999` over the undecimated 1500 steps still only
carries 0.22, and pushing gamma high enough to fix it without frame skip makes
the advantage estimates too noisy to learn from.

## Never read a single run as a result

The horizon analysis above is arithmetic and stands on its own. What it does
*not* establish is that fixing the horizon improves anything, and the first
attempt to show that it did was worthless.

Nine reward arms were run at 1.5M steps, one run each, and scored on the
four-opponent melee ladder. They came out at 4, 25, 26, 26, 53, 75, 76 wins per
400, and each number was duly attributed to the knob that arm had changed --
tripling the win bonus "cost" 51 wins, a dense step cost of -0.002 "gained" 49
over -0.001. Then the baseline arm was repeated twice more with nothing changed
at all:

| run | config | wins /400 |
|---|---|---:|
| h1 | default reward, gamma 0.999, skip 5 | 76 |
| h1-r2 | *identical* | 7 |
| h1-r3 | *identical* | 1 |

One configuration, three seeds, 1 to 76. Every apparent effect in the ablation
was smaller than the spread of changing nothing, so none of it means anything.

Two things made this easy to walk into:

- **Nothing was seeded.** `train_ppo.py` now takes `--seed`, and arms that are
  meant to be compared must be paired on it.
- **The training curve does not predict the evaluation.** All nine arms have
  visually identical traces -- return drifting from about -1.5 to about -1.2,
  "win-ish" between 0.00 and 0.05 throughout -- and then score between 1 and 76.
  Training return is measured on the stochastic policy and evaluation runs the
  argmax, so a run can look exactly like its neighbour and behave nothing like
  it. Watching the curve and concluding a run went well is not available here.

None of the arms had flattened out when they stopped, so the spread may be three
samples of an unconverged trajectory rather than three converged policies. That
is the open question, not which reward is best.

### What survives, paired

Re-run properly: gamma the only variable, frame skip 5 throughout, the default
reward throughout, three seeds, paired seed against seed.

| seed | wins, 0.995 | wins, 0.999 | draws, 0.995 | draws, 0.999 |
|---|---:|---:|---:|---:|
| 0 | 14 | 31 | 137 | 54 |
| 1 | 12 | 1 | 106 | 15 |
| 2 | 6 | 4 | 65 | 37 |
| mean | 10.7 | 12.0 | **102.7** | **35.3** |

Two results, and they point in different directions.

**Wins are unaffected.** 10.7 against 12.0, one pair favouring the long horizon
and two the short one. Whatever the horizon does, it does not win more duels at
1.5M steps -- and the 76/400 that started all this was the best of nine unpaired
runs, not a level anything reached again.

**Stalling collapses, in every pair.** Draws fall by two thirds, 103 to 35, 3 of
3. That is the horizon argument's own prediction and the only claim here with a
consistent sign: a draw penalty paid once at the end of an episode is worth
`gamma^N` at the states that choose to stall, so at 0.995 over 1500 steps the
policy cannot see it and at 0.999 over 300 steps it can. Making it visible
changes what the policy does about it.

So the reward specification was never the thing holding this back, and the
discount was a real bug whose fix does exactly what it should and no more. The
thing actually holding it back is that a single run's result carries a spread of
1 to 76 wins per 400, which is wider than any effect being looked for. Nothing
about reward shape is measurable until that is fixed -- by budget, by a lower
learning rate, by averaging seeds, or by not depending on PPO exploration to
find the good mode in the first place, which is the argument for cloning.


## Halberd: the bar, and cloning towards it

All work from here uses `gm-halberd` (plate, no shield) against the four-foe
melee ladder at 150s. The katana-era numbers above are not comparable: the
templates have changed underneath them, and `gm-katana` is a longsword and
shield build despite the name.

**Scripted bar** (`Config/CombatLabHalberdControl.txt`, `duel-melee`):
**214/400** -- axe 62, halberd 39, katana 70, macer 43 -- with 47 draws at a
mean distance of 1.13. The same batch on a lab copy a day out of date scored
248. Re-sync the lab (`Sync-Lab.ps1 -Target`, then re-enable `RlEnabled`)
before measuring any baseline.

**Parity fix first.** Scripted duel tactics call `Engage` on every tick for
free and spend their turn on footwork. The RL agent had to spend a whole
decision on `attack` for the same effect, with no observation telling it
whether it already had a combatant -- which fits the PPO policies choosing
attack nine times in ten and standing two tiles off a reach-one weapon.
`RlTactic` now sets the combatant each tick, as it already did warmode, and
masks `attack` once the foe is the combatant. The protocol is unchanged.

**Clone h1** -- 600k demonstrator decisions, plain cross-entropy, 8 epochs:
**119/400** (axe 33, halberd 29, katana 36, macer 21), 18 draws, distance 1.2.
Holdout accuracy 0.964, against 0.916 for always predicting `hold`, so the
headline accuracy is mostly the idle hands. Recall on the decisions that
matter:

| expert action | share | recall |
|---|---:|---:|
| hold | 90.8% | 0.99 |
| step_e | 2.9% | 0.77 |
| drink_heal | 1.6% | 0.69 |
| drink_refresh | 0.4% | **0.00** |
| cast_greater_heal_self | <0.3% | **0.17** |
| diagonal steps | <0.3% each | **0.00-0.04** |

The clone deals about what the script deals (dps out 2.3-2.7 against
2.4-2.7) and takes more, which is what failing to heal looks like.

**Clone h2** -- same 600k samples, loss weighted by inverse class frequency to
the power 0.5: **131/400**, 18 draws, distance 1.19. Holdout accuracy fell to
0.957 while the recalls that matter rose, which is the trade being asked for:

| expert action | h1 recall | h2 recall |
|---|---:|---:|
| drink_refresh | 0.00 | 0.60 |
| step_se | 0.00 | 0.70 |
| step_nw | 0.04 | 0.83 |
| drink_heal | 0.69 | 0.77 |
| step_e | 0.77 | 0.64 |

The 12 extra wins are about 1.3 sigma at n=400 and would not be worth claiming
alone; the recall table is what makes the weighting worth keeping. Both clones
land well short of the 214 their teacher scores, which is what distribution
shift looks like: the clone makes one small error, reaches a state the expert
never visited, and has nothing useful to say about it. Weighting fixes which
actions are learned, not which states are seen -- that needs DAgger, which is
cheap here because the expert is a function that can be asked about any state.

`--data ml/runs/<name>/demos.npz` refits without re-collecting.

## Cloning first, then PPO, beats the demonstrator

Warm start PPO from the weighted clone, fit the critic for 200k steps with the
actor frozen, then train 1.5M steps at gamma 0.999 and frame skip 5. Three
seeds, evaluated deterministically on the same ladder:

| run | wins /400 | axe | halberd | katana | macer |
|---|---:|---:|---:|---:|---:|
| clone h2 | 131 | 39 | 24 | 33 | 35 |
| scripted `duel-melee` | 214 | 62 | 39 | 70 | 43 |
| warm-s0 | **284** | 72 | 66 | 82 | 64 |
| warm-s1 | **257** | 70 | 54 | 72 | 61 |
| warm-s2 | **272** | 69 | 54 | 87 | 62 |

Every seed beats the demonstrator, by 43 to 70 duels in 400. The spread is 257
to 284, against 1 to 76 for from-scratch runs of a single configuration: the
clone fixed the variance as well as the level, which is what it was for. The
training traces agree too, all three sitting near return +0.94 and win-ish 0.70
where from-scratch runs sat near -1.0 and 0.05.

Two things to be careful about before believing it generally:

- **It trained on these four opponents and is scored on these four opponents.**
  That measures beating this ladder, not skill at duelling. A gauntlet against
  templates it never trained on is the honest test.
- **It wins while standing further off than its teacher** (1.23-1.52 tiles
  against 1.13) and out-damages it. Worth understanding rather than assuming:
  the positional story told earlier -- that standing off costs swings -- was
  inferred from runs whose spread turned out to swamp the effect.

### It beats the ladder, not the game

Against the eleven templates it never trained on, same chassis, same scripted
control for comparison:

| unseen foe | script | policy | delta |
|---|---:|---:|---:|
| alchy | 83 | 0 | -83 |
| archer | 95 | 0 | -95 |
| bowman | 97 | 0 | -97 |
| mage | 58 | 0 | -58 |
| mage-str | 89 | 0 | -89 |
| medmage | 94 | 0 | -94 |
| tamer | 100 | 11 | -89 |
| fencer | 72 | 76 | +4 |
| poisoner | 30 | 57 | +27 |
| tankmage | 41 | 46 | +5 |
| turtle | 97 | 99 | +2 |
| **TOTAL** | **856** | **289** | **-567** |

Zero wins in 100 against every archer and every caster. The policy gained on
exactly the opponents that behave like the four it trained on -- and the biggest
gain, poisoner at +27, is a melee build the script handles badly.

So the 271 against 214 above measures beating that ladder, not duelling. Trained
on four melee opponents, it learned four melee opponents. The script wins those
same fights by closing relentlessly and drinking cures, neither of which the
policy had any reason to learn against opponents that always walk into reach.

This is the argument for training on the full class matrix rather than a melee
curriculum, and for keeping a held-out set of opponents that no training batch
ever touches. It is also why the 214 bar was worth measuring on a batch the
policy could not train against.

### How it wins: it stopped drinking

The policy does not hit harder. Damage out is within 0.1 of the script in every
cell. What changed is consumables, warm-s0 against the scripted bar:

| foe | win% script to policy | potions per duel | bandages per duel | damage taken |
|---|---|---|---|---|
| axe | 62 to 72 | 1.70 to **0.00** | 0.01 to 0.41 | 140 to 138 |
| halberd | 39 to 66 | 1.77 to **0.09** | 0.00 to 0.13 | 156 to 156 |
| katana | 70 to 82 | 1.42 to **0.00** | 0.00 to 0.07 | 133 to 120 |
| macer | 43 to 64 | 2.79 to **0.05** | 0.00 to 0.04 | 167 to 174 |

PPO unlearned potion drinking -- the clone it started from recalled drink_heal
at 0.77 -- and won more without it, while absorbing about the same damage.

That points at heal potions being net negative in a melee duel under this
ruleset: drinking costs the turn it is drunk in, and a decision spent drinking
is a decision not spent swinging or closing. It is a hypothesis, not a result.
The honest test is a direct A/B of the scripted tactic with and without potions,
on the same chassis, not an inference from a policy that differs in many ways at
once. Note the potion column is the only large difference, which is what makes
it worth testing rather than merely worth noticing.

### Training on everything did not fix it

Same pipeline, demonstrations and PPO batches drawn from all fifteen templates
instead of four, scored on all fifteen. The clone reached **408 of 1500** where
the scripted control scores 1070.

| | clone-all | script |
|---|---:|---:|
| turtle | 93 | 97 |
| melee four | 159 | 214 |
| archer, bowman | 0, 0 | 95, 97 |
| alchy, mage-str | 4, 4 | 83, 89 |
| tamer | 31 | 100 |

Still zero in 100 against both archers, after training on them. The giveaway is
separation: 4.18 to 4.89 tiles against archers and mages, against 1.04 to 1.23
against melee, with damage out collapsing to 0.21. It is not closing.

That looks like a flaw in how demonstrations are labelled, not a limit of
cloning. `LabBot.StepToward` calls `Step`, which records the **absolute
direction** taken, so pursuit is labelled `step_e` rather than `approach`. Two
consequences, and they compound:

- At frame skip 5 a repeated action holds for 500ms. Repeating a direction is
  right for a foe walking into reach and wrong for one running away, because the
  scripted tactic re-aims every tick at 10Hz. Action 9, `approach`, re-aims on
  every repeat -- and is never labelled, so the clone never learns it.
- Absolute directions make the clone learn the arena rather than the tactic.
  `step_e` outnumbered `step_w` 17k to 7k in the melee run, which is geometry,
  not strategy.

Recall on the step actions is 0.87 to 0.93, so the clone is copying the labels
faithfully. The labels are wrong. Untested as of writing; the fix is to record
pursuit as `approach` and retreat as `retreat`.

### PPO on the full matrix reaches parity, except against anything that runs

Warm starting from the weak full-matrix clone and training on all fifteen
templates: **1015 of 1500** against the scripted control's 1070, from a clone
that scored 408. PPO recovered nearly everything the clone lost.

The remaining deficit is not spread out. It sits in three cells:

| cell | script | policy | delta |
|---|---:|---:|---:|
| archer | 95 | 44 | -51 |
| bowman | 97 | 47 | -50 |
| tamer | 100 | 63 | -37 |
| mage-str | 89 | 75 | -14 |
| fencer | 72 | 61 | -11 |
| alchy | 83 | 90 | +7 |
| halberd | 39 | 65 | +26 |
| mage | 58 | 87 | +29 |
| poisoner | 30 | 65 | +35 |

It beats the demonstrator on every caster, on alchy and on poisoner, and loses
on the two kiting archers and the tamer -- the opponents that have to be chased.
That is the prediction the pursuit-labelling bug makes, which is why seeds 1 and
2 of this configuration were abandoned mid-run: they would have measured the
spread of a setup the labelling fix replaces.

### Labelling pursuit as pursuit, and beating the demonstrator everywhere

`StepToward` now records `approach` and `StepAwayFrom` records `retreat`,
instead of the compass direction the step resolved to. Nothing else changed:
same demonstrator, same batches, same budget, same hyperparameters.

The clone, on the same 1500-duel scoreboard:

| | old labels | corrected |
|---|---:|---:|
| archer | 0 | 52 |
| bowman | 0 | 62 |
| tamer | 31 | 94 |
| **total** | **408** | **857** |

`approach` accounts for 28.0% of expert decisions and had never been labelled
once. The clone was not failing to learn pursuit; it was being taught compass
directions that went stale the moment the target moved.

PPO warm-started from it, against the scripted control:

| cell | script | PPO, old labels | PPO, corrected |
|---|---:|---:|---:|
| archer | 95 | 44 | 66 |
| bowman | 97 | 47 | 87 |
| tamer | 100 | 63 | 95 |
| macer | 43 | 50 | 66 |
| poisoner | 30 | 65 | 68 |
| mage | 58 | 87 | 91 |
| tankmage | 41 | 52 | 49 |
| **TOTAL** | **1070** | **1015** | **1188** |

**1188 of 1500 against 1070**, ahead on eleven cells of fifteen. The three cells
that had to be chased -- both archers and the tamer -- account for most of the
gain, which is the labelling fix showing up exactly where it was predicted to.

What is still behind the script: archer at 66 against 95, bowman 87 against 97,
tamer 95 against 100, alchy 81 against 83. Kiting is improved, not solved.

One seed. The warm-start runs were tight across seeds where from-scratch runs
were not, but nothing here has earned the right to be believed at n=1.

### The A/B that did not replicate: heal potions

**Retracted.** The first measurement said an empty potion belt beat a full one,
253 wins per 400 against 214, and called it 4 sigma. Two further rounds,
alternating the arms so any drift in shard state lands on both:

| round | with potions | empty belt |
|---|---:|---:|
| 1 (original) | 214 | 253 |
| 2 | 242 | 229 |
| 3 | 251 | 234 |
| **mean** | **235.7** | **238.7** |

Three wins of difference against a spread of about 13. There is no effect here.
Both later rounds favour potions slightly, and the original 214 was the outlier.

The mistake worth keeping is the error bar, not the result. That 4 sigma came
from a binomial standard deviation of about 10 at n=400, which assumes the 400
duels are independent draws. They are not: a batch shares an arena pool, a
random stream and a shard that has been running for hours. Measured
batch-to-batch, the same arm varies with a standard deviation of 13 to 19 --
the with-potions arm alone ran 214, 242, 251. Every binomial error bar quoted
earlier in this file is therefore optimistic by roughly a factor of two, and
comparisons closer than about 40 wins per 400 need repeats rather than
arithmetic.

What survives is narrower and still interesting: the trained policy wins while
drinking essentially nothing, 0.0 potions per duel against the script 1.4 to
2.8, and absorbs the same damage doing it. Potions are not costing the script
duels, but the policy is not paying for going without them either. Why that is
free is unanswered.

The clean test remains the one named before: keep the potions in the pack and
forbid the tactic from drinking them, which separates the decision from the
inventory, and run it enough times to clear the real noise floor.

## The result, against a baseline that was also repeated

Every comparison above used a scripted bar measured once. After the potion
retraction that is not good enough, so the bar was re-run three times:

| | run 1 | run 2 | run 3 | mean | sd |
|---|---:|---:|---:|---:|---:|
| scripted, melee four | 241 | 244 | 240 | **241.7** | 2.1 |
| scripted, other eleven | 865 | 864 | 854 | **861.0** | 6.1 |
| scripted, all fifteen | 1106 | 1108 | 1094 | **1102.7** | 7.6 |
| policy, all fifteen | 1188 | 1173 | 1204 | **1188.3** | 15.5 |

**+85.6 wins per 1500, standard error about 10.** That is a real margin over the
demonstrator, across every template on the shard, from three independent seeds
against three independent measurements of the bar.

It also corrects an overclaim. The melee-ladder bar used everywhere above is the
single run that scored **214**, and the true value is **241.7**. So the
warm-start result, mean 271 across its three seeds, beats the script by about
**29 duels per 400, not the 57** reported against 214. Still real -- 29 against a
standard error near 8 -- but half the headline. The 214 was the same low outlier
that made the potion A/B look like a 4 sigma effect.

Two lessons, both about measurement rather than learning:

- A baseline needs repeating exactly as much as a treatment does. Three of the
  four surprising results in this work came from comparing a repeated thing to
  an unrepeated one.
- The noise floor is batch-to-batch, not binomial. Duels inside one batch share
  an arena pool, a random stream and a shard that has been up for hours, so the
  binomial standard deviation of about 10 at n=400 understates reality by
  roughly a factor of two.

What is genuinely unfinished: the policy still loses to both archers (66 to 78
per 100 against the script at 95 and 97) and trails slightly on the tamer.
Kiting is the open problem, and the labelling fix improved it without solving it.

## Decision rate is not the kiting bottleneck

Frame skip is a live setting and the policy is a pure function of observations,
so the same checkpoint can be run at a different decision rate without
retraining. Worth five minutes before an hour of training.

| frame skip | decisions | archer | bowman | tamer | total |
|---|---|---:|---:|---:|---:|
| 5 | every 500ms | 78 | 87 | 97 | **1214** |
| 2 | every 200ms | 83 | 85 | 94 | 1173 |
| 1 | every 100ms | 68 | 84 | 95 | 1149 |

Not monotonic, and the total falls as control gets finer. The five wins the
archer cell gains at skip 2 are inside its noise, and skip 1 gives back fifteen.
Asking the policy more often does not make it close; it has not learned to
pursue, which is a training problem rather than a latency one. Some of the
decline is off-distribution -- the policy was trained at skip 5 -- but that cuts
against finer control being a free win, not for it.

**Per-cell noise is much wider than binomial.** The same checkpoint scored the
archer cell 66 in one evaluation and 78 in another. At n=100 the binomial
standard deviation is 4.5; the observed swing is 12. Single-cell comparisons
need repeating exactly as much as totals do -- which is the third time this file
has had to record that lesson.

## Kiting: two explanations tried, both wrong

The policy beats the scripted duellist everywhere except against things that run
away. Two candidate causes, both tested, neither supported.

**Decision rate.** Ruled out by the frame-skip probe above: asking the policy
more often makes it worse overall and does not move the archer cell.

**Training distribution.** A curriculum with archer, bowman and tamer
oversampled threefold, everything else unchanged, three seeds:

| curriculum | totals | mean | sd | archer |
|---|---|---:|---:|---:|
| uniform | 1188, 1173, 1204 | 1188.3 | 15.5 | 76, 66, 78 |
| archer-weighted | 1290, 1186, 1178 | 1218.0 | 62.6 | 76, 81, 77 |

The means differ by 29.7 with a standard error of 37. That is nothing. Worse,
the weighted curriculum **quadrupled the seed variance** -- and the first seed
came in at 1290, which read as a large win until the other two arrived at 1186
and 1178. The archer cell, the thing the curriculum was built for, sat at 76, 81
and 77 against the script's 95 and did not move at all.

So more exposure to archers does not teach chasing them. Something structural is
missing rather than under-trained. Candidates not yet tested, cheapest first:

- **Reach and geometry.** A halberd has reach 2; the script closes to 1.76 and
  the policy sits at 2.0 to 2.6. Perhaps it is holding the range its *melee*
  training rewarded, which is fine against an opponent walking in and fatal
  against one backing away.
- **The observation may not contain the answer.** There is `foe_distance_norm`
  and `foe_dx/dy`, but nothing encoding foe *velocity* or whether the gap is
  opening. Pursuit needs a closing rate, and the policy cannot see one.
- **An intercept action.** `approach` steps at the foe's current tile, which for
  a fleeing target always aims behind it.

The second of those is the most likely and the easiest to test: two extra
observation fields for the change in separation and the foe's heading relative
to ours.

## Self-play: the rig works, the first run did not

Both duellists driven by one policy. Three things came out of the first attempt,
none of them a result about self-play.

**A free calibration check.** A mirror matchup has a true win rate of exactly
0.5, and in self-play the policy is half of both sides, so the whole rig --
bridge, slot table, reward accounting -- has a known correct answer to report.
It reported 0.48 to 0.49. That is worth keeping as a standing test: any future
change that breaks the plumbing will show up here as a mirror that is not even.

**Self-play burns trials twice as fast.** A duel is two agents and in self-play
both are ours, so 4000 trials is about 1.5M agent-steps. The trainer asked for
1.7M, drained the queue mid-run, and died on a socket timeout waiting for a shard
with nothing left to send. Scripted-opponent batches never hit this because only
one side reports, which is why 30000 trials had always been plenty. The batch is
12000 now. The same arithmetic sets `--num-envs 120` at `Concurrency=60`: at 60
half the agents never get a slot and contribute no gradient, silently.

**Mutual avoidance, and it cost the policy.** The finished run scored **1095 of
1500** against the scripted ladder -- below the scripted bar of 1102.7, and 93
below the 1188.3 of the policy it started from. Self-play made it worse.

The training trace says why, and says it independently of the score. Win-ish
started at exactly 0.50, which is the mirror calibration working, and drifted to
0.39 with return going negative. In a mirror, falling win-ish means draws
rising: both copies learned to disengage. That is rational under this reward and
against this opponent -- a draw costs -0.75, a loss costs -1.0, and an opponent
exactly as good as you makes the loss a coin flip -- and the habit transferred
to opponents that are not copies of yourself.

At n=1 against a seed spread near 45 the -93 is about 1.8 sigma, so the number
alone would be suggestive rather than conclusive. The trace is what makes it
believable: the mechanism was visible while it happened.

Naive self-play is therefore not a free improvement here. What it needs before
being worth retrying: a draw penalty at least as harsh as a loss, so avoidance
stops being the cheap option; or scripted opponents mixed into the self-play
batch so the policy cannot forget how to fight something that fights back; or a
league of past checkpoints rather than a mirror of the current one.

## Reward shaping: nothing measurable, and the variance was worse than thought

Three knobs, three seeds each, warm-started from the same clone, paired against
the default-reward runs. Everything else identical.

| arm | seeds | mean | sd | vs default |
|---|---|---:|---:|---:|
| default | 1188, 1173, 1204 | 1188.3 | 15.5 | -- |
| dense step cost -0.002 | 1260, 1180, 1257 | 1232.3 | 45.3 | +44 +- 28 |
| shaping x0.5 | 1266, 1217, 1177 | 1220.0 | 44.6 | +32 +- 27 |
| win reward x3 | 1192, 1154, 1245 | 1197.0 | 45.7 | +9 +- 28 |

Nothing reaches 1.6 sigma. The archer cell is 73 to 75 in every arm, unchanged.
The dense step cost is the only one that even leans, and it is the same knob
that looked best in the first, worthless ablation -- which is a reason to be
more suspicious of it, not less.

**The variance column is the real result.** Three configurations independently
report a seed standard deviation of 45.3, 44.6 and 45.7. The default runs
reported 15.5. One of these is not like the others, and the answer is that 15.5
was a lucky draw from three samples: the honest estimate of seed spread is about
45, and a standard deviation estimated from n=3 is itself wildly uncertain.

Three things that follows from, all corrections to claims made earlier here:

- **Statistical power.** Detecting a 40-duel effect at 2 sigma with a spread of
  45 needs about **10 seeds per arm**, not 3. This sweep never had the power to
  answer its own question, and neither did the kiting curriculum before it.
- **The headline moves.** Policy 1188.3 against the repeated bar of 1102.7 is
  **+85.6 with a standard error near 26**, so about 3.3 sigma -- not the +/- 10
  quoted when the spread was thought to be 15.5. Still a real margin over the
  scripted duellist, with a materially wider error bar.
- **Cloning did not tame the variance.** It fixed the level, decisively:
  from-scratch runs spanned 1 to 76 wins per 400 where cloned runs cluster near
  1200 per 1500. The claim that it also tightened the spread to +/- 15 came from
  the one triple that happened to land close together.

## Every number above was measured in a game that no longer exists

Eight lab shards were provisioned one at a time by mirroring the working tree,
over about twenty minutes. The other thread edits `Scripts/Custom/Combat`
continuously, so the eight copies caught three different snapshots of
`LabBot.cs` -- 762 lines, 865, and 879. The first properly-powered experiment
here, eight seeds of the default reward spread one per shard, was therefore not
eight seeds of one experiment. It was one seed on environment A, one on B, and
six on C.

The tell was in the spread. That batch reported a seed standard deviation of
**155**, against the 45 every other configuration reports. The six shards that
happened to match each other spread **49.8** -- right on the known value. An
experiment cannot tell you that its arms were playing different games; it can
only report an impossible variance and leave you to ask why.

The fix is that the reference is now another shard, never the tree: mirror one
copy from the working tree, then mirror the rest from that copy, so the source
cannot move mid-read. `scratchpad/unify_labs.sh` does this and ends by printing
an md5 of the combat sources. The current fleet is `2b424d1a51bb`.

### The fleet, calibrated

The scripted tactic is identical code on every shard, so running it everywhere
at once asks whether the shards are interchangeable. Eight shards, 1500 trials
each:

| lab1 | lab2 | lab3 | lab4 | lab5 | lab6 | lab7 | lab8 | mean | sd |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1039 | 1044 | 1061 | 1039 | 1044 | 1047 | 1050 | 1048 | **1046.5** | **7.1** |

Shard-to-shard spread is **7.1 wins per 1500, about 0.16 of the seed spread**,
so spreading seeds across the fleet costs almost nothing in noise. lab3's +2.05
sigma is what the largest of eight draws looks like; in absolute terms it is 14
duels out of 1500.

### The bar moved

**The scripted bar is 1046.5, not 1102.7** -- down 56.2. Two changes upstream did
it, both genuine fixes rather than regressions: eighth-circle spells now cost a
gem, which had been silently failing 267 vortex casts, and drinking now costs a
disarm plus a throw throttle. So `+85.6 over the bar` is withdrawn, not because
the arithmetic was wrong but because the game it described has changed.

### What eight seeds actually show -- and what they showed after sixteen

Rebuilt from the bottom on the unified fleet: the clone refit on current code,
then eight seeds of the default reward, one per shard, 1.5M steps each:

| | | | | | | | | mean | sd |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 883 | 961 | 1063 | 1180 | 1189 | 1194 | 1201 | 1204 | **1109.4** | **126.1** |

Five seeds near 1194, three near 969, nothing between. An earlier draft of this
section read that as a bimodal outcome -- converged or not -- and built a good
deal on it. It was wrong, and the way it was wrong is instructive.

The training curves do not separate early. At 800k steps the seeds that would
end low were marginally *ahead*; they diverge only past 1.2M, and both groups
are still climbing steeply at 1.5M. So the eight m0 seeds (same setup, protocol
3 with the motion columns zeroed) were resumed from their own checkpoints for
another 1.5M:

| seed | 1.5M | 3M | delta |
|---:|---:|---:|---:|
| 0 | 767 | 1200 | +433 |
| 1 | 1200 | **1370** | +170 |
| 2 | 760 | 1201 | +441 |
| 3 | 834 | 1157 | +323 |
| 4 | 1078 | 1188 | +110 |
| 5 | 932 | 1213 | +281 |
| 6 | 738 | 1199 | +461 |
| 7 | 1192 | 1266 | +74 |

**Mean 937.6 -> 1224.2, sd 194.4 -> 66.2, eight of eight above 1150.** Paired,
+286.6 +- 54.6. Against the 1054.9 bar that is **+169 with a standard error near
24 -- about 7 sigma**, from eight seeds, none of which failed.

There was never a bimodality. 1.5M steps was too short, some seeds are slower,
and every "N of 8 converged" count in this document was counting which seeds
happened to cross a line by an arbitrary deadline. The default budget is now 3M.
The seed spread at 3M (66) is also about half what it was thought to be from
truncated runs, which halves the seeds any comparison needs.

The converged policy at 3M is genuinely strong -- 1224 against a scripted
1054.9 -- and where it wins is as interesting as the margin:

| foe | policy (2 converged seeds) | script |
|---|---:|---:|
| gm-mage | **97.0** | 61.5 |
| gm-mage-str | **95.0** | 72.0 |
| gm-medmage | **97.0** | 78.0 |
| gm-poisoner | **65.0** | 38.5 |
| gm-macer | **61.0** | 37.5 |
| gm-tankmage | **58.0** | 39.5 |
| gm-alchy | 89.5 | **99.0** |
| gm-archer | 76.0 | **88.5** |

It beats the demonstrator by 20 to 36 per hundred against casters and melee, and
trails it by 10 to 12 against the two templates that fight at range.

### Protocol 3: a controlled negative, and a bigger problem behind it

The observation carried distance, dx and dy -- all snapshots, no derivative -- so
a foe four tiles away closing, fleeing, or standing still was one observation.
Protocol 3 added `close_rate` (signed tiles per decision) and `foe_move_rate`
(unsigned foe displacement), taking `ObsDim` 52 -> 54.

The fields are real information, and the clone proves it: `step_ne` recall went
0.167 -> 0.776, `hold` 0.952 -> 0.983, `approach` 0.955 -> 0.975. And it bought
nothing. Three clone fits, on the same demonstrations and wildly different
recalls, score **538, 503 and 489 of 1500**. Per-step imitation accuracy is not
what determines duel performance, and this is the cleanest demonstration of it
in this document.

Why the recall rose is worth knowing. `hold` is 55.6% of all demonstrations and
its `close_rate` has a standard deviation of **0.043**, against 0.28 to 0.54 for
every other action. `close_rate` at step t is the consequence of the action at
step t-1, so for a persistent expert it largely encodes *what it did last step*.
That is a free 55% for a classifier and no knowledge at all about when to close.

Then eight seeds with the fields live scored **850.1** at 1.5M steps, against
1109.4 without -- a 259-win gap. (The "converged" counts in the table below are
1.5M snapshots; the resume above shows they measure training speed, not
outcome. The matched comparisons still stand -- every arm here had the same
budget -- but read the columns as "score by 1.5M", not "score".) Tempting to call that the
shortcut poisoning the policy. It is not established, because two things changed
at once: the fields, and a sync that pulled the working tree's newer combat code
in with them.

The ablation separates them -- same fleet, same sources, the two columns forced
to zero and verified per shard before training:

| run | protocol | fields | sources | mean | sd | converged |
|---|---|---|---|---:|---:|---:|
| base8b | 2 | -- | A | 1109.4 | 126.1 | 5/8 |
| base8c | 3 | on | B | 850.1 | 127.8 | 0/8 |
| m0 | 3 | **off** | B | 937.6 | 194.4 | 2/8 |

**Turning the fields off recovers 87.5 +- 82.2 -- about 1.1 sigma, which is
nothing.** The fields are not the culprit. What is: holding the fields off and
changing only the sources costs **171.8 +- 81.9, about 2.1 sigma**.

So protocol 3 is a genuine negative result -- the motion fields neither help nor
meaningfully hurt -- and the regression was the environment moving underneath the
experiment again.

### The environment moves, and what that was shown to cost

Across one source change, measured on the same shards on the same day, each at
1.5M steps:

| | sources A | sources B | change |
|---|---:|---:|---:|
| scripted tactic | 1046.5 | 1054.9 | **+8.4** |
| fresh training, 1.5M | 1109.4 | 937.6 | **-171.8** |

An earlier draft called this proof that the policy "encodes the exact combat
code it trained against" and that any upstream change invalidates it. That is
more than the experiment supports. What was compared is two *fresh* training
runs on two code versions at a fixed budget -- and the resume above shows the
1.5M number on B was nowhere near its ceiling (937.6 -> 1224.2 at 3M). So the
honest reading is narrower: **the same training reached a lower score on the
newer code by 1.5M steps**, a learning-rate difference, while the scripted
tactic did not move at all. Whether a *trained* policy survives a code change
has not been tested, because sources A no longer exist.

It can be, going forward, and cheaply: the m0r checkpoints are kept. The next
time the tree is synced into the fleet, evaluate them on the new sources
*before* anything is retrained. That single batch measures transfer directly
instead of inferring it.

What does hold: the reward knobs were the original question and remain the
wrong lever. No knob has ever produced a measurable effect. The training budget
produced +287 paired, and an upstream change that the script did not notice
produced -172 at a fixed budget. Those are the two things that move this
number.

### Is the margin just not healing? No -- and potions are a trap against one foe

The converged policy wins with about one potion and no bandages per duel, where
the scripted tactic uses eight and eleven against a mage. Under the
disarm-to-drink rule every potion costs two swing-timer resets, so the cheap
explanation was that the policy's whole edge is declining to heal. The scripted
tactic on the same chassis with the consumables removed tests that directly --
`gm-halberd-nopots` (no potions, bandages kept) and `gm-halberd-noheal`
(nothing), derived in `RlVariants.cs`, eight shards each, 1500 trials each:

| chassis, `duel-melee` | wins / 1500 | sd |
|---|---:|---:|
| gm-halberd | 1054.9 | 13.3 |
| gm-halberd-nopots | 748.6 | 15.8 |
| gm-halberd-noheal | 755.4 | 13.7 |
| **policy, 3M steps** | **1224.2** | 66.2 |

**Taking the script's consumables away costs it 300 wins.** The policy wins 1224
without them. Its margin is not an omission the script could copy; it wins the
damage race outright -- twice the script's DPS against casters, kills a third
faster -- and the script without heals simply dies. That is a genuine tactic.

Two balance findings fall out of the per-foe columns, and they are the kind of
thing this lab exists to find:

| foe | script | no pots | no heal | policy |
|---|---:|---:|---:|---:|
| gm-alchy | 96.0 | 19.0 | 20.2 | 89.5 |
| gm-archer | 88.6 | 29.5 | 19.8 | 76.0 |
| gm-tamer | 99.6 | 29.4 | 34.0 | 97.2 |
| gm-mage-str | 65.6 | 34.2 | 35.2 | 95.0 |
| gm-axe | 64.9 | 67.8 | 65.1 | 75.2 |
| gm-katana | 76.0 | 73.2 | 76.0 | 80.2 |
| **gm-poisoner** | **35.1** | **62.0** | **67.8** | 65.0 |
| gm-macer | 36.8 | 51.1 | 43.6 | 61.0 |

- **Bandages are worth nothing once potions are gone.** nopots keeps them and
  scores 748.6; noheal drops them too and scores 755.4. A bandage is seconds of
  not swinging, and against anything already in melee that is a net loss.
- **Cure potions lose to a poisoner.** The script scores 35 with a full belt and
  62 to 68 without one -- a swing of thirty per hundred in the wrong direction.
  The tactic cures on every poison tick, disarms to do it, loses the swing
  both ways, and is poisoned again before the weapon is back. The policy's 65
  against the same foe is exactly the no-potion script: it learned not to cure.
  Either the `duel-melee` cure threshold is wrong under the new rule, or the
  disarm cost is harsh enough that curing is never right in melee. Both are
  worth a look by whoever owns the potion change.

The consumables matter almost entirely against ranged foes and casters -- alchy,
archer, bowman, tamer each lose sixty to seventy per hundred without them --
and barely at all against melee, where axe, katana and fencer are unchanged.
The script survives range by out-sustaining it; the policy survives range by
closing, and does so less well than it sustains, which is the residual 10-12
per hundred it still trails on the two archers.

Measured on fleet fingerprint `4d619dca1366`; the gm-halberd bar is from
`f4f759c8b90f`, which differs only in RL-side code the scripted tactic never
executes.

### One body, or a duellist? Zero-shot into four other kits

Everything above is one chassis. The eight 3M-step checkpoints were put,
untouched, into four other melee bodies and scored against the same fifteen
foes -- and the scripted `duel-melee` tactic was scored in the same bodies,
because a kit's own bar is the only thing its policy score can be read against.

| body | policy | sd | script | margin | |
|---|---:|---:|---:|---:|---|
| gm-halberd | 1224.2 | 66.2 | 1054.9 | +169.3 | trained here |
| gm-macer | 1214.5 | 75.2 | 1069.0 | **+145.5** (5.5 sigma) | transfers fully |
| gm-axe | 954.0 | 135.6 | 822.0 | **+132.0** (2.8 sigma) | transfers |
| gm-katana | 559.1 | 140.2 | 494.0 | +65.1 (1.3 sigma) | marginal |
| gm-fencer | 513.2 | 185.0 | 581.0 | -67.8 | does not |

The body names hide what actually separates them, so, once:

| body | weapon | hands | skill |
|---|---|---|---|
| gm-halberd | Halberd | two, no shield | Fencing |
| gm-macer | WarHammer | two, no shield | Macing |
| gm-axe | TwoHandedAxe | two, no shield | Swords |
| gm-katana | Longsword | one, with shield | Swords |
| gm-fencer | WarFork | one, with shield | Fencing |

On this shard `SkillName.Fencing` is the **polearm** skill -- `BaseSpear` and
`BasePoleArm` both return it -- and the kryss and the knives are Swords. So
"gm-fencer" is not a kryss duellist: it is a war fork and a shield, under the
*same skill as the halberdier*. Read a weapon's skill from `DefSkill`, never
from stock UO.

Which makes the split plain. The policy transfers to every two-handed body and
to neither shield body, and skill has nothing to do with it: the halberd and the
war fork share one and sit at opposite ends of the table. What was learned is a
two-hander's damage race. Grouped by opponent, policy minus script, per hundred:

| body | vs mages | vs ranged | vs melee |
|---|---:|---:|---:|
| gm-macer | +25.4 | -12.6 | +15.4 |
| gm-axe | +30.2 | -17.4 | +14.6 |
| gm-katana | +40.8 | -31.6 | +7.9 |
| gm-fencer | +28.1 | -51.6 | +5.6 |

The edge over the script against mages survives every body. The deficit against
ranged foes is the one that scales: a dozen per hundred where the body can win a
damage race, thirty to fifty where it cannot. That is the learned strategy
showing through -- win the race and do not stop to heal -- in a body whose weapon
cannot win it, which the policy has no way to know: it observes its weapon's
speed and reach and nothing about how hard it hits.

The controls are a balance finding on their own -- and it is about hands, not
about which sword. Same tactic, same 700 points, same fifteen foes:

| body | script wins / 1500 |
|---|---:|
| gm-macer | 1069 |
| gm-halberd | 1055 |
| gm-axe | 822 |
| gm-fencer | 581 |
| gm-katana (longsword) | 494 |

And the longsword's 494 is mostly not losing, it is failing to finish. The
scripted longsword mirror goes **1 win, 3 losses, 96 timeouts** in a hundred.
The body deals about 1.2 DPS where the mace deals 2.7; against anything that
heals it cannot kill inside 150 seconds (67 to 96 percent draws against axe,
fencer and itself), and against the heavy hitters it simply loses, 72 to 79 per
hundred. Both shield builds sit at the bottom (494 and 581) and all three two-handers
above them (822 to 1069): a GM in plate with one hand and a shield does less
than half the damage of the same points spent on a two-hander, and against
anything that heals it cannot finish.

### 6M steps: every seed becomes the special one

The zero-shot table ranked the eight checkpoints identically in all five bodies,
and one of them -- seed 1, 1370 at home -- scored 876 as a fencer and 863 with a
longsword where the average checkpoint scored 513 and 559. Against melee it took
1.06 DPS where its siblings took 2.0. It looked like a different class of policy.
It was the same policy, further along. All eight resumed from 3M to 6M:

| seed | 3M | 6M | melee wins /100 | melee DPS taken |
|---:|---:|---:|---:|---:|
| 0 | 1200 | 1335 | 84.6 | 0.87 |
| 1 | 1370 | 1375 | 88.3 | 0.88 |
| 2 | 1201 | 1372 | 89.4 | 1.05 |
| 3 | 1157 | 1365 | 87.0 | 1.02 |
| 4 | 1188 | 1377 | 89.7 | 1.00 |
| 5 | 1213 | 1355 | 87.3 | 0.91 |
| 6 | 1199 | 1366 | 87.4 | 0.96 |
| 7 | 1266 | 1376 | 90.9 | 0.93 |

**Mean 1365.1, sd 14.2, against a scripted 1054.9** -- 91 percent of duels won
where the demonstrator wins 70. Seed 1 moved five wins in three million steps,
so about 1375 is the ceiling of this architecture and observation. Every seed
now takes half the melee damage, and the deficit against ranged foes has closed
to 86-89 per hundred against the script's 91. With a seed spread of 14, one seed
at this budget is nearly a measurement. The default budget is 6M.

What the tactic is has been traced (`ml/trace.py`) but not explained. Against
melee, the strong policy moves away after its own swing about three times as
often as a 3M sibling (6.7 percent of decisions against 2.3), heals a third as
much (3.1 against 9.1), and its opponent is observed casting 8.1 percent of the
time against 2.3 -- the melee templates carry magery and heal by spell. The
damage it takes is halved in every phase of its swing cycle, not at one moment.
A plausible reading is that the pressure forces the scripted foe into healing,
and a ServUO attacker cannot swing mid-cast and loses two swing timers to every
potion, so the foe's damage falls as its healing rises. That is not established:
it needs foe-side counters (swings attempted and landed, casts, drinks) in
`LabSide`/`LabReport`, which this work does not own.

### Does a better policy at home travel further? Half yes

The 6M checkpoints, untouched, back in the two bodies the 3M ones failed in:

| body | 3M policy | 6M policy | script | 6M margin |
|---|---:|---:|---:|---:|
| gm-katana | 559.1 | **751.2** (sd 128) | 494.0 | **+257** (5.7 sigma) |
| gm-fencer | 513.2 | 479.1 (sd 192) | 581.0 | -102 |

With a longsword the extra training at home was worth 190 wins abroad. As a
fencer it was worth nothing overall, and the reason is in the columns: against
every melee foe the 6M policy in a fencer's body now wins 38 to 52 per hundred
where the script wins 0.5 to 5 -- and against ranged foes it still collapses.
The melee tactic travels to any body. Surviving range does not, because at home
it never had to be learned in a body this fragile. That is an argument for
training across bodies, not for more steps in one.

### A second kit: the archer

Same pipeline, nothing changed but the batch files (`gen_kit_batches.sh` derives
a kit's demo, pre-train, eval and control batches from the halberd's, so foes,
interleaving and repeats are identical): clone from `rl-demo-archer`, then four
PPO seeds at 6M in a `gm-archer` body.

| | wins / 1500 |
|---|---:|
| scripted `duel-archer` | 643.0 (648, 638) |
| clone | 461 |
| **policy, 6M** | **841.2** (916, 903, 798, 748) |

**+198 over the scripted archer.** It beats the script against every melee foe
by 15 to 33 per hundred, and against the alchemist it wins 89 where the script
wins **1** -- the scripted archer stands in the blast radius and the policy does
not. It trails against one opponent only: the tamer, 64 against 99.5. The seed
spread (about 80) is wider than the halberd's 14 at the same budget, so the
archer is probably not finished at 6M.

The mage kit's first attempt failed in an instructive way. A mage duel is about
67 decisions where a halberd duel is 110, so batches sized by analogy run dry:
the clone timed out on a drained queue, wrote no model, and four PPO arms then
"scored" 0 of 1500 -- which is what a missing policy holding still looks like.
The scripted bar from that run is real, though, and is a finding: **`duel-mage`
wins 271 of 1500** -- 2 to 6 per hundred against any melee foe, none against
archers -- while the same template run as an *opponent* uses `duel-mage-legacy`
and does far better. The newer tactic is much the weaker of the two.

### A third kit: the mage

Rerun with batches sized for a 67-decision duel (500k demonstrations, a 150k
trial pre-train queue), eight seeds at 6M in a `gm-mage` body:

| | wins / 1500 |
|---|---:|
| scripted `duel-mage` | 271.0 (279, 263) |
| **policy, 6M** | **585.8** (288, 304, 551, 567, 610, 729, 759, 878) |

**+315 over the scripted mage, 4.3 sigma** -- and plainly unfinished: the seeds
span 288 to 878 where the halberd's span 1335 to 1377 at the same budget. The
clone it starts from is also a far poorer imitator than the melee ones (recall
0.53 to 0.61 on its three commonest actions, against about 0.95), because what a
mage does next depends on spell sequencing the observation barely describes.

Against melee the policy turns the script's 2 to 6 per hundred into 33 to 46,
and it wins the mage mirror 94 to the script's 51. One column does not move:

| foe | policy | script |
|---|---:|---:|
| gm-archer | 3.9 | 0.0 |
| gm-bowman | 1.1 | 0.0 |

**A GM mage wins essentially never against a GM archer**, scripted or learned,
while the archer policy beats mages 85 to 92 per hundred. Two independent
controllers agreeing on a 96-to-100 percent loss reads as something in the rules
rather than a weakness of either AI.

*Withdrawn below: the first draft of this paragraph named the mechanism --
arrows interrupting casts -- without looking. The trial logs say otherwise.*

### One model, seven bodies

Halberd, katana, fencer, macer, axe, archer and mage: one clone fitted to
demonstrations from each body's own scripted tactic, a trial per body in turn,
then one PPO learner across all eight shards (`--ports`, `uoduel/multienv.py`)
at 10.4k agent-steps a second. 128,128 rather than 64,64; 42M steps, which is
the halberd's 6M per body. Evaluated once per body, a body per shard:

| body | multi7 | script | margin | best single-body result |
|---|---:|---:|---:|---|
| Halberd | **1379** | 1055 | +324 | 1365, its own specialist at 6M |
| Macer | **1402** | 1069 | +333 | 1215, halberd policy zero-shot |
| Axe | **1336** | 822 | +514 | 954, zero-shot |
| Archer | **1215** | 643 | +572 | 841, its own specialist at 6M |
| Fencer | **1151** | 581 | +570 | 479, zero-shot -- below the script |
| Katana | **1106** | 494 | +612 | 751, zero-shot |
| Mage | **816** | 271 | +545 | 586, its own specialist at 6M |
| **all** | **8405 / 10500** | 4935 | +3470 | |

**80 percent of duels across seven bodies, against the demonstrators' 47.** It
is better than every specialist in every body, including the halberd's own, so
sharing a network cost nothing and the wider net may have bought a little. The
kits that were hardest to train alone gained most from company: the archer 374
over its own specialist, the mage 230.

The fencer is the result the zero-shot test predicted. A halberd-trained policy
in that body won melee and died to range, because range never had to be survived
in a body that fragile. Trained in it, the model wins 67 per hundred against
ranged foes and 72 against melee.

This is one seed. The halberd's seed spread at its ceiling was 14 wins, and the
margins here are in the hundreds, but the multi-body spread itself has not been
measured.

**A correction to the balance reading above.** The scripted controls put both
shield builds at the bottom (494 and 581 against 822 to 1069) and the scripted
longsword mirror at 96 percent timeouts, and that was written up as shield
builds being unable to finish a fight. With a good controller the same two
bodies score 1106 and 1151 and win 72 per hundred against melee. The builds can
kill; the `duel-melee` *script* cannot kill with them -- it turtles into the
clock. The real gap between one hand and a shield and a two-hander is about 20
percent (1106-1151 against 1336-1402), not the 50 the scripts showed. The
lesson generalises: a balance number measured with a weak controller is a
statement about the controller.

What did not move: a mage against the two archers and the alchemist wins 30 per
hundred, up from almost nothing but still the worst cell in the table, and the
archer against ranged foes 68.

### Body against body: the blind-pick game

With one controller competent in all seven bodies, balance can be measured with
the policy on *both* sides (`foetactic=rl`) instead of a script on one. All 49
ordered pairs, 200 duels a cell, 9800 in all; a win scores 1, a timeout a half,
and each pairing is folded over both side assignments.

The first pass, with `multi7`, had a flaw on its diagonal: in the mirrors -- same
body, same weights -- the first-listed side won 47.2 percent and lost 17.6. The
model had only ever trained as that side; the `team` observation had never been
1 for it. `multi7b` resumed for 21M steps on a batch alternating sides against
scripted foes (one agent a duel, none of self-play's failure modes), and its
mirrors come out **24.0 won, 28.0 lost, 48.0 drawn**. The bias was the policy's
and the arena is symmetric. Learning the far side cost 1.4 percent on the near
one (8287 of 10500 against scripts, from 8405), most of it the archer's.

The matrix from the even-handed controller:

| row vs column | halberd | hammer | axe | sword+shd | fork+shd | archer | mage | mean | draws |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| halberd 2H | -- | 52 | 65 | 77 | 77 | 57 | 73 | **66.7** | 36% |
| hammer 2H | 48 | -- | 62 | 78 | 76 | 55 | 71 | 65.1 | 37% |
| archer | 43 | 45 | 45 | 53 | 51 | -- | 94 | 55.2 | 50% |
| axe 2H | 35 | 38 | -- | 65 | 66 | 55 | 69 | 54.7 | 42% |
| fork + shield | 23 | 24 | 34 | 50 | -- | 49 | 76 | 42.6 | 46% |
| sword + shield | 23 | 22 | 35 | -- | 50 | 47 | 72 | 41.5 | 49% |
| mage | 27 | 29 | 31 | 28 | 24 | 6 | -- | 24.2 | 41% |

The ordering is transitive; there is no rock-paper-scissors. The halberd beats
every other body, so the equilibrium of the blind-pick game is **98.7 percent
halberd**, with the hammer earning 48.5 against it and nothing else above 43.5.
Halberd over hammer at 52-48 is a coin flip: the honest top tier is "a
two-handed polearm or hammer". The first pass agreed on all of this; what the
side bias had inflated was the archer, whose 63-64 against the shield builds
became 51-53.

By the standard this lab was built for -- an imbalance that good play on both
sides does not overcome -- this is one:

- **Two hands beat a shield, about 77 to 23** at the top, with five strong melee
  controllers on both sides. This is the solid finding.
- **The archer takes the mage 94 to 6, and the mage loses to everything** at
  24.2 against the field -- but read the next section before believing either.
  `gm-mage` has twenty-five hit points, and a share of its draws were the
  policy walking out of the arena. Neither number says much about mages.
- Draws rise with competence -- 36 to 50 percent, mirrors about half. Two good
  players in these bodies often cannot finish each other in 150 seconds.

### What the trial logs said about the mage, the archer and the war fork

The per-trial CSV (`*-trials.csv`) carries casts begun, cursors delivered, casts
completed, casts disturbed, swings, hits, final hit points and mean distance, for
both sides. Three explanations offered above did not survive reading it.

**The mage is a 25-hit-point body.** `gm-mage` is 25 Str / 100 Dex / 100 Int.
Against the two archers it begins 8 to 11 casts a fight, completes nearly all of
them, has **0.2 to 0.7 disturbed**, deals 50 to 75 damage to a 100-point foe, and
dies to the second bolt from a heavy crossbow. Interruption has nothing to do
with it. `gm-mage-str` (75/75/75) and `gm-medmage` (50/100/75) already existed;
the glass cannon was simply the one that got trained, and both now join it.

**A third of the mage's draws were the policy leaving.** An arena is open ground
with nothing at its edge, and a draw (-0.75) costs less than a loss (-1). Mean
distance over twenty tiles -- in a field fourteen across -- in **75 percent of
duels with the tank mage, 38 with the strength mage, 21 with the tamer**, one of
them at 91 tiles with eleven energy bolts "completed" and no damage done. It
read as a timeout-heavy matchup and was reward hacking. `RlTactic.LeavesArena`
now masks any step that would carry the bot out of its own arena: only outward
steps, only at the edge, and never `approach`, so nothing can be trapped.

**The archer's hit rate is not a fault.** It lands 15 to 32 percent of its
swings, which looked like wasted shots until the scripted archer turned out to
land 5 to 33. Archery here requires standing still to fire and a refused shot
still counts as a swing. The policy wastes fewer than its demonstrator. Its one
weak cell, the tank mage at 25-13-62, is a true stalemate: a kiting archer
against a plate healer.

**Why the war fork needed training of its own.** The halberd-only policy's plan
is a short damage race with almost no healing -- 0.6 potions a fight at home.
Dropped into the fork-and-shield body, against melee:

| | halberd-only policy | seven-body model | script |
|---|---:|---:|---:|
| wins / losses / timeouts | 21 / 14 / **65** | **89** / 3 / 8 | 4 / 36 / 60 |
| damage dealt, DPS | **1.09** | 2.17 | 1.40 |
| potions a fight | **4.3** | 1.5 | 2.9 |
| bandages a fight | 0.9 | **7.6** | 0.0 |

The fork hits about half as hard, so the race runs twice as long, and the only
sustain the policy knows is potions -- each a disarm and a re-arm -- so its damage
falls *below the script's* and two thirds of its fights run out the clock. Trained
in the body, the model doubles its damage. It could not have worked that out on
the spot: it observes its weapon's speed and reach and nothing about how hard it
hits, and it had never been in a 95-second fight.

*Correction, same day.* The first draft of this paragraph said the in-body model
"sustains with bandages". It attempts 6 to 7 a fight; the `heal.bandage` counter
says they restore **0.05 to 0.4 hit points a fight** in every melee body, and
0.0 for the script. Bandaging is not a combat action on this shard (twelve-second
floor inside the combat window, ended by either side's swing;
`Scripts/Custom/Healing/README.md`), so the attempts are a free action with
nothing behind it, and the policy spams it because nothing says not to. What the
in-body model actually changed is on the other side of the ledger: weapon damage
*taken* per fight 102 to 48, disarms 5.3 to 2.4, potions 4.3 to 1.5. Why it
takes half the melee damage is still the open question the foe-side counters
are for. Bandages are now masked while `CombatBandaging.InCombat` (protocol 4).

### Nine bodies, a bounded arena, and what is actually wrong with the mage

`multi9` resumes `multi7b` for 27M steps with the arena boundary in force and
the two sturdier mages added. Against the scripted foes:

| body | multi9 | script | | body | multi9 | script |
|---|---:|---:|---|---|---:|---:|
| Hammer 2H | 1421 | 1069 | | Fork + shield | 1200 | 581 |
| Halberd 2H | 1403 | 1055 | | Sword + shield | 1084 | 494 |
| Axe 2H | 1344 | 822 | | Mage, 75 hp | 836 | 382 |
| Archer | 1228 | 643 | | Mage, 25 hp | 767 | 271 |
| | | | | Mage, 50 hp | 665 | 322 |

**The boundary works.** Flight -- mean distance over twenty tiles -- falls from 75
percent of the 25-hp mage's duels with the tank mage to 6, and to zero nearly
everywhere else. That cell goes from 8 won, 14 lost, 78 drawn to **41-42-17**:
the draws had been hiding a real, even matchup.

Body against body, policy on both sides, 16,190 duels (mirrors 27 won, 32 lost):

| body | against the field | | body | against the field |
|---|---:|---|---|---:|
| Halberd 2H | 74.2 | | Fork + shield | 47.8 |
| Hammer 2H | 73.0 | | Sword + shield | 43.7 |
| Archer | 65.5 | | Mage, 75 hp | 38.2 |
| Axe 2H | 57.1 | | Mage, 50 hp | 31.9 |
| | | | Mage, 25 hp | 18.7 |

The equilibrium is still the halberd alone (99.4 percent; hammer 45.8 against
it). And hit points did not rescue the mage: at 75 it loses to the archer 10 to
90 and to the two-handers about 20 to 80, and beats only the smaller mages.

This time the reason was read from the logs before it was written down. Every
template carries GM Magic Resist. Per fight, the 75-hp mage:

| against | offensive casts | heals | damage per offensive cast | DPS out | DPS in |
|---|---:|---:|---:|---:|---:|
| archer | 8.7 (6.4 of them Poison) | 3.6 | 7.0 | 0.48 | 2.00 |
| bowman | 7.0 (5.7 Poison) | 8.8 | 5.4 | 0.27 | 2.92 |
| halberd | 9.4 | 3.9 | 16.5 | 1.32 | 0.92 |
| tank mage | 13.5 (9.0 Energy Bolt) | 0.9 | 11.0 | 2.19 | 2.12 |

Casts are not being interrupted -- 0.2 to 0.3 disturbed a fight. They land, for
11 to 19 points each against resist, and the most the mage sustains anywhere is
about 2.2 DPS, against weapons that deliver 2.0 to 3.1 to a body with less
armour and fewer hit points. Against the archers it is worse than that: it spends
its mana on Poison, which the archer cures, and on healing itself, and deals a
fifth of what it takes. Pure Energy Bolt would cap near 1.5 DPS on a 100-point
mana bar against a 100-hit-point target that also heals.

So the mage's place at the bottom is mostly arithmetic -- universal GM resist,
spell damage, mana -- and that is a finding for whoever tunes those. What the
controller is missing is the one thing a mage has against a healer: **burst**.
The lab's scripted `cheese-combo` pays for a spell out of reach, walks in holding
the cursor and lands it together with an explosion potion; the policy's casts
resolve the moment they finish, because `LabBot` answers every target cursor in
the same tick. That is a gap in the action space, not in training, and it is the
next protocol change. (`duel-mage-bank`, mentioned here in an earlier draft,
banks *mana*, not a spell.)

### Protocols 4 and 5: the held cursor, and a lesson in priors

Three questions were on the table: can every body cast Greater Heal (yes --
every GM template carries Magery 100, a spellbook and reagents, and the melee
bodies cast it 1.1 to 1.6 times a fight for 41 to 55 hit points, more than they
get from potions); are bandages worth anything (no -- see the correction above:
4 to 7 attempts a fight heal under half a hit point, because a bandage cannot
complete inside the combat window on this shard); and does the policy observe
its own kit and skills (inventory yes, equipment only as swing speed and reach,
skills not at all, and the foe's kit not at all).

**Protocol 4** answered all three at once, since each invalidates checkpoints:
22 observation fields (own held cursor and its circle, the foe's open cursor,
own weapon damage / two-handed / shield / armour, ten own skills, the foe's
visible kit), `bandage_self` masked while `CombatBandaging.InCombat`, and the
cursor: every cast completed onto a standing cursor and a `release` action
landed it. `LabBot` already had `HoldTarget` and `ReleaseTarget` for the
scripted `cheese-combo`; the policy had simply never been given them.

Rather than re-clone, `train_ppo.py grow` fits the old checkpoint into the new
shapes: the first layer's new columns and the action head's new row start at
zero, everything learned is kept, and the old logits are reproduced exactly on
the old inputs. `release` was given a bias of 12 so that a grown model would
release at once rather than let spells lapse.

It did release at once. After 27M steps from `multi9`:

| body | multi9 (old bar) | p4 (old bar) |
|---|---:|---:|
| Halberd | 1403 (1055) | 1303 |
| Sword + shield | 1084 (494) | 788 |
| Archer | 1228 (643) | 766 |
| Mage, 75 hp | 836 (382) | 407 |

Every body down, the mages halved. Three experiments to say why, because two
things had changed at once.

**The environment had moved.** The tree sync that carried the protocol also
carried a retuned drunkenness rule (`Healing.cfg`: onset 12 to 13, penalty per
drink 10 to 4). The scripted foes budget three potions a fight, and under the
old rule the third had been costing them 30 points on every skill for the rest
of the duel; now it costs nothing. Re-measured on the new fleet, the bars:

| body | old bar | new bar | | body | old bar | new bar |
|---|---:|---:|---|---|---:|---:|
| Halberd | 1055 | **1165** | | Sword + shield | 494 | **651** |
| Hammer | 1069 | 1127 | | Archer | 643 | 635 |
| Axe | 822 | **913** | | Mage 75 / 50 / 25 | 382 / 322 / 271 | 328 / 273 / 295 |
| Fork + shield | 581 | **746** | | | | |

The fingerprint covers `Scripts/Custom/Combat/*.cs` and nothing else, so a
change in `Config/` or `Scripts/Custom/Healing/` is invisible to it. The nine
scripted controls (`bars9.sh`) are now the first thing run after any sync.

**The control.** Protocol 3, from a git worktree of the previous commit, on the
same fleet, resumed from the same `multi9` for the same 27M steps (`p3new`).
Whatever separates it from p4 is the protocol and nothing else:

| body | new bar | p3 control | p4 | **p5** |
|---|---:|---:|---:|---:|
| Halberd | 1165 | 1233 | 1303 | **1340** |
| Hammer | 1127 | 1244 | 1200 | **1295** |
| Axe | 913 | 1080 | 1067 | **1087** |
| Fork + shield | 746 | 540 | **879** | 873 |
| Sword + shield | 651 | 681 | 788 | **810** |
| Archer | 635 | **845** | 766 | 795 |
| Mage, 75 hp | 328 | 395 | **407** | 399 |
| Mage, 50 hp | 273 | **414** | 367 | 382 |
| Mage, 25 hp | 295 | 478 | 428 | **554** |
| total | | 6910 | 7205 | **7535** |

So protocol 4 was ahead of its control by 295 despite paying half a decision of
latency on every spell. The collapse against `multi9`'s numbers was the scripts
fighting at full skill.

**The trace.** `trace_hold.py` over 1,500 recorded duels in each of three bodies:
held decisions **mean 0.00, p90 0**, in every body, harmful and heal alike. The
p4 policy released on the first decision the cursor stood, every time, and had
never once held a spell in 27M steps. A prior of 12 against competing logits of
4 to 6 is sampled against with probability around e^-6, and PPO cannot learn the
value of an action it never takes. The mechanic had been built so that it could
not be explored.

**Protocol 5** inverts it. A cast lands on completion exactly as it always did,
at no cost; a `hold_cast` action, legal only while the words are being spoken,
marks that cast to stand on its cursor until `release`. The default is the old
behaviour and holding is a choice made inside a three-to-five-decision window,
with both new actions at logit zero. Same start, same budget, same fleet: 7535,
the best of the three in seven bodies of nine, and the 25-hp mage up 478 to
554. The nine-body matrix under p5 keeps the order -- halberd 73.1, hammer 69.3,
axe 61.7, archer 58.9, shields 50 to 51, mages 39 / 31 / 15 -- with the
equilibrium still the halberd alone.

And then the same trace on p5, 75-hp mage, 374 recorded fights: **`hold_cast`
taken on 3 of 7,643 casts.** It does not hold either. The 625 over the control
is the kit and skill fields, the bandage mask, and one seed's worth of noise --
not the cursor. The mechanic is built and legal and unused: a precast pays off
in one rare, delayed situation (arriving at range with the spell already up),
and every step of the way the shaping reward says land it now. PPO with an
entropy of 0.01 does not find that on its own in 27M steps, in either design.

The scripted `cheese-combo` already precasts, so `RlDemo` now labels
`hold_cast` and `release` off `LabBot.HoldTarget` and the cursor closing
(`rl-demo-cheese`), and the mage was cloned from it two ways:

- p5 warm-started and nudged at a tenth of the usual rate: `hold_cast` recall
  0.00, and the policy damaged on the way (124 of 1500 in the mage). The
  demonstrator lives at 8 to 11 tiles spamming held magic arrows once its mana
  is low, a long way from anything p5 does, so a light touch moved everything
  except the one thing wanted.
- From scratch, class-weighted: `hold_cast` recall 0.43, `release` 0.49. So
  the behaviour *is* learnable by imitation.

And then the question that should have come first. **`cheese-combo` itself, in
the 75-hp mage against the ladder: 239 of 1500** -- below the plain mage script
(328) and below p5 (399). It loses 0-100 to every melee body and both archers
and wins only against the other mages and the turtle. Under universal GM resist
a held spell lands for the same 11 to 19 points as an unheld one, so arriving
with one up buys nothing the plain script's rate does not already get. Cloning
that teacher would seed a losing line.

So the precast question closes where the trial logs pointed two sections ago:
the mage's place is arithmetic. The action space now carries the burst tools,
the demonstrator path can teach them, and there is nothing for them to buy
until resist, spell damage or mana move. When they do, the measurement is
`bars9.sh` for the new bars and a resume of `p5` on the fleet.

Two things about the new environment, for whoever tunes it. Under the cheaper
potions the policy-versus-policy game is far drawier: shield mirrors time out
67 to 70 percent of the time, and mirrors overall 70 percent against 41 before.
And the archer still beats the 75-hp mage 90-10: the potion rule did nothing
for the mage, which was the prediction.

### A heavier Flame Strike, lab only

The first number to move: Flame Strike at 3.5 seconds (from the era's 2.0)
and a 58-76 base roll (from 27-48), before resist and the EvalInt scalar as
before -- a spell slow enough to be worth precasting and heavy enough to be an
opener. Lab-only, by config: `Custom/Magic/LabSpellTuning.cs` reads
`CombatLab.FlameStrike{CastSeconds,MinDamage,MaxDamage}` and the tree's
defaults are stock.

Bars first, on the new code (script against script):

| body | stock FS | heavy FS | | body | stock FS | heavy FS |
|---|---:|---:|---|---|---:|---:|
| Mage, 25 hp | 295 | **485** | | Halberd | 1165 | 1098 |
| Mage, 75 hp | 328 | **438** | | Hammer | 1127 | 1072 |
| Mage, 50 hp | 273 | **382** | | Axe | 913 | 880 |
| cheese-combo, 75 hp | 239 | **437** | | Archer | 635 | 616 |

The mage scripts gain 110 to 190 and the melee bars give back 30 to 65, since
the mages on their ladder now hit back. The precaster nearly doubles and draws
level with the plain mage script instead of trailing it by 90: the spell is
now heavy enough that arriving with one up is worth what the cast costs. Both
scripts get about 3.3 Flame Strikes off a fight and complete 1.1 of them -- a
3.5-second cast is disturbed two times in three by anything in melee reach.

Then `p5` resumed for 27M steps under the new spell (`p5fs`):

| body | bar (heavy FS) | p5 (stock FS) | p5fs |
|---|---:|---:|---:|
| Mage, 25 hp | 485 | 554 | 566 |
| Mage, 75 hp | 438 | 399 | **351** |
| Mage, 50 hp | 382 | 382 | **309** |
| Halberd | 1098 | 1340 | 1298 |
| Archer | 616 | 795 | 803 |

Nothing gained, two mage bodies now under the script, the matrix unmoved
(75-hp mage 39 to 42 against the field). The logs say why: **p5fs casts Flame
Strike 0.00 times a fight in every mage body.** Under the stock spell the
policy had learned it was a poor cast and driven its logit down; 27M steps at
an entropy of 0.01 never re-sampled a spell that now takes 3.5 seconds and
usually gets interrupted. That run measured the old prior, not the new
number. `p5fs2` resets the `cast_flamestrike` row to a neutral logit
(`--reset-actions cast_flamestrike --new-action-logit 4`) so the spell is
sampled in about a fifth of the states where it is legal, and resumes for 15M:

| body | bar (heavy FS) | p5fs | **p5fs2** |
|---|---:|---:|---:|
| Mage, 25 hp | 485 | 566 | **903** |
| Mage, 75 hp | 438 | 351 | **956** |
| Mage, 50 hp | 382 | 309 | **863** |
| Halberd | 1098 | 1298 | 1296 |
| Hammer | 1072 | -- | 1254 |
| Axe | 880 | -- | 1086 |
| Fork + shield | 713 | -- | 879 |
| Sword + shield | 620 | -- | 756 |
| Archer | 616 | 803 | 838 |

The mage bodies double their score and go from under the script to 400 to
500 over it; the melee bodies and the archer do not move.

Policy against policy, though, the mage is where it was. In the nine-body
matrix under p5fs2 (16,172 duels) the 75-hp mage scores 42.0 against the
field, from 39.2 under the stock spell: 20 to 40 against the melee bodies, 10
against the archer, and it now beats the 50-hp mage 64-36 where they had been
even. The equilibrium is the halberd alone at 99.6 percent. A scripted foe
stands and lets a 3.5-second cast finish; a policy-driven one closes and
interrupts it, and against that the heavy strike is worth what the old one
was. The spell change is a real buff to the mage against everything that
does not pressure the cast, and no buff at all against what does. p5fs2 casts Flame
Strike 2.7 to 3.4 times a fight and completes 1.4 to 1.5 of them, a third
more than the script. Two lessons, one about the game and one about the rig:

- **The spell is the lever.** A Flame Strike worth 35 to 46 through resist,
  once or twice a fight, is the difference between a mage that cannot kill a
  healer and one that wins 60 percent of its ladder. The controller found the
  rest -- when to start a 3.5-second cast against a foe that can interrupt it
  -- in 15M steps, once it was allowed to try.
- **A resumed policy keeps its old opinions.** A number that changes what a
  spell is worth does not change a policy that has stopped sampling the spell.
  Resuming under a rules change now means resetting the rows the change
  touches, or the run measures the prior.

And the precast, once more: the trace on p5fs2, 1,500 fights in the 75-hp
mage, **`hold_cast` on 2 of 22,078 casts.** It casts the heavy strike unheld.

### Is the policy fairly trying the precast? Yes, and it is right not to

Two ways to check. First, the logits: in p5fs2's casting states `hold_cast`
sits at -1.5 against 3.7 for the best move and 1.3 for hold. It started at
zero when the row was grown, so PPO sampled it and pushed it down -- it was
tried, and every trial was worse. Second, force it and score it
(`evaluate_opener.py`): every fight opens with the cheese-combo plan imposed
on the policy -- back off to 9 tiles, cast Flame Strike, `hold_cast`, stand
on the cursor, `release` when the foe is within 2 tiles -- and from the
release on the policy is on its own. Same shard, same batch, same checkpoint;
the control is the same code with the opener switched off.

| 75-hp mage, p5fs2 | wins / 1500 | timeouts | halberd | katana | fencer | alchy | tamer |
|---|---:|---:|---:|---:|---:|---:|---:|
| as trained (control) | **945** | 257 | 61 | 74 | 71 | 77 | 80 |
| forced precast opener | 581 | 454 | 36 | 43 | 17 | 6 | 16 |

1,500 openers: 1,463 held, 787 released on arrival, 490 interrupted during
the 3.5-second cast even from 9 tiles, 37 before the hold went up. The ones
that landed did the damage a plain cast would have; every one of them handed
the foe a free approach and the first swing, and the alchemist threw potions
at a mage standing still. The precast forfeits tempo and buys nothing here:
an arena has no line-of-sight or range to deny, a spell does not miss, and a
held strike lands for what an unheld one lands for. The policy's judgement
matched the measurement. If a precast is to mean something on this shard it
has to be given something to buy -- range denial, a miss chance, a burst
partner in the kit -- and that is a rules question, not a training one.

### Paralyze, meditate, Flame Strike

The policy had found Paralyze on its own. In the 75-hp mage under p5fs2 it
casts it 0.9 times a fight against the melee bodies and lands 0.68; each
landing freezes the foe for **14.7 seconds** (T2A: 7 + Magery/5, three
quarters of that through resist, and on this codebase only damage ends it),
17 to 31 seconds of frozen foe a fight against the two-handers. The scripted
mage never casts it. What the policy could not do was spend the window on
mana: there was no meditate action. On this shard a GM mage in leather holds
the trance through walking and casting and loses it to damage by a roll
(`Custom/Magic/FocusedMeditation.cs`), two mana a second for one action, and
the scripted mage takes it.

**Protocol 6** adds `meditate` (legal when not entranced, not casting, below
full mana and off the skill timer) and a `self_meditating` field; `RlDemo`
labels the trance's start. p5fs2 grown into the new shape, meditate at logit
3, 15M steps:

| body | bar (heavy FS) | p5fs2 | **p6** |
|---|---:|---:|---:|
| Mage, 25 hp | 485 | 903 | **1001** |
| Mage, 75 hp | 438 | 956 | **1188** |
| Mage, 50 hp | 382 | 863 | **1083** |
| Halberd | 1098 | 1296 | 1297 |
| Archer | 616 | 838 | 836 |

The largest single gain any change has produced for the mage, and the
highest training return of any run (0.84). The trace on p6, 1,500 fights in
the 75-hp mage: it enters the trance **4.3 times a fight and is entranced in
67 percent of its decisions**; it casts Paralyze 1.6 times a fight and lands
0.7; and inside a landed freeze it re-enters the trance, then casts Flame
Strike in **51 percent** of the windows -- the rest of the frozen seconds go
on repositioning (52 percent of decisions) and waiting for mana (34). That
is paralyze-med-flamestrike, found by the optimiser once it had the verb.
`hold_cast`: 0 of 22,575 casts.

### Fights open at sight range, and a precast is a pre-fight decision

Two rule changes, both from the same observation: what the lab called a
precast was a cast at the start of a fight that begins with the foe six
tiles away and already closing, and no policy should want that.

Every batch now carries `start=9`: each side nine tiles from the centre, 18
apart, the client's update range (`Core.GlobalUpdateRange`). Out of spell
range, out of bow range, in sight. And **protocol 7** adds a precast window:
for `CombatLab.RlPrecastSeconds` (five, in the labs) at the start of every RL
trial both duellists stand frozen and blessed -- nobody moves, nobody is
harmed -- and casting is allowed, so a spell can be finished and held before
the opponent is reachable. The policy sees `precast_left`; `release`,
`attack` and `throw_explosion` are masked until it closes. The scripted
foes do not use the window (a scripted mage that casts into it fizzles on a
blessed target), which is the bar being a bar. Both changes move every
number, so `p7.sh` re-measures the ten scripted controls before p6 is
resumed into the new world.

The bars at 18 tiles are the bars at 12 within 40 either way (halberd 1118,
75-hp mage 402, cheese-combo 403): six more tiles of approach change little
for a script. p6 grown by one field and resumed for 20M (`p7`):

| body | bar (18 tiles) | p6 (12 tiles) | **p7** | | body | bar | p6 | **p7** |
|---|---:|---:|---:|---|---|---:|---:|---:|
| Mage, 25 hp | 523 | 1001 | 936 | | Halberd | 1118 | 1297 | 1324 |
| Mage, 75 hp | 402 | 1188 | 1172 | | Hammer | 1079 | -- | 1253 |
| Mage, 50 hp | 365 | 1083 | 1083 | | Archer | 620 | 836 | 792 |

Against the scripts, nothing: the ladder was already won. Against itself,
everything. Policy against policy, 16,199 duels:

| body | against the field | | body | against the field |
|---|---:|---|---|---:|
| Halberd 2H | 65.7 | | Mage, 50 hp | 44.6 |
| Hammer 2H | 59.7 | | Fork + shield | 43.3 |
| **Mage, 75 hp** | **54.8** | | Sword + shield | 42.4 |
| Axe 2H | 52.6 | | Mage, 25 hp | 36.7 |
| Archer | 50.2 | | | |

The 75-hp mage goes from 42 to 54.8 and from eighth to third: it beats both
shield builds 80-81, the hammer 53 and the axe 59, loses to the halberd
43-57, and still loses to the archer 12-88. The 50-hp mage is up 11 and the
25-hp mage 22. The equilibrium is unchanged -- the halberd alone, 99.6
percent -- because the halberd still beats everything, but the mage is now
the body that beats the most of the rest. Which of the two changes did it,
and whether the policy uses the window at all, is the trace's question.

The trace answers the second: **it does not.** 1,500 fights in the 75-hp
mage, 13.9 decisions a fight inside the window, `hold_cast` 0. What it does
in the window is cast Heal on itself at full health (half its window
decisions), strafe and step (frozen, so nothing happens), and drink cure. It
never learned that the window is different because `hold_cast` came into
this run at the logit p5fs2 had left it -- -1.5, the verdict on holding when
holding meant standing in the open -- and a row that low is never sampled,
window or no window. So the matrix gain is the 18-tile start alone: six
more tiles of approach for the melee foe under a mage that paralyzes and
meditates. `p7b` resets `hold_cast` to logit 3 and resumes for 10M with the
window in place; that is the test the window was built for.

p7b holds -- `hold_cast` on 2.9 percent of casts, 711 releases in 1,500
fights, harmful ones released at a median 10 tiles after a median hold of
zero decisions -- and **never once inside the window** (0 of 14.5 window
decisions a fight; it spends them stepping, frozen, and healing itself at
full health). Ladder unchanged: 75-hp mage 1201, 25-hp 989, halberd 1287.

One reason was in the mask. `release` was legal on any foe in line of sight;
fights open at 18 tiles and spells reach 12, so a spell held through the
window and released at its close fizzled out of range -- the one behaviour
the window exists to test, offered as legal and then punished. A harmful
release now needs the foe within 12 (`p7c`: same start, same reset, 10M
more).

With that fixed, **it holds**: `hold_cast` on 22.9 percent of casts, 2.7 a
fight; harmful holds last a mean 5.2 decisions, a fifth of them three
seconds or more; released at a median 9 tiles. That is the precast as it is
actually played -- pay for the spell out of range, walk in holding it, land
it the moment the foe is in reach -- found by the optimiser once the mask
stopped punishing it. And **inside the window: still zero**, in 1,500
fights. The policy does mid-fight, on its own timing, exactly what the
window offered pre-fight, and a symmetric frozen window at 18 tiles gives a
caster nothing that a cast at 12 tiles a few seconds later does not. The
ladder agrees: 75-hp mage 1181 holding, 1201 not holding, 1172 before
either. So the answer to "is the policy fairly trying the precast" is now
yes on every count -- the row was reset to a sampleable prior, the mask no
longer punishes the release, the window exists and is visible -- and its
verdict is: precast at range, not before the fight. The window can stay for
future rules that give it something to buy (a first-strike bonus, a foe
that arrives already committed); under these it is inert, and the 18-tile
start is the change that mattered.

The matrix under p7 remains the balance picture: halberd 65.7, hammer 59.7,
75-hp mage 54.8, axe 52.6, archer 50.2, 50-hp mage 44.6, shields 42-43,
25-hp mage 36.7; equilibrium the halberd alone.

A second variant -- cast at 9 tiles and let it land on completion, no hold --
separates the hold's cost from the opener's. On the p6 checkpoint (the
meditating mage), 1,500 fights each on three shards:

| 75-hp mage, p6 | wins / 1500 | timeouts | alchy | archer | tamer | poisoner | halberd |
|---|---:|---:|---:|---:|---:|---:|---:|
| as trained (control) | **1220** | 162 | 79 | 25 | 94 | 91 | 80 |
| cast at 9 tiles, no hold | 1082 | 210 | 57 | 21 | 95 | 57 | 65 |
| cast at 9 tiles, held, released at 2 | 972 | 162 | 5 | 10 | 47 | 55 | 74 |

Backing off to cast a 3.5-second spell at the start of a fight costs about
140 wins; standing on the held cursor costs another 110, nearly all of it
against the foes that punish a mage standing still -- the alchemist (79 to
5), the tamer (94 to 47), the archers. The first run of the no-hold variant
was void: the tree's `protocol.py` had been bumped to 6 for the meditate action
while the labs still ran 5, the new evaluator was refused at the handshake,
and the batch ran with nobody at the controls (0 wins, a mage standing
still). The running processes had imported the old module and were fine; the
new launch was not. That is the rule in `rl-never-edit-ml-during-a-run`,
re-learned: the tree's protocol and the labs' protocol are one number until
the labs are rebuilt, and nothing launches from the tree in between.

One operational note: a shard whose fast clock is *bounded* (`set fast 20`)
with a trainer attached stopped consuming its control file altogether -- the
batch never queued and the process sat at zero CPU until restarted. Every run
in this document used `set fast max`; the bounded clock has not been debugged.

### Protocol 8: the foe's last few actions, and memory in general

The policy is a two-layer MLP over the current vector. It has no memory:
every decision is a function of the 78 numbers in front of it. It handles its
own cooldowns because the shard sends them as fractions to ready
(`swing_ready`, `spell_ready`, `potion_ready`, ...), and the mask closes the
actions the timers forbid, so it never has to remember that it swung. What it
never saw was the foe's side of the same clock. It had `foe_casting`,
`foe_cursor_open`, `foe_paralyzed` and the two rate fields -- and nothing
that said the foe swung a second ago and cannot again for three, which in
melee is the whole opening and which a human reads off the animation.

Two smaller blind spots came out of the same audit. `swing_ready` counts up
over the two seconds before the swing; a halberd waits nearly four, so for
the first half of every cycle it reads a flat zero and "just swung" is the
same observation as "halfway there". And the demonstrator's cast-end is
public (the bolt arrives, or the fizzle) but was not a field either.

Protocol 8 adds 35 fields, all of them things a player sees on screen:

- `swing_left_norm`, `foe_swing_left_norm`: both swing timers over a
  four-second window; `foe_weapon_speed_norm` so the foe's cycle length is
  known too.
- A four-slot log of what the foe was seen to do, newest first: one-hot over
  swing, harmful cast, self cast, cast ended, potion, bandage; a detail
  (spell circle over eight; potion 1/4 heal, 1/2 cure, 3/4 refresh, 1
  explosion); and an age over ten seconds. The tactic samples the foe every
  lab tick (`RlAgent.Watch`) from public state -- `NextCombatTime` moves only
  on an actual swing, `Spell` is words of power, a bottle leaving the pack is
  a drink or a throw, a `BandageContext` is a wrap begun. Skills, hidden
  timers and the foe's mask stay hidden.

On how far to take history. Three ways to give the policy the long version
were weighed against this hand-built one:

- **Frame stacking** on the trainer side (`VecFrameStack`): no shard change,
  MLP stays, obs width times N; a warm start would need a column-tiling rule
  in `grow`. Cheap, and the natural next step if four slots prove short.
- **A recurrent policy**: sb3-contrib ships `RecurrentPPO` and `MaskablePPO`
  but no maskable recurrent policy, and the mask is the spine of this rig. It
  would mean a custom policy class and a sequence rollout buffer with
  hidden-state resets at episode ends -- a few hundred lines, two to three
  times slower a step, and not warm-startable from the MLP lineage.
- **An external loopback** (the policy emits memory dims the shard feeds back
  next step): trivial to build, but it is a recurrent net trained without
  backprop through time -- the writes get credit only through reward. Known
  to train badly; not worth a fleet run.

So the shard-side log first, frame stacking if it runs out, recurrence only
if both do. `p8` is `p7c` grown by 35 zero columns, 10M steps, same five kits.

**Result.** Every bar moved up, on the same 10M, the same start and the same
foes:

| body | p7c | p8 | where the gain is |
|---|---:|---:|---|
| halberd | 1246 | **1336** | all melee: macer 71→85, axe 80→91, fencer 73→84, poisoner 61→73 |
| archer | 752 | **831** | alchy 89→99, medmage 88→98, archer 53→63; +7 on every melee body |
| mage 50hp | 1073 | **1147** | halberd 61→78, macer 64→79, tamer 48→66, archer 16→28 |
| mage 75hp | 1181 | **1228** | archer 19→29, axe 73→83 |
| mage 25hp | 1040 | 1055 | katana +25, poisoner +20, tamer −22, alchy −20; one seed, mixed |

A trace of 900 halberd fights (300 against the policy in the same body, 300
against scripted melee) says how. Of the decisions with the foe within two
tiles, cross-tabulated by both swing timers (hold / step / heal / cast, per
cent):

| own timer \ foe timer | foe just swung | foe 2–4 s | foe 0.4–2 s | foe due |
|---|---|---|---|---|
| just swung | 5 / 52 / **18** / **22** | 7 / 58 / 11 / 11 | 9 / 69 / 5 / 3 | 10 / 68 / 3 / 2 |
| 2–4 s | 9 / 58 / 6 / 13 | 12 / 60 / 4 / 10 | 17 / 65 / 3 / 2 | 17 / 57 / 2 / 1 |
| 0.4–2 s | 19 / 42 / 4 / 5 | 24 / 54 / 2 / 2 | 31 / 52 / 0 / 0 | 29 / 41 / 0 / 0 |
| due | 15 / 14 / 2 / 2 | 31 / 18 / 0 / 0 | 43 / 24 / 0 / 0 | **89** / 4 / 0 / 0 |

The two timers do different jobs. Its own decides when to stand: hold is
5–10% just after its swing and 89% when its swing is due, which is the
two-second blind spot closed -- a halberd no longer wanders off in the first
half of its own cycle. The foe's decides when to spend an action on something
other than the trade: casting and healing are 18% and 22% in the beat right
after the foe swung and fall to zero as the foe's swing comes due. It has
learned to cast in the gap. (`attack` is 0% throughout because the tactic
sets the combatant for free; in melee the swing is "stand in reach when the
timer is up", which is what hold is.) The history slots are 52–54% filled
with a median age of 1.5 s in the newest; three-quarters of what they hold
are swings, then cast-ends and potions.

**The matrix moved more than any change before it.** Nine bodies, the policy
on both sides, 16,191 duels, 18-tile starts, p7 → p8:

| | halberd | hammer | axe | sword+shd | fork+shd | archer | mage 75 | mage 50 | mage 25 | **mean** | draws |
|---|---|---|---|---|---|---|---|---|---|---|---|
| **halberd 2H** | 50 | 54 | 57 | 51 | 51 | 85 | 47 | 66 | 52 | **57.9** (−7.8) | 53% |
| **mage 75hp** | 53 | 62 | 63 | 76 | 80 | 12 | 50 | 55 | 62 | **57.8** (+3.0) | 49% |
| **hammer 2H** | 46 | 50 | 56 | 50 | 52 | 79 | 38 | 57 | 48 | **53.5** (−6.2) | 55% |
| **archer** | 15 | 21 | 25 | 39 | 33 | 50 | 88 | 97 | 98 | **52.0** (+1.7) | 32% |
| **axe 2H** | 43 | 44 | 50 | 50 | 50 | 75 | 37 | 52 | 49 | **50.1** (−2.5) | 58% |
| **mage 25hp** | 48 | 52 | 51 | 71 | 75 | 3 | 38 | 43 | 50 | **47.4** (+10.7) | 21% |
| **mage 50hp** | 34 | 43 | 48 | 72 | 71 | 3 | 45 | 50 | 57 | **46.6** (+2.0) | 42% |
| **sword+shd** | 49 | 50 | 50 | 50 | 50 | 61 | 24 | 28 | 29 | **42.6** (+0.2) | 69% |
| **fork+shd** | 49 | 48 | 50 | 50 | 50 | 67 | 20 | 29 | 25 | **42.1** (−1.2) | 66% |

Blind-pick equilibrium: **halberd 50.1%, 75-hp mage 45.9%, archer 3.7%**,
everything else nil; exploitability +0.04. Under p7 it was the halberd alone
at 99.6%.

Two things happened. Melee against melee became a standoff: halberd–hammer
went from 40/38/22 (win/draw/loss) to 16/75/9, halberd–axe from 49/37/14 to
21/72/7, and every two-hander pair now draws three fights in four. Two
duellists who both cast in the gap and both stand still when the swing is
due trade evenly, and 150 seconds is not enough to finish it. The halberd's
mean fell 7.8 points and all of it is here; its record against the archer and
the mages is unchanged. And the mages came up against melee: the 75-hp mage
now beats the halberd 53–47 and the hammer 62–38, and the 25-hp mage, which
had no draws to hide in, gained 24–25 points on the hammer and the fork by
winning 46–51% of its melee fights outright (from 25–36). A mage that can see
the swing coming casts between them.

The archer is untouched by any of it: 3–15 against melee, 88–98 against
mages, a pure counter-pick, now worth 3.7% of the mix because the mage is.

What this does *not* say: whether melee-vs-melee is a draw at any timeout or
only at 150 s. The draw rate is the halberd's whole loss, and a longer clock
(or a draw scored as zero, which the trainer already does at −0.75) would
re-rank the two-handers before it re-ranked the mages.

### Protocol 9: walls, in two layers

Every fight so far was on ground the arena scanner chose for being flat and
empty (`ArenaPool.IsUsable` rejects a site with one impassable tile). The NPC
this is for fights in the world, where the first question is whether the
target can be reached at all -- round a wall, through a door, not through a
locked one -- and an arena policy that has never seen a wall walks into it.

"Understand walls" splits in two, and only one half is the policy's.

**Reachability is the pathfinder's.** It is a graph question with an exact
answer, and asking a net to infer it from a wall pattern is expensive to
learn and wrong at the edges. So the policy gets the answer as three fields
-- `path_reachable`, `path_len_norm` (over 28), `path_detour_norm` (route
minus straight line, over 8) -- from a `MovementPath` to the foe that is
re-planned when the foe has moved, when it runs out, or once a second. And
`approach` is now: the straight step when the foe is in sight and the ground
allows it; otherwise the next step of the path. A refused path step discards
the plan. On open ground the straight step is always taken, so nothing about
the old behaviour changes.

**The local shape is the policy's**, because what to do about a wall -- get
behind it, cut the corner, leave -- is a decision. Eight rays, one per step
action in the same order, each the number of free tiles that way over four
and whether what stops the ray also stops a bolt (the tile beyond it is out
of line of sight). Sixteen fields, no grid, no CNN. A grid stays the fallback
if a behaviour turns out to need the shape of the room.

19 fields, 113 → 132. `p9` is `p8` grown by them on the same flat arenas,
where every one of them is a constant: it should play as `p8` did, it is the
control the graded sites will be read against, and it measures what the rays
and the path cost the harness per step. The sites themselves -- grading the
scanner's candidates by how much of the square is blocked, with the start
line kept clear, and a `site=` key on the batch line -- live in `Arena.cs`,
`LabTrial.cs`, `LabBatchFile.cs` and `CombatLab.cs`, which belong to the
other line of work; the patch is drafted alongside and waits on that.

**Control result.** p9 plays as p8: Mage 1055→1040, MageStr 1228→1249,
MedMage 1147→1140, Halberd 1336→1311, Archer 831→840, every one inside the
±25 the seeds have shown. A 220-fight halberd trace confirms the columns
read as they should on the flat arenas: all eight `ray_*_free` are exactly 1
and all eight `ray_*_cover` exactly 0 on every decision; `path_reachable` is
1 on every decision (the foe's own tile is a valid A* goal, which was the
one thing to check); `path_len_norm` tracks distance; `path_detour_norm` is
0 on 96% of decisions and small elsewhere -- the pathfinder's step count
against a Euclidean straight line, not a real detour. Cost: 9.2k
agent-steps/s at the end of the run against p8's 10.8k, about 15% for the
rays and a path re-planned once a second. Now there is something for the
graded sites to move.

### The terrain curriculum: light, broken, dense, anywhere

The ground came from the other line of work's arena scanner, patched in the
lab copies only (`scratchpad/sitepatch/site-grading.patch`; the tree and
`feat/rl-duel` do not carry it). The scanner now walks the whole Felucca
mainland (search box 0,0 + 5120×4096) at half the old stride and grades every
candidate square by the fraction of it a mobile cannot stand on -- trees,
rocks, walls, water, cliffs all count the same: **open** (nothing), **light**
(≤15%), **broken** (≤35%), **dense** (≤60%), and **any**. A site needs clear
3×3s at the centre and at both start points (6–9 tiles either side), a
pathfinder route between the two start points, no guard zone or house, no
spawner within perception range of the square, and no creature standing in
it. The first version of that rule asked for a clear 29-tile start row and
found 3–9 broken or dense sites per shard, which is a stalled stage; the
route-between-start-points rule finds 103–189 broken and 30–59 dense
(lab1's longer-running world has more creatures on candidate squares, so
its counts are lower than the seven mirrored shards').

Each stage is 10M steps grown from the previous one (p9 → t-light → t-broken
→ t-dense → t-any), the five bars against the scripted foes on the same
ground, and a 750-fight trace on lab1. Wins / losses / timeouts of 1500:

| body | open (p9) | light | broken | dense | any |
|---|---|---|---|---|---|
| halberd | 1311 / 103 / 86 | 1199 / 98 / 203 | 1136 / 171 / 193 | 1187 / 105 / 208 | 1207 |
| archer | 840 / 365 / 295 | 815 / 249 / 436 | 784 / 342 / 374 | 841 / 293 / 366 | 861 |
| mage 75hp | 1249 / 128 / 123 | 1104 / 154 / 242 | 1120 / 181 / 199 | 1167 / 175 / 158 | 1220 |
| mage 50hp | 1140 / 257 / 103 | 1028 / 297 / 175 | 943 / 447 / 110 | 1042 / 344 / 111 | 1095 |
| mage 25hp | 1040 / 427 / 31 | 900 / 500 / 98 | 939 / 506 / 55 | 993 / 475 / 29 | 967 |

Three things the columns say. Light ground costs wins without costing
fights: losses barely move (halberd 103→98, archer 365→249) and timeouts
double -- fights that do not connect, mostly the scripted foe's compass step
walking into a tree. Broken ground is the first that costs fights. The 50-hp
mage's losses go 257→447, to melee it beat on open ground: fencer 1→24,
poisoner 5→24, katana 4→19, tankmage 1→27 -- a mage backing away into a tree
is a mage caught. The halberd loses to the alchemist (2→28) and the tamer
(0→16): a longer way round to contact is more potions and more spells
before it. And the policy adapts: dense ground, with a fifth more of it
blocked than broken (rays read 3.18 free tiles of 4 against 3.34), comes
out better than broken on every body.

The traces say the path fields are not doing much: the foe is reachable on
100% of decisions at every grade, and out of sight on 0.2–2.1% of them. UO
trees do not stop a bolt, and nothing on the mainland outside guard zones
and houses is a wall, so "cover" in these fights is a solid thing to walk
round, not a thing to hide behind. The rays are the field that moves -- 59%
of decisions with a blocked ray on light ground, 72% on broken, 81% on
dense -- and the bars say the policy reads them.

**The matrix on any ground** (16,145 duels, the policy on both sides, sites
of every grade):

| | halberd | hammer | axe | sword+shd | fork+shd | archer | mage 75 | mage 50 | mage 25 | **mean** | draws |
|---|---|---|---|---|---|---|---|---|---|---|---|
| **mage 75hp** | 56 | 62 | 60 | 72 | 67 | 22 | 50 | 82 | 99 | **64.9** | 40% |
| **halberd 2H** | 50 | 54 | 62 | 61 | 62 | 66 | 44 | 53 | 38 | **55.1** | 51% |
| **archer** | 34 | 36 | 38 | 40 | 37 | 50 | 78 | 86 | 88 | **54.7** | 52% |
| **hammer 2H** | 46 | 50 | 59 | 59 | 61 | 64 | 38 | 52 | 38 | **52.1** | 53% |
| **axe 2H** | 38 | 41 | 50 | 54 | 54 | 62 | 40 | 52 | 41 | **47.6** | 57% |
| **mage 50hp** | 47 | 48 | 48 | 59 | 59 | 14 | 18 | 50 | 87 | **47.5** | 34% |
| **fork+shd** | 38 | 39 | 46 | 51 | 50 | 63 | 33 | 41 | 34 | **43.1** | 62% |
| **mage 25hp** | 62 | 62 | 59 | 66 | 66 | 12 | 1 | 13 | 50 | **42.6** | 9% |
| **sword+shd** | 39 | 41 | 46 | 50 | 49 | 60 | 28 | 41 | 34 | **42.3** | 65% |

Equilibrium: **halberd 57.3%, 75-hp mage 31.2%, archer 11.2%**. Against the
open-ground matrix under p8: the archer gained 13–19 points on every
two-hander (trees stop the melee reaching it; it is 34–40 against them now,
from 15–25) and lost 10 on the mages; the 75-hp mage became the best body on
the board, up 7.1 to 64.9, beating every melee build 56–72; and mage against
mage stopped drawing -- the 25-hp mage's draw rate went from 21% to 9%, and
it loses to the 75-hp mage 99–1 where on open ground they drew every fight.
On the flat, two GM mages with Greater Heal never finish each other; with
trees between them one of them gets caught.

One flaw in the run, fixed after it: `ArenaPool.Acquire` returned the *first*
free site of the grade in scan order, so each stage in fact fought on the
sixty northernmost sites of its grade per shard (and seven shards share one
world). Real ground, not sprinkled. The pick is now random among the free
sites of the grade, and the `any` stage and matrix were re-run from `t-any`
on sites drawn across the whole mainland; that result follows.

**Anywhere on the mainland** (`t-any2`: 10M more from `t-any`, every trial
on a random usable site of any grade). Bars, wins / losses / timeouts:
halberd 1064 / 102 / 333, archer 839 / 170 / 491, mage 75hp 1203 / 107 / 190,
mage 50hp 1060 / 237 / 200, mage 25hp 1008 / 396 / 96. Against the
first-sites run the wins are lower and the losses are lower too -- the
halberd 87→102 losses but 206→333 timeouts, the archer's losses 241→170,
the 50-hp mage's 302→237, the 25-hp mage's 486→396. Ground drawn from the
whole map connects fewer fights and loses fewer of the ones it connects.
The halberd's lost wins are all timeouts against melee scripts (fencer
17→37, katana 15→31, axe 16→35, macer 14→29): the scripted foe on the far
side of a copse, walking into it.

The matrix on random sites (16,123 duels): mage 75hp **63.0**, archer 56.1,
halberd 55.6, hammer 52.9, mage 50hp 47.8, axe 47.8, fork+shd 43.0, mage 25hp
42.2, sword+shd 41.5. Equilibrium **halberd 66.1%, 75-hp mage 25.1%, archer
8.1%**, exploitability +0.05. The same three bodies as on the first sites,
the same order of means, the halberd's weight up from 57 to 66 because the
mage's edge over it narrowed (56→53) and the archer's over the melee bodies
shrank (34–40 → 40–45 from their side). Mage against mage stays decisive on
terrain (75-hp over 25-hp 98–2, draws 16%).

So, on the balance question across the four grades and two site draws: the
halberd is the safe pick everywhere, the 75-hp mage is the best single body
wherever there are things to walk round, and the archer is the third piece
of the mix on any ground with trees on it. The shields and the two smaller
mages are never in it. On what the bots can do: they reach the foe on every
decision at every grade (path reachable 100%), they detour when the ground
asks (7–10% of decisions), they are boxed in on none, and they fight on
ground drawn from the whole mainland without a build change. What they have
not yet met is a wall: nothing in these sites stops a bolt, because the
scanner keeps out of towns and houses, and the pathed approach has never
had to find a door. That is the next ground.

### Were the scripts just stuck? No -- and what the timeouts actually were

The obvious reading of the terrain bars -- timeouts doubling, losses flat --
was that the scripted foes, whose whole footwork is a compass step, were
walking into trees, and that the policy's gains on terrain were gains on a
crippled opponent. Two things were done about it, in order.

First the scripts were given the pathfinder: `LabBot.StepToward` now takes
the straight step when the target is in sight and the ground allows it and
the next step of a planned path otherwise, the same rule `RlAgent.Approach`
uses, so every scripted tactic walks on the same legs as the policy (lab
copies only; in the patch). Then `t-any2` was re-measured against the
walking scripts on the same ground:

| body | scripts on compass steps | scripts on the path |
|---|---|---|
| halberd | 1064 / 102 / 333 | 1048 / 118 / 334 |
| archer | 839 / 170 / 491 | 841 / 194 / 465 |
| mage 75hp | 1203 / 107 / 190 | 1214 / 101 / 185 |
| mage 50hp | 1060 / 237 / 200 | 1045 / 281 / 174 |
| mage 25hp | 1008 / 396 / 96 | 994 / 421 / 82 |

Nothing moved. The timeouts were not the scripts' legs. The trial logs say
what they were: of the halberd's 190 timeouts against melee scripts on
random sites, 52 had **no swing and no damage from either side in 150 s**,
and the rest were low-contact (12–15 swings, both sides at full health at
the end) where an open-ground timeout is a real stalemate (42 swings, 155
dealt, 224 taken). A melee script that always steps toward its target only
fails to arrive when it cannot. Those are sites, not fights: the scanner
walks the route between the two start points as a *point*, and the live
movement rule refuses steps the point took -- a ledge over the two-Z step
height, a ramp -- exactly the disagreement the pathing notes already record.
So a site can grade usable and never let its two sides meet.

The fix is in the pool rather than the scan, because the scan cannot know
what a live mobile will be refused: a duel that times out with no swing and
no damage from either side is noted "no contact; site condemned" and the
site leaves the pool (`ArenaPool.Condemn`). The pool cleans itself as it is
used. (Bars measured before this carry those no-contact timeouts in their
timeout column; they are site failures, not fight outcomes.) The first cut
of that rule tested `LabSide.Swings` and `LabSide.DamageDealt`, which are
not filled in on the duel path -- the known gap at the end of this document
says so about the second -- and it condemned every timeout there was: 487
of lab1's 521 sites in one evaluation, with the fleet fighting on the 35
left by the end. That evaluation is void. The rule now reads the trial's
own swing tally and the bots' damage-taken counters, the ones the report
writes, and re-measured it agrees with the log to the fight: of the
halberd's 400 timeouts, 28 no-contact, 28 condemned; the archer's 32 of
491; the mages' 8–11. One pass of five bodies condemned 51 of lab1's 521
sites and 74–88 of the 1,196 on the shards that fought most. So the
unreachable site is real and about a tenth of the terrain timeout -- and
the other nine tenths are something else: fights with a few exchanges that
end with both sides at full health.

A trace of the halberd against the three melee scripts it times out on
most (fencer, macer, katana; 286 fights on random sites, 85 at the cap)
says what those are. In the capped fights the foe is in sight on every
decision, the path is reachable on every decision, the median distance is
2.0 tiles in every third of the fight, and at the cap the policy is
*ahead*: its own health 0.89, the foe's 0.57. In the fights that finish the
median distance drops to 1.0 after the first third. So the capped fight is
a halberd playing hit-and-step-back at the edge of reach -- the swing-gap
style protocol 8 taught it, retreat chosen 29% of the time the foe is
beyond two tiles against 20% in the fights that finish -- on ground where
the sidestep is refused often enough that the dance runs past the clock.
Not a stuck pair; a slow win. The clock confirms it: the same halberd on
the same ground with 300 s goes **1163 / 196 / 141** against 939 / 161 /
400 at 150 s, timeouts from 27% to 9%, and against the melee scripts from
38% to 16%.

So the terrain timeout decomposes as: about a tenth unreachable sites (now
condemned as they are met), roughly six tenths fights the policy is winning
too slowly for a 150-second clock, and the rest the standoffs that were
there on open ground too. None of it is the scripts' legs. Every bar in
this section is at 150 s and reads low on terrain for that reason; the
policy-against-policy matrix folds a draw in as a half and is the less
distorted picture.

Second, the training batch. Every run to here trained against the scripts
(`Multi9BothSides` is nine bodies against the fifteen scripted foes, the
policy on either side of the arena, no policy-against-policy at all); only
the matrix was self-play. `gen_mixed.sh` makes a batch that is half of that
and half every ordered pair of the nine bodies with the policy on both
sides, and `t-any3` is 10M from `t-any2` on it, on the same random ground.
Against the walking scripts it gives a little back (halberd 1048→965, archer
841→802, mages within 40), which is what half the samples going elsewhere
looks like. The matrix is where it shows:

| | halberd | hammer | axe | sword+shd | fork+shd | archer | mage 75 | mage 50 | mage 25 | **mean** |
|---|---|---|---|---|---|---|---|---|---|---|
| **mage 75hp** | 62 | 61 | 65 | 73 | 71 | 28 | 50 | 80 | 96 | **66.9** (+3.9) |
| **archer** | 39 | 44 | 44 | 43 | 39 | 50 | 72 | 77 | 78 | **54.6** (−1.5) |
| **mage 50hp** | 55 | 54 | 58 | 68 | 65 | 23 | 20 | 50 | 88 | **53.8** (+6.0) |
| **halberd 2H** | 50 | 54 | 57 | 57 | 61 | 61 | 38 | 45 | 38 | **51.5** (−4.1) |
| **hammer 2H** | 46 | 50 | 53 | 57 | 58 | 56 | 39 | 46 | 29 | **48.0** (−4.9) |
| **mage 25hp** | 62 | 71 | 66 | 73 | 75 | 22 | 4 | 12 | 50 | **48.0** (+5.8) |
| **axe 2H** | 43 | 47 | 50 | 54 | 53 | 55 | 35 | 42 | 34 | **45.4** (−2.4) |
| **fork+shd** | 39 | 42 | 46 | 50 | 50 | 61 | 29 | 35 | 26 | **41.1** (−1.9) |
| **sword+shd** | 43 | 43 | 46 | 50 | 50 | 57 | 27 | 32 | 27 | **40.6** (−0.9) |

Equilibrium **halberd 48.4%, archer 26.3%, 75-hp mage 24.9%** (from 66 /
8 / 25 on the script-only batch). Ten million steps with the policy on both
sides moved every mage up against every melee body -- the 25-hp mage now
beats the hammer 71–29 and the fork 75–25 -- and every melee body down by
the same. That is self-play doing what it does: the mage learned the
policy's halberd, which is a better halberd than the script's, and the
halberd has not yet learned the answer. Whether it does is the next 10M;
whether the picture cycles is the one after. The scripted half of the
batch is there so it cannot drift from the fixed reference entirely.

### Running away, and ending the chase

Is running away still a thing? For the archer, more than ever: against the
melee scripts on random sites it is 394 timeouts of 700, at a mean distance
of 11.6 tiles, 75 damage dealt and 44 taken over 150 s, the archer at full
health at the end. On open ground archer against halberd was 22 / 56 / 22;
on random sites 27 / 18 / 55. The melee body cannot cut corners through
trees and the archer cannot out-shoot the script's potions. The mages kite
too (12–14 tiles) but convert: 76–78% wins and 13–17% chase draws.

In the world that is the right play for the squishy -- see the halberd
close, leave alive. In the lab it is scored as nearly a loss: the draw is
−0.75 for *both* sides (`RlTimeoutPenalty`; win +1, loss −1, damage shaping
±1, no step cost, no speed bonus). The −0.75 is there for a reason found the
hard way -- at zero, disengaging dominates and every fight is a stalemate --
but it is symmetric: the mage that correctly escapes and the halberd that
failed to catch it get the same mark, and a mage 40% to win is told to fight
(−0.2) rather than leave (−0.75).

So two things. First the lab ends the chase instead of waiting for the
clock (`LabTrial.ChaseCheck`, lab copies; in the patch). Not "no damage for
N seconds" -- the archer's kite trickles damage both ways -- but the
geometry of it, over a 30-second window sampled every tick: the gap beyond
melee reach on 80% of samples, one side's footwork mostly `approach` and
the other's mostly `retreat`, and neither side's health down more than 15%
of its maximum net. That ends the duel as a timeout noted "chase: team N
ran". Fights going nowhere end at 30–60 s instead of 150, the log says who
ran, and an unreachable site is condemned in half a minute.

Second, the scoring, as knobs rather than a change: `RlEscapeReward` for
the team that ran and `RlChaseFailReward` for the team that could not catch
it, **both defaulting to the draw penalty**, so a chase is a draw that ended
early until they are set apart. The suggested split is runner −0.25 (alive,
did not win), chaser −0.5 (did not kill, did not die): under it a mage
fights when better than about 38% to win and leaves otherwise, and a melee
body is no longer told a hopeless chase is nearly as bad as dying. The
matrix keeps counting a chase as a half for both.

`t-any4` is 10M from `t-any3` on the mixed batch with detection on and the
rewards unchanged, so the first thing measured is what ending chases does
on its own.

**What it found.** Bars at 150 s, walking scripts, random sites: halberd
1063 / 138 / 298, archer 759 / 159 / 582, mage 75hp 1116 / 97 / 286, mage
50hp 942 / 288 / 270, mage 25hp 768 / 575 / 155. Of the archer's 1500
fights **258 ended as chases, and in 223 of them the archer was the one
who ran** -- at a median of 60 s, with a median of **1 damage dealt**, at
full health, from the katana, fencer, poisoner and axe scripts. Not a kite:
flight. Running away is alive and well in about one archer fight in six,
and every one of those had been a plain timeout until the log could say
who ran. The halberd's 52 chase endings are the mirror image: in 40 the
*script* ran -- the scripted mages and the tamer kiting it, 116 damage
taken and none dealt.

The first cut of the rule also caught what it should not. The 75-hp mage's
103 chase endings had a median of 80 damage dealt, the 50-hp mage's 87 had
74: kites landing real damage on foes who drank it back, so the net-health
test read "nothing changing" and ended fights the mage was winning at 60 s.
That is the mage 75hp's 1163→1116 and part of the archer's 811→759 (54 of
its chase endings had 60+ dealt). The rule now reads gross damage taken
per window, either side hurt by 10% of its maximum in 30 s and the window
is a fight, whatever the distance; and a chase in which nobody was ever
hurt or swung at is the unreachable site, condemned at 30 s instead of the
clock.

The matrix under `t-any4` (self-play round two): mage 75hp 66.2, halberd
54.1, archer 54.3, mage 50hp 52.6, hammer 51.3, axe 47.1, mage 25hp 43.6,
fork 40.4, sword 40.2; equilibrium halberd 50.8%, mage 75hp 31.1%, archer
17.7%. The halberd came back 2.6 points and the 25-hp mage gave back 4.4
of the 5.8 it gained -- the halberd answered, as self-play predicts it
would; whether the two now cycle is the next 10M.

The same checkpoint re-measured under the gross-damage rule:

| body | net-health rule | gross-damage rule | chase endings (policy ran / foe ran) | damage dealt in them, p50 |
|---|---|---|---|---|
| halberd | 1063 / 138 / 298 | 1049 / 136 / 315 | 25 (15 / 10) | 0 |
| archer | 759 / 159 / 582 | **828** / 198 / 474 | 96 (96 / 0) | **0** |
| mage 75hp | 1116 / 97 / 286 | **1162** / 99 / 239 | 36 (35 / 1) | 68 |
| mage 50hp | 942 / 288 / 270 | 960 / 298 / 240 | 34 (34 / 0) | 103 |
| mage 25hp | 768 / 575 / 155 | **901** / 442 / 156 | 16 (16 / 0) | 25 |

The kites the first rule cut are back (mage 75hp +46, archer +69), and
what remains as a chase is flight: the archer's 96 chase endings are all
the archer running and all at zero damage dealt -- one fight in sixteen
against these foes, and now named. (The 25-hp mage's swing of 133 wins
between two evaluations of one checkpoint is the noise floor on random
sites with a body that dies in two hits; its bars want more than 1500
fights.)

One more error, caught by the same evaluation and taken out: the first
gross-damage build also condemned a site whenever a chase ended with
nobody hurt, meaning to catch the unreachable site in thirty seconds. But
an unreachable site never triggers the chase rule -- both sides are
approaching, so nobody "ran" -- and what that condemn actually caught was
a mage backing off for half a minute without a spell landed: 57 sites on
the 25-hp mage's shard in one pass. The unreachable site is condemned at
the clock, where it always was, and nowhere else.

`t-any5` trains 10M from `t-any4` under the split (escape −0.25, chase
fail −0.5), set in the labs' `CombatLab.cfg`.

**Under the split.** Bars (150 s, random sites, walking scripts): halberd
1049→**1136** / 109 / 255, archer 827 / 181 / 492, mage 75hp 1162→**1198**,
mage 50hp 960→**1106** / 240 / 153, mage 25hp 901→882. Who ran, by body:
the archer's flights went **96→157** (from the halberd 28, katana 27,
tankmage 24, macer 22 -- every melee body that beats it), the mages' fell
(35→17, 34→11, 16→10), the halberd's 15→8. So the escape reward was taken
by exactly the body for whom leaving is right and refused by the bodies
that can win: the mages kite and finish, the archer against melee cannot
finish and now leaves at 60 s instead of drawing at 150. That is what the
split was for. It is also the cue asked for: the archer is the class that
runs away, and it runs from every melee body, which says its build, not
its footwork, is what is short against them. The open builds below are
where that gets tested.

Matrix (self-play round three, under the split): mage 75hp **67.6**, archer
53.6, mage 50hp 52.5, mage 25hp **52.0**, halberd 51.7, hammer 50.1, axe
44.3, fork 39.3, sword 38.8; equilibrium archer 26.6%, mage 75hp 23.3%,
halberd the rest. The 25-hp mage's melee cells went 57–69 → 72–80 with its
draw rate at 10%: with the chase costing the chaser −0.5 instead of −0.75
the melee side stops throwing itself at a kiting mage and the small mage
wins the fights it used to draw. The mirror bias on random sites is now
25.2 / 17.9 first-listed wins / losses -- larger than any run before, and
worth watching; the fold makes the means side-neutral but the equilibrium
inherits whatever the west start is worth.

### Protocol 10: the build is the policy's

Every body so far was a build somebody wrote: seven GM skills chosen by
hand, and the balance picture is as much a picture of those choices as of
the classes. The halberd's own template note says "Parry is a dead slot".
And a class that keeps running away may be running because of what it was
given. So, before any build is rewritten by hand, the policy gets to write
one.

An **open** template (`RlVariants`: `open-halberd`, `open-archer`,
`open-mage`, derived from the GM bodies so kit and consumables follow the
parent) fixes the stats, the kit and the two skills that make the class --
Fencing and Tactics for the halberd, Archery and Tactics for the archer,
Magery and Eval for the mage -- and leaves 500 points unspent. Ten new
actions, `train_<skill>` over Tactics, Anatomy, Healing, Parry, Resist,
Magery, Eval, Meditation, Poisoning and Wrestling, each put 25 points into
that skill; they are legal only inside the pre-fight window, only while
there are points, only below GM, and the window is sized to the pool (a
decision per 25 points at half a second each, plus a second) so an open
body always has time to spend everything. One field, `skill_pool_norm`,
says what is left; the skills the points went into are already in the
own-skills block. Ordinary bodies see a pool of zero, no window, and no
legal `train_*`, so nothing changes for them.

The report is `build_report.py` over a trace: for every open-body fight,
the skills at the first decision after the bell -- which is the build --
and the GM sets that come out most often. 133 fields, 45 actions.

**First run** (`t-any-open`, 10M from `t-any5` on the twelve-body mixed
batch, the `train_*` rows seeded at logit 3). The policy spends the whole
pool every fight and it spends it the same way every fight:

| body | fixed | chosen, at GM in 100% of fights | left |
|---|---|---|---|
| open halberd | Fencing, Tactics | Anatomy, Healing, Resist, Magery, Meditation | 0 |
| open archer | Archery, Tactics | Anatomy, Healing, Resist, Magery, Meditation | 0 |
| open mage | Magery, Eval | Anatomy, Healing, Resist, Meditation; Tactics in 48% | 100 in half |

The archer rebuilt itself into exactly its hand-written template. The
halberd rebuilt itself into its template with one change -- Meditation
where the template has Parry, which the template's own note calls a dead
slot. The mage dropped Wrestling and Inscription for Healing and Anatomy
and could not find a use for its last hundred points half the time
(Tactics, Parry, Poisoning and Wrestling are what was left on the menu).
So on this menu the builds were already right, the archer's included:
whatever is short against melee, it is not a skill it could have bought.

And the open halberd and archer then lost 78–22 and 82–18 to their own
parents. The trace says why: they **cast nothing all run** -- 0.0% casts,
mana at 1.00 for the whole fight, against the parent's 4% heals -- because
`LabTemplate.Apply` hands out the spellbook and reagents only to a
template that lists Magery, and the open templates had it struck out to
free the points. A hundred points of Magery and no book. The open mage,
whose Magery is a fixed skill, kept its book and came out at 64.4, level
with its parent's 65.8. Fixed by listing Magery at zero on the open
templates (the book comes, the points do not); `t-any-open2` re-runs from
`t-any-open` with the book in the bag.

**With the book** (`t-any-open2`, 10M more). The halberd and the archer
spend the pool the same way as before, now 117 and 120 fights in 120 --
the archer's hand-written template to the point, the halberd's with
Meditation for Parry -- and now they play as well as their parents against
the scripts: open halberd 1102 to the halberd's 1114, open archer 856 to
the archer's 861. The mage went the other way. Its builds are still
moving (Parry in 51 fights of 120, Poisoning in 60, Healing dropped in 38)
and its bar fell to 723 from its parent's 1058, with 338 losses at a
median of 13 seconds dealing nothing, to the archer, the bowman and the
alchemist. What it gave up for those points is **Wrestling** -- which on a
mage is not an attack skill at all but the defence: the hit chance against
an unarmed target runs on the target's Wrestling, and a mage at zero is
hit by every arrow. Spells do not roll to hit, so the mirror never showed
it; the scripts did. Two of three bodies found their template; the third
found a trap the menu does not name.

**The matrix with the open bodies in it** (12 bodies, 28,597 duels, random
sites): open halberd **56.5**, mage 75hp 61.4 (but see the mix), open mage
58.1, open archer 55.1, archer 54.4, halberd 49.9, hammer 48.0, mage 50hp
46.6, mage 25hp 45.4, axe 44.2, fork 40.8, sword 39.5. Equilibrium: **open
halberd 84.2%, mage 75hp 10.4%, mage 25hp 4.7%**, everything else nil.

That is the one build change the policy made, and it is worth 84% of the
blind-pick mix. The open halberd beats the halberd 53–47, the archer
**67–33** where the halberd gets 62–38, and the 75-hp mage **53–47** where
the halberd loses 38–62. Meditation on a warrior in plate is not the
trance -- the trace shows it entranced 0% of the time, plate forbids it --
it is the passive mana regeneration the skill grants, which is Greater
Heals the template's dead Parry slot never paid for. The template note
said Parry was dead; the policy said what to put there, and the matrix
says the halberd was losing to mages for want of it.

So, on the question the open builds were asked: given seven GM slots and
this menu, the archer's build is right and the halberd's has one wrong
slot. The archer's flight from melee is not a skill it could have bought;
if it is to be rebuilt, the lever is kit or stats, or a skill the menu
does not offer. And the mage wants Wrestling in the class lock, or a
longer run to find out that it does.

### Protocol 11: the whole character

Protocol 10 asked what a class would carry; every body still had a class.
Two more that do -- `open-sword` (longsword and heater in plate, Swords and
Tactics fixed: the one melee body whose Parry is live) and `open-mace` (war
hammer in plate, Macing and Tactics) -- and four that do not. `open-all`
has the 700 skill points and 150 stat points to place, from a 25/25/25
floor in steps of 25 to the hundred cap. `open-dump-str`, `open-dump-dex`
and `open-dump-int` have the skills open and the stats fixed at 100/100/25
with each stat in turn the one left at 25: what does a character build
with no strength, no dexterity, no intelligence -- and, on the fourth body,
with the choice?

The four weapon skills join the menu (`train_fencing`, `train_swords`,
`train_macing`, `train_archery`, legal only for a body whose kit is still
open -- a halberd with a hundred in Swords would just be a halberd short a
hundred points) and three stat actions put 25 into strength, dexterity or
intelligence, legal only while the stat pool has them, which is `open-all`
alone. The kit follows the build at the bell (`RlAgent.Outfit`): the
weapon of the highest weapon skill, the earliest bought on a tie, in the
suit its class fights in, read off that class's GM template so it cannot
drift -- halberd in plate for Fencing, longsword and shield in plate for
Swords, war hammer in plate for Macing, heavy crossbow in studded for
Archery -- and no weapon skill at all is a mage in leather. A suit the body
cannot wear (plate wants sixty strength at this era, studded thirty-five)
steps down whole to the next lighter one rather than going on in pieces,
and a weapon it cannot lift stays in the bag: a 25-strength body that
bought Fencing fights with its fists, which is the lesson. Seven fields:
the four weapon skills and Wrestling (the own-skills block reports
whichever is in hand, and an undressed body has nothing in hand), own
intelligence beside the strength and dexterity it always had, and the
stat pool. 140 fields, 52 actions. The window is sized to the picks: 34
for `open-all`, eighteen seconds. Consumables are the warrior's belt with
a mage's reagent bag, since the body does not know yet which it will be;
at 25 strength that is 118 of 127 stones in leather, which is why the
bell's crossbow comes with 200 bolts and not the template's 500.

Two things had to be done by hand for a body dressed after its first
tick. `LabSide.Rearm` inventories the hands on the first tick and puts
back what a cast or a potion cleared; for a kit-open body that inventory
is empty, so `RlAgent.Rearm` keeps its own. And the agent id now carries
the template (`RlTactic.NextId(side)`), which `trace.py` records, so
`build_report.py` groups builds by the body they were rather than by
guessing from the paperdoll -- which for these bodies is the answer, not
the label.

The run is `t-any-open3`: 10M from `t-any-open2` on the eighteen-body
mixed batch (`gen_open2.sh`: the scripted half plus the six new bodies
against the ladder, self-play across all eighteen), on random sites, the
new action rows seeded at logit 3 as the `train_*` rows were; then the
fourteen bodies against the scripts, a trace of every open body in its
mirror and the whole-character bodies against a script, and the
eighteen-body matrix at twelve repeats. The templates are not changed:
the halberd keeps its Parry until the user says otherwise.

**A flaw found on the way, and fixed here.** The lab runs
`CombatLab.Concurrency=60` trials at once per shard, and every trainer to
here had 60 env slots per shard. That is one slot per trial against the
scripts. A self-play trial is two agents, and `DuelVecEnv` gives an agent
with no free slot nothing -- it is told to hold (`_dispatch`) until a slot
frees, which on a batch that is half self-play is tens of seconds into
its fight, with its opponent farming a statue meanwhile. At steady state
on those batches something like 90–100 agents were up against 60 slots.
So every mixed run from `t-any3` to `t-any-open2` trained with a share of
its self-play against a foe that was holding still, and the self-play
findings in the two sections above -- the mages' rise against melee, the
open builds' matrix -- were learned partly on that. The matrices and
bars themselves were measured with 128 and 60 slots against 120 and 60
agents and are not affected; what is affected is what the policy learned
from. From `t-any-open3` the trainer runs 120 slots a shard (`NUM_ENVS`
in `multi_arm.sh`) with `--n-steps 128`, so the rollout is the 122,880
steps it always was and only the slots changed. The smoke test that found
it did so the honest way: six open-dump-dex fights with zero swings and a
constant distance, in a trace that had no open-dump-dex decisions at all.

**Results** (`t-any-open3`, 10M, 120 slots; 40 minutes of training at
10,300 steps a second, where 60 slots gave 5,600). What each body built,
from the trace (120 mirror fights each, the whole bodies also against a
halberd and a mage script):

| body | stats | bought (at GM in ≥ 93% unless noted) | dressed as |
|---|---|---|---|
| open sword | 100/75/50 | Swords, Tactics, Anatomy, Healing, Resist, Magery, Meditation; **Parry untouched** | sword and shield, plate |
| open mace | 100/75/50 | Macing, Tactics, Anatomy, Healing, Resist, Magery, Meditation | hammer, plate |
| open mage | 75/75/75 | Magery, Eval, Anatomy, Resist, Meditation, **Wrestling**; Healing or Poisoning, half each | leather |
| open all | **chose 100/25/100** (165 of 167) | Anatomy, Resist, Magery, Eval, Meditation, Wrestling; Healing 60% / Poisoning 35% | leather, bare hands |
| dump dex 100/25/100 | fixed | the same: Anatomy, Resist, Magery, Eval, Meditation, Wrestling; Healing or Poisoning | leather, bare hands |
| dump str 25/100/100 | fixed | Anatomy, Resist, Magery, Eval, Meditation, Wrestling (95%); Poisoning half; Healing dropped | leather, bare hands |
| dump int 100/100/25 | fixed | the mage build again -- on 25 mana | leather, bare hands |

Against the scripts: open mage **1176** (723 last run; its parent 1151),
open mace 1072 (halberd 1108), open all 1162, dump dex 1137, dump str
1067, open sword 645, **dump int 131**. The reference bodies: halberd 1108,
archer 804, mage 75hp 1151, mage 25hp 1031, medmage 1097.

The eighteen-body matrix (31,027 duels, 65–96 an ordered cell): dump dex
**67.2**, open all 63.6, mage 75hp 60.6, open mage 60.2, open archer
57.1, archer 56.8, open halberd 54.8, open mace 53.7, mage 50hp 48.8,
dump int 46.6 (90% draws), mage 25hp 46.6, halberd 44.9, open sword 44.1,
hammer 43.5, axe 39.6, fork 37.8, dump str 37.3, sword 36.9. Equilibrium:
**dump dex 52.0%, open mace 35.3%, open archer 10.8%**, open halberd
1.4%, everything else nil. Mirrors: first side 18.3% to 13.4%, 68% draws.

What that says:

- **Given the whole character, the policy builds a 100/25/100 mage with
  Wrestling.** Dexterity is the dump stat: the stat-open body chose it 165
  times in 167, and the fixed body with the same stats and the same build
  tops the matrix and takes half the mix. Strength is hit points at this
  era and Wrestling is the defence a mage has against a weapon; between
  them a hundred-hit-point mage that is hard to hit beats every melee body
  75–87 and holds the archers near even.
- **The open mage found Wrestling.** 0% last run, 100% now, and its bar
  went from 723 to 1176, past its parent. The trap protocol 10 named
  closed with ten million more steps, which answers the question left
  open there: it did not need the lock.
- **Every warrior with the choice drops Parry for Meditation, the one
  with a shield included.** Open sword keeps Swords, Tactics, Anatomy,
  Healing, Resist, Magery, Meditation and leaves Parry at nothing in 120
  fights of 120. Whether that is right is less clear than for the halberd:
  its bar is 645 and its matrix row 44.1, above the template's 36.9 and
  below every other class.
- **Dump int is a failure of the experiment, not a finding.** With 25
  points a pick a weapon skill is a four-decision commitment whose first
  three are punished -- a halberd at 25 Fencing is worse than fists --
  while a stat pick pays at once. The policy never got a weapon skill to
  GM in ten million steps and the 100/100/25 body, the natural warrior
  line, ended a mage on 25 mana: 131 wins of 1500 and 90% draws in the
  matrix. Fixed below.
- **Dump str is a 25-hit-point mage with Wrestling**: 75–82 against the
  melee bodies, 1–12 against every archer and mage.
- The slot fix moved the reference bars both ways (halberd 1114→1108,
  archer 861→804, mage 75hp 1058→1151, mage 25hp 927→1031, medmage
  1142→1097); with the protocol change in the same run the two cannot be
  separated, and they are not claimed to be.
- Open all against the archers (29, 32) reads well below dump dex (48,
  42) with what is the same build in the mirror. The build is chosen with
  the foe in sight, so it may build differently against a bow; the next
  trace puts open all against the archer scripts to see.

**So skills are bought whole.** `train_*` now puts a hundred points in
(`TrainStep = 100`; protocol 12, the same fields and actions, the version
bumped because the action means something else). A skill at 25 is worth
nothing on this shard, and the builds the policy makes are GM sets
anyway; what the small step bought was a window long enough to read, and
it cost the weapon skills their chance. The four weapon-skill rows are
reset to logit 3 and `t-any-open4` runs 10M from `t-any-open3`.

**That was not enough** (`t-any-open4`). The weapon skills are still
untouched in 100% of fights for every whole body. A row reset to logit 3
is up against `train_*` rows the policy has been taking deterministically
for thirty million steps, at logits well above that, so a weapon skill is
sampled once in something like a thousand picks -- and when it is, it
comes without Tactics, which the mage sequence never buys, and loses. The
semantics change also scrambled the learned sequence: the mage line
drifted from Wrestling to **Parry** (82–100% of fights), a skill that does
nothing on a body with no shield, and dump str's bar fell from 1067 to
854 for it. One real thing did show: the build depends on what is in
sight. Against the halberd script `open-all` built **25/25/100** in 30
fights of 30 -- a 25-hit-point mage, 75 stat points left on the table --
where against everything else it built 100/25/100. Matrix: dump dex 68.9,
open all 67.5, mage 75hp 61.1, open mage 59.9, archer 58.1, open archer
57.0, open halberd 56.1; equilibrium **dump dex 49.9%, archer 24.9%, open
halberd 24.0%**.

So the honest reset is all of them: `t-any-open5` runs 10M from
`t-any-open4` with every `train_*` row -- the ten class skills and the
four weapon skills -- reset to logit 3 and no input weights, which is a
uniform prior over the menu at every pick. The class-locked bodies
relearn their sets from that (protocol 10's first run did exactly this
inside 10M) and the whole bodies get every seven-skill set sampled,
warrior lines included. The trace now runs the foe-dependent fights
first, because the previous trace's budget ran out before `open-all`
ever met an archer.

**From a uniform prior** (`t-any-open5`). The class-locked bodies
relearned their exact sets -- halberd, mace, sword and archer 120 of 120,
the open mage back to Wrestling and Healing (115 of 120, Parry gone) --
which says the reset did what it was for. And the whole bodies **still
buy no weapon skill, in any of 700 fights**. That is not argmax hiding a
close call: the trained policy's probability of any weapon skill at the
first pick is **0.000** for all four (`open-all`: Magery 0.45, +25 Int
0.23, Resist 0.16, Meditation 0.07; the dump bodies Magery 0.52–0.59,
Resist 0.22–0.30). The warrior line was sampled at a quarter of first
picks when the run began, and it lost, and it was put down. What the
whole bodies build, three runs running and now with the menu explored:

| body | stats | build |
|---|---|---|
| open all | **100/25/100** (241 of 270); **25/100/100 with a melee foe in sight** (23 of 30) | Anatomy, Resist, Magery, Eval, Meditation, Wrestling; Healing against an unarmed foe |
| dump dex 100/25/100 | fixed | the same, Healing in 150 of 180 |
| dump str 25/100/100 | fixed | the same six, Healing never; a hundred points unspent |
| dump int 100/100/25 | fixed | the same six -- Magery and Meditation on 25 mana |

Against the scripts: dump dex **1251** and open all **1240**, the two
highest bars any body has posted on this ground; open mage 1184 (parent
1167), open halberd 1107 (halberd 1031), dump str 1060, open mace 1043,
open sword 671, dump int **83**. Matrix (31,045 duels): dump dex 72.0,
open all 70.0, mage 75hp 61.8, open mage 60.6, archer 56.4, open archer
56.1, open halberd 55.9, open mace 52.3, mage 50hp 46.8, dump int 46.8
(90% draws), dump str 45.4, mage 25hp 45.3, halberd 43.5, open sword
40.7, hammer 40.3, axe 37.9, fork 34.4, sword 33.9. Equilibrium: **dump
dex 37.3%, open archer 25.1%, open halberd 22.4%, open all 10.2%**, archer
4.7%. Mirrors 13.0% to 19.6% for the first side, 67.5% draws.

What that says, and what it does not:

- **Given the whole character, the policy builds a 100/25/100 mage with
  Wrestling, and it is the best body on the board.** Dexterity is the
  dump stat; strength is hit points and Wrestling is the defence. It
  beats every melee body 80–95 in the matrix and every script better
  than any hand-written template has.
- **No stat line makes it buy a weapon, 100/100/25 included.** But read
  that as a fact about the policy's play, not the game: three quarters
  of a whole body's fights are self-play against other policy bodies,
  every one of which is now a Wrestling mage, and the policy's melee play
  has no answer to that build (halberd 10–17 against the mage bodies,
  open halberd 41–43). Against that pool a 25-mana mage that cannot be
  killed (dump int, 90% draws) scores better than a warrior that loses,
  and the policy chose accordingly -- and against the fixed scripts that
  choice is the worst bar ever posted, 83 of 1500. The warrior line
  would need the melee side of the policy to learn the mage first.
- **The build is chosen with the foe in sight.** With a halberd in view
  `open-all` builds 25/100/100 -- twenty-five hit points and a full
  stamina bar -- 23 times in 30, and 100/25/100 against every ranged and
  unarmed foe. Against archers the stats are the mirror's; the earlier
  matrix gap against them was play, not build, and it closed.
- **Every warrior with the choice drops Parry for Meditation, shield or
  not**, in 120 of 120 for all three, from a uniform prior. The open
  halberd now beats its template 1107 to 1031 on the bars and holds 22%
  of the mix where the halberd holds none. The open sword's build costs
  it against the scripts (671) and it takes nothing in the mix.
- The 25-point pick was the wrong instrument (protocols 10–11); a skill
  bought whole with a uniform reset is the one that produced a clean
  answer, and the answer the class-locked bodies gave under it is the
  same one they gave before, which is the check on the method.

**The open-ground control** (`control_open.sh`: the same `t-any-open5`
checkpoint on the scanner's "open" grade -- nothing blocked in the arena
square, 43–76 such sites a shard -- fourteen bars and the eighteen-body
matrix). What the terrain costs, body by body, W/L/T against the scripts:

| body | random sites | open ground |
|---|---|---|
| halberd | 1031 / 162 / 307 | **1277** / 111 / 112 |
| open halberd | 1107 / 90 / 303 | 1214 / 152 / 134 |
| open mace | 1043 / 121 / 336 | 1248 / 77 / 175 |
| open sword | 671 / 173 / 656 | 773 / 247 / 480 |
| open all | 1240 / 56 / 203 | 1286 / 53 / 161 |
| dump dex | 1251 / 34 / 215 | 1261 / 57 / 182 |
| mage 75hp | 1167 / **76** / 257 | 959 / **393** / 148 |
| mage 25hp | 1043 / 331 / 126 | 981 / 476 / 41 |
| medmage | 1044 / 276 / 178 | 925 / 474 / 99 |
| open mage | 1184 / 71 / 245 | 1083 / 252 / 165 |
| archer | 833 / 162 / 505 | 795 / 341 / 364 |
| open archer | 850 / 184 / 466 | 735 / 408 / 357 |

So the terrain is not a tax on everyone: it is a tax on melee and a
subsidy to the kite. On open ground the halberd's timeouts fall from 307
to 112 and its wins rise by 246, while the 75-hp mage's *losses* go from
76 to 393 -- the scripted melee catches it -- and every mage and archer
bar falls. Half of what the mages have over melee against the scripts is
the ground. Policy against policy it barely moves: open all 69.9 (70.0
on random sites), dump dex 71.3 (72.0), open halberd 57.9 (55.9),
halberd 46.9 (43.5); equilibrium open all 34.8%, dump dex 25.4%, open
halberd 17.1%, archer 13.0%, open archer 9.3%. The Wrestling mage's
dominance in self-play is not a terrain artefact -- it beats the melee
bodies 86–91 on open ground too; the mage's *bar* against the scripts
partly is. Draws 41–63% (45–69 on random sites); the mirror side bias
15.2% to 23.6%. (The dump-int cell of the open bars did not score: all
its fights run to the clock and the evaluator's step budget ran out
before the fifteen hundred did.)

### Protocol 13: what running away is worth is the runner's business

One escape reward for every fight teaches one answer to "should I run".
At −0.25 the archer ran in a tenth of its fights and the mages never
did, and the question of what the number *should* be has no answer,
because the worth of getting away is not a property of the fight. A
guard whose friends are dying behind it, a courier who only has to reach
the next town, a duellist stepping out until the heal lands: same fight,
three answers, and an NPC will carry its own.

So the stakes are drawn per agent per fight and shown to it. Each agent
draws one of `CombatLab.RlEscapeValues` at the start -- the user's three:
**−0.75** (three quarters as bad as dying), **+0.75** (three quarters as
good as winning), **0** (out of the fight, no worse) -- and sees it as
`flee_value` for the whole fight; the foe's is hidden, as a foe's reasons
are. A detected flight pays the runner its own stakes; the chaser's
failed chase stays at −0.5; a draw stays −0.75; the "your friends may
die" runner is thus worth exactly a draw and better only than death,
and the courier is paid for running. 141 fields, the version bumped.
The bridge also writes one line per agent per fight to
`Logs/CombatLab/rl-endings.csv` -- body, team, stakes, ending, health,
seconds -- so flight rates read per body and per stake without a trace
(`flee_report.py`).

Two more changes ride with it, both the user's. **The matrix clock goes
to 300 s** (`TIMEOUT` in `matrix_run.sh`): at 150 s between 45 and 90
percent of policy-against-policy fights were draws, and the equilibrium
was a statement about the clock. And **the lab world goes bare**
(`bare_world.sh`): every shard's decorated save set aside, so the world
is map statics only -- no spawners, no doors, no wandering creatures,
buildings open through their doorways -- which is both the next terrain
step and the end of the scanner's spawner exclusion. The control for the
ground alone is the `t-any-open5` checkpoint's bars on the bare world
under the protocol-12 code, run before anything else changed.

And the first thing that control found is that **seven of the eight
shards were bare already**. Only lab1 was ever provisioned with the
decorated world; the mirrors get code and accounts, not saves, and the
"Saves" they had were their own saves of an empty world. The scanner's
counts had been saying so all along -- 523 sites on lab1 against 1,196
on every other shard -- and nobody read the two numbers side by side.
So every terrain run to here was seven eighths bare world and one eighth
decorated, the spawner and door questions were already mostly moot, and
this change touches one shard in eight. The bars are run per body per
shard in kit order, so of the fourteen only the 25-hp mage's and the open
sword's (lab1, both rounds) can move for the ground. They did, a little
(25-hp mage 1043→1132, open sword 671→643), and the other twelve moved
by what a re-run moves (halberd 1031→1097, mage 75hp 1167→1198, dump dex
1251→1244): the bare world is the ground the policy already knew.

**First run with the stakes** (`t-any-open6`, 10M from `t-any-open5`).
The stakes made no difference to how fights ended. Over every fight the
endings log saw -- 122,106 agent-fights, training included -- the escape
rate was 3.3% at −0.75, 3.4% at 0, 3.4% at +0.75; in the bars against
the scripts 11.7 / 11.5 / 11.5; in the matrix 1.7 / 1.8 / 1.9. The trace
shows the field is being read a little (the open halberd at +0.75
retreats 2.0% of decisions against 0.7% at −0.75 and keeps a tile more
distance; the archer steps more) but not enough to change an ending.
Two reasons, and they compound. The field is new and starts at zero
weight, and the only fights in which it can matter are the three in a
hundred that end in a detected chase -- because the chase detector needs
the *foe* to approach on 80% of its samples, and a policy foe that kites
or holds never gives the runner the ending it was paid for. The courier
cannot run to town unless someone chases it.

The rest of the run: the mage bodies gave ground against the scripts
(dump dex 1251→986, open mage 1184→1010) and the halberd took it
(1031→1117); the matrix on the **300 s clock** came out where the 150 s
one did -- dump dex 35.7%, open archer 22.8%, open halberd 21.9%, open
all 12.4%, archer 6.8% -- with mirrors still 63.6% draws. The longer
clock finishes melee against the draw machine (dump int's mean fell to
41.0, the halberd's rose to 46.3) and does nothing for mage against
mage, which is what most of the draws are. `t-any-open7` is 10M more on
the same settings, to see whether the stakes take with time; if they do
not, the escape has to become something the runner can secure alone --
contact broken, so many tiles for so many seconds -- rather than
something the chaser grants it.

**They did not take** (`t-any-open7`, 20M with the stakes in all): escape
3.8 / 4.0 / 4.0% over 83,198 training fights, 1.2 / 1.3 / 1.4% in the
matrix. The bars came back (dump dex 1272, open all 1252, mage 75hp
1246, open halberd 1165) and the 300 s equilibrium moved to **archer
36.7%, dump dex 30.1%, open halberd 29.3%**, mirrors 66% draws. So the
escape is redefined, in the lab patch's `LabTrial.ChaseCheck`: **contact
broken** -- a window spent almost entirely beyond spell range (twelve
tiles) with nothing landed is an escape whoever chased, the runner told
by its own movement (the side whose steps widened the gap more often
than they closed it, judged against where the foe stood a tick before,
because the policy runs with compass steps as often as with `retreat`
and `LastAction` cannot tell a step away from a step around). Both
widening is both escaping, each at its own stakes ("chase: team 3 ran");
the side that did not run gets the failed chase whether it chased or
held, since a fight it did not keep is a fight it did not win. The old
rule stays for the chase proper. `t-any-open8` is 10M from
`t-any-open7` on it.

**With an escape it can make** (`t-any-open8`). The first response to
the stakes, and it comes from the body that had a flight habit to shape:
in the 300 s matrix the **open archer runs in 16% of its fights at
−0.75, 25% at 0, 30% at +0.75** (about 650 fights a cell); the 75-hp
mage 18 / 23 / 23; the rest flat -- the halberds at 5%, the Wrestling
mages at 5%, and dump int, which now leaves 62–66% of its fights
whatever the stakes, being a body with nothing to stay for. Across all
training fights the rate is still one number (2.4 / 2.5 / 2.6%), because
most of them are against scripts that close, and short. The rule itself
did what it was for: mirrors fell from 66% draws to 56%, the difference
now ending as contact broken, and the folded matrix -- which scores an
escape as the timeout it is -- moved to **open halberd 48.7%, archer
33.9%, open all 13.3%**, dump dex 2.9%; the bars are within noise of
the run before (dump dex 1198, open all 1204, halberd 1149). `t-any-open9`
is 10M more, with the foe's template added to the endings log so flight
can be read against the kind of foe it was flight from.

**Understood** (`t-any-open9`, 30M with the stakes, 20M of it on an
escape the runner can make). Escape rate in the 300 s matrix by the kind
of foe, at stakes of −0.75 / 0 / +0.75, about 220 fights a cell:

| body | vs melee | vs ranged | vs caster |
|---|---|---|---|
| open archer | **41 / 52 / 63** | 6 / 16 / 19 | 10 / 16 / 19 |
| archer | **50 / 58 / 61** | 10 / 16 / 19 | 10 / 13 / 25 |
| sword+shd | 22 / 26 / 33 | 12 / 7 / 14 | 6 / 6 / 10 |
| fork+shd | 15 / 17 / 26 | 8 / 17 / 17 | 6 / 5 / 10 |
| axe 2H | 12 / 13 / 19 | 3 / 5 / 6 | 7 / 7 / 11 |
| halberd 2H | 5 / 8 / 12 | 3 / 8 / 3 | 3 / 6 / 9 |
| open mace | 5 / 8 / 14 | 1 / 3 / 8 | 8 / 8 / 13 |
| medmage | 21 / 21 / 30 | 31 / 35 / 27 | 20 / 23 / 26 |
| mage 75hp | 20 / 21 / 22 | 36 / 30 / 42 | 34 / 41 / 36 |
| open all | 4 / 4 / 5 | 11 / 20 / 17 | 6 / 7 / 8 |
| dump dex | 5 / 4 / 5 | 15 / 12 / 31 | 7 / 12 / 13 |
| dump int | 62 / 75 / 76 | 83 / 85 / 84 | 61 / 67 / 68 |

Where flight is a live choice the rate rises with what it is worth, and
by the most where the choice is most live: the archer against a melee
body runs in 41% of fights when running is three quarters of a death
and 63% when it is three quarters of a win; the melee bodies against
each other double or more from −0.75 to +0.75 (halberd 5→12, axe 12→19,
sword 22→33, open mace 5→14). The bodies that never need to run -- the
Wrestling mages against melee, 4–5% -- do not start, and the body that
has nothing to stay for leaves at any price. Against the scripts the
same: 11.5 / 12.6 / 14.7% over the fourteen bars. So the field is read,
the courier runs and the guard mostly does not, and at −0.75 the archer
still runs from a fight it would lose, which is the "preferred to death"
half. What it cost: the bars of the bodies that now run fell, because an
escape is not a win (dump dex 1272→1105, archer 785→775, open all
1252→1178) while the bodies that stay rose (open halberd 1165→1193, open
mace 1084→1124); and the folded matrix, which scores an escape as a
timeout, now reads **open halberd 56.1%, open archer 24.4%, dump dex
17.1%** -- a table about who stays, which is no longer the whole story.

### Protocol 14: creatures under the policy

The lab's bots were the only bodies the policy could wear. A creature the lab
spawns can now be one too. `AIType.AI_Rl` (one line in `BaseAI.cs`, one case in
`BaseCreature.ChangeAIType`) installs `RlCreatureAI` (`RlCreature.cs`): an AI
that decides nothing on its own timer -- it keeps the creature's passive
machinery, `OnThink` for the special abilities and `OnActionCombat` for a
breath, and turns the stock flight off -- while the bridge binds an `RlAgent`
to the creature on the first pass after the lab pointed it at a bot and ticks
it in the lab's own pass, before the trials on even passes and after them on
odd ones, because whoever acts first in a pass swings first. The agent is the
same `RlAgent`, over a body seam (`RlBody.cs`: a bot on its side, or a creature
and its AI) that hides which it has except for the verbs only a bot owns --
the belt, the trance, the open build -- which the mask refuses for a creature.
The creature moves through `DoMoveImpl` at its own speed with the pursuit
levers on top, and the policy reads that speed as `self_speed_norm` (seconds a
tile over 0.8: a running bot 0.25, a wild creature 0.9), so that when creature
speeds change the policy is already walking on them. A creature's bite fills
`weapon_dmg_norm` on both sides; its hide fills the armour field (a creature
wears nothing and read as naked); a creature's cast answers its cursor on the
next tick unless held, so hold and release work; reagents read full for a
caster creature because `Spell.ConsumeReagents` stops at `Player`, and a
creature's cast never fizzles because `Spell.CheckFizzle` does too -- both the
game's rules. Which creatures is config, `CombatLab.RlCreatures=Cyclops,Lich`
(the same table the lab's `ai Cyclops AI_Rl` fills), and
`RlCreatureSkills=Cyclops:gm-katana` replaces a creature's skill list with a lab
template's before its first decision, for a body that ships with three numbers.
Ids are `n/Cyclops`; the endings log carries creatures by type.

Two things the lab decides that the harness does not. A creature is always the
spawned foe (team two) or a pet: the lab has no creature duel, because a trial
always has a bot on team one, so creature-against-creature waits on
`LabTrial`. And the chase detector runs only in the duel branch, so in a
creature fight nobody can escape: bots and creatures alike take the draw at
the clock, and the stakes are inert there.

Two things the creatures turned out to carry. Every wild creature moves at
0.73 s a tile whatever its dexterity, because `SpeedInfo.GetSpeedsNew` is
computed in the base constructor before the derived one sets Dex, from the
default 25 -- three and a half times slower than a running player, which is
the arithmetic behind "no melee spawn can touch a player who walks away". And
every spawn arrives with a few points of Magery it never scripted (a drake
fifteen, a cyclops five to seven, proportional to Int, source not traced),
which with the no-fizzle rule and the first-circle threshold made every brute
a wizard in the first run: drakes casting greater heal and lightning at
fifteen skill. A creature now casts at fifty Magery or more -- the least any
stock caster carries (the gazer) -- and enters the trance at ten Meditation.

#### The roster, and what the stock AIs make of it

Ten creatures, chosen for similar strength and different tactics: three
melee brutes of rising size (skeletal knight, cyclops, ogre lord), three
casters (lich, daemon, elder gazer), a breath (drake), a bow (ratman archer),
a flying caster-hybrid (gargoyle) and a poisoner (wyvern). Their stock AIs
against the seven scripted GM cells (halberd standfight and hit-and-run,
katana and macer standfight, archer kite, mage-str and medmage nuke), 30 a
cell, random sites, 150 s -- `mob_baseline.sh`, `mob_report.py`:

| creature | win % | loss % | draw % |
|---|---|---|---|
| OgreLord | 94 | 0 | 6 |
| Drake | 16 | 50 | 34 |
| Cyclops | 15 | 55 | 30 |
| ElderGazer | 11 | 50 | 39 |
| Wyvern | 6 | 72 | 21 |
| Lich | 4 | 80 | 17 |
| SkeletalKnight | 1 | 80 | 19 |
| Daemon | 0.5 | 41 | 58 |
| RatmanArcher | 0 | 73 | 27 |
| Gargoyle | 0 | 90 | 10 |

The melee bodies' only wins come from the kiting archer on ground that traps
it (cyclops 73%, drake 77%); against a standing GM warrior none of them wins
more than one fight in thirty. That is the band around a GM body: the ogre
lord above it, the gargoyle and the ratman below, the rest at four to
sixteen percent.

#### t-mob1: one policy, twenty-eight bodies

10M from t-any-open9 on a batch that interleaves the eighteen-body mixed
halves with body-against-creature (the policy on both sides) and scripted
cell-against-creature lines, so half the trials had a creature in them.

**The player line paid.** Bars against the fourteen scripted kits, t-mob1
against t-any-open9: the class bodies within a few dozen (halberd 1120 v
1136, mage-str 1125 v 1122, archer 743 v 775, medmage 1017 v 1058), the open
bodies more (open halberd 1108 v 1193, open mace 977 v 1124, open dump-dex
1012 v 1105, open dump-str 893 v 1085, open all 900 v 1178). Half the batch
was creature lines, so the player line got half its usual experience per 10M,
and the same net now carries fourteen more bodies.

**The creatures split by kind.** The ladder, the policy's creatures against
the same seven scripted cells (32 a cell), beside the stock AIs:

| creature | policy win % | stock win % | policy draw % | damage a fight |
|---|---|---|---|---|
| ElderGazer | 99.6 | 11 | 0 | 148 |
| Lich | 98.7 | 4 | 1 | 140 |
| Daemon | 95.5 | 0.5 | 4 | 147 |
| OgreLord | 54.9 | 94 | 45 | 75 |
| Gargoyle | 11.6 | 0 | 50 | 72 |
| Drake | 0 | 16 | 71 | 44 |
| Cyclops | 0 | 15 | 55 | 13 |
| Wyvern | 0 | 6 | 55 | 18 |
| RatmanArcher | 0 | 0 | 50 | 32 |
| SkeletalKnight | 0 | 1 | 45 | 2 |

The casters are transformed: fourteen spells, a mana pool of three hundred,
no fizzle and no reagents, played by a policy that meditates between casts,
precasts (`hold_cast` and `release` five percent of decisions each) and
heals -- the elder gazer loses one fight in two hundred and twenty-four. The
melee bodies went the other way. Every one of them holds off at ten to
fourteen tiles (the stock AIs close to two to five), does a fraction of the
damage its stock AI does, and takes the draw; the cyclops holds for 62% of
its decisions and approaches for 5%. Against the policy's own bodies (the
body-against-creature matrix, 24 a cell, 300 s) the same shape: elder gazer
80% wins, lich 71, ogre lord 71, daemon 66, the Wrestling mages drawing the
casters by healing through four hundred damage; cyclops 1.6%, drake 0.7, the
rest 0.

For continuity, the eighteen-body matrix at 300 s under this checkpoint:
blind-pick equilibrium open halberd 42 / open all 30 / open archer 25 (from
open halberd 56 / open archer 24 / dump dex 17 at t-any-open9), mirrors 68%
draws.

That is the reward being obeyed. A body that cannot win a fight against a GM
warrior -- and a cyclops cannot -- scores −1 for trying and −0.75 for
standing off, and the policy found the better number. The stock melee AI at
least walks in and dies. A monster that presses at any odds needs the clock
scored as a failure to kill, which is the kill axis of the motive proposal:
with (k, v) weights and the timeout worth −k, a body at (1, 0) has nothing
to gain by standing off and closes.

#### The split

One policy for both sides meant a mob-bashing win and a PvP loss pulled on
the same weights, and the bars show what that cost. From here the bridge
tags each agent with a role, `bot` or `creature`, and a run trains one
role; the other is driven inside the env by a frozen checkpoint
(`--role`, `--frozen role=path`) or is scripted, so it contributes no
gradient. Three models: **P**, PvP, bodies against bodies on the mixed
batch, continued from t-any-open9 untouched; **E**, the creatures against
frozen-P bodies and the scripted cells (`CombatLabEvP.txt`), from t-mob1;
**Q**, PvE, the bodies against frozen-E creatures (`CombatLabPvE.txt`),
from t-any-open9. Cross-tables come from the evaluator holding both
checkpoints and choosing by role. `gen_split.sh`, `split.sh`.

#### E: the creature model

`t-evp2`: the creatures from t-mob1, 10M as the creature role against the
frozen t-any-open9 bodies (grown into the pace field inside the env) and
the seven scripted cells, `CombatLabEvP.txt`. Scored with the batch queued
only once the evaluator was on the bridge, which the first attempt at this
run (t-evp1) taught: a client that loads a frozen partner attaches later
than the eight seconds the scripts allowed, and under the fast clock the
first wave of a ladder fought with every creature held -- the lich read 33%
that way and 96% attached. (The same run found the role being read off a
torn-down bot, which tagged every finished bot a creature: a phantom
episode per fight in the creature learner, and the count test that caught
it, sixty episodes for thirty fights. The role is a constant of the body
now.) Creature win % against the scripted cells (32 a cell) and against the
frozen PvP bodies (24 a cell, 300 s), t-mob1 in brackets:

| creature | v scripted cells | v frozen bodies |
|---|---|---|
| ElderGazer | 98.2 (99.6) | 88.2 (79.9) |
| Daemon | 98.2 (95.5) | 75.0 (66.4) |
| Lich | 97.8 (98.7) | 80.1 (71.3) |
| OgreLord | 89.3 (54.9) | 90.7 (71.1) |
| Gargoyle | 31.7 (11.6) | 7.4 (7.4) |
| Cyclops | 0.4 (0) | 0 (1.6) |
| Drake, Wyvern, SkeletalKnight, RatmanArcher | 0 | 0 |

Training one side alone moved the ogre lord from a draw machine to a body
that closes and wins nine fights in ten, and doubled the gargoyle; the
casters were already at the ceiling against scripts and gained ten points
against the policy's own bodies. The melee bodies are where they were:
they cannot win a fight against a GM body, and draw it (50-74% against the
scripted cells) rather than lose it.

#### Q: the player-versus-creature model

`t-pve1`: the eighteen bodies from t-any-open9, 10M as the bot role against
the frozen t-evp2 creatures, `CombatLabPvE.txt`. Body win % against each
creature (24 a cell, 300 s), with the frozen t-any-open9 bodies against the
same creatures in brackets -- what ten million steps of PvE bought:

| creature | Q wins | P wins |
|---|---|---|
| SkeletalKnight | 88 (72) | |
| RatmanArcher | 80 (54) | |
| Cyclops | 79 (53) | |
| Wyvern | 69 (55) | |
| Drake | 68 (48) | |
| Gargoyle | 64 (46) | |
| Lich | 18 (4) | mage-str 50, medmage 50, open all 75, dump dex 83; melee bodies 0 |
| Daemon | 7 (3) | |
| OgreLord | 5 (1) | |
| ElderGazer | 4 (1) | |

Fifteen to twenty-five points against every melee creature, mostly draws
converted to kills; against the lich the mage line found the answer (the
Wrestling mages win three fights in four) while the warriors found none;
and the ogre lord, the daemon and the elder gazer remain what E made them,
bodies a GM character does not beat one on one.

What it cost the same bodies in PvP -- the fourteen bars against the scripted
kits, Q against P: mage 1033 v 1104, mage-str 997 v 1122, medmage 928 v
1058, halberd 1056 v 1136, archer 753 v 775, open halberd 999 v 1193, open
archer 717 v 763, open mage-str 1029 v 1078, open sword 579 v 687, open mace
956 v 1124, open all 1139 v 1178, open dump-str 1007 v 1085, open dump-dex
1174 v 1105, open dump-int 39 v 57. Ten million steps of nothing but
creatures moves a PvP body by twenty to a hundred and seventy wins in
fifteen hundred, which is the whole case for three models: P stays what it
was, Q is what a body does in a dungeon, and E is what the dungeon does
back.


### Protocol 15: the slider, the intent, the repertoire and the reflect

Four things asked for at once, and one wire change to carry them. A
difficulty slider akin to Stockfish's, so a persona can be played worse
than the policy's best by a number; the policy signalling what it means
(kill, hold, flee, chase) so a higher layer can bark on it; the assumption
that any body that can cast Magic Reflection walks into a fight with it up;
and every body seeing the whole of its own sheet, skills and status,
whether or not it may change any of it -- a player may one day hand the
policy the reins. With the rider that none of the random parts train: what
trains is the masks, observable.

#### The slider is the client's, and never trains

Stockfish's skill level does not pick the n-th move by rank. Below full
strength it searches the top few, adds noise to each score in proportion
to (20 - level) and the score's gap to the best, and takes the argmax of
the perturbed scores, so a move a pawn worse is chosen far less often than
one a centipawn worse. The rank version ignores the gap, and here that is
the difference between stepping north instead of northeast and stepping
north instead of releasing the held flamestrike -- both rank two. So
`uoduel/skill.py` does the same with the policy's own logits, which are its
score gaps: the top n legal actions, sampled at a temperature that rises as
the level falls (argmax at ten, near-uniform over four at zero), and the
choice committed to for k decisions. The commitment is the lever that
matters: a decision is half a second, and a wrong one corrected at the next
tick reads as a twitch; held for a second or two it becomes the bandage a
beat late and the release after the foe stepped out, which is what a weaker
player looks like -- slower and less accurate, not jittery.

| level | top n | temperature | commit |
|---|---|---|---|
| 10 | the trained distribution, sampled | 1 | 1 |
| 9, 8 | 2 | 0.5, 1.0 | 1 |
| 7 | 3 | 1.5 | 2 |
| 6, 5, 4 | 4 | 2.0, 3.0, 4.0 | 2, 3, 3 |
| 3, 2 | 4 | 6.0, uniform | 4 |
| 1, 0 | 6, 8 | uniform | 5, 6 |

(The table as re-spaced after the two ladders below; the first one had
its measured points at eight, six and four all playing within noise of the
top.) The level comes per agent from the shard (`RlAgent.Skill`, `"skill"`
on the step; `CombatLab.RlSkill` is the default, a persona sets its own),
or for every agent from `evaluate.py --skill L`; `--skill argmax`, the
default, is the bars' convention and `--skill shard` is what a body in
the world gets. Training never sees it.

#### The intent is read off the head, not trained

Every tick the policy computes a distribution over fifty-three verbs and
an estimate of how the fight ends, and until now the client kept the
argmax and threw the rest away. `uoduel/intent.py` groups the mass by what
a verb does to the range -- close (approach, the steps toward the foe),
open (retreat, the steps away), lateral, offence (attack, the harmful
casts, a harmful release), recover (bandage, the belt, the self-casts, the
trance, the reflect), hold -- and reads it beside the value estimate:
`prep` in the window, `recover` when mending dominates, `finish` when
pressing with the foe under thirty percent, `last_stand` when pressing at
under thirty itself and expecting to lose, `chase` when closing on a foe
that is opening the range, `press` otherwise, `flee` when opening the range
and expecting worse than a draw, `kite` when opening it and expecting at
least one, `hold`. It leads the action by a tick instead of trailing it by
ten, and it is honest because nothing is optimised through it. It goes
back with every action (`"intents"` and `"values"` beside `"actions"`) and
the shard raises `RlAgent.IntentChanged(agent, was, now)` on every change,
which is the hook a bark layer takes: three to six transitions a fight,
seconds apart. It is read off the unperturbed distribution, so a body
played at level three still says what it wants when its hands are clumsy.
Nothing of it reaches the foe's observation: a free channel between two
learners becomes a bluffing channel, and a human already reads warmode, a
run and a cast animation.

#### The repertoire is dealt, observed, and trained

`RlRepertoire.cs`: eight verb groups -- strafe, precast (the held cursor),
potions, the purple potion, bandages, the trance, the three control spells
(poison, curse, paralyze), magic reflection -- as a mask on the agent. The
shard refuses a verb whose group is off, and the eight flags are in the
observation, because a mask alone is invisible to the value function: a
body that cannot precast has to plan a different fight, not just sample a
different action. What deals it is the client: `train_ppo.py
--repertoire-drop 0.25` puts the chance in the handshake and the shard
draws a repertoire per agent per fight while that client is attached (a
full set three fights in a hundred; one flag off in four), an evaluator
attaching afterwards gets everything, `evaluate.py --repertoire a,b,c`
fixes a set. This is the character half of the slider: a farmer with a
club does not precast, a hedge mage cannot heal, and each loses its own
way. A persona sets the mask on its agent.

#### The reflect at the bell

A T2A duellist did not walk into a fight without Magic Reflection up, so
`RlAgent.Prebuff` puts it on every bot that can cast it -- fifth circle,
Magery 51 -- at the first tick of every fight, both sides, the scripted foe
included, at the spell's own strength (eight circles below two hundred
combined Magery and Inscription, fifteen at the cap, the spell's own
integer division) and in the one defensive slot this era allows. The prep
time is assumed, not simulated: no mana, no cursor, no window. It goes
down the way it always did -- a circle or so a spell until it is spent --
and `cast_magic_reflect` (action 52, fourteen mana, legal when none stands
and the slot is free) puts it back; the policy sees `self_reflect_norm`.
Creatures keep their own AI's habits (the meer captain aside, none puts it
up) and may cast it if their Magery allows. The consequence for a mage is
that its opener, the energy bolt held from eighteen tiles, now comes back
at it, and a cheap spell to pop the reflect is the first thing to learn.

#### The rest of the sheet

`self_reflect_norm`, `self_poison_norm` (by level), `self_weight_norm`
(load over what it can carry -- a 25-strength body in plate does not run),
`skill_inscribe` and `skill_alchemy`, beside the fifteen skill fields that
were already there for every body. 155 fields, 53 actions.

#### What the last round's traces said, before any of this

The dominant open body under t-any-open9 is a Wrestling mage with a
hundred strength: `open-all` buys, at the bell and in this order, Magery,
Int x3, Str x3, Resist, Anatomy, Meditation, EvalInt, and Wrestling in
seventy percent of fights; `open-dump-dex` is the same build with the stats
given. It casts 20.5 spells a fight -- flamestrike 7.2, greater heal 6.7,
heal 2.8, energy bolt 1.8, paralyze 0.9, magic arrow 0.6 -- holds a cursor
5.4 times, from a mean of 13.5 tiles, and against casters wins 67, loses 7
and draws 40 of 120; against melee it wins none, loses one and draws 105:
the mage cannot kill a GM warrior and the warrior cannot reach it. A
55-decision win is the T2A combo verbatim: paralyze at ten tiles,
meditate, flamestrike held and released at eight (the foe 1.00 to 0.20),
magic arrow, paralyze, flamestrike held and released at five. The top bar,
`open-halberd`, is the halberd with a spellbook: always Anatomy, Resist,
Healing and Magery, then Meditation or Parry, and 8.3 casts a fight --
poison 2.8 the moment it closes, greater heal 2.5 at thirty to sixty
percent, cure 1.4, heal 1.2, never a held cursor; every warrior body buys
Magery for the same three spells. And the idle verb: at twenty tiles with
nothing to do the policy drinks a cure potion, or in the window casts
greater heal at full health, forty times in a row -- legal no-ops on a
timer, used as a hold.

#### t-rep1: the first run, and what it found

Ten million steps from t-any-open9 on the mixed-18 batch, repertoires
dealt at 0.25, the reflect at the bell, 9.5k agent-steps a second across
the fleet. The fourteen bars (wins of 1500) against t-any-open9, which
scored under protocol 14's rules, and t-any-open9 itself grown onto
protocol 15 and scored under the new rules with no training (three bars):

| body | t-rep1 | open9 (p14) | open9 on p15 |
|---|---|---|---|
| mage | 1109 | 1104 | |
| mage-str | 1185 | 1122 | 1167 |
| medmage | 1068 | 1058 | |
| halberd | 1096 | 1136 | 1160 |
| archer | 776 | 775 | 769 |
| open halberd | 1151 | 1193 | |
| open archer | 783 | 763 | |
| open mage-str | 1178 | 1078 | |
| open sword | 699 | 687 | |
| open mace | 1070 | 1124 | |
| open all | 1059 | 1178 | |
| open dump-str | 1100 | 1085 | |
| open dump-dex | 1042 | 1105 | |
| open dump-int | 77 | 57 | |

The reflect alone is worth 45 to the old model's mage-str and 24 to its
halberd: the scripted casters lose their opening spell to the bounce and
never learn to pop it. Against the same rules the trained model's mage-str
gained 18, its archer 7, and its halberd lost 64 -- one seed, and the
halberd's argmax bar is the fragile one (below). The open bodies fell,
open-all by 119, and that was a bug: an open body buys its Magery in the
window, after the bell's reflect was put up, so every open body in this
run fought reflecting foes with no reflect of its own. Fixed (the window's
close reflects the body it dressed); t-rep2 is the re-run.

**The ladder**, the three bars at each level, and the same bars sampled
from the trained distribution:

| level | halberd | mage-str | archer |
|---|---|---|---|
| sampled | 1244 | 1173 | 751 |
| 10 (argmax) | 1096 | 1185 | 776 |
| 8 | 1203 | 1187 | 756 |
| 6 | 1164 | 1129 | 773 |
| 4 | 1132 | 1070 | 744 |
| 2 | 868 | 924 | 669 |
| 0 | 315 | 694 | 301 |

The slider's bottom half works as designed: level two costs a fifth to a
quarter of the bar, level zero half to three quarters, and the archer,
whose fight is footwork, is the hardest to spoil. The top half found
something older than the slider. The halberd scores 1096 on the argmax
and 1244 sampled from the distribution it was trained under, and levels
eight, six and four -- the argmax plus a little noise -- all beat the
argmax too. PPO trains a stochastic policy; the argmax of it is a
different player, and for a melee body a worse one, which walks into the
same stand-off every time and stays there (sixty draws in 120 in the
open9 trace). Every bar in this file was measured on the argmax, so every
melee bar has been under-reported by about a hundred and fifty wins, and
the mage bars, where the two agree within noise, have not. The bars keep
the argmax for comparability; level ten is now the trained distribution,
and a body played in the world is played at a level.

**One group off**, the same bars with a verb group masked and the flag
down (full repertoire in brackets):

| body | group off | wins |
|---|---|---|
| mage-str (1185) | meditate | 521 |
| | precast | 940 |
| | control (poison, curse, paralyze) | 1000 |
| | reflect (the recast) | 1195 |
| halberd (1096) | potions | 860 |
| | bandage | 1159 |
| archer (776) | potions | 646 |
| | strafe | 771 |

The trance is the mage's engine: 664 wins. The held cursor 245, the
control spells 185; the recast of reflect nothing, because the policy
never chose it in 221k traced decisions -- a new action at logit zero that
is never useful while the reflect stands and was not found once it fell.
The belt is worth 236 to the halberd and 130 to the archer; bandages
nothing to a halberd that heals by spell (greater heal 4.9 and heal 3.7 a
fight), and strafing nothing to an archer. A persona's repertoire is now a
measured handicap, not a guess.

**The intent readout**, on a 221k-decision trace of the training batch:
press 44%, kite 20%, hold 16%, recover 9%, prep 7%, flee 3%, finish 1%,
last stand 0.1%. Checked against the endings: a fight whose last twenty
decisions read `finish` was won 52 times and lost once; one that read
`flee` was lost 28 times and won once; `recover` at the end is a loss or a
draw (43 and 36 to 3 wins). A body that read `flee` at any point lost 40%
and drew 43% of its fights, against 42% won for one that never did. The
value head knows a win from the first ten decisions (+0.84 against +0.09
for a loss) -- the kit pairing decides that much -- and a draw from a
loss only by the end (-0.49 against -0.67). The raw label flips thirty to
forty-six times a fight; `RlAgent.IntentChanged` fires only when a new
reading holds four decisions, which is six or seven barks a fight, seconds
apart, the shape a bark layer wants.

#### t-rep2: the re-run, and what two runs agree on

The same recipe with the window's close reflecting the body it dressed
(every body, open ones included, now reads its reflect at its first live
decision: 40 of 40 in the trace). The fourteen bars beside t-rep1's, and
open9 under the new rules on the three:

| body | t-rep2 | t-rep1 | open9 on p15 |
|---|---|---|---|
| mage | 1026 | 1109 | |
| mage-str | 1180 | 1185 | 1179 |
| medmage | 1069 | 1068 | |
| halberd | 1142 | 1096 | 1179 |
| archer | 708 | 776 | 787 |
| open halberd | 1124 | 1151 | |
| open archer | 687 | 783 | |
| open mage-str | 1168 | 1178 | |
| open sword | 592 | 699 | |
| open mace | 1057 | 1070 | |
| open all | 1158 | 1059 | |
| open dump-str | 937 | 1100 | |
| open dump-dex | 1117 | 1042 | |
| open dump-int | 64 | 77 | |

The open bodies the bug hurt most came back (open-all +99, dump-dex +75).
The rest of the table moves by up to a hundred and sixty either way
between two runs of the same recipe, which is what two seeds of a
ten-million-step run do here, while the same model re-scored moves by
twenty (open9 on the new rules: 1167 / 1160 / 769 in the first chain,
1179 / 1179 / 787 in the second). A single run's bar resolves a change of
two hundred, not of fifty. What the two runs agree on: against the
untrained open9 under the same rules the mage-str is level (1185 and 1180
against 1167 and 1179), the halberd is down (1096 and 1142 against 1160
and 1179) and the archer is level or down. Ten million steps with a
quarter of the fights handicapped bought the full-repertoire bodies
nothing and cost the halberd something -- the price of learning eight
bodies' worth of missing verbs. A lower drop, or one group off at a time,
is the next run's question.

The ladder again (t-rep1 in brackets):

| level | halberd | mage-str | archer |
|---|---|---|---|
| sampled | 1214 (1244) | 1158 (1173) | 692 (751) |
| argmax | 1142 (1096) | 1180 (1185) | 708 (776) |
| 8 | 1202 (1203) | 1195 (1187) | 717 (756) |
| 6 | 1164 (1164) | 1125 (1129) | 719 (773) |
| 4 | 1138 (1132) | 1108 (1070) | 686 (744) |
| 2 | 838 (868) | 925 (924) | 567 (669) |
| 0 | 232 (315) | 676 (694) | 233 (301) |

Both runs say the same thing: the sampled distribution beats the argmax
for the halberd (by 72 and by 148), eight is the top for everyone, six and
four cost the mage fifty to seventy and the others nothing, two costs a
fifth to a third, zero half to four fifths. The first table's top half was
one level wearing three names, so it was re-spaced (the table at the head
of this section): the measured points at eight, six, four and two, a level
between each, and one and zero widening the draw past four verbs and
holding it longer -- unmeasured, meant to be near-random.

One group off, t-rep2 (t-rep1): mage-str without the trance 559 (521),
without the held cursor 970 (940), without the control spells 1039 (1000),
without the reflect recast 1191 (1195); halberd without the belt 878 (860),
without bandages 1140 (1159); archer without the belt 607 (646), without
strafing 720 (771). Agreement to within the evaluation noise in every cell:
the handicaps are real numbers, and the two verbs the policy never uses
(bandages on a halberd that heals by spell, the reflect recast) cost
nothing to take away.

The intent readout, the same shape: a fight ending on `finish` was won
43 to 2, one ending on `flee` lost 21 to 1, a body that ever read `flee`
won 4% of its fights against 41%, and the value head reads +0.88 over the
first ten decisions of a fight it will win against +0.26 for one it will
lose.

And what the reflect did to the mage's spell list, open-all under t-rep2
against open9: flamestrike 6.0 a fight (7.2), paralyze 4.2 (0.9), heal 2.6
(2.8), magic arrow 1.3 (0.6), energy bolt 1.3 (1.8), greater heal 1.1
(6.7), mind blast 1.0 (0.2). The magic arrow doubled, which is the pop;
greater heal fell by five and a half and paralyze rose by three and a
third, which is a mage that spends the mana it used to spend on healing on
holding the foe still instead, now that the foe's first spell at it is
its own coming back.


#### Random player bodies: t-rnd-7gm and t-rnd-700

The eighteen bodies are the builds somebody chose. A player is whatever
they chose, and a policy meant to drive a player's body on autopilot, or
to fight a hundred of them, has to have met the distribution. So
`RlBuilds.cs` rolls one at the bell for a body of template `random-7gm` or
`random-700`: an archetype (dexxer 40%, mage 30%, archer 15%, tank mage
15%), the skills that kind of character cannot do without (a dexxer's
weapon skill, Tactics, Anatomy, Healing and Resist; a mage's Magery,
Eval, Meditation, Resist and Wrestling; a tank mage's weapon, Tactics,
Magery and Resist), the rest drawn from what that kind actually takes
(Parry, Magery, Poisoning, Alchemy for a dexxer; Inscription, Healing,
Anatomy, Tactics for a mage), stats to match in fives (a dexxer 85-100
strength and 80-100 dexterity, a mage 90-100 intelligence and 40-100
strength, 225 in all, none over a hundred), a weapon of the weapon skill
from everything a T2A smith, carpenter or fletcher makes (one-handed if
the body bought Parry), a suit the strength carries (plate, chain, ring or
studded for a warrior with the strength for it, leather for a mage,
stepping down when a piece will not go on), a belt (bandages by whether it
has Healing, potions, a purple or ten for a third of them), reagents for a
caster and no book for anyone else. `random-7gm` is seven skills at GM;
`random-700` is the archetype's core at ninety or a hundred and seven
hundred points spread in tens over seven to nine skills, none under
thirty. Nothing a player could not be, and nothing the policy cannot see:
every skill the dice can deal is in the observation, and so is the kit.

The mechanism is the open build's: the template arrives with its pool
unspent and the dice spend it where the policy would have, before the
window, so the policy meets a body it did not choose. The roll goes on the
agent's id and the endings (`random-7gm:dexxer-swords`), and
`Logs/CombatLab/rl-builds.csv` has the rest of it. One thing the bell
taught in passing: it used to ring on the first observation, so a fight
with no client on the bridge rang it at the end, on a body about to be
deleted; it rings on the first tick now.

Two runs from t-rep2 on a batch that is two thirds the mixed-18 block and
one third the random body -- against the fifteen scripted kits, itself and
the eighteen -- with the fourteen bars after each as the regression check,
the random body's own bar against the fifteen scripted foes, and the
endings read by build.

**The bars did not regress.** The fourteen after each run, t-rep2 first:

| body | t-rep2 | t-rnd-7gm | t-rnd-700 |
|---|---|---|---|
| mage | 1026 | 1034 | 1045 |
| mage-str | 1180 | 1178 | 1137 |
| medmage | 1069 | 1097 | 1074 |
| halberd | 1142 | 1140 | 1108 |
| archer | 708 | 696 | 645 |
| open halberd | 1124 | 1118 | 1141 |
| open archer | 687 | 687 | 638 |
| open mage-str | 1168 | 1189 | 1185 |
| open sword | 592 | 642 | 635 |
| open mace | 1057 | 1079 | 1087 |
| open all | 1158 | 1270 | 1274 |
| open dump-str | 937 | 1061 | 1043 |
| open dump-dex | 1117 | 1261 | 1275 |
| open dump-int | 64 | 70 | 46 |
| random 7gm | | 695 | 663 |
| random 700 | | | 625 |

After the first run every fixed body is within thirty of t-rep2 and the
open bodies are up by a hundred to a hundred and forty -- open-all 1270
and dump-dex 1261, the best open bars there have been; a policy that has
met the distribution of bodies plays the body it builds for itself better
too. After the second the mage-str is down 43 and the archers 50 to 60,
which is inside two seeds' spread for the mage and not clearly for the
archer: its bar has gone 776, 708, 696, 645 across four continuations
while the untrained open9 reads 770 to 787 under the same rules, and that
is the one line to watch. The archer's fight is footwork, and a third of
the new bodies are mages.

**The random body against the fifteen scripted kits** (win, loss, draw,
escape, in percent; t-rnd-700 scoring both kinds):

| build | n | win | loss | draw | escape |
|---|---|---|---|---|---|
| 7gm mage | 453 | 78 | 8 | 8 | 6 |
| 700 mage | 453 | 75 | 11 | 8 | 6 |
| 7gm tank mage | 227 | 31 | 12 | 29 | 28 |
| 700 tank mage | 226 | 35 | 16 | 25 | 25 |
| 7gm dexxer | 596 | 31 | 25 | 14 | 30 |
| 700 dexxer | 595 | 26 | 20 | 19 | 36 |
| 7gm archer | 225 | 25 | 27 | 5 | 43 |
| 700 archer | 226 | 25 | 27 | 12 | 36 |

By foe, the two kinds together: a random mage beats every melee kit 76 to
92 percent and every caster (the mage 100, the medmage 87, the mage-str
67) and loses to the two archers, who kite it (27 and 10); a random
warrior, archer or tank mage beats the casters (60 to 93), the alchemist,
the tamer and the turtle, and loses to the GM melee scripts nearly
outright (0 to 10 percent) -- a seven-skill dexxer with a random weapon
in ring mail against a scripted halberd in plate with Magery for its
poison and its greater heal. The weapons say the same: war fork, halberd
and spear 32 to 46 percent, the axes 30 to 54, the swords 16 to 34, the
pitchfork 6. The weighted builds (8.2 skills, 3.6 of them at GM) play
within a few points of the seven-GM ones in every archetype, so the policy
reads a ninety and a fifty as what they are. And the mage, from the trace:
16 casts a fight, flamestrike 6.7, paralyze 2.4, harm 2.2 -- harm, the
second circle, is what it found to pop the reflect with -- 309 wins in 426.

The weakness of the random warriors is not a modelling gap so much as a
fact about the builds: a dexxer who drew no Magery has no poison and no
greater heal, and against a GM script with both, in plate, that is the
fight. Which is what a random player body is: not the eighteen, and not
their equal.

**What the training bought, priced.** t-rep2, which never met a random
body, scores 659 on the seven-GM bar and 599 on the weighted one;
t-rnd-7gm scores 695 and, on the weighted bar it never trained on, 611;
t-rnd-700 663 and 625. Twenty million steps with a third of the fights
random bought the random bodies 26 to 36 wins in 1500 -- one and a half
to two evaluations' noise -- and the open bodies a hundred and forty. The
policy could already play a body it had never been dealt, because the
open builds had taught it to read the sheet; what the random bodies
taught it was to build a better one. The trace shows the same thing from
the other side: t-rep2's mage and t-rnd-700's random mage cast the same
fight, flamestrike, paralyze and a cheap spell for the reflect.

### Protocol 16: parties, and what they say to each other

Group fights, up to eight a side, asked for with one constraint: the bodies
may talk to each other through barks spoken in the world, and through
nothing else. No invisible conspiracy, no shared plan a player standing
beside them could not hear. Three shapes of party layer were on the table
-- a script above the bodies, a second policy over the first, or the duel
policy itself given more to see and more to say -- and this is the third.
There is no party layer. Each body is the same policy it was in a duel,
with the field beyond its one foe in its observation and eight more verbs,
and whatever co-ordination comes of that is learned between bodies, in the
world. The scripted party it is measured against is the lab's own: each
body on its template's tactic, all of them on the trial's focus-fire pick
(the enemy with the least of its bar left), which is what a co-ordinated
scripted gang has always been in this rig.

#### What a body sees of its side

Sixty-nine fields (224 in all; `Custom/Combat/RlParty.cs`). Six counts:
living allies, living enemies, enemies whose combatant is this body,
allies fighting this body's foe, whether the foe is fighting this body and
whether it is fighting an ally. The three nearest allies, each as
presence, offset, health, whether an enemy is on it and whether it casts
-- a friend's sheet is the party's to know. The three nearest enemies
other than the foe, each as presence, offset, health, whether it is on
this body and whether it is casting -- what the screen shows, nothing
hidden. And the three newest things said within earshot. In a duel every
slot is empty and the counts read what a duel always was, so a checkpoint
grown into this protocol plays the duel it did.

#### What it can say, and what it can do about a target

Four target verbs: the nearest enemy, the one with the least of its bar
left, the one an ally's focus bark named, the nearest enemy that is
fighting this body. Each is legal only when it would change the target, so
a duel never sees one. The target is the body's own once chosen and sticks
until it falls; it starts on the trial's focus-fire pick and returns to it
after a kill. (The trial re-reads the weakest enemy every tick, which with
two bars a point apart flaps between them; a sticky target is what the
shaping, the foe history and the motion fields need to mean anything.)

Four barks: "On <target>!", "Help!", "Fall back!", "Push!". A bark is
`Mobile.Say` -- it appears over the body's head -- and is delivered to
every agent within speech range in the same trial, friend or foe: an
enemy's "On the mage!" is worth hearing too, and the policy sees who
spoke. Each carries the kind, the speaker's side and position, its age,
and for a focus bark whether what it named is already this body's foe.
The kinds are grounded rather than free symbols: a focus bark names the
speaker's real target, and `target_called` picks it up. A free channel
between two learners becomes a private code nobody else can read; a
grounded one stays a language. Legal with an ally alive and three seconds
since the last.

The intent readout (protocol 15) is spoken too -- "I'm out!", "To me!",
"Finish it!" -- for whoever is watching, but is not heard by the party
unless `RlIntentBarksHeard` says so, and it does not by default: the
trainer sends no intents, so a channel fed by them would be silent in
training and busy in play.

#### The reward in a fight that goes on after the first kill

A duel ended with its first death, and everything in the reward assumed
it. Now: the shaping follows the target, resets to nothing on a switch
between two standing foes, and credits what a foe still had when it fell
between two decisions; the win is booked only when nothing hostile stands,
or by the trial's verdict for a survivor whose last enemy fell to somebody
else; a body that dies while its trial goes on has its loss reported that
pass (`RlBridge.ReapFallen`) rather than when the trial ends -- LabSide
never ticks a dead bot's tactic again, so before this the learner's slot
sat on a stale observation for the rest of the fight. And an empty slot in
the trainer's table is parked -- zeros, hold the only legal verb -- instead
of repeating its last agent's terminal observation with reward zero: one
legal verb gives no policy gradient and no entropy, so a table wide enough
for sixteen-body trials costs only compute when it is mostly empty. (It
also means `--steps` counts parked slots; the party runs use twenty
million for what was ten.)

#### The gatherers

Bodies for the first question, four working characters against one
duellist: four hundred points under the creation rules, half in a trade,
a weapon that is a tool or nearly one, leather, twenty bandages and a
potion or two. A woodsman with an axe (Swords 60), a miner with a hammer
pick (Macing 60), a fisher with a spear and a farmer with a pitchfork
(Fencing 60), and a herbalist who casts a little (Magery 60, fourth
circle) -- `gatherer-*` in `RlParty.cs`. None of them wins a duel against
a GM template. Scripted and focus-firing, eight of them against one
scripted `gm-halberd` in plate went 0 wins, 3 losses, 1 timeout in the
smoke; four against a scripted `gm-mage-str` won 3 of 6.

One rule of the lab's site patch had to learn about parties: the chase
detector reads the first bot of each side, and a party whose first body
hung back while the other three fought read as contact broken -- every
body on that side was paid escape stakes for it, twenty of seventy-seven
four-on-one endings in the smoke. It is off for any trial with more than
two sides now.

#### What the fleet measured

Five runs of twenty million steps each on the eight lab shards (about
nine thousand agent-steps a second, parked slots counted), the scripted
parties measured first on the same batches, every party bar a hundred
fights a cell. `t-party-a` is t-rnd-700 grown onto the protocol and
trained on phase A (the mixed-18 duel lines plus four-on-one, one-on-four
and four-on-four); `t-party-b` is `a` continued with eight-on-eight lines
added; `t-party-c` is `a` continued on phase A's batch with the credit
above as the one change; `t-party-d` is `c` continued with the eight
party rows reset at a prior of nine; `t-party-e` is `d` continued with
the barks made legal (below). The fourteen duel bars first, because a
party protocol that cost the duel would be a loss whatever the parties
did (wins of 1500, argmax):

| body | t-rnd-700 | a | b | c | d | e |
|---|---|---|---|---|---|---|
| mage | 1045 | 1103 | 926 | 1088 | 1093 | 980 |
| mage-str | 1137 | 1173 | 1069 | 1180 | 1165 | 1054 |
| medmage | 1074 | 1122 | 1008 | 1130 | 1115 | 1049 |
| halberd | 1108 | 1121 | 1101 | 1152 | 1078 | 1023 |
| archer | 645 | 651 | 670 | 622 | 718 | 738 |
| open halberd | 1141 | 1169 | 1117 | 1129 | 1155 | 1021 |
| open archer | 638 | 660 | 662 | 627 | 722 | 695 |
| open mage-str | 1185 | 1183 | 1083 | 1172 | 1187 | 1054 |
| open sword | 635 | 609 | 661 | 677 | 703 | 621 |
| open mace | 1087 | 1102 | 1074 | 1118 | 1061 | 1009 |
| open all | 1274 | 1296 | 1245 | 1310 | 1288 | 1204 |
| open dump-str | 1043 | 1076 | 938 | 1065 | 1122 | 1003 |
| open dump-dex | 1275 | 1300 | 1259 | 1270 | 1300 | 1229 |
| open dump-int | 46 | 91 | 91 | 74 | 60 | 34 |

Phase A cost the duel nothing -- every bar within noise of t-rnd-700 or
above it, dump-dex and open-all the highest they have been. The
eight-on-eight lines (`b`) cost the casters a hundred to a hundred and
eighty each and the warriors nothing: a mage in a sixteen-body fight dies
first and learns a caution the duel does not want. The credit (`c`) and
the reset (`d`) cost nothing, as designed. The barks (`e`) cost every bar
fifty to a hundred and thirty against `d`, consistent in sign and beyond
the run-to-run spread; the price of the exploration, a tenth of the
party decisions spent barking early in the run and the shared features
moving with them. A body that never meets a party pays it too.

The party bars, the policy's side beside the scripted side's, as wins /
losses / timeouts (the scripted eight-on-eight re-run with its cells
apart; see below):

| bar | n | script | a | b | c | d | e |
|---|---|---|---|---|---|---|---|
| four gatherers v the fifteen kits | 1500 | 388 / 300 / 812 | 316 / 92 / 1092 | 406 / 159 / 935 | 298 / 120 / 1082 | 323 / 160 / 1017 | 342 / 110 / 1048 |
| four noobs v the fifteen kits | 1500 | 1228 / 44 / 228 | 1149 / 13 / 338 | 1195 / 14 / 291 | 1092 / 10 / 398 | **1334 / 8 / 158** | 1210 / 16 / 274 |
| one body v four scripted | 1200 | 108 / 656 / 436 | 213 / 546 / 441 | 175 | 188 / 449 / 563 | 281 / 415 / 504 | 278 / 421 / 501 |
| eight v eight scripted | 600 | 163 / 285 / 146 | 146 / 277 / 177 | 146 / 278 / 176 | 122 / 281 / 197 | 149 / 259 / 192 | 177 / 232 / 191 |
| eight v eight, policy both sides (side A) | 250 | | 57 / 60 / 133 | 56 | 16 / 64 / 170 | 29 / 76 / 145 | 21 / 80 / 149 |

And the same bars sampled from the trained distribution rather than the
argmax (`--skill 10`), `d` / `e`: the four gatherers 288 / 283, the four
noobs 1303 / 1237, the lone body 348 / 377 of 1200, eight v eight 160 /
174. The single body plays its groups far better sampled than on the
argmax -- under `e` the halberd takes four scripted gatherers 82 of 100
and the macer 89, no deaths, where their scripts score 26 and 23 -- which
is the halberd's old finding again: the argmax of a stochastic melee
policy walks into the same stand-off every time. The parties do not gain
from sampling.

**Where a party can win, the trained party comes to beat the scripted
one; where it cannot, it declines the fight the scripted one dies in.**
The four noobs, who can beat a plate warrior (four scripted noobs take
the halberd 79 of 100), by foe under `d` (the script in brackets): the
halberd 75 (79), the macer 74 (74), the axe 81 (82), the katana 76 (75),
the fencer 85 (73), the poisoner 90 (71), the tankmage 75 (87), every
caster 98 to 100 (88 to 94), the tamer 99 (82), the turtle 100 (75), the
two archers 90 and 96 (86 and 86); eight losses in fifteen hundred
against the script's forty-four. The four gatherers, by foe under `d`:
the alchemist 70 (59), the turtle 46 (9), the mage 62 (83), the mage-str
39 (55), the medmage 59 (70), the tamer 45 (59); against the seven plate
warriors nobody wins, the script 0 to 1 per hundred and the policy 0, and
the difference is how the fight ends -- the scripted four die trying, 18
to 32 losses per hundred, the trained four 5 to 14, standing off until
the clock. Against the two archers the script wins 19 and 32 where the
policy wins 1: a kiting archer is the one foe four bodies could catch by
spreading, and the trained four do not.

The single trained body against a scripted four (`a` / `d` / `e`, the
script in brackets): the halberd 47 / 40 / 40 against four gatherers
(26), the macer 47 / 47 / 47 (23), the katana 36 / 40 / 40 (20), all with
zero deaths; open-all 25 / 36 / 36 where the scripted open-all, a mage
with no kit, scores 0; and against four noobs 3 to 21 per hundred
against the script's 0 to 2, which remain a lone GM body's end.

Eight on eight, the trained side against a scripted one (`d` / `e`, the
script in brackets): the GM eight takes the noob eight 48 / 50 of 50 (42)
and the mixed eight 47 / 49 (40) with a quarter of the script's deaths,
and against the scripted GM eight scores 4 / 13 wins with 40 / 35
timeouts -- where the scripted GM eight against itself manages 2 wins, 6
losses and 42 timeouts: sixteen GM bodies with potions and greater heal
do not finish inside three minutes whoever drives them, and `e` is the
first side to finish more of them than the script. The gatherer eight
loses to everything as it does scripted; the noob eight beats the noob
eight 7 / 17 of 50 against the script's 26 and scores nothing against
the GM eight where the script takes 1 of 50; the mixed eight takes the
noob eight 16 / 37 against the script's 30. The mirrors, the policy on
both sides: the gatherer eight against itself goes to the clock 48 to 50
of 50 in every run; the GM eight against itself decides 15 to 19 of 50.

#### Reading it: the standoff was an equilibrium, and the credit broke it slowly

Under the duel reward the story is simple: a fallen body pays a loss and
a body that hangs back pays three quarters of one, and nothing pays it for
the win its death bought, so every weak body stands off. The credit in
`c` was built to break that, and after twenty million steps it had not:
the same gatherers stood off the same warriors (1082 timeouts against
1092), and the noobs stood off harder (halberd 29 against 40, tankmage 46
against 75). It had sharpened the choice: a death now costs half a loss
and then the side's verdict, so dying in a fight the side then loses or
draws costs more than it did (-1.5 and -1.25 against -1) and dying in one
it wins pays (+0.5), and the noobs answered by winning 98 to 100 of
everything they could kill and refusing everything they could not.

The refusal is an equilibrium. Each body's policy is its own, and the
charge is a losing deviation for whichever body makes it first -- it
arrives alone and dies alone. Only four charging together buy the win the
credit now pays, and PPO on independent bodies has to find that joint
deviation by accident. Twenty million more steps under the same credit
(`d`) found it for the noobs: the halberd cell 29 to 75, the macer 42 to
74, the axe 47 to 81, the tankmage 46 to 75, the fencer 59 to 85, and the
four end above the scripted four with a fifth of the deaths. The
gatherers, who cannot win those fights whoever drives them, kept standing
off, which is the right answer for four leather-clad workers facing a
plate warrior with potions. So the credit is the right frame, and the
co-ordinated charge is learnable under it; it is slow, because nothing in
the bodies' world tells them to move together.

That is what the barks were for, and a trace of `c` -- 797k sampled
decisions of four gatherers against the kits, an ally in earshot on every
one -- had chosen a bark zero times. Two reasons, one of them a bug. The
eight new rows had been grown at a prior of two, and a trained head's top
logit is about thirteen: eleven nats down, mass 2e-4, no gradient -- the
bark rows still carried exactly the bias they were grown with and zero
weight. **A new verb's prior on a grown checkpoint has to sit near the
head's top logit**, so `d` reset the eight rows at nine (`--reset-actions
... --new-action-logit 9`). The target verbs then trained; the barks did
not, and their rows were still untouched after twenty million steps,
which a legal but unsampled action cannot manage. They had never been
legal: the cooldown test subtracted a last-bark tick that started at the
smallest long from the tick count, which wraps negative and reads every
bark as too soon. The barks were never legal in `a` through `d`. Fixed,
`e` is the first run in which a body could say anything, and `d` is its
control.

**With the verbs legal they are said, and as learned so far they cost
more than they buy.** The trace of `e` on the same batch: four gatherers
bark 38 times a fight, 14% of all decisions -- "Fall back!" 43,518 times,
"Help!" 30,957, "On <target>!" 19,711, "Push!" 16,180 -- said while
healthy (0.97 to 0.99 of the bar) and twelve to thirteen tiles off, in
the stand-off. "Fall back!" is the one said most when the foe is on the
speaker (32% against 18% for "Help!"), and the head puts 9% of its mass
on it when the speaker is under forty percent, 0.5% otherwise; the rest
are said in much the same state. A listener with a fresh ally bark in its
ear closes twice as often (19 to 21% of its verbs against 9%) and opens
half as often (28% against 61%), holds and mends more, and barks back one
time in six; but the four kinds move the listener by only two or three
points relative to each other. The channel carries "I am here and
engaged" and little more yet -- a pulse, not four words -- and against
its control it cost the noobs 124 (1334 to 1210, the halberd cell 75 to
63) and every duel bar fifty to a hundred and thirty, while it gained the
eight on eight 28 (149 to 177, the GM eight against the scripted GM eight
4 to 13) and the sampled lone body 29. Twenty million steps is the
beginning of a language, not the end of one; the design is measured and
stands, the training of it is not done.

What to try next, in order: a cost on the bark verbs, so the pulse is
sparse and the kinds have to earn their place; a scripted captain that
barks `push` when the side's health outweighs the foe's, so the bodies
learn to answer a bark that already means something before they have to
invent one; more steps under the credit, which was still buying the
noobs' charge between `c` and `d`; a smoke that counts a new verb's
*legality*, not only its choices -- the trace saves no masks, and that is
how a verb went unlegal for four runs; and a sampled-play convention for
the lone body's bars, since the argmax under-reports every melee body.
What should not change: the trained parties' refusal to feed a plate
warrior one body at a time is the right answer for an NPC gang, and the
credit that pays a fallen body its side's win is the frame under which
four bodies learned to charge together.

### Protocol 16 in the field: the crew at Britain hills

The party protocol was measured in arenas -- flat ground, a bell, a
roster. The user's next ask was the world: "test in-situ on a gathererCamp
band NW of Britain, on your fast labs not adding main server saves. Make
the harpies in the area aggro on them while they work. Then give the
harpies brains and let them aid their own kind if fighting within sight.
Toughen up the gatherers if they die too easy."

#### The seam: a fight that is not a trial

Everything the agent, the party and the bridge read off a fight -- who
stands on which side, whether it is over, how it came out, its clock --
came from `LabTrial`. `RlFight` (RlFight.cs) is that shape and nothing
else: `Finished`, `Aborted`, `Outcome`, `Note`, `Timeout`, `Arena`,
`Trial`, `Members(team)`. A trial is one (`RlTrialFight.Of(trial)`, one per
trial through a weak table, so the party's registry and the bridge can
key on it); a fight that breaks out in the world is another
(`RlEncounter`). `RlBody.Fight` replaces the trial in every reader;
`RlBody.Trial` is null in the field, which is how the agent knows to skip
the precast window (nobody stands frozen at a bell in the hills) and to
read the encounter's own clock. A creature body (`RlCreatureBody`) can now
own its targeting -- `SetFoe` works and the eight party verbs are legal --
and has a belt when it is a human with a pack: bandages and potions the
way a bot uses them, hands full and the weapon put down for the bottle,
which puts it on the wire as a `bot` rather than a `creature`. A lab
spawn keeps its nearest-enemy rule and no belt, as before; the arena
protocol is unchanged.

#### The encounter

The crew is the economy's (Scripts/Custom/Economy, the other thread's
module, untouched): `econ deploy` spawns four FieldMiners at Britain
centre, on a team of their own, and they walk out to the mine at
(1344,1520), pitch a camp with a cook and bedrolls, and work the same
harvest banks a player would. Being on their own team is what makes them
prey: `BaseCreature.IsEnemy` ends with "creatures on other teams are my
enemies", and a harpy in range takes a miner the way it takes a player.

`RlField.cs` watches them. An encounter opens when something hostile
comes to blows with a hand -- the hand's bar went down since the last
look, or the two stand within two tiles on the same ground in sight of
each other -- and enlists every hand within `RlFieldBandRange` as team one
and the attacker as team two. It grows: hands arriving, anything hostile
that turns on a hand or that a hand turns on, and with kin aid anything
of a fighting foe's own kind within `RlFieldSightRange` that can see it
(a harpy that sees a harpy fighting comes; under its own AI it is pointed
at the nearest hand, under the policy it decides). A foe that has been
engaged with nobody for `RlFieldLoseSeconds` is released, paid the draw a
fight still running pays. The verdict is the trial's: a win when nothing
hostile stands and something fell, a loss when the crew is dead, the
clock otherwise -- and a fight in which nobody has landed a blow for
`RlFieldQuietSeconds` is a stand-off, closed and counted apart.

Under the policy a body's mind is swapped for the agent's (`AI_Rl`,
`RlCreatureAI.Adopt`) for the fight and put back after, with its
combatant cleared, so the economy has its hand again and the hills their
harpy. With the policy off for a side, that side fights as its stock AI
fights -- the miners' `AI_Melee` and the economy's own assist, which
turns every crewmate on whatever one of them is fighting -- and the
encounter only keeps the score. That is the control. Nothing is spawned
for a fight, nothing is frozen, there is no edge to the floor, and there
is no bell: the sides are counted when the first blow is noticed.

The field drives the bridge's pass itself when no batch is running
(`CombatLab.IsRunning`), so the agents are asked on the lab's cadence
whoever is driving, and it is ticked from `RlBridge.BeginPass` either
way. Its verbs sit on the lab control channel (`field ...`, a lab-only
hunk in LabControl) and on `[Field` in game: `on`/`off`, `band`/`foes`/
`kin`/`redeploy on|off`, `deploy`/`recall` (the economy's), `flock Type n
[x y [range]]`, `clear`, `wake`, `kit Type:template`, `bonus skill
[hits]`, `timeout`, `status`, `report`, `reset`. Every closed encounter is
a row of `Logs/CombatLab/field-encounters.csv`; the agents' endings go to
`rl-endings.csv` as always, template `FieldMiner` or `Harpy`.

#### The rig, and three phantom fights

A lab shard has nobody in it, and a creature's mind runs only in a sector
a player has walked into -- a lab bot counts as one (`Player = true`),
which is why the arenas think. `field on` wakes the sectors from the town
to the sites with a margin (`Sector.Activate`), and a flock is spawned
awake. A flock (`field flock Harpy 3`) is kept up near the site: home and
range on the vein, the dead replaced one at a time every
`RlFieldRespawnSeconds`. A crew that is all dead is replaced too
(`RlFieldRedeploy`: the economy's recall and deploy, a new four from
town). The world is not saved while the field runs, as under a batch.

Two of the economy's knobs are set for the lab (`Config/Economy.cfg` in
lab1 only): `PartyTravel=false`, because under the fast clock the
crew's leader stood at the town gate "waiting for the crew" while the
others ran whole shifts past it; and `HaulShare=40`, so a miner's
capacity is effectively unbounded and the four stay at the vein instead
of cycling home every dozen swings -- otherwise every fight the field saw
was one hand against whatever was there, the rest of the crew somewhere
on the road. With the crew at the vein a fight is the crew's.

Three rounds of phantom fights were scored before a real one was. The
first control run counted eleven three-minute "fights" in which nobody
landed a blow: the economy's assist sets a crewmate's combatant to
whatever one of them fought, the pointer outlives the fight and crosses
rock the hand cannot, and a pointer is not a fight. The second counted
twenty-nine, all along one line of rock at the foot of the vein: a harpy
spawned on the ledge above sees the miner below, takes it for a
combatant, and never reaches it. The third counted thirty-five, around
the camp: two tiles apart on the map with a tent wall between. So a
fight opens on a blow or on true reach (two tiles, same height, in
sight), a flock spawns only where the crew could walk to it
(`Cloister.Reaches`, the routine's own test over the walk grid), and a
fight with no blow for forty-five seconds closes as a stand-off. The
lesson generalises: in the world the pointers lie, and only the health
bars tell you who is fighting whom.

Two smaller ones from the drivers. The field goes on before the crew is
deployed and the flock spawned, or the first fights -- the crew walking
into a flock already on the vein, a few wall seconds after the deploy at
the fast clock -- are fought unwatched, unscored and sometimes fatally,
and every arm opened with two or three hands instead of four. And the
crew's replacement (`field redeploy`) is switched on only once the crew
stands: on from the start, it reads an empty roster forty-five virtual
seconds after `field on` (two wall seconds) and deploys a crew of its
own under the one the script is about to deploy. A client on the bridge
is kept alive through a quiet spell by an exchange with nobody in it
(`RlBridge.Heartbeat`, after forty-five idle wall seconds): the
evaluator gives up after two idle minutes, and a crew that is working
rather than fighting is quiet for longer than that.

#### What the field measured

Every arm is five minutes of wall time on lab1 under the fast clock
(tens of virtual minutes; the fights are scored in virtual seconds), four
FieldMiners at the vein, a flock of three harpies kept up on it with kin
aid on, a dead crew replaced. "Won" is the trial's win: nothing hostile
standing, something fallen. Stand-offs are counted apart. The crew is the
economy's own FieldMiner (Str 90-110, no armour, no heals, a pickaxe); the
kit is the lab's gatherer-miner template laid over it (Macing 60, Tactics
50, Healing 40 where the hand had less, leather, twenty bandages, two
greater heals and a cure).

| crew | harpies | fights | won / lost / clock | hands fallen | harpies fallen | stand-offs |
|---|---|---|---|---|---|---|
| stock, no kit | stock | 58 | 32 / 10 / 16 | 32 (0.55 a fight) | 39 | 36 |
| stock, kit | stock | 43 | 35 / 1 / 7 | 2 | 50 | 58 |
| `t-party-e` sampled, kit | stock | 13 | 5 / 0 / 8 | 0 | 6 | 5 |
| `t-party-e` sampled, kit | `t-party-e` | 17 | 1 / 0 / 16 | 0 | 1 | 10 |
| stock, kit | `t-party-e` | 2 | 1 / 0 / 1 | 0 | 5 | 3 |
| stock, kit, six harpies | stock | 24 | 8 / 2 / 14 | 5 | 44 | 120 |

**The harpies aggro on the crew as it works, and the unkitted crew trades
a hand for a harpy.** Four stock miners against three stock harpies with
kin aid: fifty-eight fights, thirty-two won, thirty-two hands fallen for
thirty-nine harpies -- and with the earlier travel settings, when the crew
trickled in one at a time, ten fights, ten lost, twelve hands for none.
So they died too easily, and the kit is the toughening: the same crew in
leather with bandages and forty Healing loses two hands in forty-three
fights and kills fifty harpies, eighty-one percent won. Against six
harpies it is thirty-three percent won and five hands lost for forty-four
harpies, with a hundred and twenty stand-offs -- six harpies on ledges
find more miners to point at. No skill bonus was needed
(`RlFieldSkillBonus`/`RlFieldHitsBonus` are there for it); the armour and
the bandage are the difference between a miner and a corpse.

**The arena-trained party policy does not fight in the field.** The same
four with `t-party-e` driving them (sampled, the bars' better convention
for a lone melee body) fought thirteen times in four minutes, won five,
lost nobody and killed six harpies where the stock crew killed fifty; in
the first run of it, twelve fights, nothing killed either way. A trace of
9,037 of its decisions says why: hold 26%, open 20%, bark 17%, close 16%,
recover 14% (drink_cure 11% -- the free verb the arena taught it, a cure
with nobody poisoned), mean distance 9.7 tiles, its own bar never below
full, and within two tiles of a harpy it opens 30%, holds 27%, barks 16%
and closes 8%. It is the arena's stand-off, brought to a fight it could
win, and two things it has never seen: its own speed reads 0.92 (a
creature's 0.73 s a tile over the bot's 0.25; every body it trained in
ran), and a harpy is nothing in its fifteen kits. Both sides under the
policy is the stand-off squared: seventeen encounters, no blow landed in
any of them. Policy harpies against the stock crew: two fights in three
minutes, the harpies keep off. Kin aid works either way -- under the
policy a harpy that sees a harpy fighting is enlisted and decides; under
its own AI it is pointed at the nearest hand and comes.

#### The field as the trainer, and what it taught

If the arena's policy will not fight in the field, the field can train
one. The bridge does not care where an episode comes from, so
`ftrain.sh` puts the crew under the learner (`train_ppo.py --init
t-party-e`, the party checkpoints' 128x128 net, sixteen slots, sixty-four
steps a rollout) against stock harpies with kin aid, the kit on, a dead
crew replaced, and lets the encounters be the episodes. It is quick: the
shard runs the field at the fast clock and the learner sees two to five
thousand agent-steps a second (a quarter of them real decisions, the
rest parked slots), so a million steps is twelve minutes.

The first run (`t-field-a`) looked like a success and was not. Its own
encounter log climbed from fifty-eight percent of fights won in the first
forty to seventy-five percent in the last hundred and twenty, no hand
lost, two hundred and eleven harpies killed; scored afterwards in the
field it won two fights of seventy-four, and on the argmax ten of
forty-nine. A trace says what it had learned: open 24%, close 21%, hold
19%, recover 16%, bark 16%, twelve tiles from its foe on average, and
within two tiles it opens a third of the time -- more evasive than the
checkpoint it started from. What it had been killing was a rig artifact.
A harpy chasing a kited miner out of the woken sector box stopped where
the box ended, its mind off with the sector, and a crew that walked back
to it killed it standing still; the credit went to the chase. The rig
now wakes any body's own sector as it goes (`Awake`), a flock creature
that has pointed at a hand for ten seconds without a blow is set down
beside it (`RlFieldSwoopSeconds`: harpies fly, and the ledges above the
vein had them looking at miners they could not reach), and a swoop is
refused for a hand beyond three times the flock's range, so a harpy keeps
to its hills instead of following the haul to town. On that rig the
kitted stock crew fought three hundred and eighty-five times in five
minutes, won two hundred and ninety, killed four hundred and thirty-five
harpies and lost two hands; the arena checkpoint fought thirty-three
times, won two, and the harpies left thirty-one of them.

The second run (`t-field-b`, the same recipe on the fixed rig, twenty-six
minutes for the million steps because the fights now had to be earned)
is the honest one. Its curve by forty fights: 10, 35, 22, 40, 42, 50, 58
percent won, no hand lost until the last hundred, and the return still
swinging between -0.7 and +0.3 at the end. Scored in the field
afterwards, sampled:

| crew (kit on) | fights | won / lost / clock | hands fallen | harpies fallen | left |
|---|---|---|---|---|---|
| stock | 385 | 290 / 0 / 95 | 2 | 435 | 63 |
| `t-party-e` | 33 | 2 / 0 / 31 | 0 | 2 | 35 |
| `t-field-a` (the artifact) | 74 | 2 / 0 / 72 | 0 | 2 | 69 |
| `t-field-a`, argmax | 49 | 10 / 0 / 39 | 1 | 10 | 30 |
| `t-field-b` | 139 | 27 / 0 / 112 | 3 | 32 | 130 |

**A million field steps take the party from never fighting to fighting
and winning a fifth of the time; the economy's own crew is still far
better.** The clean fine-tune fights four times as often as the arena
checkpoint and kills sixteen times as many harpies, losing three hands in
a hundred and thirty-nine fights; the stock crew on its melee AI and the
economy's assist kills fourteen times as many again and loses two. What
the tuned party still does is let the harpies go: a hundred and thirty
of its foes were released for want of engagement, against sixty-three
of the stock crew's -- it kites, the stock harpy gives up, the fight
closes as a draw, and the draw's -0.75 is what the learner was climbing
out of when the run ended. The arena's standoff is the strongest habit
the checkpoint has, and a million steps at a quarter real decisions is
not a long time to unlearn one.

What to try next, in order. Train in the field from a checkpoint that
does press -- `t-party-d`'s noobs charged the halberd together -- or from
scratch, since the arena's fifteen kits are no help against a harpy;
give the trainer more of the field than one shard's vein (the second lab
shard with its own crew and flock, the way the arena runs eight); pay
the release the same as a loss for the side that let the foe go, so
kiting a harpy until its AI gives up is not a draw; and put the stock
crew's assist into the observation, since a hand under the policy today
does not see that its crewmate has turned on something. What should not
change: the stock crew is the bar, the kit is the toughening, and the
harpies swoop.

### The policy in the world: every creature, no client

The field (above) put one crew at one site under the policy through an
evaluator on the bridge. The shard's own request was the other thing: the
group policy on every creature, invoked when a creature enters combat, with
sides that make sense and enough of them for a fight to be worth walking to.
Three pieces, all shard-side (`Scripts/Custom/Combat/README.md`, "The world"):

**The net in-process.** `export_policy.py` writes a MaskablePPO checkpoint
flat -- a JSON header carrying the observation and action *names*, then the
twelve tensors as float32 -- and `RlNet.cs` runs the forward pass, the
slider's action choice (`uoduel/skill.py` ported) and the intent readout
(`uoduel/intent.py` ported) on the drive thread. The exporter's check file
(64 traced observations with SB3's logits and value) agrees to 5e-6 and 4e-7
on the shard, masked argmax identical on every row. A body in the world no
longer needs Python on the other end of a socket; the bridge falls back to
the net when no client is attached and a trainer attaching takes over from
the next pass, so a run *on the live shard* is one `train_ppo.py --port 2596`
away. `ml/runs/<name>/policy.rlnet` sits beside `model.zip` and is not
tracked either.

**Fights with any number of sides.** `RlFight.Sides` and `Enemies(team)` are
virtual; `RlWorldFight` is a list of sides keyed by what a body is (players
and their pets; the crews and the patrols; each tribe; a spawner team; else
its own kind), opened on `EventSink.AggressiveAction`, grown by kin aid and
by anything pointing at a member in sight, scored from the first victim's
side, closed by the clock, a forty-five-second stand-off, or everyone leaving.

**Something to fight.** Stock ServUO puts every monster on team zero and
`IsEnemy` on other teams, so nothing fights anything but players and the
economy's crews. `RlAggro` puts each tribe (the spawn ecology's families,
split into hunters and hunted) on a team of its own inside an area, sets
predators to look for prey, leaves prey unable to start anything, and keeps
it so as spawners refill. `Ranger` patrols walk a round of the country and
take on whatever hunts; a flock of wolves holds the wood the spawn tables
left without a predator.

Measured on lab1 carrying the live world (16k mobiles, every sector awake),
real clock, eight minutes an arm, `ml/world/world_report.py` on
`Logs/RlWorld/fights.csv`:

| arm | fights | 3+ blows | stand-off | walked off | prey killed | fallen a fight | shard CPU |
|---|---:|---:|---:|---:|---:|---:|---:|
| policy on hostiles, crews, patrols (t-field-b, skill 10) | 211 | 40% | 35% | 27% | 41 | 0.63 | 33% |
| every body on its own AI (`drive none`) | 127 | 78% | 17% | 6% | 34 | 1.20 | 34% |

By pairing, the policy arm: predators v prey 34 fights, 5.2 blows, 0.82
dead a fight; predators v ratmen 8 fights, 15 blows; harpies v lizardmen 5,
10 blows; giants v harpies 16 fights, 1.1 blows, fourteen stand-offs; harpies
v orcs 5 fights, no blow at all. The policy is the field's policy with the
field's habit: it presses what cannot fight back and opens the range on what
can, and two of them facing each other wait. Nothing about the move to the
world changed that, and nothing here trains; it is the deployment the shard
asked for, with `drive` to choose which kinds get it and the stock AIs for
the rest.

What would change it is the same list as the field's: a field fine-tune that
pays a released foe as a loss (a fight that fizzles is a draw today), the
assist pointer in the observation, a time cost on the win (the shard's
suggestion, watching pressed bodies pace: a victor paid less the longer the
fight takes, a survivor punished less for the time it lasts, which would take
the pacing out at the source instead of tilting it out with a motive), and
now a run on the live world itself, which the bridge fallback makes a matter
of attaching.

### Protocol 17: the motive as an input

The world module's answer to the stand-offs was scripted (`Scripts/Custom/
Combat/README.md`, "Motives, the truce, the tags"): a kill/survive rule per
kind decides press, stand or flee, press and flee tilt the logits and mask
hold, strafe and the wrong-way steps on the ticks a body can step, and a
pressing body whose quarry has run is switched to the nearest enemy. It
worked -- 67% of the live fights with three blows or more against 28%, 59%
ending in a death -- and it is a proxy for one thing the net cannot see:
what the body is for. Protocol 17 gives it that and the reward to match.

- Obs 226 (+2): `kill_norm`, `survive_norm`, the pair summing to one, constant
  through a fight unless the scripted layer changes it. In the lab it is
  dealt per agent per fight from the trainer's `--motive-deal "k/s:w,..."`
  (an evaluator fixes one with `--motive k/s`; the shard deals 0.5/0.5 when
  nobody says); in the world `RlWorldFight.Motivate` sets it from the kind's
  rule (`RlAgent.SetOdds`).
- Reward: the duel reward's terms weighted by the pair. Damage dealt, the
  kill, the win, the draw's penalty (an escape's, a failed chase's) by twice
  the kill weight; damage taken, the death cost, the loss by twice the
  survive weight. At 0.5/0.5 every term is what it was. At 1/0 a death pays
  nothing and a draw minus one and a half, a win two; at 0/1 a draw pays
  nothing and a death minus two. The clock (`--time-cost 0.3`,
  `CombatLab.RlTimeCost`): a fight's length charged as it passes over the
  fight's timeout, scaled by twice the kill weight -- the shard's suggestion
  watching pressed bodies pace: the victor paid less the longer it takes, the
  survivor not charged for the time it lasts.
- A world fight's verdict is per side and body (`RlFight.OutcomeFor`): a
  side standing alone with an enemy fallen has won, its fallen included; a
  fallen body otherwise has lost; the rest is the draw. A trial's is team
  one's turned round for team two, as before.
- `RlNet.Compel` (`RlWorld.Compel`, `motive compel off`): press and flee as
  the tilt alone; with `MotiveWeight=0` the net alone. The bar for the
  trained net is the scaffold's numbers without the masks.
- `rl-endings.csv` gains `kill,survive`.

The run (`ml/world/PROTOCOL-17.md` has the plan and the stages): the tree
built and smoked on lab1 2026-09-26 22:04 (30k steps grown from t-field-b,
224 -> 226; a trace at 1/0 read the pair on every decision and terminals of
0 for the deaths, 2 and 2.85 for the wins); then the fleet on the world-A
batch (the party block and the eighteen bodies against the ten creatures
under the policy on both sides), the deal 1/0 and 0/1 a fifth each, 0.7/0.3
and 0.5/0.5 a fifth each, 0.3/0.7 and 0.2/0.8 a tenth each, the clock at
0.3, 20M steps from t-field-b; the fourteen duel bars, the party bars and a
motive ladder (a halberd, a mage and the creature ladder at 1/0, 0/1 and
0.7/0.3, sampled) after; then the labs as copies of the live world with the
masks off.

What it measured is in `ml/world/PROTOCOL-17.md`, in short: t-field-b (the
net pub57 ran) had collapsed on the duel bars after its field fine-tune
(Halberd 252 of 1500 against t-party-e's 1023), which nobody had scored;
t-world-b, from t-party-d on the world-A batch, keeps the arena play
(Halberd 1100, MageStr 1111, OpenAll 1213) and learns the pair: sampled at
1/0 the halberd draws 7% of its fights and wins 83%, at 0/1 it draws 38%,
and the creature ladder moves the same way, with no mask. On the labs
carrying the live world the pair does not carry by itself (the net alone
20% real fights and 79% stand-offs against the scaffold's 60% and 26%);
a world fine-tune on the eight worlds moves it at once (4M steps: 33% and
60%; with the scaffold 70% and 14%, the best net measured). Continued to
24M it drifted with the worlds it trained on (59% and 31% under the
scaffold, side by side with the 4M net's 70% and 13% on fresh worlds), so
the short one, t-world-c, went to pub57 with the scaffold on; the masks
come off when a net alone reaches the scaffold's line.

## Known gaps

- `damage_dealt_norm` never varies: `LabSide.DamageDealt` is not populated on the
  duel path, so the field is always zero. The bridge reads it faithfully; the
  counter upstream is what needs filling in.
- No `VecEnv` wrapper or PPO loop yet. `client.py` is the piece they sit on:
  `recv()` returns one entry per live agent and `send()` takes a positional
  action array, which is already the vectorised shape SB3 expects.
- Agent count varies between steps as trials start and finish. SB3's `VecEnv`
  wants a fixed width, so the wrapper has to either pin the trial count or pad.
- `gm-bard` cannot be trained under the fast clock (`BardEndTime` is a
  `DateTime`). Same exclusion as the duel matrix.
