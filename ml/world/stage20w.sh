#!/usr/bin/env bash
# Stage W: the wider net. t-world-20d widened to ARCH (256,256) by train_ppo's grow (new hidden units at
# small noise, the function kept), 80M on a fleet with ONE duel lab (the user: the scripted duels are not a
# good use of capacity), three WorldA labs and four regions; then a trace, the four bars and the round.
set -u
cd "$(dirname "$0")"; HERE=$PWD
R=/c/localdocs/ServUO-pub57; W=$R/ml/world; L=/c/localdocs/ServUO-lab; L2=/c/localdocs/ServUO-lab2
PY=$R/ml/.venv/Scripts/python.exe
STEPS=${STEPS:-80000000}; FROM=${FROM:-t-world-20d}; NAME=${NAME:-t-world-20w}; ARCH=${ARCH:-256,256}
say() { printf '\n##### %s  [%s]\n' "$*" "$(date '+%m-%d %H:%M')"; }
lab_dir() { [ "$1" = 1 ] && echo /c/localdocs/ServUO-lab || echo "/c/localdocs/ServUO-lab$1"; }
export PREV=$FROM STEPS ARCH ROSTER=c ARENA="1 2 3 4" REGIONS="5:britain 6:yew 7:vesper 8:trinsic"
export ARENA_BATCHES="4:Config/CombatLabMulti18Mixed.txt"
say "stage W: $NAME from $FROM at $ARCH -- four arena labs (one on Multi18Mixed), Britain, Yew, Vesper, Trinsic; roster c"
NAME=$NAME bash "$HERE/p20.sh" prep train export
[ -f "$R/ml/runs/$NAME/policy.rlnet" ] || { say "stage W left no policy; stopping"; exit 1; }
grep -E "grown|noised" "$HERE/train-$NAME.out" | head -3 | cut -c1-200
say "a trace of $NAME on lab5 for the heal readout"
out=$(cygpath -w "$HERE/trace-$NAME-world.npz")
( cd $R && "$PY" -u ml/trace.py --model "ml/runs/$NAME/model" --out "$out" --num-envs 60 --port 2615 --seconds 240 --skill 10 ) > "$HERE/trace-$NAME-world.out" 2>&1
tail -1 "$HERE/trace-$NAME-world.out"
"$PY" $HERE/healcredit_check.py "$HERE/trace-$NAME-world.npz" 2>&1
"$PY" $W/smoke20_check.py "$HERE/trace-$NAME-world.npz" 2>&1 | grep -E "slot verbs|worst-hurt|named slot|landed|self heals"
"$PY" $HERE/selfheal_check.py "$HERE/trace-$NAME-world.npz" 2>&1 | tail -8
"$PY" $HERE/selfheal_bypair.py "$HERE/trace-$NAME-world.npz" 2>&1
"$PY" $HERE/precast_check.py "$HERE/trace-$NAME-world.npz" 2>&1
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
say "the fresh-world round: $NAME against t-world-20d, scaffold and alone, two labs an arm"
A=$NAME B=t-world-20d MINUTES=10 bash $W/headtohead5.sh 2>&1 | tail -24
say "the ledger"; printf '%-12s ' "$NAME"; grep -E '^steps' "$HERE/train-$NAME.out" | tail -1 | cut -c1-90
say "stage20w done"
