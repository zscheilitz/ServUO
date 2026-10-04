# Protocol 18: the bow

What the world showed, watching the field on 2026-09-27: archers walking
up to a strong melee foe, stepping between shots, and standing to shoot
with the aggro on them instead of keeping the foe walking while a
squadmate shoots. Three complaints, and only two of them were the net's.

## What was wrong

**The compulsion closed every body to one tile.** `RlNet.Bias` masks
`hold`, `retreat` and `strafe` off for a pressing body whose foe is
beyond reach, and reach was written as one tile for everything that
walks. A pressing archer was therefore *forbidden* to hold its ground,
to open the range or to sidle until it stood at arm's length of the ogre
it was shooting at. No amount of training could have unlearned that: the
mask overrides the net. It is the body's own reach now
(`RlNet.InStrikeRange`, the weapon's `MaxRange` with sight of the foe for
anything that has to cross the ground), and the approach tilt comes off
inside that range as well, so a bow presses by getting into bow range and
what it does from there is the net's to choose.

**The shot clock was invisible.** The shard's stand-still rule
(`Custom/Archery/RangedStandStill`) will not loose an arrow until the body
has stood for one step's delay -- for a creature,
`LastMoveTime + ComputeMovementSpeed()`. So every step an archer takes is
a shot given up, and nothing in 226 fields said so. The net was stepping
blind between shots because stepping looked free.

**A bow looked like a halberd.** Every other kit field a bow has is shared
with one: two-handed, the weapon's skill in its own slot, the damage.
Nothing said "this reaches ten tiles".

## The fields (229)

| field | what it is |
|---|---|
| `bow` | a ranged weapon in hand |
| `shot_ready` | one when the arrow can go now, else the fraction of the wait already stood |
| `ranged_allies_on_foe` | allies with a bow or the magery to cast, fighting this body's foe, over three |

The third is for the third complaint: with the aggro on it, an archer that
keeps the foe walking is worth more than one that stands to shoot -- but
only if somebody else is shooting. The net could count allies on its foe
before; it could not tell whether any of them could hurt it from there.

## Older policies keep working

`RlNet.Load` refused a policy whose width was not the protocol's. It now
refuses only a *wider* one: the fields a policy predates are appended,
never reordered, so reading its own width off the front of the
observation is exactly what it was trained on -- the same thing
`train_ppo.grow` does on the other side, and what `uoduel.frozen.load_grown`
does for the evaluator. That is what let protocol 18 go onto pub57 under
the net already there, so the compulsion fix reached the live world
without waiting for a run.

## The exam

`gen_party.sh` writes `CombatLabSkirmish.txt`, the shapes the duels and the
gatherer fours never scored: bows against a heavy melee party (and the
reverse, so the closer learns too), a party with bows against three
creatures, and a lone archer against a four. Thirty repeats of
forty-three lines.

## The run

`skirmish.sh`: one learner on eight labs, but the diet moves to the world
-- six labs carry copies of the live shard with the masks off and sixteen
packs where the live shard has eight (bows on both sides, on routes that
cross), and two carry the arena block so the duels are not forgotten.
80M steps from t-world-n.

## What it measured

t-world-p: 80M steps from t-world-n, 306k episodes, five hours at 4.5-5.8k
agent-steps a second.

**The compulsion fix alone, before any training.** It went onto pub57 under
the net already running there (t-world-c), so the same policy can be read
either side of it, on the live world, an hour apart:

| pub57, t-world-c | before | the hour after | the night after |
|---|---:|---:|---:|
| fights | 599 | 553 | 4,050 |
| blows a fight | 10.1 | 11.6 | 9.8 |
| stand-offs | 30% | 21% | 24% |

The first hour flattered it. Over seven hours the stand-offs hold their
gain -- 24% against 30%, and every hour of the night between 21% and 28%
-- while the blows a fight come back to where they were. The honest claim
is the stand-offs: a body that may hold its ground at bow range stops
walking into a fight it then cannot leave.

**The exam.** Both nets in one round on fresh arena labs, 1290 trials each,
argmax:

