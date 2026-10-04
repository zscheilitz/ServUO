# The policy in the world

The shard-side module is `Scripts/Custom/Combat/RlWorld.cs` (with `RlAggro.cs`,
`RlRanger.cs`, `RlNet.cs`) and its README section "The world: every creature
under the policy". This directory holds what runs beside it.

| file | what |
|---|---|
| `../export_policy.py` | a MaskablePPO checkpoint to `policy.rlnet` for `RlNet`, plus `--check` (a file of traced observations with SB3's logits and value that `[rlnet check` compares against on the shard) |
| `PROTOCOL-17.md` | the staged plan for lowering the motives into the model: kill/survive as inputs, the mixed reward with a time cost, contrived and spontaneous fights both, the bar, what retires |
| `world_report.py` | `Logs/RlWorld/fights.csv` by ending, pairing of sides, blows and the fallen; `--since "YYYY-MM-DD HH:MM:SS"` in local time |
| `world.sh` | `world.sh [-d shard] say <verb...>`: the `[rlworld` verbs on the module's control file (`Logs/RlWorld/control.txt`) and the reply |
| `prep-lab1.sh` | lab1 as a copy of the live shard: the tree mirrored in, the latest automatic backup as the world, the lab's port and settings back on top, build, start |
| `deploy-pub57.sh` | the live shard: build to scratch, `save` and `quit` through the lab control channel, install `Scripts.dll`, relaunch with the console on `Logs/world-boot.log`, `econ deploy` |
| `PROTOCOL-18.md` | the bow: what the press compulsion was doing to an archer, the three fields that let one see its own weapon, the skirmish exam, and what the four runs of 2026-09-27/28 measured -- the archer gains, the plateau, the capacity result and the scaffold mistake |
| `archer_check.py` | a trace read for the three things the field complained of: how far a bow stood from its foe, how often it stepped on a ready shot, and whether a squadmate shooting the same foe changes what it does (as a LIFT against the same body with no squadmate, never as a bare rate) |
| `skirmish.sh` | the run driver: `prep train export`, one learner on eight labs. `ARENA`/`WORLD` split the fleet, `ARCH` sets the net (`256,256` warm-starts wider), `WEIGHT`/`COMPEL` set the world labs' scaffold, `PREV`/`NAME`/`STEPS` the rest. Writes sixteen packs into each world lab |
| `world17.sh` | the stages: `fleet`, `bars` (the fourteen duels), `skirmishpair` (two nets on the archer exam in one round), `ladder`, `control`, `export`, `stop` |
| `headtohead5.sh` | the deploy question: two nets on fresh world copies, two labs an arm, with the scaffold and alone (`A`, `B`, `MINUTES`) |
| `bars-four.sh` | four representative duel bars in one wave, to place a checkpoint without an hour of lab time (`LAB0` offsets the labs) |
| `archer-trace.sh` | a trace of each net on the archer shapes, for `archer_check.py` |
| `round-any.sh` | the arena exam end to end: fleet to the arena, the fourteen bars, then the archer exam against `PREV` |
| `skirmish-bar.sh` | the archer exam scored by the shard's own net instead of the evaluator -- only useful on a lab with `RlWorld` on, since `net load` is an `[rlworld` verb |
| `smoke17_check.py` | a protocol-17 smoke trace read for the pair as observed, the terminal rewards by value (at 1/0 a death pays nothing) and the per-step scale |
| `PROTOCOL-19.md` | the ledger and the heal-ally verbs: what the reward paid a squadmate before (one death in ten paid the side's win), the archmage, the five fields, `Settle`, the world's own motive deal, the regional fleet, the smoke and the three-stage run |
| `smoke19_check.py` | a protocol-19 smoke trace read for the five fields, the ally verbs taken and on whom (and whether they landed), the pairs dealt, and the terminals by pair -- a non-canonical value is a settled one |
| `packs19.sh` | the regional pack sets: eight stations a region for Britain, Britain south, Yew, Minoc, Cove, Vesper, Trinsic and Skara, twenty companies, three roster deals (`packs REGION DEAL`) |
| `p19.sh` | one protocol-19 stage: lab1 from the tree, the arena batches on two labs, one region of eight packs a lab on six with the deal on (`PREV`, `NAME`, `STEPS`, `ROSTER`, `REGIONS`, `NEWLOGIT`) |
| `stage19.sh` | the chain: three stages from the incumbent with the regions and rosters rotated, then `bars-four.sh` and `headtohead5.sh` on the result |
| `smoke19.sh` | the protocol-19 smoke on a prepped fleet: a short trainer on the world labs grown from the incumbent, a trace on one, `smoke19_check.py` |
| `PROTOCOL-20.md` | the slot verbs (237 x 73), what 19b measured (even in the world, the halberd collapse), and the day's pathing: RlPath, flee under fire, the plan before the step, no greedy steps, pack followers hurrying, the walk grid directed |
| `smoke20_check.py` | a protocol-20 smoke trace read for the eight new fields, the twelve ally verbs (the named slot's health, whether the net named the worst-hurt), landings, pairs and the terminals by pair |
| `p20.sh` | one protocol-20 stage (`p19.sh` with the slot verbs; `ARENA` picks the arena labs, `REGIONS` the world ones) |
| `smoke20.sh` | the protocol-20 smoke on a prepped fleet (`PORTS`, `TRACE_PORT`) |
| `stage20.sh` | the chain: 20a from the incumbent, 20b from 20a, three arena labs, then `bars-four.sh` and `headtohead5.sh` |
| `launch20.sh` | the launch: the fleet, the halberd control on lab1 (the incumbent must still win on the build), the smoke, the chain |
| `deploy-pub57-p20.sh` | the live-shard deploy for the protocol 20 build: a policy narrower than the shard loads; prints `path` and a ledge reading after the restart |
| `stage20c.sh` | stage C: 40M from 20b with two arena labs on the duel batch (`ARENA_BATCHES`), a trace of 20b first, then the bars and the round |
| `trace20c.sh` | the stage-C fleet layout and a world trace of a named policy, for the heal readout |
| `bars-c.sh` | the incumbent's four bars on the current build (a tree sync moves the bar; score both on one build) |
| `bar-one.sh` | one duel bar of one policy on one arena lab, with the by-opponent table |
| `roster_poll.sh` / `roster_poll2.sh` | sample every driven body's hp and last policy verb off `[rlworld fights` every 2 s (pub57 / any shard dir): the live decision sample a shard without a bridge has |
| `roster_analyse.py` | the poll read: self heal/cure casts and their hp, caster-ish bodies' verbs, consecutive-poll runs of one cast |
| `selfheal_check.py` | a world trace read for the heal axis: self-heals by hp band, foe in sight, cures poisoned, ally-heals against self-heals with an ally hurt |
| `selfheal_bypair.py` | the same by the motive pair dealt |
| `precast_check.py` | a self-heal cast on a whole body followed for eight decisions: held (the T2A precast), landed whole (waste), released hurt |

The shell scripts are ignored by git (`*.sh`); they are here for the next run.
The protocol-19 drivers (`packs19.sh`, `p19.sh`, `stage19.sh`, `smoke19.sh`)
were copied out of the same scratchpad (`..\scratchpad\world19`), where the
chain ran and its `train-*.out` logs sit; `p19.sh` reaches `prep-lab1-arena.sh`
here, so it needs `S` from another session as that one does.
The protocol-18 drivers above were copied out of the session scratchpad so
they outlive it. Each of the four that build or stage something takes `S`
for that directory (`S=${S:-<the session's scratchpad>}`), so they run from
another session by setting it. The rest are self-contained.
The protocol-17 drivers (`prep-lab1-arena.sh`, `world17.sh`,
`prep-world-fleet.sh`, `world-bar.sh`, `world-train.sh`, `stage2.sh`,
`deploy-pub57-p17.sh`) sit in the session's scratchpad
(`...\002277f4-a1e2-4b55-bcb6-618177395426\scratchpad\world17`) beside the
lab-only patches (`..\sitepatch\site-grading.patch`,
`castlewatch-lab.patch`); `PROTOCOL-17.md` says what each stage did.

    # export the checkpoint the shard runs
    ml/.venv/Scripts/python.exe ml/export_policy.py --model ml/runs/t-field-b/model \
        --out ml/runs/t-field-b/policy.rlnet --check ml/runs/t-field-b/policy-check.rlnet --trace <trace.npz>

    # talk to the live shard
    bash ml/world/world.sh -d C:/localdocs/ServUO-pub57 say status
    bash ml/world/world.sh -d C:/localdocs/ServUO-pub57 say fights
    bash ml/world/world.sh -d C:/localdocs/ServUO-pub57 say drive crews,patrols     # monsters on their own AI

    # the books
    ml/.venv/Scripts/python.exe ml/world/world_report.py Logs/RlWorld/fights.csv --since "2026-09-26 04:18:00"
