#!/usr/bin/env bash
#
# Stage C of protocol 20: the duel recovery. 20b (the ledger's 160M) kept the
# world and lost the duels (Halberd 482 of 1500, 54% draws; Mage 544), since
# the arena labs trained WorldA -- mobs and parties -- and the world labs
# stand-offs. Forty million more from 20b with four arena labs, two of them on
# the duel batch (Multi18Mixed), four regions; then the four bars and a
# fresh-world round against the incumbent. First, a trace of 20b on a world
# lab for the heal readout PROTOCOL-20.md wants.
#
#   stage20c.sh          env: STEPS (40000000), FROM (t-world-20b), NAME (t-world-20c)
set -u
cd "$(dirname "$0")"; HERE=$PWD
R=/c/localdocs/ServUO-pub57
W=$R/ml/world
L=/c/localdocs/ServUO-lab
L2=/c/localdocs/ServUO-lab2
PY=$R/ml/.venv/Scripts/python.exe
STEPS=${STEPS:-40000000}
FROM=${FROM:-t-world-20b}
NAME=${NAME:-t-world-20c}
say() { printf '\n##### %s  [%s]\n' "$*" "$(date '+%m-%d %H:%M')"; }
lab_dir() { [ "$1" = 1 ] && echo /c/localdocs/ServUO-lab || echo "/c/localdocs/ServUO-lab$1"; }
export PREV=$FROM STEPS ROSTER=b ARENA="1 2 3 4" REGIONS="5:britain 6:vesper 7:minoc 8:cove"
export ARENA_BATCHES="3:Config/CombatLabMulti18Mixed.txt 4:Config/CombatLabMulti18Mixed.txt"

say "stage C: $NAME from $FROM -- four arena labs (two on Multi18Mixed), Britain, Vesper, Minoc, Cove; roster b"
NAME=$NAME bash "$HERE/p20.sh" prep

say "a trace of $FROM on lab5 (the world) for the heal readout"
out=$(cygpath -w "$HERE/trace-$FROM-world.npz")
( cd $R && "$PY" -u ml/trace.py --model "ml/runs/$FROM/model" --out "$out" --num-envs 60 --port 2615 --seconds 240 --skill 10 ) > "$HERE/trace-$FROM-world.out" 2>&1
tail -1 "$HERE/trace-$FROM-world.out"
"$PY" $W/smoke20_check.py "$HERE/trace-$FROM-world.npz" 2>&1 | grep -vE "^\s*$" | head -20
"$PY" $HERE/selfheal_check.py "$HERE/trace-$FROM-world.npz" 2>&1 | tail -9

say "train"
NAME=$NAME bash "$HERE/p20.sh" train export
[ -f "$R/ml/runs/$NAME/policy.rlnet" ] || { say "stage C left no policy; stopping"; exit 1; }

say "the fleet to the arena, the four duel bars of $NAME"
for i in 1 2 3 4 5 6 7 8; do bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" stop 2>&1 | tail -1 | sed "s/^/lab$i: /"; done
SKIP_SMOKE=1 bash $W/prep-lab1-arena.sh 2>&1 | grep -E "^==|Error|FAILED"
for f in $(comm -13 <(ls $L/Config | sort) <(ls $L2/Config | sort)); do cp "$L2/Config/$f" "$L/Config/"; done
bash $L/Scripts/Custom/Combat/lab.sh stop 2>&1 | tail -1
bash $R/ml/party/unify_labs.sh 1 2 3 4 5 6 7 8 | tail -2
for i in 1 2 3 4; do bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" start 2>&1 | tail -1 | sed "s/^/lab$i: /"; done
sleep 40
bash $W/bars-four.sh $NAME 2>&1 | tail -6
for i in 1 2 3 4; do d=$(lab_dir $i); f=$(ls -t $d/Logs/CombatLab/*EvalAll-summary.csv | head -1); echo "== lab$i $(basename $f)"; awk -F, 'NR>1{printf "    %-28s W %3d L %3d T %3d\n", $4, $9, $10, $11}' "$f"; done

say "the fresh-world round: $NAME against t-world-c, scaffold and alone, two labs an arm"
A=$NAME B=t-world-c MINUTES=10 bash $W/headtohead5.sh 2>&1 | tail -24

say "the ledger"
printf '%-12s ' "$NAME"; grep -E '^steps' "$HERE/train-$NAME.out" | tail -1 | cut -c1-90
say "stage20c done"
