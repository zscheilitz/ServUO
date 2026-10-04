# The 7xGM class matrix

Fifteen 7xGM duellists, every pairing, 50 fights per cell -- 6,000 duels in about
95 seconds on the fast clock. Batch in `Config/CombatLabDuelMatrix.txt`, analysis
in `ml/matrix_report.py`, raw CSVs in `Logs/CombatLab/pvp-matrix/`.

Both sides run their own template's `DefaultTactic`. `gm-bard` is absent: its
`BardEndTime` is a `DateTime`, so a provoked target stays enraged far longer in
virtual time than in a real fight.

Current ruleset: `T2A`, `IsSiege=true`, subtractive armour, heal-through-poison
restored, thrown-potion damage static, weapon poison scaling with damage dealt.

## Read the diagonal first

A mirror match has a true win rate of exactly 0.5, so the diagonal measures pure
noise. Latest run: **11 decided mirrors, mean 0.485, max deviation 0.160**, against
a binomial 1 sigma of 0.071 at n=50. A cell must clear roughly **0.64** to be a
real edge at 2 sigma.

Only mirrors with 20+ decided fights count toward that figure. A mirror that
resolved once went 1/1 or 0/1 by construction; averaging those in once reported
calibration as 0.575, which looked exactly like a side bias and was not one.

## Current standings

Pooled decided win rate, all fifteen, each over 700 fights:

| Class | Win rate | Stalemate | Mean kill |
|---|---:|---:|---:|
| gm-poisoner | **0.882** | 0.14 | 62.5s |
| gm-tankmage | 0.821 | 0.09 | 46.9s |
| gm-macer | 0.814 | 0.10 | 54.8s |
| gm-halberd | 0.807 | 0.09 | 54.7s |
| gm-axe | 0.685 | 0.15 | 66.9s |
| gm-katana | 0.654 | 0.25 | 76.0s |
| gm-fencer | 0.602 | 0.21 | 72.1s |
| gm-alchy | 0.557 | 0.04 | 13.9s |
| gm-tamer | 0.451 | 0.00 | 18.4s |
| gm-bowman | 0.400 | 0.04 | 50.7s |
| gm-archer | 0.367 | 0.07 | 57.3s |
| gm-mage-str | 0.149 | 0.30 | 38.2s |
| gm-mage | 0.136 | 0.24 | 24.2s |
| gm-medmage | 0.124 | 0.21 | 28.6s |
| gm-turtle | 0.000 | 0.23 | 60.7s |

Mirror calibration for this run: 10 decided mirrors, mean 0.485, max deviation
0.100.

### The rebuild, and what it did to everyone else

The warrior and archer templates were rebuilt on the weapon and skill-kit sweeps
(detail in [FINDINGS-WEAPONS.md](FINDINGS-WEAPONS.md), sections 7 and 8), and
`LabSide` now re-equips after a cast. Against the previous table:

| Class | Before | After | Change |
|---|---:|---:|---:|
| gm-tankmage | 0.153 | 0.821 | **+0.669** |
| gm-halberd | 0.727 | 0.807 | +0.080 |
| gm-poisoner | 0.837 | 0.882 | +0.045 |
| gm-katana | 0.614 | 0.654 | +0.041 |
| gm-macer | 0.773 | 0.814 | +0.040 |
| gm-axe | 0.658 | 0.685 | +0.027 |
| gm-archer | 0.350 | 0.367 | +0.017 |
| gm-bowman | 0.425 | 0.400 | -0.026 |
| gm-fencer | 0.657 | 0.602 | -0.054 |
| gm-mage-str | 0.241 | 0.149 | -0.092 |
| gm-medmage | 0.244 | 0.124 | -0.120 |
| gm-alchy | 0.685 | 0.557 | -0.127 |
| gm-tamer | 0.646 | 0.451 | -0.196 |
| gm-mage | 0.363 | 0.136 | **-0.227** |

- **`gm-tankmage` was never weak.** Every nuke it cast put its weapon in its
  pack for the rest of the fight. Re-arming plus a war hammer took it from 14th
  to 2nd; most of that is the bug, not the weapon.
- **The casters paid for it.** No caster template changed, but every warrior
  it meets can now greater-heal. The pure mages went from bad to hopeless --
  nothing in the mage row beats a warrior more than 14% of the time -- and the
  tamer and alchemist each lost a fifth of their edge.
- **`gm-fencer` fell** on moving from a kryss to a war fork, the reverse of what
  the weapon sweep predicted. On the rebuilt chassis a one-handed shield build
  mostly cannot finish another warrior -- its stalemate rate is 0.21 -- and the
  weapon table re-run explains why (FINDINGS-WEAPONS.md, section 8).

The honest reading is that the warriors were under-built and the casters were
being measured against under-built warriors. The caster templates have their
own dead slots (Inscription; Anatomy without Healing on `gm-mage`) that nobody
has priced yet, and until they are, this table overstates the gap.

Two earlier changes, both of them fixes to the rig rather than to the game:

- **`gm-tamer` now fields a dragon.** It never had a pet before -- 300 points of
  Taming, Lore and Veterinary buying nothing, in every run of this matrix. 0.233
  to 0.646, and it drags every melee build's pooled rate down with it, because a
  free win became a coin flip. That accounts for the whole of the axe and halberd
  movement below.
- **Lumberjacking is gone from `gm-axe` and `gm-halberd`.** It adds no damage
  under this ruleset. Replaced with Parry, which on a two-handed weapon adds no
  damage either. Both are documented in
  [FINDINGS-WEAPONS.md](FINDINGS-WEAPONS.md).

## What each ruleset change did

One number per change -- `gm-poisoner`, the class the last three were aimed at --
plus whichever class the change actually targeted.

| # | Change | Poisoner | Targeted class | Mirror mean |
|---|---|---:|---|---:|
| 1 | EJ, AOS percentage resists | 0.696 | gm-fencer **0.857** (1st) | 0.482 |
| 2 | T2A, armour double-counted | 0.696 | gm-fencer **0.000** (last) | 0.359 |
| 3 | T2A, armour fixed | 0.696 | gm-fencer 0.384 | 0.509 |
| 4 | Weapon skills corrected | 0.696 | gm-halberd 0.520 | 0.502 |
| 5 | Thrown potions static | 0.913 | gm-alchy 0.790 to **0.658** | 0.498 |
| 6 | Heal-through-poison | 0.901 | no effect (see below) | 0.458 |
| 7 | Archer buff + poison scaling | **0.813** | gm-archer 0.213 to **0.315** | 0.485 |
| 8 | Armour costs breath to run in | 0.841 | gm-archer 0.375 to **0.468** | -- |
| 9 | Meditation trance survives a step | -- | gm-mage 0.233 to **0.283** | -- |
| 10 | Meditation defends against magic | -- | medmage v tankmage 0.16 to **0.32** | -- |

