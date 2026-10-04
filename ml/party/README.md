# Party runs (protocol 16)

The fleet drivers as they were run on 2026-09-24. The Python here is
tracked; the shell drivers are not, because the repo ignores `*.sh` --
they sit beside these files on disk in the working tree and in the
session's scratchpad (`C:\Users\alex\AppData\Local\Temp\claude\
c--localdocs-ServUO-pub57\002277f4-a1e2-4b55-bcb6-618177395426\scratchpad`,
with the lab-only site patch under `sitepatch/`). All of them expect the
eight lab shards at C:\localdocs\ServUO-lab .. -lab8 and the tree's venv.

- `gen_party.sh [lab]` writes the party batches into a lab's Config: the
  phase A / B training blocks, the four-body and eight-on-eight bars and
  their scripted controls, the smoke.
- `smoke16.sh` + `smoke16_check.py`: lab1 alone, the wire and the verbs.
- `party.sh [rebuild e evale]`: stop the fleet, rebuild lab1 from the tree's
  Rl*.cs, unify, boot; train a continuation (PREV/NAME/BATCH/ENVS/NSTEPS,
  TRAIN_EXTRA for --reset-actions); the fourteen duel bars, the party bars
  argmax and sampled, a trace. `unify_labs.sh` and `multi_arm.sh` are the
  older fleet pieces it calls.
- `controls8.sh [lab]`: the eight-on-eight scripted control alone.
- `party_report.py NAME`: policy beside script per cell from the summary
  CSVs party.sh keeps beside its results, then the endings by shape.
- `bark_response.py trace.npz`: what was barked, in what state, and what a
  listener did after hearing it.

The lab-only site patch (Arena, CombatLab, LabBatchFile, LabBot, LabTrial)
is not here; see the memory note and the scratchpad's sitepatch/.
