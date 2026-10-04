#!/usr/bin/env bash
# The incumbent's four duel bars on the no-greedy build, the same way stage20.sh scored 20b.
set -u
S=$(cd "$(dirname "$0")" && pwd)
R=/c/localdocs/ServUO-pub57; W=$R/ml/world; L=/c/localdocs/ServUO-lab; L2=/c/localdocs/ServUO-lab2
lab_dir() { [ "$1" = 1 ] && echo /c/localdocs/ServUO-lab || echo "/c/localdocs/ServUO-lab$1"; }
say() { printf '\n##### %s  [%s]\n' "$*" "$(date '+%m-%d %H:%M')"; }
until [ $(cat $S/roster-h5-*.log 2>/dev/null | grep -c "^polls") -ge 4 ]; do sleep 15; done
say "the fleet to the arena, the four duel bars of the incumbent on this build"
for i in 1 2 3 4 5 6 7 8; do bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" stop 2>&1 | tail -1 | sed "s/^/lab$i: /"; done
SKIP_SMOKE=1 bash $W/prep-lab1-arena.sh 2>&1 | grep -E "^==|Error|FAILED"
for f in $(comm -13 <(ls $L/Config | sort) <(ls $L2/Config | sort)); do cp "$L2/Config/$f" "$L/Config/"; done
bash $L/Scripts/Custom/Combat/lab.sh stop 2>&1 | tail -1
bash $R/ml/party/unify_labs.sh 1 2 3 4 5 6 7 8 | tail -2
for i in 1 2 3 4; do bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" start 2>&1 | tail -1 | sed "s/^/lab$i: /"; done
sleep 40
bash $W/bars-four.sh t-world-c 2>&1 | tail -6
for i in 1 2 3 4; do d=$(lab_dir $i); f=$(ls -t $d/Logs/CombatLab/*EvalAll-summary.csv | head -1); echo "== lab$i $(basename $f)"; awk -F, 'NR>1{printf "    %-28s W %3d L %3d T %3d\n", $4, $9, $10, $11}' "$f"; done
say "bars-c done"