## Armour costs breath, and Meditation finally does something

Three changes, measured separately and then together, and all three are now on
by default. They exist because of one fact that took a while to see: **armour
cost nothing at all**. Player step speed is four global statics with no
per-mobile term -- no weight, no armour, no stamina -- and the stock overloading
rule only bites above `MaxWeight + 4`, which a 100 strength warrior in about a
hundred stones of plate never reaches against a 390 allowance. Plate was a ~68%
reduction against a fast weapon, a 0% reduction against a spell (pre-AoS
`AOS.Damage` applies no armour to magic at all), and its only price anywhere was
mana regeneration, which a warrior does not spend.

### 1. `Movement.ArmourFatigue` -- 0.015, running only

Stamina per step scaled by `RegenRates.GetArmorOffset`, the number the mana
regeneration rule already uses to decide how much metal you have on (plate 9.2,
studded 1.7, leather 0). The payoff is not the stamina, it is that pre-AoS swing
delay is `(Stam + 100) * speed` (BaseWeapon.cs:1598,1620) -- **stamina, not
dexterity** -- so a warrior worn from 50 to 10 swings about 27% slower,
continuously and with no cliff. It never blocks movement; a floor of 1 keeps the
effect graduated, because a bot that cannot step silently stops running its
movement tactic and reads as a weak build rather than a broken rig.

Swept over the full table at 2400 duels a magnitude:

| class | off | 0.010 | 0.015 | 0.020 |
|---|---:|---:|---:|---:|
| gm-poisoner | 0.867 | 0.862 | 0.841 | 0.812 |
| gm-tankmage | 0.827 | 0.653 | 0.634 | 0.584 |
| gm-katana | 0.599 | 0.612 | 0.508 | 0.427 |
| gm-bowman | 0.404 | 0.452 | 0.502 | 0.558 |
| gm-archer | 0.375 | 0.398 | 0.468 | 0.513 |
| gm-mage | 0.105 | 0.115 | 0.118 | 0.126 |

**This is an archery and mobility fix, not a mage fix.** The soft mage gains
almost nothing from it (0.105 to 0.118) and the top two builds barely notice.
0.020 was rejected as inversion rather than balance: it pushes archers past 0.5
and drops katana to 0.427.

Two properties worth knowing. **Shields pay twice**, because pre-AoS
`GetArmorOffset` counts the shield layer -- inherited from upstream, not chosen,
and it is why katana and tankmage fall hardest. And **mounted costs one third**,
matching what stock already does in both places it charges for movement (48
steps against 16, and `loss /= 3`, WeightOverloading.cs:102,113). That is the
largest hole in the rule: a mounted man in plate largely sidesteps it. The lab
cannot say whether that matters, because the bots never mount.

### 2. `Magic.FocusedMeditation` -- the trance is a roll, not a flag

Stock clears `Meditating` outright on a step, on damage, on a drink, on a swing,
and on anything that reveals you -- which includes **casting**, since `Spell`
calls `RevealingAction` (Spell.cs:797,1159) and that calls `DisruptiveAction`
unconditionally. A duelling mage steps and casts by definition, so a trance was
unreachable in the one fight the leather build is bought for.

Now it is defended by a roll: `hold = (Meditation - 10 * armourOffset) / 100`, so
a GM mage in a robe is always entranced and a tank mage in plate never is. Damage
is the balancing clause -- `break = damage * 0.10 * (100 / Meditation)`, ten
percent a point at GM, so ten points is certain. It survives travel and casting,
not pressure.

| template | tactic | off | on |
|---|---|---:|---:|
| gm-mage | `duel-mage-focus` | 0.233 | **0.283** |
| gm-mage | `duel-mage-legacy` | 0.118 | **0.167** |
| gm-medmage | `duel-mage-focus` | 0.108 | **0.183** |
| gm-medmage | `duel-mage-legacy` | 0.042 | 0.067 |
| archers | `duel-archer` | 0.042 | 0.042 |

Pooled 0.125 to 0.175. Four cells moving together is worth more than any one at
this sample size, and **the archers not moving is the control**: they have no
Meditation, so a Meditation lever must not touch them.

### 3. `Magic.MedResist` -- Meditation defends, armour is a liability

`value = MagicResist + 0.5 * Meditation - 3.0 * armourOffset`, fed to both
`GetResistSkill` and `GetDamageScalar`. The second matters more and is easy to
miss: `GetDamageScalar` reads `MagicResist` **directly** rather than through
`GetResistSkill`, so a hook on one does not reach the other.

| matchup | off | value | parry | contest |
|---|---:|---:|---:|---:|
| mage v tankmage | 0.00 | 0.10 | 0.15 | 0.10 |
| medmage v tankmage | 0.16 | **0.32** | 0.20 | 0.05 |
| mage-str v tankmage | 0.00 | **0.30** | 0.10 | 0.10 |

Both suggested shapes were tried -- the parry formula (`skill/400`, +5% at GM)
and the weapon-swing contest (`ourValue / (theirValue * 2)`). **Neither beats
simply changing the value**, and the reason is arithmetic that should be
remembered before anyone tunes this again: a successful resist multiplies damage
by 0.75, not to zero, so even a perfect resist rate is 25% mitigation, while the
value feeds the damage scalar on *every* hit rather than a quarter of them. The
roll is the small lever. Contest mode also drove caster fights toward stalemate
(undecided 0.9% to 3.2%) and left one mage mirror at 0.89 on twenty fights, which
is probably noise but was not chased down.

### All three together: the 17-class table

6120 duels, 0 faults.

| class | before | after | delta |
|---|---:|---:|---:|
| gm-poisoner | 0.875 | 0.857 | -0.018 |
| gm-macer | 0.856 | 0.843 | -0.013 |
| gm-halberd | 0.809 | 0.768 | -0.041 |
| gm-tankmage | 0.803 | 0.591 | **-0.212** |
| gm-axe | 0.715 | 0.693 | -0.022 |
| gm-fencer | 0.701 | 0.634 | -0.067 |
| gm-katana | 0.675 | 0.553 | -0.122 |
| gm-katana-studded | 0.494 | 0.489 | -0.005 |
| gm-katana-leather | 0.486 | 0.465 | -0.020 |
| gm-tamer | 0.438 | 0.519 | +0.081 |
| gm-alchy | 0.428 | 0.525 | +0.097 |
| gm-bowman | 0.394 | 0.473 | +0.079 |
| gm-archer | 0.338 | 0.429 | +0.092 |
| gm-mage-str | 0.243 | 0.321 | +0.079 |
| gm-medmage | 0.151 | 0.228 | +0.076 |
| gm-mage | 0.091 | 0.134 | +0.043 |
| gm-turtle | 0.000 | 0.000 | 0.000 |

