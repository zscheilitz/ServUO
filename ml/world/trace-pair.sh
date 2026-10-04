#!/usr/bin/env bash
# A fair trace pair: the stage-D fleet layout, then 20e on lab5 and 20d on lab6 for SECONDS each, in parallel.
set -u
cd "$(dirname "$0")"; HERE=$PWD
R=/c/localdocs/ServUO-pub57; W=$R/ml/world; PY=$R/ml/.venv/Scripts/python.exe
A=${A:-t-world-20e}; B=${B:-t-world-20d}; SECONDS_=${SECONDS_:-600}
say() { printf '\n##### %s  [%s]\n' "$*" "$(date '+%m-%d %H:%M')"; }
export PREV=$A STEPS=1000 ROSTER=b ARENA="1 2 3 4" REGIONS="5:britain 6:britain 7:minoc 8:cove"
export ARENA_BATCHES="3:Config/CombatLabMulti18Mixed.txt 4:Config/CombatLabMulti18Mixed.txt"
say "prep for the trace pair ($A on lab5, $B on lab6, both Britain)"
NAME=tracepair bash "$HERE/p20.sh" prep 2>&1 | tail -3
say "tracing $SECONDS_ s each"
( cd $R && "$PY" -u ml/trace.py --model "ml/runs/$A/model" --out "$(cygpath -w "$HERE/trace-$A-pair.npz")" --num-envs 60 --port 2615 --seconds $SECONDS_ --skill 10 ) > "$HERE/trace-$A-pair.out" 2>&1 &
( cd $R && "$PY" -u ml/trace.py --model "ml/runs/$B/model" --out "$(cygpath -w "$HERE/trace-$B-pair.npz")" --num-envs 60 --port 2616 --seconds $SECONDS_ --skill 10 ) > "$HERE/trace-$B-pair.out" 2>&1 &
wait
for n in $A $B; do
    say "$n"
    tail -1 "$HERE/trace-$n-pair.out"
    "$PY" $HERE/healcredit_check.py "$HERE/trace-$n-pair.npz" 2>&1
    "$PY" $W/smoke20_check.py "$HERE/trace-$n-pair.npz" 2>&1 | grep -E "slot verbs|worst-hurt|named slot|landed|self heals"
    "$PY" $HERE/selfheal_check.py "$HERE/trace-$n-pair.npz" 2>&1 | tail -8
    "$PY" $HERE/selfheal_bypair.py "$HERE/trace-$n-pair.npz" 2>&1
    "$PY" $HERE/precast_check.py "$HERE/trace-$n-pair.npz" 2>&1
done
say "trace pair done"
