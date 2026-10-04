# CombatLab batch files

`Config/CombatLab*.txt` are the trial lists CombatLab runs (`[CombatLab batch
<file>`, or `batch <file>` on the control file). The format is in
`Scripts/Custom/Combat/README.md`.

## What is here

- The hand-written batches (under 100 lines): smoke, duel, kite, drain,
  interrupt, shields, pets, squads, pursuit, levers, mages, and the
  `CombatLabBatch.txt` the `AutoRunBatch` key points at.
- The matrices (100-600 lines): duel matrices, kits, weapons, heal sources,
  the halberd and melee controls.
- The evaluation bars (1504 lines, 1500 trials each): `CombatLab<Kit>EvalAll.txt`
  for Archer, Axe, Fencer, Halberd, Katana, Macer, Mage, MageStr,
  MageStrCheese and MedMage, each with an `EvalAllControl` twin that runs the
  scripted duellist in the same body against the same fifteen foes. These are
  the bars every policy in `ml/HISTORY.md` was scored on. Score with
  `ml/evaluate.py`, never by the training return.
- `CombatLabHalberdDemoAll.txt` (8,254 lines) and `CombatLabHalberdPretrainAll.txt`
  (30,004 lines): the demonstration and pre-training batches for the halberd
  body, kept because `Scripts/Custom/Combat/gen_kit_batches.sh` derives every
  other kit's Demo/Pretrain/Eval/Control quartet from them by swapping the
  template and the tactic.

## What is not here, and how to make it

About 100 MB of generated text was left out of the repository. None of it is
needed to run the shipped policy or to score it.

| File | Lines | Made by |
|---|---:|---|
| `CombatLab<Kit>DemoAll.txt`, `CombatLab<Kit>PretrainAll.txt` for the other nine kits | 8,254 / 30,004 | `gen_kit_batches.sh <Kit> <template> <demo-tactic> <control-tactic>` from the halberd pair above |
| `CombatLabDemo.txt`, `CombatLabHalberdDemo.txt`, `CombatLabPretrain.txt`, `CombatLabHalberdPretrain.txt`, `CombatLabHalberdPretrainKite.txt`, `CombatLabMeleePretrain.txt`, `CombatLabM2Pretrain.txt` | 8,000-60,000 | The protocol 1-5 behaviour-cloning and pre-training diets (ml/README.md, "Cloning first, then PPO"); the halberd `*All` pair supersedes them |
| `CombatLabSelfPlay.txt` | 12,019 | The first self-play batch (ml/README.md, "Self-play: the rig works") |
| `CombatLabMultiBothSides.txt`, `CombatLabMulti9BothSides.txt`, `CombatLabMultiPretrainAll.txt`, `CombatLabMultiDemoAll.txt` | 57,000-216,000 | The multi-body matrices: nine bodies against the fifteen scripted foes, both sides, repeated (ml/README.md, "Nine bodies, a bounded arena"); `gen_mixed.sh`/`gen_open2.sh` wrote the mixed and open variants on top |
| `CombatLabMulti18Mixed.txt`, `CombatLabWorldA.txt`, `CombatLabSkirmish.txt`, the party and mob lines | lab-only | `ml/party/gen_party.sh` (protocol 16+), written into the lab shards' Config, never into this tree |

A batch is a text file of `trial ...` lines; the generators are `sed` over an
existing file. If a generator named here is missing from `ml/`, the README
section it is cited from describes the batch closely enough to write it again.
