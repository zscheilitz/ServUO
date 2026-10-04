#!/usr/bin/env bash
# The same bar for two policies at the same time on two arena labs: a load-matched comparison.
set -u
cd "$(dirname "$0")"; HERE=$PWD
R=/c/localdocs/ServUO-pub57; W=$R/ml/world; L=/c/localdocs/ServUO-lab; L2=/c/localdocs/ServUO-lab2
A=${A:-t-world-20e}; B=${B:-t-world-20d}; BAR=${BAR:-Halberd}
say() { printf '\n##### %s  [%s]\n' "$*" "$(date '+%m-%d %H:%M')"; }
lab_dir() { [ "$1" = 1 ] && echo /c/localdocs/ServUO-lab || echo "/c/localdocs/ServUO-lab$1"; }
say "the fleet to the arena for a $BAR pair: $A on lab1, $B on lab2"
for i in 1 2 3 4 5 6 7 8; do bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" stop 2>&1 | tail -1 | sed "s/^/lab$i: /"; done
SKIP_SMOKE=1 bash $W/prep-lab1-arena.sh 2>&1 | grep -E "^==|Error|FAILED"
for f in $(comm -13 <(ls $L/Config | sort) <(ls $L2/Config | sort)); do cp "$L2/Config/$f" "$L/Config/"; done
bash $L/Scripts/Custom/Combat/lab.sh stop 2>&1 | tail -1
bash $R/ml/party/unify_labs.sh 1 2 | tail -1
for i in 1 2; do bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" start 2>&1 | tail -1 | sed "s/^/lab$i: /"; done
sleep 40
bash "$HERE/bar-one.sh" 1 "$A" "$BAR" > "$HERE/bar-pair-$A.out" 2>&1 &
bash "$HERE/bar-one.sh" 2 "$B" "$BAR" > "$HERE/bar-pair-$B.out" 2>&1 &
wait
cat "$HERE/bar-pair-$A.out" "$HERE/bar-pair-$B.out"
say "bar pair done"
