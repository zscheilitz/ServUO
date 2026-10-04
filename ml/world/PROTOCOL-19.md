# Protocol 19: the ledger, and a heal for somebody else

The question that opened this was the user's: *are we rewarding the model
reasonably for its squadmates' survival and victory even if the individual
dies?* The answer, read off the code and then measured, was: partly, and
thinly. The complaint that followed the same evening -- an archmage casting
greater heal on itself, uninjured, while its squad died around it -- turned
out to be the same gap seen from the field.

## What the reward said before

The one team term in the whole reward was a single bit at the end. A body
that fell mid-fight was charged its death once (`2 * survive * DeathCost`),
kept stepping as a spectator (`RlBridge.ReapFallen`), and was paid its
side's verdict with everyone else: `2 * kill * WinReward` for the win,
`2 * survive * LossReward` for the loss. That plumbing worked; at a 0.5/0.5
motive a death that bought the win netted +0.75 against +1.0 for surviving
it.

Everything else about a squadmate was worth nothing. The per-step shaping
was *my* damage dealt minus *my* damage taken; an ally at five hit points
counted exactly what one at full did. And in the world the verdict was
stingier than the arena's: `RlWorldFight.OutcomeFor` paid a fallen body the
win only on a clean sweep -- its side standing, no enemy standing, an enemy
dead -- and everything short of that fell through to `if (!alive) return
Loss`.

Measured on the last training run (`t-world-s`, lab3, 2,256 deaths):

    paid the side's win     228   10.1%
    paid a straight loss   1990   88.2%

Restricted to fights with eight or more driven bodies it reaches 19%
against 78%. So "your death bought the win" was taught to one death in five
at best, against a death cost and a don't-get-hit term that fired every
time. The motive pair made it worse at the survive end: the win is paid on
the kill half and the death charged on the survive half, so for the live
rules

    hostiles 0.7/0.3      win +1.4   own death -0.3
    predators 0.5/0.5     win +1.0   own death -0.5
    townsfolk 0.3/0.7     win +0.6   own death -0.7
    prey 0.2/0.8          win +0.4   own death -0.8

a survive-leaning body's own skin was worth more than its side's victory.
Deliberate for prey; wrong for a healer.

## The archmage

Two causes, neither the net being stupid:

1. **There was no heal-ally verb.** The whole mending repertoire was
   `cast_heal_self`, `cast_greater_heal_self`, `cast_cure_self`,
   `bandage_self`, `drink_heal`. A driven healer could not mend a squadmate.
2. **Greater heal on self was legal at full health**, on mana and timers
   alone (`bool self = action >= 29` skipped every other condition), where
   the heal potion in the world already asked for `Hits < HitsMax - 20`.
   With `StepCost` zero and the clock charged to the kill half, a
   survive-weighted mage paid nothing for the no-op, and full health does
   not change the observation, so the same verb came back out.

The user's call on (2) was to leave it: the net should learn where a heal is
wasted, and a heal ahead of a big hit is sometimes right. So nothing is
masked that was not before, and the self-casts stay as they were.

## What changed

### The three verbs (61-63)

`cast_heal_ally`, `cast_greater_heal_ally`, `cast_cure_ally`: the same
three spells landed on an ally. `RlAgent.AllyTarget` picks the ally within
spell reach (twelve tiles) and sight with the least of its bar -- a poisoned
one first for the cure -- and the *nearest* in reach when none is hurt, so
the verb stays open for the pre-heal and the waste is the net's to learn.
Legal with an ally in reach and the mana; with none the verb is off and a
duel plays as it did. A held ally cast (`hold_cast` then `release`) lands on
the ally chosen at release, the caster if none stands in reach any more
(`m_AllyCast`). Same circles, same mana (`ManaCost` 61-63), same
repertoire group (none: always on).

### The five fields (229 -> 234)

    ally_hurt         one minus the health of the ally AllyTarget would heal; zero with none
    ally_hurt_dist    its distance over twelve; one with none
    ally_poisoned     an ally in reach is poisoned
    allies_fallen     the share of the side's worth that has fallen, this body left out
    enemies_fallen    the share of the enemy's worth this side has killed

