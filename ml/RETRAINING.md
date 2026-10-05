# Retraining the combat policy

How to make a new `policy.rlnet`, from a warm start on the shipped model or
from scratch, and how to decide whether it should replace the one in
`Config/RlWorld.cfg`. `ml/METHODOLOGY.md` is the measurement discipline this
leans on; `ml/HISTORY.md` is what every earlier run found; `ml/FLEET.md` is
the machine the shell drivers assume.

## 1. The environment

Python 3.12 and `pip install -r ml/requirements.txt` (the torch line wants
the CPU wheel index named in that file). The drivers call
`ml/.venv/Scripts/python.exe`, so a venv at `ml/.venv` saves editing them.
Nothing here needs a GPU: the net is a 128x128 MLP and the shard, not the
optimiser, is the bottleneck.

## 2. A lab shard

Training never runs on the shard people play on. A lab is a copy of this tree
(the whole directory; `Scripts/Custom/Combat/Sync-Lab.ps1` is one way) booted
on its own ports with its own `Saves/` and `Logs/`:

| key | arena lab | world lab |
|---|---|---|
| `Server.Port` (Config/Server.cfg) | its own | its own |
| `CombatLab.RlEnabled` / `RlPort` | `true` / its own | `true` / its own |
| `CombatLab.Concurrency` | 60 (duels) to 120 | 60 |
| `CombatLab.FastOnStartup` / `FastSpeed` | `true` / `0.0` (unbounded) | `true` / `0.0` |
| `CombatLab.PerActorRandom` | `true` | `true` |
| `RlWorld.Enabled` | `false` | `true` |
| `RlWorld.Model` | empty | empty (the trainer drives) |
| `RlWorld.MotiveWeight` / `Compel` | - | as it will be deployed (4 / `true`) |
| `RlEncounters.Enabled` | `false` | as wished |
| `Combat.PreAosPlayerDamageHalved`, `AnatomyDamageBonus`, `LumberjackDamageBonus` | `false` (the shard's rules; on stock the duels do not resolve, and the melee scripts hit a third harder) | `false` |
| `Expansion.CurrentExpansion` | `T2A` | `T2A` |

Put the overrides in `Config/_DEBUG.cfg` and boot with `-debug`, or edit the
lab's own `Config/` -- never the tree's. A headless boot needs an owner
account in `Saves/Accounts/accounts.xml` or the console will wait for one.
No `Cache/Pathing`: the first boot builds the HPA grid (`Pathing.HpaAutoBuild`).

The arena lab fights what its batch says. Queue one on the control file
(`Logs/CombatLab/control.txt`, replies in `control.txt.out`; the verbs are in
`Scripts/Custom/Combat/README.md`, "Running one"):

    batch Config/CombatLabHalberdEvalAll.txt

A training batch must be long: a batch that drains in under a minute of
virtual time starves the trainer and it times out as if the shard were empty
(`defaults repeat=30`, or a bigger batch). The halberd pair in `Config/` and
`gen_kit_batches.sh` make the other kits' duel batches; `ml/party/gen_party.sh`
writes the party, mob and world batches (`Config/BATCHES.md`).

The world lab needs nothing queued: fights open on their own among the
packs, patrols, flocks, encounters and the spawn. Keep its pack density at
the live shard's; sixteen packs made every net trained on them worse in
the world (`ml/world/PROTOCOL-18.md`).

## 3. Train

The entry point is `ml/train_ppo.py` over one or more bridge ports. The
recipes, in the order they were learned:

**A fine-tune of the shipped model** (the only non-destructive recipe found;
`ml/HISTORY.md`, protocol 21):

    ml/.venv/Scripts/python.exe ml/train_ppo.py \
        --init ml/models/t-world-20d/model \
        --ports 2601,2603 --num-envs 120 --steps 4000000 \
        --lr 5e-5 --motive-deal "1/0:2,0/1:2,0.7/0.3:2,0.5/0.5:2,0.3/0.7:1,0.2/0.8:1" --time-cost 0.3 \
        --out ml/runs/<name>

A converged policy at the from-scratch learning rate (3e-4) is pushed off
its optimum in the first few hundred thousand steps whatever it is fed: the
halberd bar fell from 60% to 16% on a 4M fine-tune at 3e-4, and held at
52-72% at 5e-5 or 2e-5. `--critic-warmup 500000` helps a little on its own;
a fleet-like diet does not rescue the high rate. The ports are an arena lab
and a world lab together: the mixed diet keeps the duel bars while the world
is learned (protocol 17, "mixed diet is the recipe").

**A new protocol** (a field appended to the observation, a verb appended to
the actions):

1. Append, never reorder: `ml/uoduel/protocol.py` (`OBS_FIELDS`, the action
   list, `PROTOCOL_VERSION`), `RlTactic.cs` (the observation writer and
   `RlBridge.ObsDim`), and the legality mask for a new verb.
2. `RlNet` reads an older policy off the front of the new observation, so
   the shipped `.rlnet` keeps running on the bumped shard; the handshake
   refuses a trainer of the wrong `PROTOCOL_VERSION`.
3. `--init` grows the old checkpoint onto the new shape (`train_ppo.grow`):
   new observation columns and action rows zero, new hidden units with noise
   (`--grow-width-noise 0.1`; zero in and out is dead for good).
4. A new verb needs a prior near the head's top logit or it is never sampled:
   `--new-action-logit 9` (protocol 16's verbs sat at about +9 in the
   incumbent). `--reset-actions` re-seeds named rows.
5. Smoke first: `ml/smoke_test.py --port <lab>`, then a short run and a
   trace (`ml/trace.py`) read by a `*_check.py` for the new field's legality
   and use. Protocol 16's bark cooldown overflowed for four runs because no
   smoke checked legality.

**From scratch** (`--steps 40000000` and up, `--lr 3e-4`, `--seed n`): eight
seeds at 1.5M spread 126 wins per 1500 on the same batch, so one run is not
a result; see METHODOLOGY. `--net-arch 256,256` for a wider net (capacity
was the plateau for the casters, protocol 18).

**Roles**: `--role creature --frozen bot=ml/runs/<p>/model` trains the
creature side against a frozen player-body policy (protocol 14); the three
models P/E/Q in HISTORY were made this way.

Never edit `ml/` in a tree whose trainer is running: the run survives and
every later phase of the driver dies on the changed code.

## 4. Measure

Score bars, never the training return (the batch is mostly self-play, so the
return sits near zero whatever the policy learns):

- **Duel bars**: queue `Config/CombatLab<Kit>EvalAll.txt` on an arena lab and
  run `ml/evaluate.py --model ml/runs/<name>/model --port <lab> --steps 400000`;
  read W/L/T for the policy's rows from the lab's summary CSV in
  `Logs/CombatLab` (`ml/world/bars-four.sh` shows the four bars that decided
  every deploy: Mage, Halberd, OpenAll, OpenDumpStr; the control batch runs
  the scripted duellist in the same body). 1500 trials want concurrency 60
  or the bar never drains. Check the timeout column before believing a win
  rate.
- **The fresh-world round**: both candidates on live-world copies in the
  same round, eight to ten minutes under the fast clock, from the same
  backup (`ml/world/headtohead5.sh`, `ml/world/world_report.py --since`):
  real-fight rate, stand-offs, blows a fight, deaths a fight. A copy's fight
  mix drifts within an hour of fast clock, so arms from different rounds do
  not compare. Read a candidate with the scaffold on and alone.
- **Head to head**: `ml/h2h`-style bars (`Config/CombatLabH2H.txt` on the
  scene branch) are run in both side orders -- the arena favours side two
  two to one -- and only candidate against deployed, never for architecture
  questions.
- **A party mechanism** is read against the 1v1 control bar on the same
  checkpoints, with three or more seeds per cell; two seeds and one cell
  produced four conclusions that were withdrawn.

On this branch the shipped bars do not reproduce (see `NPC-AI.md`, "Measured
on this branch"): the training shard's potion, intoxication and armour-fatigue
rules are not here. A candidate trained here is read against bars run here,
with the shipped model re-barred on the same tree as the control; the shard's
numbers in `ml/HISTORY.md` are not the baseline for this tree.

Deploy when the candidate beats the incumbent on the round without losing
the duel bars. Every ledger-era candidate that trained on world labs alone
lost the duels; every world-heavy net opened more fights and finished fewer.

## 5. Export and deploy

    ml/.venv/Scripts/python.exe ml/export_policy.py \
        --model ml/runs/<name>/model --out ml/runs/<name>/policy.rlnet \
        --check ml/runs/<name>/policy.rlnet.check --trace <trace>.npz

The check file carries observations with Python's logits and value;
`[rlworld net check` on a shard that has loaded the file proves the C#
forward pass against them (the tolerance is 1e-5). Load it live with
`[rlworld net load <absolute path>` -- a relative path fails silently on a
lab -- or set `RlWorld.Model=` and restart. Copy the `.rlnet` and the
`model.zip` beside it into `ml/models/<name>/` with a MODEL.md if it is to
be kept.

## 6. If the rules change

| What changed | What to do |
|---|---|
| A timing, reach or damage constant (weapon speed, swing delay, spell delay, armour) | The observation already carries them as fractions; fine-tune 4M at 5e-5 on the mixed diet and re-bar |
| A new spell, potion or verb the policy should use | Protocol bump (section 3): append the action, mask it, `--new-action-logit 9`, smoke, train |
| A new creature kind in the world | `RlAggro`'s tribe table (`Tribe1..64` in RlWorld.cfg or the built-in list) and a `Motive=` row; no retrain |
| A map change | Rebuild the pathing grids (`[PathLab hpa build`, `grid build`, `net build`); nothing in the policy knows the map |
| The client's stride or the speed table | `RlPace` reads SpeedInfo's classic table by reflection and `Mobile.WalkFoot/RunFoot`; check `[rlworld pace` and the `self_speed_norm` field's normaliser |
| What the shard wants a kind to do (press, flee, stand) | `Motive=` and `MotiveWeight` in RlWorld.cfg; the deal is an input, not a weight |
| What the reward should value (a credit for healing, for the party, for time) | `RlAgent.Settle`/`Accrue` and `RlHeals`; a full run with a smoke and a trace check first (protocols 19-20) |
| The era (Core.* gates on the fork) | Re-bar the shipped model before touching anything: the game under the net changed, and so did the bar (`ml/HISTORY.md`, "the bar moved") |
