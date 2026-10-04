# The fleet the drivers assume

Every shell driver under `ml/world`, `ml/party` and `ml/field` was written
for one machine and hardcodes its layout. Read this before running any of
them; `ml/RETRAINING.md` gives the single-machine procedure that needs none
of it.

| Assumed | Where it is hardcoded |
|---|---|
| The repository at `/c/localdocs/ServUO-pub57` (`$REPO`, `$TREE`, `$R`) | nearly every script |
| Eight lab shards, full copies of the tree, at `/c/localdocs/ServUO-lab` and `/c/localdocs/ServUO-lab2` .. `lab8`, each with its own `Config/`, `Saves/`, `Logs/` and game/bridge ports | `prep-lab1.sh`, `prep-lab1-arena.sh`, `prep-world-fleet.sh`, `unify_labs.sh`, `multi_arm.sh`, `stage*.sh`, `headtohead5.sh` |
| Lab 1 as the arena mirror the others are unified from (`unify_labs.sh` mirrors lab1's `Config/` over the rest and refuses to run while any `ServUO-lab*` is up) | `ml/party/unify_labs.sh` |
| Labs 5-8 (later 4-8) as live-world copies seeded from the live shard's latest automatic backup, `RlWorld.Enabled=true`, `MotiveWeight`/`Compel` per the stage | `prep-world-fleet.sh`, `skirmish.sh`, `p19.sh`, `p20.sh` |
| The Python interpreter at `ml/.venv/Scripts/python.exe` | all |
| The control file of each shard (`Logs/CombatLab/control.txt`, `Logs/RlWorld/control.txt`) appended to with retries, because the shard re-reads it once a second | `lab.sh`, `world.sh` |
| `Logs/CombatLab/*.csv` summaries read by `*_report.py` and `*_check.py` | the measurement scripts |

The drivers are kept because they are the record of how each run in
`ml/HISTORY.md` was staged: which labs ran which batch, the deal, the
clock, the order of train / export / bars / round. They are not expected to
run anywhere else unchanged. To adapt one, change the roots at its top and
the lab list; the control-file verbs and the Python entry points they call
are the same on any tree built from this branch.

## A two-lab fleet

The minimum that reproduces the mixed diet is one arena lab and one world
lab, each a copy of this tree on its own ports:

- the arena lab: `RlWorld.Enabled=false`, `CombatLab.RlEnabled=true`,
  `FastOnStartup=true`, `FastSpeed=0`, a duel batch queued
  (`Config/CombatLabHalberdEvalAll.txt` is the smallest honest one);
- the world lab: `RlWorld.Enabled=true`, `RlWorld.Model=` empty (the
  trainer drives), the packs and patrols on, `MotiveWeight=4`, `Compel=true`
  if the policy is to be deployed with the scaffold.

`train_ppo.py` takes several bridge ports and steps them together
(`ml/uoduel/multienv.py`). See `ml/RETRAINING.md`.
