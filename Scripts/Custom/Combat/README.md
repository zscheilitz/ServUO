# CombatLab

Runs fights, headlessly, and writes down what happened.

The shard has design notes that turn on combat numbers nobody has measured --
[Movement](../Movement/README.md) argues about player speed against animal
speed, [Fauna](../Fauna/README.md) about whether prey can outrun you. Both end
with some version of *test it before committing to the numbers*. This is the
thing that tests it.

It needs no client. A batch is a text file, a run is one process that exits when
the batch drains, and the output is two CSVs.

## Running one

Two ways. Prefer the first.

### Keep one shard up and talk to it

Start the shard normally and append lines to `Logs/CombatLab/control.txt`; the
replies appear in `control.txt.out`. A whole session of experiments then costs
one world load instead of one per batch, and a GM can be logged in watching the
arenas the entire time.

    .\ServUO.exe

    # from anywhere -- a shell, an editor, another tool
    echo "set map Felucca"                        >> Logs/CombatLab/control.txt
    echo "batch Config/CombatLabBatch.txt"        >> Logs/CombatLab/control.txt
    echo "duel melee standfight mage nuke 5"      >> Logs/CombatLab/control.txt
    echo "set giveup on"                          >> Logs/CombatLab/control.txt
    echo "ai Troll AI_Mage"                       >> Logs/CombatLab/control.txt

| Command | Effect |
|---|---|
| `batch <file>` | Run a batch file |
| `run <template> <tactic> <foe> [count] [repeat]` | One ad-hoc cell |
| `duel <t1> <tac1> <t2> <tac2> [repeat]` | Bot versus bot |
| `set <key> <value>` | `chase`, `giveup`, `giveupheals`, `floor`, `grace`, `ramp`, `giveupseconds`, `concurrency`, `timeout`, `map`, `fast` |
| `ai <Creature> <AIType>` | Repoint live spawns *and* everything spawned after |
| `weapons` | The weapon catalogue as the shard resolves it: skill, hands, speed, damage |
| `status` / `scan` / `abort` / `sweep` / `quit` | |

A file rather than a socket: no port, no auth, no protocol, works from a shell
and an editor alike, and the transcript of the session is the file itself.

### One-shot, for scripted runs

    $env:COMBATLAB_BATCH = "Config/CombatLabBatch.txt"
    .\ServUO.exe

or, with the cleanup handled:

    .\Scripts\Custom\Combat\Run-Lab.ps1 -Batch Config/CombatLabBatch.txt

Runs the batch on startup and exits when it drains.

Results land in `Logs/CombatLab/` as `<stamp>-<batch>-trials.csv` (one row per
fight) and `<stamp>-<batch>-summary.csv` (one row per cell).

## Duels

A foe written `@template` makes the other side a second bot instead of a spawn:

    trial template=melee tactic=standfight foe=@mage foetactic=nuke repeat=5

Both halves are real `PlayerMobile`s running real tactics.