Every class above 0.5 fell and every class below 0.5 rose, which is flattening
rather than reshuffling. Builds inside a 0.35-0.65 band went from **5 of 17 to 9
of 17**, and the standard deviation from 0.268 to 0.228.

**What it did not fix.** The spread barely moved (0.875 to 0.857) because neither
extreme did: `gm-poisoner` is untouched at 0.857 and remains the strongest thing
in the game, `gm-turtle` still wins nothing, and `gm-mage` is still the worst
living build at 0.134 despite gaining 47% of itself. Undecided fights rose from
1.6% to 4.5%.

### The light swordsman: armour is binary

`gm-katana-studded` and `gm-katana-leather` are `gm-katana` with a different suit
and nothing else changed -- including a Parry the leather build can never roll,
left in because respeccing it would have moved two things at once.

| | vs plate melee | vs archers | vs casters |
|---|---:|---:|---:|
| gm-katana-studded | **0.008** | 0.800 | 0.770 |
| gm-katana-leather | **0.008** | 0.700 | 0.780 |

One win in 120 against plate, and **1.000 against every mage template**. There is
no middle: a light melee build is free food for plate and a hard counter to
everything squishy, landing mid-table on a record that is 0.000 against the top
six and near 1.000 against the bottom five. Armour fatigue does **not** rescue it
(0.008 either way) -- the lever rewards kiting, and a swordsman still has to close
and trade, where leather keeps 14.8 damage a hit against plate's 4.7.

### A premise this retired: Greater Heal is not what keeps plate alive

Pre-AoS a damaged caster is disturbed with no expansion gate on the call, and the
only refusal is for a non-player caster -- so a warrior's heal **is**
interruptible, and a tactic built to break it cut tank mage heal completion from
88% to 45%. It changed nothing: 23 wins against the control's 24 of 240.

The reason is that the heal barely matters. Against the five pure-melee builds
`gh_cast == gh_done` in nearly every row, because they hardly cast it: Greater
Heal is 0-8 hit points a fight against **7-55 from potions**. The potion is the
real heal, and per `Config/Healing.cfg` it is "instant, uninterruptible,
drinkable at a dead run, gated only by a 10s shared lock". It cannot be denied at
all. Any future attempt to make plate killable by denying its healing should
start there and not at the spell book.

## 1. Subtractive armour is the spine of this ruleset

Damage per landed hit, by defender's suit, after the armour fixes:

| Attacker | vs leather | vs studded | vs plate | Retained |
|---|---:|---:|---:|---:|
| Kryss (fast) | 14.8 | 16.0 | 4.7 | 32% |
| Katana | 14.0 | 14.6 | 3.8 | 27% |
| Halberd (slow) | 28.4 | 32.5 | 18.9 | **67%** |

A fast low-damage weapon shreds an unarmoured target and is blunted by plate; a
heavy weapon keeps two thirds of its damage. Against plate the Halberd does 4.0x
the Kryss.

**Everything else here follows from that.** Under subtractive armour the
interesting question about any damage source is whether armour applies to it. Two
did not, and each became the strongest thing in the game in turn: explosion
potions, then weapon poison. Both are now fixed the same way -- by making armour
apply.

## 2. Poison: fixed by scaling delivery to damage dealt

`gm-poisoner` and `gm-fencer` are the same build -- same Kryss, same plate, same
700 points -- differing only in Poisoning 100 with a deadly blade against
Wrestling 100. That makes the pair a clean control for what poison is worth.

Against plate-wearing opponents:

| | damage | kill time | dps | gap vs fencer |
|---|---:|---:|---:|---:|
| poisoner, before | 123.3 | 60.8s | 2.03 | **1.53x** |
| fencer, before | 140.8 | 106.1s | 1.33 | -- |
| poisoner, after | 137.1 | 87.2s | 1.57 | **1.21x** |
| fencer, after | 150.4 | 115.7s | 1.30 | -- |

Scaling the delivery roll to post-mitigation damage
(`Ruleset/WeaponPoisonDelivery.cs`) closed most of the bypass: the same-chassis
advantage fell from 1.53x to 1.21x, kill time against plate rose from 60.8s to
87.2s, and the class dropped 0.901 to 0.813.

It is still first and still above the 0.64 line. Poison is now priced roughly
like a good weapon rather than like an exemption from the armour system, which is
the right shape -- whether 0.813 is the right magnitude is a judgement call.

### What did not fix it

Two plausible theories, both tested, both wrong. Recorded so they are not retried:

- **Healing denial.** Restoring heal-through-poison moved the poisoner 0.913 to
  0.901, inside noise. The Heal and Greater Heal spells need Magery, and the
  builds losing to poison -- katana, axe, macer, halberd, fencer -- have none:
  `spells = 0.00` in every one of those matchups. They gained the yellow potion
  alone, while already drinking 7.25 potions a fight.
- **Drunkenness from forced potion spend.** Disabling it entirely moved the
  poisoner 0.901 to 0.908. Not the mechanism.

The second A/B surfaced something separate: **drunkenness currently functions as a
caster buff.** Turning it off cost `gm-mage` 0.122 and `gm-medmage` 0.105 while
helping every potion-drinking melee build by 0.03 to 0.09. It taxes the half of
the roster that drinks.

## 3. Archery: buffed, and now merely bad rather than absent

`gm-bowman` 0.309 to 0.404, `gm-archer` 0.213 to 0.315 -- the largest gains of any
change so far. Archers now beat the caster half of the table and take games off
`gm-mage` (42% and 26%).

They still lose to every melee build, 0-12%. `BaseRanged.OnSwing` will not fire
until `NextMovementTime + 250ms`, so a bow needs standing time that another player
at the same run speed never concedes. Archery remains a tool for fighting things
slower than you; the buff raised the floor without changing that.

## 4. Alchemy is fast rather than strong

`gm-alchy` sits at 0.682 and kills in **9.5s against a 37-63s field** -- four times
faster than anything else, with its mirror resolving in under five seconds. Static
thrown damage took it from 0.790 to 0.658 and it has drifted back to 0.682.

It beats every caster and both archers 88-100% and loses to the heavy weapons. A
glass cannon with a real counter is a healthy shape; the open question is whether
a nine-second average kill is the pace the shard wants.

## 5. Four builds still cannot finish a fight

`gm-turtle` (0.000), `gm-tankmage` (0.032), `gm-mage-str` (0.107) and `gm-medmage`
(0.240) carry 0.39-0.65 stalemate rates.

