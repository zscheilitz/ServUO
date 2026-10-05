# NPC AI on this branch: continental pathing and a learned combat policy

This branch of ServUO (pub57) carries two things a stock shard does not have:

- **Pathing across the whole facet.** Stock creatures plan inside a 38-tile
  box. Here every creature plans before it steps, a wider search answers where
  the box refuses, and packs, patrols and anything else with somewhere to be
  walk the continent on an HPA* planner over the roads, with a gait that moves
  them at the client's own stride.
- **A reinforcement-learned combat policy on every creature that fights.** A
  fight opens on the first blow with as many sides as turn up; everything in
  it the config allows is handed to a 128x128 policy trained in a headless
  duel harness, told what it is fighting for by a scripted motive layer, and
  given back to its own AI when the fight ends. The policy runs in-process
  from a 414 KB file; no Python at runtime.

Both were built on a live T2A shard between 2026-09-13 and 2026-10-04 and
measured as they went. `ml/HISTORY.md` is the timeline, `ml/METHODOLOGY.md`
the measurement discipline, `ml/RETRAINING.md` how to make a new policy.

## Ten minutes

1. Build: `dotnet build ServUO.sln`. `Scripts/Scripts.csproj` gained one
   reference (System.Drawing, for the map renderer).
   The branch sets `Config/Expansion.cfg` to **T2A**: the policy, the lab's
   templates and its crafted gear are The Second Age's rules, and under a
   later era (upstream's default is EJ) the policy fights a game it never saw
   -- measured: 2 wins in 400 halberd duels under EJ. Three more rules are
   config keys in `Config/Combat.cfg`, all stock by default: the pre-AoS
   halving of a weapon hit on a player, the anatomy damage bonus and the
   lumberjacking bonus on axes. The training shard runs all three off (its
   ruleset records the departure), and every number in the handbook assumes
   that: with the halving on a grandmaster melee duel in a crafted suit does
   not resolve inside the lab's clock (399 of 400 scripted duels timed out),
   and with the bonuses on the halberd policy reads 12% against the scripted
   melee bodies. Set the three keys false to reproduce the shard's bars.
2. Point the server at a client install if it does not find one:
   `Config/_DEBUG.cfg` with `DataPath.CustomPath=...` and boot with `-debug`
   (`Config/_README.md`). `Data/Binary/Bounds.bin` is not shipped; the boot
   warns and `[GenBounds` makes it.
3. First boot: `Pathing.HpaAutoBuild=true` builds `Cache/Pathing/hpa-Felucca.bin`
   (about eighty seconds, in slices, the server answering meanwhile; plans
   are refused until it is done). `[PathLab hpa info` reports it;
   `[PathLab grid build` and `net build` make the other two grids if wanted.
4. `RlWorld.Enabled=true` starts the world layer: `[rlworld status` names the
   policy (`ml/models/t-world-20d/policy.rlnet`), the drive kinds, the aggro
   area, the patrols, the flock, the seven packs and the demo encounters.
5. Log in on a **Player-level** character (staff are never enlisted) and
   walk north or west out of Britain. `[rlworld demo list` names the ten
   encounters and their stations; `[rlworld demo check` reads every station
   over; `[rlworld go auto` tours the newest fight every thirty seconds;
   `[rlworld fights` lists them with each body's last verb.

Everything `[rlworld` answers it also answers on `Logs/RlWorld/control.txt`
(replies in `control.txt.out`), and `[PathLab` on `Logs/CombatLab/control.txt`
as `walk ...`, so a shard with no client attached can be driven.

## The map

```
Scripts/Custom/Threading/Offload.cs          a bounded worker pool; planning runs off the game loop
Scripts/Custom/Pathing/                      Config/Pathing.cfg
  Ground, LandReader, RoadGraph, RoadNetwork   the roads read off the land tiles; the navigation-app model
  WalkGrid                                     the whole map as a walked lattice (directed)
  HpaGrid, HpaRouter                           HPA*: step table, portals, cached costs, abstract A*, route memory
  JourneyPlanner, RoadRouter                   IJourneyPlanner, JourneyPlanners.Default, Journey, RoadWalker
  Gait                                         the walker's legs on one shared timer at the client's stride
  Mover                                        the seam BaseAI consults before a greedy step (core A*, then RlPath)
  CoarsePath, RoutePlan, LongWalk              the older tiers, kept as fallbacks
  MapImage, PathLab                            radar PNGs and the [PathLab / walk harness
Scripts/Custom/Combat/                       Config/CombatLab.cfg, RlWorld.cfg, RlEncounters.cfg
  CombatLab, Lab*, Arena, FastClock            the headless duel harness on a compressed clock
  RlBridge, RlTactic (RlAgent), RlBody         the trainer link; the observation, the mask, the actions
  RlNet                                        the exported policy in-process; the motive tilt and compulsion
  RlCreature (RlCreatureAI, RlPace)            AIType.AI_Rl; the client's stride for a driven body
  RlWorld, RlAggro, RlRanger, RlPacks          the world's fights, tribes as teams, patrols and flocks, packs
  RlEncounters                                 the demo mode: encounters at fixed stations near Britain
  RlShard                                      every question asked of the rest of a shard, stock answers
  RlPath                                       the wide z-aware A* (used by Mover and the fights)
  RlHeals, RlParty, RlRepertoire, RlBuilds, RlVariants, RlDemo
ml/                                          the Python side: train, evaluate, trace, export; the record
ml/models/t-world-20d/                       the shipped policy, its checkpoint and card
```

Core edits, all small: `FastAStarAlgorithm` (an admissible, weighted
heuristic), `PathFollower` (arrival on sloped ground; repaths on the tick),
`Server/Main.cs` and `Timer.cs` (a virtual clock the lab compresses),
`Server/Random.cs` and `Mobile.cs` (per-actor random streams), `BaseAI`
(`AI_Rl`; `Think` wraps `ThinkCore` in the actor's stream; three hunks that
consult the mover and yield to a gait), `BaseCreature.ChangeAIType` (one
case), `GuardedRegion.Filter` (whom the guards answer for).

## How it behaves

**Pathing.** `Mover.Try` runs for every creature's `MoveTo` and for every
pet's and hireling's `WalkMobileRange`: the plan first, the greedy step only
where no plan is wanted; `RlPath` answers in a wider, height-aware box when
the 38-tile search refuses. The long planner is not given to wandering
monsters (a RoadWalker per creature is a cost nobody has measured); packs,
patrols, encounters and anything that asks for a `RoadWalker` get it, over
HPA* by default (`Pathing.Planner`). Grids are derived from the map and live
under `Cache/`, never in git; a pathing change does nothing until the grid
is rebuilt (`[PathLab hpa build`).

**Combat.** A creature is driven while it fights and wanders on its own AI
between fights; pack members are driven from the moment they stand, with the
pack beat as their eyes and legs. `Drive=` names the kinds (hostiles, crews,
patrols, prey, animals, pets, townsfolk; on this branch "crews" and
"townsfolk" are empty sets, since the economy and routine layers they named
stayed on the shard they came from). The motive layer (`Motive=`,
`MotiveWeight`, `Compel`) is the scaffold the policy was trained to be
deployed under: a kill/survive pair per kind, pressing while the side
outweighs what faces it, standing below that, fleeing when hurt and
outweighed. `GuardsAnswer=players` keeps the town guards out of monster
fights at the gate. `AggroArea` sorts tribes onto teams in the country round
Britain; `aggro area all` widens it.

**Measured on the shard it was trained on** (`ml/models/t-world-20d/MODEL.md`):
against the fifteen scripted duellists the policy wins 56% of 1500 halberd
duels and 77% of open-build duels; in a fresh live world with the scaffold
46% of fights it opens are real (three blows or more), 35% end as stand-offs.

**Measured on this branch** (2026-10-04, the three `Combat.cfg` keys off,
`Config/CombatLabHalberdEval.txt`, 100 duels a cell): the scripted halberd
wins 20% against the four scripted melee bodies and the policy 10%; the
mirror reads 50/42 for the script and 31/54 for the policy. On the fleet's
own bar, `CombatLabHalberdEvalAll.txt` (1500 trials, fifteen foes), the
scripted halberd reads 768 W / 565 L / 167 T here against about 1055 wins
on the shard, and the policy 428 W / 762 L / 310 T against 747 / 324 / 429:
it still owns the casters, the tamer and the turtle (67-71 of 100) and
loses the melee bodies it beats at home. On a live-world
copy over ten minutes of fast clock the world layer read 753 fights, 83% of
them real, 21% stand-offs. **The duel bars do not travel.** The shard's
duels run under rules this branch does not carry because they belong to
other modules of that shard: a drunk potion costs a swing
(`Custom/Healing/PotionCost`), potions intoxicate and the drunk fight worse
(`Custom/Healing/Drunkenness`), running in armour costs stamina and
stamina drives the pre-AoS swing (`Custom/Movement/ArmourFatigue`), thrown
potions are throttled (`Custom/Ruleset/ThrownPotions`). The scripted
duellists here drink eight potions a fight for free; the policy learned on
a shard where that was ruinous. To get the shard's numbers, port those
rules or retrain on these (`ml/RETRAINING.md`).

## Limits, honestly

- Felucca mainland only (`x < 5120`): the grids are built with
  `NetWidth=5120`, so the Lost Lands and the T2A dungeons have no HPA grid and
  fall back to the core search plus `RlPath`.
- The pathing stations, the aggro area and the encounter table are the
  country round Britain; another town is a config edit (`Pack1..32`,
  `Patrol1..16`, `Encounter1..32`, `AggroArea`).
- The policy knows T2A's rules as the shard it was trained on had them;
  a later era changes the game under it (`ml/RETRAINING.md`, "If the rules
  change"). The five pre-AoS combat fixes that shard carries sit under this
  branch (`fix/pre-aos-combat`'s commits: single armour absorption, hit
  points from strength before UOTD, the anatomy, lumberjack and alchemy
  bonuses from their own publishes). The armour one is not optional: stock
  pub57 absorbs a worn suit twice before AoS, and on the first T2A boot
  without it every one of 400 halberd duels timed out, scripted duellists
  included. The pre-AoS player damage halving and the anatomy and
  lumberjacking damage bonuses, which the training shard removed against the
  publish notes (its ruleset records the departure), stay on here and are
  keys in `Config/Combat.cfg`.
- `RlPace` reads SpeedInfo's classic speed table by reflection; a rename
  upstream degrades it silently to the stock stride.
- Two stubs differ from the shard this came from: bandaging is locked
  during a fight for a driven body (the rule the policy was trained under)
  and no body is ever drunk (the shard had a drink rule). `RlShard.cs` lists
  every such seam.
- Left behind on the shard: its routine layer (townsfolk with a day), its
  economy (crews the policy also drove), its castle watch, the field
  encounter layer (`RlField`), the shard-only lab verbs (`stuck`, `penned`,
  `guards`), and the client fork it runs with.

## Offering parts of this upstream

The stack is four branches, each a prefix of the next:
`fix/pathfinding-heuristic` (three core pathing fixes, PR-shaped on their own),
`feat/virtual-clock` (the clock behind `Core.TickCount`, PR-shaped),
`feat/pathing` (the module and three BaseAI hunks), `feat/combat-ai` (the
pre-AoS combat fixes, then the rest). The module folders keep the paths and namespaces of the shard they
were built on, so a sync is a file copy; a move to `Scripts/Services/<Feature>`
with a `ReadMe.txt` is mechanical if a maintainer asks.