| shape | t-world-n | t-world-p |
|---|---|---|
| a party with bows against three creatures | 273 W / 52 L | 268 W / **11 L** |
| a lone archer against two ettins | 68 W / 7 L | 57 W / **1 L** |
| a lone archer against a four | 11 W / 110 L | 8 W / **96 L** |
| bows against a scripted melee four | 67 W / 46 L | 71 W / 44 L |
| bows against a melee four, both on the policy | 1 W / 11 L | 4 W / 4 L |
| all five | 413 W / 226 L / 651 T | 408 W / **156 L** / 726 T |

The same wins for a third fewer deaths, and the deaths fall hardest exactly
where the complaint was -- a party with bows against heavy creatures, 52
down to 11. What it buys is paid for in timeouts, which rise by the same
amount the losses fall.

**The three behaviours**, from a trace of the same shapes
(`ml/world/archer_check.py`), per decision taken with a bow in hand:

| | t-world-n | t-world-p |
|---|---:|---:|
| mean range from the foe | 10.5 tiles | 11.2 |
| decisions inside two tiles | 9.3% | 8.6% |
| decisions at six tiles or more | 78.0% | 84.6% |
| stepped on a ready shot | 49.1% | **39.2%** |
| shots that were ready | 63.3% | 70.7% |
| moving at all | 60.7% | 50.4% |

The first complaint and the second are answered: it stands further off, and
it throws away a fifth fewer of its ready shots, which is why more of them
are ready. The trace also caught twice as many bow decisions for the same
wall time (25,943 against 11,712), which is the survival showing up again --
archers that live take more turns.

**The third was answered, in the opposite direction.** The first reading of
it compared the handoff rate against how often the net moves at all, which
a net that simply moves less will always seem to fail. The question is
whether the mate's presence *changes* what the body does when it is the one
being attacked, so the measure is a difference:

| when it is the one being attacked | a shooter on its foe | no shooter | lift |
|---|---:|---:|---:|
| t-world-n moved | 62.5% | 63.4% | -0.9 |
| t-world-p moved | 50.6% | 63.5% | **-12.9** |

t-world-n is indifferent to the mate: a point of noise. t-world-p is not --
it discriminates strongly on the new field, and it moves *less* when a
squadmate is shooting the same foe. It learned to read the field and then
chose the opposite tactic to the one the field was added for: with a second
bow on the target it stands and adds its own damage rather than playing
bait.

That is a defensible choice on the reward it has. Damage dealt is paid for,
and two bows kill faster than one bow and a decoy; the run's losses fell by
a third at the same time. The bait play is not free either -- the body that
keeps walking deals nothing for as long as it keeps walking. If it is wanted
it has to be made worth more, and protocol 17 already has the mechanism: a
body that should be bait is dealt a survive-weighted pair, which is the
motive layer saying what the body is *for* without masking anything. That
is a rule to write, not a training failure.

**And the interleave was too thin.** Two labs of eight on the arena did not
hold the duel play. Every bar fell except the two the run was about:

| bar (of 1500) | t-world-m | t-world-p |
|---|---:|---:|
| Archer | 745 | **739** |
| OpenArcher | 724 | **706** |
| OpenDumpInt | 65 | 85 |
| OpenAll | 1105 | 835 |
| OpenDumpDex | 1121 | 898 |
| Halberd | 1002 | 772 |
| OpenHalberd | 993 | 751 |
| Mage | 992 | 559 |
| MageStr | 905 | 634 |
| OpenMageStr | 943 | 571 |
| MedMage | 889 | 607 |
| OpenMace | 909 | 641 |
| OpenDumpStr | 953 | 539 |
| OpenSword | 621 | 473 |

The archer bars held and everything else gave up between a seventh and
two fifths.

**It is not the ratio, and it is not this run.** The even split was tried
next -- t-world-q, 80M more from t-world-p with four labs each -- and it
did not bring them back. Then the checkpoint between, t-world-n (40M at
four and four), which had never been scored on the duels, was scored:

