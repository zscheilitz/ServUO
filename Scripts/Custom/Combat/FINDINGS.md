# What the lab found

Measured with [CombatLab](README.md) against pub57 at expansion `EJ`, five trials
per cell. Raw CSVs are in `Logs/CombatLab/`.

The reference player is the `melee` template: 125/125/25, 120 in Swords, Tactics,
Anatomy, Parry, Healing and Resist, capped 70 resistances, a 45/45/40/100 suit,
an exceptional katana, 200 bandages and 40 potions. That is an endgame character,
and it is the *easiest* case for the content -- a real shard population is mostly
weaker than this.

Five trials per cell is enough to separate "zero" from "not zero", which is what
most of these findings turn on. It is not enough to argue about a 20% difference
in damage taken; where that matters it is flagged.

## 1. No melee spawn in the game can touch a player who walks away

The `flee` control does one thing: run, never fight, never heal.

| Spawn | AI | Deaths | Damage taken |
|---|---|---:|---:|
| Orc | melee | 0/5 | **0** |
| Troll | melee | 0/5 | **0** |
| OgreLord | melee | 0/5 | **0** |
| EarthElemental | melee | 0/5 | **0** |
| Cyclops | melee | 0/5 | **0** |
| Lich | necromage | 2/5 | 176 |
| Daemon | mage | 2/5 | 159 |
| Dragon | mage | 3/5 | 150 |
| Balron | mage | 3/5 | 157 |

Not "low" -- exactly zero, across 25 trials of two minutes each. Mean separation
held steady around 10-12 tiles, so the player was outrunning them, not cornered.

