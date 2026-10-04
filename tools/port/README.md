# Syncing from the shard this was built on

The modules under `Scripts/Custom/` and `ml/` keep the paths and namespaces of
the shard they were built on, so a sync is a file copy: copy the module
directories over, then apply `seams.patch`, which carries the four files this
tree edits against the shard's copies.

    cp -r <shard>/Scripts/Custom/Pathing <shard>/Scripts/Custom/Combat <shard>/Scripts/Custom/Threading Scripts/Custom/
    cp -r <shard>/ml/*.py <shard>/ml/uoduel <shard>/ml/world <shard>/ml/party <shard>/ml/field ml/
    rm Scripts/Custom/Pathing/Penned.cs Scripts/Custom/Combat/RlField.cs Scripts/Custom/Combat/RlShardBindings.cs Scripts/Custom/Combat/RlScene.cs
    patch -p1 < tools/port/seams.patch

What the patch does, and why each file differs:

| File | Edit |
|---|---|
| `Scripts/Custom/Pathing/PathLab.cs` | Drops the `stuck`, `penned`, `guards` and `hpa prewarm` verbs, which are typed on the shard's routine and castle modules |
| `Scripts/Custom/Pathing/Gait.cs` | `Mobile.WalkFoot` for the run-animation threshold (the shard reads a movement module's lever; its value is 400, the same) |
| `Scripts/Custom/Combat/LabControl.cs` | Drops the probe arms for modules not on this branch (banking, routine, castle, premises, god, live, econ, atlas, ecology, dupes, era) and the pursuit levers |
| `Scripts/Custom/Combat/LabTemplate.cs` | Drops the gem reagents of a shard-only magic rule |

Everything else under those directories is byte-identical to the shard
(compare with line endings normalised: `diff <(tr -d '\r' < a) <(tr -d '\r' < b)`;
both trees check out CRLF with an LF index). The files that stay on the shard
are listed in the `rm` line above; `RlShard.cs` holds the seams they bound to.

Not covered by the patch, by design: `Config/*.cfg` (this tree's defaults are
its own: `Pathing.HpaAutoBuild=true`, `RlWorld.Model=ml/models/...`,
`RlWorld.KitHands=false`, `RlEncounters.Enabled=true`), `ml/train_ppo.py`
(`--lr`), and the core hunks in `Server/` and `Scripts/Mobiles`, which are
commits of their own on the branches below this one.

Regenerate the patch after a sync that touched one of the four files:

    for f in Scripts/Custom/Pathing/PathLab.cs Scripts/Custom/Pathing/Gait.cs Scripts/Custom/Combat/LabControl.cs Scripts/Custom/Combat/LabTemplate.cs; do
        diff -u --label "a/$f" --label "b/$f" <(tr -d '\r' < <shard>/$f) <(tr -d '\r' < $f)
    done > tools/port/seams.patch