| bar (of 1500) | t-world-m | t-world-n | t-world-p | t-world-q |
|---|---:|---:|---:|---:|
| | 20M mixed 4+4 | +40M mixed 4+4 | +80M world 6+2 | +80M mixed 4+4 |
| Mage | 992 | 581 | 559 | 609 |
| Halberd | 1002 | 819 | 772 | 758 |
| OpenAll | 1105 | 832 | 835 | 878 |
| OpenDumpStr | 953 | 595 | 539 | 591 |
| the four | 4052 | 2827 | 2705 | 2836 |

The whole fall happened between t-world-m and t-world-n, on an even split.
The three runs after it, 160M steps across two very different ratios, move
the four bars by four per cent in either direction. That is not runaway
forgetting to be cured by more arena; it is a plateau -- the level a net
of this size settles at when it has to serve the arena and the world at
once. t-world-m's higher bars were the tail of its arena-heavy lineage,
not a level it could have held.

Which makes capacity the indicated next experiment rather than the diet.
The note after the mixed run said a wider net was the second lever "only
if a longer mixed run plateaus". It has plateaued.

**And the capacity was the constraint.** t-world-w is 256 by 256 --
265,278 parameters against 99,902 -- warm-started from t-world-q and given
the same 80M steps on the same even split. It needed a fix to `grow`
first: zero-filling is right for a new observation field and fatal for a
new hidden unit, which gets no gradient through weights that are zero at
both ends and is dead for good. New hidden entries now take noise at a
tenth of the checkpoint's own weight scale (`--grow-width-noise`), new
inputs and new actions still take zero, and the widened net opens training
at the win rate it left off at.

| the fourteen, by group | t-world-m | t-world-q | t-world-w |
|---|---:|---:|---:|
| casters (Mage, MedMage, MageStr, OpenMageStr) | 3729 | 2335 | **2886** |
| melee (Halberd, OpenHalberd, OpenAll, OpenSword, OpenMace) | 4630 | 3623 | 3586 |
| bows (Archer, OpenArcher) | 1469 | 1511 | 1535 |
| all fourteen | 11967 | 9014 | **9701** |

Twice the parameters buys back 23% of everything the diet cost, and
essentially all of it is the casters: +551 on the four mage bars, -37 on
the five melee ones, +24 on the two bows. That is the shape of a capacity
limit and not of forgetting. Spell play is the most intricate thing the
policy does, so it is the first thing squeezed out of a hundred thousand
parameters and the first thing back at two hundred and sixty-five.

The wide net also **stalls less**: 5,942 timeouts across the fourteen
against 6,895, down 14%, winning more and losing more. Stand-offs are the
live shard's disease, so that is the number to watch in the world round.

On the archer shapes the two widths are a wash -- 411 W / 200 L against
416 W / 211 L, and the cell the complaint was about is 42 losses against
46, both a long way from t-world-p's 8. Capacity did not buy the archer
work back; the world-heavy diet is still what bought it.

**And the archer work is a wash between the two.** t-world-q against
t-world-p on the skirmish batch, one round, argmax: 408 W / 203 L against
399 W / 194 L. Per shape they trade -- t-world-q is better against a
scripted four and against two ettins, t-world-p much better in the cell
the whole thing was about, a party with bows against three heavy
creatures (8 losses against 45). The even split bought a little of the
arena back and gave back most of that one cell. Neither is clearly the
better archer; t-world-p is the better one where the complaint was.

**The world round**, eight minutes on fresh copies, all three nets in one
round, t-world-p on two labs and the others on one:

| with the scaffold | real fights | blows | stand-offs | real fights a lab |
|---|---:|---:|---:|---:|
| t-world-c | 55% | 9.9 | 18% | 139 |
| t-world-n | 52% | 9.2 | 26% | 181 |
| t-world-p | 48% | 8.7 | 35% | 235 |

| the net alone | real fights | blows | stand-offs |
|---|---:|---:|---:|
| t-world-n | 37% | 6.9 | 34% |
| t-world-p | 34% | 5.2 | 41% |
| t-world-c | 33% | 4.2 | 47% |

