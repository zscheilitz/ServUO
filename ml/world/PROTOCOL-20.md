# Protocol 20: a heal for the ally the net names, and the day's pathing

Protocol 19 (PROTOCOL-19.md) gave the policy three heal-ally verbs that
picked the worst-hurt ally for it. The user wanted the net free to choose
whom -- "perhaps a verb for each ally observation slot" -- and it is not
too costly: nine verbs on a head of sixty-four. That is protocol 20, and
the same day (2026-09-29) brought the Terathan keep's ophidians, which
turned into the combat pathing work below.

## The slot verbs (64-72)

`cast_heal_ally{0,1,2}`, `cast_greater_heal_ally{0,1,2}`,
`cast_cure_ally{0,1,2}`: the same three spells on ally slot 0, 1 or 2 --
the three nearest allies exactly as the observation orders them
(`ally{k}_*`, `RlAgent.SortedAllies`, one ordering for the fields and the
verbs). Legal with the slot filled, in spell reach and sight, and the mana
(`SlotAlly`). Protocol 19's three worst-hurt verbs stay at 61-63, so a
checkpoint's trained rows keep their meaning and the new nine are appended
at the prior; the net has the shortcut and the choice. A held slot cast
lands on the slot's occupant at release (`m_AllySlot`).

Three fields appended (234 -> 237): `ally{k}_poisoned`, so a cure on a
slot knows which slot. 237 x 73.

## The measurement of protocol 19 that decided where to start

Stage A (`t-world-19a`, 80M from the incumbent) exported 05:43; stage B
(`t-world-19b`, 80M from 19a) at 10:57. 19b against the incumbent on fresh
world copies, two labs an arm, ten minutes:

    19b + scaffold   49% real fights   9.9 blows   32% stand-offs   (980 fights)
    c   + scaffold   53%              10.5         21%              (556)
    19b alone        34%               5.7         46%              (799)
    c   alone        34%               4.3         51%              (891)

