# Scripts/Custom

Gameplay code that is not stock ServUO lives here, one folder per area, each
with a README at code altitude and a flat `Config/<Area>.cfg` of levers.
ServUO compiles every `.cs` under `Scripts/` recursively, so a folder dropped
in here is picked up with no project edit.

**Why a separate tree:** every edit to a core file under `Scripts/Mobiles/`,
`Scripts/Services/`, `Scripts/Items/` is a merge conflict the next time upstream
is pulled. Code in new files never conflicts. The few core hooks these modules
need are one `if` or one `case` each and are listed in their READMEs.

On this branch:

| Folder | What | Config |
|---|---|---|
| [Threading](Threading/) | `Offload`: a bounded worker pool for pure work off the game loop | `Offload.cfg` |
| [Pathing](Pathing/) | Continental pathing: road network, walk grid, HPA* planner, the gait, and the mover every creature's `BaseAI` consults before a greedy step | `Pathing.cfg` |
| [Combat](Combat/) | CombatLab, the RL bridge, the in-process policy, the world's fights, the packs and the demo encounters | `CombatLab.cfg`, `RlWorld.cfg`, `RlEncounters.cfg` |

These folders keep the paths and namespaces of the shard they were built on
(`Server.Custom.<Area>`), so a sync between the two trees is a file copy. The
root `NPC-AI.md` is the map.
