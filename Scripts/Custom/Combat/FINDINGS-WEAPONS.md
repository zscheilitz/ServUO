# Weapons, shields and borrowed pets

Four sweeps run against the current ruleset (`T2A`, `IsSiege`, subtractive
armour, heal-through-poison, static thrown-potion damage, weapon poison scaling
with damage dealt). The class matrix lives in [FINDINGS-PVP.md](FINDINGS-PVP.md);
this file is about the equipment underneath it.

| Sweep | Batch | Duels |
|---|---|---:|
| Every weapon against every other | `Config/CombatLabWeapons.txt` | 15,840 |
| Shield against no shield, same weapon | `Config/CombatLabShield.txt` | 1,680 |
| Every shield on one chassis | `Config/CombatLabShields.txt` | 3,000 |
| The tamer's pet ladder | `Config/CombatLabPets.txt` | 1,440 |
| Skill kits on five weapons | `Config/CombatLabKits.txt` | 15,300 |
| Skill kits on two bows | `Config/CombatLabArcherKits.txt` | 3,600 |

All of them run on `LabWeaponSweep.cs`, which registers one template per weapon
with every field but the weapon frozen. The skill is read off the weapon at
registration rather than declared, because the shard's weapon-to-skill mapping
has already moved once and five hand-written templates silently fought at zero
skill for a whole run when it did.

**There are two chassis in this file, and their numbers do not mix.** Sections 1
to 6 were measured on the original warrior layout: 100/100/25, full plate, the
weapon's skill plus Tactics, Anatomy, Healing, Parry, MagicResist and Wrestling.
Section 7 found that layout was carrying dead skills and a harness bug, and
section 8 re-measures the weapon table on the rebuilt one: 100/75/50, Wrestling
replaced by Magery, with re-arming after a cast. The shield and pet sections
were not re-run; their comparisons are internal to one chassis and still hold.

## Three things in the code that are not doing anything

Found while explaining the results. Each is points a player pays for and does not
get.

