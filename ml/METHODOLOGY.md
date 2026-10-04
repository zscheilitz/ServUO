# How the numbers here were measured

The rules the RL work settled on, each with the mistake that taught it. The
sections cited are in `ml/README.md` (the journal), `ml/world/PROTOCOL-*.md`,
`Scripts/Custom/Combat/README.md` and `Scripts/Custom/Combat/DESIGN-scene-encoder.md`.

## The instrument

- **The lab is the instrument, and it can lie.** Six ways it produced a
  fake result before anyone noticed, each caught by a control: a bot that is
  not `Mobile.Player` is treated as a creature by the game's own rules; a
  stale clock on a bot that never moved; standing down read as stopping; the
  killing blow landing after the trial closed; `FollowersMax` starting at
  zero so no pet could be summoned; averaging over an aggregation key that
  mixed bodies. (Combat README, "Six things that will silently produce fake
  results", and "The controls that catch fake results".)
- **Repeat the baseline too.** The scripted duellist's own bar moved 56 wins
  in 1500 across two upstream fixes while nothing about it changed; a margin
  read against a stale bar is a margin against a game that no longer exists.
  Every table carries the script's score from the same shards on the same
  day. (README, "Every number above was measured in a game that no longer
  exists", "The bar moved".)
- **The fleet is interchangeable, the seeds are not.** Eight shards running
  the same script spread 7.1 wins per 1500; eight seeds of the same training
  spread 126. A result is a distribution over seeds, read against the seed
  spread, never one run. (README, "The fleet, calibrated", "Never read a
  single run as a result".)
- **Score bars, never the training return.** The training batch is mostly
  self-play, so the return sits near zero and win-ish near 0.4 whatever the
  policy learns. The bars are 1500 trials against fifteen scripted foes,
  argmax, with the script in the same body as the control. (`evaluate.py`;
  DESIGN-scene-encoder, "How to measure an architecture change here".)

## Reading a result

- **Paired, same day, same shards.** A source change moved a fresh 1.5M run
  by 172 wins while the script moved 8; the two sides of any comparison are
  run under the same sources. (README, "The environment moves".)
- **Three seeds per cell, or it is not interpretable.** Five patterns were
  asserted from two or three observations and withdrawn in one session: a
  matchup story from 100-trial cells, an interaction that became a main
  effect with a second seed, a tight two-seed estimate that a third widened
  from 2.2 to 9.0, a drift with seed that had no trend, and a 90/10
  self-play mirror that reversed across seeds. Cell spreads on this rig are
  9-17 points. (DESIGN-scene-encoder, "Three conclusions withdrawn".)
- **Run the 1v1 control bar beside any party bar.** A mechanism masked out
  in a duel still moved the duel bar 3.4 points at 2.5 sigma; that gap is
  the run-to-run noise floor for the pair, and it is subtracted from the
  party reading, not assumed away. (DESIGN-scene-encoder, "The pointer
  head".)
- **Both side orders, always.** With identical weights on both sides, side
  one of the arena wins 34.6% of decided fights; a single-order head-to-head
  row is unusable, and a self-play mirror between independently trained
  policies swings 90/10 either way on style. Head to head is for candidate
  against deployed, never for an architecture question. (DESIGN-scene-encoder,
  "the head-to-head bar".)
- **Read the timeout column before the win rate.** Adding bodies to tanky
  foes makes fights unresolvable, not harder; a bar with 400 timeouts in 500
  has measured the clock. Ease the counts or the opponent, never both.
- **A lift, not a rate.** A net that moves less always seems to fail a bare
  rate for "moves when hunted". The bow-run question was answered as
  P(move | hunted, a shooter on my foe) minus P(move | hunted, none): -0.9
  for the old net, -12.9 for the new, which had learned to stand and add its
  damage rather than play bait. (PROTOCOL-18, "What it measured".)
- **Bar an intermediate checkpoint before blaming the last change.** The
  duel bars' fall was laid on a thin interleave until the never-scored
  checkpoint between showed the whole fall had already happened on an even
  split: it was a capacity plateau, and widening the net recovered a quarter
  of it, all of it on the casters. (PROTOCOL-18.)
- **A first hour flatters.** The reach fix read 10.1 to 11.7 blows a fight in
  its first hour live and 9.8 over the night; the stand-offs held. Claim what
  holds over the whole window.

## The world as a measurement

- **Fresh worlds, same round.** A live-world copy's fight mix drifts within
  an hour of fast clock (weeks of game time), so arms measured in different
  rounds differ by the world, not the net. Compare candidates on fresh copies
  from one backup in one round. (PROTOCOL-17, "What it measured".)
- **With the scaffold and alone.** The scripted motive layer (tilt and
  compulsion) and heavy world training are substitutes: a net that learned to
  engage without the scaffold gets nothing from it and reads worse under it.
  Every world-trained net was read both ways. (PROTOCOL-18, "every world run
  was trained in the wrong configuration".)
- **Pack density is a confound.** Ordering every scaffolded arm by how
  crowded its training world was ordered them by how well they did in the
  world. (PROTOCOL-18.)
- **A live roster poll is cheap and settles "is it the policy or the world
  layer".** Polling `[rlworld fights` every two seconds for ten minutes gives
  thousands of samples of what each driven body chose; a lab trace of the
  same policy differs (no tilt, other kinds). Baseline before a deploy, the
  same poll after. (`ml/world/roster_poll.sh`, `roster_analyse.py`.)
- **Render the map before theorising about a stuck body.** Three pack
  stations sat on farmhouses and one in the castle moat; a z of -15 in a
  listing means water. (Combat README, "The world".)

## Training discipline

- **A smoke checks legality, not just that steps flow.** A bark cooldown
  that overflowed stayed illegal for four runs because the smoke only
  checked that training ran. Every protocol bump has a `*_check.py` that
  reads a trace for the new field's range and the new verb's legality and
  use.
- **A smoke batch is long.** Forty-four short trials finish in under a
  minute of virtual time and the trainer times out exactly as on an empty
  shard. `defaults repeat=30`.
- **A new verb's prior sits near the head's top logit.** At zero it is never
  sampled and never learned. (PROTOCOL-19.)
- **Never edit ml/ in a tree whose trainer is running.** The run survives and
  every later phase of the driver dies.
- **A warm start is not free.** 4M steps at the from-scratch learning rate
  destroyed the deployed model's duel strength whatever the diet; 5e-5 held
  it. (DESIGN-scene-encoder, "The warm start"; `ml/RETRAINING.md`.)
- **Run names are not prefixes of each other** (the keeper's lease matches
  by prefix), **drivers are called by absolute path** (a relative call from
  the wrong cwd once set the live shard's concurrency), and **a running bars
  script is never overwritten** (bash re-reads by byte offset).
