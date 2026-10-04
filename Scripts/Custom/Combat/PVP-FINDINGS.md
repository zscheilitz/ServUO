# PvP findings

Measured with CombatLab on Felucca, 164-175 arenas, 60 fights concurrent. Every
number here comes from a CSV in `Logs/CombatLab/`; the batch files that produced
them are `Config/Pvp*.txt` and re-running one reproduces the table.

**Total: 1783 duels and gang fights across eight batches.**

## The ruleset these were measured under

| | |
|---|---|
| Skill cap | **700** total, 100 per skill (`PlayerCaps.cfg`) |
| Stat cap | **225** total, 125 per stat |
| Character creation | **400** skill points, 80 per skill, 8 skills max (`StartingSkills.cfg`) |
| Gear | exceptional iron and regular leather, player-made, no magic properties |
| Expansion | **EJ**, so `Core.AOS` is true |

Every `gm-*` build spends exactly 700 skill points and 225 stat points. Every
`noob-*` build spends exactly 400 and obeys the 80-per-skill and 8-skill limits.
That is enforced at registration rather than trusted -- see
[Guard rails](#the-guard-rails-earned-the-hard-way).

> **The expansion setting is a live design question, not a detail.** The shard is
> configured `EJ`, so the combat core is AOS. A T2A ruleset was the stated intent
> for this work, and the two differ in ways that silently delete whole T2A
> mechanics. Section [What AOS has already taken away](#7-what-aos-has-already-taken-away)
> lists them. Everything below is measured on the shard as it actually runs.

## 1. Resisting Spells decides elemental defence; armour only buys physical

Measured off live bots (`gear <template>`), not read off a table:

| build | suit | hp | phys | fire | cold | poison | energy |
|---|---|---:|---:|---:|---:|---:|---:|
| gm-katana | plate + shield | 100 | **51** | 40 | 40 | 40 | 40 |
| gm-halberd | plate, no shield | 100 | **48** | 40 | 40 | 40 | 40 |
| gm-archer | studded | 100 | **40** | 42 | 40 | 40 | 41 |
| gm-mage | leather | 62 | **40** | 42 | 40 | 40 | 40 |
| noob-swords | studded + wood shield | 85 | **33** | 45 | 39 | 39 | 45 |
| noob-mage | leather | 65 | **30** | 42 | 36 | 36 | 36 |
| fresh-swords | leather | 70 | **30** | 42 | 36 | 36 | 36 |

GM Resisting Spells imposes a floor of `skill/2 - 10` on all four elemental
resists -- exactly 40 at 100 skill, 30 at 80. Crafted armour cannot beat that
floor, so **every capped character has identical elemental defence regardless of
what they are wearing.** The suit moves one number: physical, over a 21-point
range from leather to plate-and-shield.

Three consequences, all confirmed later in this document:

- Magic damage is the great equaliser. A noob mage's energy bolt lands on a
  plate warrior at nearly the same value as on another noob.
- Thrown explosion potions, which do 100% fire damage
  ([BaseExplosionPotion.cs:181](../../Items/Consumables/BaseExplosionPotion.cs#L181)),
  are effectively armour-independent for the same reason.
- Physical resist is the only defensive return on strength, and plate needs
  **95 strength** -- which a 225-point stat bar can only afford by gutting
  dexterity. Nobody below the cap can wear it at all.

## 2. Class balance at 7x GM: the kryss is the outlier

720 duels, every build against every build in both directions, each playing its
own style. Win rate is over 60 duels as the side under test.

| build | win% | W/L/T | dps out | dps in | kill time |
|---|---:|---|---:|---:|---:|
| gm-poisoner | **80%** | 48/11/1 | 4.52 | 2.19 | 34s |
| gm-fencer | **77%** | 46/12/2 | 4.40 | 2.19 | 32s |
| gm-mage | 62% | 37/17/6 | 1.84 | 3.17 | 47s |
| gm-alchy | 62% | 37/19/4 | **6.92** | 3.14 | **22s** |
| gm-katana | 58% | 35/21/4 | 3.18 | 2.43 | 44s |
| gm-axe | 47% | 28/31/1 | 3.47 | 3.30 | 42s |
| gm-halberd | 43% | 26/31/3 | 2.79 | 3.48 | 53s |
| gm-macer | 38% | 23/33/4 | 2.68 | 3.19 | 50s |
| gm-medmage | 33% | 20/18/22 | 1.71 | 3.26 | 71s |
| gm-archer | **12%** | 7/41/12 | 0.89 | **5.81** | 42s |
| gm-turtle | 0% | 0/44/16 | 0.81 | 2.78 | -- |
| gm-tankmage | 0% | 0/45/15 | 0.99 | 3.22 | -- |

### Weapon speed beats everything else a weapon has

`gm-fencer` and `gm-katana` are the same build with one skill and one weapon
swapped -- kryss against katana. That is worth **19 points of win rate** and 38%
more damage per second. The heavy weapons go the other way: the halberd hits
hardest per swing and lands 43%, the war hammer 38%.

This is a T2A-authentic result, and it is large enough to be a problem: on a
700-point budget there is one correct weapon and it is the fastest one.

### Poisoning is worth almost nothing

`gm-poisoner` is `gm-fencer` with Poisoning instead of Wrestling and deadly
poison on the blade. Neither build uses Wrestling -- both are holding a kryss --
so the comparison is a clean 100 points of Poisoning against nothing:
**80% versus 77%, and 0.12 more damage per second.** Three points of win rate
for a seventh of the entire build budget.

### Archery is not viable player-versus-player

Seven wins in 60 duels, the lowest outgoing damage in the table and by a wide margin
the highest incoming. The mechanism is structural, not a tuning value: a bow
will not fire until the mover clock has been still for 250ms
([BaseRanged.OnSwing](../../Items/Equipment/Weapons/BaseRanged.cs)), and an
opposing player runs exactly as fast as the archer retreats. Against monsters
the same build is dominant -- it wins the kite matrix untouched -- because a
monster is capped at 400ms a step. Against a player it can never buy the
standing time it needs.

### Two builds that cannot win at all, for different reasons

**gm-turtle** is maximum sustain with bare hands: 0 wins, 44 losses, 16
timeouts, 0.81 damage per second out. This is the good kind of zero. It says
**player healing does not outrun player damage** -- the defensive ceiling is
reachable and is not a wall. If this build had been unkillable, every damage
number on the shard would have been the wrong thing to tune.

**gm-tankmage** is 0 for 60 and that number is honest, though it took two
rounds of controls to establish. Diagnostic (`group=diag-tm`):

| build | tactic | opponent | win% | dps out |
|---|---|---|---:|---:|
| gm-katana | duel-melee | gm-tankmage | 100% | 4.21 |
| gm-tankmage | duel-melee | gm-katana | 0% | 0.61 |
| gm-tankmage | duel-tankmage | gm-katana | 0% | 1.15 |
| gm-katana | duel-tankmage | gm-katana | 0% | **0.32** |

The last row is a control, not a result: `gm-katana` playing the tank mage
tactic collapses from 4.21 damage per second to 0.32, thirteenfold, because that
tactic spent every tick attempting a cast the build has no Magery for. That bug
is fixed. But the build loses as a pure warrior too, and takes 93 seconds to
kill, so the 0% is a property of the build.

*Why* it is that bad turns out to be section 6 rather than anything about
casting: `gm-tankmage` runs Dexterity 75, and 25 points of Dexterity is worth
more than 200 points of skill. The Meditation-in-plate problem is real but
secondary. The two have not been separated, and doing so is one batch.

## 3. Two fresh characters beat one capped one

275 gang fights. Gang is the side under test; a lone 7x GM warrior defends.
First size at which the gang wins:

| gang | 1 | 2 | 3 | 4 | 5 | 6 | breakpoint |
|---|---:|---:|---:|---:|---:|---:|---|
| noob-mage | 0% | **100%** | 100% | 100% | 100% | 100% | **2** |
| noob-alchy | -- | 40% | **100%** | 100% | -- | -- | **3** |
| noob-swords | 0% | 0% | 80% | **100%** | 100% | 100% | **4** |
| noob-poison | -- | 0% | 60% | **100%** | -- | -- | **4** |
| fresh-swords | -- | -- | 20% | **100%** | 100% | 100% | **4** |
| noob-archer | 0% | 0% | 0% | 40% | 60% | **100%** | **6** |
| noob-spread | -- | 0% | 0% | 0% | 60% | **100%** | **6** |

**Two 400-point mages kill a 700-point warrior, losing 0.2 of themselves doing
it.** Mages are twice as efficient as swordsmen and three times as efficient as
archers. The reason is finding 1: 80 Resisting Spells puts a noob at 36 energy
resist against a capped warrior's 40, so a noob's energy bolt is doing near-full
damage while a noob's katana is grinding against 51 physical.

### Breadth is punished hard

`noob-spread` is eight skills at 50 -- the widest allocation the creation gump
offers. It needs **six** bodies where the five-at-80 build needs **four**, and
it loses 1.8 members even when it wins. Fifty Magery cannot reach the sixth
circle and fifty Swordsmanship misses. The gump invites a build that is 50%
less efficient, and says nothing about it.

### Co-ordination is worth one body, at the margin

`noob-swords` with focus fire against without:

| size | focus | no focus |
|---:|---:|---:|
| 3 | 80% (1.8 dead) | 40% (2.4 dead) |
| 4 | 100% (0.6 dead) | 100% (0.8 dead) |
| 5 | 100% (0.8 dead) | 100% (0.6 dead) |

Focus fire doubles the win rate at three bodies and is irrelevant from four up.
A numbers advantage does its own co-ordinating once it is big enough.

### The stat bar is worth less than it looks

`fresh-swords` has 400 skill points and only the **80 stat points creation
actually grants**, in the leather that is all it can lift. It breaks even with
`noob-swords` -- 150 stat points and studded -- at four bodies. The 70 extra
stat points only matter at three (80% against 20%).

### No capped build is immune to four fresh characters

Four `noob-swords` against each archetype: **100% against all seven**, including
the maximum-sustain turtle and the archer that cannot be caught.

| defender | win% | gang deaths | kill time |
|---|---:|---:|---:|
| gm-poisoner | 100% | 1.0 | 24s |
| gm-katana | 100% | 0.6 | 24s |
| gm-mage | 100% | 0.4 | 47s |
| gm-archer | 100% | 0.2 | 40s |
| gm-turtle | 100% | 0.0 | 22s |
| gm-tankmage | 100% | 0.0 | 22s |
| gm-halberd | 100% | 0.0 | 16s |

The poisoned kryss is the only build that reliably takes someone with it.

## 4. Over 700 points: pets are the whole story

The cap is 700. Three systems let a player field more than that, and they are
features used as designed, not exploits. `borrowed_pts` is the peak skill total
fighting for a side that its budget never paid for.

### Taming: 300 points buys 400-500

| pet | borrowed | win% vs gm-katana |
|---|---:|---:|
| *(none -- control)* | 0 | **0%** |
| GreatHart | 155 | 0% |
| Bull | 192 | 0% |
| GrizzlyBear | 220 | 0% |
| PolarBear | 234 | 0% |
| Dragon | 428 | **40%** |
| WhiteWyrm | 533 | 0% |

A tamer with no pet loses every duel -- 300 points of Taming, Lore and
Veterinary are worth exactly zero on their own. With a dragon it fields ~430
borrowed points and goes to 40%.

Against the rest of the field, the same dragon tamer:

| opponent | win% | borrowed | kill time |
|---|---:|---:|---:|
| gm-halberd | **100%** | 404 | 10s |
| gm-mage | **100%** | 400 | 20s |
| gm-tankmage | **100%** | 400 | 9s |
| gm-turtle | **100%** | 416 | 13s |
| gm-archer | 60% | 416 | 63s |
| gm-katana | 40% | 416 | 28s |

So the honest summary is narrower than "tamers win": **a dragon tamer beats
everything except a fast-weapon warrior**, and the two builds that hold it off
are exactly the two at the top of the class table. The WhiteWyrm row at 533
borrowed points and 0% is a caution against reading the borrowed column as a
power level -- a bigger pet that fights worse is still worse.

Tamer against tamer, both with dragons, is 80% to the side under test and
resolves in 14 seconds: the owners have stopped being participants in their own
duel.

### Provocation cannot be used against players at all

A bard borrows nothing in PvP, and this is a hard code limit rather than a
tuning value. [Provocation.cs:98](../../Skills/Provocation.cs#L98) requires the
second target to be a `BaseCreature`:

```csharp
if (targeted is BaseCreature || (from is BaseCreature && ((BaseCreature)from).CanProvoke))
```

A `PlayerMobile` is not a `BaseCreature`, so the branch is skipped in silence --
no message, no failure, nothing happens. Measured: `gm-bard` wins 0 of 20 with
0 borrowed points, with and without a monster standing next to it to provoke.
**200 points of Musicianship and Provocation are worth nothing in PvP**, so the
bard is not an over-budget vector on this codebase.

### Summons: unresolved

Four attempts, four clean negatives, and I am recording where it stands rather
than guessing a fifth time. The summon tactic never produces a creature:
`borrowed_pts` is 0 in all 60 trials.

What is established:

- The casts happen. 30 completed casts per trial, 0 target misses.
- Creature tracking works. The pet rows report 155-533 borrowed points through
  the same `AllFollowers` path, and `SummonMaster`'s setter calls
  `AddFollowers` ([BaseCreature.cs:3728](../../Mobiles/Normal/BaseCreature.cs#L3728)).
- `BaseCreature.Summon`'s only guard is `Followers + ControlSlots > FollowersMax`,
  and `FollowersMax` is now 5 (it was 0 -- see the guard rails below).
- Three tactic bugs were found and fixed on the way: the summon branch being
  unreachable behind `HoldRange`, then the bot never retreating and having every
  cast disrupted, then starting a new cast while a target cursor was still
  pending and fizzling the previous spell.

So the failure is inside `BladeSpiritsSpell.Target` or `Spell.CheckSequence`, and
the next step is an instrumented single cast rather than another batch. **Until
that is closed, treat "summoning is not an over-budget vector" as untested, not
as measured.**

## 5. Cheese: what actually works

Every arm below ran against the same build playing honestly, because a cheese
row with no control is just a number. 250 trials, 5 per cell -- treat 20-point
differences as noise and read the damage rates, which are stabler.

### Stat debuffs are the real find

`cheese-curse` opens with Curse and Weaken before damage.

| opponent | tactic | win% | dps out | kill time |
|---|---|---:|---:|---:|
| gm-katana | duel-mage | 80% | 2.58 | 35s |
| gm-katana | **cheese-curse** | 80% | **5.64** | **23s** |
| gm-turtle | duel-mage | 100% | 2.62 | 59s |
| gm-turtle | **cheese-curse** | 100% | **5.58** | **24s** |

**A mage that debuffs strength first does 2.2x the damage and kills the
maximum-sustain build in 40% of the time.** Strength drives maximum health, so
lowering it shrinks the bar rather than its contents, and unlike damage it
cannot be bandaged, potioned or healed off. This is the single largest tactical
multiplier measured anywhere in this document, and it costs one fourth-circle
spell.

### Paralyze has silently stopped existing

> **Superseded.** Everything below was measured under the AoS ruleset. The shard
> now runs T2A, where the duration is `7 + Magery/5` -- 27 seconds at GM, 20
> through a resist -- and paralyze is very much alive. Damage still clears it
> (`Mobile.Damage`). See FINDINGS-PVP.md, "Why soft mages lose", for what a
> paralyze-kite does on the current ruleset.

`cheese-parapot` -- paralyze, then throw potions from outside melee -- wins **0%**
where the honest mage wins 40-60%. It is not merely weak, it is worse than not
trying, because the 20 mana is wasted.

The code says why. Under AOS the duration is
`(damage skill / 10) - (resist skill / 10)` seconds
([Paralyze.cs:54](../../Spells/Fifth/Paralyze.cs#L54)); for two capped
characters that is `10 - 10 = 0`. Pre-AOS it was `7 + magery * 0.2`, or 27
seconds at GM. **Paralyze is a no-op against any player with GM Resisting
Spells**, and the measurement confirms the reading.

### The drunkenness cost is real and it bites

`cheese-chug` ignores the potion rationing that `duel-melee` respects.

| matchup | duel-melee | cheese-chug |
|---|---:|---:|
| gm-katana vs gm-katana | **60%** | 20% |
| gm-katana vs gm-halberd | 100% in 36s | 100% in **53s** |

Unrationed chugging measurably loses, and wins slower when it wins. The
blood-alcohol cost in `Config/Healing.cfg` is doing its job -- this is the one
arm that validates a change already made rather than proposing a new one.

### Things that do not work

- **Poison-locking** (`cheese-poisonkite`): identical win rate, roughly twice the
  kill time (72s against 32-39s). Re-applying poison to block bandaging works,
  but spending the mana on damage is strictly faster.
- **Mana drain** (`cheese-manadrain`): 0-20% against casters where honest play
  gets 20-40%. Spending 20-40 mana to remove mana is a losing trade; casters do
  not share the single point of failure I expected.
- **Hiding to reset a fight** (`cheese-hidereset`): 20% against the honest 80% in
  the katana mirror. Dropping to half health to hide loses the damage race by
  more than the reset recovers. Fights cannot be reset this way.
- **Cornering** (`cheese-corner`): no effect at all, 100/100 and 20/20. The arena
  floor is deliberately flat and empty, so this is a lower bound and says
  nothing about real terrain.
- **Precast burst** (`cheese-combo`): genuinely two-sided. For the alchemist it
  turns 0% into 100% against an archer and 20% into 100% against a mage; against
  a melee warrior it turns 80% into 0%, because delivering the combo means
  walking into reach. A tool, not an exploit.

## 6. The cap is not the binding constraint. Dexterity is.

192 duels on one ladder, everything held constant except the point budget: same
kryss, same plate, same tactic.

| build | points | vs katana | vs fencer | vs mage | vs archer | overall |
|---|---:|---:|---:|---:|---:|---:|
| cap-600 | 600 | 50% | 38% | 88% | 100% | **69%** |
| gm-fencer | 700 | 75% | 38% | 50% | 100% | **66%** |
| cap-800 | 800 | 100% | 50% | 62% | 100% | **78%** |

**Six hundred points is as good as seven hundred.** `cap-600` is `gm-fencer` with
its 100 Wrestling removed -- a skill it never uses, because it is holding a
kryss. The best build in the class table is really a 600-point build carrying a
hundred points of dead weight, and removing them costs nothing measurable.

Going the other way, 200 points *above* the cap -- Poisoning and Alchemy, both
usable by a kryss fighter -- buys 9 to 12 points of win rate. Real, but not the
cliff you would expect from a third more skill. Consistent with finding 2, where
100 points of Poisoning was worth three points of win rate.

So on this shard the 700-point cap is close to decorative. Which raises the
question of what *is* binding, and the fourth rung of the ladder answers it by
accident.

### Twenty-five points of Dexterity beat two hundred points of skill

`cap-900` is `cap-800` plus Magery and Evaluating Intelligence. To pay for the
Intelligence it moves 25 points out of Dexterity: 100/75/50 instead of
100/100/25. Nothing else changes -- same weapon, same suit, same strength.

| build | dex | lowest stamina reached | dps out | overall win% |
|---|---:|---:|---:|---:|
| cap-600 | 100 | 67.1 | 4.45 | 69% |
| gm-fencer | 100 | 64.0 | 4.08 | 66% |
| cap-800 | 100 | 75.4 | 4.62 | 78% |
| cap-900 | **75** | **18.2** | **1.13** | **25%** |

Damage output falls to a quarter and the win rate falls by 53 points, for 25
points of Dexterity. This is not the tactic: the row above is `cap-900` running
`duel-melee`, never casting at all, and it still only manages 25%. Running it as
a hybrid caster gets 0%.

The mechanism is a feedback loop. Stamina sets the swing interval, and stamina is
drained by movement and by taking damage
([WeightOverloading.FatigueOnDamage](../../Misc/WeightOverloading.cs)). A build
that starts with 75 instead of 100 dips low, swings slower, takes longer over the
fight, absorbs more damage, and dips lower still. The three builds at Dexterity
100 never drop below 64 stamina; the one at 75 bottoms out at 18.

**This also re-explains `gm-tankmage`.** Section 2 attributed its 0 for 60 to
being a plate caster with no Meditation. That is true but secondary -- it is also
a Dexterity 75 build, and that is very likely the larger part of it. The
difference is testable in one batch and has not been separated.

### What this means for the over-700 question

Putting sections 4 and 6 together, the answer to "where can more than 700 points
be used to unfair advantage" is not where it looks:

- **More skill points barely help.** 600, 700 and 800 point builds land inside 12
  points of each other, and the winning build is already wasting 100.
- **Borrowed skill helps a lot.** A tamer fields ~430 points nobody paid for and
  beats everything except the two fastest warriors.
- **The stat bar is the real budget.** 25 points of it swing a matchup harder
  than 200 points of skill, in either direction.

If the intent is that the 700-point cap is what keeps characters comparable, that
intent is not currently being served by the cap. The 225-point stat cap is doing
the work, and pets ignore both.

## 7. What AOS has already taken away

The shard runs `CurrentExpansion=EJ`. If the intent is a T2A-ish ruleset, these
are the mechanics the expansion setting has already removed or rewritten. Every
one is a code path, not an opinion.

| mechanic | pre-AOS | on this shard | where |
|---|---|---|---|
| Wrestling stun punch | Anatomy + Wrestling ≥ 80 | **gone** -- handler returns immediately | [Fists.cs:352](../../Items/Equipment/Weapons/Fists.cs#L352) |
| Disarm | Arms Lore + Wrestling ≥ 80 | **gone** -- same | [Fists.cs:324](../../Items/Equipment/Weapons/Fists.cs#L324) |
| Paralyze duration | `7 + magery/5` = 27s at GM | `evalint/10 - resist/10` = **0s** | [Paralyze.cs:54](../../Spells/Fifth/Paralyze.cs#L54) |
| Resisting Spells | chance to resist each spell | flat elemental floor, `skill/2 - 10` | finding 1 |
| Explosion, Magic Arrow, Mind Blast, Earthquake | delayed damage | instant | `DelayedDamage` flips on `!Core.AOS` |
| Chain Lightning, Meteor Swarm | resist check halves damage | no check | ChainLightning.cs:79 |
| Fire field, poison field | Resisting Spells check to avoid | no check | FireField.cs:222 |
| Cast delay | `0.5 + 0.25 * circle`, deterministic | per-spell base plus item Faster Casting | [MagerySpell.cs:95](../../Spells/Base/MagerySpell.cs#L95) |
| Cast recovery | flat `NextSpellDelay` | item Faster Cast Recovery | Spell.cs:1006 |
| Weapon skill modifier | applied | not applied | `UseSkillMod` |

The stun punch and disarm are the two that matter most for the intent. Both are
the defining T2A mage and thief tools, both are unreachable, and both fail
silently -- `if (Core.AOS) return;` with no message. There is no configuration
that restores them short of changing the expansion, which would also restore the
pre-AOS resist and damage model and invalidate every number above.

**This is the decision to make before tuning anything else.** The class table in
section 2 is a true picture of the shard as configured; it is not a picture of a
T2A shard.

## Proposals

Ordered by how much evidence sits behind them.

### 1. Flatten the weapon speed advantage

19 points of win rate and 38% more damage per second separate the kryss from the
katana on otherwise identical builds. A 700-point budget with one correct weapon
is not a choice. Either compress the speed range, or give slow weapons something
the fast ones do not have -- the halberd already hits hardest per swing and
still lands bottom third.

### 2. Decide whether Dexterity should be this dominant

25 points of it is worth more than 200 points of skill, because stamina both
sets the swing interval and is drained by the damage you are taking -- so being
slightly short of it compounds over a fight instead of costing a fixed amount.
The effect is large enough that every melee build on the shard has exactly one
correct stat line, which is the same problem as the weapon above.

Weakening the link between stamina and swing speed, or capping how much stamina
incoming damage can drain, would both break the loop. This is also the reason the
700-point skill cap is not doing the work it is assumed to be doing.

### 3. Decide the expansion question

Section 7. Everything else is downstream of it.

### 4. Give Poisoning a reason to exist

Three points of win rate for a seventh of the budget. Poison is chip damage that
also suppresses bandaging, and neither half is currently worth 100 points.
Raising poison damage is the crude lever; making it interfere with potions as
well as bandages is the interesting one, and it would pair with the drunkenness
system already in place.

### 5. Make archery work against players, or accept that it does not

7% win rate. The cause is the 250ms standing requirement colliding with equal
player run speeds, so the fix is either a shorter requirement for bows, or a
damage premium that makes the shots that do land matter. Note this interacts
with the player speed work: at 300ms a tile the archer's budget per step
improves, and the kite matrix already showed that helps against monsters.

### 6. Look at Curse and Weaken

2.2x damage and a 60% cut in time-to-kill against the tankiest build, for one
spell, unremovable by any healing on the shard. This is the strongest thing
found and it is not widely understood as strong. Capping stat loss, or letting a
cure or a bandage clear it, would both work.

### 7. The creation gump should not offer a trap

Eight skills at 50 needs six bodies where five at 80 needs four. The gump
presents max-spread as an equal option and it is half as effective. Either warn
in the gump, or narrow what it will accept.

### 8. Price the tamer

A dragon tamer fields ~430 skill points nobody paid for and beats everything
except the two fastest warriors. The cap is the basis of every balance claim on
the shard and this is the one system that routinely ignores it. Pet strength
scaling against owner skill, or a control-slot cost that bites, are the levers.

### 9. Consider that two fresh characters beat one veteran

Not necessarily wrong -- it may be exactly the shard you want, and it is a far
better place to be than the stock 100-point alternative where a capped character
is untouchable. But it should be a decision. The mechanism is finding 1: 400
points buys 90% of a capped character's elemental defence and full access to
sixth-circle damage.

## The guard rails, earned the hard way

Nine separate bugs in this session produced believable, wrong CSVs rather than
errors. They are listed because the pattern is the point: **in this rig the
expensive failure is never a crash.**

| bug | what the wrong answer looked like |
|---|---|
| `Mobile.FollowersMax` defaults to 0 | a mage that cast no summons and lost -- "summoning is not worth the mana" |
| Tick order fixed in list order | side A won melee mirrors 25-5; every asymmetric cell carried the same bias |
| Armour that fails its strength check was deleted | `noob-swords` "in plate" fought naked at 26 resist |
| Pet type absent from the aggregation key | six pets from great hart to white wyrm collapsed into one averaged row |
| Team size absent from the aggregation key | 1-versus-1 and 5-versus-1 averaged into a win rate describing neither |
| `duel-tankmage` casting without checking Magery | a warrior at 0.32 damage per second instead of 4.21 |
| `TryBreakOff` present in one tactic and not another | an archetype at 0 for 60 having spent zero bandages |
| `UseSkillOn` params overload shadowed | provocation answered its cursor with the argument array |
| New cast started while a cursor was pending | 30 casts, no target misses, no creature, drained mana |

What catches these is not care, it is controls. Specifically:

- **Mirror matchups must come out near 50%.** This is the single most valuable
  check in the rig and it is what exposed the tick-order bias. Run it first.
- **A build swapped onto another build's tactic** is what separated
  `gm-tankmage`'s real weakness from the tactic destroying it.
- **A control arm with nothing borrowed** is what made the tamer rows mean
  something -- a tamer with no pet loses 100%, so the pet is doing all of it.
- **`gear all`** spawns every template and fails loudly, in seconds, rather than
  an hour into a matrix.
- **Budget validation at registration.** A template that does not add up to its
  declared 700 or 400 points refuses to spawn.

## Also fixed: the world save was hanging

Not a PvP finding, but it stopped the work twice and the diagnosis was wrong the
first time.

On this 32-core host, `SaveStrategy.Acquire` selected `ParallelSaveStrategy`
(upstream picks it above 16 processors). That strategy **never finishes**: it
wrote Items and the Mobiles body, left `Mobiles.idx` at zero bytes, held every
save file handle open, and spun above one full core indefinitely. The world
process hung on its first autosave, and the save directory it left behind would
not load at all -- `World.Load` throws `EndOfStreamException` on the empty index.

Evidence: file handles still locked 26 minutes after the save began, 3153
seconds of CPU in 41 minutes of wall clock, and the control channel dead because
the main loop never returned.

I had previously attributed an identical corruption to my own `taskkill` during
a save window. **That attribution was wrong.** The kill landed on a process
whose save had already hung; the strategy was the cause both times.

Fixed by gating the parallel writer behind `Server.ParallelSaveMinProcessors`,
default effectively infinite, documented in `Config/Server.cfg`. Saves now
complete in seconds with valid indexes. Setting it back to 16 restores upstream
behaviour for anyone wanting to fix the strategy properly.