**Duels only work on a Felucca-ruleset map.** Trammel and every other map is
registered with `MapRules.TrammelRules`
([MapDefinitions.cs:26-32](../../Misc/MapDefinitions.cs#L26-L32)), which routes
player-on-player harmful actions through `AllowHarmfulHandler` and refuses them.
A duel on Trammel is two bots standing still exchanging nothing, and it does not
error. `set map Felucca` first.

Interactively, `[CombatLab` does the same work without the shutdown:

| Command | Effect |
|---|---|
| `[CombatLab` | Arenas found, trials running, results so far |
| `[CombatLab scan` | Re-run the arena site scan |
| `[CombatLab run <template> <tactic> <foe> [count] [repeat]` | One ad-hoc cell |
| `[CombatLab batch <file>` | Run a batch file, report in-game when it drains |
| `[CombatLab templates` / `tactics` | What is registered, and what each tactic measures |
| `[CombatLab goto` | Teleport to a live arena and watch |
| `[CombatLab abort` / `sweep` | Stop everything / delete strays |
| `[FastClock` / `[FastClock max` / `off` | Compress server time -- see [On making it faster](#on-making-it-faster) |

`[CombatLab goto` is worth knowing about. The numbers are only as good as the
behaviour producing them, and the fastest way to catch a tactic doing something
stupid is to stand in the arena and watch it.

## Batch files

Three line kinds. `matrix` is the cross product of comma-separated lists, which
is what most questions turn out to be.

    defaults repeat=5 timeout=120
    matrix group=honest template=melee,archer tactic=standfight foe=Orc,Troll
    trial  group=spot   template=newbie tactic=standfight foe=Ogre repeat=20

Fields: `template`, `tactic`, `foe`, `count` (how many foes), `start` (spawn
distance), `repeat`, `timeout`, `group`.

Player-versus-player fields: `acount` (bots on the side under test -- the gang
size knob), `foetactic`, `pet` / `petcount`, `foepet` / `foepetcount`,
`bystander` / `bystandercount` (neutral monsters, for a bard to provoke), and
`focus` (`false` makes each gang member pick its own nearest target instead of
concentrating). `tactic=default` means "whatever that build plays", so a
class-versus-class matrix can have the archer kiting while the mage casts.

`a+b` is a mixed roster on either side -- `template=noob-swords+noob-mage
acount=3` is three of each, six bodies -- and a roster member may carry its own
tactic as `noob-mage/duel-mage`.

`acount` and `pet` both cross like every other list, which is what makes a gang
curve or a pet ladder one line:

    matrix template=noob-mage tactic=default foe=@gm-katana acount=1,2,3,4,5,6
    matrix template=gm-tamer  tactic=duel-tamer foe=@gm-katana pet=GreatHart,Dragon,WhiteWyrm

## Builds and gear

Two generations of template, and the difference matters when reading a report.

`melee` / `archer` / `mage` / `newbie` predate the PvP work. They wear no armour
and carry an exact resist profile as `ResistanceMod` offsets plus one jewel of
AOS item properties, so a player-versus-monster trial states its defence rather
than inheriting it. The monster findings were measured with these and they are
left alone.

`gm-*` and `noob-*` are for PvP and do the opposite: real `LabGear` suits of
exceptional iron and regular leather, nothing magic, nothing post-T2A, and the
resist profile falls out of what a crafter can actually make. `gm-*` spends
exactly 700 skill and 225 stat points; `noob-*` spends exactly 400 with the
80-per-skill and 8-skill limits from `StartingSkills.cfg`.

Those budgets are **checked at registration, not trusted**. A template that does
not add up refuses to spawn, because a build with 720 points beats one with 700
and the report calls that a class imbalance.

| Command | Effect |
|---|---|
| `templates [filter]` | Every build, its stat line, its point total, its suit and weapon |
| `gear <template>` | Spawn one, print its real resists, load, weapon and every worn piece |
| `gear all` | Spawn every template and fail loudly -- the pre-flight before a long matrix |
| `tactics` | Every registered tactic and the one thing it measures |
| `save` | Provoke a world save and report which strategy ran |

`gear` exists because the resist profile of a crafted suit is written down
nowhere: it is six pieces, a material, an exceptional bonus and the Resisting
Spells floor, resolved at equip time. Reading it off a live bot is the only way
to know what a row in the report was defended by.

## What it is measuring

Two things the numbers are built to expose, beyond who won:

**`untouched_wins`** -- kills in which nothing ever landed on the player. A win
rate of 100% says the content is beatable. An untouched win says it has no
failure state, which is a different and worse problem.

**`mean_low_hp_frac`** -- the worst health reached, averaged over wins. A fight
won at 95% health and a fight won at 8% both show up as a win; only this
separates them.

## Design

    CombatLab      one timer, drives every live trial, owns the batch queue
    Arena          a reserved patch of flat ground; one per trial, 24 apart
    LabTrial       one fight: setup, sample, conclude, tear down
    LabBot         a PlayerMobile with no client, driven by a tactic
    LabTemplate    a reproducible build (stats, skills, resists, gear)
    LabTactic      what the bot does with its 100ms
    LabReport      aggregation and CSV

Trials run concurrently, one per arena, spaced 24 tiles apart -- the worst spawn
perception range in the game is 18, so no fight can pull its neighbour.

### Why the bot is a real PlayerMobile

Because `Mobile.Player` is load-bearing in more places than it looks, and a
`BaseCreature` wearing a player costume measures the wrong mechanics: swing
timer priority, AOS damage branches, and the bandage disrupt threshold all
check it.

It is also what makes the fight happen at all. See below.

## The controls that catch fake results

Thirteen separate bugs in this rig have produced believable, wrong CSVs rather
than errors. The list is in [PVP-FINDINGS.md](PVP-FINDINGS.md); the pattern is
that **the expensive failure here is never a crash.** Four checks catch most of
them, and they are cheap enough to run every time:

- **Mirror matchups must come out near 50%.** Identical build against identical
  build is the one cell where the answer is known in advance. This is what
  exposed the tick-order bias -- side A was winning melee mirrors 25-5 because
  it acted first inside every tick, and every asymmetric cell in a 720-duel
  matrix was carrying the same invisible thumb on the scale.
- **Swap a build onto another build's tactic.** That is what separated one
  archetype's real weakness from a tactic that was destroying it: the same
  warrior went from 4.21 damage per second to 0.32 on a tactic swap alone.
- **Give every borrowed-skill arm a control with nothing borrowed.** A tamer with
  no pet loses 100% of its duels, which is what makes the pet rows mean
  something.
- **`gear all` before a long matrix.** Every template failure mode -- out of
  budget, overweight, a suit its strength cannot lift -- throws at spawn, and
  finding that an hour into a run has wasted the hour.

## Six things that will silently produce fake results

Each of these was found by the rig reporting a plausible, wrong number. They are
written down because none of them announce themselves.

### 1. `Mobile.Player` is not set by being a PlayerMobile

`Player` is a plain flag, and the only place in the tree that sets it is
`CharacterCreation` ([CharacterCreation.cs:189](../../Misc/CharacterCreation.cs#L189)).
A freshly constructed `PlayerMobile` has it false.

`Sector.OnEnter` activates a sector only for mobiles carrying that flag
([Sector.cs:148-157](../../../Server/Sector.cs#L148-L157)), and `BaseAI`'s think
timer deactivates itself in an inactive sector
([BaseAI.cs:3072-3079](../../Mobiles/AI/BaseAI.cs#L3072-L3079)).

So the first run of this rig produced a full set of clean results in which every
spawn stood still for ninety seconds and never swung. Nothing errored. The
output was a balance table showing zero incoming damage across the board, which
is exactly what a genuine finding would look like.

### 2. Players have no movement timer, and the clock they do have starts stale

There is no server-side step timer for players: the client asks, and
`PlayerMobile.Move` charges the request against `m_NextMovementTime` while the
network layer decides whether to accept it
([PlayerMobile.cs:5965-5993](../../Mobiles/PlayerMobile.cs#L5965-L5993)). A bot
has neither half, so `LabBot.Step` reimplements the throttle, including the
400 ms of burst credit.

The part that is easy to miss is the *reset*. `m_NextMovementTime` starts at
zero and only advances on accepted steps, so on a mobile that has never had a
packet throttled it trails real time by the entire server uptime.
`BaseRanged.OnSwing` reads that same field to decide whether an archer has stood
still long enough to fire ([BaseRanged.cs:61-66](../../Items/Equipment/Weapons/BaseRanged.cs#L61-L66)).
Leave it stale and every kiting archer gets a free shot after every step -- the
rig invents archery cheese that does not exist in the game.

`LabBot` reaches the private field by reflection and refuses to run a batch if
it cannot, rather than reporting numbers it cannot stand behind.

### 3. Telling the bot to stand down is not enough to stop it fighting

`Warmode = false` does not stop swings. The core swing timer runs off
`Mobile.Combatant` alone ([Mobile.cs:2053-2082](../../../Server/Mobile.cs#L2053-L2082)),
and being attacked sets the defender's `Combatant` through the aggression path.
A `passive` control that only drops warmode will quietly kill its own foe and
report the result as a control.

### 4. The killing blow is invisible

A `BaseCreature` is deleted by the call that kills it, so health-delta sampling
never sees the last hit. Every kill under-reported player damage by most of one
swing until the sampler started crediting a foe's last known health on death.

### 5. `Mobile.FollowersMax` starts at zero, exactly like `Player`

The same trap as number 1, one field along. `FollowersMax` is only ever raised by
`CharacterCreation`, so a freshly constructed `PlayerMobile` can control nothing
at all -- and every summon spell checks it first. `BladeSpirits` refuses at
`(Followers + 2) > FollowersMax`, which on an untouched bot is `2 > 0`.

What that looked like: a mage playing the summon tactic that cast nothing, kept
a full mana bar, and lost thirty duels with zero borrowed skill points. Which
reads exactly like the honest finding that summoning is not worth the mana.

`LabBot` now sets it to 5, the value creation grants.

### 6. Anything left out of the aggregation key silently averages

`LabCell` keys on group, template, tactic, foe, foe count, team size and pet. The
last two were added after each had caused the same failure: a matrix line
sweeping `acount=1,2,3,4,5` collapsed five gang sizes into one row with a win
rate describing none of them, and a `pet=GreatHart,...,WhiteWyrm` ladder
collapsed six pets from 155 to 533 borrowed points into a single averaged cell.

There is no error. There is just a smaller table than you asked for, holding
numbers that never happened. **Anything a matrix line can sweep has to be in the
key.**

## Also worth knowing

**Config keys are scoped by filename.** `Config.LoadFile` stores each entry as
`<filename>.<key>` ([Config.cs:351-404](../../../Server/Config.cs#L351-L404)), so
keys inside `Config/CombatLab.cfg` are bare -- `AutoRun=true`, not
`CombatLab.AutoRun=true`, which reads as `CombatLab.CombatLab.AutoRun` and never
resolves. `Config/Routine.cfg` currently has this wrong for every one of its
keys, so none of its values load and the whole file reads as defaults.

**Maps do not exist during `Configure()`.** They are created by
`MapDefinitions.Configure` and script Configure order is not defined, so
`Map.Trammel` may still be null. `CombatLab.ArenaMap` resolves lazily.

**Do not pass `-service`.** It redirects the console to a file and blocks before
`ServerStarted` fires. Redirect stdin from nul instead -- every interactive
prompt in startup is a `ReadKey` that returns immediately on closed stdin.

**Build with nothing running.** A live shard holds `Scripts.dll`; the copy fails,
the build reports an error the run does not, and the next run silently uses the
previous DLL.

## On making it faster

**Width first.** The arena scan finds **164 sites** on Felucca in a 1400x1400 box
of Green Acres, and `Concurrency=60` fights run at once, so a 720-trial duel
matrix with a 120s timeout finishes in about half an hour rather than a day.
Raise `Concurrency` toward the site count before doing anything cleverer; the
shard is idle-waiting, not compute-bound. The other free lever is not watching
trials that are already decided -- hence the fled/disengaged early exits, which
turn a 180s timeout into about 28s.

**Then the clock.** Every combat deadline in the server is `Core.TickCount + n`,
not a wall-clock comparison, so compressing `Core.TickCount` compresses all of
them together and in proportion. `FastClock.cs` does that: it parks the timer
thread, detaches the tick count from the stopwatch, and steps the clock from the
main loop. Nothing in the combat scripts changes.

Two things to know before trusting a fast run:

- **Every clock in the rig must be `Core.TickCount`.** Anything reading
  `DateTime.UtcNow` keeps real time and so diverges: a wall-clock trial timeout
  becomes unreachable under compression, and the reported duration turns into the
  CPU cost of the fight rather than its length. `LabTrial` and the PvP tactics are
  written this way on purpose.
- **Barding is out of scope.** `BaseAI`'s `BardEndTime` is a `DateTime`, so a
  provoked monster stays enraged for far longer in virtual time than it would in
  a real fight. Run `duel-bard` with the fast clock off.

Validate a new speed against a real-time baseline of the same batch before
believing it. An earlier version of this file claimed trials could not be sped up
at all; that was true until `FastClock` existed and is left recorded here because
the reasoning behind it -- all deadlines are tick-count deadlines -- is exactly
what makes the compression sound.

### Driving it

    echo "set fast max" >> Logs/CombatLab/control.txt   # unbounded -- training runs
    echo "set fast 1"   >> Logs/CombatLab/control.txt   # virtual clock at real-time pace
    echo "set fast off" >> Logs/CombatLab/control.txt

`[FastClock` does the same in game, and `status` reports the achieved multiple.
`FastOnStartup=true` in `Config/CombatLab.cfg` engages as soon as the world has
loaded, which is what `AutoRun` needs -- it drains a batch and exits with nobody
there to type.

Engaging refuses while non-staff clients are connected, and suspends autosave
until it is disengaged. Disengaging hands the clock back without moving time
backwards: `Core.EndVirtualClock` banks the virtual reading as an offset rather
than reverting to the stopwatch, because a backwards step would strand every
deadline scheduled during the run.

`set fast 1` is the one to reach for when a result looks wrong. It runs the whole
mechanism -- parked thread, virtual clock, stepped pump -- at real-time pace, so
a number that only misbehaves under `max` is a compression artefact, and one that
misbehaves under `1` as well is a bug in `FastClock`.

Changing the speed while engaged re-bases the pace from that moment. It did not
until 2026-09-24: the allowance was measured from the original engage, so going
from `max` to `40` after ten seconds unbounded left the virtual clock thousands
of seconds past what 40x allowed, and the pump slept until real time caught up.
The shard stood still for two and a half minutes -- timers, control channel and
all -- and looked hung. `status` now reports the multiple since the last change.

Harvest banks are on the tick count too since 2026-09-25. `HarvestBank` kept its
respawn deadline as a `DateTime`, so under 40x a vein came back forty times slower
than the crew digging it, and the economy's miners read that as an exhausted site
for two days of runs. The UO calendar (`Clock`) still keeps real time on purpose:
the shops' hours and the light do not compress, and `RoutineTime` is what the
routine and economy code measure with.

### What it buys, measured

200 duel trials, `Concurrency=60`, fresh empty world, `gm-katana` mirror and
`gm-bowman` kite at 100 each. Wall clock is the whole process: boot, world load,
arena scan, batch, exit.

| run | wall | mirror win% | kill_s | dmg_in | dps_in | low_hp | dead |
|---|---|---|---|---|---|---|---|
| realtime | 194s | 38% | 49.5 | 164 | 3.0 | 26% | 0.5 |
| fast, `FastStepMs=10` | 5s | 44% | 48.3 | 155 | 3.0 | 25% | 0.5 |
| fast, `FastStepMs=50` | 5s | 36% | 55.3 | 167 | 3.0 | 24% | 0.5 |

The kite cell agreed at least as closely -- 0% wins, `dead` 1.0 and `low_hp` 0%
in all three, `dps_in` 5.4 / 5.7 / 5.4.

About 40x end to end, and more than that on the batch alone: roughly 3s of each
run is boot and world load, which does not compress and which sets a floor under
short batches. Leave the shard up and use the control channel rather than paying
it per batch.

The table above is one run per configuration, and one run is not enough to read a
difference from -- as the next experiment showed. Repeating the mirror cell five
times at each step size, n=100 per run:

| `FastStepMs` | win% across 5 runs | mean `kill_s` across 5 runs |
|---|---|---|
| 10 | 46, 39, 49, 50, 40 | 53.3 |
| 50 | 40, 36, 43, 46, 43 | 53.5 |

Run-to-run spread swamps everything. `win%` moves 11 points inside a single
configuration, which is what a standard error near 5 points at n=100 looks like,
and mean `kill_s` differs between the two step sizes by 0.2s against a spread of
about 5s. **The step size does not measurably change the fight between 10ms and
50ms, and the single-run table above showing 55.3 against 48.3 was noise.**

That is worth stating plainly because the noise was convincing: it pointed the
right way for the right reason -- quantisation only ever delays, so a coarser
step *should* run long -- and it was still nothing. Anything read off one run of
this rig, including anything in the table above, needs a repeat before it counts.

10 remains the default only because a step with nothing due is nearly free, so
the finer grid costs no measurable wall clock. There is no evidence 50 is worse.

The ceiling is much higher than 40x and the gap is the point. Idle -- world
loaded, no trials running -- `status` reports around **13,000x**, because a step
with nothing due costs almost nothing. What closes it to 40x is the work in the
fights themselves: movement, pathing, damage arithmetic. Compression removes
waiting, not computing, so the achieved multiple is a direct readout of how much
real CPU a batch needs. If a change makes fights cheaper, this number rises.


### What else does not compress

Beyond barding and the `DateTime.UtcNow` rule above:

- **Stat gain.** `SkillCheck.cs` gates str/dex/int gain and GGS skill gain on
  `DateTime.UtcNow`, so stats effectively stop gaining while compressed. Harmless
  for a fixed-template lab, and arguably wanted -- it keeps the environment
  stationary -- but a compressed run will not reproduce a real-time one if what
  is being measured is progression.
- **Clients.** There is no `[CombatLab goto` while engaged; compressed time looks
  like a server that has lost its mind. Watch at `set fast 1`, or off.
- **LLM NPCs.** `Custom/LLM` is a real HTTP round trip and does not compress at
  all. A live model in the loop puts a wall-clock floor under every step.
- **CPU.** Compression removes idle, not work. A swing costs 2000ms of virtual
  time and microseconds of CPU, which is the whole opportunity; movement and
  pathing cost real computation, so 100x compression means 100x the pathing calls
  per wall-second. Expect the ceiling to be in movement, not in combat.

### Reproducibility: one episode, not a batch

`RandomSeed` in `Config/CombatLab.cfg` seeds the global generator, and each trial
reseeds to `RandomSeed + ordinal` at the top of `LabTrial.Setup` -- before the
teams are built, because construction rolls too and a team built off a different
stream position is already a different fight.

What that achieves, measured by running a batch twice and byte-comparing the
trials CSV:

| batch | result |
|---|---|
| 1 trial | **identical** |
| 5 trials, `Concurrency=1` | all 5 differ |
| 5 / 20 / 60 trials, `Concurrency=5` / `20` / `60` | all differ |

So **a single episode replays exactly, and a sequence does not.** That is enough
to debug one suspicious fight, and not enough to diff two batches.

The cause is the same wall-clock boundary that governs everything else here.
Seeding pins the number stream; it cannot pin the *call order*, and the global
generator is shared with every background system on the shard. Anything driven by
`DateTime.UtcNow` keeps firing on real time while virtual time is compressed, at
a real-time cadence nobody controls, and each of those draws shifts the stream
under the fight in progress. One trial finishes inside a short enough real window
that nothing leaks in. By the second, something has.

Two consequences worth keeping straight:

- Seeding a shard that is *not* running the fast clock buys even less, because
  there the timer thread races the main loop as well. Seed and compress together.
- Raising `Concurrency` does not cause this and does not fix it. The earlier
  suspicion that concurrent trials were interleaving their draws was wrong --
  `Concurrency=1` reproduces no better than `Concurrency=60`.

The real fix is to give the lab its own `IRandomImpl` rather than borrowing the
global one, so that background systems cannot reach the stream a fight is drawing
from. That means routing combat draws through something other than
`Utility.Random`, which is a much larger change than seeding was, and is the
thing to do before anyone trusts a training curve that depends on run-to-run
comparability.


### Per-character random streams

Every character has its own generator ([`Mobile.RandomStream`](../../../Server/Mobile.cs)),
selected by an ambient scope rather than passed as a parameter -- there are 5,286
`Utility.Random` call sites in Scripts and they were never going to be edited:

```csharp
using (attacker.UsingRandom())   // everything inside draws from that character
{
    ...
}
```

Scopes nest and restore, and `RandomImpl.PerActor=false` turns the whole thing
back into the old global generator. `[ThreadStatic]` is safe here because
`Timer.Slice` runs every callback on the main loop; the timer thread only ever
promotes timers onto the queue, it never executes them.

This is what makes concurrency stop mattering. A character's draws depend only on
what that character did, so however many fights run at once and in whatever order
the scheduler interleaves them, no fight can shift the dice under another.

**Per-character does not cover everything.** Act order -- who swings first -- is a
real draw and belongs to no character; it comes from `LabTrial.Rng`. So does
everything in trial setup, which happens before the characters exist to be
charged for it. Expect more of these; they are not a flaw in the idea, they are
just draws that genuinely are not anybody's action.

### The leak audit

Any draw outside a scope silently falls back to the global generator and quietly
restores the coupling. The symptom is "reproducibility is mostly fine", which is
indistinguishable from working, so this is counted rather than hoped at:

    AuditRandom=true      # in Config/CombatLab.cfg

Every batch then reports unscoped draws and the call sites they came from,
heaviest first. Adding scopes is a matter of working down that list until it
stops moving. Progress so far, over 20 mirror duels:

| after | unscoped draws | biggest remaining site |
|---|---|---|
| nothing scoped | 24,008 | `LabTrial.TickSides` 7,436 |
| + tactic ticks scoped to the acting bot | 14,092 | `Container.DropItem` 3,384 |
| + trial setup scoped to the trial | 9,685 | `Map.GetRandomSpawnPoint` 2,160 |
| + `SkillCheck.CheckSkill` scoped | 7,603 | `Map.GetRandomSpawnPoint` 2,254 |

What is left is mostly death bookkeeping (`LootPack`, `Container.DropItem`),
cosmetics (`Blood`, `BaseWeapon.AddBlood`) and creature construction. None of it
is in the swing-to-swing path, which is why the numbers fell as fast as they did.

One trap worth knowing: the first measurement read 81,665, and almost all of it
was boot generating a world -- Honesty items, runic reforging, SOS locations.
Those draws are unscoped and entirely irrelevant, because they happen once before
any trial exists. The counter now resets at `BeginBatch`; without that, the figure
that matters was buried under 57,000 draws of noise.

### Luck

A character can have its draws skewed ([`Mobile.LuckBias`](../../../Server/Mobile.cs),
signed, -1 cursed to +1 blessed). Hook it to a spell, a vice, an item.

The difficulty is that a generator cannot know which way is lucky.
`Utility.Random(100) <= chance*100` wants a LOW roll; a damage roll wants a HIGH
one. Skewing every draw one way would make a blessed character hit harder *and*
fail more skill checks -- not luck, a personality. So bias only applies where a
call site has declared the direction:

```csharp
using (RandomImpl.Favoring(Favor.Low))    // a low roll is the good outcome here
{
    success = Utility.Random(100) <= (int)(chance * 100);
}
```

Undeclared draws stay fair, so adding `LuckBias` to a character is never a
behaviour change until somebody declares a direction somewhere. Currently only
`SkillCheck.CheckSkill` declares one. Skill *gain* is deliberately left fair:
skewing it would quietly make blessed characters train faster, which is a
different feature wearing the same hat.

**The scale is much steeper than it looks.** A skew applies to every check in a
fight and the advantages compound. Measured on 150 mirror duels per row, with one
side blessed and the other fair:

| `TeamALuck` | blessed side's win rate |
|---|---|
| 0.0 | 42% |
| 0.1 | 53% |
| 0.25 | 80% |
| 0.5 | 99% |
| 0.95 | 100% |

So the usable design range is roughly 0 to 0.15. Anything above 0.25 is not a
blessing, it is an auto-win, and this is worth checking against real content
before attaching it to anything a player can stack.

`Luck` is clamped inside (-1, 1) and that bound is load-bearing. The exponent is
`1/(1+t)`, so at |t| = 1 it is infinite and beyond it goes negative and the skew
runs *backwards*. Before the clamp was symmetric, a luck of 1.0 won 100% of
mirror duels and 3.0 won **none** -- the same bug at both ends, and only visible
because the value was swept rather than spot-checked.

## The world: every creature under the policy

`RlWorld.cs`, `RlAggro.cs`, `RlRanger.cs`, `RlNet.cs`; `Config/RlWorld.cfg`.
The field (`RlField.cs`) watched one crew at one site on a lab shard. This
watches the whole shard: any creature that comes to blows with anything is in
a fight, the fight is scored like a trial, and while it lasts the creature's
mind is the policy's. No trainer, no evaluator, no client: the checkpoint is
exported flat and the forward pass is done in-process.

### What a fight is

`EventSink.AggressiveAction` fires from `Mobile.DoHarmful` on every swing and
harmful spell, so the trigger costs no core edit. On the first blow between two
bodies on different sides a `RlWorldFight` opens at the victim; the victim's
side is side one and the verdict is read from there (Win: they hold the field
and something of the other side died; Loss: they fell; Timeout: the clock,
a stand-off of forty-five quiet seconds, or everybody walked off). A fight has
as many sides as turn up -- `RlFight.Sides` is virtual now, and `Enemies(team)`
is everyone on the other sides, so an orc band, a mining crew and a harpy
flock in one melee are three sides that each want the other two.

A body's side is `RlWorld.SideOf`: players and everything they own are one
side; the field hands and the rangers (both on `FieldHand.CrewTeam`) are one;
each tribe below is one; a creature of no tribe on a spawner's team is its
team; anything else is its own kind. Kin aid: a creature of a fighting body's
side within sight of it (14 tiles, line of sight) joins. Anything pointing
at a body in the fight, in sight, joins on its own side. A body not engaged
with anybody for twelve seconds is released with a draw. Two fights struck
together fold into one. Caps, each 0 for none: bodies on one side, fights at
once, bodies under the policy at once (`MaxSide`, `MaxFights`, `MaxDriven`;
`cap [side|fights] n` sets them live). The shipped config has no caps; past
a cap a body fights on its own AI and is counted.

Under the policy a body's `AI` is set to `AI_Rl` (`RlCreatureAI.Adopt`), it
gets an `RlCreatureBody` with targeting on, and its own AI is put back when
the fight ends, released, or the module is switched off. Which kinds the
policy takes is `Drive=`, of hostiles, crews, patrols, prey, animals, pets and
townsfolk. The shipped config takes all seven, so nothing in a fight is on its
stock AI; `drive crews,patrols` leaves the monsters to their own, which presses
harder and stands off less (the measurement below). A routine-enrolled body's
errand is dropped on enlistment so two movers never share it. The field hands
are kitted once from the lab templates (`Kit=`, `KitHands=`), which is the
toughening the field measured.

**Motives, the truce, the tags.** The policy as trained presses what cannot
fight back and opens the range on what can, and two of its bodies facing each
other wait: eleven hours on pub57 with every kind under it closed 56% of
12,700 fights as stand-offs. A *motive* is the scripted layer's push on a
body's draw, decided by the fight each tick and applied by `RlNet` as a tilt
on the logits before the draw (`MotiveWeight`, 4 by default, fifty-to-one
odds on each verb it touches: at 2 a pressed body still paced, six blows a
fight against nine at 4; the net is not retrained and the intent readout
reads the tilt). *Press* lifts approach, the harmful spells and the
steps toward the foe (each step by its cosine to the foe, so a pressed body
closes directly) and sinks hold, strafe, retreat and the steps away; *flee*
is the reverse; *stand* sinks retreat, strafe and the steps away, the ground
held and hit back from. The rule is per kind or per tribe (`Motive=`,
`[rlworld motive <kind|tribe> k/s|press|flee|stand|none`), and the shipped
rules are pairs of weights, *kill* and *survive*: a body presses while its
side's share of the hit points on the field is at least survive/(kill+survive),
stands below that, and flees when hurt below `FleeBelow` scaled by
2 x survive/(kill+survive) and outweighed (an almost dead ettin does not run
from a sheep), so kill 1 / survive 0 fights to the death and never runs. Monsters ship at 0.7/0.3, predators, crews, patrols and pets at
0.5/0.5, townsfolk at 0.3/0.7, prey and animals at 0.2/0.8 (prey set to flee
outright were seventeen stand-offs in nineteen hunts: a deer that runs at the
first swing at a monster's pace is never caught, and its own AI would have
stood until hurt); the `Fearless` tribes never flee. `motive weight n` and
`motive flee n` set the knobs live. Measured live on pub57 at weight 4,
eight and six minutes a window: the shipped rules gave 79 fights, 67% with
three blows or more, 42% stand-offs and 56% ending in a death; hostiles at
1/0 gave 60 fights, 68%, 18% and 78%, the fleeing bodies at the close down
from 106 to 31, so the pair steers the ending as meant. A side's strength is
its hit points times its numbers (Lanchester's square: three cougars on a
troll are the stronger side and press together). Press and flee compel as
well as tilt: on a tick it can step, a pressing body with its foe beyond
reach may not hold, open or sidle, and a fleeing one may not hold or close,
and both move by the approach or retreat verb alone (a draw among the
oblique steps walked like a drunk), since the tilt alone lost to the net
where it wanted the range (a pressing
bear held at four tiles at weight 4, and of the last verbs of pressing
bodies two in five were hold). A pressing body whose target has got farther
than `HuntFar` (8) tiles turns to the nearest enemy within `HuntNear` (6),
enlisting it: the wolf whose goat has run takes the sheep beside it. A
stand-off is called after
`QuietSeconds` (25) without a blow and puts everyone standing under a *truce*
(`TruceSeconds`, 60): their own AI does not look for a target
(`NextReacquireTime`) and kin aid does not draw them in, so the pack wanders
off instead of reopening the same fight. Barks are rationed to one a fight
every `BarkSeconds` (8; 0 silences the world's fights). With `Tag=true` every
creature in a fight carries `<fighting a pig: chase, motive press>` as its
title while the fight lasts, the foe, the policy's intent and the motive, and
gets its old title back after; stale tags are cleared at start and stop. A
driven creature faces what it fights when within two tiles (the swing does
not turn a body). The roster (`fights`) shows each body's intent, motive,
last verb and range to its target; the book (`fights.csv`, rotated under its
date when the columns change) adds the barks and the bodies by motive at the
close.

**The morning after.** A driven body stepped on the pass's cadence with a
walking animation whatever its speed: the policy's step goes through
`DoMoveImpl`, and the clock and the running flag are `DoMove`'s. The step
now sets the clock as DoMove does and runs by DoMove's rule (a human's
0.25 s in combat runs, a monster's 0.4-0.8 by Dex walks), so an archer runs
between shots and a monster keeps its pace. A pack in a farmhouse with its
station two hundred tiles off had no path (the core A* reaches 38 tiles)
and leaned on the wall with the door open beside it: a leg that has made
no progress for fifteen seconds now looks for a way out (`Unstick`) -- the
nearest door not lately used, reached by the tile on this side of it and
gone through (the step opens it), failing that a waypoint thirty tiles
toward the goal -- and plans the leg again from there; followers the same
toward their leader. And the short path itself, which every walk and charge
steps by, asks the global planner (HPA*, the routines' journey planner)
for the whole route whenever the goal is beyond the core planner's
thirty-eight tiles or the core planner finds nothing, and plans the core
path to the tile twenty to thirty-six tiles along it: no leg walks
greedily any more. A party member raised before the loot fix died naked
with nothing on its corpse (the lab's gear is blessed and goes with the
dead): the ten-second sweep un-blesses whatever a member, a ranger or a
kitted hand wears or carries. `Bystanders=BaseHealer` names types the
aggro sweep blesses out of every fight, since with the tribes on teams a
monster attacks every team-zero body and the evil healer at the graveyard
was killing orcs on its own AI. The high party is six (two champions, two
archers, a mage, a healer) for the giants north of the castle, the mid
party four.

**The chase.** Under `SpeedInfo.UseNewSpeeds` every wild creature -- a
deer as much as an ogre, `IsMonster` being "not controlled" -- steps at
0.4 to 0.8 seconds a tile by its Dex, and the client draws every step as a
walk of 400 ms: a giant crosses its tile and stands on it, a wolf never
runs, and the run flag (set under 400 ms) never fires. `RlPace` gives a
driven body the classic table's class (`SpeedInfo.m_Speeds`, RunUO's
reading of OSI: slow 0.3, medium 0.25, fast 0.2) at the client's stride
for it, `Mobile.WalkFoot` for the slow class and `Mobile.RunFoot` for the
rest (400 and 200 ms, the numbers the routines' gait and the patrol
match); a type the table does not list runs if human and otherwise by its
Dex. Between fights the pack walks, on its charge it runs; the pack AIs and
the ranger the same in a fight. `RlWorld.Pace=false` (`pace off`) is the
stock stride, for a bar against it. A pack stalled indoors now forces a
locked door (never a house's) on its way out -- the core skips locked
doors, and a pack that followed a farmer in stood in the farmhouse until
somebody opened it -- and stalled outdoors takes only a gate, since a door
there leads into a building; the doorway is approached straight on and
stepped through, not at an angle. Packs spawn outdoors (no roof over the
spot). And a body whose quarry is beyond any path gives it up though it
can see it, unless it has a bow or the magery to cast through the window:
first for the nearest enemy it can walk to (the retarget), after
GiveUpSeconds for the truce and its round. Under the old rule the undead
outside a farmhouse and the ratmen inside stood at the wall through fight,
stand-off and truce, and the door the watcher opened had shut again
before the truce ran out.

**The chase, second pass** (the same evening, the user watching: a pause
every five tiles, swings cut short, two packs still at their farmhouses,
packs mingling after a truce). The pause: `Mobile.Move` with a new
direction only turns, and the driven step called `DoMoveImpl` without
facing first, as `DoMove` does, so every bend of a path cost a step. The
cut swing: the AI faced the foe on every think, and with the running bit
in the direction every think was a change, and every change a packet
that restarts the animation on the client; now only a real turn, and
never while the feet are held for the swing (`RlAgent.FeetHeld`). The
packs: the walker's patience (four minutes lost, then the station is
skipped) sat after the escape, and an escape renewed every fifteen
seconds starved it -- the ratmen had been fifty minutes on one leg; it
comes first now. And the reason the legs failed: the walk grid has every
doorway as a portal (the routines it serves hold keys), so a pack's
route ran through the farmhouse and stopped at its door. `RlDoors`
closes every door on the map to the packs' routes (the road walker's
`Closures` and the short path's journey; a preference, not a wall, so a
goal that is only reachable through a door is still reached), rebuilt
every five minutes. A charge with no path at all gives up as a fight
does (`ShortPath.Blocked`), not only out of sight. The truce: a body
remembers where the other side stood, and the pack leader spends the
first stretch of the truce walking twenty tiles away from it instead
of through it; and a truce breaks where an enemy is at arm's length
(`RlWorld.EnemyAdjacent` in the beat), so two packs that walk into each
other fight. And the map of the spot (Logs/MapPatch) showed the rest:
three of the built-in stations -- 1150,1620 shared by the undead, the
lizards and the ratmen, and the ratmen's 1190,1707 and 1243,1699 -- sat
on farmhouses, so a pack whose station was indoors went in after it.
They are on the road now (1172,1632; 1212,1700; 1232,1690), and a route
resolving a station under a roof moves it to the nearest open ground
within twelve tiles, with a console line. And why the packs elsewhere
had not moved at all: a creature's AI timer stops when its sector has no
player in it (`BaseCreature.OnSectorDeactivate`, `PlayerRangeSensitive`),
and the beat ran inside that timer, so a pack walked only while somebody
watched -- the tour's moving eye is what had walked them the day before.
`RlPacks.Tick` (the world's drive timer) now asks the beat itself, every
quarter second, for every member whose sector sleeps and who is not in a
fight. The orcs, then, were eight on one tile at 1380,1700 at z -15: the
station was in the castle moat, so the muster's fallback (the station
itself when no spot within three tiles will take a body) put them in the
water, where nothing can step. That station is on the bank (1380,1710),
the route resolver moves a station that is not open ground as it moves
an indoor one, and a body that stalls on nothing it can stand on is put
on the nearest open ground (`RlPacks.Unstrand`). And the door cooldown
(ninety seconds before the same door is chosen again) was one table for
every walker, so a pack's followers could not take the door their leader
had just forced; it is per walker now.

**The bow (protocol 18).** Three complaints from the field, one of them
not the net's fault. The compulsion under press closed every body to one
tile whatever it held, so a pressing archer was forbidden to hold, to
open the range or to sidle until it stood at arm's length of the ogre it
was shooting at; it is the body's own reach now (`RlNet.InStrikeRange`:
the weapon's `MaxRange` with sight of the foe), and the approach tilt
comes off inside that range as well. The other two the net could not
see: `bow` (every other kit field a bow has is shared with a halberd),
`shot_ready` (the shard's stand-still rule will not loose until the body
has stood for one step's delay, so every step is a shot given up), and
`ranged_allies_on_foe` (an archer with the aggro on it is worth more
keeping the foe walking than standing to shoot -- but only if somebody
else is shooting). And `RlNet` keeps a policy of an older protocol now
instead of refusing it, reading its own width off the front of the
observation, which is what `train_ppo.grow` does on the other side.

**The motive as an input (protocol 17).** The push above is a proxy for a
purpose the net could not see, so the pair is now the net's to see: the
observation ends with `kill_norm` and `survive_norm`, the body's kill and
survive weights summing to one, and its reward is weighted by the same pair
-- damage dealt, the kill, the draw's penalty (and an escape's, and the
clock) by twice the kill weight, damage taken and the death by twice the
survive weight -- so 0.5/0.5 is the duel reward exactly, 1/0 is a body that
pays nothing for dying and everything for a draw, and 0/1 one that pays
nothing for a draw and everything for dying. The clock (`RlTimeCost`, set by
the trainer with `--time-cost`) is a fight's whole length charged as it
passes, over the fight's timeout, to the kill half: a victor is paid less
the longer it takes and a survivor is not charged for the time it lasts.
In the lab the pair is dealt per agent per fight from the client's ready
message (`--motive-deal "1/0:2,0/1:2,0.7/0.3:2,0.5/0.5:2,0.3/0.7:1,0.2/0.8:1"`
on the trainer, `--motive k/s` on an evaluator, `RlMotiveDeal` when nobody
is attached, none being 0.5/0.5); in the world `RlWorldFight.Motivate` sets
it from the kind's rule (`RlAgent.SetOdds`; press reads 1/0, flee 0/1). A
world fight's verdict is per side and body (`RlFight.OutcomeFor`): a side
that stands with no enemy standing and an enemy fallen has won, its fallen
included, a fallen body otherwise has lost, the rest is the draw -- where a
trial's is team one's turned round for team two. `Compel=false` (`motive
compel off`) leaves press and flee as the tilt alone, and with
`MotiveWeight=0` the net alone, which is what the world copy trains and
measures under. The endings log carries the pair (`kill,survive`).

**Packs on the roads (`RlPacks.cs`).** The shard asked for crews in the
fray: gatherers, mid and high mixed parties, mixed-mob packs, patrolling
where they will collide. A pack is `Pack1..Pack32 = name:members:x,y;x,y;...`,
members by stock type or party role (`Orc*2+OrcishMage+OrcishLord`,
`warrior-mid*2+mage-mid+healer-mid`; the roles are warrior, archer, mage and
healer, each `-mid` and `-high`, kitted from `PartyRole`), one station a camp
held, more a round walked with road legs, the leader on the legs and the
rest at its heels (`PackWalker`, the ranger's walk generalised). A party is
an `Adventurer` on the crews' side with the ranger's judgement of an enemy,
its role's stock AI walking between fights; a monster pack walks on `AI_Rl`
with the pack as its eyes and legs (`RlCreatureAI.ThinkCore` asks
`RlPacks.Beat`: look, charge until the first swing opens a fight, else walk),
so the policy takes it exactly as it takes any creature. A pack of one tribe
is that tribe's side, so kin aid draws the wild ones in and the wild ones
do not attack it; a mixed pack carries a team of its own (300 up) and is
everyone's enemy. Seven built-in packs walk the roads north and west of
Britain against the rangers' round and each other: an orc warband of eight
the rangers' round the other way, a mid party of three out of step with
them, eight ratmen on the farms loop, an ettin camp of eight on the hills
road, a high party of three on the north road, a bone company of eight on
the west road, six lizard scouts on the treeline. The parties are three in
studded and chain because a party of four in plate with the rangers and the
hands as kin took every pack of four, and then of seven, in its first
minutes; the ratmen keep off the field where a hire-fighter took seven of
them alone.
`[rlworld pack status|deploy|recall|roles`; the fallen are replaced after
`PackRespawnSeconds`; who walks where is kept in `Logs/RlWorld/packs.txt`
across a restart. Two rules for the eye, world fights only: a body that has
just swung stands for `SwingHoldMs` (700) before it steps again, the hit
landing when the combat timer says and only the feet waiting; and one
body's target changes are `RetargetMs` (4000) apart, since each is an anger
sound and a pillage animation on a creature, which was the shrieking.
Four more from the field. A body whose target is out of sight and beyond
any path for `GiveUpSeconds` (10), a farmer behind a wall, lets it go with
the truce, in a fight and on a pack's charge alike, since the core path
cannot thread a doorway. The walker's greedy step walks round a hedge or a
moat corner by a short path (`ShortPath`, the core A* as the tactic's
approach uses it) and a leg that has made no progress for fifteen seconds
is dropped and planned again. A party's or a monster's target is only ever
something it would fight itself (`RlParty.Acceptable`, its own `IsEnemy`),
never the deer or the hire-fighter beside it in a many-sided fight, which
is what put a guard on Debra at the gate. And the parties', the rangers'
and the hands' gear is ordinary loot, not blessed as the lab's is, so it
stays on the corpse. The town guards answer for players only
(`GuardsAnswer=players`; the one core line this module has, a filter in
`GuardedRegion.CheckGuardCandidate`), since stock they kill any monster or
NPC that commits a crime in town on the spot, which took four orcs at the
gate; the standing guards fight as before. A camp's prisoner is blessed by
the sweep, since the orcs that hold it hunt now. A body lost on its round
is put back on it only after four minutes and only with nobody within forty
tiles, and the console says so, because a lizard pack that had been fighting
for two minutes was put back in front of the watcher. And the tour: `go auto
[kind]` moves you to the newest fight of the kind every `TourSeconds` (30),
staying while it is still the newest, `go stop` ends it, `go <kind>` is one
move; the kinds are packs, squads, patrols, hands, players, big (four bodies
or more) or any side's key such as orcs or crews.

### Who fights whom (`RlAggro`)

Stock ServUO makes every monster an ally of every other: `IsEnemy` ends with
"creatures on other teams are my enemies", every spawner puts its creatures
on team zero, and only the three opposition groups ever quarrel. A field hand
is hunted only because the economy put it on a team of its own. So the sorting
uses the rule that exists: a *tribe* is a team. The built-in table is the
spawn ecology's families split into hunters and hunted (undead, orcs, ratmen,
lizardmen, giants, harpies, mongbats, daemons, elementals, dragons, brigands,
savages, vermin, plants; predators; prey), assigned on a sweep of the world
every minute, so spawners' new creatures are sorted as they appear. A monster
then hunts anything not its kin within its perception. A predator, which stock
leaves `FightMode.Aggressor` and so never runs the perception scan at all, is
set to `Closest` so it looks. Prey is a side, so it reads as quarry, and stays
`Aggressor`, so it never starts anything. Both properties are saved with the
creature, which is why `aggro off` sweeps them back rather than forgetting them.

Scoped to `AggroArea` (the country round Britain by default; `all` for the
facet) because a facet of thirty-five thousand creatures set at each other is
a brawl nobody watches; dungeons are left alone unless `AggroDungeons=true`.
Fights are still noticed everywhere -- the terathans and ophidians at
5300,1600 fight as they always did, and under the policy now.

### The patrols and the flocks (`RlRanger`, `RlFlocks`)

A `Ranger` is a bowman on the crews' team with its own `IsEnemy`: anything
that hunts (a listed monster or predator, or an unlisted creature that looks
for fights and has negative karma) and nothing else -- never a player, a
pet, a townsman, a deer. A patrol walks a round of stations
(`Patrol1..16=name:count:x,y;x,y;...`) the way the castle watch does, inside
its own AI's tick with one driver per body: the leader walks the legs
(`RoadWalker`, greedy steps when the road runs out), the rest keep to its
heels, a station not reached in two minutes is skipped, a ranger lost twice
is put back on the round when nobody is near enough to see it. Under the
policy the patrol AI stands aside (`Driven`) so the swap goes through, and
comes back after. The fallen are replaced after two minutes; rangers are
saved with the world and claimed again after a restart.

A flock (`Flock1..16=Type:count:x,y:range`) keeps something up near a spot
with the spot for a home -- wolves in the wood west of the hills, which the
spawn tables leave without a predator -- and claims its own after a restart
by type and distance, so it never doubles.

### The policy in-process (`RlNet`)

`ml/export_policy.py` writes the checkpoint flat: a JSON header with the
sizes and the observation and action *names*, then the weights as float32.
`RlNet.Load` resolves every index it needs by name and refuses a file that
lacks one. The forward pass is two tanh layers and the two heads; the choice
of action is the client's slider (`uoduel/skill.py`) ported line for line,
level ten sampling the trained distribution over the legal verbs; the intent
readout (`uoduel/intent.py`) is ported too, so the barks work with no client.
`[rlnet check <file>` runs the exporter's check set through it: 64 rows of
traced observations agree to 5e-6 on the logits and 4e-7 on the value, and
the masked argmax never differs. The bridge prefers an attached client and
falls back to the net (`RlBridge.Flush`), so a trainer can still train on the
live shard; with neither, fights are watched and scored only.

### Driving it

    [rlworld status | on | off
    [rlworld fights                 the live fights and their rosters
    [rlworld log [n] | report       the last n closed; the books by pairing
    [rlworld go [id]                stand where a fight is (in game)
    [rlworld census [x y [r]]       what lives around a spot, by kind, team and side
    [rlworld aggro on|off|sweep|table|area x1 y1 x2 y2|area all|dungeons on|off
    [rlworld patrol status|deploy|recall
    [rlworld flock Type n x y [range] | flocks | flock clear
    [rlworld kit on|off | kin on|off | drive kinds | skill n | cap [side|fights] n | net ... | reset
    [rlworld motive [kind|tribe k/s|press|flee|stand|none | weight|flee n] | truce s | quiet s | bark s | tag on|off
    [rlworld pack status|deploy|recall|roles
    [rlworld go [id | kind | auto [kind] | stop]

The same verbs on `Logs/RlWorld/control.txt`, answered in `control.txt.out`,
for a shard nobody is logged into. Closed fights go to
`Logs/RlWorld/fights.csv`; `ml/world/world_report.py` reads it back by
pairing, ending, blows and the fallen by side. The console gets a line per
fight opened and closed (`Verbose`).

### What it does, measured

Lab1 carrying the live shard's world of 2026-09-26 (16k mobiles, every sector
awake), real clock, eight minutes an arm, the country round Britain sorted
into tribes, one patrol of three rangers, four wolves, a crew of four miners
at the hills:

| arm | fights | with 3+ blows | stand-offs | walked off | prey killed | fallen a fight | CPU |
|---|---:|---:|---:|---:|---:|---:|---:|
| policy on hostiles, crews, patrols | 211 | 40% | 35% | 27% | 41 | 0.63 | 33% |
| every body on its own AI | 127 | 78% | 17% | 6% | 34 | 1.20 | 34% |

The policy fights when it must and holds when it can: predators on prey
(5 blows a fight, four in five prey dead), ratmen against wolves (15 blows),
harpies against lizardmen (10); giants against harpies and against orcs
mostly stand off (one blow a fight). That is the arena party policy's habit
from the field, unchanged by the move: it opens the range on a foe it never
saw and waits. The stock AIs press. `drive` chooses, per kind, which you
want; `drive none` is the control.

The load is the world's, not the fights': `LiveWorld` alone was measured at
23% of a core on this world, and the module on top of it at 33%.

## Limits

- The arena floor is flat and empty, so terrain cheese -- doorways, LOS breaks,
  pulling through a wall, corner-stacking -- cannot be measured yet. Those need
  arenas with furniture.
- `ai <Creature> <AIType>` swaps which AI object a spawn runs, which is as close
  to hot-swapping behaviour as the engine allows: script assemblies compile once
  at boot. Changing tactic or AI *code* still needs a rebuild and a restart.
- **Summons do not work and it is not understood why.** Casts complete, cursors
  are answered, creature tracking is proven working by the pet rows, and no
  creature ever appears. Four fixes went in on the way to that conclusion. See
  [PVP-FINDINGS.md](PVP-FINDINGS.md) section 4 for the exact state; the next step
  is an instrumented single cast rather than another batch.
- No weapon special moves and no party mechanics. Pets and neutral bystanders
  now exist (`pet=`, `bystander=`), so tamers and bards are representable --
  though provocation turns out to be unusable against players regardless.
- The legacy `melee`/`archer`/`mage`/`newbie` templates carry no armour, by
  design. The `gm-*` and `noob-*` sets wear real crafted suits.
- Spawns are run one kind at a time per slot, though `foe=Troll+Lich` expresses a
  mixed pull and `count` multiplies the whole group.
- Bard tactics must run with the fast clock **off**: `BaseAI.BardEndTime` is a
  `DateTime`, so a provoked monster stays enraged far longer in virtual time than
  it would in a real fight.
