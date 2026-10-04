#!/usr/bin/env bash
# A trace of t-world-20c on a world lab, for the heal readout: the stage-C fleet layout, then trace.py on lab5.
set -u
cd "$(dirname "$0")"; HERE=$PWD
R=/c/localdocs/ServUO-pub57; W=$R/ml/world; PY=$R/ml/.venv/Scripts/python.exe
FROM=t-world-20c
say() { printf '\n##### %s  [%s]\n' "$*" "$(date '+%m-%d %H:%M')"; }
export PREV=$FROM STEPS=1000 ROSTER=b ARENA="1 2 3 4" REGIONS="5:britain 6:vesper 7:minoc 8:cove"
say "prep for a trace of $FROM"
NAME=trace20c bash "$HERE/p20.sh" prep 2>&1 | tail -6
say "trace $FROM on lab5"
out=$(cygpath -w "$HERE/trace-$FROM-world.npz")
( cd $R && "$PY" -u ml/trace.py --model "ml/runs/$FROM/model" --out "$out" --num-envs 60 --port 2615 --seconds 240 --skill 10 ) > "$HERE/trace-$FROM-world.out" 2>&1
tail -1 "$HERE/trace-$FROM-world.out"
"$PY" $W/smoke20_check.py "$HERE/trace-$FROM-world.npz" 2>&1 | grep -E "slot verbs|worst-hurt|named slot|landed|self heals"
"$PY" $HERE/selfheal_check.py "$HERE/trace-$FROM-world.npz" 2>&1 | tail -8
"$PY" $HERE/selfheal_bypair.py "$HERE/trace-$FROM-world.npz" 2>&1
say "trace20c done"