The last two are what the terminal is now weighed by; without them the
value head could not price a fight half won.

### The ledger (`RlFight.Worth`, `FallenShare`, `KilledShare`)

A body is worth its hit points -- the measure `Motivate`'s Lanchester rule
already weighs a side by, so an ogre lord counts for two ogres. It
undersells a healer; fame would say more for a creature and nothing for a
bot, and one scale for everyone mattered more. `RlWorldFight` books each
body's worth as it enlists (`Side.WorthAll`) and again as it falls
(`Side.WorthDead`); a body that left alive stays in the whole, since it
survived. `RlTrialFight` reads the same off the trial's sides (bots and,
for team two, the creatures; a summon is a tool, not a life).

### The settling (`RlAgent.Settle`)

Every terminal passes through it:

    r > 0:  r * (1 - survive * FallenShare(team, self))
    r < 0:  r * (1 - kill    * KilledShare(team))

A win is diminished by the share of the side's worth that fell, scaled by
this body's survive weight: a side that won by spending its healer is paid
less than one that did not, and a body all kill is paid in full whoever
fell. A penalty -- the loss, the draw's, the failed chase's -- is mitigated
by the share of the enemy's worth killed, scaled by the kill weight: a side
that took the ogre lord and lost to the ogres is charged less than one that
took nothing. Its own death stays its own charge (`DeathCost`, unchanged),
and an escape paid above zero is a win to the runner and diminished like
one. At 0.5/0.5 with half the allies fallen a win pays 0.75 of 2k; with
half the enemy's worth killed a loss charges 0.75 of 2s.

### The world's own deal (`RlWorld.MotiveDeal`)

Until now a training world dealt one pair per kind (the `Motive=` rules),
so the spread the arena trains on -- 1/0 through 0/1 -- was never seen in
the field. `RlWorld.cfg`'s `MotiveDeal=` takes the arena's syntax; a body
driven in a fight draws its pair from it as it is driven, keeps it for the
fight, and the scripted motive (press/stand/flee) is read off the drawn
pair as before. Empty on the live shard, which keeps its rules; `motive
deal <spec>|off` at the console. The training labs run the arena's deal.

### An older head loads

`RlNet.Load` already took a narrower observation; it now takes a narrower
action head too (`Choose` runs to the head's length, so a verb past it is
never taken). The incumbent, 226 x 61, runs on the protocol 19 shard, so
the build can ship before the run finishes.

## The fleet

`p19.sh` (one stage) and `stage19.sh` (the chain): six labs carry copies
of the live shard, masks off, the deal on, and **eight packs each in one
region** -- Britain's roads, the Britain-Trinsic road, Yew's forest, the
road below Minoc, the plain east of Cove, Vesper's west bank, the jungle
outside Trinsic, the mainland across from Skara (`packs19.sh`; stations
from the live world's own fight log, binned, and from the rendered maps in
`Logs/MapPatch/region_*.png`). The live density, since every net trained
at sixteen packs was worse in the world in order (PROTOCOL-18.md), and the
terrain varied because the user asked for it. Two labs carry the arena
block so the duels are not forgotten. Three roster deals so the stages see
different companies on the same ground, bows, mages and healers on both
sides in every one, since the new verbs need casters with squadmates.

Three stages of eighty million steps, each from the last, the regions
rotated:

    A  t-world-19a  from t-world-c   Britain, Yew, Minoc, Cove, Vesper, Trinsic     roster a
    B  t-world-19b  from 19a         Skara, Britain south, Yew, Trinsic, Cove, Britain   roster b
    C  t-world-19c  from 19b         Britain, Vesper, Skara, Minoc, Britain south, Yew   roster c

then the four duel bars of 19c and a fresh-world round against the
incumbent. The new verbs start at logit 9 (`--new-action-logit`), which is
where protocol 16's verbs sit in the incumbent's head (bias +8.9 to +9.0
against near zero for everything older): a verb the checkpoint lacks
starts at zero otherwise and is never sampled.

## The smoke

