# Long-distance pathing

ServUO's tile pathfinder refuses any goal beyond 38 tiles
([FastAStarAlgorithm.cs](../../Services/Pathing/FastAStarAlgorithm.cs), `AreaSize`
/ `CheckCondition`). Beyond that it does not return a worse path, it returns *no*
path, and `BaseAI.MoveTo` falls back to stepping straight at the target. That is
the whole mechanism behind cross-town NPCs walking into a wall and standing there.

This directory is the layer above it.

This layer has no design half — it is enabling work, and the thing it enables is
[35-npc-routine.md](../../../../UO-Blackrock/docs/35-npc-routine.md): NPCs that leave the shop and walk
somewhere. The reason a farmer's commute is 330 tiles rather than a contrived
number is argued there.

## Status: continental walks on roads work

Five round trips across the mainland, each one walked out and back by a real
creature under the real movement rules, with the game clock compressed by
`FastClock`:

| Trip | Straight line | Track | Steps out / back | Detours out / back | Re-routes |
|---|---:|---:|---:|---:|---:|
| Britain → Minoc | 1,952 | 3,162 | 3,163 / 3,159 | 4 / 4 | 0 |
| Trinsic woods (1806, 3029) → Minoc | 2,700 | 5,148 | 5,153 / 5,150 | 12 / 12 | 0 |
| Trinsic woods (1952, 3107) → Minoc | 2,744 | 4,770 | 4,776 / 4,773 | 10 / 10 | 0 |
| Trinsic woods (1972, 3037) → Minoc | 2,672 | 4,803 | 4,810 / 4,806 | 11 / 12 | 0 |
| Britain woods (1451, 1501) → Vesper | 1,667 | 2,532 | 2,534 / 2,538 | 8 / 9 | 0 |
| Yew → Trinsic moongate | 2,437 | 3,874 | 3,873 / 3,888 | 9 / 11 | 0 |

The previous design, a road lattice discovered per trip and a list of waypoints
between which the walker had to find its own way, got about 1,100 tiles of the
Britain–Minoc road before it wedged and gave up.

What is not settled:

- **Detours of 3–6 steps, about one per 400 tiles**, mostly logged as "off the
  track", and mostly at the same handful of places in both directions. They are
  harmless and the cause is not identified.
- **Refused steps, one to five per trip**, at bridge decks and ramps: a step the
  build-time walk made (with no mobile) that the movement rule refuses for a live
  creature. The walker detours round each one. Why the two answers differ is not
  identified.
- **Route quality has not been checked by hand.** Britain to Minoc goes round the
  south of the Covetous mountains; that may or may not be the road a player would
  take.
- **Only the mainland was tested.** Islands are not connected to the network and
  no trip to one was tried.
- `GoToIntent` (Scripts/Custom/Routine) now uses `RoadWalker` for long trips whenever a
  walk grid exists, and `LongWalk` only on a map without one. That path compiles and
  has not been run with routine NPCs.

## HPA*: the alternative planner

The road network and the walk grid above are HPA*-shaped and are not HPA*. Their
abstract nodes sit at cell centres rather than on borders, and crossing a node is
free, so an abstract path's length is wrong and every hop has to be re-solved with
the tile pathfinder while walking. `HpaGrid.cs` / `HpaRouter.cs` are HPA* as the
paper has it (Botea, Müller and Schaeffer, *Near Optimal Hierarchical Path-Finding*,
2004), built as a second planner behind one seam rather than as a replacement:

| | Road planner (`RoadRouter`) | HPA* (`HpaRouter`) |
|---|---|---|
| Data | walk grid (pitch 4, one node per component per cell) + road network | one step table for the map + clusters of 16 with portals |
| Abstract node | a component's representative tile | a crossing on a cluster border |
| Cost through a node | none | the shortest walk between the two portals, cached at build |
| Track | node reps a hop apart off road, exact on road | one tile per step, everywhere |
| Crossing a node while walking | FastAStar on the game loop, per blocked step | not needed; the track is exact |
| Planning | worker | worker, including refinement |
| Roads | the network's own graph, off-road steps cost 140% | by weight: a step onto open ground costs `HpaOffRoadPercent` of a road step, onto forest floor or marsh `HpaRoughPercent` |

### The seam

`JourneyPlanner.cs` is the switch. `IJourneyPlanner` plans a `Journey` off the game
loop and names a *closure* for a track point the walker could not reach;
`RoadWalker` follows either planner the same way and keeps one set of closures it
does not read. `JourneyPlanners.Default` is what routine NPCs get, from
`Pathing.Planner` in `Config/Pathing.cfg` (`road` or `hpa`); `walk planner hpa` on
the control channel switches it live, and `walk hpa route|trek` tries HPA* on one
trip whatever the default is. Nothing of the older design was removed.

### What is built

Three passes over every tile of the covered area, on the game loop in 20 ms slices
because they ask the movement rule, then everything else on a worker:

1. **stand** -- `StandZ` for every tile, the walk grid's seed rule.
2. **adopt** -- any tile the movement rule can reach from a standable neighbour is
   owned at the height it is reached (the same rule, for the same reason: real floor
   fails `StandZ` and passes `CheckMovement`).
3. **steps** -- for every owned tile, which of its eight steps the rule allows onto
   another owned tile within 8 z of that tile's height. One byte per tile.
4. **portals** (worker) -- along every cluster border, a maximal run of legal
   crossings is an entrance. A run up to `HpaPortalSpacing` (6) wide gets one portal
   in the middle; a wider one gets portals about that far apart, both ends included.
   **Every run of road across a border gets a portal on the road as well**, so a
   route that wants the road has a crossing on it to aim at.
5. **cached costs** (worker, all cores) -- one local Dijkstra per portal node inside
   its cluster, read off at every other node of the cluster.

    Felucca: 320 x 256 clusters at pitch 16, 4,762,633 walkable tiles,
    156,511 portals (10,098 on roads), 313,022 nodes, 4,281,576 intra-edges,
    341 pieces; largest 79.3% of nodes
    step table 71 s wall (32 s working) in 1,559 slices of at most 31 ms,
    38,100,095 movement probes; portals and costs 0.4 s; 15 MB on disk

The step table is what makes the whole planner pure. A tile A* over a byte table
runs on any thread, so the local searches that insert the start and goal and that
refine each abstract edge into tiles all leave the game loop. The price is memory:
a byte of steps and a byte of height per tile of the covered area, about 75 MB
loaded against the walk grid's 15 MB. It is loaded at boot only when it is the
default planner, and on first use otherwise.

### A journey

1. `TileAt` for each end: the tile itself if owned at about that height, else the
   nearest owned tile within two.
2. Insert: a local Dijkstra from the start over its cluster gives the cost to each
   of the cluster's portals; a reverse one from the goal gives the cost from each
   portal of its cluster. Same cluster: the direct local cost is a candidate too.
3. A* over portal nodes, octile heuristic at the road step cost (admissible at
   `HpaHeuristicPercent=100`). A node's edges are its cluster's cached costs plus the
   single step across its own portal, if that direction is legal.
4. Refine: each abstract edge that is not the step across a portal is a local A*
   inside its cluster. The result is one tile per step from end to end.

    Britain -> Minoc     2,438 points, 392 portals, 134,144 abstract nodes expanded, 53 ms
    Britain -> Vesper    2,749 points, 444 portals, 120,548 expanded, 34 ms
    woods -> Vesper      2,393 points, 390 portals,  91,851 expanded, 32 ms
    (road planner: Britain -> Minoc 3,117 points in 10 ms)

