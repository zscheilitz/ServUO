# How the policy and the pathing got here

A timeline of the work on this branch, 2026-09-13 to 2026-10-04, with what
each step changed, what it measured and whether it survived. The full record
is `ml/README.md` (the journal, by section), `ml/world/PROTOCOL-17..20.md`,
`Scripts/Custom/Combat/DESIGN-scene-encoder.md` (protocol 21) and
`Scripts/Custom/Pathing/README.md` (the pathing, with its bug journal).
`ml/METHODOLOGY.md` distils the rules these runs taught.

## The combat policy

"Protocol" is the wire contract between the shard and the trainer: the
observation fields and the action list, both only ever appended to.

| Protocol | When | Obs x actions | What changed | What it measured | Verdict |
|---|---|---|---|---|---|
| 1-2 | 09-15 | 52 x ~40 | The bridge: one observation, one action, one reward per step; behaviour cloning from the scripted duellist, then PPO from the clone (README "One exchange per step" .. "Cloning first, then PPO") | The clone beats its own ladder and loses the game; cloning then PPO beats the demonstrator everywhere once pursuit is labelled as pursuit | Kept: the pipeline |
| 2 | 09-15 | +4 | Intoxication fields (BAC and the drink penalty, both sides) | The policy wins with one potion where the script uses eight; "the edge is refusing to heal" was tested and did not hold | Kept |
| 3 | 09-16 | 54 | `close_rate`, `foe_move_rate`: relative motion | Real information (clone recall up), bought nothing in wins; the environment moving under the runs cost 172 wins while the script moved 8 | A controlled negative |
| - | 09-15..16 | | Reward shaping knobs, self-play, decision rate, kiting explanations | No reward knob measurably helps and the seed spread is three times wider than thought; naive self-play teaches both copies to avoid each other; decision rate is not the kiting bottleneck | All withdrawn or negative; "never read a single run as a result" |
| - | 09-17 | | Zero-shot into other bodies; 6M steps; one model, seven bodies; the blind-pick game | At 6M every seed converges; one controller in seven bodies beats every specialist and the scripts were the weak link; two hands beat a shield and nothing beats the halberd | Kept: one model for all bodies |
| 4-5 | 09-18 | +cursor | The held cursor (`hold_cast`/`release`) and a lesson in priors: a grown action at logit zero is never sampled | The precast can be taught and is not worth teaching yet; Paralyze found by the policy; meditate added | Kept the actions; the lab-only heavy Flame Strike stayed in the lab |
| 7 | 09-18 | | Fights open at sight range (18 tiles apart); a precast window before the bell | A precast is a pre-fight decision | Kept |
| 8 | 09-18 | 78 | The foe's last few actions and both swing cycles: memory as input | Cast in the gap; the melee stand-off appears | Kept |
| 9 | 09-18..19 | | Walls in two layers: reachability is the pathfinder's, the policy gets rays and the path's heading; the terrain curriculum light/broken/dense/anywhere | The terrain timeouts were the scripts' legs, not the policy's; running away and ending the chase scored apart | Kept |
| 10 | 09-19 | +build | The build is the policy's: open templates where the net places skills | The open bodies get their spellbook; what one build was worth | Kept |
| 11-12 | 09-20 | +stats | The whole character: 700 skill points and 150 stat points placed by the net, a skill bought whole | What the whole character built from a uniform prior; the 25-Str weight trap | Kept |
| 13 | 09-20 | +flee_value | What running away is worth is the runner's business: the stakes as an input | The stakes are understood: the archer runs when told to | Kept; became the motive |
| 14 | 09-20..21 | 142 x 52 | Creatures under the policy: `AIType.AI_Rl`, the `RlBody` seam, `self_speed_norm`; roles (bot/creature) trained one at a time against a frozen other | Stock creatures vs scripted cells: Cyclops 15%, Lich 4%, OgreLord 94%; under the policy ElderGazer 99.6%, Lich 98.7%, Daemon 95.5%, melee creatures stand off | Kept; three models by role (P/E/Q) for the lab |
| 15 | 09-21..22 | +slider, intent | The difficulty slider (client-side, never trains), the intent readout (kill/hold/flee/chase), the repertoire mask, reflect prebuffed at the bell; random player bodies rolled at the bell | | Kept |
| 16 | 09-24 | 224 | Parties up to eight a side with no party layer: the duel policy sees allies, enemies and barks spoken in the world (focus, help, back, push) and picks targets; team credit on terminals | Noobs under the policy beat the scripted party (1334 v 1228); barks as trained cost more than they buy; a bark cooldown overflow went unnoticed for four runs | Kept, barks rationed |
| 16 field | 09-25 | | A fight that is not a trial (`RlFight` seam): the economy's crew at Britain hills against harpies, five arms | A Combatant pointer is not a fight (blow/reach/LOS rule); kit is toughening | Kept the seam |
| world | 09-26 | | `RlNet` in-process, `RlWorld` with N sides opened on the first blow, tribes as teams, patrols, packs on the roads; motives (press/stand/flee as a tilt and a mask), truce, rationed barks, name tags | The policy alone stands off: 40% real fights v stock's 78% in the lab, 56% stand-offs over 11 h live; with motives 61-68% real | Kept; the scaffold |
| 17 | 09-26..27 | 226 | The motive as an input: kill/survive dealt per fight, the reward weighted by the pair and a time cost, per-team world verdicts | The pair is learned without a mask (halberd at 1/0 wins 83%, draws 7%); the arena pair does not carry into the world alone; a 4M world fine-tune moves it (20 to 33% real alone); 20M drifts with the world; **the mixed diet** (arena + world) keeps both | `t-world-c` deployed 09-27 |
| 18 | 09-27..28 | 229 | The bow: the press compulsion had closed every body to one tile whatever its reach (a mask beats the net); `bow`, `shot_ready`, `ranged_allies_on_foe`; `RlNet` loads an older protocol's policy | Stand-offs 30% to 21% from the reach fix alone; the archer learned to stand and shoot beside a shooter, not to bait; the duel bars were a capacity plateau (256x256 recovers the casters); every world run had trained with the scaffold off; **pack density** ordered every arm's world score | Shard kept `t-world-c` |
| 19 | 09-29 | 234 x 64 | The ledger: terminals weighed by allies fallen and enemies killed; three heal-ally verbs; five ally fields | The team reward had fired for one death in ten; 19b matched in the world and collapsed the halberd duel (18% v 48%) | Not deployed |
| 20 | 09-29..10-02 | 237 x 73 | Slot verbs (heal the ally the net names); no greedy steps in a fight, `RlPath`'s wide box, flee under fire, exact-goal replans; stages: C the duel recovery, **D the heal credit**, W the wider net, E the cure credit | 20b lost the duels (chain without a duel batch); 20c brought them back; **20d** the best four bars yet (3497 v 3080) and 46% real / 35% stand-offs with the scaffold; 20e and W did not beat it | **`t-world-20d` deployed 10-01, shipped here** |
| 21 | 10-02..04 | rows (not shipped) | The scene encoder: entity tokens and attention over the field; a pointer head over ally slots | **The rows do not pay** at 4M: withholding them costs 0.96 sigma; attention over them 2.9% v 20%; the pointer head is template-conditional (+10 on melee parties, 0 on mage parties, p<0.05 pooled over a 2x2 grid of seeds) and unresolved under the fine-tune recipe; **every warm start at 3e-4 regressed, 5e-5 holds** | Nothing shipped; the recipe in RETRAINING.md |

