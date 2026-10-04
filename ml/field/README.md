# The field (protocol 16 in the world)

The drivers for RlField.cs as they were run on 2026-09-24/25 against lab1
(C:\localdocs\ServUO-lab, synced from the tree that evening, with the
lab-only site patch and the `field` verb on its control channel). The
Python here is tracked; the shell drivers are not, because the repo
ignores `*.sh` -- they sit beside these files on disk and in the session's
scratchpad (`...\002277f4-a1e2-4b55-bcb6-618177395426\scratchpad\field`).

- `field.sh ARM [SECONDS] [FLOCK]`: one arm on lab1 -- `control` (stock
  crew, no kit), `kit` (stock crew, the gatherer-miner kit), `policy`
  (crew under the checkpoint), `policy-foes` (both sides), `foes-only`
  (policy harpies against the stock crew). Env: MODEL (t-party-e), SKILL
  (10 = sampled), BONUS/HITS (toughening), TRACE=1 to run trace.py
  instead of the evaluator (TRACE_SECS). Writes `field-<tag>.csv`,
  `endings-<tag>.csv`, `report-<tag>.txt`, `eval-<tag>.out`.
- `chain.sh`: the arms back to back.
- `ftrain.sh NAME [STEPS] [FLOCK]` (INIT=t-party-e): fine-tune a party
  checkpoint on the field itself -- the crew under the learner, stock
  harpies with kin aid, the kit on, a dead crew replaced.
- `field_report.py field-*.csv`: fights, verdicts, hands and monsters
  fallen, per shape; stand-offs counted apart.
- `field_trace.py trace.npz`: what the policy chose in the field, by
  verb group and by name, and the state it chose them in.
- `field_curve.py field-train-<name>.csv [window]`: a fine-tune's curve in
  world terms, per window of fights in order.
- `after.sh`: rebuild lab1 from the tree's Rl*.cs, score the tuned
  checkpoint and the two references, then an arena smoke (PartySmoke).

The lab needs, in lab1's Config: Economy.cfg `WorkEnabled=true Miners=4
Lumberjacks=0 MusterRadius=16 PartyTravel=false HaulShare=40`;
CombatLab.cfg the `RlField*` keys (RlField.cs lists them) and
`RlFieldBandRange=40`. The encounter log is
`Logs/CombatLab/field-encounters.csv`.