Two things at once, and they point opposite ways. By rate t-world-c is
still the best under the scaffold -- more of its fights are real and far
fewer are stand-offs -- and that is the arm pub57 runs. By volume
t-world-p opens nearly twice as many fights a lab and so delivers *more*
real fighting in the same eight minutes (235 against 139), at the price of
standing off in a larger share of them. It is also the only arm trained
with the masks off throughout, which is why the scaffold does less for it
than for t-world-c.

On the metric the shard is tuned for, t-world-c keeps the shard. The
archer work reaches the live world through the compulsion fix, which is
policy-independent and already there. t-world-p is the base for the next
run, not the shard's net.

A second round ten days' virtual time later, with t-world-q in place of
t-world-p and ten-minute windows, says the same thing more sharply:

| with the scaffold | real fights | blows | stand-offs | fights a lab |
|---|---:|---:|---:|---:|
| t-world-c | 55% | 10.3 | 23% | 348 |
| t-world-n | 51% | 8.8 | 28% | 431 |
| t-world-q | 42% | 7.1 | 42% | 776 |

The more world training a net has, the more fights it opens and the fewer
of them it finishes. t-world-q delivers the most real fighting in absolute
terms (328 real fights a lab against 191) and four times the stand-offs
(325 a lab against 80). On a shard somebody is watching, four times the
stand-offs is the number that decides it. **t-world-c stays on pub57**;
nothing measured tonight displaces it.

A third round, the wide net against the incumbent with two labs an arm,
says it again and shows why:

| | real fights | blows | stand-offs |
|---|---:|---:|---:|
| t-world-c + scaffold | 55% | 9.4 | 27% |
| t-world-w + scaffold | 49% | 8.1 | 42% |
| t-world-c alone | 34% | 4.4 | 52% |
| t-world-w alone | 34% | 4.5 | **46%** |

*Alone* the wide net is the incumbent's equal on real fights and better on
stand-offs, which is what the arena's 14% fewer timeouts promised. *Under
the scaffold* it is well behind. Every world run so far was trained with
the masks off, and the shard runs with them on: the scaffold and heavy
world training are substitutes, and a net that has learned to engage
without the scaffold does not get more out of it -- it gets in its way.

That is the experiment to run, and it had not been run: train in the
configuration the net is deployed in. `skirmish.sh` now takes `WEIGHT` and
`COMPEL` for the world labs, and t-world-s is that run -- the wide net,
80M more steps, four arena labs and four world labs with the motive weight
at four and the compulsion on.

**It did not work.** t-world-s against the incumbent, two labs an arm:

| | real fights | blows | stand-offs |
|---|---:|---:|---:|
| t-world-c + scaffold | 54% | 9.7 | 25% |
| t-world-s + scaffold | 44% | 7.1 | 40% |
| t-world-c alone | 33% | 4.2 | 49% |
| t-world-s alone | 32% | 4.3 | 51% |

Trained in the deployed configuration for 80M steps, it reads where every
other world-heavy net reads under the scaffold, and it lost the edge alone
that t-world-w had. The scaffold is not the variable; that hypothesis is
dead.

**What the variable looks like instead.** Every arm ever put on fresh
copies under the scaffold, against how crowded the world it trained in
was:

| net | packs in its training world | real fights | stand-offs |
|---|---:|---:|---:|
| t-world-c | (a 4M fine-tune, eight) | 54-55% | 18-27% |
| t-world-n | eight | 51-52% | 26-28% |
| t-world-p | sixteen | 48% | 35% |
| t-world-w | sixteen | 49% | 42% |
| t-world-s | sixteen | 44% | 40% |
| t-world-q | sixteen | 42% | 42% |

The sixteen packs went into `skirmish.sh` to make archer shapes common
enough to learn from, and every net trained since is worse in the world by
rate, in order. A net taught where enemies are always at hand may learn to
open fights it has no need to finish, and then meet a sparser world. That
is the next test and it is a clean one: the same recipe at the live
shard's own eight. Nothing else distinguishes t-world-n from the four
after it.