**`gm-turtle` has never won a single duel in any run of this matrix**, across seven
rulesets and roughly 4,900 fights. It is a no-weapon build: it survives and cannot
kill.

`gm-tankmage` additionally has a tactic bug. `duel-tankmage` hovers outside its own
weapon reach; under the AOS run, swapping it to `duel-melee` moved it from 0.008 to
0.278. **That control has not been re-run since armour, skills, potions and poison
all changed**, so the tankmage row is still not a balance result.

## Measurement traps found the hard way

- **Hit rate from this harness is not real.** `swings`/`swings_hit` are inferred,
  not hooked (`LabTrial.cs:1067-1100`): the counter increments when
  `NextCombatTime` moves forward, and a blow counts as landed only if foe damage
  appears within 200ms. `OnGaveMeleeAttack` is a `BaseCreature` method, so a player
  attacker raises nothing. Under T2A the true hit chance is
  `(atkSkill + 50) / ((defSkill + 50) * 2)` -- **weapon-independent**. Use win rate,
  damage totals and distance instead.
- **Per-template aggregates are not comparable across classes.** The matrix is an
  upper triangle, so `gm-katana` meets all 15 opponents as side A while `gm-turtle`
  meets only itself. Reflect the cells or restrict to a common opponent.
- **An unset field is not a zero, it is a missing experiment.** `gm-tamer` has a
  `pet=` field, it defaults to `-`, and nothing in the batch, the report or the
  logs ever said the tamer was fighting alone. Seven runs of this matrix reported
  a petless tamer as a balance result. Any template whose build depends on a
  batch field needs that field asserted, not defaulted.
- **Templates drift out of the ruleset silently.** When Kryss became a Swords weapon
  and Fencing became the polearm skill, five templates kept declaring the old skill
  and fought at zero. Nothing errored; the matrix produced a clean, plausible table.
  `ml/audit_templates.py` checks this and exits non-zero.

Runs 1 and 2 both produced clean, self-consistent, entirely wrong balance tables.
The mirror diagonal is what separated them -- 0.482, then 0.359, then 0.509. A
matrix without a calibration row cannot tell you which kind you are looking at.

## Why soft mages lose

`gm-mage` and `gm-medmage` lose to every rebuilt warrior. The obvious theories
are that they cannot get a cast off -- casting freezes the caster
(`Spell.BlocksMovement`), any damage disturbs it, and a warrior at equal run
speed closes nine tiles during a 1.75-second energy bolt -- or that a GM
Meditation mage ought to out-sustain anything. Both were tested
(`Config/CombatLabMages.txt`, 2,160 duels, mage always side A, 300-second clock)
and neither is the answer.

**Casts are not being interrupted.** A new `spells_disturbed` column counts damage
landing mid-cast. Against warriors it is **1-3% of casts**. The mage gets its
spells off; when it loses, it loses in a median of **25 seconds**, because it has
**25 hit points** -- T2A max health is Strength, and `gm-mage` has 25. One war
hammer or halberd hit can take all of it. Kiting is not what fails; a warrior only
needs to connect once or twice.

**Meditation does not buy much damage at this era.** `RegenRates` off the AoS path
gives a 100 Int, GM Meditation mage about **one mana per second** (two while
actively meditating, which any action breaks). An energy bolt is 20 mana for
about 30 damage against GM Resisting Spells, so sustained output is capped near
**1.5 damage per second** whatever the tactic does. `gm-medmage`, at 75 Int, gets
0.76 mana per second and about 0.9 DPS.

The control that proves it is `duel-sit`: a warrior that heals, cures and drinks
but never approaches or attacks. Nothing interrupts the mage at all, and still:

| Mage | vs warrior that fights | vs warrior that only heals | DPS vs healer |
|---|---:|---:|---:|
| gm-mage, duel-mage | 28% | 29% of 300s fights | 1.34 |
| gm-mage, energy bolt first | 30% | 38% | 1.31 |
| gm-medmage, duel-mage | 1% | 2% | 0.93 |

A warrior that does nothing but heal survives a GM mage **62-72%** of the time
over five minutes. That is the whole problem.

**The rebuild made it structural.** Every warrior now carries Magery for the
greater heal: 11 mana for 41-50 hit points, cast once and never resisted. The
mage's best trade is 20 mana for about 30 damage, resisted 27% of the time. The
healer is roughly three times as mana-efficient as the nuker, and also carries
fifteen potions. Before the rebuild, a warrior cast one heal and then fought
with its fists, which is part of why mages looked viable.

**The 150-second clock hides most mage wins.** 86% of `gm-mage`'s wins against
warriors land after 150 seconds; none of its losses do. At 150 seconds its decided
win rate against these four warriors is **0.057**; at 300 it is **0.293**. The
class matrix above uses 150 and so understates every slow-burn build.

Re-run at 600 seconds (`Config/CombatLabDuelMatrixLong.txt`, 6,000 duels, 97
timeouts, mirror mean 0.485, max deviation 0.120):

| Class | 150s clock | 600s clock |
|---|---:|---:|
| gm-poisoner | 0.882 | 0.853 |
| gm-macer | 0.814 | 0.798 |
| gm-halberd | 0.807 | 0.765 |
| gm-tankmage | 0.821 | 0.760 |
| gm-axe | 0.685 | 0.641 |
| gm-fencer | 0.602 | 0.613 |
| gm-katana | 0.654 | 0.577 |
| gm-alchy | 0.557 | 0.543 |
| gm-tamer | 0.451 | 0.467 |
| gm-bowman | 0.400 | 0.400 |
| gm-archer | 0.367 | 0.339 |
| **gm-mage** | 0.136 | **0.334** |
| gm-mage-str | 0.149 | 0.242 |
| gm-medmage | 0.124 | 0.169 |
| gm-turtle | 0.000 | 0.000 |

The 600-second table is the one to read. `gm-mage` more than doubles and now
takes 38% off `gm-macer` where overall strength predicts 7% -- the largest upset
in the table (z +8.3). The mage is still bottom quarter; it is no longer
hopeless.

**Two tactic fixes did not help much:**

- *Energy bolt before flamestrike.* `BestNuke` spends 40 mana on a flamestrike
  worth about 34 damage when two bolts are worth 60. Fixing it is worth a few
  points against a healer and nothing measurable against a warrior who fights.
- *Paralyze-kite.* Paralyze is 27 seconds at GM on this ruleset (earlier notes
  calling it a no-op were measured under AoS rules, where it is zero between
  capped players). `duel-mage-para` held warriors paralyzed for 54-101 seconds a
  fight and kept distance at 7.9 tiles instead of 3.2 -- and won *less*, 28%
  against 41% including the turtle, because every paralyze is 14 mana not spent
  on damage and a paralyzed warrior can still drink.

### Spell resistance, now and at T2A