Slower to plan than the road planner -- it searches a graph of 313,022 nodes rather
than 1,641 junctions, and the road weight makes the heuristic weak off road -- and
still tens of milliseconds on a worker, which is nothing the game loop sees. The
heuristic is octile distance at the road step cost, so `HpaHeuristicPercent` buys
search back at the price of a little length, Britain to Minoc:

| Heuristic | Abstract nodes expanded | Track | Worker time |
|---:|---:|---:|---:|
| 100% (admissible) | 134,144 | 2,438 | 53 ms |
| 150% | 85,241 | 2,464 | 33 ms |
| 200% | 53,965 | 2,473 | 21 ms |

150 is the default: a percent longer for forty percent less search. It is read at
search time, so `walk hpa set heuristic <n>` takes effect at once.

### Walked

Britain <-> Minoc, one round trip under `FastClock`, the same trip as the first row
of the table at the top:

| | Steps out / back | Detours | Re-routes | Game loop per leg | Worst tick |
|---|---:|---:|---:|---:|---:|
| Road planner | 3,163 / 3,159 | 4 / 4 | 0 / 0 | 90 -- 130 ms | 10 -- 23 ms |
| HPA* | 2,435 / 2,433 | 7 / 8 | 0 / 0 | 57 ms | 0.8 ms |

Fewer steps because the route is more direct on the same roads; a worst tick under
a millisecond because no tick ever runs FastAStar to cross a node -- the 3 ms of
detour pathfinding per leg is the eight single-obstacle detours.

### The Britain commutes

The town's 142 enrolled NPCs, in the lab copy under `FastClock`, walked through the
same six block changes under each planner. `FastClock` speeds timers and not the UO
calendar, so the clock was shifted (`routine time 06:00` / `19:00` / `23:00`) and the
town sampled 75 s of real time after each shift, by which point everyone who was
going to arrive had. The road planner went first, then the default was switched
live; the failure counts are cumulative, so the column is the change over the six
shifts.

| | At post, each 06:00 | Farthest from post | Walk failures over the six shifts |
|---|---|---:|---:|
| Road planner | 87, 85, 82 of 95 | 8, 62, 151 tiles | +5,619 |
| HPA* | 87, 87, 87 of 95 | 8, 8, 8 tiles | +3,883 |

The eight NPCs away under both planners are within eight tiles of their post: a
counter or a seat the last approach cannot reach, which is not routing. What the
road planner accumulated over the day -- Hobart 150 tiles short, Jumoke 80, Bindy
60 -- HPA* delivered to within two tiles. Under HPA* one NPC (Evelyn, a night-shift
mage) spent a re-route budget on "no progress along the track"; she arrived on the
next intent. The tavern side was the same under both: 12 of 13 claimants seated
after each 19:00.

Order was not controlled -- the road planner ran first on a fresh boot, HPA* after
it -- so treat the gap as indicative until the phases have been run the other way
round.

### Roads, by weight

`HpaOffRoadPercent` is the whole road policy and it needed measuring. At the first
guess of 150 the planner beelined Britain to Minoc through the forest, 2,087 tiles in
a near-straight line: the road there is 1.5x the walk across country, so they tied.
At 300 both continental routes sit on the road, and a road up to three times the
length of the way across country is still taken. The value is baked into the cached
costs, so it is part of the file's identity and a change means `walk hpa build`.

**The road the rule could not see (2026-09-25).** With the carters running Minoc and
Yew to Britain all day at 300, their track log put 18% of their steps on forest land
and another 5-7% on a land tile with no name in TileData, 0x3FF8. A census of the
mainland found 60,609 of it, laid in strips exactly as dirt is (48% of its tiles have
all four orthogonal neighbours the same; dirt scores 44%, forest 91%): it is the
brown road tile the later map paints whole stretches with -- the road north-east of
Britain from the crossroads to the swamp, every road in Yew, roads at Trinsic, Vesper
and Skara Brae. `RoadGraph` matched land by name, so to both planners that road was
open country priced like the grass beside it, and the planner cut its bends through
the woods because as far as it knew there was no road to stay on. The same census
found the marshes are unnamed land too (0x3DC2-0x3DF3, 41,000 tiles in blobs east of
the Britain-Minoc road, south of Britain and round Trinsic), so a rule that looked
for "swamp" statics saw only the old marshes. `RoadGraph.RoadLandRanges` and
`Ground.RoughLandRanges` carry those ids, and both are in the signature every cached
pathing file records, so all three files were stale at the next boot and rebuilt
(`walk net build`, `walk hpa build`).

**Rough ground.** `Ground.cs` sorts every tile into road, open, or rough (forest
floor, jungle and marsh, by TileData name or the unnamed ranges above), the HPA* file
carries a rough bit beside the road bit, and `HpaRoughPercent` prices a step onto
rough ground. The default is twice the open figure, so a meadow is worth a detour of
up to twice its length round the woods. Measured on the four carter legs (Minoc depot
<-> Britain market, Yew depot <-> Britain market); the route report prints the ground
under the track, where "verge" is a step beside a road tile, on a transition tile or
round something in the way:

| open / rough | Minoc -> Britain | Britain -> Minoc | Yew -> Britain | Britain -> Yew |
|---|---|---|---|---|
| 300 flat, road rule blind to 0x3FF8 | 1,921 pts: road 1,082, open 742, rough 97 | 1,923: 1,078 / 756 / 89 | 1,786: 1,144 / 517 / 125 | 2,092: 1,434 / 633 / 25 |
| 300 / 600 | 2,360 pts: road 2,137, verge 29, open 194, rough 0 | 2,348: 2,120 / 23 / 204 / 1 | 2,004: 1,967 / 6 / 30 / 1 | 2,004: 1,967 / 6 / 29 / 2 |
| 400 / 800 | 2,378: 2,163 / 24 / 191 / 0 | 2,372: 2,165 / 17 / 189 / 1 | 2,014: 1,982 / 6 / 26 / 0 | 2,010: 1,975 / 6 / 29 / 0 |

The woods left the routes at 300/600 the moment the planner could see the whole
road; 400/800 moved a dozen tiles, so the open steps that remain are the legs with no
road at all (the Minoc depot, the pass) and 300/600 is what the config says. Each
route is 20-25% longer than the shortcut it replaced, all of the difference on the
road, and the abstract search is smaller (21,112 nodes for Minoc-Britain against
47,924) because the road is now the cheap corridor the heuristic expects.

### Entrances at two heights