**Lumberjacking does not add axe damage.** The bonus lives in `ScaleDamageAOS`,
and this ruleset calls `ScaleDamageOld` -- which the shard has additionally
stripped of its anatomy and lumberjack multipliers (`BaseWeapon.cs`, "Shard: the
stock anatomy and lumberjacking damage modifiers are removed"). `gm-axe` and
`gm-halberd` carried Lumberjacking 100 for seven runs of the class matrix.
Swapping it for Parry moved `gm-axe` 0.676 to 0.658 and `gm-halberd` 0.766 to
0.727, both of which are accounted for by the tamer becoming a real opponent in
the same run. One dead skill traded for another.

**Parry does nothing without a shield.** `CheckParry` -- the function with the
Bushido term, the 5% bonus at GM and the `parry / 800` fallback -- is reached
only from `AbsorbDamageAOS`, and `AbsorbDamage` dispatches there only when
`Core.AOS`. The era's parry is the one inside `BaseShield.OnHit`, and it needs a
shield in the hand. Every two-handed build in the rig has been paying 100 points
for nothing: `gm-macer`, `gm-halberd`, `gm-axe` and `gm-turtle` all carry Parry
and all wield or wear something that makes it inert.

**Full plate costs 20 dexterity.** Chest -8, legs -6, arms -2, gloves -2, gorget
-1, helm -1. Every plate template in this rig declares 100 dex and fights at 80,
and since the era's swing delay is `15000 / ((Stam + 100) * Speed)`, that is an
11% slower swing for every weapon. It is not a weapon effect and it cancels out
of any comparison inside this sweep, but any swing rate quoted against a
*declared* dexterity is 11% too fast. The `weapons` control-channel command now
quotes 80.

## 1. The weapon table, measured

Thirty-two weapons, every pairing, 30 fights per cell, identical chassis. The
diagonal is the calibration row: 24 decided mirrors, mean 0.503, which is the
cleanest noise floor this rig has produced. A single cell is worth about +-0.09,
but a **row** pools 31 of them and is good to about +-0.016.

| Weapon | Skill | Hands | Win rate | Stale | Kill s | DPS seen |
|---|---|---:|---:|---:|---:|---:|
| WarHammer | Macing | 2 | **0.773** | 0.02 | 55.2 | 2.98 |
| Halberd | Fencing | 2 | **0.744** | 0.02 | 48.0 | 3.09 |
| WarFork | Fencing | 1 | **0.723** | 0.07 | 84.0 | 2.39 |
| Spear | Fencing | 2 | **0.704** | 0.04 | 62.1 | 3.24 |
| HammerPick | Macing | 1 | 0.667 | 0.14 | 87.3 | 1.71 |
| Bardiche | Fencing | 2 | 0.619 | 0.03 | 58.3 | 2.41 |
| ShortSpear | Fencing | 2 | 0.613 | 0.06 | 66.0 | 2.66 |
| Longsword | Swords | 1 | 0.610 | 0.12 | 85.2 | 1.63 |
| WarMace | Macing | 1 | 0.595 | 0.16 | 89.1 | 1.46 |
| Mace | Macing | 1 | 0.586 | 0.14 | 87.3 | 1.56 |
| VikingSword | Swords | 1 | 0.586 | 0.14 | 84.3 | 1.61 |
| TwoHandedAxe | Swords | 2 | 0.580 | 0.04 | 64.9 | 2.09 |
| Maul | Macing | 1 | 0.580 | 0.18 | 90.9 | 1.44 |
| DoubleAxe | Swords | 2 | 0.579 | 0.06 | 67.7 | 2.03 |
| LargeBattleAxe | Swords | 2 | 0.571 | 0.04 | 64.8 | 2.01 |
| BlackStaff | Macing | 2 | 0.556 | 0.08 | 75.6 | 1.86 |
| BattleAxe | Swords | 2 | 0.544 | 0.06 | 64.5 | 2.03 |
| Scimitar | Swords | 1 | 0.519 | 0.16 | 88.3 | 1.54 |
| Broadsword | Swords | 1 | 0.513 | 0.18 | 91.1 | 1.45 |
| Kryss | Swords | 1 | 0.511 | 0.18 | 89.6 | 1.64 |
| QuarterStaff | Macing | 2 | 0.500 | 0.11 | 78.3 | 1.69 |
| ExecutionersAxe | Swords | 2 | 0.459 | 0.06 | 72.2 | 1.70 |
| Axe | Swords | 2 | 0.452 | 0.08 | 74.0 | 1.58 |
| Cutlass | Swords | 1 | 0.407 | 0.21 | 100.6 | 1.29 |
| GnarledStaff | Macing | 2 | 0.403 | 0.12 | 78.6 | 1.53 |
| WarAxe | Macing | 1 | 0.371 | 0.20 | 91.8 | 1.32 |
| Katana | Swords | 1 | 0.366 | 0.21 | 104.6 | 1.24 |
| HeavyCrossbow | Archery | 2 | 0.296 | 0.07 | 68.8 | -- |
| Bow | Archery | 2 | 0.280 | 0.10 | 70.0 | 1.90 |
| Crossbow | Archery | 2 | 0.259 | 0.09 | 68.9 | 1.64 |
| Pitchfork | Fencing | 2 | **0.000** | 0.06 | 61.0 | 0.23 |
| Dagger | Swords | 1 | **0.000** | 0.18 | 73.8 | 0.28 |

Aggregated:

| Skill | Weapons | Mean win rate | | Hands | Weapons | Mean win rate |
|---|---:|---:|---|---|---:|---:|
| Fencing | 6 | **0.567** | | one | 14 | 0.502 |
| Macing | 9 | 0.559 | | two | 18 | 0.496 |
| Swords | 14 | 0.478 | | | | |
| Archery | 3 | 0.278 | | | | |

Swordsmanship is the weakest melee skill on the shard and has the largest
catalogue -- fourteen weapons, of which the best is a Longsword at 0.610. The
Fencing rewrite that moved polearms onto it made it the strongest.

## 2. What predicts a weapon's win rate

Rank correlation against win rate, melee only:

| Model | All melee | One-handed only |
|---|---:|---:|
| DPS actually measured in the fights | +0.762 | +0.827 |
| **Maximum damage per swing** | **+0.689** | **+0.901** |
| Mean damage per swing after armour | +0.558 | +0.701 |
| Swing interval (slower is better) | +0.497 | +0.637 |
| Minimum damage per swing | -0.050 | +0.225 |
| Raw DPS off the weapon's stat block | **-0.042** | **-0.219** |

**Raw DPS predicts nothing.** The number a player computes from the weapon's own
damage band and speed has zero rank correlation with whether the weapon wins, and
is slightly *negative* among one-handers. Katana has the highest raw DPS in the
game and finishes 27th of 32. That is subtractive armour doing exactly what it is
meant to: a flat subtraction per landed hit taxes swings, not seconds, so the
weapon that swings most is taxed most.

**It is the ceiling, not the floor.** This corrects an earlier reading. Damage
floor -- the minimum, which under a flat subtraction ought to protect against
fully-absorbed swings -- correlates at -0.05 and is worthless as a predictor.
Maximum damage correlates at +0.90 among one-handers. WarMace, Maul and
GnarledStaff hold the three highest floors in the game and finish 9th, 13th and
25th.

The mechanism is the healing sheet, not the armour sheet. Every build here
carries 150 bandages and 15 greater heal potions, so what decides a fight is
whether a swing can open a bigger hole than the next heal fills. A high ceiling
does that on its good rolls; a high floor with a low ceiling never does and
grinds to a stalemate instead. That is visible in the stalemate column -- 0.02 to
0.07 for the top four, 0.14 to 0.21 for everything at the bottom.

## 3. One hand or two

Across the catalogue it is a wash: 0.502 against 0.496. That is not because the
shield is worth nothing.

Held against itself -- same weapon both sides, same chassis, same 100 points of
Parry, one side holding the plate suit's heater shield and one with it withheld,
120 fights per weapon:

| Weapon | Shield side W-L-T | Shield win rate |
|---|---|---:|
| Katana | 85-5-30 | **0.944** |
| Kryss | 91-12-17 | 0.883 |
| WarAxe | 84-12-24 | 0.875 |
| Cutlass | 86-13-21 | 0.869 |
| WarMace | 82-19-19 | 0.812 |
| Longsword | 83-22-15 | 0.790 |
| Broadsword | 82-22-16 | 0.788 |
| Maul | 74-22-24 | 0.771 |
| Scimitar | 78-25-17 | 0.757 |
| HammerPick | 81-29-10 | 0.736 |
| VikingSword | 80-29-11 | 0.734 |
| WarFork | 84-33-3 | 0.718 |
| Mace | 75-30-15 | 0.714 |
| Dagger | 0-0-120 | -- |

**Pooled 0.796.** The shield is the largest item effect measured anywhere in this
rig -- larger than any class gap in the matrix except the poisoner's. It is worth
most to the fastest weapons, which is the same mechanism inverted: a block is
rolled per incoming swing, so a fight between two Katanas offers the shield the
most chances to fire.

The catalogue-wide wash is therefore two real effects cancelling. The two-handed
weapons are heavier by roughly what the shield is worth. A one-handed weapon
without a shield is simply a worse two-handed weapon.

## 4. Which shield

Not a monotonic upgrade at this era. `BaseShield.OnHit` off the AoS path rolls a
block at `(Parry - 2 * AR) / 100` and subtracts `AR / 2` when it lands, so
expected absorb is `AR * (100 - 2 * AR) / 200` -- a parabola peaking at **AR 25**.
A heavier shield buys a bigger absorb and pays for it in block rate, and past
AR 25 the trade is losing.

Measured, Katana chassis, five reference opponents, 60 fights per cell:

| Shield | AR exceptional | Predicted absorb | Win rate |
|---|---:|---:|---:|
| MetalKiteShield | 24 | **6.24** | **0.461** |
| HeaterShield | 31 | 5.70 | 0.444 |
| WoodenKiteShield | 20 | 6.00 | 0.437 |
| Buckler | 15 | 4.90 | 0.406 |
| BronzeShield | 18 | 5.76 | 0.400 |
| MetalShield | 19 | 5.58 | 0.371 |
| WoodenShield | 16 | 5.44 | 0.361 |
| none | -- | 0.00 | 0.323 |

The prediction gets the winner right and nothing else: every shield between the
buckler and the heater is inside noise of every other. The honest statement is
**carry a shield, and it barely matters which** -- though a metal kite shield is
lighter than a heater, is never worse, and is what the theory says to pick. Worth
noting that the exceptional bonus pushes a heater from AR 23 to AR 31, moving it
*away* from the peak: a normal-quality heater is the better item on paper.

Order and chaos shields are absent. Both refuse to equip outside the matching
guild, so all 600 of their trials faulted -- correctly and loudly, which is the
rig's suit guard working as designed. They are now excluded, and the guard's
message no longer blames strength for every equip failure.

## 5. The tamer had no pet

`gm-tamer` has never fielded one. The `pet=` field defaults to `-`, `BuildMatrix`
strips it, and `SpawnPets` returns immediately on a null -- so a build with 300 of
its 700 points in Taming, Animal Lore and Veterinary fought every duel in every
run of the class matrix alone, as a bad mage in leather. Its 0.233 was never a
balance result.

The ladder, 40 fights against each of six references:

| Pet | Min taming | Win rate | Mean kill |
|---|---:|---:|---:|
| Dragon | 93.9 | **0.527** | 9.0s |
| WhiteWyrm | 96.3 | 0.350 | 9.0s |
| Drake | 84.3 | 0.229 | 37.9s |
| DireWolf | 83.1 | 0.154 | 5.8s |
| *none* | -- | 0.142 | 13.8s |
| GreatHart | trivial | 0.118 | 6.2s |

A great hart is worse than no pet at all. A dragon is the whole build.

Put back into the class matrix with a dragon, `gm-tamer` goes **0.233 to 0.646**
-- seventh of fifteen, from thirteenth -- and its stalemate rate collapses from
0.16 to 0.007. It beats every caster 100%, is roughly even with the melee elite,
and loses only to `gm-poisoner`. The dragon brings a measured 360 points of
borrowed skill, so the build fights at 1,060 against everyone else's 700.

### The white wyrm is worse than the dragon, and it is the Magery

Backwards on paper: the wyrm costs more taming, has GM Magery against the
dragon's 35, more virtual armour and better resistances. It loses harder.

Resistances are the easy half. `AOS.Damage` returns through
`if (!Core.AOS) { m.Damage(damage, from); return damage; }` before it reads a
single resistance, so the entire resistance sheet -- and the wyrm's 50% cold
damage split -- is inert at this era.

That leaves Magery, and the control separates it cleanly. Both pets are
`AI_Mage`, so both prefer a spell to a bite when they have mana:

| Opponent | Dragon win / kill | Wyrm win / kill |
|---|---|---|
| gm-alchy, studded | 40% / 3.8s | **55%** / 3.7s |
| gm-mage, leather | 100% / 5.3s | 98% / 6.1s |
| w-Katana, plate and shield | **32%** / 16.5s | 22% / 8.0s |
| gm-turtle, plate, unkillable | 100% / **33.4s** | 100% / **77.5s** |

The gap appears only in long fights. Against anything that dies in four seconds
the two pets are identical; against a full plate turtle with MagicResist 100 the
wyrm takes 2.3 times as long, because it spends the fight casting spells that
target shrugs off instead of biting it. **GM Magery on a pet is a liability
against armour at this era**, and the taming requirement is priced as though it
were an asset.

## 6. Things that cannot win a fight

`w-Dagger` and `w-Pitchfork` both finished **0 for 930**. Neither is a balance
problem exactly -- a pitchfork is a farm tool -- but both are in the crafting
tables and a player can put 100 points into the skill that swings them.

The dagger is the sharper case: it stalemates 18% of its fights, so it is not
that it loses, it is that at 3-15 damage against any real suit it cannot finish
anybody. Every dagger-against-dagger fight in the shield control timed out, 120
times out of 120.

## 7. Two more dead skills, and a bug that hid the best one

Chasing the dead Parry turned up two more skills nobody on the roster was
getting anything from:

**Wrestling does nothing for an armed fighter.** `CheckHit` reads the
defender's skill through `GetDefendSkillValue`, which asks the defender's *own*
weapon which skill it uses. Wrestling only rolls for someone holding `Fists`.
Every warrior and both archers carried 100 points of it.

**Alchemy does not strengthen potions at this era.** `BasePotion.Scale`
returns the unscaled value when `!Core.AOS`, and the throw bonus is off by
ruleset. `gm-archer` and `gm-bowman` carried Alchemy "for stronger potions".

That left very little a warrior could buy. `duel-melee` never casts
offensively, so EvalInt is dead for it; Meditation does nothing in plate;
Arms Lore only matters at the anvil. The live options were Magery (the greater
heal and cure `Survive` already casts when it can), Poisoning on a one-handed
slashing or piercing blade, Parry behind a shield, and Healing with Anatomy.

### The skill-kit sweep

`k-<Weapon>-<kit>` keeps the weapon skill, Tactics and MagicResist and fills
four slots per kit, on five weapons, against the whole class roster
(`Config/CombatLabKits.txt`, 15,300 duels; `Config/CombatLabArcherKits.txt`,
3,600). Mean change in win rate against each weapon's own control:

| Kit | Swapped in | Mean delta | Significant |
|---|---|---:|---:|
| `mp` | Magery + Poisoning, 100/75/50 (poisonable only) | **+0.234** | 2 of 2 |
| `magi` | Magery for Wrestling, 100/75/50 | **+0.167** | 5 of 5 |
| `nomag` | Magery for Healing + Anatomy, 100/75/50 | +0.137 | 5 of 5 |
| `mag` | Magery for Wrestling, 100/100/25 | +0.119 | 5 of 5 |
| `pois` | Poisoning for Wrestling (poisonable only) | +0.094 | 2 of 2 |
| `nohl` | drop Healing + Anatomy | -0.046 | 1 of 5 |
| `noprr` | drop Parry | -0.092 | 3 of 5 |
| archer `amagi` | Magery + Meditation for Wrestling + Alchemy, 100/75/50 | +0.138 | 2 of 2 |

`noprr` is the built-in check: on WarHammer it moved -0.012 and on Halberd
-0.036, both noise, because Parry is dead behind a two-hander. On the three
one-handers it cost 0.12-0.17.

Healing and Anatomy together are worth about 0.05. Under the combat-bandaging
rule a bandage rarely finishes, so most of what those 200 points buy is the
option to bandage-cure between exchanges.

### The first run of that sweep said the opposite

Before the numbers above, the same sweep measured Magery at **-0.157** on
warriors and **-0.14 to -0.19** on archers, with every delta significant. It was
a harness bug.

Every Magery spell clears the caster's hands at this era
(`Spell.ClearHandsOnCast` defaults true, `Mobile.ClearHands` drops weapon and
shield into the pack). That is the real rule; a real player answered it with an
equip macro. Nothing in the rig re-equipped. A bot that cast one greater heal
fought the rest of the duel with its fists, and the trials CSV carried the
signature exactly -- 25-45% less outgoing damage after an average of two casts,
while swing count *rose*, because fists are fast.

`LabSide.Tick` now re-arms before every tactic tick: nothing while a spell or
its target cursor is in flight, one item per `Mobile.ActionDelay`, and the
weapon's own `OnEquip` still resets the swing timer. After the fix the same
casts came with 10-15% *more* damage dealt, and Magery flipped from the worst
kit to the best.

The fix is in `LabSide` rather than any tactic, so it covers every tactic --
including `RlTactic`. Two things follow:

- **`gm-tankmage` has never been measured.** It nukes between swings, so every
  row it posted in every run of the class matrix was a warrior who threw its
  weapon away on the first cast. That is most of its 0.032 and 0.153.
- **The RL environment changed underneath the trainer.** A policy that learned
  to avoid casting because casting disarmed it learned a harness bug.

## 8. The weapon table on the rebuilt chassis

Every weapon against every other again, on the layout the skill-kit sweep chose:
100/75/50, full plate, weapon skill plus Tactics, Anatomy, Healing, Parry,
MagicResist and Magery, re-arming after every cast.

The first attempt used the usual 150-second clock and **61% of cross fights
ended on it** -- one-handed shield builds stalemated 69-84% of the time, and 410
of 992 cells rested on fewer than ten decided fights. A build that greater-heals
behind a shield outlasts 150 seconds against almost anything. So the table was
run again at 600 seconds (`Config/CombatLabWeaponsLong.txt`): stalemates fell to
**1.6%**, only 2 cells are thin, and that is the table below and in the workbook.

Calibration: 30 decided mirrors, mean 0.520, max deviation 0.26 -- wider than
the old chassis, and a reason to read single cells loosely. Rows pool 31 cells
and remain good to about +-0.016.

| Weapon | Skill | Hands | Win rate | Old chassis | Mean kill |
|---|---|---:|---:|---:|---:|
| WarHammer | Macing | 2 | **0.861** | 0.773 | 107s |
| Halberd | Fencing | 2 | **0.808** | 0.744 | 89s |
| HammerPick | Macing | 1 | **0.748** | 0.667 | 180s |
| WarMace | Macing | 1 | 0.742 | 0.595 | 194s |
| Mace | Macing | 1 | 0.739 | 0.586 | 177s |
| QuarterStaff | Macing | 2 | 0.701 | 0.500 | 190s |
| Bardiche | Fencing | 2 | 0.698 | 0.619 | 137s |
| Spear | Fencing | 2 | 0.691 | 0.704 | 172s |
| Maul | Macing | 1 | 0.689 | 0.580 | 219s |
| BlackStaff | Macing | 2 | 0.683 | 0.556 | 165s |
| TwoHandedAxe | Swords | 2 | 0.640 | 0.580 | 143s |
| BattleAxe | Swords | 2 | 0.617 | 0.544 | 156s |
| WarFork | Fencing | 1 | 0.602 | 0.723 | 214s |
| LargeBattleAxe | Swords | 2 | 0.600 | 0.571 | 166s |
| DoubleAxe | Swords | 2 | 0.583 | 0.579 | 164s |
| GnarledStaff | Macing | 2 | 0.523 | 0.403 | 183s |
| Longsword | Swords | 1 | 0.493 | 0.610 | 239s |
| ShortSpear | Fencing | 2 | 0.483 | 0.613 | 197s |
| VikingSword | Swords | 1 | 0.456 | 0.586 | 230s |
| Axe | Swords | 2 | 0.451 | 0.452 | 176s |
| ExecutionersAxe | Swords | 2 | 0.434 | 0.459 | 178s |
| Scimitar | Swords | 1 | 0.389 | 0.519 | 264s |
| Broadsword | Swords | 1 | 0.366 | 0.513 | 277s |
| Kryss | Swords | 1 | 0.347 | 0.511 | 253s |
| HeavyCrossbow | Archery | 2 | 0.339 | 0.296 | 148s |
| WarAxe | Macing | 1 | 0.291 | 0.371 | 247s |
| Cutlass | Swords | 1 | 0.287 | 0.407 | 273s |
| Crossbow | Archery | 2 | 0.246 | 0.259 | 157s |
| Katana | Swords | 1 | 0.242 | 0.366 | 289s |
| Bow | Archery | 2 | 0.221 | 0.280 | 154s |
| Pitchfork | Fencing | 2 | **0.000** | 0.000 | 134s |
| Dagger | Swords | 1 | **0.000** | 0.000 | 168s |

| Skill | Mean win rate | Old chassis |
|---|---:|---:|
| **Macing** | **0.664** | 0.559 |
| Fencing | 0.547 | 0.567 |
| Swords | 0.422 | 0.478 |
| Archery | 0.269 | 0.278 |

What moved:

- **Macing is now the strongest skill by a wide margin**, and it is the maces
  that carried it: HammerPick, WarMace, Mace and Maul all rose 0.08-0.16 and
  took four of the top nine places. Their high damage floors were worthless on
  the old chassis (section 2); against an opponent who heals back every
  scratch, a hit that is never fully absorbed is what finally counts. Floor's
  correlation with win rate rose from +0.23 to **+0.50** among one-handers.
- **The top two did not change.** WarHammer and Halberd widened their lead.
- **Two-handers now lead one-handers, 0.532 to 0.456,** where the old chassis
  had them level. Magery gave both the same heals; it gave only the shield
  holders fights too long to finish.
- **WarFork and every one-handed sword fell** -- WarFork 0.723 to 0.602,
  Katana 0.366 to 0.242. Low-floor, high-speed weapons are the ones a healing
  opponent erases.
- **Raw DPS off the stat block still predicts nothing** (-0.20 across melee,
  -0.40 among one-handers). Measured DPS still predicts most of it (+0.79).

### Outliers

At |z| >= 3 against a Bradley-Terry fit, about 1.3 upsets are expected by chance
across 496 pairings. There are five, and three of them are one story:

| Row weapon | Beats | Measured | Strength predicts | z |
|---|---|---:|---:|---:|
| Bow | WarHammer | 17% | 3% | +4.6 |
| Crossbow | Halberd | 20% | 5% | +3.9 |
| Cutlass | Crossbow | 89% | 56% | +3.5 |
| Kryss | ShortSpear | 62% | 33% | +3.3 |
| HeavyCrossbow | Halberd | 23% | 8% | +3.1 |

**Archery is the only counter to the top two weapons.** Every bow still loses
to WarHammer and Halberd, but by far less than their overall weakness predicts
-- the slowest swings in the game concede exactly the standing time a bow
needs. That is the one genuine rock-paper-scissors edge in the table, and it
points the other way from everything else: a fast one-hander like a Cutlass
beats a crossbow far more often than expected, because it never gives that
time back. Everything else in the weapon game is a strict hierarchy.

The workbook is `ml/reports/weapon-vs-weapon.xlsx`, generated by
`ml/weapon_table.py` from any weapon-sweep summary CSV. Sheets: win rate (red to
green; bold where the edge clears 2 sigma; italic grey where fewer than ten
fights were decided; boxed for an upset), stalemate share, upset z, raw
W-L-T, the outlier list, and a ranking. The same data is in
`weapon-vs-weapon-winrate.csv` (the matrix) and `weapon-vs-weapon-cells.csv`
(one row per cell, with expectation and both z scores).

## What to run next

- **Price the casters' dead slots.** The rebuild moved every warrior up and
  every caster down (FINDINGS-PVP.md). `gm-mage` carries Inscription, and
  Anatomy with no Healing; nobody has checked what either buys at this era. Until
  that is done the class table overstates the gap.
- **Re-tune the one-handed shield builds.** On the rebuilt chassis they win
  slowly or not at all -- `gm-fencer` fell to 0.602 in the class matrix. A
  HammerPick or WarMace keeps the shield and wins 0.74.
- **The class matrix uses a 150-second clock.** The weapon table showed that is
  now too short for warriors who heal. Worth rerunning at 600 before reading its
  stalemate column as a finding.
- **The RL trainer's environment changed.** Re-arming lives in `LabSide`, so it
  applies to `RlTactic` too. A policy trained before this learned that casting
  disarms you.
- The shield ladder measured a Katana chassis only, on the old layout. The block
  roll fires per incoming swing, so the shield should be worth less to a
  HammerPick holder than to a Katana -- worth confirming.