Pre-AoS, chance to resist is the greater of `Resist / 5` and
`Resist - ((Magery - 20) / 5 + circle * 5)`, and a resisted damage spell does half
damage ([UO Second Age wiki](https://wiki.uosecondage.com/Resisting_Spells)).
`MagerySpell.GetResistPercentForCircle` uses that formula and then **halves it**
("seems should be about half of what stratics says"), and `EnergyBolt` and
`FlameStrike` apply x0.75 and x0.6 on a resist rather than x0.5.

Against GM Resisting Spells from a GM mage:

| Spell | Resist chance now | True T2A | Expected damage now | True T2A |
|---|---:|---:|---:|---:|
| Magic Arrow | 39.5% | 79.0% | -- | -- |
| Paralyze | 29.5% | 59.0% | -- | -- |
| Energy Bolt | 27.0% | 54.0% | 30.3 | 23.7 |
| Flamestrike | 24.5% | 49.0% | 33.8 | 28.3 |

Correcting resistance to true T2A would cut GM mage damage against capped
players by about a fifth. It is not what is holding soft mages back, and would
make them weaker.

Also noted: `Spell.CheckCasterDisruption` gives Inscription a 5% casting-focus
chance to ignore a disturb. It is a Stygian Abyss feature with no era gate, so
`gm-mage`'s Inscription is not entirely dead -- just close.

## Two rules that made whole spell schools unmeasurable

Both were found by instrumenting starts against completions -- `cast.EnergyBolt`
counts a cast begun, `done.EnergyBolt` a cast that survived its delay. A spell
that starts, completes, and changes nothing is not a weak spell; it is a spell
being refused somewhere, and until this pair of counters existed the report could
not tell the two apart.

### The eighth circle costs a gem, and no bot was carrying one

This shard charges a gem on top of the reagent list for nine spells
(`Custom/Magic/GemReagents.cs`, on by default): Earthquake a tourmaline, Energy
Vortex an amethyst, Gate Travel a star sapphire, and one each for Resurrection
and the summons. The gem is appended to the spell's own `SpellInfo` at boot, so
it is charged by `ConsumeReagents` inside `CheckSequence` -- at the branch
*before* mana is taken.

Every lab caster carried a `BagOfAllReagents` and no gems at all. The failure
that produces is completely silent: the cast completes, `ConsumeReagents`
returns false, no mana is spent, nothing happens, and the only complaint is a
message sent to a client that does not exist.

It showed up first as arithmetic that could not be true. `duel-mage-quake` was
starting five Earthquakes a fight out of a hundred point mana bar, at fifty mana
each, in fights lasting fifteen seconds. Casts that cost nothing are casts that
never resolved.

With gems in the pack, the same rotation lands **5.24 Earthquakes a fight for
58.7 damage**, against 2.4 before.

#### A wrong conclusion this produced, now retracted

Before the gems were found, this document claimed that area spells are refused
against Innocent targets -- reasoning from `SpellHelper.ValidIndirectTarget`
ending at `Notoriety.Compute(from, to) != Notoriety.Innocent || from.Murderer`,
and from `IsHarmfulCriminal` flagging only the opener. The chain is real code and
the argument was tidy. It was also **wrong about this shard**: Earthquake now
lands 58.7 damage a fight on a blue warrior in a blue-versus-blue duel, so
something in the duel does flag, and the area school is not inert here.

The lesson is worth more than the finding: the casts were failing at a
*shard-specific* rule, and the investigation went looking in upstream spell code.
When a custom ruleset is in play, read `Scripts/Custom/` before reasoning from
stock behaviour -- six gates were eliminated by measurement before anyone checked
the shard's own table.

### Uncontrolled summons are invisible to the rig, and to themselves

`BaseCreature.Summon` calls `SetControlMaster` only when the caller asks for a
controlled creature (BaseCreature.cs:6781). `EnergyVortexSpell` and
`BladeSpiritsSpell` both pass false: they set `SummonMaster` and nothing else, so
the creature never appears in `AllFollowers`, which is where `LabSide.PruneMinions`
looked for it. The rig could not see the vortex it had just paid fifty mana for,
never assigned it a target, and priced its three hundred-odd skill points at zero
borrowed. An energy vortex with no target stands where it was dropped.

Measured before the fix: 1.07 vortices a duel, `done.EnergyVortex` 1.07 -- the
cast resolved every time -- and zero `dmg.pet` on either side of the fight.

A second bug sat in front of that one: `LabSide.CastSummon` aimed at the foe's own
tile, and both summon spells refuse a tile that cannot hold a mobile
(`map.CanSpawnMobile`), which a tile with the foe standing on it never can. So
before that was fixed the creature was not merely unaimed, it was never created.

Consequence: **no summon measurement taken before this point is valid**, including
every `cheese-summon` row in the earlier findings.

### And after both fixes, still no creature has ever been created

Fixing the aim tile and the tracking did not produce a vortex. Instrumented over
240 duels, with a delayed check that scans twenty tiles around the caster four
seconds after every successful cast:

| Counter | Per fight |
|---|---:|
| `cast.EnergyVortex` | 1.10 |
| `done.EnergyVortex` (cast delay survived) | 1.08 |
| `cast.BladeSpirits` / `done.BladeSpirits` | 0.07 / 0.03 |
| `summon.clear` (tile, town and follower slots all pass at cast time) | 1.90 |
| `summon.none` (no creature found afterwards) | 1.05 |
| `summon.spawned` | **never once** |
| borrowed points, `dmg.pet` either side | 0.0 |

267 completed summon casts across two spells, no creature, ever. What that
eliminates, each by measurement rather than by argument:

- **Reagents** -- the vortex needs bloodmoss, black pearl, mandrake root and
  nightshade, and `BagOfAllReagents` stocks all four.
- **The spawn tile** -- `CanSpawnMobile` passes at cast time, and the aim point is
  now the tile the foe is vacating rather than the one it walks into.
- **Town and guarded regions** -- `IsTown` is false at the aim point, and
  `Arena.IsUsable` already refuses to place an arena in a guarded region.
- **Follower slots** -- `Followers + 1` against a `FollowersMax` of 5.
- **Cursor delivery** -- `target_misses` is 0.00; the cursor is answered.
- **The fizzle roll** -- Blade Spirits is fifth circle, a 31.4 to 71.4 window that
  a GM mage never fails, and it produces nothing either. A 50 percent eighth
  circle fizzle cannot explain a 100 percent failure in any case.

Gems were not the answer either, and that is the interesting part. With gems in
the pack the *other* eighth circle spell started working immediately -- Earthquake
went from 2.4 damage a fight to 58.7 -- while the vortex did not move at all:

| Counter, with gems | Per fight |
|---|---:|
| `cast.EnergyVortex` / `done.EnergyVortex` | 2.49 / 2.44 |
| `cursor.EnergyVortex` (spell still pending when the cursor is answered) | 2.44 |
| `aim.spawnable` (target tile accepts a mobile, checked at resolution) | 2.51 |
| `summon.none` | 2.48 |
| `summon.spawned`, `dmg.pet`, borrowed points | **zero** |

586 completed vortex casts in 240 duels, no creature. Eliminated by measurement,
each one: reagents and gems (Earthquake proves both are present and charged), the
spawn tile at resolution, town and guarded regions, follower slots, cursor
delivery, the fizzle roll (Blade Spirits is fifth circle and never fizzles at GM,
and produces nothing either), and spell displacement. Eliminated by reading: the
startup sweep runs only at startup, `ClearArenaLitter` deletes items and never
mobiles, and `BaseCreature.Summon` past its follower check always creates the
creature and returns true.

What separates the two spells is the targeting path: Earthquake acts inside
`OnCast`, while the summons open a cursor and act in `Target`. That is where the
remaining fault must be.

**Summons remain unmeasured on this shard** -- not weak, not strong, untested.
Every EV and Blade Spirits row in this document is void, including the older
`cheese-summon` rows.

### The rotation traps underneath both

Three more, all of which produced believable-looking balance results:

- **Whichever spell is offered first takes the whole mana bar.** Mind Blast costs
  fourteen and Energy Bolt twenty, so a rotation that checks Mind Blast first
  never reaches twenty: 0.02 bolts a duel, and 96 percent of the budget on Mind
  Blast. Moving a banking gate above it merely moved the leak down one line.
- **Meditating whenever there is nothing to cast is fatal.** It roots the mage
  while a warrior closes; those rotations died in seconds where the dribbling one
  kited for 270.
- **A summon tactic that waits for a gap never gets one.** Requiring eight tiles
  before summoning, against a foe that closes at the same speed, is an infinite
  retreat: 0.21 vortices a duel and 0.14 damage a second.

## Where the healing and the damage actually come from

Everything above infers sustain from health bars. This measures it. `LabBot`
attributes every point of healing received, every point of damage taken and
every cast to its source by walking the call stack at the moment it happens, and
`LabTrial` records both sides of each duel, so an upper-triangle matrix still
gives every class its full set of opponents. The batch is
`Config/CombatLabHealSources.txt` -- the 600 second class matrix at repeat 10,
1200 duels -- read with `ml/breakdown_report.py`. Ten fights a cell is far too
thin to read as balance; the repeat-50 table above is still the win-rate table.

### Warriors heal with Greater Heal and potions. Bandages are dead in a duel

Hit points actually restored per fight, by source:

| Class | Greater Heal | Potions | Bandages | Total |
|---|---:|---:|---:|---:|
| gm-fencer | 48.0 | 41.5 | 0.0 | 89.5 |
| gm-katana | 45.5 | 37.2 | 0.0 | 82.8 |
| gm-bowman | 56.1 | 24.7 | 0.0 | 80.8 |
| gm-axe | 41.4 | 30.4 | 0.0 | 71.8 |
| gm-halberd | 30.5 | 26.0 | 0.7 | 57.2 |
| gm-macer | 33.5 | 18.4 | 0.1 | 52.0 |
| gm-tankmage | 18.3 | 33.2 | 0.4 | 51.8 |
| gm-poisoner | 25.6 | 21.5 | 0.2 | 47.3 |
| gm-mage-str | 6.5 | 28.3 | 0.0 | 34.8 |
| gm-medmage | 2.3 | 30.1 | 0.0 | 32.3 |
| gm-mage | 0.5 | 7.0 | 0.0 | 7.4 |

Three things fall out of that column of zeroes.

**Bandages do not exist in a duel.** Not "are weak" -- zero to 0.7 hit points a
fight, for every class that carries a hundred and fifty of them. Combat
bandaging cancels on attacking and on being attacked, and the tactic only starts
one when both sides are disengaged, which in a duel is never. `gm-medmage` pays
for GM Healing and GM Anatomy and gets 2.3 hit points a fight out of Greater
Heal and nothing at all out of the bandages those skills are for.

**Greater Heal is the warrior's sustain, and it is not resistable.** 11 mana for
41 to 50 points, cast in 1.25 seconds. Warriors spend 53 to 66 percent of all
the mana they spend on it and the rest on Cure; no warrior casts a damage spell.

**The mage is the build that cannot heal.** `gm-mage` restores 7.4 points a
fight. It has 25 maximum hit points and cannot spare 11 mana, so it drinks a
potion and the potion is on a ten second lock. The soft mage is not out-healed,
it is unhealed.

### Mages spend half their mana on Poison and nearly all the rest on Magic Arrow

Casts started per fight, and where the mana goes:

| Class | Mana/fight | Poison | MagicArrow | Fireball | MindBlast | EnergyBolt | Flamestrike | GreaterHeal+Cure |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| gm-mage | 203.6 | 44% | 39% | 5% | 8% | 0% | 0.4% | 1% |
| gm-medmage | 190.5 | 41% | 46% | 5% | 3% | 1% | 2% | 1% |
| gm-mage-str | 228.6 | 36% | 51% | 5% | 0% | 2% | 3% | 2% |
| gm-tankmage | 126.0 | 0% | 0% | 0% | 0% | 1% | 65% (+27% Explosion) | 7% |

`gm-mage` starts twenty Magic Arrows and ten Poisons a duel and essentially
never lands an Energy Bolt. That is `DuelMageTactic` doing exactly what it was
written to do, and it is wrong twice:

- **Poison is a 90 mana habit that buys 18 damage.** The rotation recasts it
  whenever the target is not poisoned; warriors cure about 1.4 times a fight and
  heal straight through the rest, because T2A heal-through-poison was restored
  on this shard. It was written when poison suppressed healing. It no longer
  does, so poison is now the single largest line in the mage budget for the
  worst damage per mana on the board.
- **The mage never banks mana, so it never casts its good spells.** The nuke
  choice runs down a ladder to Magic Arrow at 4 mana, and the tick fires the
  moment 4 mana exist. Mana never reaches the 20 for an Energy Bolt, let alone
  the 40 for a Flamestrike.

### Meditation cannot be used in a duel at all

This is the answer to "with Meditation they should sustain massive damage".
`Mobile.Move` calls `DisruptiveAction` on every successful step
(Mobile.cs:3410), and so do taking damage (5643), drinking (4446) and swinging
(BaseWeapon.cs:1682). Meditation is broken by moving. A kiting mage steps
constantly by definition, so it only ever gets the standing regeneration rate.

Standing GM regeneration at T2A is `medPoints = (Int + Med)/2` into
`7 - 239*mp/2400 + 19*mp^2/48000` seconds per mana (RegenRates.cs), plus an
armour offset, halved while actually meditating:

| Build | Pool | Mana/s standing | Mana/s meditating | Armour offset |
|---|---:|---:|---:|---|
| gm-mage, gm-tamer | 100 | 1.00 | 2.00 | leather, 0 |
| gm-medmage, gm-alchy, gm-mage-str | 75 | 0.76 | 1.52 | leather, 0 |
| archers | 50 | 0.29 | 0.58 | studded, 1.7 s |
| warriors, gm-tankmage | 50 | 0.14 | 0.14 | plate, 9.2 s |

So the mage's ceiling is one mana per second, and Meditation -- the skill the
whole leather build is paid for -- contributes only the difference between
`medPoints` including it and not. The doubling is unreachable while kiting.

### The one exception: meditate inside a paralyze

A paralyzed warrior cannot chase, which is the only circumstance in a duel that
lets a mage stand still on purpose. The hold is `7 + Magery * 0.2` seconds --
twenty-seven at GM, about twenty when resisted -- and standing in it at the
meditating rate is forty to fifty mana the standing rate could never have paid
for.

The rule that makes it work is the one that looks wrong: **do not attack while
the hold is up**. `Mobile.Damage` clears `Paralyzed`, so a single bolt trades the
rest of the trance for thirty damage. `duel-mage-paramed` therefore spends the
hold banking and unloads only once it lapses, which is what separates it from
`duel-mage-para`, an earlier attempt that kited and nuked through the hold and
measured worse than doing nothing.

Measured, it does exactly what it says: 1.09 paralyzes started a duel, 1.00
completed, and the foe spends **24.9 seconds of a 45.4 second fight frozen** --
more than half the fight. The mana engine works.

It is still not enough. It places mid-table: 0.092 decided for `gm-medmage` and
0.083 for `gm-mage`, against 0.133 for a rotation that simply banks mana and
throws bolts. Buying the trance costs fourteen mana and the whole hold's worth of
offence, and what it buys back is about forty mana -- two bolts, sixty damage --
against a warrior who heals ninety a fight. It converts a standing-still problem
into a damage-race problem the mage still loses.

### Damage per mana, and why Flamestrike is the wrong opener

GM caster against GM Resist, from the damage rolls and
`MagerySpell.GetResistPercentForCircle`:

| Spell | Mana | Cast+recovery | Resisted | Avg damage | Damage/mana | Burst DPS |
|---|---:|---:|---:|---:|---:|---:|
| Mind Blast (vs 100/75/50) | 14 | 2.25 s | 30% | 21.3 | 1.52 | 9.5 |
| Energy Bolt | 20 | 2.50 s | 27% | 30.3 | 1.52 | 12.1 |
| Explosion | 20 | 2.50 s | 27% | 31.2 | 1.56 | 12.5 |
| Lightning | 11 | 2.00 s | 32% | 14.7 | 1.34 | 7.4 |
| Fireball | 9 | 1.75 s | 34% | 11.9 | 1.32 | 6.8 |
| Magic Arrow | 4 | 1.25 s | 40% | 5.0 | 1.24 | 4.0 |
| Flamestrike | 40 | 2.75 s | 24% | 33.8 | **0.85** | 12.3 |

Flamestrike is the worst damage per mana in the book and `BestNuke` reaches for
it first whenever 40 mana exist. At one mana per second that is a 40 second
savings plan spent on 33.8 damage. Energy Bolt is 80 percent more efficient.

### And the high circles lose casts outright

The table above assumes every cast lands. They do not. `CheckFizzle` rolls the
caster's Magery against a window from `MagerySpell.GetCastSkills`, which is
`avg = (100/7) * circle` with an offset of 20 either side -- so the window
marches up the circles while GM Magery stands still:

| Circle | Spell | Skill window | Success at GM Magery |
|---|---|---|---:|
| 5th | Energy Bolt | 51.4 - 91.4 | 100% |
| 6th | Flamestrike | 65.7 - 105.7 | 86% |
| 7th | Earthquake, Energy Vortex | 80 - 120 | **50%** |

A GM mage fizzles one in every two eighth-circle spells. Fifty mana is the most
expensive thing it can buy and it is a coin flip, on top of being the slowest
cast to be interrupted in and -- for the area spells -- refused against an
Innocent target anyway. Flamestrike's real cost is 40 mana for 0.85 damage per
mana at 86 percent, so about 0.73 per mana delivered; Energy Bolt never fizzles
at all. That widens the gap between them from 80 percent to well over double.

Against this, Greater Heal restores 4.14 points per mana and cannot be resisted.
A warrior's mana is worth three times what a mage's mana is worth, and that --
not interruption, not kiting -- is the arithmetic the soft mage is losing to.

Measured, per fight, over all opponents:

| Class | Spell damage dealt | Mana on damage spells | Realised damage/mana |
|---|---:|---:|---:|
| gm-mage | 97.3 | 111.6 | 0.87 |
| gm-mage-str | 106.9 | 142.6 | 0.75 |
| gm-medmage | 83.5 | 110.4 | 0.76 |
| gm-tankmage | 32.8 | 117.4 | 0.28 |

The realised figures sit below the table above because they carry the resisted
casts, the disturbed casts and the overkill. They exclude the poison mana
entirely, which is why the mage budget line is the more damning of the two.

### A tank mage barely casts, which decides the Meditation-resist question

`gm-tankmage` spends 126 mana a fight, 92 percent of it on Flamestrike and
Explosion, for 32.8 spell damage -- 0.28 per mana, the worst on the board -- and
deals 120.6 of its 153.4 damage with the War Hammer. It is a warrior that
occasionally throws a spell, and its pool refills at 0.14 mana per second in
plate. Any rule that taxes a caster's offensive spells by the armour they wear
therefore barely touches it.

## Resist formula candidates

`Resisting Spells` currently rolls the defender's Resist against the caster's
**Magery** and the spell's circle. Meditation is not in the formula anywhere,
and neither is armour: plate costs a caster mana regeneration and dexterity, and
nothing else. Energy Bolt average damage against GM Resist, and the Paralyze
resist chance, under each candidate:

| Option | soft -> warrior | soft -> tankmage | soft -> archer | soft -> soft | tankmage -> soft |
|---|---:|---:|---:|---:|---:|
| Now | 30.3 (27%) | 30.3 (27%) | 30.3 (27%) | 30.3 (27%) | 30.3 (27%) |
| True T2A | 23.7 (54%) | 23.7 (54%) | 23.7 (54%) | 23.7 (54%) | 23.7 (54%) |
| A: caster armour-modified Med replaces Magery | 23.7 (54%) | 23.7 (54%) | 23.7 (54%) | 23.7 (54%) | 20.5 (74%) |
| B: hit-chance contest, `(R+50)/((P+50)*2)` | 24.4 (50%) | 24.4 (50%) | 24.4 (50%) | 24.4 (50%) | 20.3 (75%) |
| C: parry-style, armour on the defender | 36.3 (5%) | 36.3 (5%) | 26.6 (40%) | 23.7 (54%) | 23.7 (54%) |
| D: B and C together | 32.5 (25%) | 32.5 (25%) | 25.8 (45%) | 24.4 (50%) | 20.3 (75%) |

Armour-modified Meditation is `Med - 10 * GetArmorOffset`, which is 100 in
leather and 0 in plate. Parry-style defence is `Resist - 2 * (scaled
med-blocking AR)`, after `BaseShield.OnHit`: 100 in leather, 86 in studded, 26
in plate.

Read the columns, not the rows. **A and B only change the tank mage's column**,
because they tax the caster and the soft mage is already at full Meditation in
leather. They would cut a tank mage's spell damage by about a third -- of the
0.28 damage per mana it was already the worst in the game at, for 21 percent of
its output. They do nothing for a soft mage against a warrior, which is the
matchup the gap is actually in.

**C is the option that moves the matchup asked about.** Putting the defender's
armour into their resistance, exactly as a shield's own AR is subtracted from
Parry, raises a soft mage's Energy Bolt against a plate warrior from 30.3 to
36.3 and drops that warrior's resist chance from 27 percent to 5. It does not
touch mage against mage. The cost is that it also makes tank mages, who are
melee builds, much easier to nuke, and that Paralyze against anyone in plate
becomes near-automatic, which is its own cheese.

None of these touch Greater Heal, because friendly spells never roll resist.
The warrior sustain measured above is untouched by every row of this table.

## A shard crash found by a long duel

The first 600-second run of this matrix crashed the lab shard 3,174 duels in:

    System.ArgumentOutOfRangeException
       at Server.Custom.Healing.Drunkenness.Clear(Mobile m)
       at Server.Items.BaseBeverage.HeaveTimer.OnTick()

`Drunkenness.Clear` walked `SkillMods` by index and called `RemoveSkillMod` on
each drunk penalty. `RemoveSkillMod` runs `ValidateSkillMods` first, which drops
every mod whose condition has lapsed -- and a `DrunkSkillMod` lapses the moment
BAC reaches zero, which is exactly when the heave timer calls `Clear`. The first
removal stripped every penalty at once and the next index read past the end.
`Clear` now iterates a snapshot.

This is not a lab bug. It fires for any character who drinks past the onset and
then sobers up, and it would take the live shard down. 150-second duels never
got a potion drinker all the way back to zero BAC; a 600-second one did. The
crash handler restarted the shard without its batch, so a run that stops with no
summary CSV and a `Crash *.log` in the shard root is this, or its cousin.

## What to run next

- **Re-cut the melee templates.** The weapon sweep says `gm-fencer` and
  `gm-katana` are built around two of the worst weapons in the game, and that
  four templates carry a Parry skill that does nothing without a shield. Until
  those are fixed the class table is measuring loadout mistakes as class balance.
  See [FINDINGS-WEAPONS.md](FINDINGS-WEAPONS.md).
- **Answered: the soft mage is weak, and it is not a damage problem.** Eight
  rotations were crossed against the top six classes, 20 duels a cell, 1920
  duels, no faults (`Config/CombatLabMageFix.txt`). Decided win rate, meaned over
  the six foes:

  | Rotation | gm-mage | gm-medmage | Wins / 240 |
  |---|---:|---:|---:|
  | `duel-mage-legacy` (poison, spend on sight) | **0.142** | 0.092 | 28 |
  | `duel-mage-paramed` (paralyze, meditate in the hold) | 0.042 | **0.100** | 17 |
  | `duel-mage-bank` (poison, hold 20 for a bolt) | 0.075 | 0.058 | 16 |
  | `duel-mage-eb` (no poison, Energy Bolt only) | 0.051 | 0.027 | 9 |
  | `duel-mage-nopoison` | 0.017 | 0.025 | 5 |
  | `duel-mage-ev` (summons -- **broken, see above**) | 0.017 | 0.008 | 3 |
  | `duel-mage` (no poison, bank to 20) | 0.017 | 0.000 | 2 |
  | `duel-mage-quake` (Earthquake) | 0.000 | 0.000 | **0** |

  The rotation that deals the most damage wins the least. `duel-mage-quake` puts
  62.0 damage a fight into the foe, the highest of any rotation measured, and
  wins nothing at all in 230 decided duels. The mage does not lose for want of
  damage: it has 25 hit points, cannot afford an 11 mana Greater Heal, and dies
  while the warrior restores about 90 a fight at 4.14 unresistable points per
  mana. Every rotation that paused to convert mana into a bigger spell died
  sooner than the one that dribbled Magic Arrows and never stopped moving.

  So do not buff Flamestrike to fix the mage. It would land mostly on
  `gm-tankmage`, which is already fourth in the class table, and it treats a
  survivability problem as a damage one.

- **Find why summons never spawn.** Six gates eliminated by measurement, three
  more by reading, and 586 completed vortex casts have produced no creature. The
  difference from Earthquake -- which works -- is the targeting path: summons act
  in `Target` behind a cursor rather than in `OnCast`.
- **Poison is now the whole problem.** `gm-poisoner` sits at 0.857 after three
  levers that moved everyone else, and nothing measured so far touches it.
- Close the mounted hole in ArmourFatigue, or decide it is correct that a
  knight can ride a kiter down.
- Hidden casting rolled off Stealth and Meditation, with a detect roll for
  everyone -- a survival axis for squishy builds that does not exist yet.
- ~~Prototype resist option C~~ -- done, as `Magic.MedResist`; the defender's
  armour is subtracted from the defensive value. See above.
- (superseded) Prototype resist option C (defender's armour subtracted from Resist, as a
  shield's AR is from Parry) behind a config flag, and re-run this matrix. Watch
  Paralyze: near-automatic holds on anything in plate is the obvious cheese.
- Re-run the `duel-tankmage` control; the tankmage row is still unresolved.
- The cheese sweep: `cheese-*` tactics against this baseline.
- Decide whether `gm-turtle` should be able to win anything at all.
- Opening distance as an axis -- everything here is `start=6`.
- `gm-bard`, with the fast clock off.
- Re-tune `gm-*` for T2A: their AOS property jewels (HitChance, DefendChance,
  SwingSpeed, DamageIncrease, BonusHits) and `ResistanceMod` offsets are inert
  under this ruleset.