An entrance is a maximal run of legal crossings along a cluster border, and a run no
wider than `HpaPortalSpacing` gets one portal in its middle. That is the paper's
rule, and it assumes what is true of a flat grid: that the tiles of a run can reach
each other. Britannia has one z per tile here, and a border at the Minoc mines runs
along a cave floor at z 0 for six tiles and then a ledge at z 60 for one: one run,
portals at the z 0 tiles, and the ledge tile with a legal crossing east and nothing
it can reach inside its cluster. Ogden the miner stood on (2575,487,60) for nine
shard hours, "no portal can be reached from the start's cluster", 365 stalls, the
local planner refusing too ("no coarse route", the way down being beyond its box).
The same file had a portal at (2575,492,40) with zero intra-edges, which is the
same fault seen from the portal's side. A run now continues from one crossing to
the next only while the tiles on *each* side of the border step to each other
along it (`Joined`), so a ledge gets its own entrance and its own portal: 156,164
portals became 156,512 and 293 pieces became 342, the new pieces being ledges
that were never really part of the floor beside them. Ogden's route out planned
at once (287 points through the mine's upper level, 42 portals). File version 3.

### The penned

Two paladins at Trinsic stood on the beach north of the docks all day, "socialising at
The Keg and Anchor" by their routine and never getting there: the beach is a 594-tile
strip walled off from the town (a one-way drop onto it, no way up), every plan failed
with "the goal cannot be reached on foot from here -- another landmass, or shut in",
and the walk counters climbed past a thousand while the answer was thrown away with
each retry. `Penned.cs` asks the question once, for everyone: does the tile an NPC
stands on share a piece of the abstract graph with the tile it is trying to reach
(`HpaGrid.PieceOf`, one cluster search each, so a sweep of the shard's routines is
milliseconds)? `walk penned` lists the answers with an overview map and a close-up
each -- `penned` for two pieces, `shut in` for a tile that reaches no portal, `off the
grid` for a floor the grid has no tile for, the last two only once walks have failed
-- and `walk penned free` moves each to its target. A body at its own post with
nothing failing gets the structural question instead: its home against every house
within its social reach, penned if none of them stands on its piece. Not the
routine's own picker: that wants a seat free at this instant and skips every house
the NPC lately failed to reach, so a penned paladin got nothing back and a full house
sent Moonglow to Nujel'm; and not plain nearest, which sent every Magincian to Ocllo
and half of Britain to the castle kitchens. That is what catches the paladins abed at
four in the morning, nothing failing, who will stand at the water again by seven:
"home on piece #43 (20 nodes); no house within 150 tiles on it, nearest The Rusty
Anchor on piece #0". The crew trace sweeps once a shard minute and writes a `!PENNED` event the
first time it finds one, which the viewer marks. The cause is almost always a spawner
somewhere the town does not connect to, and the report prints the NPC's home so the
spawner can be found; freeing the NPC without moving it pens it again at its next
block, from the other side. `walk penned <name>` prints the check's working for one
routine, which is how a diagonal step was found to matter: Basil abed a tile and a
half from his post read as a walk to a target on his own piece, so "at its post" is
now within two tiles. The lab's sweep finds eight: both paladins on the Trinsic beach
(piece #43, twenty nodes, The Rusty Anchor 26 tiles away on the town's piece); Regina
and Odell on Castle British's upper level, which is its own piece because the grid
carries one height per tile; and four farmers and ranchers west of Britain whose only
houses within 150 tiles are the castle's own kitchens -- not penned so much as
without a tavern, which the report says in the same words.

### Closures

What the walker hands back when it cannot get on is the **tile** it could not
reach. Every search made at plan time goes round a closed tile, a portal standing on
one is closed with it, and a cached edge whose only walk crosses one fails at
refinement and has its far node closed for a second search. The first cut closed
the next portal along instead, and on a one-tile riverbank strip in Britain with an
NPC planted in it (1518, 1640) that changed nothing for seven re-routes: the portal
was ten tiles on and every new plan began with the same blocked step. At 300% the
route no longer uses that strip, which is a coincidence and not a fix; the tile
closure is the fix.

### Locked doors

The movement rule is asked without a mobile, which is what lets the whole table be
built off the walkers' backs -- and that rule lets everything through every door. A
live NPC opens an unlocked one and stops dead at a locked one. Regina stood at the
Britain castle gate (1399, 1625) for a whole day, under both planners, on a track
through it: the passability dump shows a line of `L` there. The build now reads
every `BaseDoor` with `Locked` set and keeps those tiles unowned -- 23 on Felucca --
so a trip into the castle is refused in a millisecond as shut in, which is the true
answer, rather than walked into. The walk grid and road network were built the same
way and have the same hole.

An unlocked door has the opposite problem. A shut door fails the fit test at floor
height, so `StandZ` seeds the tile with the next surface up -- the roof, where there
is one. The two doors in Castle British's south range corridor took the roof at z 52
with a north-south pair of steps, the corridor at z 30 was cut in two, and every yard
leg of the castle watch was refused as shut in. Door tiles are now never seeded; the
adopt pass gives them the floor from a neighbour, whose step through the door (the
rule is asked without a mobile) lands on it. The roof loses those tiles, which it
never really had.

#### The walk grid had the same hole, and the keep paid for it

Both of those rules lived in `HpaGrid` alone. The sentence above admitting that the
walk grid shared the hole stood for a week, and what it cost was the king's keep.

`WalkGrid.Builder` knew nothing about doors at all, so EVERY doorway on the shard
took whatever `StandZ` answered -- and at a door under a roof, `StandZ` answers with
the roof. Castle British's east double door is the only way between the great hall
and the rest of the world, and the grid held it like this:

| tile | node sits at | piece |
|---|---|---|
| (1357,1624) inside | (1357,1625,**50**) | **1327** -- the keep |
| (1359,1624) the doorway | (1359,1625,**72**) | 1421, two nodes |
| (1359,1625) the doorway | (1359,1625,**72**) | 1421, two nodes |
| (1361,1624) outside | (1361,1625,**50**) | **0** -- the world |

Two tiles of doorway stranded twenty-two units up on the roof, and a castle keep in
a pocket of its own. `hpa route 1365,1625,50 1355,1612,50` -- sixteen tiles, both
ends indoors on the same floor -- answered "the goal cannot be reached on foot from
here -- another landmass, or shut in".

Both rules are now in `WalkGrid.Builder` as well, lifted from `HpaGrid` rather than
rewritten: a door tile is never seeded, a locked one is never owned, and the build
line counts both. One difference was needed. The walk grid's adopt pass takes the
FIRST neighbour that lands, and at a doorway the first neighbour is frequently the
wall's own roof -- which lands on the roof and reproduces the exact fault it is
there to cure. A door tile therefore weighs all eight and takes the landing nearest
the ground, the way `HpaGrid` already did. Everywhere else first-wins stands: open
country wants it and it is cheaper.

The keep was what made it visible, but it was never only the keep. The first build
with the rules in it reports what the hole was actually worth:

    1004 door(s) adopted from the floor, 429 locked one(s) kept shut

A thousand doorways on Felucca had been sitting on roofs, which is to say a thousand
buildings had an interior the planners could not route into.

#### A cached grid is a snapshot, and this one was two days stale

The unlocked-door rule had been in `HpaGrid` since the long-distance work, and the
keep was sealed under HPA\* anyway -- because `Cache/Pathing/hpa-Felucca.bin` was
built on the 26th and the rule landed on the 28th. Nothing re-reads the source. A
derived file is only ever as new as the last `hpa build`, and rebuilding it joined
137 stranded fragments in one pass:

    before   594 pieces; largest 246,666 nodes = 78.9%
    after    457 pieces; largest 247,320 nodes = 79.1%

So, in general: **a pathing change does nothing until the grid it changed is
rebuilt**, and neither grid rebuilds itself.

And in particular, the build also snapshots which doors were locked AT THAT MOMENT.
The premises layer now locks and unlocks shop doors on the town clock, and 453 were
locked at this rebuild against the 23 this section was first written about. A grid
built at midnight believes a shut shop is a wall until the next build. That is a
real limitation of a static grid over a world with a clock in it, and it is not
solved here -- it is only worth knowing before reading a piece count.

### Route memory and the boot-time prewarm

The abstract A* is where the milliseconds are, and a commuter runs the same one
every day. `HpaGrid` remembers each abstract route by its first and last portal
node, with the abstract cost between them; a later query prices every remembered
route between its own seeds and exits with that day's insertion costs and takes the
best before searching. Same cluster to same cluster is a hit, tile for tile is not
required. Never with closures, which the memory knows nothing of; the memory dies
with the grid, so a rebuild starts it empty. And never for a trip under 64 tiles
(`HpaGrid.MemoryMinTiles`): nothing checks a remembered route against a fresh
search, and across a cluster or two the best remembered pair can be a long way
round -- 41 tiles remembered against 19 searched for one leg of the castle keep --
while a short search is a few hundred nodes anyway.

    Britain -> Minoc, first plan    84,831 abstract nodes, 27.9 ms
    Britain -> Minoc, second plan   remembered, 0 abstract nodes, 2.0 ms (same track)

`CommutePrewarm` (Scripts/Custom/Routine) plans every enrolled NPC's regular trips
into it twenty seconds after boot, on the workers: post to the nearest venue with a
bed, post to the nearest venue, and back, once per distinct pair. Britain: 290
routes for 96 NPCs. `walk hpa prewarm` runs it by hand, `walk hpa memory` reports.
Roughly half the prewarm plans are refused -- a venue centre with no owned tile
within two of it, or a post shut behind a locked gate -- and `walk hpa memory` lists
the reasons with an example each; those are commutes that cannot be walked either.

### Prime time

What runs where, after all of the above:

| Work | Thread | Cost measured |
|---|---|---|
| Step table | game loop, 20 ms slices | 71 -- 83 s wall once, worst slice 31 ms |
| Portals, cached costs, save | worker (all cores) | 0.4 s |
| Load | main thread at boot, only when the planner is `hpa` | 0.7 s |
| Plan: insert, abstract A*, refine | worker | 2 -- 55 ms |
| Prewarm | worker | 63 ms for 334 routes |
| Step, match, detour, closure | game loop | 57 ms per continental leg, worst tick 0.8 ms |

Through a day of block changes with 142 enrolled NPCs the two-worker `Offload` pool
never queued: 2,292 plans, worker time 0.5 ms on average and 117.6 ms at most,
longest wait for a worker 1.0 ms, longest completion on the main thread 0.79 ms.
The one piece of main-thread work of any size is the build, and it has to be there:
it asks `CheckMovement`, which reads sectors. `Pathing.HpaAutoBuild` runs it at boot
when the planner is `hpa` and nothing is on disk, sliced as ever; it is off by
default because a build is a thing to watch, and the cache file is the deployment
artefact -- build it once in a lab copy and ship `Cache/Pathing/hpa-<map>.bin`.

What a shard that turns this on should still know:

- 75 MB resident for Felucca, against 15 MB for the walk grid.
- The file knows nothing placed after it was built -- houses, decorations, doors
  locked later. The walker's closures and re-routes cover the difference, and a
  rebuild is 83 s.
- One height per tile. Remington the weaver stands on a floor at z 50 the build
  chose because the ground under it is not standable; anything on the other level
  is invisible to him.
- The last few tiles are not the planner's. Of 17 routines with walk trouble after
  a day under HPA*, 13 were within three tiles of their post or seat -- a counter
  or a chair the final approach cannot stand on -- and would be the same under any
  planner.

### Switched on

pub57 went over on 2026-09-23 without a restart: the lab's `hpa-Felucca.bin` copied
into `Cache/Pathing`, `walk hpa info` to make `HpaGrid.Get` load it (0.7 s, on the
control channel's tick), `walk planner hpa`, `walk hpa prewarm`, and `Planner=hpa` in
the config for the next boot. The thing that prompted it: Edolie and Hobart standing
in the yard south of the Cat's Lair all day, in a Work block, with their posts
twenty and seventy tiles north. The road planner's answer from `(1433,1713)` to
Edolie's shop is 18 points, 17 of them off-road hops between pitch-4 cells, and the
track runs straight north through the building's wall at y=1711 -- adjacent cells
whose reps are mutually unreachable, and a walker that re-routed seven times to the
same answer before falling back to stepping stones placed north of the same wall.
HPA*'s answer is 67 tiles: out through the yard's south-east gap and round the block
on the street. `Logs/Pathing/maps/route-road-1433_1713-1436_1691.png` and
`route-hpa-…` are the two side by side; `catslair.png` is the block.

And the thing the lab could not have shown: with the planner live, Edolie set off
on her 66-point track and made three steps in five minutes. `RoadWalker` gated every
step on `BaseAI.CheckMove`, which is the mobile's own move clock, and `VendorAI`
charges that clock thirty to a hundred and twenty *seconds* per step
(`BaseVendor.GetMoveDelay`). Every shopkeeper on a long trip had been walking at a
tile a minute under both planners -- Edolie's fourteen steps in a day were not a
routing failure at all -- and the lab never saw it because `FastClock` compresses
`Core.TickCount`, so a minute's lead on the clock is an eighth of a second at 480x,
and the treks walk a bot with an ordinary AI. The walker now paces itself from
`SpeedInfo.TransformMoveDelay` and clears the AI's clock for exactly the step it is
about to take, as the routine's stepping-stone walker already did (`Intents.cs`).
Measure walking cadence on a vendor with the fast clock off before believing it.

### The gait: one mover, on its own clock

The fix above still let the core AI pace the walk, and clearing its clock before each
step only moves the stutter: a step taken on the routine's 100 ms drive tick lands up
to 100 ms early or late on a 400 ms stride, and the client animates every step over
a fixed time, so it is the interval wobbling that reads as a stutter, not the mean.
`Gait` (Scripts/Custom/Pathing/Gait.cs) is the walker's own legs: one shared timer at
ten-millisecond priority serves every gait; each keeps a due time it advances by a
stride per step (a late tick does not push the next), takes the stride from
`SpeedInfo.TransformMoveDelay`, sets the direction and calls `Mobile.Move` itself,
opens the door in the way as `DoMoveImpl` would and retries at once. It never reads
or writes the AI's move clock, and while it is driving a creature
`BaseAI.DoMoveImpl` refuses to move it, so nothing interleaves. `RoadWalker.Step()`
is now a poll -- "still walking?" -- and a walker nobody polls for five seconds stops,
because a parent intent can drop it on a timeout without a word.

The client keeps a short queue of steps per mobile and plays them at walking speed.
`Pathing.GaitLeadSteps` issues that many steps sixty milliseconds apart at the start
of a walk so the queue is never empty when a tick lands late; the price is that the
server's position runs that many tiles ahead of the picture for the whole walk,
which is why it is 0 by default. `walk gait` prints the measured cadence (mean
interval, coefficient of variation, worst lateness) for every gait since boot, and
`walk gait lead <n>` / `walk gait floor <ms>` set the two knobs live. The routine's
short-hop walker (`Intents.cs`, stepping stones through `BaseAI.MoveTo`) still paces
on the drive tick with the clock repair; moving it onto the gait is the next step.

The first gait measurement was smooth and still wrong: Edolie at 800 ms mean, cv
0.01. `SpeedInfo.TransformMoveDelay` caps the stride at `MaxDelayWild` (800 ms) for a
"monster", and `BaseCreature.IsMonster` is `!Controlled` -- every townsperson on the
shard is a monster to it. The client plays a step over a fixed time, `Mobile.WalkFoot`
(400 ms on foot; 200 running; 200 / 100 mounted), and stands still for the rest, so
an 800 ms stride is a half-second stop on every tile, however regular. With
`Pathing.GaitMatchAnimation` (on by default) the stride is the client's step time for
the creature's speed class -- walk or run decided from SpeedInfo's delay against the
same thresholds `DoMoveImpl` uses -- and townsfolk walk at 400 ms a tile, the pace of
a walking player. `walk gait match off` restores SpeedInfo's delay.

### The tile pathfinder as the fallback, and the castle guards

`LocalPlanner` (JourneyPlanner.cs) wraps FastAStar as a journey: the same 38-tile box,
run on the game loop in well under a millisecond, every level of the map known to it.
The road walker falls back to it when the long planner refuses a goal within thirty
tiles -- a rampart over the gatehouse, an upper floor, a start the grid holds at
another height -- so the leg is still walked on the gait, one exact tile at a time.
That is what let the castle watch move off `BaseAI.MoveTo`: `PatrolGuard` now hands
each leg to a `RoadWalker` and keeps `MoveTo` for the last tile and for a leg the
walker gives up on. The back-and-forth beside an obstacle was MoveTo trying a greedy
step before consulting its path on every call; the walker never does. `walk guards`
lists the watch from the control channel. One wrinkle: a guard is a 0.2 s creature,
which is the run class to SpeedInfo, so the first sample had the watch running its
beat at 200 ms a tile; `Gait.Mode` (walk, run, or by speed class) lets the owner say,
and the guard says walk.

On buffering steps for the client: the protocol carries one position per packet and
the client keeps a queue of up to five, but this fork's `Mobile.ProcessSteps` plays
any queue deeper than one at *mounted* speed for another mobile ("client auto
movements sync", there to hide bursts from laggy servers). A server that runs a step
ahead therefore reads as a sprint, not as smoothness, so `GaitLeadSteps` stays 0 and
the smoothness has to come from an exact 400 ms cadence, which the gait delivers at a
coefficient of variation of 0.01. A client change would be needed before a lead helps.

### Upstreaming

`HpaGrid` and `HpaRouter` lean on four things a stock ServUO does not have:

- `Offload` (Scripts/Custom/Threading) for planning off the game loop -- the
  planner itself is pure and would run under any worker pool, or synchronously.
- `RoadNetwork.LongHeap`, a binary heap of longs; `RoadGraph.IsRoadTile`, the
  land-tile road mask; and `WalkGrid.Builder.StandZ`, the seed rule. Each is a few
  dozen lines and would move into the HPA* file for a standalone submission.
- `RoadWalker` and `IJourneyPlanner`, which are the shard's own follower and seam.
  Upstream's `BaseAI.MoveTo` / `PathFollower` would need an equivalent that follows
  a tile list and asks a planner for one, or the planner would be offered as a
  `PathAlgorithm` that happens to answer beyond 38 tiles.

`PathLab` and `MapImage` are the lab and stay behind.

### Two things that went wrong building it

**The local search scratch is stamped by generation, and the generation was bumped
once per batch.** Local indices are cluster-relative, so every search in a row
shares every index; each search after the first in a cluster read the previous
search's distances as its own, and the cache was nonsense: 32 pieces instead of 341,
and refinement failing under every route. Each search now takes its own generation.

**The off-road weight is a road policy, not a tuning constant** -- see above.

### What it does not do

- One height per tile, as the walk grid: a bridge deck over a road is still one or
  the other.
- One level of abstraction. The paper merges clusters upward; 313,022 nodes is
  searchable as it is.
- No path smoothing. Refinement is optimal per cluster; the join at a portal can
  bend where a straight line would do.

### Measuring it

    walk hpa build                      # build and save; draws the whole map tinted by piece
    walk hpa [info|image]               # describe, or draw again
    walk hpa at <x> <y>                 # a tile: height, legal steps, its cluster's portals
    walk hpa map <x,y|place> [radius]   # close-up: clusters, portals (gold on road), step table
    walk hpa route <a> <b>              # plan with HPA* whatever the default
    walk hpa trek <a> <b> [laps]        # walk it
    walk hpa set offroad|rough|spacing|pitch|heuristic <n>
    walk hpa prewarm | memory           # plan the town's commutes into the memory; report it
    walk planner [road|hpa]             # show or switch the default the NPCs use
    walk stuck [radius]                 # every routine NPC with walk trouble: an overview and a close-up each
    walk penned [free]                  # every routine whose tile shares no piece of the map with its goal; free moves them

## Nothing plans on the game loop

ServUO's world is single-threaded, and the question at the bottom of all pathing --
can this mobile take this step -- is `CheckMovement`, which reads the sector's items
and mobiles and uses shared scratch lists. It is not safe from any other thread, and
making the world concurrent is not a pathing project.

So the split is by what a job reads:

| Job | Reads | Thread |
|---|---|---|
| Build the road network, build the walk grid | the live movement rule | game loop (grid: 20 ms slices) |
| Plan a journey | the saved network and grid only | `Offload` worker |
| Take a step, detour round a blocker | the live movement rule, for this mobile | game loop |

`Scripts/Custom/Threading/Offload.cs` is the general form: a function runs on a worker
and may read only data nothing on the main thread changes; its completion runs on the
main thread inside `Core.Slice`, and does whatever acting there is to do. It is the
same shape as the LLM dispatcher, and the shape any other NPC thinking would have to
take to use more cores -- or a GPU -- without making the world concurrent.

### The walk grid

The off-road half of the planner: the whole map as a lattice of Pitch×Pitch cells
(`Pathing.GridPitch`, default 4), carrying **one node per connected component of
standable ground inside a cell** -- not one node per cell -- with an exact edge
wherever a single step across a shared cell border is legal.

#### Why a node is a component and not a cell

Version 1 kept one node per cell and asked `RoadNetwork.Greedy` whether a neighbour
was reachable. Both halves were wrong the same way: **a cell is not a place.**

A wall corner clipping a cell splits it in two, and with one node per cell only one
half existed. So the other half's tiles had no node at all, and `NodeAt` -- which
scored candidates on distance and z with *no reachability test whatever* -- would
hand a caller the node on the far side of the wall it was standing against. Not a
mis-weighted edge: a mis-located mobile, and the reason `Connected(here, there)`
could answer confidently about the wrong `here`.

The edge test compounded it. `Greedy` steps toward the target and on a block tries
the two neighbouring directions, but only accepts a swerve that **strictly reduces
Manhattan distance** -- and going *round* something means temporarily increasing it.
So it could not round a corner or enter an offset doorway by construction. Measured
on Felucca it rejected **278,350 of 2,608,112** candidate edges and left the world
in **849 pieces**, the largest holding 254,100 of 326,014 nodes. A fifth of the
walkable world -- essentially every building interior -- was stranded off the
mainland, which is why an NPC indoors could not plan its way out and why
`longwalk: no coarse route` was so common.

Once a node is a component, every tile in it is reachable from every other without
leaving the cell, so two nodes are joined **iff some single step across their shared
border is legal**: one `CheckMovement` per candidate tile pair, exact, with nothing
to tune and no A* fallback. This is HPA* with the clusters built properly -- a
cluster carries one node per internal component precisely because a single node per
cluster cannot express a corner.

One subtlety worth keeping in mind when reading the edge packing: the stored
direction is the direction of the target's **cell**, not of the step, because a
diagonal step out of a border tile that is not a corner lands in a *cardinally*
adjacent cell. Stepping north-west from local (2,0) arrives at local (1,-1), which
belongs to the cell due north.

#### Ownership is walkability, not `StandZ`

The first cut of this was a **regression**, and the reason is worth keeping. A tile is
owned by a node if *a mobile can step onto it*, not if `StandZ` likes it. `StandZ`
wants a surface with `CanFit(..., 16, ...)` clear above; `CheckMovement` -- the rule
the game moves a mobile by -- is looser, and plenty of real floor fails the first
while passing the second. Maribel stands on (1448,1703) every working day and
`StandZ` says there is nothing there.

Version 1 never noticed, because its edges were multi-step greedy *paths* that walked
straight over such tiles on the way to the next cell's rep. Single-step border edges
cannot: a tile no node owns can carry no edge, so every route through one vanished.

    ownership = StandZ      334,188 nodes  2,307,590 edges  3,368 pieces  NPCs on mainland  43
    ownership = walkable    334,027 nodes  2,310,334 edges  2,654 pieces  NPCs on mainland 128
    (version 1, for scale)  326,014 nodes  2,329,762 edges    849 pieces  NPCs on mainland 122

So `StandZ` still *seeds* the flood -- something must be standable before anything can
walk off it -- but any tile the movement rule can reach from a neighbour is adopted at
the height it is reached, including neighbours in the next cell along. That last part
matters: a doorway in a wall running down a cell border has no walkable neighbour
inside its own cell and would otherwise be the one tile nobody owns.

#### Reading the piece count

**2,654 pieces is not worse than 849.** Version 1 could not *see* a pocket: a cell
with ground either side of a wall got one node and the other side simply did not
exist. Representing those scraps creates hundreds of tiny components that were always
there. Judge it on the two numbers that mean something:

| | v1 | now |
|---|---|---|
| Pieces of 8+ nodes | -- | **172** (was 483 mid-refactor) |
| Largest piece | 254,100 nodes | **256,211 nodes** |
| Enrolled NPCs on the mainland | 122 of 138 | **128 of 138** |

The Cat's Lair interior is the case that drove this. Under v1 `(1437,1712)` sat in
piece 1691, rank 98 -- its own island, with the street sixteen tiles away in rank 0
and no planner able to join them. It is now rank 0.

#### Traversing a node is an A*, not a step

A grid journey is a list of node representatives, so the hop from one track point to
the next means "cross this node and step into the neighbour". `RoadWalker` walks that
hop greedily and, when a step is blocked, asks `BeginDetour` for a tile-pathfinder
route to a point further along.

`DetourReach` used to start at **2**, so a blocked step was answered by trying to
reach a point *beyond* the one that blocked us -- which indoors is usually through a
wall. Every detour failed and the walker re-routed instead, producing a fresh plan it
could not start either. Amber, standing in the Cat's Lair with a perfectly good
44-point plan to her shop, logged `road 0/44 steps 5 detours 0 reroutes 4`: five
steps, never once reaching track point 1.

It now starts at **1**. Aiming the tile pathfinder at the very next point is exactly
"run A* within the node being traversed", and it is the move a greedy step cannot make
and `FastAStar` makes easily -- round a table, through a doorway, along a counter.

    routine stuck        16  ->  2 and 5      (two samples, eight minutes apart)
    totalWalkFailures    37  ->  8 and 21
    shortfalls, tiles    21,26,42,51,60,68,102,115,121  ->  3,5 and 3,5,68,115

Not a complete fix -- a long shortfall still turns up -- but nobody is stranded across
town any more, and what is left is mostly an NPC a few tiles from its station with
furniture in the way.

#### Pitch, measured

`Pathing.GridPitch` is a real knob now. Ownership is a nibble per map tile, which
costs the same at every pitch, so the ceiling is a *routing* one: a node is crossed by
running the tile pathfinder between its edges, and that wants the node inside
FastAStar's 38-tile box. A 16x16 cell has a 22-tile diagonal, so 16 is the cap.

| pitch | cells | nodes | edges | pieces | largest | build | NPCs on mainland |
|---|---|---|---|---|---|---|---|
| 4 | 1280x1024 | 334,027 | 2,310,334 | 2,654 | 76.7% | 61 s | 128 of 138 |
| 8 | 640x512 | 92,515 | 584,488 | 2,654 | 74.1% | 51 s | 128 of 138 |
| 16 | 320x256 | 29,158 | 155,352 | 2,619 | 67.2% | 38 s | 128 of 138 |

**Connectivity is pitch-independent** -- `mainland=128 offMainland=10` at all three,
and the Cat's Lair interior joins the street at all three -- while the graph shrinks
11.5x from 4 to 16 and builds *faster*, because the rim of a cell is 4P-4 tiles and
the interior costs nothing.

Pitch 4 is the default anyway. Walk quality is what differs, and it differs for a
plain reason: at pitch 16 a node's rep can be eight tiles from where an NPC actually
stands, so the track's waypoints are coarse and the walker works harder between them.
Single five-minute samples put `routine stuck` at 5 (pitch 4), 16 (pitch 8) and 12
(pitch 16), which is too noisy to rank 8 against 16 but does not flatter either
against 4. Closing that gap is what running the tile pathfinder *within* each
traversed node would be for; until that exists, the detail is worth the 15 MB.

Note 40 cells exceeded the 15-node cap at pitch 16 and none did at 4 or 8.

#### Sizes

    Felucca: 1280 x 1024 cells at pitch 4, 334,027 nodes, 2,310,334 edges,
    2,654 pieces (172 of 8+ nodes); largest 256,211 = 76.7% of the world
    built in 56 s wall, 55 s working, 2,670 slices of at most 318 ms,
    8,750,077 movement probes; 7.6 MB on disk (v1: 5.2 MB)

The build holds two transient `CellCount x Pitch^2` byte tables (~40 MB at pitch 4)
so the border pass can read the owner and height of any tile without re-flooding a
neighbouring cell eight times. They are dropped when the edges are sealed.

Because it is bytes, any thread can search it. Getting on and off the road is a
flood over it; a short trip is an A* over it; and whether two points are joined by
land at all is a lookup, so a walk to Moonglow is refused in no time instead of
flooding the continent looking for a bridge.

What it cannot know is anything placed after it was built -- houses, locked doors, a
crate in the road. The walker checks every step against the live rule and detours.

The slice budget is 20 ms and the worst slice measured was 77 ms, so a few cells are
much more expensive than the rest; which ones has not been looked at.

### Measured with planning off the game loop

Four round trips in an isolated copy of the shard (`C:\localdocs\ServUO-pathlab`,
built with `Sync-Lab.ps1 -Target`), all under `FastClock`:

| Trip | Points | Plan on a worker | Game loop, whole leg out / back | Worst tick out / back | Re-routes |
|---|---:|---:|---:|---:|---:|
| Vesper ↔ Britain woods (1288, 1490) | 2,674 | 8.2 / 1.3 ms | 90.7 / 70.2 ms | 22.8 / 10.6 ms | 1 / 0 |
| Trinsic woods (1939, 3166) ↔ Minoc | 4,942 | 15.2 / 11.6 ms | 132.0 / 127.7 ms | 0.67 / 0.47 ms | 0 / 0 |
| Yew ↔ Trinsic moongate | 4,000 | 5.3 / 5.9 ms | 112.0 / 87.5 ms | 13.2 / 0.43 ms | 0 / 0 |
| Britain woods (1442, 1507) ↔ Vesper | 2,509 | 0.7 / 0.9 ms | 59.0 / 67.3 ms | 0.62 / 12.8 ms | 0 / 0 |

"Game loop" is every `RoadWalker.Step` call added up, 18,000–39,000 of them per leg. A
typical tick is well under a millisecond. The 10–23 ms worst ticks are unexplained
except for the one that re-routed, which includes drawing the lab's snapshot PNG.

**13. Closing a road does not close ground.** The first run failed on the Vesper leg at
the north-west corner of the Britain graveyard wall (1337, 1444). The grid had nodes
along the top of the wall, and the hop off its corner, walked without a mobile at build
time, was refused for the creature. A re-route closed nothing, because only road
edges could be closed, so the planner returned the same grid path thirteen times.
Re-routes off road now close the grid cell the walker could not reach, and the next
plan went round in 0.5 ms.

The walker also now lets `BaseAI` open a door when a refused step has one in front of
it, since both saved graphs were walked through doors. No trip so far has exercised
that.

## How it is built: the navigation-app model

Real navigation software (OSRM, Valhalla, GraphHopper) does not search the map at
query time. It extracts a graph once — intersections as nodes, the road between
two intersections as one edge carrying its full geometry — and every query is a
search over that small graph. The pieces map across directly:

| Navigation software | Here |
|---|---|
| Extract OSM ways, split at intersections | `RoadNetwork.Build`: road tiles → junctions and roads |
| Preprocess once, store | `Cache/Pathing/roads-Felucca.bin`, about 13 s to build |
| Query with CH or MLD over the graph | A* over 1,641 junctions: 1–3 ms |
| Phantom nodes: snap start and end onto an edge | `RoadRouter` joins a road part way along it |
| Snap a car in a car park onto a road it can reach | a flood over walked ground until road is underfoot |
| Map matching: where on the route are we? | `RoadWalker` finds its tile on the track |
| Off route: re-route from here, avoid the closed road | re-plan with that road closed; reopen if it was the only way |
| Turn-by-turn narrative | `Journey.Via`: "Trinsic, Britain, Minoc" |

The one difference that matters: every road in the network is stored as a walk,
one tile at a time, made with the engine's own `CheckMovement` in both directions
when the network was built. Following a road is replaying steps already known to
work, not finding a path. That is what fixed the long walks. The old walker failed
wherever two waypoints looked close and were not connected, and here there is
nothing between two tiles to be wrong about.

| File | Role |
|---|---|
| `RoadNetwork.cs` | Builds, saves and loads the junction graph. Snapping. The walk primitives. |
| `WalkGrid.cs` | Builds (in slices), saves and loads the off-road walk lattice; searches it. |
| `RoadRouter.cs` | `RoadRouter.PlanAsync` → `Journey`, on a worker; `RoadWalker` follows one, with either planner. |
| `JourneyPlanner.cs` | `IJourneyPlanner`, the closures, and which planner is the default. |
| `HpaGrid.cs` | HPA*: the step table, clusters, portals and cached costs; builds, saves, loads, searches. |
| `HpaRouter.cs` | `HpaRouter.PlanAsync` → a tile-exact `Journey`; `HpaPlanner` behind the seam. |
| `Ground.cs` | Road, open or rough (forest floor, jungle, marsh) under a tile, by TileData name; the rule the HPA* file records. |
| `../Threading/Offload.cs` | Worker threads for pure work; completions on the game loop. |
| `LandReader.cs` | Land blocks straight from the map file, without TileMatrix's permanent cache. |
| `MapImage.cs` | Radar-style PNGs of routes and problem spots. |
| `PathLab.cs` | Test harness: `[PathLab`, or `walk …` on the CombatLab control channel. |
| `CoarsePath.cs` | Lattice planner for a few hundred tiles off the road. |
| `RoadGraph.cs`, `RoutePlan.cs`, `LongWalk.cs` | The previous design. Still used by `RoutineDirector`. |

Settings live in [Config/Pathing.cfg](../../../Config/Pathing.cfg).

### The build

    road cells 30,289, verified unit links 51,699
    components 8,476 -> 8,380 after 96 short bridges -> 8,361 after 19 long bridges
    18,997 cells kept in runs of 12+; 2,866 landmarks, 2,501 chains, 0 dropped
    road ends joined to where the road carries on: 84 of 336 tried
    1,641 junctions, 2,636 roads, 59,615 tiles of track; 13.5 s

1. **Road cells.** Land tiles named as road (`dirt`, `cobblestones`,
   `stone_paver`, `* path`) and the later map's unnamed brown road tile
   (0x3FF8-0x3FFB, `RoadGraph.RoadLandRanges`), read from the map file, kept on a
   4-tile cell grid.
2. **Unit links.** Each cell to each neighbour, walked. A link counts only if it
   walks both ways.
3. **Short bridges.** Separate fragments joined by the tile pathfinder: river
   bridges, town gates.
4. **Long bridges.** Separate fragments joined by CoarsePath.
5. **Scraps dropped.** Fragments under 12 cells, about 50 tiles of road, are left
   out. See bug 7 below.
6. **Junctions.** A landmark every 3 cells along the network; each cell belongs to
   its nearest landmark by walking distance; landmarks whose regions touch are
   neighbours; chains of landmarks with two neighbours become one road.
7. **Walks.** Each road is walked tile by tile, forwards and then backwards.
8. **Gap closing.** From every dead end, look for road within 250 tiles that the
   network only reaches by a detour of more than three times the distance. If a
   crossing can be walked, split that road and add the crossing, costed double as
   off-road.

### A journey

All on a worker, reading nothing but the network and the grid:

1. Find the grid node for each end. If they are on different pieces of ground, stop.
2. Under 300 tiles: A* over the grid, road nodes cheaper than off-road.
3. Otherwise flood the grid from the start until a node stands within two tiles of a
   road, and backwards from the goal the same way.
4. A* over junctions, seeded from both ends of the road joined.
5. Stitch it into one list, with spikes cut out (bug 11): road points one step apart,
   grid points a hop of a few tiles apart.

The walker crosses a grid hop with the live movement rule, swerving round single
obstacles, and follows road points exactly.

## Bugs, and what each one looked like

None of these was in a routing algorithm, and several were only visible on a map.

**1. `PathFollower` throws its path away on any slope.** *(core bug, in
[PathFollower.cs](../../Services/Pathing/PathFollower.cs), worth upstreaming)*
Arrival at a path node was tested as `x == next.x && y == next.y && z == next.z`,
but `Advance()` moves `m_Next` with `Movement.Offset`, which touches x and y only.
On any rising ground the mobile arrives at the right square with the wrong z, the
path is discarded, and the next call rebuilds it starting with a step that undoes
the last. Measured outside Trinsic: **112,864 steps inside a three-tile square**,
with no error reported.

**2. Unverified lattice edges route through walls.** A road cell just inside
Trinsic's south wall and one just outside it are neighbours on a grid and not
connected in the world.

**3. Cell z from the land tile's corner, not the standable height.** A goal z a
few units off puts FastAStar's goal node in the wrong plane and the path comes
back null. Use `Map.GetAverageZ`.

**4. CoarsePath could not cross woodland.** Its edges needed four straight steps;
it now swerves. The progress test for a swerve must be x+y, not Chebyshev: on a
diagonal neither 45° swerve changes the Chebyshev distance.

**5. Stall detection that cannot see a stall.** Tick counts fire during healthy
walking, wall-clock time does not compress under `FastClock`, and a displacement
test says "moving" forever for a walker going round a loop.

**6. Mixed distance metrics.** `Mobile.InRange` is a square test; mixing it with
Euclidean distance deadlocked on diagonals.

**7. Natural dirt drawn as roads.** The first network joined every fragment of
three cells or more. The map showed straight diagonal "roads" across every meadow
on the continent: Britannia's grassland is freckled with 2×2 patches of natural
dirt, and the tile pathfinder joined each one to its neighbours. The old lattice
had the same fault, which is why the old walker's wedge at (1927, 1059), described
at the time as a pinch point, is in fact open grass. It was following a trail of
dirt patches.

**8. A component test cannot see a broken highway.** The Britain–Cove highway stops
in open grass at (1995, 1067) and resumes 145 tiles north at (2015, 922). Both
halves were already "connected", by a loop west round the mountains, so nothing
joined them, and Britain to Minoc was routed 4,756 tiles for a 1,952-tile trip.
Gap closing asks the question a traveller would ask instead.

**9. "Within thirty tiles" is outside Trinsic's walls.** CoarsePath stops once it is
within 30 tiles of its goal, and from a road just inside the wall that point is as
likely to be outside as in. It now takes an arrival radius; the router asks for 6.

**10. Nearest is not reachable.** Trinsic's moongate is seventy tiles from the
town's streets and the moat is in between. All twelve nearest points on the network
were across the water, and the router reported no road near one of the great
cities. Joining the road now floods outward over walked ground.

**11. A spiked track and an auto-turning mover.** At the north end of the bridge
south of Britain the track ran out to a junction's own tile and back (six tiles,
with two tiles appearing twice), then stepped diagonally onto the bridge deck.
The creature's movement rule refused that step, and `BaseAI.DoMoveImpl` does not
report a refused step: it turns 45° and moves anyway, returning `SuccessAutoTurn`.
Matching then put the walker back into the spike, and it went round the same loop
for thirty seconds, every move "succeeding", until the no-progress timer fired.
Spikes are now cut out when a track is stitched, and each step is checked with
`CheckMovement` for the mobile before it is taken.

**12. Closing the only bridge.** A re-route closes the road the walker could not
use. When that road was the only bridge, re-planning found no route at all. A
closed road is now reopened when there is no way round it.

**13. Somebody standing on the track cost thirty seconds.** Found by the crew log
(`Custom/Economy/EconTrace.cs`) on the field hands' commute: every hand stood
behind the mentor at the town gate, behind a rat at the east bridge, behind a
zombie on the graveyard road and behind each other in the passes of the hills,
for the whole of `NoProgressMs` before a re-route freed it. Two rules conspired.
`Movement.CheckMovement` checks other mobiles only when the tile ahead is not
its `Goal`, a *static* set by whoever last planned anything, so the walker's own
look-ahead passed; `Mobile.Move` then refused through `CheckShove`, which lets a
creature push past only at full stamina, and one push costs ten stamina for a
minute. The detour did not help because `MovementPath` asks the same movement
rule, so its way round a standing mobile went straight through it. The walker now
looks at the tile ahead itself (`Occupant`), reports who is there -- `blocked
going E from (1542,1581,20) by a rat (Rat)` -- and finds its detour with its own
breadth-first search (`FindDetour`) that keeps off every occupied tile and the
tile just refused. A block now costs the `BlockedMs` wait and two or three steps.
Where there is no way round -- a rat on the one-tile bridge into the park held
Alfred for nine re-routes and the whole budget, ten times in eight hours -- the
walker moves the blocker one tile aside (`Shove`). Not a push: `Mobile.Move`
lets a creature push through another at full stamina, but
`BaseCreature.OnMoveOver` refuses every uncontrolled creature outright (monsters
do not walk through monsters) and the movement rule refuses the occupied tile
before that, so the two attempts at a real push -- stamina topped up, the next
tile held as `MovementImpl.Goal` -- both measured zero pushes. The blocker steps
to a free tile next to it by its own movement rule, set with a one-tile teleport
that viewers see as a twitch; never a player, never staff.

**14. A door's open leaf, and a tent's corner.** Found by the crew log again,
once the crews worked out of Minoc and Yew. At Yew every walk out of the
carpenter's door is `blocked going W from (566,976,0)` onto (565,976,0), and
every walk home `blocked going E` onto the same tile from the other side -- 530
times in nine hours, detoured in two to five steps each. The walk grid shows both
tiles open, the only static on either is a roof overhang at z35, and nothing
named stands there: it is the shop's own door at (566,975), whose leaf swings
onto the next tile whenever somebody goes through and is impassable until it
closes. No grid can carry a leaf; the detour is the right answer and it is
cheap. Left as it is. At Minoc the step `NE from (2579,524,15)` onto
(2580,523,15) is `refused` every pass, eighty times in nine hours: a diagonal
between two open tiles whose two orthogonal neighbours are a tent's walls, which
is the corner the movement rule will not cut for anyone when both sides are
shut -- and the same shape as Britain's park refusal at (1640,1671) SW. The
grid's step mask is built from `CalcMoves.CheckMovement` on each tile, which
applies that rule, so either the tent was not there at build time or the
build's `from` differs from the walker's; open. `Logs/Pathing/maps/
yew-depot-block.png` and `minoc-pass.png` on the lab are the two spots.

## Measuring it yourself

Everything runs unattended under `FastClock`. Say `set fast max` on the CombatLab
control channel first, or a 5,000-tile trek is over an hour of real time.

    walk net build                      # build the network, save it, draw it
    walk net image | places             # draw the saved network | list named places
    walk route <a> <b>                  # plan only; draws the route, or the failure
    walk trek <a> <b> [laps]            # walk it; draws the plan, every re-route and any failure
    walk map <x,y|place> [radius]       # draw any spot, network overlaid
    walk places                         # named endpoints

`<a>` and `<b>` are place names or `x,y`. `trinsicwoods` and `britainwoods` pick a
fresh random point each time they are used, deliberately: one lucky clearing
proves nothing about a planner.

Images go to `Logs/Pathing/maps/`; the log to `Logs/Pathing/pathlab.log`. When a
walker re-routes, the log also records the track tiles either side of it, with
heights and road ids, and its last sixteen positions. Those, not the map, are what
located bug 11.

The network image colours roads by connected piece: yellow is the largest, then
orange, green, pink, cyan and violet, then grey. A broken highway shows as a change
of colour.

The old harness verbs (`road`, `plan`, `go`, `tiles`, `comp`) still work against the
old design.

## Costs to know about

- **Building the road network: 13.5 s on the game loop, in one piece**, once. Not yet
  sliced like the grid. Both files are derived from the client's map data and live in
  `Cache/Pathing/`, which is not tracked -- and not in `Saves/`, because a world save
  deletes whatever there is not world data.
- **Building the walk grid: 54 s wall clock**, in 20 ms slices; the server keeps
  answering throughout.
- **Planning: 1–14 ms on a worker**, measured over continental routes including a
  start in the woods south of Trinsic (23,837 grid nodes flooded). The same plans cost
  about 0.5 s on the game loop before.
- **Lab rendering is on the game loop.** `route` and `trek` draw PNGs in their
  completions, up to 97 ms each. A shard that is not being watched draws nothing.
- **Memory.** The build reads land directly from the map file rather than through
  `TileMatrix`, which caches every block it reads and never releases one. Walking
  the roads still loads the blocks along them.

## The walk grid is directed (2026-09-29, FileVersion 4)

The step rule is directed -- a drop is legal, the climb back is not -- and the
walk grid now is too. A cell's pieces are the strongly connected sets of its
tiles under the rule (Tarjan), a legal step between two pieces of one cell is
an edge in direction `WalkGrid.SameCell` (one-way by construction), border
edges were always one step one way, and the whole-grid pieces are strongly
connected sets of nodes. Before this a flood joined two tiles when a step was
legal either way, so a route could climb a bank nothing climbs and a routine
that could drop to its post counted as able to walk home. On Felucca: 334,577
nodes, 2,996 pieces (2,639 undirected), the largest still 76.5% of the world;
`walk penned` now names a one-way trip a pen. The HPA grid was already
directed at both levels (per-tile step masks; portals carry AtoB/BtoA) and is
unchanged. `grid build` rebuilds the cache in about a minute.