Even in the world; and the four duel bars: Mage 814 W, OpenDumpStr 765,
OpenAll 919 (all a little up on the wide net's), **Halberd 296 W 529 L
675 T**, where every world-diet net before it made 717-825. A control on
one build settled whose fault: the incumbent's Halberd 561 W 265 L 306 D
(48%) against 19b's 190 W 377 L 395 D and 87 escapes (18%) on the same
labs and the same code. The ledger diet lost the halberd duels. So 19b
does not go to the shard, and the protocol 20 chain starts from the
incumbent, with three arena labs instead of two to hold the duels; the
ledger, the deal and the regions stay.

## The pathing (the same day)

The user: "ophidian meleers are stuck below a ledge getting killed by a
terathan mage, when there are stairs nearby. We need to make sure the
good pathfinder is called in combat, and that it understands stairs."

**What combat used.** The core `MovementPath` -- FastAStar with a 38-tile
box centred *between* the two bodies -- and, when it found nothing, a
straight step toward the foe. The walk grid's planner (Custom/Pathing) is
built to `NetWidth=5120`: the Lost Lands, the keep included, have none.

**The scene** (found with the new console verbs `spot x,y [r]` and `path
x,y x2,y2 [margin budget]`): the keep's floor is a sunken court at z -15,
the rim at 0, the way up a wooden ladder at 5169,1567. The ladder is
climbable: from the floor to its top the core pathfinder finds 16 steps
and RlPath 13. The bodies had a path. What kept them at the wall was the
**greedy step**: the approach took a straight step toward the foe first
whenever it was in sight and the ground allowed, which on open floor
succeeds every tick -- to the foot of the wall; the plan led a tile
toward the ladder; the straight step pulled a tile back.

**What changed, in order:**

1. `RlPath` (Scripts/Custom/Combat/RlPath.cs): a wider search over the
   same movement rule (`CheckMovement`, so slopes and stairs are legal
   where the game says and drops are one-way), box = both bodies + 48,
   budget 4,000 expansions, goal "adjacent on the same level". Called when
   the core one fails, rationed (2 s; 6 s after its own failure); its plan
   is a *detour* kept until the foe has moved three tiles. About 8 us an
   expansion on pub57.
2. **Flee when out of reach and under fire** (`RlWorldFight.GiveUp`): a
   body that cannot reach a ranged foe that has it in sight and within
   twelve is forced into the scripted Flee (0/1) for the give-up time
   before it is released, logged "cannot reach ... and is under fire;
   fleeing". Before, it was handed back to its own mind on the spot, which
   had no path either.
3. **The plan before the straight step** (`RlAgent.Approach`) -- the keep
   fix proper.
4. **No greedy steps anywhere** (the user: "they only seem to cause dumb
   behavior"): the approach follows its plan or stands; `ShortPath.Step`
   (the packs' and the rangers' walker) plans -- the core path, RlPath's,
   the global route's next waypoint -- and never steps straight nor falls
   to `MoveTo`; a refused step drops the plan and the next tick re-plans.
   With the plan first, its staleness became the aim, so a core plan is
   now re-made the moment the foe has left the tile it was aimed at (a
   detour keeps its three tiles). The halberd control above was run on
   the plan-first build and the incumbent still made 48%; `launch20.sh`
   re-runs it on the no-greedy build before the chain starts.
5. **Pack followers hurry** (`RlPacks.Follow`, `CatchingUp`): more than
   four tiles behind the leader, the run stride, the leg at the run, the
   step at twice the cadence; walking again once close. A follower at the
   leader's pace kept whatever gap it started with, and the pack bunched
   at the follow range. The economy crews (`EconParty`, the other
   thread's) bunch by design -- the leader waits only when stragglers are
   more than `PartySpread=20` behind -- and are not touched here.
6. **The walk grid, directed** (Custom/Pathing/WalkGrid.cs, FileVersion
   4). The HPA planner was already directed at both levels (per-tile step
   masks; portals carry AtoB/BtoA). The walk grid's cell pieces were floods
   that joined two tiles when a step was legal EITHER way, and its
   whole-grid pieces a union the same way; now a cell's pieces are its
   strongly connected sets under the step rule (Tarjan), a legal step
   between two pieces of one cell is an edge in direction `SameCell`
   (one-way by construction), and the whole-grid pieces are strongly
   connected too. Rebuilt on pub57 in 78 s: 334,577 nodes (334,013),
   2,312,207 edges, 2,996 pieces (2,639), the largest 76.5% of the world
   (76.7%) -- the mainland intact, three hundred roofs and ledges now
   their own pieces, which is what a route and `walk penned` both mean.

**What the spot the fight log pointed at turned out to be:** the other
cluster of ophidian deaths (5263-5280 x 1687-1702) is a plateau's foot.
Replaying the land rule offline (a step may climb at most two above the
tile's top corner) from there reaches 11,246 tiles and not one of the
plateau's 168; the shard agrees (19,156 tiles flooded at margin 200, no
route). The stone stairs at 5250,1612 and the keep are reachable, by a
300-step route west over the river. That perch is a caster's, and (2) is
the answer there.

## The run

`launch20.sh` (2026-09-29 11:37): the fleet in the stage-A layout, the
halberd control on lab1, the smoke on the world labs, then `stage20.sh`:
`t-world-20a` from the incumbent, `t-world-20b` from 20a, 80M each, three
arena labs, five regions a stage rotated; then the bars and the round.
It landed 2026-09-29 23:58 (stage A exported 17:37, B 23:31; about
4,000 agent-steps/s all day, against 5,900 at the start -- the three arena
labs' mob batch is the slower diet).

**The duel bars, both on the no-greedy build** (the incumbent re-scored at
00:27 the next morning, since a tree sync moves the bar):

    bar (of 1500)   t-world-c            t-world-20b          19b (plan-first build)
    Mage            831 W  515 L  150 T  544 W  644 L  312 T  814
    Halberd         807 W  303 L  390 T  482 W  458 L  560 T  296
    OpenAll        1039 W  162 L  299 T  918 W  304 L  278 T  919
    OpenDumpStr     403 W  687 L  408 T  590 W  741 L  169 T  765
    the four       3080                 2534                 2794

The build is not at fault (the incumbent reads as it did on 09-27: 810,
992, 1021, 412). 20b lost the Mage and the Halberd by three hundred each
and drew more than it won with the halberd: 54% draws on lab2's endings,
against melee opponents above all (fencer 73, katana 69, poisoner 70 of a
hundred). A mage bot of 20b's dies to every ranged template (bowman 0 W
100 L, archer 1, tankmage 3). The dump-strength body is the one bar the
ledger diet improves, both times.

**The fresh-world round** (10 min, two labs an arm, 23:48-23:58): 20b with
the scaffold 43% real fights, 8.3 blows, 37% stand-offs (1,071 fights)
against the incumbent's 49%, 10.2, 26% (623); alone 33% / 6.1 against 32%
/ 4.6. Even, as 19b was.

**The heal axis, which the protocol was for.** No decision log on a live
shard, but `[rlworld fights` prints every driven body's hp and last verb,
so the rosters of the four h5 labs were polled every two seconds for
eight minutes, 20b and the incumbent side by side on the same worlds
(scratch roster_poll2.sh / roster_analyse.py, to be copied here):

                          20b+scaffold  c+scaffold  20b alone  c alone
    samples               4460          4606        6142       6518
    self heal/cure casts  11            29          13         24
      at >= 95% hp        3             12          4          10
    ally-heal casts       2             0           7          0

That read as a third of the wasted heals, and it is noise: 3 against 12
events. The measure is the trace (stage C's first step, 47,433 decisions
of 20b on a world lab, the six-pair deal, skill 10), and it reads the
other way -- self-heals on a whole body are 0.55% of 20b's decisions
against 0.25% of the grown incumbent's (smoke20), worse at every mid
pair (0.7/0.3: 0.44% against 0.00%; 0.2/0.8: 1.84% against 0.23%; only
0/1 even, 1.00% against 1.03%; selfheal_bypair.py). Greater heal on a
whole self is a third of 20b's greater heals, where the incumbent's copy
cast none. The ally verbs: 0.5% of decisions, 80% of the slot heals on a
whole ally, the rate of the leftover prior and not a choice; with an ally
hurt and itself at 80%+, 1.28% ally-heals against 0.36% self-heals, a
lean, not a habit. Cure self 4% poisoned, both nets. The
live baseline on pub57 before this (the incumbent, 13 minutes, 5,546
samples): 35 self-casts, 26 of them at 95%+, nearly all the pack humans;
greater heal never on a whole body, so what reads as "spamming gheal" is
the cheap Heal and an unpoisoned Cure (96% of the incumbent's cures in the
smoke trace were cast unpoisoned), cast three to five decisions running
under the "recover" tag.

**Reading.** The ledger does what it says at the terminals (fewer wasted
casts) and does not teach the ally heal in 160M steps: an ally's survival
pays only through FallenShare on a win, which is sparse, and the twelve
new verbs soak exploration meanwhile. And the duel bars fall because
nothing in the chain trains a duel: the arena labs run WorldA (the
templates against mobs, and parties), the world labs teach stand-offs, and
the duel skill is the ancestor's (t-party-d), eroding with every ledger
stage (2 arena labs: 296; 3: 482; the incumbent, 4M from a duel-trained
net: 807).

**Not deployed.**

## Stage C: the duel recovery (t-world-20c, 2026-09-30 00:33-03:43)

40M from 20b (stage20c.sh): four arena labs, two on WorldA and two on
the duel batch Multi18Mixed (p20.sh takes `ARENA_BATCHES="3:... 4:..."`
now), Britain, Vesper, Minoc, Cove; 4,458 agent-steps/s. Then the four
bars and the round, the same way:

    bar (of 1500)   t-world-c            t-world-20b          t-world-20c
    Mage            831 W  515 L  150 T  544 W  644 L  312 T  855 W  435 L  210 T
    Halberd         807 W  303 L  390 T  482 W  458 L  560 T  660 W  247 L  593 T
    OpenAll        1039 W  162 L  299 T  918 W  304 L  278 T 1095 W  151 L  254 T
    OpenDumpStr     403 W  687 L  408 T  590 W  741 L  169 T  872 W  460 L  168 T
    the four       3080                 2534                 3482

The duel batch beside the world one brings the bars back and past the
incumbent on three of four, the dump-strength body by four hundred. The
halberd is the one that does not come back, and its shape is the world's:
660 wins with 593 draws, two thirds of the melee duels drawn (fencer 26 W
6 L 68 T, katana 28/6/66, poisoner 18/13/69, tankmage 13/24/63), and in
55% of the draws both bodies still whole at the clock -- a halberd that
will not close on a fencer. The round (03:32-03:42): 20c with the
scaffold 42% real fights, 7.9 blows, 40% stand-offs (891 fights) against
the incumbent's 48%, 9.7, 31% (560); alone 31% / 5.7 against 36% / 5.5.
The stand-off share is the world diet's, and it is the metric the shard
is tuned on (PROTOCOL-18).

**The heal axis got worse.** 47,279 decisions of 20c on lab5: self-heals
460, 73% cast on a whole body (greater heal 223, 77%); on whole bodies
1.23% of decisions against 20b's 0.55% and the incumbent's 0.25%, and
3.20% for the survive-only pair. The ally verbs 0.21%, the prior decaying.
A cast on a whole body could be the T2A precast -- hold the cursor,
release when hit, the case the user wants left open -- so precast_check.py
follows each such cast for eight decisions: held (a hold_cast after) 19%,
released or landed still whole 67%, released hurt 0 of 338; the incumbent's
copy 3% held, 76% landed whole, 1 of 76 hurt. They are not precasts. The
duel batch is where it comes from: a mage's own duels are self-play
against a net that precasts, and a greater heal at full health is cheap
there.

**Not deployed either.** Three findings to carry:

1. The bars need a duel batch in the fleet; WorldA alone loses them at a
   hundred a stage. `ARENA_BATCHES` stays.
2. The ledger does not teach the ally heal, and nothing in the reward
   tells a whole body a heal is wasted: the death cost and the win are too
   far from the cast, and the time cost is the same for a hold. Two terms
   to put to the user, both reward and not mask: a heal that restores hit
   points to an ally credited like damage dealt (2 x survive x restored /
   the ally's max), and the mana of a heal that restored nothing charged
   as a small step cost. The option stays open (a held cursor costs
   nothing until it lands whole).
3. The stand-off share is the world diet's own and rises with every
   world stage under the ledger; the shard's metric reads it first.

The scripts: roster_poll.sh / roster_poll2.sh / roster_analyse.py (the
live sample), selfheal_check.py, selfheal_bypair.py, precast_check.py
(the trace readouts), bar-one.sh (one bar of one policy on one lab),
stage20c.sh, trace20c.sh, bars-c.sh (the incumbent's bars on a build).

## Stage D: the heal credit (t-world-20d, 2026-10-01)

The user, on the findings above: "yes we can try crediting ally/self heals
like damage dealt to enemies, survive-weighted, only for hp that were
actually missing." `RlHeals` (Scripts/Custom/Combat/RlHeals.cs): the
policy's heals are `RlHealSpell` and `RlGreaterHealSpell` (`SpellFor`),
the stock spells with a cursor of their own that reads the target's hit
points before and after the spell's Target runs -- the one place every
landing passes, whichever body cast it and however the cursor was
answered. (The first draft bracketed the cursor invoke in the two bodies
instead, which put two lines in LabBot.cs, another thread's file; it was
backed out the same evening and the subclass took its place. 20d trained
on the draft's build: the same number read at the same moment.) The game
caps a heal at the target's maximum before
applying it, so only missing hit points count and a heal on a whole ally
pays nothing; the share restored (of the ally's maximum) is paid in
`Accrue` as `ShapingScale x 2 x survive x share`, exactly as damage dealt
is paid on the kill half. A self-heal is not credited there: it is already
in the health differential (hit points rising read as negative damage
taken), and crediting it again would pay twice. No field or verb changes,
so no protocol bump; `[rlworld status` prints the credit's counters.

The smoke (smoke-hc.sh, 18:24-18:37): the stage-C fleet from the tree,
60k steps from 20c, a trace on lab5. The shard side: 538 beneficial
cursors landed on another body over the four world labs, 131 restored
something, 14.7 max-shares credited, no exceptions. The trace
(healcredit_check.py, the reward over the four decisions after an ally
cast): hurt ally +0.226 (n 19), whole ally +0.137 (86), any other
decision +0.018; on 20c's own trace before the credit the same read
+0.097, -0.000 and +0.033. Stage D (stage20d.sh): 40M from 20c with the
credit on the stage-C fleet (two duel labs, four regions), then a trace,
the bars and the round. It landed 21:29 (4,788 agent-steps/s).

    bar (of 1500)   t-world-c            t-world-20c          t-world-20d
    Mage            831 W  515 L  150 T  855 W  435 L  210 T  842 W  387 L  270 T
    Halberd         807 W  303 L  390 T  660 W  247 L  593 T  747 W  324 L  429 T
    OpenAll        1039 W  162 L  299 T 1095 W  151 L  254 T 1152 W  121 L  227 T
    OpenDumpStr     403 W  687 L  408 T  872 W  460 L  168 T  756 W  454 L  290 T
    the four       3080                 3482                 3497

The best four yet; the halberd within sixty wins of the incumbent (the
melee draws down from two thirds to a half: fencer 41 W 10 L 49 T, katana
52/3/45). The round (21:19-21:29): 20d with the scaffold 46% real fights,
8.9 blows, 35% stand-offs over 1,216 fights, against the incumbent's 53%,
10.2, 31% over 579; alone 35% / 6.3 / 45% against 34% / 5.2 / 51%. The
ratio reads seven points lower and the absolute action twice as high:
556 real fights to 308, 1,290 bodies fallen to 690, ophidians v terathans
115 fights to 65 at the same blows and deaths a fight. Every ledger-era
net has driven a busier world (20b 1,071 fights, 20c 891); the ratio is
diluted by the prey fights that come with the pace.

**The heal axis.** The trace (35,339 decisions): the ally verbs on 0.32%
of decisions (20c: 0.21%), 84% naming the worst-hurt slot, and where the
survive half weighs they are a habit now -- with an ally hurt, 3.4% of
decisions at 0/1 (20c 0.45%), 1.2% at 0.3/0.7, 0.8% at 0.7/0.3 (20c
0.00%). The credit lands: the four decisions after a heal on a hurt ally
are positive 45% of the time against 17% after any other decision (the
mean +0.02, the fight's other terms over it). The self-heal waste is
where the credit cannot reach: self-heals on a whole body 0.80% of
decisions (20c 1.23%, 20b 0.55%, the incumbent 0.25%), 65% of whole-body
casts landed whole, one released hurt. A heal that restores nothing pays
nothing and costs nothing, so the duel diet keeps teaching it.

**The comparator was wrong.** The "incumbent" column in the trace
readouts above (0.25% of whole-body decisions, 0.00% at the hostiles'
pair) is smoke20's net: the incumbent grown and trained 60k steps with
twelve verbs at logit 9, and that is not the incumbent -- the live
incumbent on pub57 cast 26 whole-body heals in 5,546 roster samples, which
a net at 0.00% cannot. The traces compare 20b, 20c and 20d among
themselves; against the incumbent the fair reading is the same-world
roster poll, 198-200 polls an arm on the h5 labs at 21:31:

                          20d+scaffold  c+scaffold  20d alone  c alone
    samples               5134          4410        6148       8196
    self heal/cure casts  12            29          28         65
      at >= 95% hp        2             19          7          46
    ally-heal casts       7             0           14         0

A third to a sixth of the incumbent's wasted casts, as the 20b poll read
too (3 against 12). A clean incumbent trace -- grown with zero training
steps -- is to be taken for the record.

**Deployed.** The user, 2026-10-01 21:50: the scripted duel bars are not
to be weighed heavily ("scripts are not necessarily very capable or
accurate models of players ... maybe not a good use of model capacity"),
and 20d goes to the shard; the mana charge is left out ("shouldn't that
be adequately penalized by the opportunity cost to do damage/healing
later in the fight?") -- in the trace, casters are below a fifth of
their mana on 45% of their decisions and end a quarter of their fights
there, so the cost is real, though the whole-body casts are made at 63%
mana where it is far off. The deploy at 22:00 took the shard down for twelve minutes: the tree
did not compile at that minute (the Economy thread mid-edit), a failed
build leaves the scratch folder's old dll behind, the script's bare
existence check installed a 09-29 dll without `CedarBoard`, and the
world load stopped at its "delete all of those types? (y/n)" prompt --
with stdin redirected the process sat alive at "press return". Killed
by pid; the script now deletes the scratch dll before the build and
refuses one older than the build, and tolerates a down shard. The tree
compiled again at 22:09; pub57 restarted on 20d at 22:12:24 with a
fresh build. The re-smoke of the subclass build read as the draft's
(580 heals landed on another body over four labs, 173 restored
something, no exceptions). Next: the wider net (stage W, 256 x 256 from
20d by grow, one duel lab).

**The live before/after** (roster_poll.sh 300 on pub57, the same method
both days): the incumbent on 09-29, 5,546 samples, 35 self heal/cure
casts, 26 on a whole body; 20d on 10-01 22:14-22:27, 4,766 samples, 12
self-casts, 2 on a whole body; 64 heals landed on an ally in fifteen
minutes, 37 restored something. One thirteenth of the waste, and the
companions healed. The clean incumbent (c-grown: t-world-c grown to
237 x 73 with `--steps 0`, 56k decisions on lab5) reads 0.42% whole-body
self-heals untilted against 20d's 0.80%, and at the hostiles' pair 0.10%
against 0.56% -- the lab trace (no scaffold) and the live shard (the
scaffold on) disagree in direction; the live number is what the user
sees, and the press compulsion is the likely difference (it masks hold
and lifts approach and the harmful casts by four in the out-of-reach
states where the incumbent healed). A trace on a scaffold lab would
settle it. The cure verbs, self and ally, still fire on nothing
poisoned: a cure restores no hit points, so the credit never pays it.

## Stage W: the wider net (t-world-20w, 2026-10-01 22:14 - 10-02 04:01)

The user asked about larger models; protocol 18's t-world-w (256 x 256
from t-world-q) had bought back a quarter of what the world diet cost on
the arena, nearly all of it spell play. 20w: 20d widened to 256 x 256 by
`grow` (30k noised entries in the first layer, the function kept), 80M
on four arena labs with ONE on the duel batch (the user: "scripts ...
maybe not a good use of model capacity"), four regions, the heal credit
on; 4,473 agent-steps/s.

    bar (of 1500)   t-world-20d          t-world-20w
    Mage            842 W  387 L  270 T  638 W  359 L  503 T
    Halberd         747 W  324 L  429 T  620 W  344 L  535 T
    OpenAll        1152 W  121 L  227 T  919 W  229 L  352 T
    OpenDumpStr     756 W  454 L  290 T  665 W  369 L  465 T
    the four       3497                 2842

Every bar down, the draws up by two hundred each. The round against
20d (03:51-04:01): with the scaffold 42% real fights, 9.0 blows, 44%
stand-offs against 47%, 8.9, 43%; alone 34% / 7.1 against 30% / 7.2 --
even. The training curve: the last two hundred lines average the same
win-ish as 20d's (0.37 against 0.37), with deeper dips (0.23 at 46M,
0.24 at 69M).

**What the wider net did with the credit:** it heals more, not better.
The ally verbs on 1.32% of decisions (20d 0.32%), 91% of the slot heals
on a whole ally, 400 of 613 ally casts with no ally hurt at all;
self-heals on a whole body 1.01% of decisions (20d 0.80%), 75% of the
self-heals cast whole, 75% of those landed whole. With an ally hurt and
itself at 80%+ it does the right thing (3.0% ally-heals, 0.15%
self-heals) -- but it also casts into whole allies at the same rate. A
heal that restores nothing pays nothing and costs nothing, and the
credit's expectation over all heals is positive, so more capacity
learned "heal often"; the opportunity cost the user counted on
(casters below a fifth of their mana on 45% of their decisions) did not
make it discriminate in 80M steps.

**Not deployed; 20d keeps the shard.** Three things for the user: (1)
the mana charge is back on the table with evidence -- the cost of a
heal that restored nothing is what makes the credit a discrimination
and not a bias toward casting; (2) a cure that removed poison deserves
the same small credit, or the cure verbs stay at the prior's residue;
(3) width did not pay here as it did in protocol 18 -- that run widened
a net starved of arena, this one widened a net whose diet is the issue.

## Stage E: the cure credit (t-world-20e, 2026-10-02 11:41 - 21:45)

The user on the heal credit's zero for a whole target: "that should
encourage other better rewarded actions like nukes" -- it would where a
nuke is legal, and 71% of the incumbent's whole-body heals were cast
with the foe out of sight, where the alternative is hold at the same
zero. And: "Cure can be credited a few ticks of the poison's DoT?" So
`RlCureSpell` (SpellFor 31/63/70-72) lands through `RlHeals.Cure`: a
cure that removed a poison pays three ticks of that poison's damage on
that body (the pre-AOS PoisonImpl's own formula: 1 + hits x scalar,
floored at the level's minimum, capped at 26) as a share of its
maximum, on the survive half; self and ally both, since averted damage
is not in the health differential; nothing for a cure on an unpoisoned
body or a failed roll. The smoke (11:28-11:41): 110 cures landed on
four labs, 1 cured -- poison is rare in these worlds -- no exceptions.

Stage E: 40M from 20d on the stage-D fleet (two duel labs, four
regions). It ran at 1,200 agent-steps/s, a quarter of the usual, under
another thread's pathlab shard (1,300 CPU-minutes over the day), so
nine and a half hours; its own 240-s trace caught 5k decisions and was
re-done as a pair, 20e and 20d side by side on two Britain labs for ten
minutes (trace-pair.sh, 26k and 28k decisions), and the halberd bar as
a pair too (bar-pair.sh, both at once on two arena labs, the box at
14%):

    bar (of 1500)   t-world-20d          t-world-20e          20d, 10-01 for reference
    Mage            --                   744 W  351 L  405 T  842 W  387 L  270 T
    OpenAll         --                   1087 W   72 L  341 T 1152 W  121 L  227 T
    OpenDumpStr     --                   700 W  426 L  374 T  756 W  454 L  290 T
    Halberd (pair)  758 W  305 L  437 T  545 W  223 L  732 T  747 W  324 L  429 T

The paired halberd settles that the load was not the cause: 20d reads
as it did (758 against 747) while 20e draws half its duels (fencer 78,
katana 87, poisoner 83 of a hundred). The round against 20d (21:34):
scaffold 44% real / 36% stand-offs (250 fights) against 41% / 33%
(120); alone 33% / 45% against 33% / 40% -- even.

**The heal axis, side by side (per cent of decisions):**

                                        20e      20d
    ally heals, all                     0.64     0.54
    with an ally hurt, self 80%+: ally  1.37     0.65
                                  self  0.09     0.33
    self-heals, all                     0.48     0.61
    self-heals on a whole body          0.36     0.35
    greater heal self cast whole        20% of 45   11% of 75
    cures on an unpoisoned body         35 of 36    26 of 28
    after a hurt-ally heal: positive    44%      29%
    after a whole-ally heal: mean       -0.061   +0.139

Where an ally is hurt 20e heals it twice as often and itself a quarter
as often; the whole-body waste is unchanged; the cures are still cast
on nothing poisoned, since the credit pays only when poison is there
and it is there in one cure of thirty. A modest step on the one axis
the credits address, paid for with a halberd that will not close.

**Not deployed; 20d keeps the shard.** Three readings: (1) stage to
stage the duel bars swing by two hundred on the same diet (20c 660,
20d 747, 20e 545 on the halberd), so a forty-million stage cannot be
read as a step on the bars alone; (2) the cure credit cannot teach what
it never sees -- the regions carry little poison; a poison-heavy region
(the ophidian lands, scorpions, the poison spell in the arena) would be
the diet for it; (3) the cure credit is live on pub57 regardless (the
20:23 build), 117 cures landed and 5 cured in its first ninety minutes.