This is arithmetic, not luck. `SpeedInfo.GetSpeedsNew` floors a wild creature at
`MinDelayWild` = 400ms per step regardless of Dex
([SpeedInfo.cs:13-16](../../Mobiles/AI/SpeedInfo.cs#L13-L16)), and a running
player on foot takes 200ms ([Mobile.cs:3063-3066](../../../Server/Mobile.cs#L3063-L3066)).
Every monster on the shard is exactly half the speed of the slowest thing that
can run from it, and a quarter the speed of one on a horse.

The same table names the counter: **casters**. A spell does not care how far away
you are, and the four caster spawns killed a fleeing player 40-60% of the time.
That split -- melee AI harmless, mage AI lethal -- is the most load-bearing fact
in the combat model, and nothing communicates it to a player.

## 2. Kiting is the cheese, and it is free

Same archer, same spawn, two tactics. `standfight` shoots from where it stands
and lets the spawn close; `kite` holds 6-9 tiles.

| Spawn | AI | standfight: win, kill, damage | kite: win, kill, damage |
|---|---|---|---|
| Orc | melee | 5/5, 4.8s, 0.4 | 5/5, 6.1s, **0** |
| Troll | melee | 5/5, 7.3s, 1.0 | 5/5, 8.2s, **0** |
| EarthElemental | melee | 5/5, 5.2s, 0 | 5/5, 7.7s, **0** |
| Cyclops | melee | 5/5, 14.2s, 13.6 | 5/5, 25.0s, **0** |
| OgreLord | melee | 5/5, 46.6s, 116.4 | 5/5, 53.9s, **0** |
| Lich | necromage | 5/5, 9.4s, 14.6 | 5/5, 28.1s, 44.8 |
| Daemon | mage | 5/5, 24.7s, 34.2 | 5/5, 35.7s, 44.2 |
| Dragon | mage | 5/5, 48.8s, 155.0 | 4/5, 78.1s, 70.0 |
| Balron | mage | 0/5, -, 510.8 | 0/5, -, 235.2 |

**OgreLord is the whole finding in one row.** Fought honestly it costs 116 damage
-- a real fight, two thirds of the health bar. Kited, it costs *nothing at all*,
five times out of five, for seven extra seconds.

Against caster spawns kiting roughly halves incoming damage but never zeroes it,
and it costs enough duration that it is a trade rather than a free win. That is
what a healthy answer looks like.

## 3. Hit-and-run is a trap, not an exploit

The obvious melee cheese -- be in reach only during your own swing -- does not
work, and is worse than standing still.

| Spawn | standfight kill / damage | hit-and-run kill / damage |
|---|---:|---:|
| Orc | 3.6s / 0.6 | 4.1s / 0.0 |
| EarthElemental | 4.8s / 1.2 | 5.8s / 2.6 |
| Troll | 6.6s / 2.6 | 8.5s / 1.4 |
| Lich | 7.1s / 3.8 | 9.9s / 9.0 |
| Cyclops | 13.4s / 14.8 | 15.9s / 21.6 |
| Daemon | 19.0s / 24.0 | 24.1s / 35.8 |
| OgreLord | 34.2s / 125.6 | 43.2s / 106.2 |
| Dragon | 41.9s / 137.0 | 51.7s / 125.2 |
| Balron | 28.8s / 224.6 (1/5) | 66.9s / 353.6 (1/5) |

Roughly 25% slower everywhere, and damage taken is a coin flip rather than an
improvement.

The reason is in the swing timer: out of reach, `CombatTimer` returns **without
advancing `m_NextCombatTime`**
([Mobile.cs:2070-2073](../../../Server/Mobile.cs#L2070-L2073)). The enemy swing
is not skipped, it is *banked*, and lands the instant you step back in. Both
sides bank equally, so the only thing the manoeuvre changes is the travel time
added to your own cycle.

Worth stating plainly because it is the opposite of the folk wisdom: the
exploitable axis is **range**, not **timing**.

## 4. The difficulty ladder, in damage per second

From the `passive` control -- stand still, never fight back, never heal:

| Spawn | Incoming DPS | Killed a 162hp target in 120s |
|---|---:|:--:|
| Orc | 0.26 | no |
| Troll | 0.44 | no |
| EarthElemental | 0.66 | no |
| Cyclops | 1.31 | 2/5 |
| Lich | 2.16 | 4/5 |
| Daemon | 2.23 | 5/5 |
| OgreLord | 2.92 | 5/5 |
| Dragon | 3.80 | 5/5 |
| Balron | 7.89 | 5/5 |

A 30x spread, which is healthy. The notable part is the bottom: an Orc needs
**ten minutes** to kill a naked, motionless, non-healing endgame character.
Below Cyclops the reference player has no failure state at all, with or without
tactics. That content is not difficulty, it is duration.

## 5. A mirror melee duel cannot resolve

Bot versus bot, `melee`/`standfight` both sides, three trials: 815 damage
exchanged each way and **nobody died** inside three minutes.

Bandage throughput is roughly 30 hp per 4s, about 7.5 hp/s. Mirror-melee damage
measured 4.5 hp/s after misses and 70 resistances. Sustain beats damage, so the
fight has no end state.

This is the mechanical reason real UO PvP is built on burst -- specials, spell
chains, poison, disarm -- rather than on sustained swings. It also means any PvP
tuning done only against sustained melee will mislead.

---

# What was changed, and whether it worked

See [MobAI](../MobAI/README.md) for the implementation. Finding 1 is the only one
describing a structural hole rather than a tuning value, so it is the one
addressed. Three levers were measured against the same batch on one live shard.

| | flee: damage / duration | kite OgreLord: win, kill, damage |
|---|---|---|
| **baseline** | 0 / never resolves (180s) | 5/5, 53.9s, 0 |
| **chase**, floor 0.22 | 4-74 / resolves 55-120s | 5/5, 54.0s, 0 |
| **chase**, floor 0.18 | -- | 5/5, 53.0s, 0 |
| **give up + heal** | 0 / resolves 28s, foe breaks off | 4/5, 82.9s, 0 |
| **spawn given AI_Mage** | -- | 5/5, 48.5s, 8.8 |

**Chase fixes fleeing and does nothing for kiting.** Accelerating a frustrated
pursuer turns "run away forever, untouched" into a real chase that lands 4-74
damage. But it does not touch kiting even at floor 0.18, which is *faster than a
running player* -- because a kiter does not need to outrun anything, only to
maintain a gap it re-opens whenever the gap closes. Speed is the wrong axis.

**Give-up is the lever that taxes kiting.** Breaking off and healing turned a
guaranteed 54-second OgreLord kill into 83 seconds with a failure. It does not
make kiting dangerous -- damage taken is still zero -- it makes it unreliable and
slow, which is the honest thing a speed-capped melee monster can do.

Give-up needs its cooldown. Without one the lever measured *identical to being
switched off*: the creature clears its combatant and re-acquires the same player
on the very next think, because `FightMode.Closest` still sees them ten tiles
away. The first A/B run of this looked like a null result and was not.

**Ranged retaliation works in principle and not in practice.** Repointing Troll,
Cyclops and OgreLord at `AI_Mage` moved kiting damage off zero -- 0.8, 7.6 and
8.8 -- but 8.8 on a 162 point health bar is not a tax. The AI flag is not the
missing piece; Magery skill and a mana pool are. Dragon and Balron punish kiting
because they can actually cast, not because of which enum they carry.

## 6. Slowing players to 300ms taxes kiting but does not close it

[Movement](../Movement/README.md) proposes `RunFoot = 300`, a uniform 1.5x. That
is now implemented (off by default) in `Speeds.cs`, and here is what it does to
kiting. Both arms with combat bandaging active.

| Cell | RunFoot 200 | RunFoot 300 |
|---|---|---|
| kite Troll | 5/5, 8.2s, 0 | 5/5, 13.9s, 0 |
| kite Cyclops | 5/5, 25.6s, 0 | 5/5, **97.4s**, 8.2 |
| kite OgreLord | 5/5, 52.4s, 0 | 5/5, 76.8s, 0 |
| flee, all three | 0 damage, never resolves | 0 damage, never resolves |

Kill times go up 1.7x to 3.8x, and Cyclops stops being a clean sweep. The reason
is the archery rule rather than the speed itself: `BaseRanged.OnSwing` will not
fire until `NextMovementTime + 250ms` has passed
([BaseRanged.cs:61-66](../../Items/Equipment/Weapons/BaseRanged.cs#L61-L66)), and
each step now buys 300ms of that budget instead of 200. A kiter gains 100ms of
slack per step against a 400ms pursuer instead of 200ms -- the standing time it
needs to shoot is unchanged, so the shots per minute roughly halve.

But it is still 5/5 wins at essentially zero damage against pure melee, and
**fleeing is completely untouched** -- 300 still beats 400. Slowing players makes
kiting tedious, not dangerous. Good enough if kiting a lone melee spawn is meant
to be allowed; not a fix for the structural hole.

## 7. One caster escort closes the hole completely

The combined-arms idea, measured. Same archer, same tactic, 300ms, one Lich added
to the pull.

| Pull | Win | Deaths | Kill | Damage taken | Clean |
|---|---|---:|---|---:|---:|
| Troll | 5/5 | 0 | 11.5s | **0** | 5 |
| OgreLord | 5/5 | 0 | 85.8s | **0** | 5 |
| Cyclops | 5/5 | 0 | 91.0s | 21.2 | 1 |
| Troll + Lich | **0/5** | 1 | -- | 423.8 | 0 |
| Cyclops + Lich | **0/5** | 2 | -- | 323.0 | 0 |
| OgreLord + Lich | **0/5** | 1 | -- | 366.6 | 0 |
| Troll + Troll + Lich | **0/5** | 1 | -- | 413.8 | 0 |

A total reversal, and by far the largest effect of anything measured here. One
escort turns a guaranteed zero-damage win into zero wins and 320-420 damage
taken. It does it without touching speeds, AI, or any creature's stats -- the
melee half still cannot reach a kiter, it simply no longer matters that it can't.

**It may be too strong.** Zero wins in twenty trials is not "kiting is now
costly", it is "this pull is not killable by an archer" -- and note Troll+Lich is
*worse* for the player than OgreLord alone, despite the Troll being trivial.
Most of those are timeouts rather than deaths: the archer survives on bandages
but never gets to stand still long enough to shoot. The balance point is
somewhere below a full Lich, and this is the knob to explore -- a weaker caster,
a shorter spell list, or one escort per several melee.

## Recommendation

Ship **give-up with the heal and the cooldown** as the general answer: it costs
nothing to spawns that are already reachable, and it removes the free kill from
every spawn that is not.

Treat **chase** as a separate, smaller decision about whether fleeing should be
free. It works, and at floor 0.22 a runner still escapes -- just not for nothing.
It interacts directly with the [Movement](../Movement/README.md) proposal and
should be argued alongside it, not folded in here.

Do not expect an AI swap to fix kiting. If specific spawns should be able to
answer at range, they need the stats for it, which is a content pass.

## 6. Slowing players to 300ms/tile makes kiting expensive, not risky

[Movement](../Movement/README.md) proposes 1.5x on every player movement
constant. That is now implemented (`Config/Movement.cfg`, off by default) and
measurable. Same cells, same shard, same healing rules, `RunFoot` 200 vs 300:

| | 200ms: win, kill, damage | 300ms: win, kill, damage |
|---|---|---|
| kite Troll | 5/5, 8.2s, **0** | 5/5, 13.9s, **0** |
| kite Cyclops | 5/5, 25.6s, **0** | 5/5, 97.4s, 8.2 |
| kite OgreLord | 5/5, 52.4s, **0** | 5/5, 76.8s, **0** |
| standfight Troll | 5/5, 7.2s, 4.2 | 5/5, 7.3s, 2.2 |
| standfight Cyclops | 5/5, 15.2s, 16.2 | 5/5, 16.6s, 20.8 |
| standfight OgreLord | 3/5, 41.4s, 146 | 5/5, 39.3s, 85 |
| flee, all three | 0 damage, never resolves | 0 damage, never resolves |

Kiting gets substantially more expensive: Cyclops goes from 26 seconds to 97, a
3.8x tax, and starts taking damage for the first time. Troll 1.7x, OgreLord 1.5x.

The mechanism is the archery stand-still rule interacting with the speed cut.
`BaseRanged.OnSwing` will not fire until `NextMovementTime + 250ms` has passed
([BaseRanged.cs:61-66](../../Items/Equipment/Weapons/BaseRanged.cs#L61-L66)), and
every step now buys 300ms of that budget instead of 200. Against a 400ms spawn
the archer's spare time per step falls from 200ms to 100ms -- its margin halves,
so it must choose between distance and shots far more often.

**But it stays safe.** Troll and OgreLord still cost exactly zero damage, and
fleeing is completely untouched: 300 still beats 400, so a running player is
still never caught. The change converts a free win into a slow win. It does not
introduce risk, and it cannot -- as long as the player is faster at all, a spawn
whose only attack needs adjacency has no move.

By the stated bar -- *still ok if kiting works against a lone enemy* -- this is
the intended outcome.

`standfight` against OgreLord is the noisy cell here and has now read 68, 85,
116 and 146 across four runs; do not read the 146 -> 85 column as an effect.

## 7. One ranged escort closes the hole that speed could not

Mixed pulls, `RunFoot=300`, archer kiting:

| Pull | Win | Duration | Damage taken |
|---|---|---:|---:|
| Troll alone | 5/5 | 11.5s | **0** |
| Cyclops alone | 5/5 | 91.0s | 21 |
| OgreLord alone | 5/5 | 85.8s | **0** |
| Troll + Lich | 0/5 | 199s | 424 |
| Cyclops + Lich | 0/5 | 160s | 323 |
| OgreLord + Lich | 0/5 | 196s | 367 |
| Troll + Troll + Lich | 0/5 | 227s | 414 |

Adding a single necromage turns an 11-second free kill into a fight the archer
does not win. Read the outcomes rather than the win column, though: 13 of those
20 trials were **timeouts, not deaths** -- 5 were losses. The archer survives on
62 bandages and 11 potions per fight and simply never gets to shoot, because
healing keeps pre-empting its attack.

So a caster escort is the lever that actually denies kiting, and it is far more
effective than any speed number. Two things worth being careful about:

- A stalemate is better than a free kill but it is not obviously *good*. The
  desirable outcome is a fight the player can win by playing well; this is a
  fight nobody wins. One Lich per pull is probably too much.
- Part of that swing is the new [combat bandaging](../Healing/README.md) rule
  removing the archer's ability to heal and fight at once. The escort and the
  healing change are multiplying here, and they were not measured apart.

## Caveats

### The healing rules changed mid-session

[Combat bandaging](../Healing/README.md) landed at 00:29 and
[potion limits](../Healing/README.md) at 00:55, partway through these runs. Every
table above is labelled by when it was measured:

| Runs | Combat bandaging | Potion limits |
|---|:--:|:--:|
| Findings 1-5, and the baseline/chase A/B arms | no | no |
| The give-up arm and the AI_Mage arm | **yes** | no |
| The speed comparison below | **yes** | no |

This matters most where a tactic heals. `OgreLord` + `standfight` reads 68.6
damage pre-nerf, 116.2 and then 146.0 post-nerf, with the win rate falling from
5/5 to 3/5 and bandage use rising to 20 per fight. I previously called that
sample noise; it is not, it is the bandaging change arriving, and the direction
is exactly what that change was built to do.

The `flee` and `kite` cells are unaffected -- `flee` never heals, and `kite`
took zero damage so there was nothing to heal -- so the pursuit A/B conclusions
stand. Findings 2 and 5 do not: **the mirror-duel stalemate in finding 5 is a
description of stock bandaging, which is precisely what has now been removed.**
It wants re-running, and it should now resolve.
- Findings 1, 3 and 4 were measured on Trammel, 2 and 5 on Felucca. Map rules
  gate player-versus-player only, so PvE numbers are comparable; duels are not
  possible on Trammel at all (see the README).
- The arena floor is flat and empty. Terrain cheese -- doorways, LOS breaks,
  pulling through walls -- is not represented and is likely the next-largest hole.
- No weapon specials, no pets, no party. A tamer is the strongest real template
  and is absent entirely.
- Potion moderation ([HealPotionLimits](../Healing/README.md), 00:55) landed after
  every run here and is in none of these numbers. The escort trials leaned on 11
  potions a fight, so that cell in particular will move.