`smoke19.sh` on the stage-A fleet (2026-09-29 00:07-00:12): a 60k-step
trainer on the six world labs grown from t-world-c (226 -> 234, 61 -> 64,
the new rows at logit 9), then 240 s of `trace.py` on lab3 -- 60,257
decisions, 937 episodes, 974 agents. `smoke19_check.py`:

- **The fields.** `ally_hurt` nonzero on 18% of decisions; an ally in
  spell reach on 39%, hurt beyond a tenth on a quarter of those.
  `allies_fallen` nonzero on 15%, `enemies_fallen` on 27% (to 0.81).
  `ally_poisoned` never -- poison is rare in four minutes, and the field
  is one property read.
- **The verbs.** Taken on 410 decisions (0.68%): heal 209, greater 121,
  cure 80. Landed -- the mana down within four decisions with no other
  cast between, and a creature's cast never fizzles -- 250 of 318 (79%).
  86% were cast on an ally within a tenth of full: the prior speaking,
  before any gradient. (The self-heals in the same trace: half at full
  health. That is the archmage.)
- **The deal.** All six pairs observed in the world, in the weights dealt:
  0.7/0.3 and 1/0 and 0.5/0.5 and 0/1 at two, 0.3/0.7 and 0.2/0.8 at one.
- **The terminals by pair**, the canonical values first and the settled
  ones beside them:

        0.0/1.0  n 191   0.0 x176   -2.0 x8   -2.3 -2.16 -2.09 ...
        0.2/0.8  n  93   -0.3 x51   -0.29 x10   0.8 x4   0.46 0.44 ...
        0.3/0.7  n 102   -0.45 x50   1.2 x10   -0.43 -0.44   0.89 0.66 ...
        0.5/0.5  n 178   -0.75 x95   2.0 1.9 1.4 1.0 1.01   -0.71 x4 ...
        0.7/0.3  n 201   -1.05 x99   2.8 x7   2.66 x5   1.67 1.42   -0.98 x4   -0.6 x6
        1.0/0.0  n 172   -1.5 x87   0.0 x35   4.0 x8   3.8 2.08 2.0   -1.52

  The draw is `2k x -0.75` at every k, the loss `2s x -1`, the win `2k`
  plus the last foe's remaining bar as credit (4.0 at 1/0 is 2 + 2). The
  settled values sit next to them: -0.29 by -0.3, -0.43 by -0.45, -0.71
  by -0.75, -0.98 by -1.05 are penalties mitigated by the enemy worth
  killed; 2.66 by 2.8, 1.9 by 2.0, 0.89 and 0.66 under 1.2 are wins
  diminished by the allies fallen. A 0/1 body pays nothing for a draw and
  -2 for the loss, as protocol 17 meant it to.
- **The shard.** Zero exceptions on six labs; 356-649 fights a lab in the
  window, Timeout 55%, Loss 35%, Win 10% of side one. The incumbent (226 x
  61) loaded on the protocol 19 shard: "an older protocol: the last 8
  field(s) are not read, the last 3 verb(s) never taken".
- **The stations.** One of sixty-four was in the water (Trinsic 1760,2600,
  the bay north of the gate; moved to 1720,2640); every other was open
  ground or nudged a tile or two, which the boot log says.

## The run

`stage19.sh` launched 2026-09-29 00:15. Stage A (`t-world-19a`, 80M from
t-world-c, six regions at eight packs, roster a) exported 05:43; stage B
(`t-world-19b`, 80M from 19a, roster b) exported 10:57. Stage C never ran:
the user asked for per-slot heal verbs (PROTOCOL-20.md), and the chain was
stopped after B.

19b measured (PROTOCOL-20.md has the tables): even with the incumbent in
the world (49% real fights with the scaffold to 53%, 34% to 34% alone) and
**a collapse on the halberd duel bar** -- 18% wins to the incumbent's 48%
on one build, with 87 escapes in 1,055 episodes. The ledger diet as run
here lost the melee duels; the protocol 20 chain starts from the incumbent
with a third arena lab. Neither 19a nor 19b went to the shard.