The deployed lineage: `t-party-d` (16) -> `t-world-b` (17, from the arena) ->
`t-world-c` (17, 4M world fine-tune) -> `t-world-m/n/p/q` (18, mixed) ->
`t-world-19a/b` -> `t-world-20a/b/c` -> **`t-world-20d`**. Side lines that
did not ship: `t-field-b` (16 in the field; collapsed the duel bars),
`t-world-w/s` (256x256; the casters recovered, the world did not), `t-world-20w/e`.

## The pathing

| When | What | What it found |
|---|---|---|
| 09-13 | `LongWalk`: chained legs through `BaseAI.MoveTo` to stay inside the 38-tile horizon; "hierarchical long-distance pathing layer (incomplete)" | Round trips complete; the failure diagnosis corrected the same day |
| 09-15 | `RoadGraph`: the roads read off land tiles as a 4-tile lattice, `CoarsePath` and `RoutePlan` joining it to the tile pathfinder | Continental walks on roads work (Trinsic to Minoc) |
| 09-15..22 | `RoadNetwork`: the navigation-app model (junctions, edges, bridges), saved per facet; `WalkGrid`: the whole map as a walked lattice, nodes as components inside a cell | Nothing plans on the game loop; planning 1-14 ms on a worker (`Offload`) |
| 09-22..23 | `HpaGrid`/`HpaRouter`: HPA* behind the `IJourneyPlanner` seam, `Pathing.Planner=hpa`; live on the shard 09-23; `Gait`, the walker's own clock at the client's stride | The road weight is a policy (300% off road keeps NPCs on roads); the later map paints roads with unnamed land tiles, so a name-based road rule missed a quarter of the road; the walker must not pace on the AI timer |
| 09-25 | Entrance runs split where border tiles cannot step to each other (file version 3); `Penned` (routines that cannot reach their goal); locked doors excluded at build | A miner stranded on a ledge beside a cave floor; Trinsic's paladins on a beach the town does not connect to |
| 09-28 | The shard's history commit "long-distance pathing, so an NPC can walk across the continent" | |
| 09-29 | `RlPath`: a wide z-aware A* where the core 38-tile box refuses; `Mover`: the plan before the greedy step for every creature; the walk grid directed (version 4) | The core box is centred between the bodies, so a way up a bank 20 tiles along is outside it; a one-way drop read as a climb |
| 10-02 | Door tiles never seeded, nearest-the-ground at doors, locked doors unowned, in the walk grid as well as the HPA grid | 1004 building interiors had been stranded; the fix had sat in the source for days while the cached grid predated it -- "a pathing change does nothing until the grid is rebuilt" |

## Conclusions withdrawn

Kept here because the record of what was retracted is as useful as what
held: the potion finding and the error bars that produced it (09-15); the
bimodality of the eight seeds (09-16); the "policy encodes the exact combat
rules" reading of the environment's drift (09-16); the first weapon-sweep
run that said the opposite of the second (09-17); the heal-potion A/B that
did not replicate; "the interleave was too thin" (09-28, it was a plateau);
"training in the deployed configuration will fix the world nets" (09-28);
and in protocol 21 a matchup story, an interaction, a two-seed estimate, a
drift pattern and a self-play mirror, five in one session, each from fewer
than three seeds.
